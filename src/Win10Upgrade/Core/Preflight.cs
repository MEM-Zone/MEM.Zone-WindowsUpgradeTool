using System.Collections.Generic;
using System.Linq;

namespace Win10Upgrade.Core
{
    public static class Preflight
    {
        public static PreflightReport Evaluate(DeviceFacts d, MediaFacts m, PreflightOptions o)
        {
            var checks = new List<CheckResult>();
            void Add(string id, Severity s, string title, string detail = "") => checks.Add(new CheckResult(id, s, title, detail));

            if (d.IsAdmin) Add("admin", Severity.Pass, "Administrator rights");
            else Add("admin", Severity.Stop, "Not elevated", "Run from an elevated prompt.");

            // A second run would overwrite or clear the first one's staged work and its post-upgrade task.
            if (o.InProgress != null)
                Add("inprogress", Severity.Stop, "An upgrade is already in progress on this device",
                    o.InProgress + " Let it finish (see Status), or go back first.");

            if (o.Lock != null)
                Add("lock", Severity.Stop, "The upgrade is locked after an earlier run",
                    $"{(UpgradeLock.Locks(o.Lock.Outcome) ? o.Lock.Outcome : "Failed")} on {o.Lock.LockedUtc}: {o.Lock.Detail} Fix the cause, then remove the lock.");

            bool osOk = false;
            if (!string.Equals(d.InstallationType, "Client", System.StringComparison.OrdinalIgnoreCase))
                Add("os", Severity.Stop, "Not a Windows client OS", $"InstallationType is '{d.InstallationType}'.");
            else if (d.Build >= 22000)
                Add("os", Severity.Stop, "Windows 11 detected", "Windows 11 can't be moved back to Windows 10.");
            else if (d.Build < 10240)
                Add("os", Severity.Stop, "Not Windows 10", $"Build {d.Build}.");
            else if (d.Build > Thresholds.TargetBuild)
                Add("os", Severity.Stop, "Unsupported Windows 10 build", $"Build {d.Build} is newer than 22H2.");
            else
            {
                osOk = true;
                Add("os", Severity.Pass, $"Windows 10 build {d.Build}.{d.Ubr} ({d.Architecture}, {d.UiLanguage})");
            }

            var route = Routing.Route(d, m);
            var report = new PreflightReport { Route = route, Checks = checks };

            if (route.Family == Family.Other)
                Add("edition", Severity.Stop, $"Edition '{d.EditionId}' not in scope",
                    "Supported: Home (Core), Pro, Enterprise, LTSB/LTSC. Education, N, Single Language, China and IoT editions are not handled.");
            else
                Add("edition", Severity.Info, $"{d.EditionId} → {route.TargetEdition} 22H2", route.Summary);

            if (route.Family == Family.Ltsc)
            {
                var end = Routing.LtscSupportEnd(d.Build);
                if (end != null)
                    Add("ltsc", Severity.Warn, $"{Routing.LtscRelease(d.Build)} is still supported until {end}",
                        "Upgrading moves it to Enterprise 22H2, which needs paid ESU for updates.");
            }

            bool mediaOk = m != null && m.LoadError == null && m.HashMatches != false;
            if (m == null || m.LoadError != null)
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

            if (mediaOk && osOk && route.Lane != Lane.Iso && m.Images.Count > 0
                && !m.Images.Any(i => string.Equals(i.Architecture, d.Architecture, System.StringComparison.OrdinalIgnoreCase)))
                Add("arch", Severity.Stop, $"The media is {m.Images[0].Architecture}; this device is {d.Architecture}",
                    "Its updates and enablement package are for another architecture. Use media built for this one.");

            if (mediaOk && osOk && route.Lane == Lane.Iso)
            {
                if (!m.HasSetupExe)
                    Add("setup", Severity.Stop, "setup.exe missing on media");

                var selection = Routing.SelectImage(m.Images, route.TargetEdition, d.Architecture, d.UiLanguage);
                if (selection.Ok)
                {
                    report.Image = selection.Image;
                    Add("image", Severity.Pass, $"Image {selection.Image}");
                }
                else Add("image", Severity.Stop, "No matching Windows image", selection.Problem);
            }

            if (mediaOk && osOk && route.Lane == Lane.Fast)
                Add("lane", Severity.Info, "Fast lane", "Enablement package now, one restart, then updates and ESU in the background.");

            if (mediaOk && osOk && route.Lane == Lane.FinishOnly && !m.EsuKeyOnMedia && !m.HasUpdatesFor(d.Ubr))
                Add("lane", Severity.Stop, $"Already Windows 10 22H2 at 19045.{d.Ubr}", "Nothing to do: no update on the media is newer, and it has no ESU key.");

            if (mediaOk && osOk && route.Lane != Lane.None)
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
                else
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

            if (o.TempDriveSelected && o.TempDriveRemovable)
                Add("tempdrive", Severity.Stop, $"Temp drive {o.TempDrive}: is removable",
                    "Setup keeps its files there across restarts; a removable drive can be unplugged or get another letter. Choose a fixed drive.");
            else if (o.TempDriveSelected && o.TempDriveFreeBytes < Thresholds.TempDriveMinFreeBytes)
                Add("tempdrive", Severity.Stop, $"Temp drive {o.TempDrive}: has {Text.Gb(o.TempDriveFreeBytes)} free",
                    $"{Text.Gb(Thresholds.TempDriveMinFreeBytes)} needed, or the drive isn't ready.");

            if (d.RebootPendingCbs || d.RebootPendingWu)
                Add("reboot", Severity.Stop, "Restart pending", "Restart the device, then run the checks again.");
            else if (d.PendingFileRename)
                Add("reboot", Severity.Warn, "Pending file rename operations", "Often stale; restart first if Setup fails.");

            if (d.SetupRunning)
                Add("setuprunning", Severity.Stop, "Windows Setup is already running", "Wait for it to finish or restart the device.");

            if (d.HasBattery && !d.OnAc)
                Add("power", Severity.Stop, "Running on battery", "Connect AC power, then run the checks again.");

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

            if (d.Win11 != null)
            {
                var verdict = Win11Rules.Evaluate(d.Win11);
                if (verdict.LikelyEligible)
                    Add("win11", Severity.Warn, "Device likely meets Windows 11 requirements", "Consider Windows 11 instead of Windows 10 22H2 + ESU.");
                else
                    Add("win11", Severity.Info, "Not Windows 11 capable", string.Join("; ", verdict.Missing));
            }

            return report;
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

        private static bool IsRetailOrOem(string channel) =>
            !string.IsNullOrEmpty(channel) && (channel.StartsWith("Retail", System.StringComparison.OrdinalIgnoreCase)
                                               || channel.StartsWith("OEM", System.StringComparison.OrdinalIgnoreCase));
    }

    public static class Text
    {
        public static string Gb(long bytes) => (bytes / (double)Thresholds.GiB).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB";
    }
}
