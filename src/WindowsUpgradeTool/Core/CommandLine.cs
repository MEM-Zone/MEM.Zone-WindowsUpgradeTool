using System;
using System.Collections.Generic;
using System.Globalization;

namespace WindowsUpgradeTool.Core
{
    public enum Command { Help, Check, Scan, Upgrade, Finish, RegisterFinish, Rollback, Cleanup, PatchIso, Confirm, GoBack, Unlock, Share, Stick, BootStick, ExportLogs, PrepareWin11, UpdateBoot, WriteIso, UpdateIso, Repair, Esu, Unshare, Update,
        /// <summary>Internal: goes on with the run a restart interrupted (resume.json); the resume task starts it.</summary>
        Resume,
        /// <summary>The window's name for a run on another device (Options.Computer); never parsed.</summary>
        Remote,
        /// <summary>Restart one or more remote devices (RemoteRun).</summary>
        RemoteRestart }

    public static class ExitCode
    {
        public const int Ok = 0;
        public const int Blocked = 1;
        public const int Failed = 2;
        public const int Error = 3;
        public const int Cancelled = 4;
        public const int Usage = 5;
        /// <summary>prepare-win11: the firmware has a password and none was given (or it was refused); nothing was changed.</summary>
        public const int BiosPasswordNeeded = 6;
        /// <summary>prepare-win11: only the firmware's own settings can make the change (Secure Boot on an unsupported model).</summary>
        public const int FirmwareSetupNeeded = 7;
        /// <summary>/Computer: the name isn't known or nothing answers; nothing was started there.</summary>
        public const int DeviceNoAnswer = 8;
        /// <summary>/Computer: the device is on, but port 445, its admin shares or its service manager isn't open to this computer.</summary>
        public const int DevicePortsClosed = 9;
        public const int DeviceRestarting = 10;
        public const int DeviceAccessDenied = 11;
        public const int RestartRequired = 3010;
    }

