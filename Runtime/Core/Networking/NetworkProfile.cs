using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Local opts into prediction. The recipient policy can still deny the command or system.</summary>
    public enum Prediction { FromPolicy, Local }

    internal static class PredictionOptions
    {
        internal static bool IsLocal(this Prediction value) => value switch
        {
            Prediction.FromPolicy => false,
            Prediction.Local => true,
            _ => throw new ArgumentOutOfRangeException(nameof(value))
        };
    }

    /// <summary>Game decisions only: visibility, authority, input semantics, and optional prediction.</summary>
    public sealed partial class NetworkProfile
    {
        private readonly Func<World, EntityId, ReplicationPolicy> _models;
        private readonly Func<EntityId, PredictionPolicy> _prediction;
        private readonly Dictionary<Type, Func<EntityId, ICommand>> _continuousInputs = new();
        private readonly List<Type> _inputOrder = new();
        internal IEnumerable<Type> ContinuousInputTypes => _inputOrder;
        internal readonly HashSet<Type> PredictedInputs = new();
        private readonly HashSet<Type> _actions = new();
        private bool _frozen;
        private Func<World, EntityId, ICommand, bool> _timelineVisibility = (world, recipient, command) => command is IEntityCommand targeted && targeted.Entity == recipient;
        public Func<World, EntityId, ICommand, bool> TimelineVisibility
        { get => _timelineVisibility; set { EnsureMutable(); _timelineVisibility = value ?? throw new ArgumentNullException(nameof(value)); } }
        internal NetworkCommandSchema Commands { get; } = new();
        /// <summary>models creates a separate policy for each recipient connection. Its EntityId is the authenticated
        /// player assigned to that recipient; entity predicates examine the entities observed by that recipient.</summary>
        public NetworkProfile(Func<World, EntityId, ReplicationPolicy> models, Func<EntityId, PredictionPolicy> prediction = null)
        { _models = models ?? throw new ArgumentNullException(nameof(models)); _prediction = prediction; }
        private Func<EntityId, ICommand, bool> _authorize = (owner, command) => command is IEntityCommand targeted && targeted.Entity == owner;
        public Func<EntityId, ICommand, bool> Authorize
        { get => _authorize; set { EnsureMutable(); _authorize = value ?? throw new ArgumentNullException(nameof(value)); } }
        /// <summary>Caches the latest player input and sends it in every future input tick until replaced.
        /// neutralInputForPlayer creates the safe input used at bootstrap and disconnect, such as zero movement.</summary>
        public NetworkProfile ContinuousInput<T>(Func<EntityId, T> neutralInputForPlayer) where T : struct, ICommand =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile ContinuousInput<T>(Func<EntityId, T> neutralInputForPlayer, Prediction prediction) where T : struct, ICommand =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile ContinuousInput<T>(NetworkCodec<T> codec, Func<EntityId, T> neutralInputForPlayer, Prediction prediction) where T : struct, ICommand
        {
            var local = prediction.IsLocal();
            ContinuousInput(codec, neutralInputForPlayer);
            if (local) PredictedInputs.Add(typeof(T));
            return this;
        }
        public NetworkProfile Action<T>() where T : struct, ICommand =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile ContinuousInput<T>(NetworkCodec<T> codec, Func<EntityId, T> neutralInputForPlayer) where T : struct, ICommand
        {
            EnsureMutable(); if (neutralInputForPlayer == null) throw new ArgumentNullException(nameof(neutralInputForPlayer));
            Commands.Register(codec); _continuousInputs.Add(typeof(T), player => neutralInputForPlayer(player));
            _inputOrder.Add(typeof(T));
            if (_continuousInputs.Count > PredictionProtocol.MaxCommandsPerTick) throw new ArgumentException("Too many continuous input channels.");
            return this;
        }
        public NetworkProfile Action<T>(NetworkCodec<T> codec) where T : struct, ICommand
        { EnsureMutable(); Commands.Register(codec); _actions.Add(typeof(T)); return this; }
        internal bool IsContinuousInput(Type type) => _continuousInputs.ContainsKey(type);
        internal bool IsAction(Type type) => _actions.Contains(type);
        internal IEnumerable<ICommand> NeutralInputs(EntityId owner) { foreach (var type in _inputOrder) yield return _continuousInputs[type](owner); }
        internal ReplicationPolicy Models(World world, EntityId recipient)
        {
            var policy = _models(world, recipient); policy.BindRecipient(recipient); return policy;
        }
        internal PredictionPolicy Prediction(EntityId owner) => _prediction?.Invoke(owner) ?? new PredictionPolicy(_ => false);
        internal void Freeze()
        {
            foreach (var type in PredictedEvents) if (!Events.ContainsKey(type)) throw new InvalidOperationException("A predicted event must also be registered for authority delivery.");
            _frozen = true; Commands.Freeze();
        }
        private void EnsureMutable() { if (_frozen) throw new InvalidOperationException("Network profile is frozen."); }
    }
}
