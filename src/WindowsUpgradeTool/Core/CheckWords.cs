using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// The window's words for a check. Preflight and Win11Rules write for the command line, and readiness.json keeps that
    /// text for scripts, so the window rewords each check by its id and names its own buttons instead of commands. The
    /// numbers and names in a check are read back from its text, because a check from readiness.json has nothing else; a
    /// check whose text isn't recognised (another id, an older version) keeps its own words.
    /// </summary>
    public static class CheckWords
    {
        /// <summary>Every id Preflight and Win11Rules emit. Each has window wording below; a test holds the list to their source.</summary>
        public static readonly string[] Ids =
        {
            "admin", "inprogress", "lock", "os", "oslevel", "edition", "ltsc", "media", "mount", "hash", "target", "arch", "setup", "image",
            "release", "safeguard", "lane", "esu", "prokey", "licence", "kms", "disk", "tempdrive", "reboot", "uptime", "setuprunning", "power", "bitlocker",
            "antivirus", "encryption", "privileges", "services", "leftovers", "syspart", "external", "drivers", "profiles",
            "disk-health", "wmi", "hardware", "win11",
            "tpm", "tpmversion", "uefi", "securebootsupport", "secureboot", "gpt", "cpu", "ram", "storage",
        };

        private const string Esu = "Extended Security Updates (ESU)";

        public static CheckResult For(ReadinessCheck check) =>
            For(new CheckResult(check?.Id, Enum.TryParse(check?.Severity, out Severity s) ? s : Severity.Info, check?.Title, check?.Detail));

        /// <summary>The same check (id and severity, so its fix stays) with the window's title and detail.</summary>
        public static CheckResult For(CheckResult check)
        {
            var words = Words(check.Id ?? "", check.Severity, check.Title ?? "", check.Detail ?? "");
            return words == null ? check : new CheckResult(check.Id, check.Severity, words[0], words[1]);
        }

        private static string[] Words(string id, Severity severity, string title, string detail)
        {
            switch (id)
            {
                case "admin": case "inprogress": case "lock": case "os": case "oslevel": case "setuprunning": case "power": case "hardware":
                    return Device(id, title, detail);
                case "edition": case "ltsc": case "lane": case "prokey": case "licence": case "kms": case "win11":
                    return Route(id, title, detail);
                case "media": case "mount": case "hash": case "target": case "arch": case "setup": case "image": case "release": case "safeguard": case "esu":
                    return Media(id, title, detail);
                case "disk": case "tempdrive": case "reboot": case "uptime": case "bitlocker": case "antivirus": case "encryption":
                    return Setup(id, title, detail);
                case "privileges": case "services": case "leftovers": case "syspart": case "external": case "drivers": case "profiles":
                case "disk-health": case "wmi":
                    return Health(id, title, detail);
                default:
                    return Hardware(id, severity, title, detail);
            }
        }

        /// <summary>A stored UTC time as this computer's clock shows it; anything else as it is.</summary>
        private static string When(string utc) =>
            FinishPlanner.ParseUtc(utc) is DateTime at ? at.ToLocalTime().ToString("d MMMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture) : utc;

        private static string[] Device(string id, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "admin":
                    return title == "Not elevated" ? Say("Not running as administrator", "Close the tool and open it again with Run as administrator.") : null;
                case "inprogress":
                    if (title != "An upgrade is already in progress on this device") return null;
                    int end = detail.IndexOf(" Let it finish", StringComparison.Ordinal);
                    var started = end > 0
                        ? Regex.Replace(Regex.Replace(detail.Substring(0, end), @" \(\w+ lane\)", ""), @"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ", t => When(t.Value)).Replace("Its state.json is unreadable.", "Its progress file can't be read.") + " "
                        : "";
                    return Say(title, started + "Let it finish (its progress shows at the top of the Upgrade page), or go back to the previous Windows. " +
                                      "If it stopped and nothing is running, an IT admin can clear it.");
                case "lock":
                    return (m = Match(detail, @"^(\w+) on (.+?): (.*?)\s*Fix the cause, then remove the lock\.$")) == null ? null
                        : Say(title, $"{StatusText.Label(m.Groups[1].Value)} on {When(m.Groups[2].Value)}: " +
                                     (m.Groups[3].Length > 0 ? m.Groups[3].Value + " " : "") + $"Fix the cause, then use {Fix(CheckFix.RemoveLock)} to try again.");
                case "os":
                    if (title == "Not a Windows client OS")
                        return Say("This isn't Windows for PCs", (m = Match(detail, "'(.*)'")) == null
                            ? "This tool only upgrades Windows 10 PCs."
                            : $"This tool only upgrades Windows 10 PCs; this device runs Windows {m.Groups[1].Value}.");
                    if (title == "Windows 11 detected")
                        return Say("Already on Windows 11", detail.StartsWith("This tool upgrades Windows 10", StringComparison.Ordinal)
                            ? "Nothing to upgrade: Windows 11 gets its new versions from Windows Update." : detail);
                    if (title == "Not Windows 10") return Say(title, "This tool only upgrades Windows 10.");
                    if (title == "Unsupported Windows 10 build") return Say("Newer than Windows 10 22H2", "This device already runs a newer Windows 10 than the tool installs.");
                    if ((m = Match(title, @"^Windows 10 build (\d+)\.\d+ \((.*), (.*)\)$")) != null)
                    {
                        var release = int.TryParse(m.Groups[1].Value, out int build) ? WindowsReleases.Of(build) : null;
                        return Say($"Windows 10{(release == null ? "" : " " + release)}, {Bits(m.Groups[2].Value)}, {m.Groups[3].Value}", "");
                    }
                    return null;
                case "oslevel":
                    if (title.StartsWith("Windows 10 2004 or later", StringComparison.Ordinal))
                        return Say("Too old to go straight to Windows 11",
                            "Upgrade it to Windows 10 22H2 first (choose it at the top of the window), then to Windows 11.");
                    if (title == "September 2021 security update missing")
                        return Say("Windows updates needed first",
                            "Windows 11 needs the September 2021 security update or newer. Install updates from Windows Update, then check again.");
                    return null;
                case "power":
                    return title == "Running on battery" ? Say(title, $"Plug in the charger, then use {Fix(CheckFix.CheckAgain)}.") : null;
                case "hardware":
                    return title != "Hardware not checked" ? null : Say("Windows 11 requirements couldn't be checked",
                        "The tool couldn't read this device's hardware. Check again; if it keeps happening, restart the device.");
                default:
                    // setuprunning: already plain.
                    return null;
            }
        }

        private static string[] Route(string id, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "edition":
                    if ((m = Match(title, @"^Edition '(.*)' not in scope$")) != null)
                        return Say("This edition of Windows isn't supported",
                            $"This device has {m.Groups[1].Value}. The tool upgrades Home, Pro, Enterprise and LTSC only.");
                    // Without the comma: a readiness.json from 3.41 or older.
                    if ((m = Match(title, @"^(\S+) → (\S+?),? (\S+|Windows .+)$")) == null) return null;
                    string from = Edition(m.Groups[1].Value), to = Edition(m.Groups[2].Value), release = m.Groups[3].Value;
                    if (release.StartsWith("Windows 10 ", StringComparison.Ordinal)) release = release.Substring("Windows 10 ".Length);
                    var already = detail.StartsWith("Already 22H2", StringComparison.Ordinal);
                    return Say(from != to ? $"{from} becomes {to} {release}" : already ? $"{from}, already on {release}" : $"{from} stays {to}, moves to {release}", Way(detail));
                case "ltsc":
                    return title.IndexOf(" is still supported until ", StringComparison.Ordinal) < 0 ? null : Say(title, detail.IndexOf("Windows 11", StringComparison.Ordinal) >= 0
                        ? "Upgrading moves it to Windows 11 Enterprise, which gets a new version every year instead."
                        : $"Upgrading moves it to Enterprise 22H2, which needs paid {Esu} to keep getting security updates.");
                case "lane":
                    if (title == "Fast lane")
                        return Say("Quick upgrade, one restart", $"A small update switches it to 22H2; the newest updates and {Esu} follow in the background.");
                    if (title.StartsWith("Already Windows 10 22H2", StringComparison.Ordinal))
                        return Say("Already on Windows 10 22H2", $"Nothing to do: the media has no newer updates and no {Esu} key.");
                    return null;
                case "prokey":
                    if (title == "Pro product key required")
                        return Say("Pro key needed", $"This Home device becomes Pro: use {Fix(CheckFix.EnterKey)} to type its Pro product key.");
                    if (title == "Pro key format invalid")
                        return Say("The Pro key doesn't look right", "A product key is 25 letters and digits: XXXXX-XXXXX-XXXXX-XXXXX-XXXXX.");
                    if (title.StartsWith("Pro key ", StringComparison.Ordinal)) return Say(title, "Windows checks it during the upgrade.");
                    return null;
                case "licence":
                    return !title.EndsWith(" licence will be replaced", StringComparison.Ordinal) ? null : Say("This device's own Windows licence will be replaced", "After the upgrade, Windows activates on the company network instead.");
                case "kms":
                    if ((m = Match(title, "^KMS host (.*)$")) != null) return Say("Activation server found", m.Groups[1].Value);
                    if (title == "No KMS host reachable") return Say("Can't reach the activation server", "Windows activates once on the company network or VPN.");
                    return null;
                case "win11":
                    if (title == "Device likely meets Windows 11 requirements")
                        return Say("This device can probably run Windows 11",
                            "Consider Windows 11 (at the top of the window) instead of Windows 10 with paid security updates.");
                    if (title == "Not Windows 11 capable")
                        return Say("This device can't run Windows 11", "It lacks " + string.Join("; ", detail.Split(new[] { "; " }, StringSplitOptions.None)
                            .Select(p => p == "64-bit OS" ? "64-bit Windows" : p == "supported CPU generation" ? "a newer processor" : p)) + ".");
                    return null;
                default:
                    return null;
            }
        }

        /// <summary>How the device is upgraded, from Routing's summary.</summary>
        private static string Way(string summary)
        {
            if (summary.StartsWith("Already 22H2", StringComparison.Ordinal)) return $"Already on 22H2: only the newest updates and {Esu} are added.";
            if (summary.StartsWith("Fast lane", StringComparison.Ordinal)) return "Quick upgrade: a small update switches it to 22H2.";
            if (summary.IndexOf("technician's Pro key", StringComparison.Ordinal) >= 0)
                return "Windows Setup upgrades it with the Pro key entered on the Upgrade page.";
            if (summary.IndexOf("KMS client key", StringComparison.Ordinal) >= 0) return "Windows Setup upgrades it; Windows then activates on the company network.";
            return summary;
        }

        private static string[] Media(string id, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "media":
                    return title != "Installation media not usable" ? null : Say("The installation media can't be used",
                        detail.Length == 0 || detail.StartsWith("Pass /ISO", StringComparison.Ordinal) ? "Choose a Windows ISO or media folder." : detail);
                case "mount":
                    return title != "Windows can't mount the ISO" ? null : Say("Windows can't open the ISO on this device",
                        $"{detail} {Fix(CheckFix.Repair)} checks and repairs Windows, then tries again.");
                case "hash":
                    switch (title)
                    {
                        case "ISO hash doesn't match its manifest":
                            return Say("The ISO is damaged or incomplete", "It changed after it was built, or wasn't copied completely. Copy it again.");
                        case "ISO hash verified":
                            return Say("ISO checked: complete and unchanged", (m = Match(detail, @"^\d+\.\d+, built (.+?), (\d+) updates$")) == null
                                ? detail : $"Built {m.Groups[1].Value}, with {m.Groups[2].Value} updates.");
                        case "Media folder not verified":
                            return Say("The media folder can't be checked for damage",
                                "Only an ISO made with Build ISO, with its .manifest.json file beside it, can be checked.");
                        case "ISO not verified":
                            return Say("The ISO can't be checked for damage", "It wasn't made with Build ISO, or was copied without the .manifest.json file beside it.");
                        default:
                            return null;
                    }
                case "target":
                    var media = Match(title, "^The media is (.+), the target is (.+)$");
                    m = Match(detail, @"^Choose (.+) media, or change this device's target to (.+)\.$");
                    return media == null || m == null ? null
                        : Say($"The media is for {media.Groups[1].Value}, not {media.Groups[2].Value}",
                            $"Choose {m.Groups[1].Value} media, or pick {m.Groups[2].Value} at the top of the window.");
                case "arch":
                    return (m = Match(title, "^The media is (.+); this device is (.+)$")) == null ? null
                        : Say($"The media is for {Bits(m.Groups[1].Value)} devices; this one is {Bits(m.Groups[2].Value)}",
                            "Its updates are for another kind of processor. Choose media made for this device.");
                case "setup":
                    return title != "setup.exe missing on media" ? null : Say("Windows Setup is missing from the media", "Choose complete Windows installation media.");
                case "image":
                    if ((m = Match(title, @"^Image #\d+ (\S+) (\S+) 10\.0\.(\d+)\.\d+ (.*)$")) != null)
                        return Say($"The media has {WindowsReleases.Name(int.Parse(m.Groups[3].Value))} {Edition(m.Groups[1].Value)}, " +
                                   $"{Bits(m.Groups[2].Value)}, {m.Groups[4].Value}", "");
                    return title == "No matching Windows image" ? Say("The media has no matching Windows", Image(detail)) : null;
                case "safeguard":
                    return (m = Match(detail, "^Safeguard (.+?): ")) == null ? null
                        : Say(title, $"There's a known problem with its hardware, drivers or apps (safeguard hold {m.Groups[1].Value}). The upgrade isn't stopped: look the number up on Microsoft's Windows release health page first.");
                case "esu":
                    return EsuWords(title, detail);
                default:
                    // release: already plain.
                    return null;
            }
        }

        /// <summary>Why the media's images don't fit, from Routing.SelectImage's problem.</summary>
        private static string Image(string problem)
        {
            Match m;
            if ((m = Match(problem, @"^Media has no (\S+) image \(found: (.*)\)\.$")) != null)
                return $"It has no {Edition(m.Groups[1].Value)} edition (it has {List(m.Groups[2].Value, Edition)}). Choose media with {Edition(m.Groups[1].Value)}.";
            if ((m = Match(problem, @"^Media is (.+), the device is (\S+); in-place upgrade can't change architecture\.$")) != null)
                return $"It's for {List(m.Groups[1].Value, Bits)} devices; this one is {Bits(m.Groups[2].Value)}. Choose media made for this device.";
            if ((m = Match(problem, @"^Media default language (.+) doesn't match the device UI language (\S+); apps and settings would be lost\.$")) != null)
                return $"Its language is {m.Groups[1].Value} and this device's is {m.Groups[2].Value}, so apps and settings would be lost. Choose media in {m.Groups[2].Value}.";
            if ((m = Match(problem, @"^Media languages .+ don't say which is the default;.* Use media whose default language is (\S+)\.$")) != null)
                return $"It doesn't say which language it's in, so apps and settings could be lost. Choose media in {m.Groups[1].Value}.";
            return problem;
        }

        private static string[] EsuWords(string title, string detail)
        {
            Match m;
            if (title == "No ESU key on media")
                return Say($"No {Esu} key on the media", "ESU isn't turned on after the upgrade. Add the keys to the ISO in Build ISO.");
            if (title == "ESU can't be applied yet")
                return Say($"{Esu} can't start yet",
                    "The device needs newer Windows updates first, and the media has none. Add updates in Build ISO, or install them from Windows Update after the upgrade.");
            if (title == "Microsoft activation servers unreachable")
                return Say("Can't reach Microsoft's activation servers", $"{Esu} turn on once the device reaches them; it tries every hour after the upgrade.");
            if ((m = Match(title, @"^ESU keys on media cover Year 1–(\d+); Year (\d+) is in effect$")) != null)
                return Say($"The ESU keys on the media end with year {m.Groups[1].Value}; year {m.Groups[2].Value} has begun",
                    "The device won't get this year's Extended Security Updates. Add this year's key to the ISO in Build ISO.");
            if ((m = Match(title, @"^ESU keys on media \(Year 1–(\d+)\)$")) != null)
                return Say($"{Esu} keys on the media, year 1–{m.Groups[1].Value}", "Turned on after the upgrade, so the device keeps getting security updates.");
            return null;
        }

        private static string[] Setup(string id, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "disk":
                    return title.StartsWith("Not enough free space", StringComparison.Ordinal)
                        ? Say(title, $"Use {Fix(CheckFix.FreeUpSpace)} to make room on C:. Setup's temporary files go on another drive inside this device automatically once one has 20 GB free.") : null;
                case "tempdrive":
                    if ((m = Match(title, "^Temp drive (.+?): is removable$")) != null)
                        return Say($"The drive for temporary files ({m.Groups[1].Value}:) is removable",
                            $"Windows Setup keeps files there across restarts, and it could be unplugged. Use {Fix(CheckFix.ChooseTempDrive)} to pick a drive inside this device.");
                    if ((m = Match(title, "^Temp drive (.+?): isn't a local disk$")) != null)
                        return Say($"The drive for temporary files ({m.Groups[1].Value}:) isn't inside this device",
                            $"Windows Setup keeps files there across restarts. Use {Fix(CheckFix.ChooseTempDrive)} to pick a drive inside this device.");
                    if ((m = Match(title, "^Temp drive (.+?): has (.+) free$")) != null)
                        return Say($"The drive for temporary files ({m.Groups[1].Value}:) has only {m.Groups[2].Value} free",
                            (detail.Length > 0 ? detail + " " : "") + $"Use {Fix(CheckFix.ChooseTempDrive)} to pick another.");
                    return null;
                case "reboot":
                    if (title == "Restart pending")
                    {
                        int cut = detail.IndexOf(". Restart the device", StringComparison.Ordinal);
                        var lead = detail.StartsWith("Windows ", StringComparison.Ordinal) && cut > 0
                            ? detail.Substring(0, cut + 1)
                            : "Windows is waiting for a restart.";
                        return Say("Restart needed", $"{lead} Use {Fix(CheckFix.Restart)}, then check again.");
                    }
                    if (title == "Pending file rename operations") return Say("Windows has file changes waiting for a restart", "The upgrade might fail while they wait. Restart first if you can; if they're back after every restart, security software is usually adding them.");
                    if (title == "Restart before upgrading" && (m = Match(detail, @"^The device should restart first: (.+?)\.( The repair before Setup asks for it\.)?$")) != null)
                        return Say(title, $"{Capital(m.Groups[1].Value)}. Use {Fix(CheckFix.Restart)} first.");
                    return null;
                case "uptime":
                    return (m = Match(title, @"^Running for (\d+) days since the last restart$")) == null ? null
                        : Say($"Not restarted for {m.Groups[1].Value} days", "Restart before the upgrade if you can. Shutting down doesn't count when Fast Startup is on.");
                case "bitlocker":
                    return title != "BitLocker is on" ? null : Say(title, "The upgrade pauses it and turns it back on afterwards.");
                case "antivirus":
                    return (m = Match(title, "^Third-party antivirus: (.*)$")) == null ? null
                        : Say($"Another antivirus is installed: {m.Groups[1].Value}",
                            "Turn it off or remove it for the upgrade if you can: it's a common reason an upgrade is undone.");
                case "encryption":
                    if (title.StartsWith("Disk encrypted by ", StringComparison.Ordinal))
                        return Say(title, "Without its driver the device may not start during the upgrade. " +
                                          $"{Fix(CheckFix.ChooseDrivers)} with the vendor's driver folder, or decrypt the disk first.");
                    return (m = Match(title, "^(.*) driver passed to Setup$")) == null ? null : Say($"{m.Groups[1].Value} driver added to the upgrade", detail);
                default:
                    return null;
            }
        }

        private static string[] Health(string id, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "privileges":
                    return (m = Match(title, "^Administrators lack rights Setup uses: (.*)$")) == null ? null
                        : Say("Administrators are missing rights Windows Setup uses",
                            $"A company policy removed them ({m.Groups[1].Value}). That's fine when the media is on this device; " +
                            "from a network share, the upgrade's repair step offers to give them back.");
                case "services":
                    return (m = Match(title, "^Services Setup needs are disabled: (.*)$")) == null ? null
                        : Say($"Services Windows Setup needs are turned off: {m.Groups[1].Value}",
                            "The upgrade turns them back on first; a company policy may turn them off again later.");
                case "leftovers":
                    return (m = Match(detail, @"^(.*)\. The repair before Setup keeps their Setup logs and removes them\.$")) == null ? null
                        : Say(title, $"{m.Groups[1].Value}. The upgrade keeps their logs and removes them first.");
                case "syspart":
                    if ((m = Match(title, @"^The system partition has (\d+) MB free$")) == null) return null;
                    return Say($"The hidden system partition has only {m.Groups[1].Value} MB free",
                        detail.IndexOf("boot manager's fonts", StringComparison.Ordinal) >= 0
                            ? "The upgrade can fail on it; its repair step frees space there first."
                            : "The upgrade can fail on it. An IT admin needs to free space there (Microsoft's steps for error 0x800F0922).");
                case "external":
                    return !title.StartsWith("External drives connected: ", StringComparison.Ordinal) ? null : Say(title, "Unplug them for the upgrade: it can fail on them, and drives may get other letters.");
                case "drivers":
                    return !title.StartsWith("Devices with driver problems: ", StringComparison.Ordinal) ? null : Say(title, "Update or remove their drivers first: a failing driver is the most common reason an upgrade is undone.");
                case "profiles":
                    return (m = Match(detail, @"^(.*)\. Setup's migration of users can fail on them; fix them by hand\.$")) == null ? null
                        : Say(title, $"{m.Groups[1].Value}. The upgrade can fail on them; an IT admin needs to fix them first.");
                case "wmi":
                    return (m = Match(title, "^WMI doesn't answer for (.*)$")) == null ? null
                        : Say($"Windows can't report on {m.Groups[1].Value}", "Its reporting service (WMI) is damaged and the automatic repair didn't fix it. The log says what was tried.");
                case "disk-health":
                    return title != "The system disk reports problems (SMART)" ? null : Say("The system disk may fail soon", detail);
                default:
                    return null;
            }
        }

        private static string[] Hardware(string id, Severity severity, string title, string detail)
        {
            Match m;
            switch (id)
            {
                case "tpm":
                    switch (title)
                    {
                        case "TPM state unknown":
                            return Say("Couldn't read the security chip (TPM)", "Windows didn't answer. Windows 11 needs TPM 2.0, and the upgrade stops without it.");
                        case "No TPM found":
                            return Say("No security chip (TPM) found", "Windows 11 needs TPM 2.0. Most devices from 2016 on have one that's turned off: " +
                                $"{Fix(CheckFix.EnableTpm)} switches it on where the vendor allows; otherwise turn it on in the firmware settings.");
                        case "TPM version unknown":
                            return Say("Security chip (TPM) version unknown", "Windows 11 needs TPM 2.0, and the upgrade stops without it.");
                        case "TPM 2.0 is turned off":
                            return Say("The security chip (TPM 2.0) is turned off", $"{Fix(CheckFix.EnableTpm)} switches it on; someone may need to confirm at the next start.");
                        case "TPM 2.0 isn't ready":
                            return Say("The security chip (TPM 2.0) isn't ready", $"Windows hasn't set it up yet. {Fix(CheckFix.EnableTpm)} prepares it.");
                        case "TPM 2.0":
                            return Say("Security chip: TPM 2.0", detail);
                        default:
                            return null;
                    }
                case "tpmversion":
                    return (m = Match(title, @"^TPM (\d+)\.x, not 2\.0$")) == null ? null
                        : Say("The security chip is an older version, not TPM 2.0",
                            "Windows 11 needs TPM 2.0. A firmware update from the vendor may fix this; otherwise the device stays on Windows 10.");
                case "uefi":
                    return title != "Legacy BIOS boot" ? null : Say("The device starts in the old BIOS mode", $"Windows 11 needs UEFI mode. {Fix(CheckFix.ConvertToGpt)} switches it on models the " +
                                                                         "vendor's tools support; otherwise an IT admin switches it by hand.");
                case "secureboot":
                    if (title == "Secure Boot is off")
                        return Say(title, $"Windows 11 doesn't need it on, but it's safer: {Fix(CheckFix.EnableSecureBoot)} switches it on.");
                    if (title == "UEFI, Secure Boot on") return Say("Secure Boot is on", detail);
                    if (title == "UEFI, Secure Boot supported") return Say("Secure Boot is supported", detail);
                    return null;
                case "gpt":
                    if (title == "System disk partition style unknown")
                        return Say("Couldn't read the system disk's layout", "Windows didn't answer. Windows 11 needs the newer GPT layout.");
                    if (title == "System disk is MBR")
                        return Say("The system disk uses the old MBR layout",
                            $"Windows 11 needs GPT. {Fix(CheckFix.ConvertToGpt)} converts it and keeps all files, after checking the device can switch to UEFI.");
                    return null;
                case "cpu":
                    if (severity == Severity.Pass) return Say(title, "");
                    return (m = Match(detail, @"^Needs (.*)\. No setting changes this\.$")) == null ? null
                        : Say(title, "Needs " + string.Join("; ", m.Groups[1].Value.Split(new[] { "; " }, StringSplitOptions.None).Select(Cpu).Distinct()) +
                                     ". No setting changes this: the device stays on Windows 10.");
                case "storage":
                    if ((m = Match(title, "^C: is (.+)$")) == null || severity == Severity.Pass) return null;
                    return severity == Severity.Stop
                        ? Say($"C: is too small for Windows 11 ({m.Groups[1].Value})",
                            "Windows 11 needs 64 GB. An IT admin can enlarge C: if the disk has room; otherwise the device stays on Windows 10.")
                        : Say($"C: is only just big enough for Windows 11 ({m.Groups[1].Value})",
                            "If the upgrade stops for lack of space, an IT admin can enlarge C:.");
                default:
                    // securebootsupport and ram: already plain.
                    return null;
            }
        }

        private static string Cpu(string need)
        {
            if (need.StartsWith("a supported processor generation", StringComparison.Ordinal)) return "a newer processor";
            if (need.StartsWith("SSE4.2", StringComparison.Ordinal)) return "a newer processor";
            return need;
        }

        private static string[] Say(string title, string detail) => new[] { title, detail ?? "" };

        private static Match Match(string text, string pattern)
        {
            var m = Regex.Match(text, pattern, RegexOptions.Singleline);
            return m.Success ? m : null;
        }

        private static string Fix(CheckFix fix) => CheckFixes.Label(fix);

        private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

        private static string List(string items, Func<string, string> name) =>
            string.Join(", ", items.Split(new[] { ", " }, StringSplitOptions.None).Select(name));

        private static string Edition(string editionId)
        {
            switch (editionId)
            {
                case "Core": return "Home";
                case "Professional": return "Pro";
                case "EnterpriseS": return "LTSC";
                default: return editionId;
            }
        }

        private static string Bits(string architecture)
        {
            switch ((architecture ?? "").ToLowerInvariant())
            {
                case "x64": case "amd64": return "64-bit";
                case "x86": return "32-bit";
                case "arm64": return "ARM";
                default: return architecture;
            }
        }
    }
}
