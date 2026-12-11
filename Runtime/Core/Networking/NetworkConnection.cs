using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Mosaic.Core
{
    /// <summary>Message connection. Sessions drain it on the simulation thread; IO never touches a World.</summary>
    public interface INetworkConnection : IDisposable
    {
        bool IsOpen { get; }
        bool TryReceive(out byte[] packet);
        void Send(byte[] packet);
    }

    public static class NetworkConnection
    {
        public static (INetworkConnection Server, INetworkConnection Client) MemoryPair()
        {
            var server = new MemoryConnection(); var client = new MemoryConnection();
            server.Other = client; client.Other = server; return (server, client);
        }
        public static INetworkConnection FromStream(Stream duplexStream) => new StreamConnection(duplexStream);

        private sealed class Inbox
        {
            private readonly Queue<byte[]> _queue = new();
            private int _bytes;
            internal void Add(byte[] packet)
            {
                if (packet == null || packet.Length == 0 || packet.Length > NetworkPacket.MaximumBytes) throw new ArgumentException("Invalid connection packet.");
                lock (_queue)
                {
                    if (_queue.Count >= 256 || _bytes + packet.Length > 16777216) throw new IOException("Connection inbox limit exceeded.");
                    var copy = (byte[])packet.Clone(); _queue.Enqueue(copy); _bytes += copy.Length;
                }
            }
            internal bool Take(out byte[] packet)
            {
                lock (_queue)
                {
                    if (_queue.Count == 0) { packet = null; return false; }
                    packet = _queue.Dequeue(); _bytes -= packet.Length; return true;
                }
            }
        }
        private sealed class MemoryConnection : INetworkConnection
        {
            internal MemoryConnection Other;
            private readonly Inbox _inbox = new();
            private bool _closed;
            public bool IsOpen => !_closed && !Other._closed;
            public bool TryReceive(out byte[] packet) => _inbox.Take(out packet);
            public void Send(byte[] packet) { if (!IsOpen) throw new IOException("Connection closed."); Other._inbox.Add(packet); }
            public void Dispose() => _closed = true;
        }
        private sealed class StreamConnection : INetworkConnection
        {
            private readonly StreamPacketTransport _transport;
            private readonly CancellationTokenSource _stop = new();
            private readonly Inbox _incoming = new();
            private readonly Inbox _outgoing = new();
            private readonly SemaphoreSlim _available = new(0);
            private volatile bool _closed;
            internal StreamConnection(Stream stream)
            {
                _transport = new StreamPacketTransport(stream);
                _ = Read(); _ = Write();
            }
            public bool IsOpen => !_closed;
            public bool TryReceive(out byte[] packet) => _incoming.Take(out packet);
            public void Send(byte[] packet)
            { if (_closed) throw new IOException("Connection closed."); _outgoing.Add(packet); _available.Release(); }
            private async Task Read()
            {
                try { while (!_closed) _incoming.Add(await _transport.ReceiveAsync(_stop.Token).ConfigureAwait(false)); }
                catch (Exception) { Dispose(); }
            }
            private async Task Write()
            {
                try
                {
                    while (!_closed)
                    {
                        await _available.WaitAsync(_stop.Token).ConfigureAwait(false);
                        if (_outgoing.Take(out var packet)) await _transport.SendAsync(packet, _stop.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception) { Dispose(); }
            }
            public void Dispose() { if (_closed) return; _closed = true; _stop.Cancel(); _transport.Dispose(); }
        }
    }
}