    public sealed class Options
    {
        public Command Command { get; set; } = Command.Help;
        public string Iso { get; set; }
        public string ProKey { get; set; }
        public string TempDrive { get; set; }
        /// <summary>Folder with a third-party disk encryption driver for Setup (/ReflectDrivers).</summary>
        public string ReflectDrivers { get; set; }
        /// <summary>Drive letter of the stick for stick and boot-stick.</summary>
        public string Drive { get; set; }
        public string ShareName { get; set; }
        public bool IgnoreWarnings { get; set; }
        public bool Yes { get; set; }
        /// <summary>boot-stick: also add this PC's boot manager signed with Windows UEFI CA 2023 (bcdboot /bootex, KB5025885).</summary>
        public bool BootEx { get; set; }
        /// <summary>patch-iso: also service boot.wim, for the bootable stick.</summary>
        public bool BootImage { get; set; }
        public bool NoRestart { get; set; }
        public string Out { get; set; }
        public string MsuFolder { get; set; }
        public bool NoCatalog { get; set; }
        /// <summary>upgrade: download newer updates from the Microsoft Update Catalog to stage for post-upgrade installation.</summary>
        public bool OnlineUpdates { get; set; }
        /// <summary>Target Windows 10 22H2 cumulative update month (YYYY-MM, 2025-10 or later) for upgrade (/OnlineUpdates), esu, patch-iso and update-iso.</summary>
        public string UpdateMonth { get; set; }
        public bool NoDotNet { get; set; }
        public bool Esu { get; set; }
        public int EsuYear { get; set; }
        /// <summary>upgrade: Setup starts without the repair before it.</summary>
        public bool SkipRepair { get; set; }
        public bool SkipChecks { get; set; }
        /// <summary>check / scan / prepare-win11: run the checks even when a passing result is cached from this session.</summary>
        public bool ForceCheck { get; set; }
        /// <summary>check / scan / upgrade: run on this device instead, over its admin share (RemoteRun).</summary>
        public string Computer { get; set; }
        /// <summary>/Computer with several names: no test on the first few devices.</summary>
        public bool AllAtOnce { get; set; }
        /// <summary>/Computer: connect to the device as this account (DOMAIN\user or user@domain) instead of the one running the tool.</summary>
        public string RemoteUser { get; set; }
        /// <summary>RemoteUser's password: typed at a hidden prompt or in the window, never on the command line or in a log.</summary>
        public string RemotePassword { get; set; }
        /// <summary>
        /// The window's Follow: shows a remote run already going, on Computer, or here when this device is the one
        /// running it. No command-line switch.
        /// </summary>
        public bool WatchRemote { get; set; }
        /// <summary>
        /// The window's Restart Now: restarts Computer through the tool and follows it if an upgrade is underway.
        /// No command-line switch.
        /// </summary>
        public bool RestartRemote { get; set; }
        /// <summary>upgrade: upgrade even when the checks PreflightReport.Ignorable names fail; the others still block.</summary>
        public bool IgnoreFailedChecks { get; set; }
        /// <summary>
        /// check from the window's Check Failed Again: these checks' probes run again, the other facts come from the window's
        /// last full check. No command-line switch: a new process has no earlier check to build on.
        /// </summary>
        public IList<string> Recheck { get; set; }
        /// <summary>
        /// upgrade from the window's Upgrade Anyway: an earlier run's lock doesn't stop the checks, and it's removed only once
        /// the upgrade is confirmed, so cancelling leaves it in place. No command-line switch.
        /// </summary>
        public bool PassLock { get; set; }
        /// <summary>This run goes on after the restart its repairs needed. No command-line switch: resume.json says so.</summary>
        public bool Resumed { get; set; }
        /// <summary>The upgrade's confirmation was accepted, in this run or before the restart.</summary>
        public bool Confirmed { get; set; }
        /// <summary>The window: the device isn't restarted by itself when Setup is ready.</summary>
        public bool HoldRestart { get; set; }
        /// <summary>update-iso /Esu: the keys typed replace the ones beside the ISO instead of adding years to them.</summary>
        public bool ReplaceKeys { get; set; }
        /// <summary>update-iso: swap the newest ESU updates into the ISO.</summary>
        public bool Updates { get; set; }
        public string ResultShare { get; set; }
        /// <summary>Suppress reporting to a result share named in the ISO's manifest when a launcher collects results locally.</summary>
        public bool NoResultShare { get; set; }
        /// <summary>/Computer from the window: the folder its Results page reads when that isn't a share. What's fetched from the device goes there too.</summary>
        public string ResultsCopyTo { get; set; }
        /// <summary>unshare: also delete the devices' results and logs in the shared folder.</summary>
        public bool DeleteResults { get; set; }
        /// <summary>cleanup: also remove Windows.old and Setup's rollback files.</summary>
        public bool IncludeRollback { get; set; }
        /// <summary>update from the window: the release its sheet showed, so what's installed is what was agreed to.</summary>
        public UpdateManifest Release { get; set; }
        /// <summary>RestartPolicy written into the ISO for the post-upgrade stage.</summary>
        public string Restarts { get; set; }
        public bool Silent { get; set; }
        /// <summary>Image editions patch-iso keeps (EditionId); null keeps Professional and Enterprise.</summary>
        public List<string> Editions { get; set; }
        /// <summary>patch-iso without a stock ISO: Microsoft's public 22H2 business image, as a last resort.</summary>
        public bool FromMicrosoft { get; set; }
        /// <summary>Language and architecture of that image; default the PC's UI language and architecture.</summary>
        public string Language { get; set; }
        public string Arch { get; set; }
        /// <summary>
        /// /Target: what check, scan and upgrade move the device to (null: Windows 10). patch-iso follows its media, and a
        /// /Target there only asserts what the media must be.
        /// </summary>
        public Target? Target { get; set; }
        /// <summary>prepare-win11 /Fix: what to change; None only reports.</summary>
        public PrereqFix Fix { get; set; }
        /// <summary>prepare-win11: the firmware password. Never logged, never stored; masked in the logged command line.</summary>
        public string BiosPassword { get; set; }
        /// <summary>
        /// ESU MAKs typed in the window, never read from the command line: for patch-iso Year 1 first, for update-iso the years
        /// after those beside the ISO.
        /// </summary>
        public List<string> EsuMaks { get; set; }
        public string Error { get; set; }

        public Options Clone()
        {
            var copy = (Options)MemberwiseClone();
            if (Recheck != null) copy.Recheck = new List<string>(Recheck);
            if (Editions != null) copy.Editions = new List<string>(Editions);
            if (EsuMaks != null) copy.EsuMaks = new List<string>(EsuMaks);
            return copy;
        }
    }

