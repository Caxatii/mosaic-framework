using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Mosaic.Core
{
    public enum AuthorityOutcome : byte { NotRecorded, Accepted, Rejected }
    public readonly struct PredictionCommandReceipt
    {
        public PredictionCommandReceipt(long tick, long sequence, AuthorityOutcome outcome, string reason)
        { Tick = tick; Sequence = sequence; Outcome = outcome; Reason = reason ?? ""; }
        public long Tick { get; }
        public long Sequence { get; }
        public AuthorityOutcome Outcome { get; }
        public string Reason { get; }
    }

    internal sealed class PredictionInputFrame
    {
        internal readonly long Tick;
        internal readonly EncodedCommand[] Commands;
        internal PredictionInputFrame(long tick, EncodedCommand[] commands) { Tick = tick; Commands = commands; }
        internal bool Same(PredictionInputFrame other)
        {
            if (Tick != other.Tick || Commands.Length != other.Commands.Length) return false;
            for (var i = 0; i < Commands.Length; i++)
            {
                var a = Commands[i]; var b = other.Commands[i];
                if (a.Sequence != b.Sequence || a.Id != b.Id || a.Payload.Length != b.Payload.Length) return false;
                for (var j = 0; j < a.Payload.Length; j++) if (a.Payload[j] != b.Payload[j]) return false;
            }
            return true;
        }
    }
    internal sealed class PredictionInputPacket
    {
        internal Guid Session;
        internal int Rate;
        internal ulong Schema;
        internal readonly List<PredictionInputFrame> Frames = new();
    }
    internal sealed class PredictionStatePacket
    {
        internal Guid Session;
        internal int Rate;
        internal long Tick;
        internal ulong CommandSchema;
        internal ReplicationSnapshot Snapshot;
        internal readonly List<PredictionCommandReceipt> Receipts = new();
    }

    internal static class PredictionProtocol
    {
        internal const int MaxHistory = 128;
        internal const int MaxCommandsPerTick = 8;
        internal const int MaxCommandBytes = 4096;
        internal const int MaxReceipts = MaxHistory * MaxCommandsPerTick;
        private const int InputMagic = 0x4D504931;
        private const int StateMagic = 0x4D505331;

        internal static byte[] Inputs(Guid session, int rate, ulong schema, IReadOnlyList<PredictionInputFrame> frames) => NetworkPacket.Write(writer =>
        {
            writer.Write(InputMagic); writer.Write(session.ToByteArray()); writer.Write(rate); writer.Write(schema); writer.Write(frames.Count);
            foreach (var frame in frames)
            {
                writer.Write(frame.Tick); writer.Write(frame.Commands.Length);
                foreach (var command in frame.Commands)
                { writer.Write(command.Sequence); writer.Write(command.Id); NetworkPacket.Bytes(writer, command.Payload); }
            }
        });

        internal static PredictionInputPacket ReadInputs(byte[] packet) => NetworkPacket.Read(packet, reader =>
        {
            if (reader.ReadInt32() != InputMagic) throw new FormatException("Input protocol mismatch.");
            var result = new PredictionInputPacket { Session = NetworkPacket.Guid(reader), Rate = reader.ReadInt32(), Schema = reader.ReadUInt64() };
            var count = NetworkPacket.Count(reader, MaxHistory);
            long previousTick = 0;
            long previousSequence = 0;
            for (var i = 0; i < count; i++)
            {
                var tick = reader.ReadInt64();
                if (tick <= previousTick) throw new FormatException("Input ticks must be positive and increasing.");
                previousTick = tick;
                var commands = new EncodedCommand[NetworkPacket.Count(reader, MaxCommandsPerTick)];
                for (var c = 0; c < commands.Length; c++)
                {
                    var sequence = reader.ReadInt64(); var id = reader.ReadInt32();
                    if (sequence <= previousSequence || id <= 0) throw new FormatException("Invalid command sequence or ID.");
                    previousSequence = sequence;
                    commands[c] = new EncodedCommand(sequence, id, NetworkPacket.Bytes(reader, MaxCommandBytes));
                }
                result.Frames.Add(new PredictionInputFrame(tick, commands));
            }
            return result;
        });

        internal static byte[] State(Guid session, int rate, long tick, ulong schema, ReplicationSnapshot snapshot,
            IEnumerable<PredictionCommandReceipt> receipts) => NetworkPacket.Write(writer =>
        {
            writer.Write(StateMagic); writer.Write(session.ToByteArray()); writer.Write(rate); writer.Write(tick); writer.Write(schema);
            NetworkPacket.Bytes(writer, snapshot.ToBytes());
            var results = new List<PredictionCommandReceipt>(receipts);
            writer.Write(results.Count);
            foreach (var result in results)
            {
                writer.Write(result.Tick); writer.Write(result.Sequence); writer.Write((byte)result.Outcome);
                NetworkPacket.Bytes(writer, Encoding.UTF8.GetBytes(result.Reason));
            }
        });

        internal static PredictionStatePacket ReadState(byte[] packet, ReplicationPolicy replication, ReplicationLimits limits) => NetworkPacket.Read(packet, reader =>
        {
            if (reader.ReadInt32() != StateMagic) throw new FormatException("State protocol mismatch.");
            var state = new PredictionStatePacket { Session = NetworkPacket.Guid(reader), Rate = reader.ReadInt32(), Tick = reader.ReadInt64(), CommandSchema = reader.ReadUInt64() };
            if (state.Tick < 0) throw new FormatException("Invalid authoritative tick.");
            state.Snapshot = ReplicationSnapshot.FromBytes(NetworkPacket.Bytes(reader, NetworkPacket.MaximumBytes), replication, limits);
            var count = NetworkPacket.Count(reader, MaxReceipts);
            var seen = new HashSet<long>();
            for (var i = 0; i < count; i++)
            {
                var tick = reader.ReadInt64(); var sequence = reader.ReadInt64(); var outcome = (AuthorityOutcome)reader.ReadByte();
                if (tick <= 0 || tick > state.Tick || sequence <= 0 || !seen.Add(sequence) ||
                    (outcome != AuthorityOutcome.Accepted && outcome != AuthorityOutcome.Rejected))
                    throw new FormatException("Invalid authoritative receipt.");
                var reason = Encoding.UTF8.GetString(NetworkPacket.Bytes(reader, 1024));
                state.Receipts.Add(new PredictionCommandReceipt(tick, sequence, outcome, reason));
            }
            return state;
        });
    }
}
