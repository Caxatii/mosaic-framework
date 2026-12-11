using System;
using System.IO;
using System.Numerics;
using System.Text;

namespace Mosaic.Core
{
    /// <summary>A reusable binary value contract. Mapping reconstructs domain objects through their own constructors.</summary>
    public sealed class NetworkCodec<T>
    {
        private readonly Action<BinaryWriter, T> _write;
        private readonly Func<BinaryReader, T> _read;
        private readonly NetworkContent _content;
        private readonly Action<T, Action<EntityId>> _entityReferences;
        public bool HasEntityReferenceMetadata => _entityReferences != null;
        internal string Contract { get; }
        internal NetworkCodec(string contract, Action<BinaryWriter, T> write, Func<BinaryReader, T> read, NetworkContent content = null,
            Action<T, Action<EntityId>> entityReferences = null)
        { Contract = contract; _write = write; _read = read; _content = content; _entityReferences = entityReferences; }
        public void VisitEntityReferences(T value, Action<EntityId> visit)
        {
            if (_entityReferences == null) throw new InvalidOperationException("Codec has no entity-reference metadata.");
            _entityReferences(value, visit ?? throw new ArgumentNullException(nameof(visit)));
        }

        public byte[] Encode(T value) => NetworkPacket.Write(writer => _write(writer, value), _content);
        public T Decode(byte[] bytes) => NetworkPacket.Read(bytes, _read, _content);
        internal NetworkCodec<T> WithContent(NetworkContent content) => content == null ? this :
            new NetworkCodec<T>(Contract + ":content:" + content.Fingerprint, _write, _read, content, _entityReferences);
        /// <summary>Embedded value IO for generated serializers and custom compound formats.</summary>
        public void WriteTo(BinaryWriter writer, T value) => _write(writer, value);
        public T ReadFrom(BinaryReader reader) => _read(reader);

        public NetworkCodec<TValue> Map<TValue>(Func<TValue, T> extract, Func<T, TValue> construct, string version = "1")
        {
            if (extract == null || construct == null) throw new ArgumentNullException(nameof(extract));
            if (string.IsNullOrEmpty(version)) throw new ArgumentException("A codec version is required.", nameof(version));
            return new NetworkCodec<TValue>(NetworkType.Name(typeof(TValue)) + ":" + version + "(" + Contract + ")",
                (writer, value) => _write(writer, extract(value)), reader => construct(_read(reader)));
        }

        public NetworkCodec<(T First, TOther Second)> And<TOther>(NetworkCodec<TOther> other)
        {
            if (other == null) throw new ArgumentNullException(nameof(other));
            return new NetworkCodec<(T, TOther)>("(" + Contract + "," + other.Contract + ")",
                (writer, value) => { _write(writer, value.Item1); other._write(writer, value.Item2); },
                reader => (_read(reader), other._read(reader)));
        }
    }

    public static class NetworkCodecs
    {
        /// <summary>Extension point for unusual formats. Ordinary models and commands use generated registration.</summary>
        public static NetworkCodec<T> Binary<T>(string contract, Action<BinaryWriter, T> write, Func<BinaryReader, T> read,
            Action<T, Action<EntityId>> entityReferences = null)
        {
            if (string.IsNullOrEmpty(contract)) throw new ArgumentException("A binary contract is required.", nameof(contract));
            if (write == null || read == null) throw new ArgumentNullException(nameof(write));
            return new NetworkCodec<T>(contract, write, read, entityReferences: entityReferences);
        }
        public static NetworkCodec<int> Int32 { get; } = new("i32", (writer, value) => writer.Write(value), reader => reader.ReadInt32());
        public static NetworkCodec<uint> UInt32 { get; } = new("u32", (writer, value) => writer.Write(value), reader => reader.ReadUInt32());
        public static NetworkCodec<float> Single { get; } = new("finite-f32",
            (writer, value) => writer.Write(Finite(value)), reader => Finite(reader.ReadSingle()));
        public static NetworkCodec<Vector2> Vector2 { get; } = Single.And(Single)
            .Map<Vector2>(value => (value.X, value.Y), value => new Vector2(value.First, value.Second));
        public static NetworkCodec<EntityId> EntityId { get; } = Int32.And(UInt32)
            .Map<EntityId>(value => (value.Index, value.Generation), value => new EntityId(value.First, value.Second));
        public static NetworkCodec<Kind> Kind { get; } = Int32.Map<Kind>(value => value.Id, value => new Kind(value));

        private static float Finite(float value) => float.IsNaN(value) || float.IsInfinity(value)
            ? throw new FormatException("Network values must be finite.") : value;
    }

    internal static class NetworkType
    {
        // Stable across registration order, processes, and Unity/.NET assembly names. Never use string.GetHashCode().
        internal static int Id<T>()
        {
            uint hash = 2166136261;
            foreach (var value in Encoding.UTF8.GetBytes(Name(typeof(T))))
                hash = unchecked((hash ^ value) * 16777619);
            var id = (int)(hash & 0x7fffffff);
            return id == 0 ? 1 : id;
        }
        internal static string Name(Type type)
        {
            if (type.IsArray) return Name(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
            if (!type.IsGenericType) return type.FullName ?? throw new ArgumentException("Network types must have a full name.");
            return type.GetGenericTypeDefinition().FullName + "[" +
                string.Join(",", Array.ConvertAll(type.GetGenericArguments(), Name)) + "]";
        }
    }
}
