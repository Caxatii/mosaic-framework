using System.Collections.Generic;
using System;

namespace Mosaic.Core
{
    /// <summary>Opaque, immutable full snapshot. Contains only granted encoded models, never server model instances.</summary>
    public sealed class ReplicationSnapshot
    {
        internal readonly object Policy;
        internal readonly Guid Stream;
        internal readonly ulong Schema;
        internal readonly SnapshotEntity[] Entities;
        internal readonly TimelineState Timeline;
        internal ReplicationSnapshot(object policy, Guid stream, long sequence, List<SnapshotEntity> entities, ulong schema, TimelineState timeline = null)
        {
            Policy = policy; Stream = stream; Sequence = sequence; Schema = schema;
            Entities = entities.ToArray();
            Timeline = timeline ?? new TimelineState();
            foreach (var entity in Entities) ModelCount += entity.Models.Length;
        }
        public long Sequence { get; }
        public int EntityCount => Entities.Length;
        public int ModelCount { get; }

        public byte[] ToBytes() => NetworkPacket.Write(writer =>
        {
            writer.Write(0x52504C33); writer.Write(Schema); writer.Write(Stream.ToByteArray()); writer.Write(Sequence);
            writer.Write(Entities.Length);
            foreach (var entity in Entities)
            {
                writer.Write(entity.Id.Index); writer.Write(entity.Id.Generation);
                writer.Write(entity.Spawn.HasValue);
                if (entity.Spawn is { } spawn) { writer.Write(spawn.Session.ToByteArray()); writer.Write(spawn.Command); writer.Write(spawn.Ordinal); }
                writer.Write(entity.Models.Length);
                foreach (var model in entity.Models) { writer.Write(model.Id); NetworkPacket.Bytes(writer, model.Payload); }
                writer.Write(entity.Action.ToByteArray());
            }
            writer.Write(Timeline.Schema); writer.Write(Timeline.Entries.Count);
            foreach (var entry in Timeline.Entries)
            {
                writer.Write(entry.Id.Session.ToByteArray()); writer.Write(entry.Id.Command); writer.Write(entry.Id.Ordinal); writer.Write(entry.Tick);
                writer.Write(entry.Owner.HasValue);
                if (entry.Owner is { } owner) NetworkStateIO.WriteEntityId(writer, owner);
                writer.Write(entry.CancelWithOwner); writer.Write(entry.Shared); writer.Write(entry.Origin.ToByteArray());
                writer.Write(entry.Command.Id); NetworkPacket.Bytes(writer, entry.Command.Payload);
            }
        });

        /// <summary>Decode only packets received from the authenticated authority for this recipient.</summary>
        public static ReplicationSnapshot FromBytes(byte[] packet, ReplicationPolicy policy, ReplicationLimits limits = null)
        {
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            limits ??= new ReplicationLimits();
            policy.Freeze();
            return NetworkPacket.Read(packet, reader =>
            {
                if (reader.ReadInt32() != 0x52504C33 || reader.ReadUInt64() != policy.Schema)
                    throw new FormatException("Replication protocol or model schema mismatch.");
                var stream = NetworkPacket.Guid(reader);
                var sequence = reader.ReadInt64();
                if (sequence <= 0) throw new FormatException("Invalid snapshot sequence.");
                var count = NetworkPacket.Count(reader, limits.MaxEntities);
                var entities = new List<SnapshotEntity>();
                var indices = new HashSet<int>();
                long total = 0;
                var spawnKeys = new HashSet<NetworkSpawnId>();
                var actionKeys = new HashSet<Guid>();
                for (var i = 0; i < count; i++)
                {
                    var id = new EntityId(reader.ReadInt32(), reader.ReadUInt32());
                    if (id.Index < 0 || id.Index > limits.MaxEntityIndex || !indices.Add(id.Index))
                        throw new FormatException("Invalid or duplicate entity index.");
                    NetworkSpawnId? spawn = null;
                    if (reader.ReadBoolean())
                    {
                        var key = new NetworkSpawnId(NetworkPacket.Guid(reader), reader.ReadInt64(), reader.ReadInt32());
                        if (key.Session == Guid.Empty || key.Command <= 0 || key.Ordinal < 0 || key.Ordinal >= 64 || !spawnKeys.Add(key)) throw new FormatException("Invalid spawn identity.");
                        spawn = key;
                    }
                    var modelCount = NetworkPacket.Count(reader, limits.MaxModelsPerEntity);
                    var models = new List<SnapshotModel>();
                    var types = new HashSet<int>();
                    for (var m = 0; m < modelCount; m++)
                    {
                        var modelId = reader.ReadInt32();
                        policy.Rule(modelId);
                        if (!types.Add(modelId)) throw new FormatException("Duplicate model ID.");
                        var payload = NetworkPacket.Bytes(reader, limits.MaxPayloadBytes);
                        total += payload.Length;
                        if (total > limits.MaxPayloadBytes) throw new FormatException("Snapshot payload limit exceeded.");
                        models.Add(new SnapshotModel(modelId, payload));
                    }
                    var action = NetworkStateIO.ReadGuid(reader);
                    if (action != Guid.Empty && !actionKeys.Add(action) || spawn.HasValue && action == Guid.Empty) throw new FormatException("Invalid or duplicate public action identity.");
                    entities.Add(new SnapshotEntity(id, models, spawn, action));
                }
                var timeline = new TimelineState { Schema = reader.ReadUInt64() };
                var scheduled = NetworkPacket.Count(reader, 256); var scheduledIds = new HashSet<NetworkSpawnId>();
                for (var index = 0; index < scheduled; index++)
                {
                    var key = new NetworkSpawnId(NetworkPacket.Guid(reader), reader.ReadInt64(), reader.ReadInt32());
                    var tick = reader.ReadInt64();
                    if (key.Command <= 0 || key.Ordinal < 0 || key.Ordinal >= 64 || tick <= 0 || !scheduledIds.Add(key)) throw new FormatException("Invalid scheduled identity or deadline.");
                    EntityId? owner = NetworkStateIO.ReadBoolean(reader) ? NetworkStateIO.ReadEntityId(reader) : (EntityId?)null;
                    var cancel = NetworkStateIO.ReadBoolean(reader); var shared = NetworkStateIO.ReadBoolean(reader);
                    var origin = NetworkStateIO.ReadGuid(reader);
                    var command = reader.ReadInt32();
                    if (command <= 0) throw new FormatException("Invalid scheduled command type.");
                    timeline.Entries.Add(new TimelineEntry(key, tick, owner, cancel, shared, origin, new EncodedCommand(1, command, NetworkPacket.Bytes(reader, PredictionProtocol.MaxCommandBytes))));
                }
                return new ReplicationSnapshot(policy.Identity, stream, sequence, entities, policy.Schema, timeline);
            });
        }
    }

    internal sealed class SnapshotEntity
    {
        internal readonly EntityId Id;
        internal readonly SnapshotModel[] Models;
        internal readonly NetworkSpawnId? Spawn;
        internal readonly Guid Action;
        internal SnapshotEntity(EntityId id, List<SnapshotModel> models, NetworkSpawnId? spawn = null, Guid action = default) { Id = id; Models = models.ToArray(); Spawn = spawn; Action = action; }
    }

    internal sealed class SnapshotModel
    {
        internal readonly int Id;
        internal readonly byte[] Payload;
        internal SnapshotModel(int id, byte[] payload) { Id = id; Payload = payload; }
    }
}