    public static class CommandLine
    {
        public const string Usage =
@"Windows Upgrade Tool — upgrade Windows 10 devices in place to Windows 10 22H2 (then patch, activate KMS and ESU) or
to Windows 11 (then patch and activate KMS).
Without arguments it opens the window. check, scan, upgrade, repair, cleanup and patch-iso open it with those values and run,
unless /Silent; the other commands run in the console.

Usage:
  WindowsUpgradeTool check   /ISO <iso|folder> [/Target Win10|Win11] [/ProKey <key>] [/TempDrive <X>]
  WindowsUpgradeTool scan    /ISO <iso|folder> /Target Win11 [/ProKey <key>] [/TempDrive <X>] [/IgnoreWarnings]
                             [/ReflectDrivers <folder>]                   Windows 11 compatibility scan, no changes
  WindowsUpgradeTool upgrade /ISO <iso|folder> [/Target Win10|Win11] [/ProKey <key>] [/TempDrive <X>] [/IgnoreWarnings]
                             [/ReflectDrivers <folder>] [/SkipChecks | /ForceCheck] [/IgnoreFailedChecks] [/SkipRepair]
                             [/OnlineUpdates [/UpdateMonth YYYY-MM] [/NoDotNet]] [/Yes] [/NoRestart]
  WindowsUpgradeTool check|scan|upgrade|esu|cleanup|confirm|repair ... /Computer <name>[,<name>...] [/User <DOMAIN\user>] [/AllAtOnce]
                                                                          Run it on other devices from here (see /Computer)
  WindowsUpgradeTool repair  [/TempDrive <X>] [/Yes] [/NoRestart]                The repair the upgrade runs before Setup, on its own
  WindowsUpgradeTool esu     [/ISO <built iso>] [/EsuYear 1|2|3] [/UpdateMonth YYYY-MM] [/NoCatalog] [/NoDotNet] [/Yes] [/NoRestart]
                                                                          A Windows 10 22H2 device: install and activate ESU and the
                                                                          newest updates, no upgrade. Keys and updates from the build
                                                                          (/ISO, or one beside the tool); otherwise the keys are asked
                                                                          for and the updates downloaded from Microsoft. Microsoft's
                                                                          updates are used when newer, unless /NoCatalog
  WindowsUpgradeTool prepare-win11 [/Fix Tpm|SecureBoot|Gpt|All] [/BiosPassword <password>] [/Yes] [/NoRestart]
                                                                          Check the Windows 11 hardware requirements; with /Fix,
                                                                          turn on the TPM and Secure Boot and convert the disk to GPT
  WindowsUpgradeTool finish                                               Run pending post-upgrade steps now
  WindowsUpgradeTool cleanup [/IncludeRollback]                           Free space before upgrading (Start-WindowsCleanup profile)
  WindowsUpgradeTool confirm [/Yes]                                       Confirm the upgrade: remove Windows.old and Setup's rollback files
  WindowsUpgradeTool go-back /Yes                                         Undo the upgrade within the rollback window; the device restarts
  WindowsUpgradeTool unlock                                               Allow the upgrade again after a failed, rolled-back or undone run
  WindowsUpgradeTool export-logs /Out <file.zip>                          Setup, SetupDiag and tool logs of this device in one .zip
  WindowsUpgradeTool share [/ISO <built iso>] [/Out <folder>] [/ShareName <name>]
                                                                          Share a results folder, or with /ISO the deployment folder,
                                                                          from this computer (default C:\WindowsUpgradeTool as
                                                                          WindowsUpgradeTool$); devices report to its Results folder
  WindowsUpgradeTool unshare /ShareName <name> [/DeleteResults] [/Yes]    Stop sharing a folder this tool shared; the results and logs
                                                                          in it stay, unless /DeleteResults
  WindowsUpgradeTool update [/Yes]                                        Update this tool from its GitHub releases, after checking the
                                                                          release's signature and SHA-256
  WindowsUpgradeTool stick /ISO <built iso> /Drive <X>                    Copy the deployment folder to a USB stick (not bootable)
  WindowsUpgradeTool boot-stick /ISO <iso> /Drive <X> [/BootEx] [/Yes]    Emergency only: erase the stick and make it boot Windows Setup
  WindowsUpgradeTool update-boot /ISO <built iso>                          Service a built ISO's boot image only, for the bootable stick
  WindowsUpgradeTool write-iso /ISO <media folder>                         Write the media folder a build kept as its ISO, without building again
  WindowsUpgradeTool update-iso /ISO <built iso> [/Esu [/EsuYear 1|2|3] [/ReplaceKeys]] [/Updates [/UpdateMonth YYYY-MM] [/MsuFolder <folder>] [/NoCatalog] [/NoDotNet]]
                                                                          Windows 10: add the next years' ESU keys beside a built
                                                                          ISO, and swap the newest ESU updates into it, without
                                                                          building it again
  WindowsUpgradeTool patch-iso /ISO <stock 22H2 or 26H2 ISO> | /FromMicrosoft [/Language <xx-xx>] [/Arch x64|x86]
                               /Out <folder> [/Target Win10|Win11] [/Editions Pro,Enterprise] [/UpdateMonth YYYY-MM] [/MsuFolder <folder>] [/NoCatalog]
                               [/NoDotNet] [/BootImage] [/Esu [/EsuYear 1|2|3]] [/ResultShare <\\server\share>] [/Restarts <policy>]

