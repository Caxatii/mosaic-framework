using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Runs one-shot gameplay actions on a world's fixed simulation ticks.</summary>
    public sealed class DomainScheduler
    {
        private readonly Simulation _simulation;
        private readonly LinkedList<ScheduledAction> _conditions = new LinkedList<ScheduledAction>();
        private readonly List<ScheduledAction> _timers = new List<ScheduledAction>();
        private readonly List<ScheduledAction> _candidates = new List<ScheduledAction>();
        private long _nextOrder;
        private long _tickIndex;
        private int _ticksPerSecond;
        private bool _running;

        internal DomainScheduler(Simulation simulation) => _simulation = simulation;

        /// <summary>
        /// Runs the action on the first fixed tick at or after the delay measured from the latest
        /// scheduler tick (or tick zero before the first tick). Zero delay waits for the next tick.
        /// </summary>
        public ScheduledAction After(TimeSpan delay, Action action)
        {
            if (delay < TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(delay));

            var entry = Register(action);
            entry.Deadline = _ticksPerSecond == 0
                ? delay.Ticks
                : ElapsedAt(_tickIndex) + ScaledDelay(delay.Ticks);
            entry.TimerIndex = _timers.Count;
            _timers.Add(entry);
            MoveEarlier(entry.TimerIndex);
            return entry;
        }

        /// <summary>
        /// Checks the predicate once per scheduler phase until it returns true, then runs the
        /// action once. Registrations made during a scheduler phase are eligible the next tick.
        /// </summary>
        public ScheduledAction When(Func<bool> predicate, Action action)
        {
            if (predicate == null)
                throw new ArgumentNullException(nameof(predicate));

            var entry = Register(action);
            entry.Predicate = predicate;
            entry.ConditionNode = _conditions.AddLast(entry);
            return entry;
        }

        /// <summary>Runs the scheduler phase after external input and before systems for this tick.</summary>
        public void Tick(long tickIndex, int ticksPerSecond)
        {
            _simulation.World.EnsureWritable();
            if (_simulation.World.IsPrediction)
                throw new InvalidOperationException("Scheduled delegates are not rollback state. Keep the scheduler authoritative.");
            if (_running || _simulation.IsRunning)
                throw new InvalidOperationException("The scheduler phase cannot run inside another simulation action.");
            if (tickIndex <= _tickIndex)
                throw new ArgumentOutOfRangeException(nameof(tickIndex));
            if (ticksPerSecond <= 0 || (_ticksPerSecond != 0 && ticksPerSecond != _ticksPerSecond))
                throw new ArgumentOutOfRangeException(nameof(ticksPerSecond));

            if (_ticksPerSecond == 0)
            {
                _ticksPerSecond = ticksPerSecond;
                // The conversion is monotonic, so the existing deadline heap remains valid.
                foreach (var timer in _timers)
                    timer.Deadline = ScaledDelay((long)timer.Deadline);
            }

            _tickIndex = tickIndex;
            var elapsed = _timers.Count > 0 ? ElapsedAt(tickIndex) : 0;
            var hasDueTimers = _timers.Count > 0 && _timers[0].Deadline <= elapsed;
            if (!hasDueTimers && _conditions.Count == 0)
                return;

            _running = true;
            try
            {
                if (hasDueTimers)
                    CollectDueTimers(0, elapsed);
                foreach (var condition in _conditions)
                    _candidates.Add(condition);

                if (hasDueTimers)
                    SortCandidates();

                foreach (var entry in _candidates)
                {
                    if (entry.Predicate != null && !entry.Predicate())
                        continue;

                    // An earlier candidate or this entry's predicate may have canceled it.
                    var action = entry.Action;
                    if (action == null)
                        continue;
                    entry.Cancel();
                    _simulation.Run(action);
                }
            }
            finally
            {
                _candidates.Clear();
                _running = false;
            }
        }

        internal void Remove(ScheduledAction entry)
        {
            if (entry.ConditionNode != null)
                _conditions.Remove(entry.ConditionNode);
            else
                RemoveTimer(entry.TimerIndex);
        }

        private ScheduledAction Register(Action action)
        {
            if (action == null)
                throw new ArgumentNullException(nameof(action));

            return new ScheduledAction(this, checked(_nextOrder++), action);
        }

        // Keep time in integral units of one TimeSpan tick divided by the fixed rate.
        private static decimal ElapsedAt(long tickIndex) => (decimal)tickIndex * TimeSpan.TicksPerSecond;

        private decimal ScaledDelay(long delayTicks) =>
            Math.Max(TimeSpan.TicksPerSecond, (decimal)delayTicks * _ticksPerSecond);

        private void CollectDueTimers(int index, decimal elapsed)
        {
            if (index >= _timers.Count || _timers[index].Deadline > elapsed)
                return;

            _candidates.Add(_timers[index]);
            if (index < _timers.Count / 2)
            {
                CollectDueTimers(index * 2 + 1, elapsed);
                CollectDueTimers(index * 2 + 2, elapsed);
            }
        }

        // Sort the reusable phase snapshot by registration order without allocating sort state.
        private void SortCandidates()
        {
            for (var index = _candidates.Count / 2 - 1; index >= 0; index--)
                MoveCandidateDown(index, _candidates.Count);

            for (var last = _candidates.Count - 1; last > 0; last--)
            {
                var largest = _candidates[0];
                _candidates[0] = _candidates[last];
                _candidates[last] = largest;
                MoveCandidateDown(0, last);
            }
        }

        private void MoveCandidateDown(int index, int count)
        {
            var entry = _candidates[index];
            while (index < count / 2)
            {
                var child = index * 2 + 1;
                var right = child + 1;
                if (right < count && _candidates[right].Order > _candidates[child].Order)
                    child = right;
                if (entry.Order >= _candidates[child].Order)
                    break;

                _candidates[index] = _candidates[child];
                index = child;
            }
            _candidates[index] = entry;
        }

        private void RemoveTimer(int index)
        {
            var lastIndex = _timers.Count - 1;
            var last = _timers[lastIndex];
            _timers.RemoveAt(lastIndex);
            if (index == lastIndex)
                return;

            _timers[index] = last;
            last.TimerIndex = index;
            if (index > 0 && last.Deadline < _timers[(index - 1) / 2].Deadline)
                MoveEarlier(index);
            else
                MoveLater(index);
        }

        private void MoveEarlier(int index)
        {
            while (index > 0)
            {
                var parent = (index - 1) / 2;
                if (_timers[parent].Deadline <= _timers[index].Deadline)
                    return;
                Swap(index, parent);
                index = parent;
            }
        }

        private void MoveLater(int index)
        {
            while (index < _timers.Count / 2)
            {
                var child = index * 2 + 1;
                var right = child + 1;
                if (right < _timers.Count && _timers[right].Deadline < _timers[child].Deadline)
                    child = right;
                if (_timers[index].Deadline <= _timers[child].Deadline)
                    return;
                Swap(index, child);
                index = child;
            }
        }

        private void Swap(int first, int second)
        {
            var entry = _timers[first];
            _timers[first] = _timers[second];
            _timers[first].TimerIndex = first;
            _timers[second] = entry;
            entry.TimerIndex = second;
        }
    }

    /// <summary>A handle for canceling a one-shot gameplay registration.</summary>
    public sealed class ScheduledAction : IDisposable
    {
        private DomainScheduler _scheduler;

        internal ScheduledAction(DomainScheduler scheduler, long order, Action action)
        {
            _scheduler = scheduler;
            Order = order;
            Action = action;
        }

        internal long Order { get; }
        internal Action Action { get; private set; }
        internal Func<bool> Predicate { get; set; }
        internal LinkedListNode<ScheduledAction> ConditionNode { get; set; }
        internal decimal Deadline { get; set; }
        internal int TimerIndex { get; set; }

        /// <summary>Removes the registration. Repeated calls and calls after execution have no effect.</summary>
        public void Cancel()
        {
            var scheduler = _scheduler;
            if (scheduler == null)
                return;

            scheduler.Remove(this);
            _scheduler = null;
            Action = null;
            Predicate = null;
            ConditionNode = null;
        }

        public void Dispose() => Cancel();
    }
}
