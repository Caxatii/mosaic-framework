using System;

namespace Mosaic.Core
{
    /// <summary>Converts elapsed game time into fixed simulation ticks and retains unprocessed time.</summary>
    public sealed class FixedStepClock
    {
        private const double TickTolerance = 1e-9;

        private readonly int _maxTicksPerFrame;
        private double _pendingTicks;

        public FixedStepClock(int ticksPerSecond = 60, int maxTicksPerFrame = 8)
        {
            if (ticksPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));
            if (maxTicksPerFrame <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxTicksPerFrame));

            TicksPerSecond = ticksPerSecond;
            _maxTicksPerFrame = maxTicksPerFrame;
        }

        public long TickIndex { get; private set; }
        public int TicksPerSecond { get; }
        public float StepSeconds => 1f / TicksPerSecond;

        /// <summary>Fraction of a step available for interpolation, capped at one during catch-up.</summary>
        public float Alpha => (float)Math.Min(1, _pendingTicks);

        /// <summary>
        /// Runs up to the per-frame limit. A zero elapsed frame leaves pending time untouched.
        /// The optional stop condition is checked before each due tick.
        /// </summary>
        public int Advance(double elapsed, Action step, Func<bool> stop = null)
        {
            if (step == null)
                throw new ArgumentNullException(nameof(step));

            var pendingTicks = _pendingTicks + elapsed * TicksPerSecond;
            if (elapsed < 0 || double.IsNaN(pendingTicks) || double.IsInfinity(pendingTicks))
                throw new ArgumentOutOfRangeException(nameof(elapsed));
            if (elapsed == 0)
                return 0;

            _pendingTicks = pendingTicks;
            var ticks = 0;
            while (ticks < _maxTicksPerFrame && _pendingTicks >= 1 - TickTolerance && stop?.Invoke() != true)
            {
                _pendingTicks = Math.Max(0, _pendingTicks - 1);
                Step(step);
                ticks++;
            }

            return ticks;
        }

        /// <summary>Runs one tick without consuming accumulated game time.</summary>
        public void Step(Action step)
        {
            if (step == null)
                throw new ArgumentNullException(nameof(step));

            TickIndex = checked(TickIndex + 1);
            step();
        }
    }
}