  /Target         What check, scan and upgrade move this device to: Win10 (default: Windows 10 22H2 with ESU) or Win11
                  (any Windows 11 version, as the media has it: full-media upgrade, Home becomes Pro; no ESU).
                  The media must match: an image of build 22000 or later is Windows 11 media. Windows 11 Setup runs with
                  /EULA accept, so choosing Win11 accepts Microsoft's license terms for the device. patch-iso follows its
                  ISO; /Target there only checks the ISO is what you expect.
  /Fix            prepare-win11: what to change, one or more of Tpm, SecureBoot, Gpt (comma-separated) or All. Without
                  /Fix it only reports. Dell, HP and Lenovo firmware settings are read first and changed through the
                  vendor's WMI; otherwise Windows' own TPM request, or a restart into the firmware screen for Secure Boot
                  when you choose it. Gpt converts with MBR2GPT only when this model's firmware can be switched to UEFI
                  from Windows (HP 2019 models; Dell with Dell Command | Configure, downloaded from Dell when missing);
                  it suspends BitLocker for 3 restarts first. Run prepare-win11 again after each restart.
  /BiosPassword   prepare-win11: the firmware's setup (admin, supervisor) password, when one is set. Never logged or
                  stored. Without it, a device that has one is left unchanged (exit code 6).

  /ProKey         Pro key for Home devices. Prompted (hidden) when omitted.
  /TempDrive      Drive letter for Setup's temporary files. Without it, when C: is short, the internal fixed drive with
                  the most free space is used (USB disks never).
  /IgnoreWarnings Passes /Compat IgnoreWarning (dismissible compatibility messages only).
  /ReflectDrivers Folder with a third-party disk encryption driver (.inf) for Setup; get it from the vendor.
  /SkipChecks     upgrade: skip the checks and the long repair scans. Settings are still fixed and old upgrade files
                  removed. Setup still runs its own compatibility check.
  /ForceCheck     check, scan, upgrade, repair or prepare-win11: run fresh checks even when a passing result is cached.
  /IgnoreFailedChecks
                  upgrade: upgrade even if these checks fail: free space, battery, pending restart, temp drive, upgrade
                  lock. The upgrade may fail because of them. Other failed checks still stop it.
  /SkipRepair     upgrade: start Setup without the repair before it. The repair restarts a device with file replacements
                  waiting or C: marked for a disk check; turns disabled services Setup needs back on; removes earlier upgrade attempts'
                  folders (keeping their Setup logs) and a full EFI partition's boot fonts; checks the WMI repository; then
                  checks the file system (chkdsk) first, runs cleanup's caches, checks and cleans the component store (DISM)
                  and checks system files (SFC). Rights a
                  policy took from Administrators are offered back to someone at the device, never with /Yes. A restart it
                  needs ends the run (3010). Started at the device, the run goes on when an administrator signs in; started
                  with /Computer, at startup. A deployment runs the upgrade again. The long scans run once a day at most.
                  check, scan and upgrade repair WMI and disabled services by themselves, and run the whole repair when they
                  keep Windows from mounting the ISO. The log has each cause, what was tried and what worked.
  /Computer       check, scan, upgrade, esu, cleanup, confirm, repair: run on that device instead, unattended as SYSTEM, and follow it here. It needs a
                  domain-joined device with its admin shares (ADMIN$, C$), File and Printer Sharing (445), this account an
                  administrator there, and an elevated prompt here. An ISO on this computer is copied to the device first
                  (not again while the same one is there); one on a \\server\share is read by the device's computer account,
                  as is /ReflectDrivers, which must be on a share. Its logs are copied
                  to this computer under ProgramData\WindowsUpgradeTool\Remote\<name>, before the device restarts. The device
                  reports to /ResultShare, else the ISO's result share. Without one, nothing is shared: this computer fetches its
                  results and logs into ProgramData\WindowsUpgradeTool\Results (another folder: /ResultShare D:\Results) when it's
                  done, or the next time the tool opens here. Before anything is copied, the device's name, port 445, sign-in and
                  service manager are checked (exit codes 8 to 11). When its upgrade is staged, it offers to restart the device now, with a 2-minute
                  warning to whoever is signed in there; with /Yes the device restarts by its own policy.
                  Several names, separated by commas (up to 50), run side by side and always unattended: 5 devices copy the ISO
                  at a time, or 20 when it's on a share. The first 3 go ahead as a test, the others start when these are ready.
                  After 3 failures no more are started. Devices that are offline are tried again every 10 minutes while others run.
                  It ends with a line for each device and the worst exit code. From a file: /Computer ((Get-Content pcs.txt) -join ',')
  /AllAtOnce      /Computer with several names: don't wait for the first 3 devices.
  /User           /Computer: connect to the device as this account (DOMAIN\user or user@domain); its password is asked
                  for. Like runas /netonly: only the connection to the device uses it. It must be an administrator there.
  /Silent         No window: run in this console, or unattended (ConfigMgr, Intune).
  /Yes            Don't ask for confirmation.
  /NoRestart      Don't offer to restart when the upgrade is staged.
  /FromMicrosoft  Last resort without a stock ISO: Microsoft's public Windows 10 22H2 business image (build 19045.3803,
                  December 2023, about 4 GB), verified and patched like any ISO. Default language and architecture: this PC's.
                  Windows 10 only: Microsoft publishes no Windows 11 26H2 image to download.
  /Editions       Images to keep: Pro (also for Home devices), Enterprise (also for LTSB/LTSC) or both (default).
  /Esu            Prompts (hidden) for the ESU MAKs of Year 1 up to /EsuYear (default: the current year) and stores
                  them scrambled beside the ISO (<iso>.esu.dat), never inside it. ESU is cumulative: every year needs the
                  earlier ones. Windows 10 media only. update-iso: prompts only for the years after the keys already
                  beside the ISO, up to /EsuYear (default: the current year); the ISO itself isn't touched.
  /Updates        update-iso: the newest ESU cumulative and .NET updates replace the ISO's, which is written again. They
                  never go into the image (devices install them once ESU is activated), so no image is serviced. From
                  /MsuFolder only the cumulative update is taken, unless the folder's updates.json names a LatestDotNet.
  /ResultShare    Share where each device copies result.json, readiness.json and its logs (share\COMPUTERNAME).
                  patch-iso puts it in the ISO; check, scan and upgrade use it instead of the ISO's.
                  Default: a Results folder next to the exe the tool was started from. Started from a USB stick, the stick's
                  Results folder gets a copy as well. The device always keeps its own logs in ProgramData\WindowsUpgradeTool\Logs.
  /NoResultShare  Don't copy results or logs to a result share named in the ISO's manifest (used by launchers that collect
                  results locally).
  /IncludeRollback
                  cleanup: also remove Windows.old and Setup's previous Windows rollback installation.
  /Restarts       When devices restart automatically for the updates after the upgrade: WhenSignedOut (default,
                  only while no user is signed in), AnyTime (2-minute warning) or Never.
  /MsuFolder      A folder of .msu packages, for networks without the Catalog. Windows 11: one cumulative update with its
                  checkpoints and nothing else, as Microsoft requires; the Catalog, when reachable, confirms the checkpoints.
  /BootImage      patch-iso: also service the boot image (boot.wim) as Microsoft's media script does, for the bootable
                  stick on devices with Secure Boot's boot manager changes (KB5025885). Setup's setup.exe then comes from
                  it too, as in Microsoft's script. About 20 minutes more. update-boot does it later for a built ISO.
  /BootEx        boot-stick: also add this PC's boot manager signed with Windows UEFI CA 2023 (KB5025885), for devices
                  with Secure Boot's 2023 certificate; devices without it don't start such a stick.
  /NoCatalog      Don't download from the Microsoft Update Catalog; use /MsuFolder only. esu: only the build's updates.
  /OnlineUpdates  upgrade: download newer updates from the Microsoft Update Catalog and stage them for post-upgrade
                  installation (Win10: optional /UpdateMonth pin; Win11: latest available).
  /UpdateMonth    Pin Windows 10 22H2 cumulative and .NET updates to a specific month (YYYY-MM, 2025-10 or later) for
                  upgrade /OnlineUpdates, esu, patch-iso and update-iso. Cannot be used with /NoCatalog or Windows 11.

Exit codes: 0 ok, 1 blocked by checks, 2 failed, 3 error, 4 cancelled, 5 usage, 6 BIOS password needed or refused
(prepare-win11), 7 change it in the firmware settings (prepare-win11), 3010 restart required. /Computer, nothing started
there: 8 unknown name or no answer, 9 on but port 445, file sharing or services closed, 10 restarting, 11 access denied.";

