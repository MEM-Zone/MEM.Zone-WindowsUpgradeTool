using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// check, scan or upgrade on another device (/Computer): copies the tool to its ProgramData over the admin share, starts
    /// it there as SYSTEM through a one-shot service, shows its output here as it comes, and copies its logs to this computer.
    /// </summary>
    internal static class RemoteFlow
    {
        private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);
        /// <summary>No answer for this long while an upgrade runs: the device is restarting for it.</summary>
        private static readonly TimeSpan GiveUp = TimeSpan.FromMinutes(3);

        /// <summary>The last run lost the device before it ended (most likely restarting for the upgrade), for the window's words.</summary>
        internal static bool LostContact { get; private set; }
        /// <summary>The device's run started: a stop here only stops following it.</summary>
        internal static bool Started { get; private set; }
        /// <summary>The device's upgrade is staged and waits for its restart (its 3010 isn't the repair's).</summary>
        internal static bool Staged { get; private set; }
        /// <summary>Only following the device through its restarts: nothing here is left to finish, so the window may close.</summary>
        internal static bool FollowingOnly { get; private set; }
        /// <summary>The exit code the device's run reported (exit.txt); null when it reported none.</summary>
        internal static int? DeviceExitCode { get; private set; }
        /// <summary>The device, by the name the run was given, for the window's words.</summary>
        internal static string Computer { get; private set; }
        /// <summary>Why the run couldn't start: the window's headline; null once the device was reached.</summary>
        internal static string NotReached { get; private set; }
        /// <summary>The device is upgraded, but still waits for this (its activation, say); null otherwise.</summary>
        internal static string Waiting { get; private set; }

        public static int Run(Options o, Logger log)
        {
            LostContact = Started = Staged = FollowingOnly = false;
            DeviceExitCode = null;
            NotReached = Waiting = null;
            Computer = RemoteRun.Computer(o.Computer);
            // The device's logs are copied into this computer's ProgramData\WindowsUpgradeTool, which only administrators write.
            if (!SystemProbe.IsAdmin())
            {
                log.Error("A remote run needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (o.RemoteUser != null && o.RemotePassword == null)
            {
                if (!Ui.Interactive)
                {
                    log.Error($"Type the password for {o.RemoteUser}: run it in a console, or from the window.");
                    return ExitCode.Blocked;
                }
                o.RemotePassword = Ui.ReadSecret($"Password for {o.RemoteUser}: ");
            }
            if (o.RemoteUser != null) log.Info($"Connecting to the device as {o.RemoteUser}.");
            return RemoteHost.As(o.RemoteUser, o.RemotePassword, () => RunAs(o, log));
        }

        /// <summary>
        /// A remote run already going (or just ended), shown from its output file from the start: here, when this device is
        /// running it, or on the device named, from the launcher again. Stopping only stops following it.
        /// </summary>
        public static int Watch(Options o, Logger log)
        {
            LostContact = Staged = FollowingOnly = Started = false;
            DeviceExitCode = null;
            NotReached = Waiting = null;
            Computer = o.Computer != null ? RemoteRun.Computer(o.Computer) : Environment.MachineName;
            if (o.Computer == null) return WatchHere(log);
            if (!SystemProbe.IsAdmin())
            {
                log.Error("Following a remote run needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            return RemoteHost.As(o.RemoteUser, o.RemotePassword, () => WatchThere(RemoteRun.Computer(o.Computer), o.ResultShare, log));
        }

        private static int WatchHere(Logger log)
        {
            var dir = Path.Combine(Paths.WorkDir, RemoteRun.Folder);
            var output = Path.Combine(dir, RemoteRun.OutputFile);
            var exit = Path.Combine(dir, RemoteRun.ExitFile);
            // A run from 3.34 or older sends no steps of its own: this one stays current while its lines come in.
            log.Plan(new[] { "Run on this device" });
            log.Step("Run on this device");
            Started = true;
            Follow(Environment.MachineName, () => File.Exists(exit) || !RemoteHost.LocalRunActive(), output, new string[0], new string[0], log);
            return ExitOf(dir, log);
        }

        private static int WatchThere(string computer, string resultShare, Logger log)
        {
            var before = new[] { RemoteRun.ReachStep };
            log.Plan(before.Concat(new[] { RemoteRun.RunStep, CollectStep }).ToList());
            log.Step(RemoteRun.ReachStep);
            bool upgrading = Pending.Read().Find(computer) != null || Results.RestartLikely(resultShare, computer.Split('.')[0]);
            var windows = WaitForDevice(computer, upgrading, log, out int notReached);
            if (windows == null) return notReached;
            var drive = windows.Substring(0, 1);
            Started = true;
            var shareWork = $@"\\{computer}\{drive}$\ProgramData\WindowsUpgradeTool";
            var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
            var output = Path.Combine(shareRemote, RemoteRun.OutputFile);
            if (!File.Exists(output))
            {
                log.Error($"No remote run has been started on {computer}.");
                return ExitCode.Blocked;
            }
            var exit = Path.Combine(shareRemote, RemoteRun.ExitFile);
            log.Step(RemoteRun.RunStep);
            bool finished;
            using (var service = RemoteServiceControl.Attach(computer))
            {
                try
                {
                    finished = Follow(computer, () => File.Exists(exit) || service.Stopped(), output, before, After, log);
                }
                finally
                {
                    service.TryRemove(log);
                }
            }
            LostContact = !finished;
            // Which command ran there isn't known here: losing contact is read as an upgrade's restart.
            int code = finished ? ExitOf(shareRemote, log) : Lost(Command.Upgrade, log);
            Staged = finished && code == ExitCode.RestartRequired && UpgradeStaged(shareWork);
            if (finished && (code == ExitCode.Ok || code == ExitCode.RestartRequired)) log.Step(CollectStep);
            var copies = Places(resultShare);
            if (finished && Gather(computer, shareWork, copies, log)) ReleaseRestart(shareRemote);
            if (Staged && Ui.Interactive) OfferRestart(computer, log);
            // Staged, or already past its restart: on through the restarts to the end of its updates and activation.
            if (finished && Ui.Interactive && Underway(shareWork)) code = FollowFinish(computer, shareWork, copies, log);
            if (finished && !Underway(shareWork) && !Resuming(shareWork)) Pending.Change(p => p.Remove(computer));
            return code;
        }

        private static int RunAs(Options o, Logger log)
        {
            var computer = RemoteRun.Computer(o.Computer);
            bool copyIso = !RemoteRun.IsShare(o.Iso);
            // The device's own steps follow "Run on the device" once its plan arrives.
            var before = copyIso ? new[] { RemoteRun.ReachStep, RemoteRun.CopyStep } : new[] { RemoteRun.ReachStep };
            log.Plan(before.Concat(new[] { RemoteRun.RunStep, CollectStep }).ToList());

            log.Step(RemoteRun.ReachStep);
            // A share the device reports to itself; or a folder of this computer, which fetches from the device instead.
            var results = o.ResultShare ?? ManifestShare(o.Iso, log) ?? o.ResultsCopyTo ?? Results.DefaultFolder;
            bool reports = RemoteRun.IsShare(results);
            var facts = ReachProbe.Look(computer, Results.RestartLikely(results, computer.Split('.')[0]), log);
            var reach = RemoteReach.Of(facts);
            if (reach == Reach.Restarting && Ui.Interactive && !o.Yes) reach = WaitForRestart(computer, log, ref facts);
            if (reach != Reach.Ready) return Unreached(computer, reach, facts.Error, o.RemoteUser, log);
            log.Info($"Connection check passed for {computer}: name, port 445, sign-in and Service Control Manager.");
            log.Info(reports ? $"The device reports its results to {results}." : $"Results and logs are collected in {results} when the device has finished.");
            var copies = Places(reports ? results : Path.GetFullPath(results), o.ResultsCopyTo);
            var windows = RemoteHost.WindowsFolder(computer);
            var drive = windows.Substring(0, 1);
            // ProgramData\WindowsUpgradeTool on the device, as the device and as this computer see it.
            var deviceWork = $@"{drive}:\ProgramData\WindowsUpgradeTool";
            var shareWork = $@"\\{computer}\{drive}$\ProgramData\WindowsUpgradeTool";
            var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
            log.Info($"{computer}: Windows in {windows}; the tool goes to {Path.Combine(deviceWork, RemoteRun.Folder)}.");
            string deviceIso = null;
            try
            {
                // The service runs the exe there as SYSTEM: only SYSTEM and Administrators may write it, as on this computer.
                Fs.EnsureSecureDir(shareWork);
                Fs.EnsureSecureDir(shareRemote);
                // An earlier run's output would show as this one's.
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.ExitFile));
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.OutputFile));
                File.Copy(Paths.RunningExe, Path.Combine(shareRemote, "WindowsUpgradeTool.exe"), true);
                BrandingFile.CopyTo(shareRemote);
                if (copyIso)
                {
                    log.Step(RemoteRun.CopyStep);
                    deviceIso = CopyIso(o.Iso, computer, o.RemoteUser != null, Path.Combine(shareWork, "Media"), Path.Combine(deviceWork, "Media"), log);
                }
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32)
            {
                throw new ToolException($"The tool on {computer} is in use: a remote run is still going there.", ex);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new ToolException($"{computer}: {ex.Message}", ex);
            }

            log.Step(RemoteRun.RunStep);
            var args = RemoteRun.DeviceArgs(o, deviceIso);
            var binary = RemoteRun.Quote(Path.Combine(deviceWork, RemoteRun.Folder, "WindowsUpgradeTool.exe")) + " " + RemoteRun.ServiceVerb;
            bool finished;
            using (var service = RemoteHost.Start(computer, binary, args))
            {
                Started = true;
                // Until its end is seen here: a closed window or a lost connection mustn't lose its results. One that reports to a
                // share is kept too: only looking for it shows that it doesn't come back from a restart.
                Pending.Change(p => p.Add(computer, o.RemoteUser, DateTime.UtcNow));
                log.Info($"Started on {computer}: WindowsUpgradeTool {RemoteRun.Join(Secrets.MaskArgs(args.ToArray()))}");
                try
                {
                    finished = Follow(computer, service.Stopped, Path.Combine(shareRemote, RemoteRun.OutputFile), before, After, log);
                }
                finally
                {
                    // First, before the logs: the device may restart seconds after its run ends. A service still running goes
                    // as soon as it stops.
                    service.TryRemove(log);
                }
            }

            LostContact = !finished;
            int code = finished ? ExitOf(shareRemote, log) : Lost(o.Command, log);
            // A failed run keeps the device's last step as the one that failed; its logs are still collected under it.
            if (finished && (code == ExitCode.Ok || code == ExitCode.RestartRequired)) log.Step(CollectStep);
            Staged = finished && code == ExitCode.RestartRequired && UpgradeStaged(shareWork);
            bool copied = finished && Gather(computer, shareWork, copies, log);
            if (copied) ReleaseRestart(shareRemote);
            // Refused because an earlier upgrade is still going on there: that one is still to be collected.
            bool resuming = finished && !Staged && code == ExitCode.RestartRequired && Resuming(shareWork);
            if (resuming) Pending.Change(p => p.WaitsForRestart(computer));
            else if (finished && !Underway(shareWork)) Pending.Change(p => p.Remove(computer));
            // /Yes (or a script) leaves the restart to the device's own policy: at once, now that its logs are here.
            if ((Staged || resuming) && copied && o.Yes && !o.NoRestart) RestartByPolicy(computer, binary, resuming ? "resume" : "finish", log);
            if (Staged && !o.NoRestart && !o.Yes && Ui.Interactive) OfferRestart(computer, log);
            // The repairs before Setup asked for a restart: nothing is staged, and the device goes on with the run after it.
            else if (finished && code == ExitCode.RestartRequired && !Staged && !o.NoRestart && !o.Yes && Ui.Interactive) OfferRestart(computer, log, repairs: true, resuming: resuming);
            if (Staged && !o.Yes && Ui.Interactive)
            {
                code = FollowFinish(computer, shareWork, copies, log);
                if (Waiting == null) Pending.Change(p => p.Remove(computer));
            }
            return code;
        }

        /// <summary>An upgrade's restarts take this long at most before the device answers again.</summary>
        private static readonly TimeSpan RestartWait = TimeSpan.FromMinutes(90);

        /// <summary>The device is restarting: the run starts by itself once it's back, or says what it found after too long.</summary>
        private static Reach WaitForRestart(string computer, Logger log, ref ReachFacts facts)
        {
            log.Info($"{RemoteReach.Title(computer, Reach.Restarting, facts.Error)}. Waiting; the upgrade starts automatically when it's back online.");
            var since = DateTime.UtcNow;
            while (true)
            {
                Cancellation.ThrowIfRequested();
                Ui.Progress($"{RemoteReach.Waiting(computer, facts)} ({(int)(DateTime.UtcNow - since).TotalMinutes} min)", null);
                Thread.Sleep(FinishPoll);
                bool tooLong = DateTime.UtcNow - since > RestartWait;
                facts = ReachProbe.Look(computer, !tooLong, log);
                var reach = RemoteReach.Of(facts);
                if (reach != Reach.Restarting || tooLong)
                {
                    Ui.EndProgress();
                    return reach;
                }
            }
        }

        /// <summary>
        /// The devices started from here whose end nobody saw, looked at again in the background: one that has finished is
        /// fetched, one still upgrading shows its step, one that doesn't answer is left for the next time. Devices reached
        /// with another account whose password isn't known any more wait for Follow, which asks for it. Returns the devices fetched.
        /// </summary>
        /// <param name="busy">Devices another process of this tool is following: it collects from them.</param>
        /// <param name="passwords">By account: those typed since the window opened.</param>
        public static List<string> FetchPending(string place, ICollection<string> busy, IDictionary<string, string> passwords, Logger log)
        {
            var fetched = new List<string>();
            if (!SystemProbe.IsAdmin() || Pending.Read().Devices.Count == 0) return fetched;
            Pending.Change(p => p.DropOld(DateTime.UtcNow));
            // Looked at side by side: each one that's offline takes seconds to time out.
            var looked = Pending.Read().Devices.Where(d => !busy.Contains(d.Computer, StringComparer.OrdinalIgnoreCase)).ToList().AsParallel().WithDegreeOfParallelism(8)
                .Select(d => new { Device = d, Online = RemoteReach.Of(ReachProbe.Look(d.Computer, true, log, signIn: false)) == Reach.Ready }).ToList();
            Pending.Change(p =>
            {
                foreach (var l in looked)
                    if (l.Online) p.Seen(l.Device.Computer, null, DateTime.UtcNow);
                    else p.Missed(l.Device.Computer);
            });
            foreach (var device in looked.Where(l => l.Online).Select(l => l.Device))
            {
                string password = null;
                if (!string.IsNullOrEmpty(device.Account) && !passwords.TryGetValue(device.Account, out password)) continue;
                try
                {
                    if (RemoteHost.As(device.Account, password, () => Fetch(device, place, log))) fetched.Add(device.Computer);
                }
                catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"{device.Computer} isn't fetched yet: {ex.Message}");
                    // Still there, so most likely a wrong password: trying it again every few minutes would lock the account.
                    if (password != null && RemoteReach.Of(ReachProbe.Look(device.Computer, true, log, signIn: false)) == Reach.Ready) passwords.Remove(device.Account);
                }
            }
            return fetched;
        }

        /// <summary>True when the device has finished and its results and logs are here.</summary>
        private static bool Fetch(PendingDevice device, string place, Logger log)
        {
            var shareWork = $@"\\{device.Computer}\{RemoteHost.WindowsFolder(device.Computer).Substring(0, 1)}$\ProgramData\WindowsUpgradeTool";
            if (!Directory.Exists(shareWork)) return false;
            // Still checking or repairing: what state.json says, if anything, is an earlier upgrade's.
            if (!File.Exists(Path.Combine(shareWork, RemoteRun.Folder, RemoteRun.ExitFile)) && RunActive(device.Computer)) return false;
            var state = DeviceState(shareWork);
            // There, but not readable right now (being written, or the connection dropped): not the same as finished.
            if (state == null && File.Exists(Path.Combine(shareWork, Path.GetFileName(Paths.State)))) return false;
            if (state != null && !state.Terminal)
            {
                Pending.Change(p => p.Seen(device.Computer, state.ComputerName, DateTime.UtcNow));
                // Its launcher's window closed before the logs were copied.
                var shareRemote = Path.Combine(shareWork, RemoteRun.Folder);
                if (File.Exists(Path.Combine(shareRemote, RemoteRun.LogsWantedFile)) && Gather(device.Computer, shareWork, Places(place), log, quiet: true)) ReleaseRestart(shareRemote);
                Results.PublishProgress(state, state.Doing, log, place, Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log"));
                return false;
            }
            // Waiting for the restart its repairs need, or going on since.
            if (Resuming(shareWork))
            {
                Pending.Change(p => p.Seen(device.Computer, null, DateTime.UtcNow));
                return false;
            }
            Gather(device.Computer, shareWork, Places(place), log, quiet: true);
            Pending.Change(p => p.Remove(device.Computer));
            return true;
        }

        private static bool RunActive(string computer)
        {
            using (var service = RemoteServiceControl.Attach(computer)) return !service.Stopped();
        }

        private static int Unreached(string computer, Reach reach, int error, string account, Logger log)
        {
            NotReached = RemoteReach.Title(computer, reach, error);
            var why = reach == Reach.Other ? $"{new System.ComponentModel.Win32Exception(error).Message} ({error})" : RemoteReach.Advice(reach, error, account);
            // The window has the title as its headline; the log and the console need both.
            log.Detail(NotReached);
            log.Error(Ui.Interactive && !(Ui.Sink is ConsoleSink) ? why : $"{NotReached}. {why}");
            return RemoteReach.ExitCodeOf(reach);
        }

        /// <summary>Where this computer puts what it collects: the results location, the window's own folder, and the stick the tool runs from.</summary>
        private static List<string> Places(params string[] places) =>
            places.Concat(new[] { StickResults.Here() }).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>The device's logs and results to this computer, then to each place. Housekeeping: the run's result stands, so it only warns.</summary>
        /// <param name="quiet">In the background: no progress bar, and a stop of some run isn't this one's.</param>
        /// <returns>Whether all its logs are here.</returns>
        private static bool Gather(string computer, string shareWork, IList<string> places, Logger log, bool quiet = false)
        {
            var local = Path.Combine(Paths.WorkDir, RemoteRun.Folder, computer);
            bool copied = false;
            try
            {
                Collect(shareWork, local, log, quiet);
                copied = true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn("Couldn't copy all the device's logs: " + ex.Message);
            }
            foreach (var place in places) PublishCollected(place, computer, shareWork, local, log);
            return copied;
        }

        /// <summary>The device may restart, and tell its users: what it logged so far is here.</summary>
        private static void ReleaseRestart(string shareRemote)
        {
            try
            {
                Fs.DeleteFileIfExists(Path.Combine(shareRemote, RemoteRun.LogsWantedFile));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // It stops waiting by itself within the hour.
            }
        }

        private const int ServiceMarkedForDelete = 1072;

        /// <summary>
        /// The device's own next step, now instead of at its next hourly look: it restarts when no user is signed in (or
        /// whatever the ISO's policy says).
        /// </summary>
        /// <param name="command">"finish" after Setup, which otherwise asks its users to restart; "resume" for the restart of its repairs.</param>
        private static void RestartByPolicy(string computer, string binary, string command, Logger log)
        {
            var until = DateTime.UtcNow.AddMinutes(1);
            while (true)
            {
                try
                {
                    using (var service = RemoteHost.Start(computer, binary, new[] { command, "/Yes", "/Silent" }))
                    {
                        while (!service.Stopped() && DateTime.UtcNow < until.AddMinutes(1)) Thread.Sleep(Poll);
                        service.TryRemove(log);
                    }
                    log.Info($"{computer} restarts as soon as its restart policy allows.");
                    return;
                }
                // The run's own service goes a moment after it stopped.
                catch (ToolException ex) when ((ex.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode == ServiceMarkedForDelete && DateTime.UtcNow < until)
                {
                    Thread.Sleep(Poll);
                }
                catch (ToolException ex)
                {
                    log.Warn($"{computer} restarts within the hour if its restart policy allows; it couldn't be told to right away: {ex.Message}");
                    return;
                }
            }
        }

        /// <summary>
        /// The ISO with its manifest and ESU keys into the device's Media folder, where the device keeps its own copy of a share
        /// ISO: the finished upgrade or cleanup there removes it. Already there with the same size and date, it isn't copied again;
        /// the device's run checks its SHA-256 against the manifest. Returns the ISO's path as the device sees it.
        /// </summary>
        private static string CopyIso(string iso, string computer, bool otherAccount, string shareMedia, string deviceMedia, Logger log)
        {
            var source = new FileInfo(iso);
            if (!source.Exists) throw new ToolException($"{iso} wasn't found.");
            var target = Path.Combine(shareMedia, source.Name);
            var existing = new FileInfo(target);
            if (existing.Exists && existing.Length == source.Length
                && (existing.LastWriteTimeUtc == source.LastWriteTimeUtc || VerifiedThere(iso, source.Name, existing, deviceMedia, shareMedia)))
                log.Info($"The ISO is already on {computer}; not copying it again.");
            else
            {
                log.Info(existing.Exists ? $"{computer} has another {source.Name}; replacing it." : $"The ISO isn't on {computer} yet.");
                Directory.CreateDirectory(shareMedia);
                // Gone first: the copy is written whole before it replaces the file, so both would need the room.
                if (existing.Exists) existing.Delete();
                long needed = source.Length + 2 * Thresholds.GiB;
                var free = RemoteHost.FreeBytes(computer, shareMedia);
                if (free < needed)
                    throw new ToolException($"{computer} has {Text.Gb(free)} free; the ISO needs {Text.Gb(needed)}. Free up space there first.");
                log.Info($"Copying {source.Name} ({Text.Gb(source.Length)}) to {computer}…");
                var label = "Copying the ISO to " + computer;
                // BITS works as the signed-in user only, not as the account this thread connects with.
                if (otherAccount)
                {
                    Fs.CopyFile(iso, target, pct => Ui.Progress(label, pct));
                    Ui.EndProgress();
                }
                else Transfer.Copy(iso, target, label, log);
                // What "the same size and date" goes by the next time.
                File.SetLastWriteTimeUtc(target, source.LastWriteTimeUtc);
            }
            // What the device reads beside the ISO: its hash and result share, and the ESU keys. Missing ones stay missing.
            foreach (var suffix in new[] { PackageIndex.ManifestSuffix, PackageIndex.EsuSuffix })
            {
                var beside = MediaAccess.Beside(iso, suffix);
                var copy = Path.Combine(shareMedia, source.Name + suffix);
                if (File.Exists(beside)) File.Copy(beside, copy, true);
                else Fs.DeleteFileIfExists(copy);
            }
            return Path.Combine(deviceMedia, source.Name);
        }

        /// <summary>
        /// The device checked this copy against the SHA-256 in this ISO's manifest already (its verified.txt, which a local run
        /// from a share writes too): same file even with another date. Its date stays, so the device's record still matches.
        /// </summary>
        private static bool VerifiedThere(string iso, string name, FileInfo copy, string deviceMedia, string shareMedia)
        {
            var manifestPath = MediaAccess.Beside(iso, PackageIndex.ManifestSuffix);
            if (!File.Exists(manifestPath)) return false;
            var manifest = Json.ReadFile<MediaManifest>(manifestPath);
            if (string.IsNullOrEmpty(manifest.Sha256) || !string.Equals(manifest.IsoFile, name, StringComparison.OrdinalIgnoreCase)) return false;
            // ProgramData\WindowsUpgradeTool\verified.txt, beside the Media folder; the same line MediaAccess.VerifyHash writes.
            var verified = Path.Combine(Path.GetDirectoryName(shareMedia), Path.GetFileName(Paths.VerifiedCache));
            if (!File.Exists(verified)) return false;
            var line = $"{Path.Combine(deviceMedia, name)}|{copy.Length}|{copy.LastWriteTimeUtc.Ticks}|{manifest.Sha256.ToLowerInvariant()}";
            return File.ReadAllLines(verified).Any(l => string.Equals(l, line, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// What the device reported, written from here into the place Results reads: the device may not be
        /// allowed to write there, and an upgrade writes its own result only when it ends. Only what's newer than what's
        /// there; the device's own later writes are newer still and win.
        /// </summary>
        private static void PublishCollected(string root, string computer, string shareWork, string local, Logger log)
        {
            // Under the device's own name, which it reports under itself, not the address it was reached at (an IP, say).
            var state = DeviceState(shareWork);
            var name = state?.ComputerName ?? ReadinessName(Path.Combine(local, "readiness.json")) ?? computer;
            var target = Path.Combine(root, name);
            try
            {
                Directory.CreateDirectory(target);
                // The device may write here too, and this process writes as administrator.
                Fs.RefuseLink(target);
                foreach (var file in new[] { "WindowsUpgradeTool.log", Results.ProgressFile }) Fs.RefuseLink(Path.Combine(target, file));
                // To a share, the device copies Setup's logs itself. A folder of this computer gets them only from here; the
                // records go last, so a copy that's cut short isn't taken for a complete one.
                var records = new[] { "readiness.json", "result.json" };
                var logs = RemoteRun.IsShare(root) || !Directory.Exists(local) ? new string[0]
                    : Directory.GetFiles(local).Select(Path.GetFileName).Where(f => !records.Contains(f, StringComparer.OrdinalIgnoreCase) && f != "launcher.log").ToArray();
                foreach (var file in logs.Concat(records))
                {
                    Fs.RefuseLink(Path.Combine(target, file));
                    var collected = new FileInfo(Path.Combine(local, file));
                    var there = new FileInfo(Path.Combine(target, file));
                    if (collected.Exists && (!there.Exists || collected.LastWriteTimeUtc > there.LastWriteTimeUtc)) collected.CopyTo(there.FullName, true);
                }
                var toolLog = Path.Combine(local, "WindowsUpgradeTool.log");
                if (state != null && !state.Terminal)
                    Results.PublishProgress(state, state.Doing, log, root, toolLog);
                else if (File.Exists(toolLog)) File.Copy(toolLog, Path.Combine(target, "WindowsUpgradeTool.log"), true);
                Results.Copied(target);
                log.Info($"{name} is listed under Results ({target}).");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                log.Warn($"Couldn't write {computer}'s results to {target}: {ex.Message}");
            }
        }

        private static string ReadinessName(string file)
        {
            try
            {
                return File.Exists(file) ? Json.ReadFile<ReadinessResult>(file).ComputerName : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>The result share the ISO's manifest names, or null without one (or when it can't be read).</summary>
        private static string ManifestShare(string iso, Logger log)
        {
            try
            {
                var manifest = MediaAccess.Beside(iso, PackageIndex.ManifestSuffix);
                if (!File.Exists(manifest)) return null;
                var share = Json.ReadFile<MediaManifest>(manifest).ResultShare;
                return string.IsNullOrWhiteSpace(share) ? null : share;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Detail("Couldn't read the ISO's manifest: " + ex.Message);
                return null;
            }
        }

        /// <summary>The device's upgrade is prepared and waits for its restart: its state.json says so, and Setup hasn't finished.</summary>
        private static bool UpgradeStaged(string shareWork) => DeviceState(shareWork) is FinishState state && !state.Terminal && !state.SetupCompleted;

        /// <summary>The device's upgrade hasn't ended: staged, restarting, or installing updates and activating.</summary>
        private static bool Underway(string shareWork) => DeviceState(shareWork) is FinishState state && !state.Terminal;

        /// <summary>The device goes on with its run by itself after the restart its repairs need (resume.json).</summary>
        private static bool Resuming(string shareWork)
        {
            try
            {
                var plan = Path.Combine(shareWork, Path.GetFileName(Paths.Resume));
                return File.Exists(plan) && Json.ReadFile<ResumePlan>(plan).Underway(DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return false;
            }
        }

        private static FinishState DeviceState(string shareWork)
        {
            try
            {
                var state = Path.Combine(shareWork, Path.GetFileName(Paths.State));
                return File.Exists(state) ? Json.ReadFile<FinishState>(state) : null;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                return null;
            }
        }

        /// <summary>Echoes the device's output until its run ends. False when the device stopped answering first.</summary>
        /// <param name="ended">Whether the device's run has ended; throws when the device can't be reached.</param>
        /// <param name="before">The steps shown before the device's own; <paramref name="after"/> those after them.</param>
        private static bool Follow(string computer, Func<bool> ended, string output, IList<string> before, IList<string> after, Logger log)
        {
            long offset = 0;
            var pending = new StringBuilder();
            var lastContact = DateTime.UtcNow;
            while (true)
            {
                if (Cancellation.Requested)
                {
                    log.Warn($"Stopped following {computer}. The upgrade continues on the device; its logs are in ProgramData\\WindowsUpgradeTool.");
                    throw new OperationCanceledException();
                }
                try
                {
                    bool stopped = ended();
                    offset = Echo(output, offset, pending, before, after, log);
                    lastContact = DateTime.UtcNow;
                    if (stopped)
                    {
                        if (pending.Length > 0) Replay(pending.ToString(), before, after, log);
                        return true;
                    }
                }
                catch (Exception ex) when (ex is ToolException || ex is IOException || ex is UnauthorizedAccessException)
                {
                    log.Detail($"{computer}: {ex.Message}");
                    if (DateTime.UtcNow - lastContact > GiveUp) return false;
                }
                Thread.Sleep(Poll);
            }
        }

        /// <summary>Logs the whole lines added since <paramref name="offset"/>; a partial last line waits for the rest.</summary>
        private static long Echo(string output, long offset, StringBuilder pending, IList<string> before, IList<string> after, Logger log)
        {
            if (!File.Exists(output)) return offset;
            using (var stream = new FileStream(output, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length <= offset) return stream.Length < offset ? 0 : offset;
                stream.Seek(offset, SeekOrigin.Begin);
                var bytes = new byte[stream.Length - offset];
                int read = stream.Read(bytes, 0, bytes.Length);
                pending.Append(Encoding.UTF8.GetString(bytes, 0, read));
                offset += read;
            }
            var text = pending.ToString();
            int end = text.LastIndexOf('\n');
            if (end < 0) return offset;
            foreach (var line in text.Substring(0, end).Split('\n'))
                if (line.TrimEnd('\r').Length > 0) Replay(line.TrimEnd('\r'), before, after, log);
            pending.Remove(0, end + 1);
            return offset;
        }

        private const string CollectStep = "Collect the logs";
        private static readonly string[] After = { CollectStep };

        /// <summary>What the device reported, shown as if it happened here: its steps, bars, messages and checks.</summary>
        private static void Replay(string line, IList<string> before, IList<string> after, Logger log)
        {
            var e = RemoteEvents.Parse(line);
            if (e == null)
            {
                log.Info(line);
                return;
            }
            using (e.Local is DateTime at ? log.Dated(at) : null)
            {
                switch (e.Kind)
                {
                    case RemoteEvents.Message:
                        if (e.Level == nameof(MessageLevel.Error)) log.Error(e.Text);
                        else if (e.Level == nameof(MessageLevel.Warning)) log.Warn(e.Text);
                        else if (e.Level == nameof(MessageLevel.Success)) log.Success(e.Text);
                        else log.Info(e.Text);
                        break;
                    case RemoteEvents.Plan: log.Plan(before.Concat(e.Steps ?? new List<string>()).Concat(after).ToList()); break;
                    case RemoteEvents.Step: log.Step(e.Text, e.Number ?? 0); break;
                    case RemoteEvents.Part: Ui.Part(e.Text); break;
                    case RemoteEvents.Progress: Ui.Progress(e.Text, e.Number); break;
                    case RemoteEvents.EndProgress: Ui.EndProgress(); break;
                    case RemoteEvents.Checks:
                        // As lines: the window's readiness list is this computer's.
                        foreach (var c in e.Checks ?? new List<ReadinessCheck>())
                            log.Info($"[{c.Severity}] {c.Title}{(string.IsNullOrEmpty(c.Detail) ? "" : " — " + c.Detail)}");
                        break;
                }
            }
        }

        private const int RestartWarningSeconds = 120;
        private const string RestartStep = "Wait for the restart";
        private static readonly TimeSpan FinishPoll = TimeSpan.FromSeconds(10);

        /// <summary>
        /// After the device's upgrade is staged: through its restarts (it's gone for a while) to the end of its updates and
        /// activation, from its own log, until its state.json says it ended. Stopping only stops following.
        /// </summary>
        private static int FollowFinish(string computer, string shareWork, IList<string> places, Logger log)
        {
            FollowingOnly = true;
            var toolLog = Path.Combine(shareWork, "Logs", "WindowsUpgradeTool.log");
            long offset = 0;
            try { offset = File.Exists(toolLog) ? new FileInfo(toolLog).Length : 0; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { }
            var pending = new StringBuilder();
            log.Plan(new[] { RestartStep });
            log.Step(RestartStep);
            log.Info($"Following {computer} through its restarts until its updates and activation are done. Stop only stops following.");
            DateTime? gone = null;
            bool warned = false;
            var noted = DateTime.MinValue;
            while (true)
            {
                if (Cancellation.Requested)
                {
                    log.Warn($"Stopped following {computer}. The upgrade continues on the device.");
                    throw new OperationCanceledException();
                }
                try
                {
                    // A share that can't be reached reads as missing files: tell it apart before reading anything.
                    if (!Directory.Exists(shareWork)) throw new IOException($"{shareWork} can't be reached.");
                    offset = TailToolLog(toolLog, offset, pending, log);
                    if (gone != null || DateTime.UtcNow - noted > TimeSpan.FromMinutes(5))
                    {
                        Pending.Change(p => p.Seen(computer, null, DateTime.UtcNow));
                        noted = DateTime.UtcNow;
                    }
                    if (gone != null)
                    {
                        log.Info($"{computer} is back after {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} minutes.");
                        gone = null;
                        warned = false;
                    }
                    var statePath = Path.Combine(shareWork, Path.GetFileName(Paths.State));
                    var state = File.Exists(statePath) ? Json.ReadFile<FinishState>(statePath) : null;
                    if (state?.Terminal == false && state.Waiting != null)
                    {
                        // Up to three days of hourly tries: nothing to watch. It's collected once it's done.
                        Waiting = state.Waiting;
                        Gather(computer, shareWork, places, log);
                        log.Warn($"{computer} is upgraded to {Targets.Name(Targets.FromStored(state.Target), state.TargetBuild.ToString())}. {state.Waiting}");
                        return ExitCode.Ok;
                    }
                    if (state == null || state.Terminal)
                    {
                        // Again, now that it's done: the first copy was made before the restarts.
                        Gather(computer, shareWork, places, log);
                        return Ended(computer, shareWork, log);
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
                {
                    if (gone == null)
                    {
                        gone = DateTime.UtcNow;
                        Pending.Change(p => p.Missed(computer));
                        log.Info($"{computer} isn't responding, probably because it's restarting. Waiting for it to come back online.");
                    }
                    bool overdue = DateTime.UtcNow - gone.Value > PendingDevices.RestartWithin;
                    if (overdue && !warned)
                    {
                        warned = true;
                        log.Warn($"{computer} can't be reached for over an hour. Check the device: it may be stuck, turned off, waiting for input, or blocking port 445. The tool keeps waiting.");
                    }
                    Ui.Progress((overdue ? $"Check {computer}: no contact for" : RemoteReach.Waiting(computer, ReachProbe.Look(computer, true, log, signIn: false)) + ",") +
                                $" {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} min", null);
                }
                Thread.Sleep(FinishPoll);
            }
        }

        /// <summary>The device's own log lines since <paramref name="offset"/>, shown as its steps, plan and messages, with their times.</summary>
        private static long TailToolLog(string file, long offset, StringBuilder pending, Logger log)
        {
            if (!File.Exists(file)) return offset;
            using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length < offset) offset = 0;
                if (stream.Length == offset) return offset;
                stream.Seek(offset, SeekOrigin.Begin);
                var bytes = new byte[stream.Length - offset];
                int read = stream.Read(bytes, 0, bytes.Length);
                pending.Append(Encoding.UTF8.GetString(bytes, 0, read));
                offset += read;
            }
            var text = pending.ToString();
            int end = text.LastIndexOf('\n');
            if (end < 0) return offset;
            pending.Remove(0, end + 1);
            foreach (var raw in text.Substring(0, end).Split('\n'))
            {
                if (!LogLines.ToolLine(raw.TrimEnd('\r'), out var time, out var level, out var message)) continue;
                using (time is DateTime at ? log.Dated(at) : null)
                {
                    switch (level)
                    {
                        case "PLAN": log.Plan(new[] { RestartStep }.Concat(message.Split(new[] { " | " }, StringSplitOptions.RemoveEmptyEntries)).ToList()); break;
                        case "STEP": log.Step(message); break;
                        case "WARN": log.Warn(message); break;
                        case "ERROR": log.Error(message); break;
                        case "INFO": log.Info(message); break;
                    }
                }
            }
            return offset;
        }

        /// <summary>How the device's upgrade ended, from its result.json.</summary>
        private static int Ended(string computer, string shareWork, Logger log)
        {
            UpgradeResult result = null;
            try
            {
                var path = Path.Combine(shareWork, Path.GetFileName(Paths.Result));
                if (File.Exists(path)) result = Json.ReadFile<UpgradeResult>(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Runtime.Serialization.SerializationException)
            {
                log.Detail("Couldn't read the device's result: " + ex.Message);
            }
            var outcome = result?.Outcome ?? "Unknown";
            var words = $"{computer}: {StatusText.Label(outcome)}{(string.IsNullOrEmpty(result?.Detail) ? "" : " — " + result.Detail)}";
            if (outcome == "Failed" || outcome == "RolledBack")
            {
                log.Error(words);
                return ExitCode.Failed;
            }
            if (outcome == "Success") log.Success(words);
            else log.Warn(words);
            return ExitCode.Ok;
        }

        /// <summary>
        /// The upgrade is staged there and waits for a restart, which the device's policy holds while someone is signed in:
        /// the operator can restart it now, with a warning on the device first.
        /// </summary>
        /// <param name="repairs">The repairs before Setup asked for it: nothing is staged.</param>
        /// <param name="resuming">The device goes on with the run by itself after the restart; otherwise it's started again from here.</param>
        private static void OfferRestart(string computer, Logger log, bool repairs = false, bool resuming = false)
        {
            int minutes = RestartWarningSeconds / 60;
            var later = resuming ? "Otherwise the device restarts automatically when no user is signed in (checked hourly), then goes on."
                : repairs ? "Otherwise restart it yourself, then start the upgrade again."
                : "Otherwise the device restarts automatically when no user is signed in (checked hourly).";
            if (!Ui.Confirm($"Restart {computer} now?",
                    (repairs ? "Its repairs need a restart before the upgrade." : "Setup is ready there.") +
                    $" Signed-in users get {minutes} minutes to save their work before the restart" +
                    (resuming ? "; the device goes on by itself after it. " : repairs ? "; start the upgrade again after it. " : " and the upgrade continues. ") + later))
            {
                log.Info(later);
                return;
            }
            try
            {
                RemoteHost.Restart(computer, RestartWarningSeconds, $"{Branding.Current.Sender}: " + (repairs
                    ? $"This PC restarts in {minutes} minutes to finish repairs before the Windows upgrade. Save your work now. {RestartWords.RepairsTake}"
                    : $"This PC restarts in {minutes} minutes to continue the Windows upgrade. Save your work now. {RestartWords.UpgradeTakes}") + Branding.Current.ContactLine());
                log.Success($"{computer} restarts in {minutes} minutes. Signed-in users were notified.");
            }
            catch (ToolException ex)
            {
                log.Warn($"Couldn't restart {computer}: {ex.Message} {later}");
            }
        }

        private static int ExitOf(string shareRemote, Logger log)
        {
            var file = Path.Combine(shareRemote, RemoteRun.ExitFile);
            if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
            {
                log.Info($"The device's run ended with {code}.");
                DeviceExitCode = code;
                return code;
            }
            log.Warn($"The tool on the device ended without saying how; see {RemoteRun.OutputFile} in the collected logs.");
            return ExitCode.Error;
        }

        private static int Lost(Command command, Logger log)
        {
            if (command == Command.Upgrade)
            {
                log.Warn("The device stopped responding, probably because it's restarting. The upgrade continues on the device. " +
                         "Results and logs are collected when it has finished, or use Follow to see its progress.");
                return ExitCode.RestartRequired;
            }
            log.Error("The device stopped responding before the run finished. Its logs stay in its ProgramData\\WindowsUpgradeTool.");
            return ExitCode.Error;
        }

        /// <summary>On, but with file sharing closed for this long: it isn't just starting.</summary>
        private static readonly TimeSpan StartsWithin = TimeSpan.FromMinutes(15);

        /// <summary>
        /// The device's Windows folder once it answers: Follow may be started while the device restarts for its
        /// upgrade (gone for up to an hour). Null with the exit code when waiting can't help: an unknown name, access denied,
        /// or a device that's on and stays closed.
        /// </summary>
        /// <param name="upgrading">Its upgrade is known to be going on: while Setup works it may be online without file sharing for long.</param>
        private static string WaitForDevice(string computer, bool upgrading, Logger log, out int notReached)
        {
            notReached = ExitCode.Ok;
            DateTime? gone = null, closedSince = null;
            while (true)
            {
                int error = RemoteHost.AdminShareError(computer);
                if (error == 0)
                {
                    if (gone != null) log.Info($"{computer} is back after {(int)(DateTime.UtcNow - gone.Value).TotalMinutes} minutes.");
                    return RemoteHost.WindowsFolder(computer);
                }
                var facts = ReachProbe.Look(computer, false, log, signIn: false);
                var reach = RemoteReach.Of(facts);
                if (reach == Reach.Ready) reach = RemoteReach.OfError(error);
                closedSince = reach == Reach.PortClosed ? closedSince ?? DateTime.UtcNow : (DateTime?)null;
                bool waiting = Gone(error) && reach != Reach.NameNotFound || reach == Reach.Restarting;
                if (!waiting || !upgrading && closedSince != null && DateTime.UtcNow - closedSince.Value > StartsWithin)
                {
                    notReached = Unreached(computer, reach, error, null, log);
                    return null;
                }
                if (gone == null)
                {
                    gone = DateTime.UtcNow;
                    log.Info($"{computer} isn't responding and may be restarting. Waiting for it to come back online.");
                }
                Ui.Progress($"{RemoteReach.Waiting(computer, facts)} ({(int)(DateTime.UtcNow - gone.Value).TotalMinutes} min)", null);
                Cancellation.ThrowIfRequested();
                Thread.Sleep(FinishPoll);
            }
        }

        /// <summary>Network errors of a device that's off or restarting, not of one that refuses.</summary>
        private static bool Gone(int error) => error == 53 || error == 64 || error == 67 || error == 121 || error == 1231 || error == 1722;

        /// <summary>
        /// The device's logs, results and console output, flat in this computer's Remote\&lt;name&gt; folder, with a bar: Setup's
        /// logs make it hundreds of MB. A stop leaves the rest on the device.
        /// </summary>
        private static void Collect(string shareWork, string local, Logger log, bool quiet)
        {
            Directory.CreateDirectory(local);
            var copies = new List<KeyValuePair<FileInfo, string>>();
            var logs = Path.Combine(shareWork, "Logs");
            if (Directory.Exists(logs))
                foreach (var file in new DirectoryInfo(logs).GetFiles("*", SearchOption.AllDirectories))
                    copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, LogNames.Flat(file.FullName.Substring(logs.Length + 1)))));
            // Without a result share in the ISO's manifest, the device's tool writes Results beside itself.
            var results = Path.Combine(shareWork, RemoteRun.Folder, "Results");
            if (Directory.Exists(results))
                foreach (var file in new DirectoryInfo(results).GetFiles("*", SearchOption.AllDirectories))
                    copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, file.Name)));
            foreach (var name in new[] { "readiness.json", "result.json", Path.Combine(RemoteRun.Folder, RemoteRun.OutputFile) })
            {
                var file = new FileInfo(Path.Combine(shareWork, name));
                if (file.Exists) copies.Add(new KeyValuePair<FileInfo, string>(file, Path.Combine(local, file.Name)));
            }
            long total = Math.Max(1, copies.Sum(c => c.Key.Length)), done = 0;
            log.Info($"Copying {copies.Count} log files ({total / 1048576.0:0.#} MB) from the device…");
            foreach (var copy in copies)
            {
                if (!quiet) Cancellation.ThrowIfRequested();
                File.Copy(copy.Key.FullName, copy.Value, true);
                done += copy.Key.Length;
                if (!quiet) Ui.Progress("Copying the device's logs", (int)(done * 100 / total));
            }
            if (!quiet) Ui.EndProgress();
            log.Success("Logs copied to " + local);
        }
    }
}
