using System;

namespace Mosaic.Core
{
    /// <summary>
    /// Runs one action (a command or a system tick): executes it in deferred World mode, flushes the buffer,
    /// then delivers queued events, flushing again after each subscriber. Nested actions run immediately inside the outer one.
    /// </summary>
    public sealed class Simulation
    {
        private readonly World _world;
        private readonly EventBus _events;
        private readonly Action _flushWorld;
        private int _depth;

        public Simulation(World world, EventBus events)
        {
            _world = world ?? throw new ArgumentNullException(nameof(world));
            _events = events ?? throw new ArgumentNullException(nameof(events));
            _flushWorld = FlushWorld;
        }

        public World World => _world;
        public IEventBus Events => _events;

        public SimulationTrace Trace { get; internal set; }

        public ISimulationProfiler Profiler { get; internal set; }

        private readonly System.Collections.Generic.Dictionary<Type, string> _systemNames = new System.Collections.Generic.Dictionary<Type, string>();

        public bool IsRunning => _depth > 0;
        /// <summary>Set the fixed tick before external input; network drivers and replay set this automatically.</summary>
        public void BeginTick(long tick)
        {
            _world.EnsureWritable();
            if (tick <= 0 || IsRunning) throw new InvalidOperationException("Begin a positive tick between simulation actions.");
            _world.SimulationTick = tick;
        }

        public void Run(Action action)
        {
            _world.EnsureWritable();
            if (_depth > 0)
            {
                action();
                return;
            }

            Trace?.Enter("Run " + TraceFormat.OwnerOf(action), quiet: true);
            _depth++;
            try
            {
                using (_world.Defer())
                {
                    action();
                    Complete();
                }
            }
            finally
            {
                _depth--;
                Trace?.Exit();
            }
        }

        public TResult Run<TState, TResult>(Func<TState, TResult> action, TState state)
        {
            _world.EnsureWritable();
            if (_depth > 0)
                return action(state);

            _depth++;
            try
            {
                using (_world.Defer())
                {
                    var result = action(state);
                    Complete();
                    return result;
                }
            }
            finally
            {
                _depth--;
            }
        }

        public void Tick(ISystem system, float deltaTime)
        {
            _world.EnsureWritable();
            if (_world.Prediction != null && !_world.Prediction.AllowsSystem(system))
                return;
            if (_depth > 0)
            {
                TickProfiled(system, deltaTime);
                return;
            }

            Trace?.Enter(SystemLabel(system), quiet: true);
            _depth++;
            try
            {
                using (_world.Defer())
                {
                    TickProfiled(system, deltaTime);
                    Complete();
                }
            }
            finally
            {
                _depth--;
                Trace?.Exit();
            }
        }

        private static string SystemLabel(ISystem system) => "Tick " + system.GetType().Name;

        private void TickProfiled(ISystem system, float deltaTime)
        {
            using var action = _world.EnterSystem(system);
            var profiler = Profiler;
            if (profiler == null)
            {
                system.Tick(deltaTime);
                return;
            }

            if (!_systemNames.TryGetValue(system.GetType(), out var name))
                _systemNames.Add(system.GetType(), name = SystemLabel(system));

            profiler.Begin(name);
            try
            {
                system.Tick(deltaTime);
            }
            finally
            {
                profiler.End();
            }
        }

        private void Complete()
        {
            FlushWorld();
            _events.Dispatch(_flushWorld);
        }

        private void FlushWorld()
        {
            _world.Flush();

            var spawned = _world.DrainSpawned();
            for (var i = 0; i < spawned.Count; i++)
                _events.Publish(new EntitySpawned(spawned[i], _world.Get<Kind>(spawned[i]).Id));

            var destroyed = _world.DrainDestroyed();
            for (var i = 0; i < destroyed.Count; i++)
                _events.Publish(new EntityDestroyed(destroyed[i]));
        }
    }
}
