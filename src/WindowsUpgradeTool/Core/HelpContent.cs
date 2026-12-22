using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public enum HelpKind { Text, Steps, Tip, Caution, Example, Terms }

    /// <summary>
    /// One block of a help topic. In <see cref="Text"/> and <see cref="Items"/>, a button or label of the window is written
    /// in square brackets ("[Upgrade Now…]"): the help shows it in bold, and a test checks the window really has it.
    /// </summary>
    public sealed class HelpBlock
    {
        public HelpKind Kind { get; set; }
        public string Text { get; set; }
        /// <summary>Steps: one per item. Terms: "Word|What it means".</summary>
        public string[] Items { get; set; } = new string[0];
        /// <summary>Example: which sample the help window draws (<see cref="HelpContent.ExampleKeys"/>).</summary>
        public string Example { get; set; }
    }

    /// <summary>One stop of Show Me: on <see cref="Page"/>, the control named <see cref="Target"/> is pointed at.</summary>
    public sealed class TourStop
    {
        public string Page { get; set; }
        public string Target { get; set; }
        public string Text { get; set; }
    }

    public sealed class HelpTopic
    {
        public string Id { get; set; }
        public string Section { get; set; }
        public string Title { get; set; }
        public string Summary { get; set; }
        public HelpBlock[] Blocks { get; set; } = new HelpBlock[0];
        public TourStop[] Tour { get; set; } = new TourStop[0];
        public string[] Related { get; set; } = new string[0];

        /// <summary>Everything a search can match, in lower case.</summary>
        public string Searchable() =>
            string.Join(" ", new[] { Title, Summary, Section }.Concat(Blocks.SelectMany(b => new[] { b.Text }.Concat(b.Items)))
                .Where(s => s != null)).ToLowerInvariant();
    }

    /// <summary>
    /// The tool's built-in help, for people who don't know Windows' insides: what each page is for, what to do, what the
    /// symbols and words mean, and what to do when something goes wrong. Show Me points at the window itself rather than at
    /// pictures of it, so it can't go out of date; what only shows while something runs is drawn as an example.
    /// </summary>
    public static class HelpContent
    {
        public const string GettingStarted = "Getting Started", ThisDevice = "Upgrade", AfterUpgrade = "After the Upgrade",
            Esu = "Updates", ResultsSection = "Results", BuildIso = "Build ISO", MaintenanceSection = "Maintenance", SettingsSection = "Settings and Updates", Problems = "Logs and Problems",
            ForIt = "For IT", Words = "Words";

        public static readonly string[] Sections = { GettingStarted, ThisDevice, AfterUpgrade, Esu, ResultsSection, BuildIso, MaintenanceSection, SettingsSection, Problems, ForIt, Words };

        /// <summary>The samples the help window draws, for what Show Me can't point at because it only shows at certain times.</summary>
        public static readonly string[] ExampleKeys = { "symbols", "progress", "confirm", "failed", "commandline" };

        private static HelpBlock P(string text) => new HelpBlock { Kind = HelpKind.Text, Text = text };
        private static HelpBlock Steps(params string[] items) => new HelpBlock { Kind = HelpKind.Steps, Items = items };
        private static HelpBlock Tip(string text) => new HelpBlock { Kind = HelpKind.Tip, Text = text };
        private static HelpBlock Caution(string text) => new HelpBlock { Kind = HelpKind.Caution, Text = text };
        private static HelpBlock Example(string key, string caption) => new HelpBlock { Kind = HelpKind.Example, Example = key, Text = caption };
        private static HelpBlock Terms(params string[] items) => new HelpBlock { Kind = HelpKind.Terms, Items = items };
        private static TourStop Stop(string page, string target, string text) => new TourStop { Page = page, Target = target, Text = text };

        public static readonly IReadOnlyList<HelpTopic> Topics = new List<HelpTopic>
        {
            // ---- Getting Started ----
            new HelpTopic
            {
                Id = "welcome", Section = GettingStarted, Title = "What this tool does",
                Summary = "It moves a Windows 10 computer to a supported Windows, keeping its apps, files and settings.",
                Blocks = new[]
                {
                    P("Windows 10 no longer gets free security updates. This tool upgrades a computer to one of two versions:"),
                    Steps("Windows 10 22H2 with Extended Security Updates (ESU): Windows 10 with paid security updates, purchased per year.",
                          "Windows 11, for computers whose hardware supports it. Any version can be used, from the latest to an older one your organisation has standardised on."),
                    P("It's an in-place upgrade: apps, files and settings are kept. The tool checks the device, applies fixes, runs Windows Setup, then installs the latest updates and activates Windows and ESU."),
                    P("IT prepares the installation media once, on the [Build ISO] page, and puts it where computers can reach it. Each computer then only needs [Upgrade Now…]."),
                    Tip("Press F1 anywhere in the tool to open the help for what you're looking at. [Show Me] points at the real buttons in the window."),
                },
                Related = new[] { "ways", "window", "upgrade" },
            },
            new HelpTopic
            {
                Id = "window", Section = GettingStarted, Title = "Find your way around the window",
                Summary = "Pages on the left, page options at the top, and a progress card on every page while a task runs.",
                Blocks = new[]
                {
                    Steps("[Upgrade]: upgrade this computer, or select [Another Device] at the top to upgrade remote devices.",
                          "[Updates]: a computer already on Windows 10 22H2 gets ESU and the newest updates, without an upgrade.",
                          "[Results]: the result and logs of every computer, whichever way it was upgraded or updated.",
                          "[Build ISO]: for IT. Makes the installation media with all the updates and keys, and deploys it.",
                          "[Maintenance]: clean up, repair, free up space, roll back, restart devices, and export logs — locally or in bulk.",
                          "[Settings] ([Ctrl+,]): general defaults, updates and upgrades, remote runs, and branding. [About]: version, updates and links.",
                          "While something runs, a progress card stays at the top of pages, with its steps, the time so far and [Open Log]."),
                },
                Tour = new[]
                {
                    Stop("Device", "NavDevice", "Upgrade: check and upgrade computers."),
                    Stop("Device", "BoxWhere", "Select this device or a remote one."),
                    Stop("Device", "BoxTarget", "Select the Windows version to upgrade to."),
                    Stop("Device", "HeroDevice", "The upgrade itself: what it does, this computer, the installation media, and the Upgrade Now button."),
                    Stop("Device", "NavEsu", "Updates: ESU and the newest updates for a computer already on Windows 10 22H2."),
                    Stop("Device", "NavResults", "Results: the status and logs of every computer."),
                    Stop("Device", "NavBuild", "Build ISO: for IT, to make and deploy the installation media."),
                    Stop("Device", "NavMaint", "Maintenance: clean up, repair, roll back, restart devices, and export logs."),
                    Stop("Device", "NavSettings", "Settings: general defaults, updates and upgrades, remote runs, and branding (Ctrl+,)."),
                    Stop("Device", "BtnHelp", "Help. F1 opens the topic for the current page."),
                    Stop("Device", "NavAbout", "About: version, updates and links."),
                },
                Related = new[] { "symbols", "upgrade" },
            },
            new HelpTopic
            {
                Id = "symbols", Section = GettingStarted, Title = "What the symbols mean",
                Summary = "Green: OK. Orange: warning. Red: must be fixed. Blue: action needed.",
                Blocks = new[]
                {
                    Example("symbols", "The symbols the tool uses, everywhere it shows a status."),
                    P("A spinning circle means work in progress without a known percentage. A filling circle shows the progress of a step."),
                },
                Related = new[] { "readiness", "while-running" },
            },

            // ---- Upgrade ----
            new HelpTopic
            {
                Id = "upgrade", Section = ThisDevice, Title = "Upgrade this computer",
                Summary = "Select the Windows version, check the installation media, then choose Upgrade Now.",
                Blocks = new[]
                {
                    Steps("At the top, choose [Windows 10] (Windows 10 22H2 with ESU) or [Windows 11]. If you're not sure, ask IT; Windows 10 with ESU is the default.",
                          "Check the installation media under the upgrade. IT usually puts it next to the tool, and the tool finds it. If it says None chosen, use [Choose Media…].",
                          "Save your work and close your apps.",
                          "Choose [Upgrade Now…]. The tool reuses a current successful device check, or runs the checks and shows anything that needs fixing.",
                          "Read the summary that opens, then choose [Upgrade].",
                          "Leave the computer on and plugged in. The tool applies fixes and prepares the device. Windows Setup often runs for an hour or more.",
                          "When Setup is ready, the computer restarts, two or three times. Then you sign in to the new Windows as usual."),
                    Caution("Back up important files before you start. Setup keeps apps and files and rolls back if it fails, but it doesn't replace a backup."),
                    P("After the last restart, the tool keeps working in the background: it installs the newest updates and activates Windows and ESU. Turn on [Use online updates] to download newer updates from Microsoft using the [Target release] from [Settings] › Updates & Upgrades; otherwise only the updates in [Installation Media] are used. It may restart the computer once more for the updates, by default only when no user is signed in."),
                },
                Tour = new[]
                {
                    Stop("Device", "BoxTarget", "Select the Windows version: Windows 10 with ESU, or Windows 11."),
                    Stop("Device", "BtnChangeMedia", "The installation media the upgrade uses. Choose another ISO here if IT gave you one."),
                    Stop("Device", "BtnUpgrade", "Upgrade Now shows a summary and starts when you confirm."),
                    Stop("Device", "BtnCheckOnly", "Re-run Checks checks readiness again; it takes seconds and changes nothing."),
                },
                Related = new[] { "choose-windows", "confirm", "while-running", "after-upgrade" },
            },
            new HelpTopic
            {
                Id = "choose-windows", Section = ThisDevice, Title = "Windows 10 with ESU, or Windows 11?",
                Summary = "Windows 11 if the hardware supports it and IT approves; otherwise Windows 10 with paid security updates.",
                Blocks = new[]
                {
                    P("[Windows 10 22H2 with ESU] keeps Windows 10. Extended Security Updates are bought one year at a time, for up to three years: Year 1 from 14 October 2025, Year 2 from 14 October 2026, Year 3 from 13 October 2027. IT adds the keys; the tool activates them."),
                    P("[Windows 11]: the version depends on the installation media. 26H2 gets free updates until October 2028 (Pro) and October 2029 (Enterprise). The checks warn if a version no longer gets updates, or if Microsoft holds it back on this computer (safeguard hold). The computer needs a TPM 2.0 chip, Secure Boot and a supported processor; the checks say if something is missing, and some of it can be turned on."),
                    Tip("When a Windows 10 computer could run Windows 11, the checks say so, as a reminder to consider it."),
                },
                Related = new[] { "esu", "windows11-prepare" },
            },
            new HelpTopic
            {
                Id = "readiness", Section = ThisDevice, Title = "Readiness: what the checks found",
                Summary = "Review readiness, run fresh checks, or choose how the upgrade starts.",
                Blocks = new[]
                {
                    P("Readiness is organised into three sections: [Action Required], [System Information] (including the [Results Path]), and [Passed Checks]. The checks take seconds and change nothing."),
                    Steps("A red problem must be fixed first. Many have a button next to them that fixes it, for example [Free Up Space…] or [Restart…].",
                          "An orange warning doesn't block the upgrade.",
                          "Passed checks are collapsed; [Show] lists them.",
                          "[Re-run Checks] checks everything again from both check lists. [Check Failed Again] checks only what failed, after you've fixed it. [Free Up Space…] does it automatically when it's done."),
                    P("Upgrade Now reuses a current successful check for this device and media. Choose [Skip checks for this upgrade] to go straight to Setup; settings are still fixed first. For a full system repair, open [Maintenance]."),
                    P("If only free space, battery, a pending restart, the temp drive or the upgrade lock failed, [Upgrade Anyway…] upgrades without fixing them. The upgrade may fail because of them."),
                    P("For Windows 11 there is also [Run Scan]: Windows Setup's own compatibility scan. It takes about 20 minutes, changes nothing, and finds what only Setup knows, such as apps that would stop working."),
                    Tip("If Setup's warnings stopped an upgrade and IT says they don't apply, [Upgrade Anyway…] continues past them."),
                },
                Tour = new[]
                {
                    Stop("Device", "BtnCheckOnly", "Re-run Checks runs the readiness checks again (or Check Failed Again when issues exist)."),
                    Stop("Device", "RowScan", "Windows 11 only: Setup's own compatibility scan."),
                    Stop("Device", "RowPassed", "The checks that passed. Show lists them, and Re-run Checks is available here too."),
                },
                Related = new[] { "symbols", "not-enough-space", "restart-pending", "setup-warnings" },
            },
            new HelpTopic
            {
                Id = "media", Section = ThisDevice, Title = "The installation media (the ISO)",
                Summary = "One file with Windows and its updates. IT makes it; the tool usually finds it automatically.",
                Blocks = new[]
                {
                    P("The upgrade needs Windows' installation media: an ISO file. IT builds it on the [Build ISO] page, with the newest updates and, for Windows 10, the ESU keys beside it. It sits in a deployment folder next to the tool, on a share or a USB stick."),
                    P("Under the upgrade, the tool shows which media it will use, whether it was made with Build ISO, and whether ESU keys are beside it. [Choose Media…] picks another one."),
                    Tip("A stock ISO from Microsoft works too, but it has no updates or ESU keys: the computer then downloads more afterwards and ESU isn't activated."),
                },
                Tour = new[] { Stop("Device", "BtnChangeMedia", "The media the upgrade will use. Change it here.") },
                Related = new[] { "build", "deploy" },
            },
            new HelpTopic
            {
                Id = "confirm", Section = ThisDevice, Title = "Before the upgrade starts",
                Summary = "Upgrade Now shows a summary first. Nothing changes until you choose Upgrade.",
                Blocks = new[]
                {
                    Example("confirm", "What the summary looks like (the details differ per computer)."),
                    P("It shows the Windows version, the estimated time, what is kept and how security updates continue. [Technical Details] shows what IT may ask for."),
                    P("[Restart automatically when Setup is ready] lets the computer restart on its own, after a one-minute countdown you can stop. Without it, the tool asks you."),
                },
                Related = new[] { "upgrade", "restarts" },
            },
            new HelpTopic
            {
                Id = "while-running", Section = ThisDevice, Title = "While something runs",
                Summary = "A progress card stays at the top: the step, how far it is, the time so far, and the log.",
                Blocks = new[]
                {
                    Example("progress", "The progress card while updates install (an example)."),
                    Steps("The circle fills as the step progresses; when it can't measure, it turns.",
                          "The list of steps shows what's done, what runs now and what's next, with the time each took.",
                          "Under the bar: the time so far and, while Windows works on updates, when it last showed activity.",
                          "[Open Log] shows everything that happens, as it happens.",
                          "[Cancel] stops at a safe point. Some work can't be stopped halfway, such as installing an update on this Windows; Cancel then waits for it."),
                    P("When it's finished, the card says how it ended. [Done] closes it."),
                    Tip("Large updates can run for many minutes without visible activity. Leave the computer on and plugged in."),
                },
                Related = new[] { "symbols", "logs", "upgrade-failed" },
            },
            new HelpTopic
            {
                Id = "restarts", Section = ThisDevice, Title = "Restarts",
                Summary = "The upgrade needs several restarts. The tool asks, or counts down from a minute if you allowed it.",
                Blocks = new[]
                {
                    P("When Setup is ready, the card asks to restart. [Restart Now] restarts; [Not Now] leaves it for later (the upgrade finishes at the next restart). With the countdown, [Not Now] stops it."),
                    P("A repair, or Windows itself, can also need a restart before the upgrade. The tool opens and goes on when an administrator signs in afterwards; repairs that worked aren't repeated. After 3 days it no longer goes on."),
                    P("After the upgrade, the background stage may restart once more for updates. By default it waits until no user is signed in; IT can change that when building the ISO."),
                },
                Related = new[] { "restart-pending", "after-upgrade" },
            },
            new HelpTopic
            {
                Id = "maintenance", Section = MaintenanceSection, Title = "Maintenance and Bulk Actions",
                Summary = "Clean up, repair, free up space, roll back, restart devices, and export logs — locally or in bulk.",
                Blocks = new[]
                {
                    P("Open [Maintenance] under Tools for local tools on [This Device], or select [Another Device] to run bulk maintenance across multiple computers."),
                    Steps("[Post-Install Cleanup] ([Run Cleanup…]): deletes Windows.old, cached and downloaded ISOs, setup leftovers, and update cache.",
                          "[Repair Windows] ([Repair Windows…]): runs DISM component store health repair and System File Checker (SFC). Up to an hour; it may need a restart.",
                          "[Free Up Space] ([Free Up Space…]): clears update cache, cached ISOs, and temporary files while keeping Windows.old.",
                          "[Roll Back…] returns to the previous Windows installation if available; [Remove…] deletes Windows.old permanently.",
                          "[Open Log] reads what happened, [Export Logs…] saves logs into one .zip file, and [Open Location…] opens the [Results Path] folder."),
                    P("Under [Another Device], pick one of four bulk actions: [Post-Install Cleanup], [Repair Windows], [Restart Devices], or [Collect Logs]. Add computers manually, choose [Import CSV…], or choose [Load from Results…], then use [Check Connectivity] to inspect reachability, OS, free space, and pending restarts."),
                    P("Quick Select chips — [All Needing Cleanup], [All Needing Restart], [All Failed], [All Reachable], and [None] — select matching devices in one click."),
                    Tip("When Windows can't mount the ISO because the computer is at fault, [Upgrade Now…] runs the full repair first, up to an hour, and tries again."),
                    P("The log records every repair: what was found, what was tried, and what worked or failed."),
                },
                Tour = new[]
                {
                    Stop("Maintenance", "BtnMaintPostCleanup", "Post-Install Cleanup: removes Windows.old, cached and downloaded ISOs, setup leftovers, and update cache."),
                    Stop("Maintenance", "BtnMaintRepair", "Repair Windows: DISM health repair and SFC. Up to an hour, may need a restart."),
                    Stop("Maintenance", "BtnMaintFreeUp", "Free Up Space: clears caches and temporary files while keeping Windows.old."),
                    Stop("Maintenance", "BtnMaintGoBack", "Roll Back: returns to the previous Windows installation."),
                    Stop("Maintenance", "BtnMaintRemoveOld", "Remove: permanently deletes Windows.old."),
                    Stop("Maintenance", "BtnMaintLog", "Open Log reads what happened."),
                    Stop("Maintenance", "BtnMaintExport", "Export Logs saves everything IT needs in one file."),
                    Stop("Maintenance", "BtnMaintOpenResults", "Open Location opens the Results Path folder."),
                    Stop("Maintenance", "RadBulkCleanup", "Bulk actions under Another Device: Post-Install Cleanup, Repair Windows, Restart Devices, or Collect Logs."),
                    Stop("Maintenance", "BtnBulkImportCsv", "Import CSV adds target computers from a file."),
                    Stop("Maintenance", "BtnQuickCleanup", "Quick Select chooses matching devices after checking connectivity or loading from Results."),
                },
                Related = new[] { "logs", "export-logs", "not-enough-space", "previous-windows" },
            },
            new HelpTopic
            {
                Id = "remote", Section = ThisDevice, Title = "Upgrade or update a remote device",
                Summary = "Enter or import computer names, check connectivity, and follow progress here.",
                Blocks = new[]
                {
                    Steps("On [Upgrade] or [Updates], select [Another Device].",
                          "Enter a computer name or IP, paste a CSV list, or choose [Import CSV…].",
                          "Choose [Check Connectivity] to check reachability, OS version, free space, and pending restarts in parallel.",
                          "Under [Credentials], choose [Current Account] or [Alternate Account]. Check [Installation Media] (or [Update Media]), [Use online updates], and [Results Path]. Under [Run Overrides], adjust pilot wave, restart, checks, or a Pro product key for Home devices.",
                          "Choose [Upgrade Now…] (or [Update to Latest…] / [Update from Media…]). When a run is already active, the button becomes [Follow Upgrade] or [Follow Update]; when waiting for reboot, it becomes [Restart Now]."),
                    P("The tool follows the device through its restarts until updates and activation are complete, then collects its results and logs. You can close the window: the run continues, and the results are collected the next time you open the tool."),
                    P("Each restart usually takes less than an hour. If a device stays offline for longer, it's marked [No contact, check the device] here and under Results. It may be stuck, turned off or waiting for input."),
                    P("The device must be domain-joined and online, with File and Printer Sharing (TCP 445) allowed and administrative shares enabled. You need administrator rights on it."),
                },
                Tour = new[]
                {
                    Stop("Remote", "BoxWhere", "Select Another Device."),
                    Stop("Remote", "TxtRemoteName", "Add a computer name, IP address, or paste a CSV list."),
                    Stop("Remote", "BtnRemoteImportCsv", "Import computer names from a CSV file."),
                    Stop("Remote", "BtnRemoteCheckConn", "Check connectivity and device status in parallel."),
                    Stop("Remote", "SegRemoteAuthAlt", "Switch between Current Account and Alternate Account."),
                    Stop("Remote", "BtnRemote", "Start the run, follow active progress, or restart a device waiting for reboot."),
                    Stop("Remote", "BtnRemoteRefresh", "Update the status of the runs in progress."),
                },
                Related = new[] { "remote-batch", "remote-connect", "ways", "results" },
            },
            new HelpTopic
            {
                Id = "remote-batch", Section = ThisDevice, Title = "Upgrade or update several devices at once",
                Summary = "Add or import devices (run automatically in waves of 50). Pick a custom pilot count or exact pilot devices.",
                Blocks = new[]
                {
                    Steps("On [Upgrade] or [Updates], select [Another Device] and paste names, choose [Import CSV…], or open [Results] and choose [Try Failed Again…].",
                          "Use the pilot checkboxes in the table to select exact pilot devices, or adjust the default pilot wave count (1 to 50) under [Settings] › [Remote].",
                          "Check the installation media or update source, [Credentials], and [Run Overrides].",
                          "Choose [Upgrade Now…] (or Start Pilot) and keep the window open until every device has started."),
                    Terms("Pilot wave|Starts your chosen pilot devices first (default 3, configurable from 1 to 50 under Settings › Remote). The others start when these are ready.",
                          "Waves of 50|More than 50 devices run automatically in consecutive waves of 50.",
                          "Copying|A local ISO is copied to 5 devices at a time. If it's on a share, 20 devices at a time copy it from there.",
                          "Failures|After 3 failures, no more devices are started. Check the logs, then choose [Start the Others] or [Stop…].",
                          "Offline|Offline devices are tried again every 10 minutes, as long as the window is open.",
                          "Restart|Devices restart when no user is signed in. Signed-in users are asked to restart."),
                    Tip("[Stop…] only affects devices that haven't started. Runs already active on a device continue there."),
                },
                Related = new[] { "remote", "remote-connect", "results" },
            },
            new HelpTopic
            {
                Id = "remote-connect", Section = Problems, Title = "Can't connect to a remote device",
                Summary = "The tool checks the name, port 445, sign-in and services, and reports which one failed.",
                Blocks = new[]
                {
                    Terms("Wasn't found|The name can't be resolved. Check the spelling, or use the full DNS name or the IP address.",
                          "Isn't responding|The device may be turned off, asleep, off the network or behind a firewall that blocks this computer.",
                          "Port 445 is closed|The device is online. Allow File and Printer Sharing in its firewall.",
                          "Restarting|The tool waits and starts the upgrade when the device is back online.",
                          "Access denied|The device is online, but the account has no administrator rights, or the password is wrong or expired. Choose [Alternate Account] under [Credentials].",
                          "File sharing is off|Enable the administrative shares (ADMIN$) and start the Server service.",
                          "Blocks remote service access|Files can be copied, but services can't be started remotely. Check policies, the firewall and security software."),
                },
                Related = new[] { "remote", "logs" },
            },
            new HelpTopic
            {
                Id = "windows11-prepare", Section = ThisDevice, Title = "Getting a computer ready for Windows 11",
                Summary = "Windows 11 needs TPM 2.0, Secure Boot and a GPT disk. The tool can turn them on.",
                Blocks = new[]
                {
                    P("When the checks find the TPM or Secure Boot off, or a disk in the older MBR layout, [Prepare for Windows 11…] offers to change it. These are firmware (BIOS) settings, so the computer restarts afterwards, and you run the tool again."),
                    Caution("If the firmware has a setup password, the tool asks for it. It's never saved or logged. Without it, nothing is changed."),
                    P("Some models can't be changed from Windows; then the tool explains what to set in the firmware screen."),
                },
                Related = new[] { "choose-windows", "readiness" },
            },

            // ---- After the Upgrade ----
            new HelpTopic
            {
                Id = "after-upgrade", Section = AfterUpgrade, Title = "What happens after the upgrade",
                Summary = "The tool finishes automatically: updates, activation, and a record of every step.",
                Blocks = new[]
                {
                    P("After the last restart a background task takes over. It installs the newest cumulative and .NET updates, activates Windows and, for Windows 10, ESU. It tries again every hour until everything is done, and may restart once more for the updates."),
                    P("The [Upgrade] page then shows the upgrade history: what happened, when, and what's still pending. [Finish Now] runs the remaining steps straight away."),
                    P("The computer's result is also copied to the results location, so IT sees it under [Results]."),
                },
                Tour = new[] { Stop("Device", "PnlStatus", "This computer's upgrade: how it ended and what happened, step by step.") },
                Related = new[] { "previous-windows", "esu-not-active" },
            },
            new HelpTopic
            {
                Id = "previous-windows", Section = AfterUpgrade, Title = "Roll back, or remove the previous Windows",
                Summary = "For 30 days the old Windows is kept, to roll back to. Remove it once everything works.",
                Blocks = new[]
                {
                    P("After an upgrade, the previous Windows is kept (in C:\\Windows.old) so the computer can roll back to it. The tool keeps it for 30 days."),
                    Steps("[Roll Back…] returns to the previous Windows. Apps and settings changed since are lost; files stay. The computer restarts.",
                          "[Remove…] removes the previous Windows and frees its space. You can't go back afterwards."),
                    P("The tool also asks at the next administrator sign-in whether the computer works as expected, and deletes the previous Windows when you say yes."),
                },
                Tour = new[]
                {
                    Stop("Device", "BtnGoBack", "Roll back to the previous Windows (files stay)."),
                    Stop("Device", "BtnDeleteOld", "Remove the previous Windows once everything works."),
                },
                Related = new[] { "after-upgrade" },
            },
            new HelpTopic
            {
                Id = "lock", Section = AfterUpgrade, Title = "Upgrade Lock",
                Summary = "After a failed or undone upgrade, further upgrades are blocked until the lock is removed.",
                Blocks = new[]
                {
                    P("When an upgrade fails, rolls back or is undone, the tool locks further upgrades on this computer, so that an automated deployment doesn't repeat the same failure."),
                    P("Once the cause is fixed, [Remove Lock…] allows the upgrade again. IT can also run: WindowsUpgradeTool unlock."),
                },
                Tour = new[] { Stop("Device", "BtnRemoveLock", "Remove the lock once the cause is fixed.") },
                Related = new[] { "upgrade-failed" },
            },

            // ---- Updates ----
            new HelpTopic
            {
                Id = "esu", Section = Esu, Title = "Extended Security Updates (ESU)",
                Summary = "Paid security updates that keep Windows 10 safe, one year at a time.",
                Blocks = new[]
                {
                    P("Microsoft sells ESU for Windows 10 22H2 per year: Year 1 from 14 October 2025, Year 2 from 14 October 2026, Year 3 from 13 October 2027. Each year has its own key (a MAK), and every year needs the ones before it."),
                    P("IT adds the keys when building the ISO; they're kept scrambled beside it, never inside. On each computer the tool installs the keys and activates them with Microsoft, after the October 2025 update and the ESU preparation update (KB5072653) are in place."),
                    Tip("Windows 11 needs no ESU."),
                },
                Related = new[] { "esu-page", "esu-not-active", "keep-build-current" },
            },
            new HelpTopic
            {
                Id = "esu-page", Section = Esu, Title = "ESU and updates without an upgrade",
                Summary = "A computer already on Windows 10 22H2 gets ESU and the newest updates here.",
                Blocks = new[]
                {
                    P("The [Updates] page checks this computer and groups results into [Action Required], [System Information] (with per-year [ESU Licenses] rows and [Results Path]), and [Passed Checks]. The card at the top shows the exact target build and month."),
                    Steps("Check [Update Media] (for ESU keys and offline updates); choose [Choose Media…] to pick another Windows 10 build or [Clear] to reset.",
                          "Use [Use online updates] to switch between downloading from Microsoft (including .NET Framework ESU updates when enabled in [Settings]) and using [Update Media] only. The Windows 10 22H2 [Target release] ([Latest available] or a specific month such as 2026-03) is configured once in [Settings] › Updates & Upgrades.",
                          "Review [Action Required] for anything missing or needing attention.",
                          "Choose [Update to Latest…], [Update from Media…], or the pinned month's button. The tool shows live steps as it installs updates and activates ESU.",
                          "If it asks to restart, restart; it continues afterwards automatically."),
                    Tip("The page remembers its last check. It checks again after an update, an upgrade or a restart, once a day, when you change [Use online updates] or [Target release], or when you choose [Re-run Checks]. Select [Another Device] at the top to update remote Windows 10 22H2 devices."),
                },
                Tour = new[]
                {
                    Stop("Esu", "RowEsuOnline", "Use online updates switches between downloading from Microsoft and using Update Media only."),
                    Stop("Esu", "BtnEsuInstall", "Installs what's missing and activates ESU."),
                    Stop("Esu", "BtnEsuCheck", "Re-run Checks refreshes this computer's ESU and update status."),
                    Stop("Esu", "BtnEsuSource", "Choose Media picks the Windows 10 Update Media for keys and offline updates."),
                },
                Related = new[] { "esu", "esu-not-active" },
            },
            new HelpTopic
            {
                Id = "esu-not-active", Section = Esu, Title = "Why ESU isn't active",
                Summary = "No key, a key Microsoft hasn't activated, or Microsoft's activation addresses can't be reached.",
                Blocks = new[]
                {
                    P("Next to a year that isn't active, the tool says why:"),
                    Steps("No key is installed for that year: [Update to Latest…] installs it from the build, or asks you for it.",
                          "The key is installed but not activated: the update activates it. If Microsoft refuses the key, the log has the error code for IT.",
                          "Activation can't reach Microsoft: the tool names each address that's blocked and why (for example a firewall, a proxy, or a proxy that inspects encrypted traffic). IT allows them, or activates by phone with the Installation ID the log records."),
                    P("A year that hasn't started yet needs nothing until it starts."),
                },
                Related = new[] { "esu-page", "logs" },
            },

            new HelpTopic
            {
                Id = "ways", Section = GettingStarted, Title = "Choose how to run upgrades",
                Summary = "Locally, remotely, from a share, from a USB stick or unattended, and where the logs are in each case.",
                Blocks = new[]
                {
                    P("Every device keeps its own logs in C:\\ProgramData\\WindowsUpgradeTool\\Logs, whichever way you run the upgrade. They're lost if the device is reinstalled, so each option also keeps a copy elsewhere:"),
                    Terms("Remotely|For domain-joined devices. Select [Another Device] on the Upgrade page. The tool collects results and logs on your computer when the device finishes, or the next time you open the tool. If you use a server share, the device reports there.",
                          "From a share|For devices on the network with someone to start the upgrade. Run the tool from the deployment share. Results and logs are saved in the share's Results folder.",
                          "From a USB stick|For sites without a network. Results and logs are saved in the Results folder on the stick, and on the share if the build names one. Leave the stick in until the upgrade has finished, or open the tool from it again on that device. They're imported when you plug the stick into your computer and open [Results].",
                          "On the device|For a single device or a test. Without a share or a stick, the logs exist only on that device. The tool reminds you to save a copy.",
                          "Unattended|For ConfigMgr, Intune or scripts. Select a server share before you build the ISO; devices report to it."),
                    Tip("Using more than one option, or more than one computer? Select the same server share under [Results] on each computer. You then have all devices in one list."),
                },
                Related = new[] { "remote", "deploy", "unattended", "results-location" },
            },

            // ---- Results ----
            new HelpTopic
            {
                Id = "results", Section = ResultsSection, Title = "View the results of all computers",
                Summary = "The status, history and logs of every computer, whichever way it was upgraded.",
                Blocks = new[]
                {
                    Steps("Use the buttons at the top to filter: All, [Needs Attention], Ready, [In Progress], [Completed].",
                          "Search for a computer by name.",
                          "Select a computer to see its result, history and logs, and what blocks the upgrade: failed checks, or apps and drivers Windows Setup reports. [Export Logs…] saves the logs in one file.",
                          "Choose [Try Failed Again…] to open [Another Device] with the attention list, or [Update Remotely…] / [Upgrade Remotely…] on an individual device.",
                          "If a run reports nothing for over an hour, it's listed under [Needs Attention]: check the device.",
                          "[Refresh] (F5) reads the results again and collects them from remote devices that have finished.",
                          "[Import Results…] adds the results from another computer or folder. Results on a USB stick are imported automatically. If a computer is in both places, the newer result is kept.",
                          "Point to a computer and choose [Delete…] to remove its results and logs from the list. The logs on the device itself are kept."),
                    Tip("Start with [Needs Attention]: failed upgrades and computers that can't be upgraded yet."),
                },
                Tour = new[]
                {
                    Stop("Results", "SegAll", "Filter by status."),
                    Stop("Results", "BoxSearch", "Search by computer name."),
                    Stop("Results", "BtnResultsRefresh", "Read the results again and collect them from finished devices."),
                    Stop("Results", "BtnAddResults", "Import results from another computer or folder."),
                    Stop("Results", "BtnChangeLocation", "Change where results and logs are kept."),
                },
                Related = new[] { "results-location", "ways", "remote" },
            },
            new HelpTopic
            {
                Id = "results-location", Section = ResultsSection, Title = "Where results and logs are kept",
                Summary = "On this computer, on a server share, or on a USB stick.",
                Blocks = new[]
                {
                    Terms("This computer|The default. Best if you're the only one running upgrades. Remote devices are collected automatically; no share is created.",
                          "A share on a server|Best for teams, or if you run upgrades from more than one computer. Select the same share on each. Devices report to it directly, even when your computer is off.",
                          "USB stick or other folder|Best for sites without a network."),
                    P("To change it, choose [Choose Location…] on the Results page, then [Use This Location]. Existing results are copied to the new location; the originals are kept."),
                    P("[Create a Share on This Computer…] shares a folder from this computer for all devices. When you no longer need it, choose [Remove Share…] on the Results page. Devices can then no longer run the tool from it or report to it. Results are kept unless you choose to delete them."),
                    Caution("Anyone who can read a deployment share can recover the ESU keys stored next to the ISO. Limit read access to the accounts that need it, and remove the share when the rollout is complete."),
                },
                Tour = new[]
                {
                    Stop("ResultsSetup", "RbResultsHere", "Keep results on this computer."),
                    Stop("ResultsSetup", "RbResultsShare", "Keep results on a server share."),
                    Stop("ResultsSetup", "RbResultsFolder", "Keep results on a USB stick or in another folder."),
                },
                Related = new[] { "results", "ways", "deploy" },
            },

            // ---- Build ISO ----
            new HelpTopic
            {
                Id = "build", Section = BuildIso, Title = "Build an ISO for your computers",
                Summary = "For IT: one ISO with Windows, the newest updates and, for Windows 10, the ESU keys beside it.",
                Blocks = new[]
                {
                    Steps("Use the [Configure] / [Current Build] switcher at the top to edit build options or view your existing build.",
                          "Choose [Windows 10 22H2] or [Windows 11 26H2].",
                          "Choose Microsoft's stock ISO for that Windows. For Windows 10 without one, the tool can download Microsoft's public image.",
                          "Choose the editions to keep (Pro, Enterprise or both).",
                          "Windows 10: turn on [Activate ESU after the upgrade] and type each year's key.",
                          "Set [Unattended Restart] behavior and verify the [Results Path].",
                          "Choose the [Output Folder], then [Build ISO]. It downloads the updates from Microsoft and adds them, which can take an hour or more."),
                    P("The result is a deployment folder: the ISO, its settings, the ESU keys (scrambled) and the tool. Put the folder where computers can reach it."),
                    Tip("For Windows 10 22H2 builds, [Target release] is configured once in [Settings] › Updates & Upgrades, where you can pick [Latest available] or pin a specific month (such as 2026-03). Under Updates, [Local Updates Folder] lets you use a folder of updates instead of downloading them, and [Update boot image] prepares the boot image for the bootable stick."),
                },
                Tour = new[]
                {
                    Stop("BuildSetup", "BoxBuildMode", "Switch between Configure and Current Build."),
                    Stop("BuildSetup", "BoxBuildTarget", "Which Windows the ISO is for."),
                    Stop("BuildSetup", "TxtSourceIso", "Microsoft's stock ISO the build starts from."),
                    Stop("BuildSetup", "ChkEsu", "Windows 10: the ESU keys, kept beside the ISO."),
                    Stop("BuildSetup", "CmbRestarts", "Unattended Restart: when computers may restart for updates after the upgrade."),
                    Stop("BuildSetup", "TxtOut", "Output Folder: where the deployment folder is saved."),
                    Stop("BuildSetup", "BtnBuild", "Builds it."),
                },
                Related = new[] { "keep-build-current", "deploy", "media" },
            },
            new HelpTopic
            {
                Id = "keep-build-current", Section = BuildIso, Title = "Keep a build up to date",
                Summary = "Add next year's ESU key or Microsoft's newest updates without building again.",
                Blocks = new[]
                {
                    Steps("ESU keys: [Add Keys…] adds the next year's key; [Edit Keys…] or [Fix Keys…] corrects one. The ISO itself doesn't change.",
                          "ESU updates: [Get Updates…] puts Microsoft's newest updates into the ISO. It's greyed out when the ISO already has them.",
                          "Boot image: [Update Boot Image…], only for the emergency bootable stick."),
                    P("Each row has a symbol: green is up to date, orange needs attention."),
                },
                Tour = new[]
                {
                    Stop("BuildReady", "BtnAddKeys", "The ESU keys beside this ISO."),
                    Stop("BuildReady", "BtnGetUpdates", "Microsoft's newest ESU updates for this ISO."),
                    Stop("BuildReady", "BtnUpdateBoot", "The boot image, for the bootable stick only."),
                },
                Related = new[] { "build", "deploy", "esu" },
            },
            new HelpTopic
            {
                Id = "deploy", Section = BuildIso, Title = "Get the build to your computers",
                Summary = "A share on this computer, an upgrade stick, or, in an emergency, a bootable stick.",
                Blocks = new[]
                {
                    Steps("[Create Share…]: shares the deployment folder from this computer with the right permissions; computers run the tool from it and report to it. [Update Share…] copies a newer build to the same share.",
                          "[Create Stick…]: the tool, its settings, the keys and the ISO on a USB stick. Run WindowsUpgradeTool.exe from the stick on each computer.",
                          "[Create Bootable Stick…]: emergency only, for a clean install when a computer can't upgrade in place. It erases the stick."),
                },
                Tour = new[]
                {
                    Stop("BuildReady", "BtnShareOther", "Share the folder from this computer."),
                    Stop("BuildReady", "BtnCreateStick", "An upgrade stick."),
                    Stop("BuildReady", "BtnBootStick", "The emergency bootable stick."),
                },
                Related = new[] { "build", "results-location" },
            },

            // ---- Settings and Updates ----
            new HelpTopic
            {
                Id = "branding", Section = SettingsSection, Title = "Add your branding",
                Summary = "Use your own company name, tool name, logo, icon, colours and support contact.",
                Blocks = new[]
                {
                    Steps("Open [Settings] ([Ctrl+,]) and select [Branding]. Fill in the fields you need; all of them are optional.",
                          "The other panes configure [General] (update checks, [Results Path], log reminders), Updates & Upgrades (the single [Target release] setting shared by [Updates], [Upgrade] online updates, and [Build ISO], plus [Use online updates] and folder options), and [Remote] (pilot wave count, CSV auto-check, authentication defaults).",
                          "Logo: a wide or square PNG, 72 px high or more. A wide logo shows on its own, a square one with the company name.",
                          "App icon: a square PNG, 256 × 256, for the title bar and taskbar.",
                          "Accent colour: your main colour. The tool makes the shades it needs from it. Dark colour: optional, your brand's own dark colour for text.",
                          "For support, enter a phone number, an email address, a Teams or Slack link or channel, or a web link.",
                          "Check the [Live Preview], then choose [Save Branding]."),
                    P("The name and the contact are shown in the window, in Help, after a failed run and in restart notifications on devices. The [About] page always shows MEM.Zone."),
                    P("Branding is stored in branding.json next to the tool. New shares, USB sticks, builds and remote upgrades include it. Update existing ones to apply a change."),
                    P("[Export…] saves the branding in one file; [Import…] in another copy of the tool reads it. Check it there, then [Save Branding]."),
                },
                Tour = new[]
                {
                    Stop("Settings", "BoxSettingsPane", "Switch between General, Updates & Upgrades, Remote, and Branding."),
                    Stop("Settings", "TxtBrandCompany", "Your company name."),
                    Stop("Settings", "BtnBrandLogo", "Your logo."),
                    Stop("Settings", "TxtBrandPhone", "How users can reach support."),
                    Stop("Settings", "BtnBrandSave", "Save the branding."),
                },
                Related = new[] { "updates", "deploy" },
            },
            new HelpTopic
            {
                Id = "updates", Section = SettingsSection, Title = "Update the tool",
                Summary = "The tool checks GitHub for new versions, verifies them, and installs them only when you confirm.",
                Blocks = new[]
                {
                    Steps("Open [About]. If a new version is available, choose [Update…].",
                          "Read the list of changes since your version, and review the code on GitHub.",
                          "Choose [Update]. The tool downloads and verifies the new version, then replaces itself.",
                          "Choose [Restart Tool]. What's new is then shown on the About page; [Show All] lists earlier versions."),
                    Caution("Review the code before you update. This tool runs with administrator rights."),
                    P("Each release is signed with MEM.Zone's release key. The tool checks that signature, the SHA-256 hash, the size and the version, and the Windows signature if the release has one. If a check fails, the download is deleted and the current version is kept."),
                    P("The check at startup can be turned off under [Settings]. It only requests the latest release from GitHub. Copies that run from a share or a USB stick aren't updated: update the tool where you build, then update the share or the stick."),
                },
                Tour = new[]
                {
                    Stop("About", "BtnUpdateCheck", "Check for a new version."),
                    Stop("Settings", "ChkAutoUpdate", "Turn the check at startup on or off."),
                },
                Related = new[] { "branding", "deploy" },
            },

            // ---- Logs and Problems ----
            new HelpTopic
            {
                Id = "logs", Section = Problems, Title = "Read the log",
                Summary = "Everything the tool and Windows Setup did, readable, with problems marked.",
                Blocks = new[]
                {
                    Steps("[Open Log] opens the log reader. It follows a running task live.",
                          "Choose a log at the top: the tool's own, Windows Setup's, or SetupDiag's analysis of a failed Setup.",
                          "[Problems] shows only errors and warnings; [Go to the first error] jumps to it.",
                          "Select a line to see it whole; error codes are explained in words.",
                          "[Open in Notepad] and [Show in Folder] are there for IT."),
                },
                Tour = new[] { Stop("Maintenance", "BtnMaintLog", "Opens this computer's logs in the log reader.") },
                Related = new[] { "export-logs", "upgrade-failed" },
            },
            new HelpTopic
            {
                Id = "export-logs", Section = Problems, Title = "Send the logs to IT",
                Summary = "Export Logs saves the tool's, Windows Setup's and SetupDiag's logs in one .zip file.",
                Blocks = new[]
                {
                    Steps("Choose [Export Logs…].",
                          "Choose where to save the .zip, for example the desktop.",
                          "Send that file to IT."),
                    P("A failed upgrade also copies Setup's logs to the results location automatically, so IT may already have them."),
                },
                Tour = new[] { Stop("Maintenance", "BtnMaintExport", "Saves all the logs in one file.") },
                Related = new[] { "logs", "upgrade-failed" },
            },
            new HelpTopic
            {
                Id = "upgrade-failed", Section = Problems, Title = "The upgrade didn't finish",
                Summary = "Windows undoes a failed upgrade automatically. Read why, then fix it or send the logs to IT.",
                Blocks = new[]
                {
                    Example("failed", "How a failed run ends (an example)."),
                    Steps("Read the message on the progress card.",
                          "[Open Log] shows the details; Setup's error and SetupDiag's analysis are in the tool's log.",
                          "If it names something you can fix (space, a restart, a device), fix it and try again.",
                          "Otherwise [Export Logs…] and send the file to IT."),
                    P("After a failed upgrade the computer is locked against another try until the lock is removed."),
                },
                Related = new[] { "logs", "export-logs", "lock" },
            },
            new HelpTopic
            {
                Id = "not-enough-space", Section = Problems, Title = "Not enough free space",
                Summary = "Free Up Space removes temporary files; Setup can also use another internal drive.",
                Blocks = new[]
                {
                    Steps("Choose [Free Up Space…]. It removes temporary files, update leftovers and caches, and says how much it freed.",
                          "Empty the Recycle Bin and move large personal files elsewhere if it's still not enough.",
                          "If the computer has a second internal drive, Setup's temporary files go there automatically when C: is short."),
                },
                Tour = new[] { Stop("Maintenance", "BtnMaintFreeUp", "Frees space on this computer.") },
                Related = new[] { "maintenance", "readiness" },
            },
            new HelpTopic
            {
                Id = "restart-pending", Section = Problems, Title = "Restart pending",
                Summary = "Windows has pending changes that need a restart. The upgrade might fail until you restart.",
                Blocks = new[]
                {
                    P("Updates or installed software often leave files to replace at the next restart. Restart first, then upgrade."),
                    P("If the warning comes back after every restart, security software is usually adding them; the upgrade can usually go ahead, but IT may want to look."),
                },
                Related = new[] { "restarts", "readiness" },
            },
            new HelpTopic
            {
                Id = "setup-warnings", Section = Problems, Title = "Setup's warnings stopped the upgrade",
                Summary = "Windows Setup reported a compatibility warning. IT decides whether to continue.",
                Blocks = new[]
                {
                    P("Setup can stop for warnings that can be dismissed, such as an app that may not work. The log names them."),
                    P("If IT says they don't apply, [Upgrade Anyway…] continues past them. Problems that aren't dismissible still stop it."),
                },
                Related = new[] { "readiness", "logs" },
            },

            // ---- For IT ----
            new HelpTopic
            {
                Id = "command-line", Section = ForIt, Title = "Run it from the command line",
                Summary = "Every action has a command, for scripts, ConfigMgr and Intune.",
                Blocks = new[]
                {
                    Example("commandline", "The tool's own description of its commands and switches."),
                    P("check, scan, upgrade, cleanup and patch-iso open the window with those values and run, unless /Silent; the other commands run in the console."),
                },
                Related = new[] { "unattended" },
            },
            new HelpTopic
            {
                Id = "unattended", Section = ForIt, Title = "Deploy with ConfigMgr or Intune",
                Summary = "Run upgrade /Silent /Yes from the deployment share; results come back to it.",
                Blocks = new[]
                {
                    Steps("Build the ISO and share its deployment folder.",
                          "Deploy WindowsUpgradeTool upgrade /ISO <the ISO> /Silent /Yes, as SYSTEM.",
                          "Read the exit code: 0 ok, 1 blocked by checks, 2 failed, 3 error, 4 cancelled, 5 usage, 6 BIOS password needed or refused. Remote upgrades add 8 not found or not responding, 9 port 445 or services blocked, 10 restarting, 11 access denied. A staged upgrade that waits for a restart also returns 3010.",
                          "Monitor the results under [Results]."),
                    P("Restarts after the upgrade follow the build's setting: only while no user is signed in (default), at any time after a two-minute warning, or never."),
                },
                Related = new[] { "command-line", "results", "build" },
            },

            // ---- Words ----
            new HelpTopic
            {
                Id = "glossary", Section = Words, Title = "Glossary",
                Summary = "Technical terms used in the tool.",
                Blocks = new[]
                {
                    Terms("Activation|Proving to Microsoft that Windows (or ESU) is licensed. The tool does it after the upgrade.",
                          "Build|A version of Windows, as numbers: 19045 is Windows 10 22H2; the number after the dot (19045.7807) grows with each update.",
                          "ConfigMgr cache|Where Configuration Manager keeps downloaded software. Free Up Space removes what it no longer needs.",
                          "Cumulative update|Microsoft's monthly update with all fixes so far. Named by month and KB number.",
                          "Deployment folder|The folder a build makes: the ISO, its settings, the ESU keys and the tool.",
                          "ESU|Extended Security Updates: paid security updates for Windows 10, per year.",
                          "Feature update|A new version of Windows, such as 22H2 or 26H2.",
                          "Firmware (BIOS, UEFI)|The computer's own settings, below Windows: TPM and Secure Boot live there.",
                          "GPT and MBR|Two ways a disk is laid out. Windows 11 needs GPT.",
                          "ISO|One file holding Windows' installation media.",
                          "KB number|Microsoft's number for an update, such as KB5136493.",
                          "Log|The record of what the tool and Windows did, for when something needs explaining.",
                          "MAK|The kind of key ESU uses: one key for many computers, activated with Microsoft.",
                          ".NET update|An update for the .NET Framework, which many apps use. It comes as two files: one for .NET 3.5 and 4.8, one for 4.8.1.",
                          "Post-upgrade stage|The background task that finishes after the upgrade: updates, activation, ESU.",
                          "Previous Windows (Windows.old)|The old Windows, kept for 30 days to go back to.",
                          "Readiness checks|The checks before an upgrade: what would make it fail.",
                          "Results location|Where every computer reports its checks and upgrade, shown under Results.",
                          "Secure Boot|A firmware setting that lets only trusted software start. Windows 11 needs it.",
                          "Setup|Windows' own installer, which does the upgrade.",
                          "SetupDiag|Microsoft's tool that reads Setup's logs after a failure and says why.",
                          "TPM|A security chip Windows 11 needs (version 2.0).",
                          "Upgrade in place|Installing the new Windows over the old one, keeping apps, files and settings.",
                          "Upgrade Lock|What stops another upgrade after one failed, until it's removed."),
                },
                Related = new[] { "symbols", "welcome" },
            },
        };

        public static HelpTopic For(string id) => Topics.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Topics[0];

        /// <summary>Topics with every word of <paramref name="query"/>, the ones with it in the title first.</summary>
        public static List<HelpTopic> Search(string query)
        {
            var words = (query ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0) return Topics.ToList();
            return Topics.Where(t => words.All(w => t.Searchable().Contains(w)))
                .OrderByDescending(t => words.Count(w => t.Title.ToLowerInvariant().Contains(w))).ToList();
        }
    }
}
