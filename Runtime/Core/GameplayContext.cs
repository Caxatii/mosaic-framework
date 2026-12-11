using System;

namespace Mosaic.Core
{
    public enum GameplayContextMode { Simulation, Replica, Prediction }

    /// <summary>
    /// Shared objects of one world: World, buses, Simulation and log.
    /// throwOnSubscriberException enables strict mode for tests: subscriber exceptions and stale reads throw.
    /// </summary>
    public sealed class GameplayContext
    {
        public GameplayContext(ILog log = null, bool throwOnSubscriberException = false,
            GameplayContextMode mode = GameplayContextMode.Simulation)
        {
            if (mode != GameplayContextMode.Simulation && mode != GameplayContextMode.Replica && mode != GameplayContextMode.Prediction)
                throw new ArgumentOutOfRangeException(nameof(mode));
            Mode = mode;
            Log = log ?? NullLog.Instance;
            World = new World(mode != GameplayContextMode.Simulation) { StaleReads = throwOnSubscriberException ? StaleReadCheck.Throw : DefaultStaleReads };
            if (mode == GameplayContextMode.Prediction)
            {
                World.TrackActions = true;
                World.Prediction = new PredictionExecution(World);
            }
            World.StaleRead += (_, _, message) => Log.Warning(message);
            EventBus = new EventBus(Log) { ThrowOnSubscriberException = throwOnSubscriberException };
            EventBus.ActionWorld = World;
            Simulation = new Simulation(World, EventBus);
            Scheduler = new DomainScheduler(Simulation);
            Commands = new CommandBus(Simulation, Log);
            Timeline = new CommandTimeline(this);
        }

#if DEBUG || UNITY_EDITOR || DEVELOPMENT_BUILD
        private const StaleReadCheck DefaultStaleReads = StaleReadCheck.Warn;
#else
        private const StaleReadCheck DefaultStaleReads = StaleReadCheck.Off;
#endif

        public GameplayContextMode Mode { get; }
        public bool IsReplaying => World.Prediction?.IsReplaying ?? false;
        public long? PredictionTick => World.Prediction?.IsActive == true ? World.Prediction.Tick : (long?)null;
        public World World { get; }
        public EventBus EventBus { get; }
        public IEventBus Events => EventBus;
        public Simulation Simulation { get; }
        public DomainScheduler Scheduler { get; }
        public CommandTimeline Timeline { get; }
        public CommandBus Commands { get; }
        public ILog Log { get; }

        /// <summary>Receives the time of every system tick, command and event subscriber; null (default) costs nothing.</summary>
        public ISimulationProfiler Profiler
        {
            get => Simulation.Profiler;
            set
            {
                Simulation.Profiler = value;
                EventBus.Profiler = value;
            }
        }

        public SimulationTrace Trace
        {
            get => Simulation.Trace;
            set
            {
                Simulation.Trace = value;
                EventBus.Trace = value;
            }
        }
    }
}
