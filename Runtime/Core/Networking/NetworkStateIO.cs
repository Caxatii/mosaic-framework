using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Numerics;
using System.Text;
using System.Runtime.CompilerServices;

namespace Mosaic.Core
{
    /// <summary>Bounded leaf operations called by build-generated state serializers.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class NetworkStateIO
    {
        private const int MaxItems = 4096;
        private const int MaxStringBytes = 65536;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        public static void WriteGuid(BinaryWriter writer, Guid value) => writer.Write(value.ToByteArray());
        public static Guid ReadGuid(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new FormatException("Truncated Guid.");
            return new Guid(bytes);
        }
        public static void WriteShared<T>(BinaryWriter writer, T value) where T : class
        {
            var content = (writer as NetworkStateWriter)?.Content ?? throw new InvalidOperationException("Shared content was not configured.");
            writer.Write(value == null ? -1 : content.Id(value));
        }
        public static T ReadShared<T>(BinaryReader reader) where T : class
        {
            var content = (reader as NetworkStateReader)?.Content ?? throw new InvalidOperationException("Shared content was not configured.");
            var id = reader.ReadInt32(); return id == -1 ? null : content.Get<T>(id);
        }
        public static void WriteNullable<T>(BinaryWriter writer, T? value, Action<BinaryWriter, T> write) where T : struct
        { writer.Write(value.HasValue); if (value.HasValue) write(writer, value.Value); }
        public static T? ReadNullable<T>(BinaryReader reader, Func<BinaryReader, T> read) where T : struct =>
            ReadBoolean(reader) ? read(reader) : (T?)null;
        public static void WriteDictionary<TKey, TValue>(BinaryWriter writer, Dictionary<TKey, TValue> values,
            Action<BinaryWriter, TKey> writeKey, Action<BinaryWriter, TValue> writeValue)
        {
            TrackCollection(writer, values); WriteLength(writer, values?.Count ?? -1);
            if (values != null) foreach (var item in values) { writeKey(writer, item.Key); writeValue(writer, item.Value); }
        }
        public static Dictionary<TKey, TValue> ReadDictionary<TKey, TValue>(BinaryReader reader,
            Func<BinaryReader, TKey> readKey, Func<BinaryReader, TValue> readValue)
        {
            var count = ReadLength(reader, MaxItems); if (count < 0) return null; Consume(reader, count);
            var values = new Dictionary<TKey, TValue>(count);
            for (var i = 0; i < count; i++)
            {
                var key = readKey(reader); var value = readValue(reader);
                if (key == null || values.ContainsKey(key)) throw new FormatException("Invalid or duplicate network dictionary key.");
                values.Add(key, value);
            }
            return values;
        }
        public static bool WriteObject(BinaryWriter writer, object value)
        {
            if (value != null && writer is NetworkStateWriter bounded && !bounded.References.Add(value))
                throw new ArgumentException("Generated network state must be a detached value tree; shared object references are unsupported.");
            writer.Write(value != null); return value != null;
        }
        public static void WriteBoolean(BinaryWriter writer, bool value) => writer.Write(value);
        public static bool ReadBoolean(BinaryReader reader)
        {
            var value = reader.ReadByte();
            if (value > 1) throw new FormatException("Invalid network boolean.");
            return value == 1;
        }
        public static void WriteByte(BinaryWriter writer, byte value) => writer.Write(value);
        public static byte ReadByte(BinaryReader reader) => reader.ReadByte();
        public static void WriteSByte(BinaryWriter writer, sbyte value) => writer.Write(value);
        public static sbyte ReadSByte(BinaryReader reader) => reader.ReadSByte();
        public static void WriteInt16(BinaryWriter writer, short value) => writer.Write(value);
        public static short ReadInt16(BinaryReader reader) => reader.ReadInt16();
        public static void WriteUInt16(BinaryWriter writer, ushort value) => writer.Write(value);
        public static ushort ReadUInt16(BinaryReader reader) => reader.ReadUInt16();
        public static void WriteInt32(BinaryWriter writer, int value) => writer.Write(value);
        public static int ReadInt32(BinaryReader reader) => reader.ReadInt32();
        public static void WriteUInt32(BinaryWriter writer, uint value) => writer.Write(value);
        public static uint ReadUInt32(BinaryReader reader) => reader.ReadUInt32();
        public static void WriteInt64(BinaryWriter writer, long value) => writer.Write(value);
        public static long ReadInt64(BinaryReader reader) => reader.ReadInt64();
        public static void WriteUInt64(BinaryWriter writer, ulong value) => writer.Write(value);
        public static ulong ReadUInt64(BinaryReader reader) => reader.ReadUInt64();
        public static void WriteChar(BinaryWriter writer, char value) => writer.Write((ushort)value);
        public static char ReadChar(BinaryReader reader) => (char)reader.ReadUInt16();
        public static void WriteSingle(BinaryWriter writer, float value) => writer.Write(Finite(value));
        public static float ReadSingle(BinaryReader reader) => Finite(reader.ReadSingle());
        public static void WriteDouble(BinaryWriter writer, double value) => writer.Write(Finite(value));
        public static double ReadDouble(BinaryReader reader) => Finite(reader.ReadDouble());
        public static void WriteEntityId(BinaryWriter writer, EntityId value) { writer.Write(value.Index); writer.Write(value.Generation); }
        public static EntityId ReadEntityId(BinaryReader reader) => new EntityId(reader.ReadInt32(), reader.ReadUInt32());
        public static void WriteVector2(BinaryWriter writer, Vector2 value) { WriteSingle(writer, value.X); WriteSingle(writer, value.Y); }
        public static Vector2 ReadVector2(BinaryReader reader) => new Vector2(ReadSingle(reader), ReadSingle(reader));
        public static void WriteString(BinaryWriter writer, string value)
        {
            if (value == null) { writer.Write(-1); return; }
            if (Utf8.GetByteCount(value) > MaxStringBytes) throw new ArgumentException("Network string limit exceeded.");
            NetworkPacket.Bytes(writer, Utf8.GetBytes(value));
        }
        public static string ReadString(BinaryReader reader)
        {
            var count = ReadLength(reader, MaxStringBytes);
            if (count < 0) return null;
            if (count > reader.BaseStream.Length - reader.BaseStream.Position) throw new FormatException("Truncated network string.");
            try { return Utf8.GetString(reader.ReadBytes(count)); }
            catch (DecoderFallbackException error) { throw new FormatException("Invalid network UTF-8.", error); }
        }
        public static void WriteArray<T>(BinaryWriter writer, T[] values, Action<BinaryWriter, T> write)
        {
            TrackCollection(writer, values);
            WriteLength(writer, values?.Length ?? -1);
            if (values != null) foreach (var value in values) write(writer, value);
        }
        public static T[] ReadArray<T>(BinaryReader reader, Func<BinaryReader, T> read)
        {
            var count = ReadLength(reader, MaxItems);
            if (count < 0) return null;
            Consume(reader, count);
            var values = new T[count];
            for (var i = 0; i < count; i++) values[i] = read(reader);
            return values;
        }
        public static void WriteList<T>(BinaryWriter writer, List<T> values, Action<BinaryWriter, T> write)
        {
            TrackCollection(writer, values);
            WriteLength(writer, values?.Count ?? -1);
            if (values != null) foreach (var value in values) write(writer, value);
        }
        public static List<T> ReadList<T>(BinaryReader reader, Func<BinaryReader, T> read)
        {
            var count = ReadLength(reader, MaxItems);
            if (count < 0) return null;
            Consume(reader, count);
            var values = new List<T>(count);
            for (var i = 0; i < count; i++) values.Add(read(reader));
            return values;
        }
        private static void WriteLength(BinaryWriter writer, int count)
        {
            if (count > MaxItems) throw new ArgumentException("Network collection limit exceeded.");
            if (writer is NetworkStateWriter bounded && (bounded.ItemsRemaining -= Math.Max(0, count)) < 0)
                throw new ArgumentException("Network state item budget exceeded.");
            writer.Write(count);
        }
        private static void Consume(BinaryReader reader, int count)
        {
            if (reader is NetworkStateReader bounded && (bounded.ItemsRemaining -= count) < 0)
                throw new FormatException("Network state item budget exceeded.");
        }
        private static void TrackCollection(BinaryWriter writer, object value)
        {
            if (value != null && writer is NetworkStateWriter bounded && !bounded.References.Add(value))
                throw new ArgumentException("Shared network collection references are unsupported.");
        }
        private static int ReadLength(BinaryReader reader, int max)
        {
            var count = reader.ReadInt32();
            if (count < -1 || count > max) throw new FormatException("Invalid network length.");
            return count;
        }
        private static float Finite(float value) => float.IsNaN(value) || float.IsInfinity(value)
            ? throw new FormatException("Network values must be finite.") : value;
        private static double Finite(double value) => double.IsNaN(value) || double.IsInfinity(value)
            ? throw new FormatException("Network values must be finite.") : value;
    }

    internal sealed class NetworkStateReader : BinaryReader
    {
        internal NetworkContent Content;
        internal int ItemsRemaining = 16384;
        internal NetworkStateReader(Stream stream) : base(stream, Encoding.UTF8, true) { }
    }
    internal sealed class NetworkStateWriter : BinaryWriter
    {
        internal NetworkContent Content;
        internal int ItemsRemaining = 16384;
        internal readonly HashSet<object> References = new(ReferencesByIdentity.Instance);
        internal NetworkStateWriter(Stream stream) : base(stream, Encoding.UTF8, true) { }
    }
    internal sealed class ReferencesByIdentity : IEqualityComparer<object>
    {
        internal static readonly ReferencesByIdentity Instance = new();
        public new bool Equals(object left, object right) => ReferenceEquals(left, right);
        public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
    }
}
