using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using WindowsUpgradeTool.Core;
using WindowsUpgradeTool.Platform;

namespace WindowsUpgradeTool.Flows
{
    /// <summary>
    /// Several devices side by side, each through a process of its own: the same remote run as a single device's, which keeps
    /// one device's progress, cancelling and sign-in apart from the next one's. Their events arrive here as a device's do.
    /// </summary>
    internal sealed class BatchRun : IDisposable
    {
        private readonly object _gate = new object();
        private readonly Options _options;
        private readonly string _password;
        private readonly Logger _log;
        private readonly Dictionary<BatchDevice, Process> _processes = new Dictionary<BatchDevice, Process>();
        private readonly Timer _timer;
        private readonly int _pilotTarget;
        private readonly bool _manualPilot;
        private readonly HashSet<string> _pilotNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private bool _pilotReleased;

        public BatchRun(Options o, Logger log) : this(o, log, 0, null) { }

        /// <param name="pilotCount">Number of pilot devices to finish before starting the rest (0 uses default: 3 for ISO upgrades when not AllAtOnce).</param>
        /// <param name="manualPilot">Explicit list of pilot computer names; when non-empty, they go first and the rest wait until they succeed or Continue() is called.</param>
        public BatchRun(Options o, Logger log, int pilotCount, ICollection<string> manualPilot)
        {
            _options = o;
            _password = o.RemotePassword;
            _log = log;
            var computers = RemoteRun.Computers(o.Computer);
            if (manualPilot != null && manualPilot.Count > 0)
            {
                var requested = new HashSet<string>(
                    manualPilot.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => RemoteRun.Computer(p) ?? p.Trim()),
                    StringComparer.OrdinalIgnoreCase);
                var pilots = computers.Where(c => requested.Contains(c)).ToList();
                if (pilots.Count > 0)
                {
                    foreach (var p in pilots) _pilotNames.Add(p);
                    computers = pilots.Concat(computers.Where(c => !_pilotNames.Contains(c))).ToList();
                    _manualPilot = _pilotNames.Count < computers.Count;
                }
            }
            if (!_manualPilot && pilotCount > 0 && pilotCount < computers.Count)
                _pilotTarget = pilotCount;

            bool needsIso = RemoteFlow.NeedsIso(o);
            bool useBuiltInPilot = !_manualPilot && _pilotTarget == 0 && !o.AllAtOnce && needsIso;
            bool highConcurrency = !needsIso || RemoteRun.IsShare(o.Iso);
            Batch = new Batch(computers, useBuiltInPilot, highConcurrency);
            _timer = new Timer(_ => StartNext(), null, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        }

        private Batch Batch { get; }

        /// <summary>A look at the batch, while nothing changes it.</summary>
        public T Read<T>(Func<Batch, T> read)
        {
            lock (_gate) return read(Batch);
        }

        public void Continue()
        {
            lock (_gate)
            {
                _pilotReleased = true;
                Batch.Continue();
            }
            StartNext();
        }

        /// <summary>Nothing more is started, and copies under way are cancelled. An upgrade that runs on its device goes on there.</summary>
        public void Stop()
        {
            List<Process> running;
            lock (_gate)
            {
                Batch.Stop();
                running = _processes.Values.ToList();
            }
            foreach (var process in running)
                try
                {
                    process.StandardInput.Close();
                }
                catch (Exception ex) when (ex is IOException || ex is InvalidOperationException)
                {
                    // It has just ended by itself.
                }
        }

        public void Dispose()
        {
            _timer.Dispose();
            Stop();
        }

        private void StartNext()
        {
            lock (_gate)
            {
                if (Batch.Held) return;
                var next = Batch.Next(DateTime.UtcNow);
                if (!_pilotReleased && _manualPilot)
                {
                    int pilotReady = Batch.Devices.Count(d => _pilotNames.Contains(d.Computer) && (d.State == BatchState.Ready || d.State == BatchState.Done));
                    if (pilotReady < _pilotNames.Count)
                        next = next.Where(d => _pilotNames.Contains(d.Computer)).ToList();
                }
                else if (!_pilotReleased && _pilotTarget > 0)
                {
                    int ready = Batch.Devices.Count(d => d.State == BatchState.Ready || d.State == BatchState.Done);
                    int active = Batch.Devices.Count(d => d.Active);
                    if (ready < _pilotTarget)
                        next = next.Take(Math.Max(0, _pilotTarget - ready - active)).ToList();
                }
                foreach (var device in next)
                    Start(device);
            }
        }

