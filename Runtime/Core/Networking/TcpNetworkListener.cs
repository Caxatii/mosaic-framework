using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Mosaic.Core
{
    /// <summary>Bounded TCP acceptance. The owning game thread assigns accepted connections to players.</summary>
    public sealed class TcpNetworkListener : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly ConcurrentQueue<INetworkConnection> _pending = new();
        private volatile bool _closed;
        public Exception Error { get; private set; }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public TcpNetworkListener(int port, string bindAddress = "127.0.0.1")
        {
            if (port < 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            _listener = new TcpListener(IPAddress.Parse(bindAddress), port); _listener.Start(16); _ = Accept();
        }
        public bool TryAccept(out INetworkConnection connection)
        {
            lock (_pending) return _pending.TryDequeue(out connection);
        }
        private async Task Accept()
        {
            try
            {
                while (!_closed)
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    lock (_pending)
                    {
                        if (_closed || _pending.Count >= 16) client.Dispose();
                        else _pending.Enqueue(TcpConnection.Own(client));
                    }
                }
            }
            catch (Exception error) { if (!_closed) Error = error; }
        }
        public void Dispose()
        {
            lock (_pending)
            {
                if (_closed) return; _closed = true; _listener.Stop();
                while (_pending.TryDequeue(out var connection)) connection.Dispose();
            }
        }
    }
    /// <summary>Socket setup and cancellation, independent of game/world ownership.</summary>
    public static class TcpConnection
    {
        public static async Task<INetworkConnection> ConnectAsync(string host, int port, CancellationToken cancellation = default)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentException("Server address is required.");
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            var client = new TcpClient { NoDelay = true };
            using var cancelled = cancellation.Register(client.Dispose);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                await client.ConnectAsync(host, port).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested(); return Own(client);
            }
            catch { client.Dispose(); cancellation.ThrowIfCancellationRequested(); throw; }
        }
        internal static INetworkConnection Own(TcpClient client)
        { client.NoDelay = true; return new OwnedConnection(client); }
        private sealed class OwnedConnection : INetworkConnection
        {
            private readonly TcpClient _client;
            private readonly INetworkConnection _messages;
            internal OwnedConnection(TcpClient client) { _client = client; _messages = NetworkConnection.FromStream(client.GetStream()); }
            public bool IsOpen => _messages.IsOpen;
            public bool TryReceive(out byte[] packet) => _messages.TryReceive(out packet);
            public void Send(byte[] packet) => _messages.Send(packet);
            public void Dispose() { _messages.Dispose(); _client.Dispose(); }
        }
    }
}
