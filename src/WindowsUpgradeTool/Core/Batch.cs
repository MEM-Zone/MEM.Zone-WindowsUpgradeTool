using System;
using System.Collections.Generic;
using System.Linq;

namespace WindowsUpgradeTool.Core
{
    public enum BatchState
    {
        Waiting,
        /// <summary>Being reached, or copying the ISO: what the network has to carry, so only some devices at a time.</summary>
        Copying,
        /// <summary>Checks, repairs and Setup are running on the device itself.</summary>
        Upgrading,
        /// <summary>Setup is done there; the device restarts by its policy, and Results shows the rest.</summary>
        Ready,
        /// <summary>Nothing follows: a check, or an upgrade that needed no restart.</summary>
        Done,
        Offline,
        NeedsRestart,
        Blocked,
        Failed,
        Stopped,
    }

    public sealed class BatchDevice
    {
        public string Computer { get; set; }
        public BatchState State { get; set; }
        /// <summary>The step it's at, or why it stopped.</summary>
        public string Detail { get; set; } = "";
        public int? Percent { get; set; }
        /// <summary>The last error its process reported: why, should it end now.</summary>
        internal string Error { get; set; }
        /// <summary>NeedsRestart: the device goes on by itself after it.</summary>
        public bool Resumes { get; set; }
        /// <summary>Offline: when it's tried again.</summary>
        public DateTime RetryUtc { get; set; }

        public bool Active => State == BatchState.Copying || State == BatchState.Upgrading;

        public string Words
        {
            get
            {
                switch (State)
                {
                    case BatchState.Waiting: return "Waiting to start";
                    case BatchState.Copying:
                    case BatchState.Upgrading: return (Detail.Length > 0 ? Detail : "Starting") + (Percent is int percent ? $", {percent}%" : "");
                    case BatchState.Ready: return Detail.Length > 0 ? Detail : "Setup is ready; restarts to continue the upgrade";
                    case BatchState.Done: return "Finished";
                    case BatchState.Offline: return $"{(Detail.Length > 0 ? Detail : "Offline")}. Tried again every {Batch.RetryEvery.TotalMinutes:0} minutes.";
                    case BatchState.NeedsRestart: return Resumes ? "Restarts for its repairs when no user is signed in, then goes on" : "Needs a restart before the upgrade. Restart it, then start its upgrade again.";
                    case BatchState.Stopped: return "Stopped before the upgrade started";
                    default: return Detail.Length > 0 ? Detail : State == BatchState.Blocked ? "Can't upgrade yet" : "Failed";
                }
            }
        }
    }

    /// <summary>
    /// Several devices upgraded from one computer, side by side: which ones start next. Only so many copy the ISO at a time,
    /// the first few go ahead as a test, and after a few failures the rest isn't started.
    /// </summary>
    public sealed class Batch
    {
        public const int MaxDevices = 50;
        /// <summary>The first devices: the others start once these are ready.</summary>
        public const int TestDevices = 3;
        public const int MaxFailures = 3;
        /// <summary>An ISO on this computer goes out over its one network connection; from a share, each device fetches its own.</summary>
        public const int CopiesFromHere = 5, CopiesFromShare = 20;
        public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(10);

        private readonly int _copies;
        private int _failuresAllowed = MaxFailures;
        private int _wave;

        public Batch(IEnumerable<string> computers, bool testFirst, bool isoOnShare, int batchSize = MaxDevices)
        {
            if (batchSize < 1) throw new ArgumentOutOfRangeException(nameof(batchSize), batchSize, "Batch size must be at least 1.");
            BatchSize = batchSize;
            Devices = computers.Select(c => new BatchDevice { Computer = c }).ToList();
            TestFirst = testFirst && Devices.Count > TestDevices;
            _copies = isoOnShare ? CopiesFromShare : CopiesFromHere;
        }

        public List<BatchDevice> Devices { get; }
        public bool TestFirst { get; }
        public int BatchSize { get; }
        public int BatchCount => Devices.Count == 0 ? 0 : (Devices.Count + BatchSize - 1) / BatchSize;
        public int CurrentBatch => BatchCount == 0 ? 0 : _wave + 1;

        /// <summary>Too many failed: the others aren't started until someone says so (<see cref="Continue"/>).</summary>
        public bool Held => Count(BatchState.Failed) >= _failuresAllowed && Devices.Any(Startable);

        public bool Active => Devices.Any(d => d.Active);

        /// <summary>Nothing runs and nothing is left to start, apart from devices that are offline.</summary>
        public bool Settled => !Active && (Held || Count(BatchState.Waiting) == 0);

        /// <summary>Settled, and no offline device is waited for either.</summary>
        public bool Ended => !Active && !Devices.Any(Startable);

        /// <summary>The devices to start now, in the order given; offline ones come after those not tried yet.</summary>
        public List<BatchDevice> Next(DateTime nowUtc)
        {
            if (Held) return new List<BatchDevice>();
            AdvanceWave();
            int free = _copies - Count(BatchState.Copying);
            int ready = Count(BatchState.Ready) + Count(BatchState.Done);
            // One that's blocked, offline or fails doesn't test anything: the next one takes its place.
            if (TestFirst && ready < TestDevices) free = Math.Min(free, TestDevices - ready - Devices.Count(d => d.Active));
            var scope = Devices.Take(WaveEnd(_wave));
            return scope.Where(d => d.State == BatchState.Waiting)
                .Concat(scope.Where(d => d.State == BatchState.Offline && d.RetryUtc <= nowUtc))
                .Take(Math.Max(0, free)).ToList();
        }