        private void Start(BatchDevice device)
        {
            device.State = BatchState.Copying;
            device.Detail = RemoteRun.ReachStep;
            var args = RemoteRun.Join(RemoteRun.LauncherArgs(_options, device.Computer));
            var process = new Process
            {
                EnableRaisingEvents = true,
                StartInfo = new ProcessStartInfo(Paths.RunningExe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false),
                },
            };
            process.StartInfo.EnvironmentVariables[RemoteEvents.Variable] = "1";
            process.StartInfo.EnvironmentVariables[BatchFlow.Variable] = "1";
            process.OutputDataReceived += (s, e) =>
            {
                BatchState before, after;
                lock (_gate)
                {
                    before = device.State;
                    Batch.Apply(device, RemoteEvents.Parse(e.Data));
                    after = device.State;
                }
                // Its copy is done: the next device's can begin.
                if (before != after) StartNext();
            };
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                // Never on the command line, where other programs can read it.
                // As UTF-8 on both ends: the code page of a window's process and a console's differ.
                var line = new UTF8Encoding(false).GetBytes((_password ?? "") + "\n");
                process.StandardInput.BaseStream.Write(line, 0, line.Length);
                process.StandardInput.BaseStream.Flush();
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is IOException)
            {
                device.State = BatchState.Failed;
                device.Detail = ex.Message;
                _log.Error($"{device.Computer}: {ex.Message}");
                return;
            }
            _processes[device] = process;
            _log.Info($"{device.Computer}: started.");
            new Thread(() => WaitFor(device, process)) { IsBackground = true, Name = "Batch " + device.Computer }.Start();
        }

        private void WaitFor(BatchDevice device, Process process)
        {
            // Without a time limit, this also waits for the last of its output.
            process.WaitForExit();
            int code = process.ExitCode;
            process.Dispose();
            var pending = Pending.Read().Find(device.Computer);
            bool resumes = pending?.Repairing == true;
            lock (_gate)
            {
                _processes.Remove(device);
                Batch.End(device, code, pending != null && !resumes, DateTime.UtcNow, resumes);
                var line = $"{device.Computer}: {device.Words}";
                if (device.State == BatchState.Failed) _log.Error(line);
                else if (device.State == BatchState.Ready || device.State == BatchState.Done) _log.Success(line);
                else _log.Warn(line);
            }
            StartNext();
        }
    }

    internal static class BatchFlow
    {
        /// <summary>Set for a batch's processes: the password and the order to stop come over standard input.</summary>
        public const string Variable = "WINDOWSUPGRADETOOL_BATCH";

        /// <summary>The console's batch: a line for each change, until nothing is left to start or to wait for.</summary>
        public static int Run(Options o, Logger log)
        {
            if (!SystemProbe.IsAdmin())
            {
                log.Error("A remote run needs an elevated prompt here.");
                return ExitCode.Blocked;
            }
            if (o.RemoteUser != null && o.RemotePassword == null) o.RemotePassword = Ui.ReadSecret($"Password for {o.RemoteUser}: ");
            var computers = RemoteRun.Computers(o.Computer);
            int batches = RemoteRun.BatchCount(computers.Count);
            if (computers.Count > Batch.MaxDevices)
                log.Warn($"{computers.Count} devices exceed the {Batch.MaxDevices}-device limit per batch. The rest will proceed in {batches} batches of up to {Batch.MaxDevices}.");
            var detail = computers.Count > Batch.MaxDevices
                ? $"They run unattended in {batches} batches of up to {Batch.MaxDevices} and restart when no user is signed in."
                : "They run unattended and restart when no user is signed in.";
            if (!o.Yes && !Ui.Confirm($"Run {o.Command.ToString().ToLowerInvariant()} on {computers.Count} devices?", detail))
                return ExitCode.Cancelled;
            using (var run = new BatchRun(o, log))
            {
                string shown = null;
                while (!run.Read(b => b.Settled))
                {
                    Cancellation.ThrowIfRequested();
                    var summary = run.Read(b => b.Summary());
                    if (summary != shown) log.Info(shown = summary);
                    Thread.Sleep(1000);
                }
                log.Info(run.Read(b => b.Summary()));
                if (run.Read(b => b.Held)) log.Error($"{Batch.MaxFailures} devices failed, so the others weren't started.");
                var devices = run.Read(b => b.Devices.ToList());
                foreach (var device in devices) log.Info($"  {device.Computer}: {(device.State == BatchState.Offline ? device.Detail : device.Words)}");
                return Worst(devices.Select(d => d.State).ToList());
            }
        }

        private static int Worst(ICollection<BatchState> states) =>
            states.Contains(BatchState.Failed) ? ExitCode.Failed
            : states.Contains(BatchState.Blocked) ? ExitCode.Blocked
            : states.Contains(BatchState.Offline) ? ExitCode.DeviceNoAnswer
            : states.Contains(BatchState.Waiting) || states.Contains(BatchState.Stopped) ? ExitCode.Cancelled
            : states.Contains(BatchState.NeedsRestart) || states.Contains(BatchState.Ready) ? ExitCode.RestartRequired
            : ExitCode.Ok;

        /// <summary>In a batch's process: its password, then a watch on standard input, which closes when the batch stops or its window is gone.</summary>
        public static void ListenToLauncher(Options o)
        {
            if (Environment.GetEnvironmentVariable(Variable) != "1") return;
            var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var password = input.ReadLine();
            if (o.RemoteUser != null) o.RemotePassword = password;
            new Thread(() =>
            {
                while (input.ReadLine() != null) { }
                Cancellation.Request(out _);
            }) { IsBackground = true, Name = "Launcher" }.Start();
        }
    }
}
