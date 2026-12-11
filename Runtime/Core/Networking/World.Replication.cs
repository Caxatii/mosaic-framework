using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    public sealed partial class World
    {
        private bool _replicationReading;
        private bool _replicaClaimed;
        private int _componentNotificationDepth;

        public bool IsReplica { get; }
        public bool IsPrediction => Prediction != null;
        internal PredictionExecution Prediction { get; set; }

        internal bool AtReplicationBoundary => !IsDeferred && !_replicationReading && Prediction?.IsActive != true &&
            _componentNotificationDepth == 0 && !Ownership.IsNotifying && _pending.Count == 0 && _building.Count == 0 &&
            _destroying.Count == 0 && _spawned.Count == 0 && _destroyed.Count == 0;

        internal void EnsureWritable()
        {
            if (IsReplica && Prediction?.IsActive != true)
                throw new InvalidOperationException("A replica world accepts state only through its replication receiver.");
            if (_replicationReading)
                throw new InvalidOperationException("World mutations are not allowed while capturing replication state.");
        }

        internal void EnsureStructuralWritable()
        {
            EnsureWritable();
            if (IsReplica)
                throw new InvalidOperationException("Predicted structural, flag, and ownership changes require an explicit identity/state contract.");
        }

        internal bool ShouldSimulate(int index) => !IsReplica ||
            (Prediction?.IsActive == true && Prediction.Allows(EntityAt(index)));

        internal void BeginReplicationRead() => _replicationReading = true;
        internal void EndReplicationRead() => _replicationReading = false;

        internal void ClaimReplica()
        {
            if (!IsReplica || _replicaClaimed || Count != 0)
                throw new InvalidOperationException("A receiver needs an empty, unclaimed replica world.");
            _replicaClaimed = true;
        }

        private void NotifyComponentChanged(EntityId id, Type type)
        {
            _componentNotificationDepth++;
            try { ComponentChanged?.Invoke(id, type); }
            finally { _componentNotificationDepth--; }
        }

        // Validation and decoding finish before this internal, callback-free commit begins.
        internal ReplicaChanges CommitReplica(IReadOnlyList<ReplicaEntityState> incoming)
        {
            var changes = new ReplicaChanges();
            _networkSpawns.Clear(); _provisional.Clear(); _sharedSpawns.Clear(); _actionIdentities.Clear();
            var desired = new Dictionary<EntityId, ReplicaEntityState>();
            foreach (var state in incoming)
                desired.Add(state.Id, state);

            var previous = new List<EntityId>(Entities);
            foreach (var id in previous)
            {
                if (desired.ContainsKey(id))
                    continue;
                foreach (var store in _storesByType)
                    if (store.Value.Has(id.Index))
                    {
                        store.Value.Remove(id.Index);
                        changes.Components.Add((id, store.Key));
                    }
                _alive[id.Index] = false;
                unchecked { _generations[id.Index]++; }
                Count--;
                changes.Destroyed.Add(id);
            }

            foreach (var state in incoming)
            {
                var id = state.Id;
                if (state.Spawn.HasValue) _networkSpawns[id] = state.Spawn.Value;
                if (state.Action != Guid.Empty) _actionIdentities[id] = state.Action;
                if (!IsAlive(id))
                {
                    while (_alive.Count <= id.Index)
                    {
                        _alive.Add(false);
                        _generations.Add(0);
                    }
                    _alive[id.Index] = true;
                    _generations[id.Index] = id.Generation;
                    Count++;
                    changes.Spawned.Add(new EntitySpawned(id, ((Kind)state.Models[typeof(Kind)]).Id));
                }

                foreach (var store in _storesByType)
                    if (store.Value.Has(id.Index) && !state.Models.ContainsKey(store.Key))
                    {
                        store.Value.Remove(id.Index);
                        changes.Components.Add((id, store.Key));
                    }

                foreach (var model in state.Models)
                {
                    if (!_storesByType.TryGetValue(model.Key, out var store))
                    {
                        store = ComponentStore.Create(model.Key);
                        _storesByType.Add(model.Key, store);
                        var typeId = ComponentTypes.IdOf(model.Key);
                        if (typeId >= _stores.Length)
                            Array.Resize(ref _stores, Math.Max(typeId + 1, _stores.Length * 2));
                        _stores[typeId] = store;
                    }
                    store.SetModel(id.Index, model.Value);
                    changes.Components.Add((id, model.Key));
                }
            }
            _freeSlots.Clear();
            for (var index = 0; index < _alive.Count; index++) if (!_alive[index]) _freeSlots.Enqueue(index);
            return changes;
        }

        // Notify only after the whole world is consistent. A failed observer cannot stop later observers.
        internal void NotifyReplicaChanges(ReplicaChanges changes)
        {
            Exception first = null;
            _componentNotificationDepth++;
            try
            {
                foreach (var id in changes.Destroyed)
                    try { _flags?.Release(id); }
                    catch (Exception error) { first ??= error; }
                foreach (var change in changes.Components)
                {
                    var handlers = ComponentChanged;
                    if (handlers == null) continue;
                    foreach (Action<EntityId, Type> handler in handlers.GetInvocationList())
                        try { handler(change.Id, change.Type); }
                        catch (Exception error) { first ??= error; }
                }
            }
            finally { _componentNotificationDepth--; }
            if (first != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
        }
    }

    internal sealed class ReplicaEntityState
    {
        internal readonly EntityId Id;
        internal NetworkSpawnId? Spawn;
        internal Guid Action;
        internal readonly Dictionary<Type, IModel> Models = new();
        internal ReplicaEntityState(EntityId id) => Id = id;
    }

    internal sealed class ReplicaChanges
    {
        internal readonly List<EntityId> Destroyed = new();
        internal readonly List<EntitySpawned> Spawned = new();
        internal readonly List<(EntityId Id, Type Type)> Components = new();
    }
}
