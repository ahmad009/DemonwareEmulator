using System;
using System.Collections.Generic;

namespace DWServer
{
    /// <summary>IW5 bdKeyArchive (service 15): write/read entity key-value records.</summary>
    public static class DWKeyArchive
    {
        private readonly struct ArchiveKey : IEquatable<ArchiveKey>
        {
            public readonly ulong Entity;
            public readonly bool Team;
            public readonly ushort Key;

            public ArchiveKey(ulong entity, bool team, ushort key)
            {
                Entity = entity;
                Team = team;
                Key = key;
            }

            public bool Equals(ArchiveKey other) => Entity == other.Entity && Team == other.Team && Key == other.Key;
            public override bool Equals(object? obj) => obj is ArchiveKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Entity, Team, Key);
        }

        private readonly struct ArchiveValue
        {
            public readonly long Value;
            public readonly byte Type;

            public ArchiveValue(long value, byte type)
            {
                Value = value;
                Type = type;
            }
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<ArchiveKey, ArchiveValue> Values = new Dictionary<ArchiveKey, ArchiveValue>();

        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdKeyArchive", data);
            if (data.Get<int>("type") != 15 || !data.Get<bool>("crypt")) return;

            var packet = DWRouter.GetMessage(data);
            if (!packet.ByteBuffer.TryReadTask(out var task))
            {
                DWRouter.SoftOk(data, packet, 1);
                data.Arguments["handled"] = true;
                return;
            }

            try
            {
                switch (task)
                {
                    case 1: Write(data, packet); break;
                    case 2: Read(data, packet); break;
                    default: ReplyEmpty(data, packet, task); break;
                }
            }
            catch (Exception e)
            {
                Log.Error("bdKeyArchive: " + e.Message);
                ReplyEmpty(data, packet, task);
            }
        }

        private static void Write(MessageData data, DWMessage packet)
        {
            var entity = packet.ByteBuffer.ReadUInt64();
            var team = packet.ByteBuffer.ReadBool();
            var count = 0;
            lock (Gate)
            {
                // bdKeyArchive::write serializes key/value/type tuples until the
                // end of the task buffer; there is no tuple count on the wire.
                while (packet.ByteBuffer.RemainingBytes >= 12)
                {
                    var key = packet.ByteBuffer.ReadUInt16();
                    var value = packet.ByteBuffer.ReadInt64();
                    var type = packet.ByteBuffer.ReadByte();
                    var archiveKey = new ArchiveKey(entity, team, key);
                    var archiveValue = new ArchiveValue(value, type);
                    Values[archiveKey] = archiveValue;
                    Persist(archiveKey, archiveValue);
                    count++;
                }
            }

            Log.Info(string.Format("bdKeyArchive write entity={0:X} team={1} values={2}", entity, team, count));
            ReplyEmpty(data, packet, 1);
        }

        private static void Read(MessageData data, DWMessage packet)
        {
            var entity = packet.ByteBuffer.ReadUInt64();
            var team = packet.ByteBuffer.ReadBool();
            // The SDK includes a second scope flag before the requested key list.
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 1)
                packet.ByteBuffer.ReadBool();

            var keys = new List<ushort>();
            while (packet.ByteBuffer.RemainingBytes >= 3)
                keys.Add(packet.ByteBuffer.ReadUInt16());

            var rows = new List<(ushort key, ArchiveValue value)>();
            lock (Gate)
            {
                foreach (var key in keys)
                {
                    var archiveKey = new ArchiveKey(entity, team, key);
                    if (Values.TryGetValue(archiveKey, out var value) || TryLoad(archiveKey, out value))
                        rows.Add((key, value));
                }
            }

            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)2);
            reply.ByteBuffer.Write((uint)rows.Count);
            reply.ByteBuffer.Write((uint)rows.Count);
            foreach (var row in rows)
            {
                reply.ByteBuffer.Write(row.key);
                reply.ByteBuffer.Write(row.value.Value);
                reply.ByteBuffer.Write(row.value.Type);
            }
            reply.Send(true);
            data.Arguments["handled"] = true;
            Log.Info(string.Format("bdKeyArchive read entity={0:X} team={1} requested={2} found={3}", entity, team, keys.Count, rows.Count));
        }

        private static string StoreKey(ArchiveKey key) =>
            string.Format("keyarchive_{0:x16}_{1}_{2:x4}", key.Entity, key.Team ? 1 : 0, key.Key);

        private static void Persist(ArchiveKey key, ArchiveValue value)
        {
            var bytes = new byte[9];
            Array.Copy(BitConverter.GetBytes(value.Value), bytes, 8);
            bytes[8] = value.Type;
            LocalStore.SaveFile(StoreKey(key), unchecked((int)key.Entity), bytes);
        }

        private static bool TryLoad(ArchiveKey key, out ArchiveValue value)
        {
            value = default;
            var bytes = LocalStore.GetFile(StoreKey(key));
            if (bytes == null || bytes.Length != 9) return false;
            value = new ArchiveValue(BitConverter.ToInt64(bytes, 0), bytes[8]);
            Values[key] = value;
            return true;
        }

        private static void ReplyEmpty(MessageData data, DWMessage packet, byte task)
        {
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(task);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
            data.Arguments["handled"] = true;
        }
    }
}
