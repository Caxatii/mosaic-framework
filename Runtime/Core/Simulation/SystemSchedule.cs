using System;
using System.Collections;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Dispatches systems in registration order on the simulation ticks where they are due.</summary>
    public sealed class SystemSchedule : IReadOnlyList<ISystem>
    {
        private readonly List<Entry> _entries = new List<Entry>();

        public int Count => _entries.Count;
        public ISystem this[int index] => _entries[index].System;

        public IEnumerator<ISystem> GetEnumerator()
        {
            foreach (var entry in _entries)
                yield return entry.System;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        public void EveryTick(ISystem system) => EveryTick(system, Prediction.FromPolicy);
        public void EveryTick(ISystem system, Prediction prediction) => _entries.Add(new Entry(system, 0, prediction));

        /// <summary>
        /// Runs the system on the first tick at or after each interval deadline, starting one interval after tick zero.
        /// Intervals shorter than a tick run once per tick with the fixed step as their delta.
        /// </summary>
        public void Every(TimeSpan period, ISystem system) => Every(period, system, Prediction.FromPolicy);

        public void Every(TimeSpan period, ISystem system, Prediction prediction)
        {
            if (period <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(period));

            _entries.Add(new Entry(system, period.Ticks, prediction));
        }

        /// <summary>Runs the scheduled tick for a local clock or a session that already started its tick.</summary>
        public void RunFixedTick(GameplayContext context, long tick, int ticksPerSecond, bool localClock,
            Action beforeAuthorityTick = null, Action afterAuthorityTick = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (tick <= 0) throw new ArgumentOutOfRangeException(nameof(tick));
            if (ticksPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));

            if (localClock) context.Simulation.BeginTick(tick);
            var authority = context.Mode == GameplayContextMode.Simulation && !context.IsReplaying;
            if (authority) beforeAuthorityTick?.Invoke();

            // Recorded commands precede the tick marker, including commands sampled by the callback.
            if (localClock) context.Commands.Recording?.RecordTick(1f / ticksPerSecond);
            if (authority) context.Scheduler.Tick(tick, ticksPerSecond);

            context.Timeline.Tick(tick);
            Tick(context.Simulation, tick, ticksPerSecond);
            if (authority) afterAuthorityTick?.Invoke();
        }

        public void Tick(Simulation simulation, long tickIndex, int ticksPerSecond)
        {
            if (simulation == null)
                throw new ArgumentNullException(nameof(simulation));
            if (tickIndex <= 0)
                throw new ArgumentOutOfRangeException(nameof(tickIndex));
            if (ticksPerSecond <= 0)
                throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));

            var stepSeconds = 1f / ticksPerSecond;
            simulation.World.SimulationTick = tickIndex;
            var stepTimeSpanTicks = TimeSpan.TicksPerSecond / ticksPerSecond;
            var count = _entries.Count;
            for (var i = 0; i < count; i++)
            {
                var entry = _entries[i];
                if (entry.PeriodTicks <= stepTimeSpanTicks)
                {
                    entry.Tick(simulation, stepSeconds);
                    continue;
                }

                var elapsed = (decimal)tickIndex * TimeSpan.TicksPerSecond;
                var period = (decimal)entry.PeriodTicks * ticksPerSecond;
                // Both products are integral and exact across the input range. A deadline fell in
                // this tick when the remainder is less than one fixed step.
                if (elapsed % period < TimeSpan.TicksPerSecond)
                    entry.Tick(simulation, (float)((double)entry.PeriodTicks / TimeSpan.TicksPerSecond));
            }
        }

        private readonly struct Entry
        {
            private readonly bool _predictLocally;
            public Entry(ISystem system, long periodTicks, Prediction prediction)
            {
                System = system ?? throw new ArgumentNullException(nameof(system));
                _predictLocally = prediction.IsLocal();
                PeriodTicks = periodTicks;
            }

            public void Tick(Simulation simulation, float delta)
            {
                var execution = simulation.World.Prediction;
                if (execution == null) { simulation.Tick(System, delta); return; }
                var previous = execution.ScheduledLocalSystem;
                execution.ScheduledLocalSystem = _predictLocally ? System : null;
                try { simulation.Tick(System, delta); }
                finally { execution.ScheduledLocalSystem = previous; }
            }

            public ISystem System { get; }
            public long PeriodTicks { get; }
        }
    }
}