        public static Options Parse(string[] args)
        {
            var o = new Options();
            int i = 0;
            if (args.Length > 0 && !IsSwitch(args[0]))
            {
                if (!TryCommand(args[0], out var command)) return Fail(o, $"Unknown command '{args[0]}'.");
                o.Command = command;
                i = 1;
            }
            else if (args.Length > 0)
            {
                o.Command = Command.Check;
            }

            for (; i < args.Length; i++)
            {
                var a = args[i];
                if (!IsSwitch(a)) return Fail(o, $"Unexpected argument '{a}'.");
                var name = a.TrimStart('/', '-').ToLowerInvariant();
                switch (name)
                {
                    case "iso": if (!Value(args, ref i, out var iso)) return Missing(o, a); o.Iso = iso; break;
                    case "prokey": if (!Value(args, ref i, out var key)) return Missing(o, a); o.ProKey = key; break;
                    case "tempdrive":
                        if (!Value(args, ref i, out var drive)) return Missing(o, a);
                        drive = drive.TrimEnd(':', '\\');
                        if (drive.Length != 1 || !char.IsLetter(drive[0])) return Fail(o, "/TempDrive expects a drive letter, e.g. D.");
                        o.TempDrive = drive.ToUpperInvariant();
                        break;
                    case "ignorewarnings": o.IgnoreWarnings = true; break;
                    case "skipchecks": o.SkipChecks = true; break;
                    case "ignorefailedchecks": o.IgnoreFailedChecks = true; break;
                    case "allatonce": o.AllAtOnce = true; break;
                    case "computer": if (!Value(args, ref i, out var computer)) return Missing(o, a); o.Computer = computer; break;
                    case "user": if (!Value(args, ref i, out var user)) return Missing(o, a); o.RemoteUser = user.Trim(); break;
                    case "forcecheck": o.ForceCheck = true; break;
                    case "skiprepair": o.SkipRepair = true; break;
                    case "drive":
                        if (!Value(args, ref i, out var letter)) return Missing(o, a);
                        letter = letter.TrimEnd(':', '\\');
                        if (letter.Length != 1 || !char.IsLetter(letter[0])) return Fail(o, "/Drive expects a drive letter, e.g. E.");
                        o.Drive = letter.ToUpperInvariant();
                        break;
                    case "sharename": if (!Value(args, ref i, out var shareName)) return Missing(o, a); o.ShareName = shareName; break;
                    case "reflectdrivers": if (!Value(args, ref i, out var drivers)) return Missing(o, a); o.ReflectDrivers = drivers; break;
                    case "yes": case "y": o.Yes = true; break;
                    case "norestart": o.NoRestart = true; break;
                    case "bootex": o.BootEx = true; break;
                    case "bootimage": o.BootImage = true; break;
                    case "out": if (!Value(args, ref i, out var output)) return Missing(o, a); o.Out = output; break;
                    case "msufolder": if (!Value(args, ref i, out var msu)) return Missing(o, a); o.MsuFolder = msu; break;
                    case "nocatalog": o.NoCatalog = true; break;
                    case "onlineupdates": o.OnlineUpdates = true; break;
                    case "updatemonth": if (!Value(args, ref i, out var updateMonth)) return Missing(o, a); o.UpdateMonth = updateMonth.Trim(); break;
                    case "nodotnet": o.NoDotNet = true; break;
                    case "esu": o.Esu = true; break;
                    case "updates": o.Updates = true; break;
                    case "replacekeys": o.ReplaceKeys = true; break;
                    case "silent": o.Silent = true; break;
                    case "deleteresults": o.DeleteResults = true; break;
                    case "frommicrosoft": o.FromMicrosoft = true; break;
                    case "language": if (!Value(args, ref i, out var language)) return Missing(o, a); o.Language = language.Trim(); break;
                    case "arch":
                        if (!Value(args, ref i, out var arch)) return Missing(o, a);
                        o.Arch = arch.Trim().ToLowerInvariant();
                        if (o.Arch != "x64" && o.Arch != "x86") return Fail(o, "/Arch takes x64 or x86.");
                        break;
                    case "editions":
                        if (!Value(args, ref i, out var editions)) return Missing(o, a);
                        o.Editions = new List<string>();
                        foreach (var edition in editions.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            switch (edition.Trim().ToLowerInvariant())
                            {
                                case "pro": case "professional": o.Editions.Add("Professional"); break;
                                case "enterprise": o.Editions.Add("Enterprise"); break;
                                default: return Fail(o, $"/Editions takes Pro, Enterprise or both, not '{edition.Trim()}'.");
                            }
                        }
                        break;
                    case "esuyear":
                        if (!Value(args, ref i, out var year)) return Missing(o, a);
                        if (!int.TryParse(year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) || y < 1 || y > 3)
                            return Fail(o, "/EsuYear must be 1, 2 or 3.");
                        o.EsuYear = y;
                        break;
                    case "resultshare": if (!Value(args, ref i, out var share)) return Missing(o, a); o.ResultShare = share; break;
                    case "noresultshare": o.NoResultShare = true; break;
                    case "resultscopyto": if (!Value(args, ref i, out var copyTo)) return Missing(o, a); o.ResultsCopyTo = copyTo; break;
                    case "includerollback": o.IncludeRollback = true; break;
                    case "target":
                        if (!Value(args, ref i, out var target)) return Missing(o, a);
                        o.Target = Targets.Parse(target);
                        if (o.Target == null) return Fail(o, "/Target takes Win10 or Win11.");
                        break;
                    case "fix":
                        if (!Value(args, ref i, out var fixes)) return Missing(o, a);
                        foreach (var fix in fixes.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            switch (fix.Trim().ToLowerInvariant())
                            {
                                case "tpm": o.Fix |= PrereqFix.Tpm; break;
                                case "secureboot": o.Fix |= PrereqFix.SecureBoot; break;
                                case "gpt": o.Fix |= PrereqFix.Gpt; break;
                                case "all": o.Fix |= PrereqFix.All; break;
                                default: return Fail(o, $"/Fix takes Tpm, SecureBoot, Gpt or All, not '{fix.Trim()}'.");
                            }
                        }
                        if (o.Fix == PrereqFix.None) return Fail(o, "/Fix takes Tpm, SecureBoot, Gpt or All.");
                        break;
                    case "biospassword":
                        // Any text, even one starting with - or /: it's a password, not a switch.
                        if (i + 1 >= args.Length) return Missing(o, a);
                        o.BiosPassword = args[++i];
                        break;
                    case "restarts":
                        if (!Value(args, ref i, out var restarts)) return Missing(o, a);
                        o.Restarts = RestartPolicy.Parse(restarts);
                        if (o.Restarts == null) return Fail(o, "/Restarts takes WhenSignedOut, AnyTime or Never.");
                        break;
                    case "?": case "h": case "help": o.Command = Command.Help; break;
                    default: return Fail(o, $"Unknown switch '{a}'.");
                }
            }

            o.Error = Validate(o);
            return o;
        }

