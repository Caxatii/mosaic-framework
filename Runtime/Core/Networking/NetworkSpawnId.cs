using System;
using System.Collections.Generic;

namespace Mosaic.Core
{
    /// <summary>Automatic creation identity, independent of provisional or authoritative entity slots.</summary>
    [NetworkSerializable]
    public readonly struct NetworkSpawnId : IEquatable<NetworkSpawnId>
    {
        public readonly Guid Session;
        public readonly long Command;
        public readonly int Ordinal;
        internal NetworkSpawnId(Guid session, long command, int ordinal) { Session = session; Command = command; Ordinal = ordinal; }
        public bool Equals(NetworkSpawnId other) => Session == other.Session && Command == other.Command && Ordinal == other.Ordinal;
        public override bool Equals(object value) => value is NetworkSpawnId other && Equals(other);
        public override int GetHashCode() => (Session.GetHashCode() * 397 ^ Command.GetHashCode()) * 397 ^ Ordinal;
    }
    public readonly struct EntityReconciled : IEvent
    {
        public readonly EntityId Previous, Current;
        public readonly int Kind;
        public EntityReconciled(EntityId previous, EntityId current, int kind) { Previous = previous; Current = current; Kind = kind; }
    }
    public sealed partial class World
    {
        private readonly Dictionary<EntityId, NetworkSpawnId> _networkSpawns = new();
        private readonly HashSet<EntityId> _provisional = new();
        private Dictionary<int, int> _predictionEventOrdinals = new();
        internal Guid InputSession { get; private set; }
        internal long InputSequence { get; private set; }
        private int _spawnOrdinal;
        public NetworkSpawnId? SpawnIdentity(EntityId id) => _networkSpawns.TryGetValue(id, out var key) ? key : (NetworkSpawnId?)null;
        internal NetworkSpawnId NextActionIdentity()
        {
            if (InputSequence == 0)
            {
                if (IsReplica) throw new InvalidOperationException("Prediction requires a recorded action scope.");
                return new NetworkSpawnId(Guid.NewGuid(), Math.Max(1, SimulationTick), 0);
            }
            if (_spawnOrdinal >= 64) throw new InvalidOperationException("Action creation budget exceeded.");
            return new NetworkSpawnId(InputSession, InputSequence, _spawnOrdinal++);
        }
        internal void BeginInput(Guid session, long sequence)
        {
            if (InputSequence != 0) throw new InvalidOperationException("Input creation scopes cannot nest.");
            InputSession = session; InputSequence = sequence; _spawnOrdinal = 0; _predictionEventOrdinals.Clear();
            _actionOrigin = session; _sharedAction = false; _publishedEvents = null; _actionRandom = null;
        }
        internal void EndInput() { InputSequence = 0; InputSession = default; }
        internal int NextPredictionEvent(int type)
        { _predictionEventOrdinals.TryGetValue(type, out var count); _predictionEventOrdinals[type] = count + 1; return count; }
        private void TrackNetworkSpawn(EntityId id)
        {
            if (IsReplica) _provisional.Add(id);
            if (InputSequence == 0) return;
            if (_spawnOrdinal >= 64) throw new InvalidOperationException("Input spawn limit exceeded.");
            _networkSpawns[id] = new NetworkSpawnId(InputSession, InputSequence, _spawnOrdinal++);
            _actionIdentities[id] = ActionRoot(_networkSpawns[id]);
            if (_sharedAction) _sharedSpawns.Add(id);
        }
        private void EnsureSpawnWritable(int kind)
        {
            EnsureWritable();
            if (IsReplica && (Prediction?.AllowsSpawn(kind) != true || InputSequence == 0 || _provisional.Count >= 1024))
                throw new InvalidOperationException("Prediction may create only explicitly permitted kinds inside a recorded input, within its entity budget.");
        }
        private void EnsureModelStructureWritable(EntityId id)
        {
            EnsureWritable();
            if (IsReplica && !_provisional.Contains(id)) throw new InvalidOperationException("Prediction cannot structurally change an authoritative entity.");
        }
    }
}
