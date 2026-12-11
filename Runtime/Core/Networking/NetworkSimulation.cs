using System;
using System.Collections.Generic;
using System.IO;

namespace Mosaic.Core
{
    /// <summary>Deterministic development link. Session clocks receive only packets and elapsed local time.</summary>
    public sealed class NetworkSimulation : IDisposable
    {
        private sealed class Endpoint : INetworkConnection
        {
            internal Endpoint Other;
            internal NetworkSimulation Link;
            internal readonly Queue<byte[]> Inbox = new();
            internal bool Closed;
            public bool IsOpen => !Closed && !Other.Closed;
            public bool TryReceive(out byte[] packet)
            { packet = Inbox.Count == 0 ? null : Inbox.Dequeue(); return packet != null; }
            public void Send(byte[] packet)
            {
                if (!IsOpen) throw new IOException("Simulated connection closed.");
                if (packet == null || packet.Length > NetworkPacket.MaximumBytes) throw new ArgumentException("Invalid simulated packet.");
                if (Link._packets.Count >= 512 || Link._random.NextDouble() < Link.Loss) return;
                var delay = Math.Max(0, Link.DelayMilliseconds + (Link._random.NextDouble() * 2 - 1) * Link.JitterMilliseconds) / 1000;
                Link._packets.Add((Link._time + delay, ++Link._order, Other, (byte[])packet.Clone()));
            }
            public void Dispose() { Closed = true; Inbox.Clear(); }
        }
        private readonly Random _random;
        private readonly List<(double Due, long Order, Endpoint Target, byte[] Packet)> _packets = new();
        private double _time;
        private long _order;
        public NetworkSimulation(int seed = 17)
        {
            _random = new Random(seed);
            var server = new Endpoint { Link = this }; var client = new Endpoint { Link = this };
            server.Other = client; client.Other = server; Server = server; Client = client;
        }
        public INetworkConnection Server { get; }
        public INetworkConnection Client { get; }
        public int DelayMilliseconds { get; set; }
        public int JitterMilliseconds { get; set; }
        public float Loss { get; set; }
        public int PendingPackets => _packets.Count;
        public void Advance(double seconds)
        {
            if (seconds < 0 || double.IsInfinity(seconds) || double.IsNaN(seconds)) throw new ArgumentOutOfRangeException(nameof(seconds));
            _time += seconds;
            _packets.Sort((a, b) => a.Due != b.Due ? a.Due.CompareTo(b.Due) : a.Order.CompareTo(b.Order));
            while (_packets.Count > 0 && _packets[0].Due <= _time)
            {
                var value = _packets[0]; _packets.RemoveAt(0);
                if (value.Target.IsOpen && value.Target.Inbox.Count < 256) value.Target.Inbox.Enqueue(value.Packet);
            }
        }
        public void Dispose() { Server.Dispose(); Client.Dispose(); _packets.Clear(); }
    }
}
