using System;
using System.Collections.Generic;
using System.IO;

namespace DWServer
{
    /// <summary>bdTags service 0x34 (52) — Demonware\reference\src\bd\bdTags.cpp</summary>
    public static class DWTags
    {
        private static readonly object Gate = new object();
        // collection -> entity -> list of (pri,sec)
        private static readonly Dictionary<uint, Dictionary<ulong, List<KeyValuePair<ulong, ulong>>>> Store =
            new Dictionary<uint, Dictionary<ulong, List<KeyValuePair<ulong, ulong>>>>();

        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdTags", data);
            if (data.Get<int>("type") != 52) return;
            var packet = DWRouter.GetMessage(data);
            byte call;
            if (!packet.ByteBuffer.TryReadTask(out call))
            {
                var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                Log.Debug("non-task frame in DWTags (first=0x" + first.ToString("X2") + ") — SoftOk");
                DWRouter.SoftOk(data, packet, 1);
                return;
            }
            
            Log.Info("  task=" + call);
            try
            {
                switch (call)
                {
                    case 2: SetTagsForEntityID(data, packet); break;
                    default: EmptyOk(packet, call); break;
                }
                data.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Error("DWTags: " + e);
                EmptyOk(packet, call);
                data.Arguments["handled"] = true;
            }
        }

        private static void SetTagsForEntityID(MessageData data, DWMessage packet)
        {
            var collection = packet.ByteBuffer.ReadUInt32();
            var entity = packet.ByteBuffer.ReadUInt64();
            var tags = new List<KeyValuePair<ulong, ulong>>();
            // Best-effort: consume remaining u64 pairs (array framing may vary)
            while (packet.ByteBuffer.RemainingBytes >= 18)
            {
                try
                {
                    var a = packet.ByteBuffer.ReadUInt64();
                    var b = packet.ByteBuffer.ReadUInt64();
                    tags.Add(new KeyValuePair<ulong, ulong>(a, b));
                }
                catch { break; }
            }
            lock (Gate)
            {
                if (!Store.ContainsKey(collection))
                    Store[collection] = new Dictionary<ulong, List<KeyValuePair<ulong, ulong>>>();
                Store[collection][entity] = tags;
                Persist(collection, entity, tags);
            }
            Log.Info(string.Format("bdTags set collection={0} entity={1:X} tags={2}", collection, entity, tags.Count));
            EmptyOk(packet, 2);
            data.Arguments["handled"] = true;
        }

        private static string StoreKey(uint collection, ulong entity) =>
            string.Format("tags_{0:x8}_{1:x16}", collection, entity);

        private static void Persist(uint collection, ulong entity, List<KeyValuePair<ulong, ulong>> tags)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(tags.Count);
                foreach (var tag in tags)
                {
                    writer.Write(tag.Key);
                    writer.Write(tag.Value);
                }
                LocalStore.SaveFile(StoreKey(collection, entity), unchecked((int)entity), stream.ToArray());
            }
        }

        private static void EmptyOk(DWMessage packet, byte call)
        {
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(call);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
        }
    }
}
