using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mosaic.Core
{
    /// <summary>Typed flags of one entity, addressed by its complete ID.</summary>
    public readonly struct EntityFlags
    {
        private readonly Entity _entity;

        internal EntityFlags(Entity entity) => _entity = entity;

        public void Add<T>(T flag) where T : unmanaged, Enum =>
            LiveWorld().SetFlag(_entity.Id, FlagAddress.Of(flag), enabled: true);

        public bool Has<T>(T flag) where T : unmanaged, Enum =>
            LiveWorld().HasFlag(_entity.Id, FlagAddress.Of(flag));

        public void Remove<T>(T flag) where T : unmanaged, Enum =>
            LiveWorld().SetFlag(_entity.Id, FlagAddress.Of(flag), enabled: false);

        private World LiveWorld()
        {
            if (!_entity.IsAlive)
                throw new EntityNotAliveException(_entity.Id);
            return _entity.World;
        }
    }

    internal readonly struct FlagAddress : IEquatable<FlagAddress>
    {
        private static int _nextType;

        public readonly int Index;
        public readonly ulong Bit;

        private FlagAddress(int index, ulong bit)
        {
            Index = index;
            Bit = bit;
        }

        public static FlagAddress Of<T>(T flag) where T : unmanaged, Enum
        {
            // Reading the native unsigned bit pattern also places signed negatives outside 0..63.
            var bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref flag, 1));
            var position = bytes.Length switch
            {
                1 => bytes[0],
                2 => MemoryMarshal.Read<ushort>(bytes),
                4 => MemoryMarshal.Read<uint>(bytes),
                _ => MemoryMarshal.Read<ulong>(bytes)
            };
            if (position > 63)
                throw new ArgumentOutOfRangeException(nameof(flag), "Flag positions must be between 0 and 63.");

            return new FlagAddress(TypeIndex<T>.Value, 1UL << (int)position);
        }

        public bool Equals(FlagAddress other) => Index == other.Index && Bit == other.Bit;
        public override bool Equals(object obj) => obj is FlagAddress other && Equals(other);
        public override int GetHashCode() => unchecked(Index * 397 ^ Bit.GetHashCode());

        private static class TypeIndex<T>
        {
            internal static readonly int Value = Interlocked.Increment(ref _nextType) - 1;
        }
    }

    internal sealed class EntityFlagStore
    {
        private ulong[][] _masks = Array.Empty<ulong[]>();
        private readonly Dictionary<EntityId, Dictionary<FlagAddress, Signal>> _signals = new();

        internal bool Has(int index, FlagAddress flag)
        {
            var masks = flag.Index < _masks.Length ? _masks[flag.Index] : null;
            return masks != null && index < masks.Length && (masks[index] & flag.Bit) != 0;
        }

        internal void Set(EntityId id, FlagAddress flag, bool enabled)
        {
            var masks = flag.Index < _masks.Length ? _masks[flag.Index] : null;
            if (masks == null || id.Index >= masks.Length)
            {
                if (!enabled)
                    return;
                if (flag.Index >= _masks.Length)
                    Array.Resize(ref _masks, Math.Max(flag.Index + 1, _masks.Length * 2));
                Array.Resize(ref masks, Math.Max(id.Index + 1, (masks?.Length ?? 0) * 2));
                _masks[flag.Index] = masks;
            }

            var before = masks[id.Index];
            var after = enabled ? before | flag.Bit : before & ~flag.Bit;
            if (before == after)
                return;

            masks[id.Index] = after;
            if (_signals.TryGetValue(id, out var signals) && signals.TryGetValue(flag, out var signal))
                signal.Changed?.Invoke();
        }

        internal Action Listen(EntityId id, FlagAddress flag, Action changed, Action removed)
        {
            if (!_signals.TryGetValue(id, out var signals))
                _signals.Add(id, signals = new Dictionary<FlagAddress, Signal>());
            if (!signals.TryGetValue(flag, out var signal))
                signals.Add(flag, signal = new Signal());
            signal.Changed += changed;
            signal.Removed += removed;

            return () =>
            {
                if (!_signals.ContainsKey(id))
                    return;

                signal.Changed -= changed;
                signal.Removed -= removed;
                if (signal.Changed != null)
                    return;
                signals.Remove(flag);
                if (signals.Count == 0)
                    _signals.Remove(id);
            };
        }

        internal void Release(EntityId id)
        {
            foreach (var masks in _masks)
                if (masks != null && id.Index < masks.Length)
                    masks[id.Index] = 0;

            if (_signals.Remove(id, out var signals))
                foreach (var signal in signals.Values)
                    signal.Removed?.Invoke();
        }

        private sealed class Signal
        {
            internal Action Changed;
            internal Action Removed;
        }
    }
}
