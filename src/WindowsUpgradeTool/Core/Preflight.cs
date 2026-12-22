using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public static class Preflight
    {
        public static PreflightReport Evaluate(DeviceFacts d, MediaFacts m, PreflightOptions o, bool launchOnly = false)
        {
            var checks = new List<CheckResult>();
            void Add(string id, Severity s, string title, string detail = "") => checks.Add(new CheckResult(id, s, title, detail));

            if (d.IsAdmin) Add("admin", Severity.Pass, "Administrator rights");
            else Add("admin", Severity.Stop, "Not elevated", "Run from an elevated prompt.");

            // A second run would overwrite or clear the first one's staged work and its post-upgrade task.
            if (o.InProgress != null)
                Add("inprogress", Severity.Stop, "An upgrade is already in progress on this device",
                    o.InProgress + " Let it finish (see Status), or go back first. If the run was stopped and nothing is running, 'WindowsUpgradeTool unlock' clears it.");

            if (o.Lock != null)
                Add("lock", Severity.Stop, "The upgrade is locked after an earlier run",
                    $"{(UpgradeLock.Locks(o.Lock.Outcome) ? o.Lock.Outcome : "Failed")} on {o.Lock.LockedUtc}: {o.Lock.Detail} Fix the cause, then remove the lock.");

            var target = o.Target;
            bool win11 = target == Target.Win11;
            bool osOk = false;
            if (!string.Equals(d.InstallationType, "Client", System.StringComparison.OrdinalIgnoreCase))
                Add("os", Severity.Stop, "Not a Windows client OS", $"InstallationType is '{d.InstallationType}'.");
            else if (d.Build >= 22000)
                Add("os", Severity.Stop, "Windows 11 detected", win11
                    ? "This tool upgrades Windows 10. Windows 11 gets its feature updates from Windows Update or WSUS."
                    : "Windows 11 can't be moved back to Windows 10.");
            else if (d.Build < 10240)
                Add("os", Severity.Stop, "Not Windows 10", $"Build {d.Build}.");
            else if (d.Build > Thresholds.TargetBuild)
                Add("os", Severity.Stop, "Unsupported Windows 10 build", $"Build {d.Build} is newer than 22H2.");
            else
            {
                osOk = true;
                Add("os", Severity.Pass, $"Windows 10 build {d.Build}.{d.Ubr} ({d.Architecture}, {d.UiLanguage})");
            }

            // Microsoft's minimum source for Windows 11; a check of its own, so the other checks still show.
            if (win11 && osOk && d.Build < Targets.Win11SourceFirstBuild)
                Add("oslevel", Severity.Stop, "Windows 10 2004 or later needed for Windows 11",
                    $"Build {d.Build} is older. Move it to Windows 10 22H2 first (the Windows 10 target), then to Windows 11.");
            else if (win11 && osOk && d.Ubr < Targets.Win11SourceMinUbr)
                Add("oslevel", Severity.Stop, "September 2021 security update missing",
                    $"Windows 11 needs Windows 10 with the September 14, 2021 update (KB{Targets.Win11SourceMinKb}, {d.Build}.{Targets.Win11SourceMinUbr}) or later; this device is at {d.Build}.{d.Ubr}. Install updates from Windows Update or WSUS first.");

            var route = Routing.Route(d, m, target);
            var report = new PreflightReport { Route = route, Checks = checks };

            if (route.Family == Family.Other)
                Add("edition", Severity.Stop, $"Edition '{d.EditionId}' not in scope",
                    "Supported: Home (Core), Pro, Enterprise, LTSB/LTSC. Education, N, Single Language, China and IoT editions are not handled.");
            else
                Add("edition", Severity.Info, $"{d.EditionId} → {route.TargetEdition}, {(route.Lane == Lane.Iso && m?.Release != null && m.Target == target ? m.Release : Targets.Name(target))}", route.Summary);

            if (route.Family == Family.Ltsc)
            {
                var end = Routing.LtscSupportEnd(d.Build);
                if (end != null)
                    Add("ltsc", Severity.Warn, $"{Routing.LtscRelease(d.Build)} is still supported until {end}",
                        win11 ? "Upgrading moves it to Windows 11 Enterprise, the General Availability channel: feature updates every year instead of LTSC's own lifecycle."
                              : "Upgrading moves it to Enterprise 22H2, which needs paid ESU for updates.");
            }

            bool mediaOk = m != null && m.LoadError == null && m.HashMatches != false;
            if (m?.MountFailed == true)
                Add("mount", Severity.Stop, "Windows can't mount the ISO", m.LoadError);
            else if (m == null || m.LoadError != null)
                Add("media", Severity.Stop, "Installation media not usable", m?.LoadError ?? "Pass /ISO <path to ISO or media folder>.");
            else
            {
                if (m.HashMatches == false)
                    Add("hash", Severity.Stop, "ISO hash doesn't match its manifest", "The ISO was changed or copied incompletely. Copy it again.");
                else if (m.HashMatches == true)
                    Add("hash", Severity.Pass, "ISO hash verified", m.ManifestSummary);
                else if (m.IsFolder)
                    Add("hash", Severity.Warn, "Media folder not verified", "Only ISOs with a <name>.iso.manifest.json next to them are hash-checked.");
                else
                    Add("hash", Severity.Warn, "ISO not verified", "No <name>.iso.manifest.json next to the ISO; it wasn't built by patch-iso or was copied without it.");
            }

            // Media declares what it is; a mismatch stops before the image check, which would only repeat it.
            bool mediaFits = true;
            if (mediaOk && m.Images.Count > 0 && m.Target != target)
            {
                mediaFits = false;
                Add("target", Severity.Stop, $"The media is {Targets.Name(m.Target)}, the target is {Targets.Name(target)}",
                    $"Choose {Targets.Name(target)} media, or change this device's target to {Targets.Windows(m.Target)}.");
            }

            if (mediaOk && mediaFits && osOk && route.Lane != Lane.Iso && m.Images.Count > 0
                && !m.Images.Any(i => string.Equals(i.Architecture, d.Architecture, System.StringComparison.OrdinalIgnoreCase)))
                Add("arch", Severity.Stop, $"The media is {m.Images[0].Architecture}; this device is {d.Architecture}",
                    "Its updates and enablement package are for another architecture. Use media built for this one.");

            if (mediaOk && mediaFits && osOk && route.Lane == Lane.Iso)
            {
                if (!m.HasSetupExe)
                    Add("setup", Severity.Stop, "setup.exe missing on media");

                var selection = Routing.SelectImage(m.Images, route.TargetEdition, d.Architecture, d.UiLanguage, d.Build);
                if (selection.Ok)
                {
                    report.Image = selection.Image;
                    Add("image", Severity.Pass, $"Image {selection.Image}");
                    AddReleaseChecks(d, route, selection.Image, o.Today, Add);
                }
                else Add("image", Severity.Stop, "No matching Windows image", selection.Problem);
            }

            if (mediaOk && osOk && route.Lane == Lane.Fast)
                Add("lane", Severity.Info, "Fast lane", "Enablement package now, one restart, then updates and ESU in the background.");

            if (mediaOk && osOk && route.Lane == Lane.FinishOnly && !m.EsuKeyOnMedia && !m.HasUpdatesFor(d.Ubr))
                Add("lane", Severity.Stop, $"Already Windows 10 22H2 at 19045.{d.Ubr}", "Nothing to do: no update on the media is newer, and it has no ESU key.");

            if (!launchOnly && mediaOk && mediaFits && osOk && route.Lane != Lane.None && Targets.HasEsu(target) && (route.Lane != Lane.Iso || report.Image?.Build == Thresholds.TargetBuild))
                AddEsuCheck(d, m, route, report.Image, o.Today, Add);

            if (osOk && route.Lane == Lane.Iso)
            {
                if (route.NeedsTypedKey)
                {
                    var key = Keys.Normalize(o.HomeProKey);
                    if (key.Length == 0)
                        Add("prokey", o.CheckOnly ? Severity.Warn : Severity.Stop, "Pro product key required",
                            "Home is upgraded to Pro; supply a retail or MAK Pro key for the upgrade.");
                    else if (!Keys.IsWellFormed(key))
                        Add("prokey", Severity.Stop, "Pro key format invalid", "Expected XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.");
                    else
                        Add("prokey", Severity.Pass, $"Pro key {Keys.Mask(key)}", "Setup validates it during the upgrade.");
                }
                else if (!launchOnly)
                {
                    if (route.Family == Family.Pro && IsRetailOrOem(d.LicenseChannel))
                        Add("licence", Severity.Warn, $"{d.LicenseChannel} licence will be replaced",
                            "Setup installs the Pro KMS client key; activation then depends on your KMS host.");
                    if (d.KmsReachable == true)
                        Add("kms", Severity.Pass, $"KMS host {d.KmsHost}");
                    else
                        Add("kms", Severity.Warn, "No KMS host reachable",
                            "No _vlmcs._tcp record or configured host answered on port 1688; the device stays unactivated until it reaches one.");
                }
            }

            long need = route.Lane == Lane.Iso
                ? (o.TempDriveSelected ? Thresholds.IsoLaneFreeBytesWithTempDrive : Thresholds.IsoLaneFreeBytes)
                : Thresholds.ServicingFreeBytes;
            if (d.SystemFreeBytes < need)
                Add("disk", Severity.Stop, $"Not enough free space on C: ({Text.Gb(d.SystemFreeBytes)} free, {Text.Gb(need)} needed)",
                    "Run 'WindowsUpgradeTool cleanup', pass /TempDrive <letter>, or remove files.");
            else
                Add("disk", Severity.Pass, $"Free space on C: {Text.Gb(d.SystemFreeBytes)}");

            if (o.TempDriveSelected && o.TempDriveType == DriveType.Removable)
                Add("tempdrive", Severity.Stop, $"Temp drive {o.TempDrive}: is removable",
                    "Setup keeps its files there across restarts; a removable drive can be unplugged or get another letter. Choose a fixed drive.");
            else if (o.TempDriveSelected && o.TempDriveType != DriveType.Fixed)
                Add("tempdrive", Severity.Stop, $"Temp drive {o.TempDrive}: isn't a local disk",
                    $"It's {DriveKind(o.TempDriveType)}. Setup keeps its files there across restarts, so it needs a fixed disk in this device. Choose a fixed drive.");
            else if (o.TempDriveSelected && o.TempDriveFreeBytes < Thresholds.TempDriveMinFreeBytes)
                Add("tempdrive", Severity.Stop, $"Temp drive {o.TempDrive}: has {Text.Gb(o.TempDriveFreeBytes)} free",
                    $"{Text.Gb(Thresholds.TempDriveMinFreeBytes)} needed, or the drive isn't ready.");

            if (d.RebootPendingCbs || d.RebootPendingWu)
            {
                var flags = PendingRebootFlags(d);
                var boot = d.LastBootUtc is DateTime b ? $" (last restarted {b.ToLocalTime():yyyy-MM-dd HH:mm})" : "";
                Add("reboot", Severity.Stop, "Restart pending",
                    $"{flags} require{(d.RebootPendingCbs && d.RebootPendingWu ? "" : "s")} a restart{boot}. Restart the device, then run the checks again.");
            }
            else if (route.Lane == Lane.Iso && d.Uptime is System.TimeSpan uptime
                     && Health.RestartReason(d.PendingFileRename, d.VolumeDirty == true, uptime) is string restart)
                Add("reboot", Severity.Warn, "Restart before upgrading", $"The device should restart first: {restart}. The repair before Setup asks for it.");
            else if (d.PendingFileRename)
                Add("reboot", Severity.Warn, "Pending file rename operations", "Files are waiting for a restart to be replaced; the upgrade might fail. Restart first if you can.");
            if (route.Lane == Lane.Iso && d.Uptime is System.TimeSpan up && Health.LongUptime(up))
                Add("uptime", Severity.Warn, $"Running for {(int)up.TotalDays} days since the last restart",
                    "Restart before the upgrade if you can: it clears pending changes and files in use. Shutting down with Fast Startup on doesn't count.");

            if (d.SetupRunning)
                Add("setuprunning", Severity.Stop, "Windows Setup is already running", "Wait for it to finish or restart the device.");

            if (d.HasBattery && !d.OnAc)
                Add("power", Severity.Stop, "Running on battery", "Connect AC power, then run the checks again.");

            if (launchOnly) return report;

            if (d.BitLockerOn && route.Lane == Lane.Iso)
                Add("bitlocker", Severity.Info, "BitLocker is on", "Setup suspends it for the upgrade (/BitLocker AlwaysSuspend).");

            // Microsoft: suspend third-party security for the upgrade, and give Setup a third-party encryption driver.
            if (d.ThirdPartyAntivirus != null && d.ThirdPartyAntivirus.Count > 0 && route.Lane == Lane.Iso)
                Add("antivirus", Severity.Warn, $"Third-party antivirus: {string.Join(", ", d.ThirdPartyAntivirus)}",
                    "Microsoft recommends suspending or removing it during the upgrade; it's a common cause of rollbacks.");
            if (!string.IsNullOrEmpty(d.ThirdPartyEncryption) && route.Lane == Lane.Iso)
            {
                if (string.IsNullOrEmpty(o.ReflectDrivers))
                    Add("encryption", Severity.Warn, $"Disk encrypted by {d.ThirdPartyEncryption}",
                        "Setup needs its encryption driver, or the device may not start during the upgrade. Get the driver from the vendor and pass its folder (/ReflectDrivers), or decrypt the disk first.");
                else
                    Add("encryption", Severity.Pass, $"{d.ThirdPartyEncryption} driver passed to Setup", o.ReflectDrivers);
            }

            if (route.Lane == Lane.Iso) AddHealthChecks(d, m, Add);
            AddDiskHealth(d, Add);
            if (d.WmiFaults?.Count > 0)
                Add("wmi", Severity.Warn, "WMI doesn't answer for " + string.Join(" and ", d.WmiFaults.Select(f => f.Part)),
                    string.Join("; ", d.WmiFaults.Select(f => $"{f.Namespace}: {f.Error}")) + ". The checks that read it are incomplete.");

            if (win11)
            {
                if (d.Win11 == null) Add("hardware", Severity.Stop, "Hardware not checked", "The device's Windows 11 requirements couldn't be read.");
                else checks.AddRange(Win11Rules.Checks(d.Win11));
            }
            else if (d.Win11 != null)
            {
                var verdict = Win11Rules.Evaluate(d.Win11);
                if (verdict.LikelyEligible)
                    Add("win11", Severity.Warn, "Device likely meets Windows 11 requirements", "Consider Windows 11 instead of Windows 10 22H2 + ESU.");
                else
                    Add("win11", Severity.Info, "Not Windows 11 capable", string.Join("; ", verdict.Missing));
            }

            return report;
        }

        /// <summary>What can make Setup fail on this device, and whether the repair before Setup takes care of it.</summary>
        private static void AddHealthChecks(DeviceFacts d, MediaFacts m, System.Action<string, Severity, string, string> add)
        {
            // The drive the media is on stays: unplugging it would take the media away.
            var mediaDrive = m?.SourcePath?.Length >= 2 && m.SourcePath[1] == ':' ? m.SourcePath.Substring(0, 2) : null;
            var external = d.ExternalDrives?.Where(x => !string.Equals(x, mediaDrive, System.StringComparison.OrdinalIgnoreCase)).ToList();
            if (d.MissingPrivileges?.Count > 0)
                add("privileges", Severity.Warn, "Administrators lack rights Setup uses: " + string.Join(", ", d.MissingPrivileges),
                    "A policy took them from Administrators. Setup runs as SYSTEM, which they don't limit, when its media is on this device; " +
                    "from a share it runs as this administrator and can fail with 0x80070522, and the repair before Setup offers to grant them back.");
            if (d.DisabledServices?.Count > 0)
                add("services", Severity.Warn, "Services Setup needs are disabled: " + string.Join(", ", d.DisabledServices),
                    "The repair before Setup sets them back to their default start; a policy that disables them does so again at its next refresh.");
            if (d.UpgradeLeftovers?.Count > 0)
                add("leftovers", Severity.Info, "Files from an earlier upgrade attempt",
                    string.Join(", ", d.UpgradeLeftovers) + ". The repair before Setup keeps their Setup logs and removes them.");
            if (d.SystemPartitionFreeBytes < Health.SystemPartitionMinFreeBytes)
                add("syspart", Severity.Warn, $"The system partition has {d.SystemPartitionFreeBytes / 1024 / 1024} MB free",
                    d.SystemPartitionEfi == true
                        ? "Setup can fail to update it (0x800F0922). The repair before Setup removes the boot manager's fonts from it, as Microsoft advises."
                        : "Setup can fail to update it (0x800F0922). Free space on the System Reserved partition by Microsoft's steps for 0x800F0922.");
            if (external?.Count > 0)
                add("external", Severity.Warn, "External drives connected: " + string.Join(", ", external),
                    "Disconnect them for the upgrade: Setup can fail on them (0xC1900101), and may give drives other letters.");
            if (d.DriverProblems?.Count > 0)
                add("drivers", Severity.Warn, "Devices with driver problems: " + string.Join(", ", d.DriverProblems.Take(5)) + (d.DriverProblems.Count > 5 ? $" and {d.DriverProblems.Count - 5} more" : ""),
                    "Update or remove their drivers first: a failing driver is the commonest cause of 0xC1900101 rollbacks.");
            if (d.ProfileProblems?.Count > 0)
                add("profiles", Severity.Warn, "User profile problems", string.Join("; ", d.ProfileProblems) + ". Setup's migration of users can fail on them; fix them by hand.");
        }

        /// <summary>SMART as Windows reports it, for every way of upgrading: a failing disk can lose the device mid-upgrade.</summary>
        private static void AddDiskHealth(DeviceFacts d, System.Action<string, Severity, string, string> add)
        {
            var problems = d.SystemDisk != null ? DiskHealth.Problems(d.SystemDisk)
                : d.DiskFailurePredicted == true ? new List<string> { "it predicts it will fail" }
                : d.DiskFailurePredicted == false ? new List<string>() : null;
            if (problems == null) return;
            var name = DiskHealth.Name(d.SystemDisk);
            if (problems.Count > 0)
                add("disk-health", Severity.Warn, "The system disk reports problems (SMART)",
                    (name != null ? name + ": " : "") + string.Join("; ", problems) + ". Back up the device, and replace the disk before upgrading.");
            else
                add("disk-health", Severity.Pass, "System disk healthy (SMART)", name ?? "");
        }

        /// <summary>An older Windows is the organisation's choice; that it gets no updates any more, or that Microsoft holds it back here, is said.</summary>
        private static void AddReleaseChecks(DeviceFacts d, RouteDecision route, ImageInfo image, DateTime today, Action<string, Severity, string, string> add)
        {
            var name = WindowsReleases.Name(image.Build);
            if (image.Build == d.Build && string.Equals(d.EditionId, route.TargetEdition, StringComparison.OrdinalIgnoreCase))
            {
                add("release", Severity.Stop, $"Already on {name}", "The media has the same version. Choose media with a newer Windows.");
                return;
            }
            var edition = image.EditionId == "Professional" ? "Pro" : image.EditionId;
            if (image.Build < Thresholds.TargetBuild)
                add("release", Severity.Warn, $"{name} no longer gets security updates",
                    "Extended Security Updates (ESU) need Windows 10 22H2. Use media with 22H2 or Windows 11 to keep the device updated.");
            else if (WindowsReleases.UpdatesEnd(image.Build, image.EditionId) is DateTime end && today.Date > end)
                add("release", Severity.Warn, $"{name} {edition} no longer gets security updates", $"They ended on {WindowsReleases.Day(end)}. Use media with a newer Windows 11.");
            if (d.SafeguardHolds != null && d.SafeguardHolds.TryGetValue(image.Build, out var holds))
                add("safeguard", Severity.Warn, $"Microsoft holds {name} back on this device",
                    $"Safeguard {string.Join(", ", holds)}: a known problem with its hardware, drivers or apps. Setup from media doesn't stop for it. Look it up in the Windows release health first.");
        }

        private static void AddEsuCheck(DeviceFacts d, MediaFacts m, RouteDecision route, ImageInfo image, System.DateTime today,
            System.Action<string, Severity, string, string> add)
        {
            if (!m.EsuKeyOnMedia)
            {
                add("esu", Severity.Info, "No ESU key on media", "ESU activation is skipped. Build the ISO with 'patch-iso /Esu' to include one.");
                return;
            }

            int ubrAfterUpgrade = route.Lane == Lane.Iso ? (image?.SpBuild ?? 0) : d.Ubr;
            bool canReachEsuLevel = ubrAfterUpgrade >= Thresholds.EsuReadyUbr || m.HasBaseLcuPackage;
            if (!canReachEsuLevel)
                add("esu", Severity.Warn, "ESU can't be applied yet",
                    $"The result would be below KB{Thresholds.BaseLcuKb} and the media has no update packages; install updates via WSUS or Windows Update, then run 'WindowsUpgradeTool finish'.");
            else if (d.EsuEndpointReachable == false)
                add("esu", Severity.Warn, "Microsoft activation servers unreachable", "ESU activation retries hourly after the upgrade.");
            else if (m.EsuYears < Keys.EsuYearFor(today))
                add("esu", Severity.Warn, $"ESU keys on media cover Year 1–{m.EsuYears}; Year {Keys.EsuYearFor(today)} is in effect",
                    "The device won't get this year's security updates. Build the ISO again with the current year's key.");
            else
                add("esu", Severity.Pass, $"ESU keys on media (Year 1–{m.EsuYears})", "Installed and activated after the upgrade, Year 1 first.");
        }

        /// <summary>Plain-English description of which pending-restart flags are set on the device.</summary>
        public static string PendingRebootFlags(DeviceFacts d)
        {
            if (d == null) return "";
            if (d.RebootPendingCbs && d.RebootPendingWu) return "Windows servicing and Windows Update";
            if (d.RebootPendingCbs) return "Windows servicing";
            if (d.RebootPendingWu) return "Windows Update";
            return "";
        }

        private static string DriveKind(DriveType type)
        {
            switch (type)
            {
                case DriveType.Network: return "a network drive";
                case DriveType.CDRom: return "a CD/DVD drive";
                case DriveType.Ram: return "a RAM disk";
                case DriveType.NoRootDirectory: return "not a drive this run can see (an elevated run doesn't see a user's mapped network drives)";
                default: return "a drive of unknown type";
            }
        }

        private static bool IsRetailOrOem(string channel) =>
            !string.IsNullOrEmpty(channel) && (channel.StartsWith("Retail", System.StringComparison.OrdinalIgnoreCase)
                                               || channel.StartsWith("OEM", System.StringComparison.OrdinalIgnoreCase));
    }

    public static class Text
    {
        public static string Gb(long bytes) => (bytes / (double)Thresholds.GiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
    }
}
