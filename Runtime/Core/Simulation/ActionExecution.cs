using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;

namespace Mosaic.Core
{
    internal readonly struct ActionToken
    {
        internal readonly Guid Stream, Origin;
        internal readonly long Sequence;
        internal readonly bool Shared;
        internal ActionToken(Guid stream, long sequence, bool shared, Guid origin = default)
        { Stream = stream; Sequence = sequence; Shared = shared; Origin = origin; }
    }
    public sealed partial class World
    {
        private static readonly Dictionary<Type, ulong> RuleTypes = new();
        private readonly Dictionary<object, int> _ruleInstances = new(ReferenceInstances.Instance);
        private readonly Dictionary<Type, int> _ruleCounts = new();
        private sealed class ReferenceInstances : IEqualityComparer<object>
        {
            internal static readonly ReferenceInstances Instance = new();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
        }
        private int RuleInstance(object rule)
        {
            if (_ruleInstances.TryGetValue(rule, out var ordinal)) return ordinal;
            if (_ruleInstances.Count >= 4096) throw new InvalidOperationException("Rule instance budget exceeded.");
            var type = rule.GetType(); _ruleCounts.TryGetValue(type, out ordinal);
            _ruleCounts[type] = ordinal + 1; _ruleInstances.Add(rule, ordinal); return ordinal;
        }
        internal long SimulationTick;
        internal bool TrackActions;
        private long _implicitTick;
        private bool _sharedAction;
        private Guid _actionOrigin;
        private Dictionary<int, int> _publishedEvents;
        private Dictionary<GameRandom, GameRandom> _actionRandom;
        private readonly Stack<Dictionary<int, int>> _ordinalPool = new();
        private readonly Stack<Dictionary<GameRandom, GameRandom>> _randomPool = new();
        private Dictionary<int, int> RentOrdinals() => _ordinalPool.Count == 0 ? new Dictionary<int, int>() : _ordinalPool.Pop();
        private void ReturnOrdinals(Dictionary<int, int> values) { if (values == null) return; values.Clear(); _ordinalPool.Push(values); }
        internal ActionToken CurrentAction => new(InputSession, InputSequence, _sharedAction, _actionOrigin);
        internal bool SharedAction => _sharedAction;
        internal Guid ActionOrigin => _actionOrigin;
        private readonly HashSet<EntityId> _sharedSpawns = new();
        private readonly Dictionary<EntityId, Guid> _actionIdentities = new();
        /// <summary>Public opaque identity for rules acting on a created entity; never reveals the private input stream.</summary>
        public Guid ActionIdentity(EntityId entity) => _actionIdentities.TryGetValue(entity, out var identity) ? identity : Guid.Empty;
        internal static Guid ActionRoot(NetworkSpawnId spawn)
        {
            var data = new byte[32]; spawn.Session.TryWriteBytes(data.AsSpan(0, 16));
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(16), spawn.Command);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), spawn.Ordinal);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(28), 0x53504157);
            using var hash = SHA256.Create();
            return new Guid(hash.ComputeHash(data).AsSpan(0, 16));
        }
        internal bool IsSharedSpawn(EntityId entity) => _sharedSpawns.Contains(entity);

        private static ulong RuleHash(Type type)
        {
            lock (RuleTypes)
            {
                if (!RuleTypes.TryGetValue(type, out var hash))
                    RuleTypes.Add(type, hash = NetworkPacket.Fingerprint(new[] { NetworkType.Name(type) }));
                return hash;
            }
        }
        internal static Guid DeriveAction(Guid parent, ulong discriminator, long sequence = 0)
        {
            Span<byte> bytes = stackalloc byte[16]; parent.TryWriteBytes(bytes);
            var a = BinaryPrimitives.ReadUInt64LittleEndian(bytes) ^ discriminator;
            var b = BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8)) ^ unchecked((ulong)sequence * 0x9E3779B97F4A7C15UL);
            unchecked { a = (a ^ (b >> 29)) * 0xBF58476D1CE4E5B9UL; b = (b ^ (a >> 31)) * 0x94D049BB133111EBUL; }
            return new Guid((int)a, (short)(a >> 32), (short)(a >> 48), (byte)b, (byte)(b >> 8), (byte)(b >> 16), (byte)(b >> 24), (byte)(b >> 32), (byte)(b >> 40), (byte)(b >> 48), (byte)(b >> 56));
        }
        internal ActionScope EnterRule(object rule, EntityId entity)
        {
            if (!TrackActions) return default;
            var root = ActionIdentity(entity);
            if (root == Guid.Empty) root = new Guid(entity.Index, (short)entity.Generation, (short)(entity.Generation >> 16), 0, 0, 0, 0, 0, 0, 0, 1);
            var identity = DeriveAction(root, RuleHash(rule.GetType()), RuleInstance(rule));
            return EnterAction(new ActionToken(identity, SimulationTick > 0 ? SimulationTick : ++_implicitTick, true));
        }
        internal ActionScope EnterSystem(object rule) => !TrackActions ? default : EnterAction(new ActionToken(
            DeriveAction(new Guid(0x53595354, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1), RuleHash(rule.GetType()), RuleInstance(rule)),
            SimulationTick > 0 ? SimulationTick : ++_implicitTick, true));
        internal ActionScope EnterReaction(object rule) => EnterAction(InputSequence == 0 ? default :
            new ActionToken(DeriveAction(InputSession, RuleHash(rule.GetType()), RuleInstance(rule)), InputSequence, _sharedAction, _actionOrigin));
        internal ActionToken EventAction(Type type)
        {
            if (InputSequence == 0) return default;
            _publishedEvents ??= RentOrdinals();
            var id = unchecked((int)RuleHash(type));
            _publishedEvents.TryGetValue(id, out var ordinal); _publishedEvents[id] = ordinal + 1;
            if (ordinal >= 256) throw new InvalidOperationException("Action event budget exceeded.");
            return new ActionToken(DeriveAction(InputSession, RuleHash(type), ordinal), InputSequence, _sharedAction, _actionOrigin);
        }
        /// <summary>Action-local deterministic randomness. Independent entities and replay never consume another action's stream.</summary>
        public GameRandom Random(GameRandom stream)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (InputSequence == 0) return stream;
            _actionRandom ??= _randomPool.Count == 0 ? new Dictionary<GameRandom, GameRandom>() : _randomPool.Pop();
            if (!_actionRandom.TryGetValue(stream, out var random))
            {
                Span<byte> bytes = stackalloc byte[16]; InputSession.TryWriteBytes(bytes);
                random = new GameRandom(stream.Seed ^ BinaryPrimitives.ReadUInt64LittleEndian(bytes) ^ BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(8)) ^ unchecked((ulong)InputSequence));
                _actionRandom.Add(stream, random);
            }
            return random;
        }
        internal ActionScope EnterAction(ActionToken action) => action.Sequence == 0 && InputSequence == 0 ? default : new(this, action);
        internal readonly struct ActionScope : IDisposable
        {
            private readonly World _world;
            private readonly ActionToken _previous;
            private readonly int _spawn;
            private readonly Dictionary<int, int> _events, _published;
            private readonly Dictionary<GameRandom, GameRandom> _random;
            internal ActionScope(World world, ActionToken action)
            {
                _world = world; _previous = world.CurrentAction; _spawn = world._spawnOrdinal;
                _events = world._predictionEventOrdinals; _published = world._publishedEvents; _random = world._actionRandom;
                world.InputSession = action.Stream; world.InputSequence = action.Sequence; world._sharedAction = action.Shared; world._actionOrigin = action.Origin;
                world._spawnOrdinal = 0; world._predictionEventOrdinals = world.RentOrdinals(); world._publishedEvents = null; world._actionRandom = null;
            }
            public void Dispose()
            {
                if (_world == null) return;
                _world.ReturnOrdinals(_world._predictionEventOrdinals); _world.ReturnOrdinals(_world._publishedEvents);
                if (_world._actionRandom != null) { _world._actionRandom.Clear(); _world._randomPool.Push(_world._actionRandom); }
                _world.InputSession = _previous.Stream; _world.InputSequence = _previous.Sequence; _world._sharedAction = _previous.Shared; _world._actionOrigin = _previous.Origin;
                _world._spawnOrdinal = _spawn; _world._predictionEventOrdinals = _events; _world._publishedEvents = _published; _world._actionRandom = _random;
            }
        }
    }
}
