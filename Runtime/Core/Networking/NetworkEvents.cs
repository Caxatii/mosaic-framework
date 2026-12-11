using System;
using System.Collections.Generic;
using System.Linq;

namespace Mosaic.Core
{
    /// <summary>Presentation invalidation after a complete authoritative state has been applied and replayed.</summary>
    public readonly struct NetworkStateReceived : IEvent
    {
        public NetworkStateReceived(long tick) => Tick = tick;
        public long Tick { get; }
    }
    internal abstract class NetworkEventRule
    {
        internal int Id;
        internal string Contract;
        internal abstract IDisposable Subscribe(IEventSource source, Action<NetworkEventRule, IEvent> receive);
        internal abstract bool CanSendToRecipient(World world, EntityId recipient, ReplicationPolicy models, IEvent value);
        internal abstract byte[] Encode(IEvent value);
        internal abstract IEvent Decode(byte[] bytes);
        internal abstract void Publish(EventBus bus, IEvent value);
    }
    internal sealed class NetworkEventRule<T> : NetworkEventRule where T : struct, IEvent
    {
        private readonly NetworkCodec<T> _codec;
        private readonly Func<World, EntityId, T, bool> _visible;
        internal NetworkEventRule(NetworkCodec<T> codec, Func<World, EntityId, T, bool> visible)
        {
            if (!codec.HasEntityReferenceMetadata) throw new ArgumentException("Event codec must declare entity-reference metadata.");
            _codec = codec; _visible = visible; Id = NetworkType.Id<T>(); Contract = codec.Contract;
        }
        internal override IDisposable Subscribe(IEventSource source, Action<NetworkEventRule, IEvent> receive) => source.Subscribe<T>(value => receive(this, value));
        internal override bool CanSendToRecipient(World world, EntityId recipient, ReplicationPolicy models, IEvent value)
        {
            var typed = (T)value;
            if (_visible != null && !_visible(world, recipient, typed)) return false;
            var allowed = true;
            _codec.VisitEntityReferences(typed, id =>
            {
                if (!world.TryGetEntity(id, out var entity) || !models.ShouldReplicateEntityToRecipient(entity)) allowed = false;
            });
            return allowed;
        }
        internal override byte[] Encode(IEvent value) => _codec.Encode((T)value);
        internal override IEvent Decode(byte[] bytes) => _codec.Decode(bytes);
        internal override void Publish(EventBus bus, IEvent value) => bus.Publish((T)value);
    }
    public sealed partial class NetworkProfile
    {
        internal readonly Dictionary<int, NetworkEventRule> Events = new();
        internal readonly HashSet<int> PredictedEvents = new();
        internal ulong EventSchema => NetworkPacket.Fingerprint(Events.Values.OrderBy(value => value.Id).Select(value => value.Id + ":" + value.Contract + ":" + PredictedEvents.Contains(value.Id)));
        /// <summary>Play this registered event immediately for a predicted input; suppress replay and its authority echo.</summary>
        public NetworkProfile PredictEvent<T>() where T : struct, IEvent
        { EnsureMutable(); PredictedEvents.Add(NetworkType.Id<T>()); return this; }
        /// <summary>Presentation event sent only when all generated EntityId references are included for the recipient.</summary>
        public NetworkProfile Event<T>() where T : struct, IEvent =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile Event<T>(NetworkCodec<T> codec) where T : struct, IEvent => AddEvent(codec, null);
        /// <summary>Additional recipient restriction, evaluated before the automatic entity-reference check.</summary>
        public NetworkProfile Event<T>(Func<World, EntityId, T, bool> visible) where T : struct, IEvent =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile Event<T>(NetworkCodec<T> codec, Func<World, EntityId, T, bool> visible) where T : struct, IEvent
        {
            if (visible == null) throw new ArgumentNullException(nameof(visible));
            return AddEvent(codec, visible);
        }
        public NetworkProfile Event<T>(Prediction prediction) where T : struct, IEvent =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile Event<T>(NetworkCodec<T> codec, Prediction prediction) where T : struct, IEvent
        {
            var local = prediction.IsLocal();
            AddEvent(codec, null);
            if (local) PredictEvent<T>();
            return this;
        }
        public NetworkProfile Event<T>(Func<T, EntityId> recipient) where T : struct, IEvent =>
            throw new InvalidOperationException("Generated network profile was not processed.");
        public NetworkProfile Event<T>(NetworkCodec<T> codec, Func<T, EntityId> recipient) where T : struct, IEvent
        {
            if (recipient == null) throw new ArgumentNullException(nameof(recipient));
            return AddEvent(codec, (_, owner, value) => recipient(value) == owner);
        }
        private NetworkProfile AddEvent<T>(NetworkCodec<T> codec, Func<World, EntityId, T, bool> visible) where T : struct, IEvent
        {
            EnsureMutable(); if (codec == null) throw new ArgumentNullException(nameof(codec));
            var rule = new NetworkEventRule<T>(codec, visible);
            if (Events.ContainsKey(rule.Id)) throw new ArgumentException("Duplicate event or wire ID collision.");
            Events.Add(rule.Id, rule); return this;
        }
    }
}
