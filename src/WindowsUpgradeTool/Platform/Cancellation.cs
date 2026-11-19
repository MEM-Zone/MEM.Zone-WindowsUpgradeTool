using System;
using System.Threading;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Cancel for the one running command. What can stop at once is stopped and cleaned up: offline DISM, downloads,
    /// copies, hashing. Online servicing of the running Windows finishes its current operation first, because killing it
    /// can damage the component store. Setup refuses: it can't be stopped safely.
    /// </summary>
    internal static class Cancellation
    {
        private static volatile bool _requested;
        private static volatile string _blocked;
        private static volatile string _deferred;
        private static int _recovering;

        public static void Reset()
        {
            _requested = false;
            _blocked = null;
            _deferred = null;
        }

        /// <summary>Asks the run to stop; false, with the reason, when it can't stop now.</summary>
        public static bool Request(out string message)
        {
            if (_blocked != null)
            {
                message = $"Can't stop now: {_blocked}.";
                return false;
            }
            _requested = true;
            message = _deferred != null
                ? $"Stopping once {_deferred} has finished; it can't be interrupted safely."
                : "Stopping and cleaning up…";
            return true;
        }

        /// <summary>False while clean-up after a cancel runs, so that clean-up itself is never cut short.</summary>
        public static bool Requested => _requested && Volatile.Read(ref _recovering) == 0;

        public static void ThrowIfRequested()
        {
            if (Requested) throw new OperationCanceledException("Cancelled.");
        }

        /// <summary>While Setup runs: cancelling is refused.</summary>
        public static IDisposable Block(string reason)
        {
            _blocked = reason;
            return new Scope(() => _blocked = null);
        }

        /// <summary>While Windows services itself: a cancel waits for the operation to finish.</summary>
        public static IDisposable Defer(string what)
        {
            _deferred = what;
            return new Scope(() => _deferred = null);
        }

        /// <summary>Clean-up that has to run to the end, cancel or not (unmounting, removing partial files).</summary>
        public static IDisposable Recovering()
        {
            Interlocked.Increment(ref _recovering);
            return new Scope(() => Interlocked.Decrement(ref _recovering));
        }

        private sealed class Scope : IDisposable
        {
            private Action _end;

            public Scope(Action end) => _end = end;

            public void Dispose()
            {
                _end?.Invoke();
                _end = null;
            }
        }
    }
}
