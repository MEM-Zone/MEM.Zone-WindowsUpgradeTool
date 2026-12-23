using System;
using System.Runtime.ExceptionServices;
using System.Security.Principal;
using System.Threading;

namespace WindowsUpgradeTool.Platform
{
    /// <summary>
    /// Cancel for the one running command. What can stop at once is stopped and cleaned up: offline DISM, downloads,
    /// copies, hashing, and blocking remote connection waits. Online servicing of the running Windows finishes its current
    /// operation first, because killing it can damage the component store. Setup refuses: it can't be stopped safely.
    /// </summary>
    internal static class Cancellation
    {
        private static volatile bool _requested;
        private static volatile string _blocked;
        private static volatile string _deferred;
        private static int _recovering;
        private static CancellationTokenSource _cts = new CancellationTokenSource();

        public static void Reset()
        {
            _requested = false;
            _blocked = null;
            _deferred = null;
            // Don't dispose the old source: a late background IO thread may still read its token.
            Interlocked.Exchange(ref _cts, new CancellationTokenSource());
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
            try
            {
                Volatile.Read(ref _cts)?.Cancel();
            }
            catch (ObjectDisposedException) { }
            message = _deferred != null
                ? $"Stopping once {_deferred} has finished; it can't be interrupted safely."
                : "Stopping and cleaning up…";
            return true;
        }

        /// <summary>False while clean-up after a cancel runs, so that clean-up itself is never cut short.</summary>
        public static bool Requested => _requested && Volatile.Read(ref _recovering) == 0;

        /// <summary>Cancellation token for waits and probes; returns <see cref="CancellationToken.None"/> while recovering.</summary>
        public static CancellationToken Token =>
            Volatile.Read(ref _recovering) > 0 ? CancellationToken.None : (Volatile.Read(ref _cts)?.Token ?? CancellationToken.None);

        public static void ThrowIfRequested()
        {
            if (Requested) throw new OperationCanceledException("Cancelled.");
        }

        /// <summary>Sleeps up to <paramref name="duration"/>, waking immediately when cancelled.</summary>
        public static void Wait(TimeSpan duration)
        {
            ThrowIfRequested();
            var token = Token;
            if (token.CanBeCanceled)
            {
                try { token.WaitHandle.WaitOne(duration); }
                catch (ObjectDisposedException) { }
            }
            else
            {
                Thread.Sleep(duration);
            }
            ThrowIfRequested();
        }

        /// <summary>
        /// Runs a blocking call (SMB, SCM, DNS) on a background thread so Cancel returns immediately.
        /// Preserves the calling thread's impersonation identity. If cancelled before completion, a late result is passed
        /// to <paramref name="onLateResult"/> (or disposed if it implements <see cref="IDisposable"/>).
        /// </summary>
        public static T RunCancellable<T>(Func<T> work, Action<T> onLateResult = null)
        {
            ThrowIfRequested();
            var token = Token;
            if (!token.CanBeCanceled) return work();
            var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
            var done = new ManualResetEventSlim(false);
            int completed = 0;
            T result = default;
            Exception error = null;
            void ReleaseLate(T value)
            {
                try
                {
                    if (onLateResult != null) onLateResult(value);
                    else (value as IDisposable)?.Dispose();
                }
                catch { }
            }
            var thread = new Thread(() =>
            {
                try
                {
                    if (identity != null)
                    {
                        using (identity)
                        using (identity.Impersonate())
                            result = work();
                    }
                    else
                    {
                        result = work();
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                if (Interlocked.CompareExchange(ref completed, 1, 0) == 0)
                    done.Set();
                else if (error == null)
                    ReleaseLate(result);
            })
            {
                IsBackground = true,
                Name = "CancellableIO",
            };
            thread.Start();
            int index = WaitHandle.WaitAny(new[] { done.WaitHandle, token.WaitHandle });
            if (index == 1)
            {
                if (Interlocked.CompareExchange(ref completed, 2, 0) == 1 && error == null)
                    ReleaseLate(result);
                throw new OperationCanceledException("Cancelled.");
            }
            if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
            return result;
        }

        public static void RunCancellable(Action work) => RunCancellable<object>(() => { work(); return null; });

        /// <summary>
        /// Runs best-effort cleanup (e.g. removing a remote .partial file or service after Cancel) with a hard timeout so a
        /// dead network share can't stall cancellation. Returns true only if <paramref name="work"/> completed without error.
        /// </summary>
        public static bool TryWithTimeout(Action work, TimeSpan timeout)
        {
            var identity = WindowsIdentity.GetCurrent(ifImpersonating: true);
            var done = new ManualResetEventSlim(false);
            bool succeeded = false;
            var thread = new Thread(() =>
            {
                try
                {
                    if (identity != null)
                    {
                        using (identity)
                        using (identity.Impersonate())
                            work();
                    }
                    else
                    {
                        work();
                    }
                    succeeded = true;
                }
                catch { }
                finally
                {
                    done.Set();
                }
            })
            {
                IsBackground = true,
                Name = "BoundedCleanup",
            };
            thread.Start();
            return done.Wait(timeout) && succeeded;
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
