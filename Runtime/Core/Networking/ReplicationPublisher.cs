using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Captures complete recipient-filtered state after an authoritative action or full game tick.</summary>
    public sealed class ReplicationPublisher
    {
        private readonly GameplayContext _source;
        private readonly ReplicationPolicy _policy;
        private readonly ReplicationLimits _limits;
        private readonly Guid _stream = Guid.NewGuid();
        private long _sequence;
        internal Guid PredictionSession;

        public ReplicationPublisher(GameplayContext source, ReplicationPolicy policy, ReplicationLimits limits = null)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _policy = policy ?? throw new ArgumentNullException(nameof(policy));
            if (source.World.IsReplica) throw new ArgumentException("A replica cannot be a replication authority.", nameof(source));
            _limits = limits ?? new ReplicationLimits();
            policy.Freeze();
        }

        public ReplicationSnapshot Capture()
        {
            ReplicationBoundary.Ensure(_source);
            var entities = new List<SnapshotEntity>();
            long bytes = 0;
            _source.World.BeginReplicationRead();
            try
            {
                var kindRule = _policy.KindRule;
                if (kindRule != null)
                    foreach (var id in _source.World.Entities)
                    {
                        var entity = new Entity(id, _source.World);
                        if (!_policy.ShouldReplicateEntityToRecipient(entity)) continue;
                        var kind = kindRule.Capture(entity);
                        if (kind == null) continue; // Even entity metadata requires an explicit Kind grant.
                        if (id.Index > _limits.MaxEntityIndex || entities.Count >= _limits.MaxEntities)
                            throw new InvalidOperationException("Replication entity limits exceeded.");
                        var models = new List<SnapshotModel> { new SnapshotModel(kindRule.Id, kind) };
                        bytes += kind.Length;
                        foreach (var rule in _policy.Rules)
                        {
                            if (rule.Type == typeof(Kind)) continue;
                            var payload = rule.Capture(entity);
                            if (payload == null) continue;
                            models.Add(new SnapshotModel(rule.Id, payload));
                            bytes += payload.Length;
                            if (models.Count > _limits.MaxModelsPerEntity || bytes > _limits.MaxPayloadBytes)
                                throw new InvalidOperationException("Replication payload limits exceeded.");
                        }
                        if (bytes > _limits.MaxPayloadBytes)
                            throw new InvalidOperationException("Replication payload limits exceeded.");
                        var spawn = _source.World.SpawnIdentity(id);
                        entities.Add(new SnapshotEntity(id, models, spawn?.Session == PredictionSession || _source.World.IsSharedSpawn(id) ? spawn : null, _source.World.ActionIdentity(id)));
                    }
                return new ReplicationSnapshot(_policy.Identity, _stream, checked(++_sequence), entities, _policy.Schema, _source.Timeline.Capture(_policy, PredictionSession));
            }
            finally { _source.World.EndReplicationRead(); }
        }
    }

    internal static class ReplicationBoundary
    {
        internal static void Ensure(GameplayContext context)
        {
            if (context.Simulation.IsRunning || !context.World.AtReplicationBoundary ||
                context.EventBus.IsDispatching || context.EventBus.PendingCount != 0)
                throw new InvalidOperationException("Replication requires a completed action with no pending world changes or domain events.");
        }
    }
}
