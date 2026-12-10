using System;

namespace WindowsUpgradeTool.Core
{
    /// <summary>
    /// A step made of a known number of parts, one DISM run each. Its bar covers the whole step in equal slices: it never goes
    /// back (each run, and a run's second bar, starts at 0) and stays under 100 while a part runs, because DISM draws a full
    /// bar and keeps working.
    /// </summary>
    public sealed class StepParts
    {
        public StepParts(int count)
        {
            Count = Math.Max(1, count);
        }

        public int Count { get; }

        /// <summary>The part running, from 1. A run past the count (a recovery unmount) stays on the last part.</summary>
        public int Number { get; private set; }

        /// <summary>The step's bar, 0 to 99.</summary>
        public int Value { get; private set; }

        public void Start()
        {
            Number = Math.Min(Number + 1, Count);
            Raise(0);
        }

        /// <summary>The running part's own percentage; null (DISM's bar is full but it still works) holds the bar.</summary>
        public void Progress(int? percent)
        {
            if (percent is int p) Raise(p);
        }

        private void Raise(int percent)
        {
            var done = Math.Max(1, Number) - 1 + Math.Max(0, Math.Min(100, percent)) / 100.0;
            Value = Math.Max(Value, Math.Min(99, (int)(done * 100 / Count)));
        }
    }
}
