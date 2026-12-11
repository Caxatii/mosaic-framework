using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Mosaic.Core
{
    /// <summary>Bounded little-endian message framing over a duplex stream, including a TCP NetworkStream.</summary>
    public sealed class StreamPacketTransport : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly SemaphoreSlim _write = new(1, 1);
        private readonly SemaphoreSlim _read = new(1, 1);
        private bool _disposed;
        public StreamPacketTransport(Stream stream, bool leaveOpen = false)
        { _stream = stream ?? throw new ArgumentNullException(nameof(stream)); _leaveOpen = leaveOpen; }
        public async Task SendAsync(byte[] packet, CancellationToken cancellation = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamPacketTransport));
            if (packet == null || packet.Length == 0 || packet.Length > NetworkPacket.MaximumBytes)
                throw new ArgumentException("Packet length is outside the transport limit.", nameof(packet));
            var bytes = (byte[])packet.Clone();
            var header = new[] { (byte)bytes.Length, (byte)(bytes.Length >> 8), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 24) };
            await _write.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                await _stream.WriteAsync(header, 0, header.Length, cancellation).ConfigureAwait(false);
                await _stream.WriteAsync(bytes, 0, bytes.Length, cancellation).ConfigureAwait(false);
                await _stream.FlushAsync(cancellation).ConfigureAwait(false);
            }
            finally { _write.Release(); }
        }
        public async Task<byte[]> ReceiveAsync(CancellationToken cancellation = default)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(StreamPacketTransport));
            await _read.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                var header = new byte[4];
                await ReadExactly(header, cancellation).ConfigureAwait(false);
                var length = header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24;
                if (length <= 0 || length > NetworkPacket.MaximumBytes) throw new FormatException("Invalid transport frame length.");
                var packet = new byte[length];
                await ReadExactly(packet, cancellation).ConfigureAwait(false);
                return packet;
            }
            finally { _read.Release(); }
        }
        private async Task ReadExactly(byte[] buffer, CancellationToken cancellation)
        {
            var position = 0;
            while (position < buffer.Length)
            {
                var read = await _stream.ReadAsync(buffer, position, buffer.Length - position, cancellation).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("Connection closed during a packet.");
                position += read;
            }
        }
        public void Dispose() { if (_disposed) return; _disposed = true; if (!_leaveOpen) _stream.Dispose(); }
    }
}
