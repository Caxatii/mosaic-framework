using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Mosaic.Core
{
    internal static class NetworkPacket
    {
        internal const int MaximumBytes = 8388608;
        internal static byte[] Write(Action<BinaryWriter> write, NetworkContent content = null)
        {
            using var stream = new MemoryStream();
            using var writer = new NetworkStateWriter(stream) { Content = content };
            write(writer);
            if (stream.Length > MaximumBytes) throw new InvalidOperationException("Network packet exceeds the byte limit.");
            return stream.ToArray();
        }
        internal static T Read<T>(byte[] packet, Func<BinaryReader, T> read, NetworkContent content = null)
        {
            if (packet == null) throw new ArgumentNullException(nameof(packet));
            if (packet.Length > MaximumBytes) throw new FormatException("Network packet exceeds the byte limit.");
            using var stream = new MemoryStream(packet, false);
            using var reader = new NetworkStateReader(stream) { Content = content };
            try
            {
                var value = read(reader);
                if (stream.Position != stream.Length) throw new FormatException("Trailing network packet data.");
                return value;
            }
            catch (EndOfStreamException error) { throw new FormatException("Truncated network packet.", error); }
        }
        internal static int Count(BinaryReader reader, int maximum)
        {
            var count = reader.ReadInt32();
            if (count < 0 || count > maximum) throw new FormatException("Invalid network collection length.");
            return count;
        }
        internal static byte[] Bytes(BinaryReader reader, int maximum)
        {
            var count = Count(reader, maximum);
            if (count > reader.BaseStream.Length - reader.BaseStream.Position) throw new FormatException("Truncated network payload.");
            return reader.ReadBytes(count);
        }
        internal static void Bytes(BinaryWriter writer, byte[] bytes) { writer.Write(bytes.Length); writer.Write(bytes); }
        internal static Guid Guid(BinaryReader reader)
        {
            var bytes = reader.ReadBytes(16);
            if (bytes.Length != 16) throw new FormatException("Truncated stream identity.");
            var value = new Guid(bytes);
            if (value == System.Guid.Empty) throw new FormatException("Empty stream identity.");
            return value;
        }
        internal static ulong Fingerprint(IEnumerable<string> entries)
        {
            var hash = 14695981039346656037UL;
            foreach (var entry in entries)
                foreach (var value in Encoding.UTF8.GetBytes(entry + "\n")) { hash ^= value; hash *= 1099511628211UL; }
            return hash;
        }
    }
}