        /// <summary>The cross-field rules, shared with the window. Null when the options are complete.</summary>
        public static string Validate(Options o)
        {
            bool needsIso = o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade
                            || o.Command == Command.Stick || o.Command == Command.BootStick || o.Command == Command.UpdateBoot
                            || o.Command == Command.WriteIso || o.Command == Command.UpdateIso
                            || (o.Command == Command.PatchIso && !o.FromMicrosoft);
            if (needsIso && string.IsNullOrWhiteSpace(o.Iso))
                return o.Command == Command.PatchIso ? "/ISO is required (or /FromMicrosoft as a last resort)." : "/ISO is required.";
            if (o.FromMicrosoft && !string.IsNullOrWhiteSpace(o.Iso)) return "Use either /ISO or /FromMicrosoft.";
            if (!o.FromMicrosoft && (o.Language != null || o.Arch != null)) return "/Language and /Arch need /FromMicrosoft.";
            if (o.Command == Command.PatchIso && string.IsNullOrWhiteSpace(o.Out)) return "/Out is required for patch-iso.";
            if ((o.Command == Command.Stick || o.Command == Command.BootStick) && o.Drive == null) return "/Drive is required: the stick's letter.";
            if (o.BootEx && o.Command != Command.BootStick) return "/BootEx applies to boot-stick.";
            if (o.BootImage && o.Command != Command.PatchIso) return "/BootImage applies to patch-iso; update-boot does it for a built ISO.";
            if (o.Command == Command.ExportLogs && string.IsNullOrWhiteSpace(o.Out)) return "/Out is required: the .zip to write.";
            if ((o.Command == Command.PatchIso || o.Command == Command.UpdateIso) && o.NoCatalog && string.IsNullOrWhiteSpace(o.MsuFolder)) return "/NoCatalog needs /MsuFolder.";
            if (o.Command == Command.UpdateIso && !o.Esu && !o.Updates) return "update-iso needs /Esu, /Updates or both.";
            if (o.ReplaceKeys && !(o.Command == Command.UpdateIso && o.Esu)) return "/ReplaceKeys applies to update-iso /Esu.";
            if (o.Updates && o.Command != Command.UpdateIso) return "/Updates applies to update-iso.";
            if (o.SkipChecks && o.Command != Command.Upgrade) return "/SkipChecks applies to upgrade.";
            if (o.SkipChecks && o.ForceCheck) return "Choose either /SkipChecks or /ForceCheck.";
            if (o.IgnoreFailedChecks && o.Command != Command.Upgrade) return "/IgnoreFailedChecks applies to upgrade.";
            if (o.RestartRemote)
            {
                if (RemoteRun.Computer(o.Computer) == null)
                    return string.IsNullOrWhiteSpace(o.Computer) ? "Enter a computer name." : $"'{o.Computer}' isn't a computer name.";
                if (RemoteRun.IsThisComputer(o.Computer, Environment.MachineName))
                    return $"{o.Computer} is this computer: restart it from This Device.";
                if (o.RemoteUser != null && !RemoteRun.SplitAccount(o.RemoteUser, out _, out _))
                    return "Give the account as DOMAIN\\user or user@domain.";
            }
            else if (o.Computer != null && !o.WatchRemote && RemoteRun.Problem(o, Environment.MachineName) is string remote) return remote;
            if (o.RemoteUser != null && o.Computer == null) return "/User applies with /Computer.";
            if (o.AllAtOnce && RemoteRun.Computers(o.Computer).Count < 2) return "/AllAtOnce applies to several devices (/Computer PC01,PC02,…).";
            if (o.DeleteResults && o.Command != Command.Unshare) return "/DeleteResults applies to unshare.";
            if (o.IncludeRollback && o.Command != Command.Cleanup) return "/IncludeRollback applies to cleanup.";
            if (o.Command == Command.RemoteRestart && string.IsNullOrWhiteSpace(o.Computer)) return "remote-restart needs /Computer.";
            if (o.Command == Command.Unshare && string.IsNullOrWhiteSpace(o.ShareName)) return "/ShareName is required: the share to remove.";
            if (o.ForceCheck && o.Command != Command.Check && o.Command != Command.Scan && o.Command != Command.Upgrade
                && o.Command != Command.Repair && o.Command != Command.PrepareWin11) return "/ForceCheck applies to check, scan, upgrade, repair and prepare-win11.";
            if (o.SkipRepair && o.Command != Command.Upgrade) return "/SkipRepair applies to upgrade.";
            if (o.Command == Command.UpdateIso && !o.Updates && (o.MsuFolder != null || o.NoCatalog || o.NoDotNet))
                return "/MsuFolder, /NoCatalog and /NoDotNet apply to update-iso's /Updates.";
            if (o.EsuYear != 0 && !o.Esu && o.Command != Command.Esu) return "/EsuYear needs /Esu.";
            if (o.Editions != null && o.Editions.Count == 0) return "Keep at least one edition: Pro or Enterprise.";
            bool targeted = o.Command == Command.Check || o.Command == Command.Scan || o.Command == Command.Upgrade || o.Command == Command.PatchIso;
            if (o.Target != null && !targeted) return "/Target applies to check, scan, upgrade and patch-iso.";
            if (o.Command == Command.Scan && !Targets.HasScan(o.Target ?? Target.Win10))
                return "scan is for upgrades to Windows 11 (/Target Win11). A Windows 10 upgrade runs the same check when Setup starts, and stops before the first restart if anything blocks it.";
            if (o.Target == Target.Win11 && o.FromMicrosoft)
                return "/FromMicrosoft is Windows 10 only: Microsoft publishes no Windows 11 26H2 image to download. Build from a Windows 11 26H2 ISO with /ISO.";
            if (o.Target == Target.Win11 && o.Esu) return "/Esu is Windows 10 only: Windows 11 has no ESU.";
            if (o.OnlineUpdates && o.Command != Command.Upgrade)
                return "/OnlineUpdates applies to upgrade.";
            if (!string.IsNullOrEmpty(o.UpdateMonth))
            {
                if (o.Command != Command.Esu && o.Command != Command.PatchIso && o.Command != Command.UpdateIso && o.Command != Command.Upgrade)
                    return "/UpdateMonth is only for upgrade, esu, patch-iso, and update-iso.";
                if (o.Command == Command.Upgrade && !o.OnlineUpdates)
                    return "/UpdateMonth on upgrade requires /OnlineUpdates.";
                if (!UpdatePicker.TryParseMonth(o.UpdateMonth, out _))
                    return "/UpdateMonth needs a month like 2026-03 (2025-10 or later).";
                if (o.NoCatalog)
                    return "/UpdateMonth can't be used with /NoCatalog.";
                if (o.Target == Target.Win11 && (o.Command == Command.PatchIso || o.Command == Command.Upgrade))
                    return "/UpdateMonth applies to Windows 10 22H2 only.";
            }
            if ((o.Fix != PrereqFix.None || o.BiosPassword != null) && o.Command != Command.PrepareWin11) return "/Fix and /BiosPassword apply to prepare-win11.";
            return null;
        }

