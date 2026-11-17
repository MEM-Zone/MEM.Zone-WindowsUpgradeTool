using System;
using System.IO;
using System.Linq;
using Win10Upgrade.Core;
using Win10Upgrade.Platform;

namespace Win10Upgrade.Flows
{
    /// <summary>check, scan and upgrade.</summary>
    internal static class UpgradeFlow
    {
        public static int Run(Options o, Logger log)
        {
            var preflightOptions = new PreflightOptions { HomeProKey = o.ProKey, TempDrive = o.TempDrive };
            if (o.TempDrive != null)
            {
                var drive = new DriveInfo(o.TempDrive + @":\");
                preflightOptions.TempDriveFreeBytes = drive.IsReady ? drive.AvailableFreeSpace : 0;
            }

            log.Info($"Opening media {o.Iso}");
            using (var media = MediaAccess.Open(o.Iso, log))
            {
                log.Info("Checking the device…");
                var device = SystemProbe.Collect(log);
                var report = Preflight.Evaluate(device, media.Facts, preflightOptions);

                bool keyMissing = report.Route.NeedsTypedKey && report.Route.Lane == Lane.Iso && string.IsNullOrWhiteSpace(o.ProKey);
                if (keyMissing && o.Command != Command.Check && ConsoleUi.Interactive)
                {
                    preflightOptions.HomeProKey = ConsoleUi.ReadSecret("This is a Home device and becomes Pro. Pro product key: ");
                    report = Preflight.Evaluate(device, media.Facts, preflightOptions);
                }

                Console.WriteLine();
                ConsoleUi.PrintChecks(report.Checks);
                Console.WriteLine();
                foreach (var check in report.Checks) log.Detail(check.ToString());

                if (o.Command == Command.Check)
                {
                    log.Info(report.HasStops ? "Blocked: fix the [STOP] items first." : "Ready to upgrade.");
                    return report.HasStops ? ExitCode.Blocked : ExitCode.Ok;
                }
                if (!report.CanProceed)
                {
                    log.Error("Blocked: fix the [STOP] items first.");
                    return ExitCode.Blocked;
                }

                if (o.Command == Command.Scan)
                {
                    if (!report.CanScan)
                    {
                        log.Error($"The compatibility scan only applies to the ISO lane; this device takes the {report.Route.Lane} lane.");
                        return ExitCode.Usage;
                    }
                    return Scan(media, report, preflightOptions, log);
                }

                if (!Confirm(o, device, report, preflightOptions, log)) return ExitCode.Cancelled;

                switch (report.Route.Lane)
                {
                    case Lane.Iso: return IsoUpgrade(o, device, media, report, preflightOptions, log);
                    case Lane.Fast: return FastLane(o, device, media, report, log);
                    default: return FinishOnly(device, media, report, log);
                }
            }
        }

        private static int Scan(MediaSession media, PreflightReport report, PreflightOptions pfo, Logger log)
        {
            Directory.CreateDirectory(Path.Combine(Paths.Logs, "Setup"));
            var key = report.SetupKey(pfo);
            var p = new SetupParameters { ImageIndex = report.Image.Index, ProductKey = key, WorkDir = Paths.WorkDir };
            var args = SetupCommand.ScanOnly(p);
            var outcome = WinSetup.Run(media.Root, args, SetupCommand.Mask(args, key), true, log);
            WinSetup.Report(outcome, log);
            return outcome.CompatPassed ? ExitCode.Ok : ExitCode.Failed;
        }

        private static bool Confirm(Options o, DeviceFacts d, PreflightReport report, PreflightOptions pfo, Logger log)
        {
            var warnings = report.Checks.Count(c => c.Severity == Severity.Warn);
            log.Info($"Device:  {d.ComputerName}, {d.EditionId} {d.Build}.{d.Ubr}");
            log.Info($"Plan:    {report.Route.Summary}");
            if (report.Image != null) log.Info($"Image:   {report.Image}");
            if (report.Route.Lane == Lane.Iso) log.Info($"Key:     {Keys.Mask(report.SetupKey(pfo))}");
            if (warnings > 0) log.Warn($"Warnings: {warnings} (see [WARN] above)");
            if (o.Yes) return true;
            if (!ConsoleUi.Interactive)
            {
                log.Error("Unattended run: pass /Yes to confirm.");
                return false;
            }
            var go = ConsoleUi.Confirm("Start the upgrade?");
            if (!go) log.Info("Cancelled.");
            return go;
        }

        private static int IsoUpgrade(Options o, DeviceFacts d, MediaSession media, PreflightReport report, PreflightOptions pfo, Logger log)
        {
            var key = report.SetupKey(pfo);
            bool handedOff = false;
            try
            {
                Prepare(Lane.Iso, d, media, report, log);
                var p = new SetupParameters
                {
                    ImageIndex = report.Image.Index,
                    ProductKey = key,
                    IgnoreWarnings = o.IgnoreWarnings,
                    WorkDir = Paths.WorkDir,
                    TempDrive = o.TempDrive,
                };
                var args = SetupCommand.Upgrade(p);
                var outcome = WinSetup.Run(media.Root, args, SetupCommand.Mask(args, key), false, log);
                WinSetup.Report(outcome, log);
                if (!outcome.Success)
                {
                    Results.Publish(Result(d, report, "Failed", outcome.Title, outcome.Hex), media.Manifest?.ResultShare, log);
                    return ExitCode.Failed;
                }
                handedOff = true;
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
            }

            media.Dispose();
            log.Success("Upgrade staged. Setup finishes over 2–3 restarts; updates and activation follow automatically.");
            return OfferRestart(o, log, "continue the Windows 10 22H2 upgrade");
        }

        private static int FastLane(Options o, DeviceFacts d, MediaSession media, PreflightReport report, Logger log)
        {
            bool handedOff = false;
            try
            {
                Prepare(Lane.Fast, d, media, report, log);
                var enablement = media.Packages.Find(PackageRoles.Enablement);
                log.Info("Installing the 22H2 enablement package…");
                PackageInstaller.Online(media.PackagePath(enablement), log, allowNotApplicable: false);
                Tasks.RegisterFinish(log);
                handedOff = true;
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
            }
            media.Dispose();
            log.Success("Enablement package installed. After the restart the device is 22H2; updates and ESU follow automatically.");
            return OfferRestart(o, log, "switch to Windows 10 22H2");
        }

        private static int FinishOnly(DeviceFacts d, MediaSession media, PreflightReport report, Logger log)
        {
            bool handedOff = false;
            try
            {
                Prepare(Lane.FinishOnly, d, media, report, log);
                Tasks.RegisterFinish(log);
                handedOff = true;
            }
            finally
            {
                if (!handedOff) ClearStagedWork(log);
            }
            media.Dispose();
            return FinishFlow.Run(log, interactive: true);
        }

        /// <summary>
        /// Everything the post-upgrade stage needs, under the SYSTEM/Administrators-only work folder:
        /// a copy of this exe, Setup hook scripts, the ESU blob, servicing packages and state.json.
        /// </summary>
        private static void Prepare(Lane lane, DeviceFacts d, MediaSession media, PreflightReport report, Logger log)
        {
            Fs.EnsureSecureDir(Paths.WorkDir);
            foreach (var dir in new[] { Paths.Logs, Paths.PostOobe, Paths.Rollback, Paths.Packages })
                Directory.CreateDirectory(dir);

            if (!Fs.SamePath(Paths.RunningExe, Paths.ExeCopy)) File.Copy(Paths.RunningExe, Paths.ExeCopy, true);

            if (lane == Lane.Iso)
            {
                File.WriteAllText(Path.Combine(Paths.PostOobe, "setupcomplete.cmd"), TaskXml.SetupCompleteCmd(Paths.ExeCopy));
                File.WriteAllText(Path.Combine(Paths.Rollback, "setuprollback.cmd"), TaskXml.SetupRollbackCmd(Paths.ExeCopy));
            }

            bool esu = media.Facts.EsuKeyOnMedia;
            if (esu)
            {
                var blob = Path.Combine(media.ToolDir, "esu.dat");
                EsuBlob.Unprotect(File.ReadAllText(blob));
                File.Copy(blob, Paths.Esu, true);
            }

            // The ISO lane skips staging only when the manifest says the image already carries the ESU prerequisites.
            bool imageAlreadyPatched = lane == Lane.Iso && report.Image != null && report.Image.SpBuild >= Thresholds.EsuReadyUbr
                                       && media.Manifest != null && media.Manifest.UpdatesApplied.Contains($"{report.Image.EditionId}:KB{Thresholds.EsuPrepKb}");
            var staged = new PackageIndex();
            if (!imageAlreadyPatched)
            {
                foreach (var role in new[] { PackageRoles.BaseLcu, PackageRoles.EsuPrep, PackageRoles.LatestLcu })
                {
                    foreach (var entry in media.Packages.FindAll(role))
                    {
                        var source = media.PackagePath(entry);
                        if (!File.Exists(source)) continue;
                        log.Info($"Staging {entry.Title}");
                        Fs.CopyFile(source, Path.Combine(Paths.Packages, entry.File), pct => ConsoleUi.Progress("  copying", pct));
                        ConsoleUi.EndProgress();
                        staged.Packages.Add(entry);
                    }
                }
            }
            Json.WriteFile(Path.Combine(Paths.Packages, "packages.json"), staged);

            Json.WriteFile(Paths.State, new FinishState
            {
                Lane = lane.ToString(),
                ComputerName = d.ComputerName,
                StartedUtc = Json.UtcNow(),
                SourceBuild = d.Build,
                SourceUbr = d.Ubr,
                SourceEdition = d.EditionId,
                TargetEdition = report.Route.TargetEdition,
                EsuRequested = esu,
                ResultShare = media.Manifest?.ResultShare,
            });
            log.Detail("Prepared " + Paths.WorkDir);
        }

        /// <summary>Nothing was handed to Setup or the task: remove the ESU blob, packages, hooks and state.</summary>
        private static void ClearStagedWork(Logger log)
        {
            Tasks.UnregisterFinish(log);
            Fs.DeleteFileIfExists(Paths.Esu);
            Fs.DeleteDirectoryIfExists(Paths.Packages);
            Fs.DeleteDirectoryIfExists(Paths.PostOobe);
            Fs.DeleteDirectoryIfExists(Paths.Rollback);
            Fs.DeleteFileIfExists(Paths.State);
            log.Detail("Cleared staged work after the failed start.");
        }

        private static UpgradeResult Result(DeviceFacts d, PreflightReport report, string outcome, string detail, string exitCode) => new UpgradeResult
        {
            ComputerName = d.ComputerName,
            Outcome = outcome,
            Detail = detail,
            Lane = report.Route.Lane.ToString(),
            SourceEdition = d.EditionId,
            SourceBuild = $"{d.Build}.{d.Ubr}",
            TargetEdition = report.Route.TargetEdition,
            FinalBuild = $"{d.Build}.{d.Ubr}",
            SetupExitCode = exitCode,
            FinishedUtc = Json.UtcNow(),
        };

        public static int OfferRestart(Options o, Logger log, string reason)
        {
            if (o.NoRestart)
            {
                log.Info("Restart the device to " + reason + ".");
                return ExitCode.RestartRequired;
            }
            if (o.Yes || ConsoleUi.Confirm("Restart now to " + reason + "?"))
                Tasks.Restart(log, 15, reason);
            else
                log.Info("Restart the device to " + reason + ".");
            return ExitCode.RestartRequired;
        }
    }
}
