using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Validates and decodes a full snapshot before importing it into a dedicated replica context.</summary>
    public sealed class ReplicationReceiver
    {
        private readonly GameplayContext _target;
        private readonly ReplicationPolicy _policy;
        private readonly ReplicationLimits _limits;
        private readonly EventBus _presentation;
        private Guid? _stream;
        private ReplicationSnapshot _accepted;
        private bool _busy;

        public ReplicationReceiver(GameplayContext target, ReplicationPolicy policy, ReplicationLimits limits = null)
        {
            _target = target ?? throw new ArgumentNullException(nameof(target));
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            _limits = limits ?? new ReplicationLimits();
            ReplicationBoundary.Ensure(target);
            target.World.ClaimReplica();
            policy.Freeze();
            _presentation = new EventBus(target.Log) { ThrowOnSubscriberException = target.EventBus.ThrowOnSubscriberException };
        }

        public long LastSequence { get; private set; }
        /// <summary>Presentation-only lifecycle events. Never forwarded to the domain bus or Reactions.</summary>
        public IEventSource Events => _presentation;

        /// <returns>False for a duplicate or older snapshot from the bound stream.</returns>
        public bool Apply(ReplicationSnapshot snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            EnsureIdle();
            if (!ReferenceEquals(snapshot.Policy, _policy.Identity) ||
                (_stream.HasValue && snapshot.Stream != _stream.Value))
                throw new InvalidOperationException("Snapshot policy or authority stream does not match this receiver.");
            if (snapshot.Sequence <= LastSequence) return false;
            _busy = true;
            try
            {
                var decoded = Decode(snapshot);
                var timeline = _target.Timeline.Decode(snapshot.Timeline);
                var changes = _target.World.CommitReplica(decoded);
                _target.Timeline.Restore(timeline);
                // State is committed before any observer runs, even if an observer subsequently throws.
                _stream = snapshot.Stream;
                LastSequence = snapshot.Sequence;
                _accepted = snapshot;
                foreach (var id in changes.Destroyed) _presentation.Publish(new EntityDestroyed(id));
                foreach (var spawned in changes.Spawned) _presentation.Publish(spawned);
                _target.World.NotifyReplicaChanges(changes);
                return true;
            }
            finally { _busy = false; }
        }

        public void Deliver()
        {
            EnsureIdle();
            _busy = true;
            try { _presentation.Dispatch(); }
            finally { _busy = false; }
        }

        internal Exception RestoreAccepted()
        {
            EnsureIdle();
            if (_accepted == null) throw new InvalidOperationException("No authoritative baseline is available.");
            _busy = true;
            try
            {
                var decoded = Decode(_accepted);
                var timeline = _target.Timeline.Decode(_accepted.Timeline);
                var changes = _target.World.CommitReplica(decoded);
                _target.Timeline.Restore(timeline);
                try { _target.World.NotifyReplicaChanges(changes); }
                catch (Exception error) { return error; }
                return null;
            }
            finally { _busy = false; }
        }

        private void EnsureIdle()
        {
            if (_busy) throw new InvalidOperationException("Replication application and notification cannot be reentered.");
            ReplicationBoundary.Ensure(_target);
        }

        private List<ReplicaEntityState> Decode(ReplicationSnapshot snapshot)
        {
            if (snapshot.Entities.Length > _limits.MaxEntities)
                throw new InvalidOperationException("Replication entity limit exceeded.");
            var result = new List<ReplicaEntityState>();
            var indices = new HashSet<int>();
            var instances = new HashSet<IModel>(ModelReferences.Instance);
            var existingInstances = new HashSet<IModel>(ModelReferences.Instance);
            foreach (var id in _target.World.Entities)
                foreach (var model in _target.World.GetAll(id))
                    existingInstances.Add(model);
            long bytes = 0;
            foreach (var entity in snapshot.Entities)
            {
                if (entity.Id.Index < 0 || entity.Id.Index > _limits.MaxEntityIndex || !indices.Add(entity.Id.Index) ||
                    entity.Models.Length == 0 || entity.Models.Length > _limits.MaxModelsPerEntity)
                    throw new InvalidOperationException("Invalid replicated entity or model count.");
                var state = new ReplicaEntityState(entity.Id) { Spawn = entity.Spawn, Action = entity.Action };
                foreach (var model in entity.Models)
                {
                    bytes += model.Payload.Length;
                    if (bytes > _limits.MaxPayloadBytes)
                        throw new InvalidOperationException("Replication payload limit exceeded.");
                    var rule = _policy.Rule(model.Id);
                    if (state.Models.ContainsKey(rule.Type))
                        throw new InvalidOperationException("Duplicate replicated model type.");
                    var decoded = rule.Decode(model.Payload);
                    if (!instances.Add(decoded)) throw new InvalidOperationException("A decoder reused a model instance.");
                    if (existingInstances.Contains(decoded))
                        throw new InvalidOperationException("A decoder returned a live replica model.");
                    state.Models.Add(rule.Type, decoded);
                }
                if (!state.Models.TryGetValue(typeof(Kind), out var kind) || ((Kind)kind).Id == 0)
                    throw new InvalidOperationException("Every replicated entity needs an explicitly granted nonzero Kind.");
                result.Add(state);
            }
            return result;
        }

        private sealed class ModelReferences : IEqualityComparer<IModel>
        {
            internal static readonly ModelReferences Instance = new();
            public bool Equals(IModel first, IModel second) => ReferenceEquals(first, second);
            public int GetHashCode(IModel model) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(model);
        }
    }
}