        private static bool TryCommand(string value, out Command command)
        {
            switch (value.ToLowerInvariant())
            {
                case "check": command = Command.Check; return true;
                case "scan": command = Command.Scan; return true;
                case "upgrade": command = Command.Upgrade; return true;
                case "finish": command = Command.Finish; return true;
                case "resume": command = Command.Resume; return true;
                case "register-finish": command = Command.RegisterFinish; return true;
                case "rollback": command = Command.Rollback; return true;
                case "cleanup": command = Command.Cleanup; return true;
                case "patch-iso": command = Command.PatchIso; return true;
                case "confirm": command = Command.Confirm; return true;
                case "go-back": command = Command.GoBack; return true;
                case "unlock": command = Command.Unlock; return true;
                case "share": command = Command.Share; return true;
                case "stick": command = Command.Stick; return true;
                case "boot-stick": command = Command.BootStick; return true;
                case "update-boot": command = Command.UpdateBoot; return true;
                case "write-iso": command = Command.WriteIso; return true;
                case "update-iso": command = Command.UpdateIso; return true;
                case "repair": command = Command.Repair; return true;
                case "esu": command = Command.Esu; return true;
                case "export-logs": command = Command.ExportLogs; return true;
                case "prepare-win11": command = Command.PrepareWin11; return true;
                case "unshare": command = Command.Unshare; return true;
                case "update": command = Command.Update; return true;
                case "remote-restart": command = Command.RemoteRestart; return true;
                case "help": command = Command.Help; return true;
                default: command = Command.Help; return false;
            }
        }

        private static bool IsSwitch(string a) => a.StartsWith("/", StringComparison.Ordinal) || a.StartsWith("-", StringComparison.Ordinal);

        private static bool Value(string[] args, ref int i, out string value)
        {
            if (i + 1 >= args.Length || IsSwitch(args[i + 1])) { value = null; return false; }
            value = args[++i];
            return true;
        }

        private static Options Missing(Options o, string name) => Fail(o, $"{name} needs a value.");

        private static Options Fail(Options o, string error)
        {
            o.Error = error;
            return o;
        }
    }
}