        public void Continue() => _failuresAllowed = Count(BatchState.Failed) + MaxFailures;

        /// <summary>Nothing more is started; what runs on a device already goes on there.</summary>
        public void Stop()
        {
            foreach (var device in Devices.Where(Startable)) device.State = BatchState.Stopped;
        }

        /// <summary>What a device's own process reported.</summary>
        public static void Apply(BatchDevice device, RemoteEvent e)
        {
            if (e == null) return;
            switch (e.Kind)
            {
                case RemoteEvents.Step:
                    device.Detail = e.Text ?? "";
                    device.Percent = null;
                    if (!BeforeTheUpgrade.Contains(device.Detail)) device.State = BatchState.Upgrading;
                    break;
                case RemoteEvents.Progress: device.Percent = e.Number; break;
                case RemoteEvents.EndProgress: device.Percent = null; break;
                case RemoteEvents.Message:
                    if (e.Level == "Error") device.Error = e.Text;
                    break;
            }
        }

        /// <summary>The device's process ended.</summary>
        /// <param name="underway">Its upgrade goes on there: it's staged, or the device went away while it ran.</param>
        /// <param name="resumes">Nothing is staged there yet, but it goes on by itself after the restart its repairs need.</param>
        public static void End(BatchDevice device, int exitCode, bool underway, DateTime nowUtc, bool resumes = false)
        {
            device.Resumes = resumes;
            device.Percent = null;
            var error = device.Error ?? "";
            device.Detail = "";
            device.Error = null;
            switch (exitCode)
            {
                case ExitCode.Ok: device.State = BatchState.Done; break;
                case ExitCode.RestartRequired: device.State = underway ? BatchState.Ready : BatchState.NeedsRestart; break;
                case ExitCode.DeviceNoAnswer:
                case ExitCode.DeviceRestarting:
                    device.State = BatchState.Offline;
                    device.RetryUtc = nowUtc + RetryEvery;
                    // "PC01 wasn't found", without the advice after it: a name that's misspelt shows.
                    device.Detail = error.Split(new[] { ". " }, StringSplitOptions.None)[0];
                    break;
                case ExitCode.Blocked:
                case ExitCode.DevicePortsClosed:
                case ExitCode.DeviceAccessDenied:
                    device.State = BatchState.Blocked;
                    device.Detail = error;
                    break;
                case ExitCode.Cancelled:
                    device.State = underway ? BatchState.Ready : BatchState.Stopped;
                    if (underway) device.Detail = "The upgrade continues on the device";
                    break;
                default:
                    device.State = BatchState.Failed;
                    device.Detail = error;
                    break;
            }
        }

        /// <summary>"12 devices: 2 copying, 4 upgrading, 6 waiting", or "Batch 1 of 3 (120 devices): ..." when there are several batches.</summary>
        public string Summary()
        {
            var parts = new[]
            {
                Part(BatchState.Copying, "copying"), Part(BatchState.Upgrading, "upgrading"), Part(BatchState.Waiting, "waiting"), Part(BatchState.Ready, "ready"), Part(BatchState.Done, "finished"),
                Part(BatchState.Offline, "offline"), Part(BatchState.NeedsRestart, "to restart"), Part(BatchState.Blocked, "blocked"), Part(BatchState.Failed, "failed"),
                Part(BatchState.Stopped, "stopped"),
            };
            var head = BatchCount > 1 ? $"Batch {DisplayBatch()} of {BatchCount} ({Devices.Count} devices): " : $"{Devices.Count} devices: ";
            return head + string.Join(", ", parts.Where(p => p != null));
        }

        private int WaveEnd(int wave) => Math.Min((wave + 1) * BatchSize, Devices.Count);

        // Offline devices in an earlier wave don't stall the next wave; they still retry when due.
        private bool WaveComplete(int wave) => !Devices.Take(WaveEnd(wave)).Any(d => d.State == BatchState.Waiting || d.Active);

        private void AdvanceWave()
        {
            while (!Held && _wave + 1 < BatchCount && WaveComplete(_wave)) _wave++;
        }

        private int DisplayBatch()
        {
            if (BatchCount == 0) return 0;
            int wave = _wave;
            while (!Held && wave + 1 < BatchCount && WaveComplete(wave)) wave++;
            return wave + 1;
        }

        private string Part(BatchState state, string word) => Count(state) is int count && count > 0 ? $"{count} {word}" : null;

        private int Count(BatchState state) => Devices.Count(d => d.State == state);

        private static bool Startable(BatchDevice d) => d.State == BatchState.Waiting || d.State == BatchState.Offline;

        /// <summary>The launcher's steps, and the device's first: with an ISO on a share, that's when it copies it.</summary>
        private static readonly string[] BeforeTheUpgrade = { RemoteRun.ReachStep, RemoteRun.CopyStep, RemoteRun.RunStep, "Open the media" };
    }
}
