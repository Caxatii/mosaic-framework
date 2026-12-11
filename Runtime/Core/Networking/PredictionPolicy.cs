using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    public enum PredictionError { NotPredicted, NotInitialized, HistoryFull, QueueFull, Faulted }

    /// <summary>Configurable rule execution for selected entities. Queries retain full visible-world access.</summary>
    public sealed class PredictionPolicy
    {
        private readonly Func<Entity, bool> _entities;
        private readonly Dictionary<Type, bool> _commands = new();
        private readonly Dictionary<Type, bool> _systems = new();
        private readonly Dictionary<Type, bool> _reactions = new();
        private bool _frozen;
        private Func<int, bool> _spawns;
        private Func<Entity, bool> _despawns;
        public NetworkDefault DefaultBehavior { get; }
        public PredictionPolicy(Func<Entity, bool> entities, NetworkDefault defaultBehavior = NetworkDefault.Deny)
        {
            _entities = entities ?? throw new ArgumentNullException(nameof(entities));
            if (defaultBehavior != NetworkDefault.Deny && defaultBehavior != NetworkDefault.Allow) throw new ArgumentOutOfRangeException(nameof(defaultBehavior));
            DefaultBehavior = defaultBehavior;
        }
        public PredictionPolicy AllowCommand<T>() where T : struct, ICommand { Add(_commands, typeof(T), true); return this; }
        public PredictionPolicy AllowSystem<T>() where T : ISystem { Add(_systems, typeof(T), true); return this; }
        public PredictionPolicy AllowReaction<T>() where T : Reaction { Add(_reactions, typeof(T), true); return this; }
        public PredictionPolicy AllowSpawns(Func<int, bool> kinds)
        { if (_frozen) throw new InvalidOperationException("Prediction policy is frozen."); _spawns = kinds ?? throw new ArgumentNullException(nameof(kinds)); return this; }
        internal bool Spawn(int kind) => _spawns?.Invoke(kind) == true;
        public PredictionPolicy AllowDespawns(Func<Entity, bool> entities)
        { if (_frozen) throw new InvalidOperationException("Prediction policy is frozen."); _despawns = entities ?? throw new ArgumentNullException(nameof(entities)); return this; }
        internal bool Despawn(Entity entity) => _despawns?.Invoke(entity) == true;
        public PredictionPolicy DenyCommand<T>() where T : struct, ICommand { Add(_commands, typeof(T), false); return this; }
        public PredictionPolicy DenySystem<T>() where T : ISystem { Add(_systems, typeof(T), false); return this; }
        public PredictionPolicy DenyReaction<T>() where T : Reaction { Add(_reactions, typeof(T), false); return this; }
        private void Add(Dictionary<Type, bool> set, Type type, bool allow)
        {
            if (_frozen) throw new InvalidOperationException("Prediction policy is frozen.");
            if (set.ContainsKey(type)) throw new ArgumentException("Prediction rule is already registered.");
            set.Add(type, allow);
        }
        internal bool Entity(Entity entity) => _entities(entity);
        internal bool Command(Type type, bool registered = false) => _commands.TryGetValue(type, out var allow) ? allow : registered || DefaultBehavior == NetworkDefault.Allow;
        internal bool System(Type type, bool scheduled = false) => _systems.TryGetValue(type, out var allow) ? allow : scheduled || DefaultBehavior == NetworkDefault.Allow;
        internal bool Reaction(Type type) => Permitted(_reactions, type);
        private bool Permitted(Dictionary<Type, bool> rules, Type type) => rules.TryGetValue(type, out var allow) ? allow : DefaultBehavior == NetworkDefault.Allow;
        internal void Freeze() => _frozen = true;
    }

    internal sealed class PredictionExecution
    {
        private readonly World _world;
        private PredictionPolicy _policy;
        internal bool IsActive { get; private set; }
        internal bool IsReplaying { get; private set; }
        internal long Tick { get; private set; }
        internal PredictionExecution(World world) => _world = world;
        internal void Begin(PredictionPolicy policy, long tick, bool replay, HashSet<Type> predictedInputs = null)
        {
            if (IsActive || !_world.AtReplicationBoundary) throw new InvalidOperationException("Prediction requires an idle world.");
            _predictedInputs = predictedInputs;
            _policy = policy; Tick = tick; _world.SimulationTick = tick; IsReplaying = replay; IsActive = true;
        }
        internal void End() { IsActive = false; IsReplaying = false; }
        internal bool Allows(Entity entity) => IsActive && _policy.Entity(entity);
        internal ISystem ScheduledLocalSystem { get; set; }
        private HashSet<Type> _predictedInputs;
        internal bool AllowsSystem(ISystem system) => IsActive && _policy.System(system.GetType(), ReferenceEquals(ScheduledLocalSystem, system));
        internal bool AllowsSpawn(int kind) => IsActive && _policy.Spawn(kind);
        internal bool AllowsDespawn(Entity entity) => IsActive && _policy.Entity(entity) && _policy.Despawn(entity);
        internal bool AllowsReaction(Type type) => IsActive && _policy.Reaction(type);
        internal bool AllowsCommand(ICommand command) => IsActive && _policy.Command(command.GetType(), _predictedInputs?.Contains(command.GetType()) == true) &&
            (command is not IEntityCommand targeted || (_world.TryGetEntity(targeted.Entity, out var entity) && Allows(entity)));
    }
}
