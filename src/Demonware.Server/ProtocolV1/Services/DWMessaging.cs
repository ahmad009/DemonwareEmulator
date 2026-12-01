using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DWServer
{
    class DWMessaging
    {
        private sealed class MailMessage
        {
            public ulong Id;
            public ulong Sender;
            public byte[] Payload;
        }

        private static readonly object MailGate = new object();
        private static readonly Dictionary<ulong, List<MailMessage>> Mailboxes = new Dictionary<ulong, List<MailMessage>>();
        private static long _nextMailId;

        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdMessaging", data);
            var type = data.Get<int>("type");
            if (type != 6) return;

            var packet = DWRouter.GetMessage(data);
            byte call;
            if (!packet.ByteBuffer.TryReadTask(out call))
            {
                var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                Log.Debug("non-task frame in DWMessaging (first=0x" + first.ToString("X2") + ") — SoftOk");
                DWRouter.SoftOk(data, packet, 1);
                return;
            }

            Log.Info("  task=" + call);
            try
            {
                switch (call)
                {
                    case 1:
                        GetMailHeaders(data, packet);
                        break;
                    case 3:
                        DeleteMail(data, packet);
                        break;
                    case 4:
                        SendMail(data, packet);
                        break;
                    case 9:
                        GetMailBodies(data, packet);
                        break;
                    case 14:
                        SendGlobalInstantMessage(data, packet);
                        break;
                    default:
                        Log.Debug("unknown packet " + call + " in bdMessaging");
                        EmptyOk(data, packet, call);
                        break;
                }
            }
            catch (Exception e)
            {
                Log.Error(e.ToString());
                DWRouter.SoftOk(data, packet, call);
            }
        }

        private static void SendMail(MessageData data, DWMessage packet)
        {
            // bdMessaging::sendMail (service 6, task 4) writes a blob followed by
            // recipient IDs. The recipient count is known to the caller and is not
            // serialized in the request.
            var payload = packet.ByteBuffer.ReadBlob() ?? Array.Empty<byte>();
            var sender = DWRouter.GetIDForData(data);
            var recipients = new List<ulong>();
            while (packet.ByteBuffer.RemainingBytes >= 9)
            {
                if (packet.ByteBuffer.PeekByte() != 10) break;
                recipients.Add(packet.ByteBuffer.ReadUInt64());
            }

            lock (MailGate)
            {
                foreach (var recipient in recipients)
                {
                    ulong id;
                    do
                    {
                        id = unchecked((ulong)System.Threading.Interlocked.Increment(ref _nextMailId));
                    } while (LocalStore.GetFile(MailStoreKey(recipient, id)) != null);

                    if (!Mailboxes.TryGetValue(recipient, out var inbox))
                        Mailboxes[recipient] = inbox = new List<MailMessage>();
                    var item = new MailMessage
                    {
                        Id = id,
                        Sender = sender,
                        Payload = (byte[])payload.Clone()
                    };
                    inbox.Add(item);
                    SaveMail(recipient, item);
                }
            }

            Log.Info(string.Format("bdMessaging sendMail sender={0:X} recipients={1} bytes={2}", sender, recipients.Count, payload.Length));
            EmptyOk(data, packet, 4);
        }

        private static void DeleteMail(MessageData data, DWMessage packet)
        {
            // bdMessaging::deleteMail (service 6, task 3) serializes each mail ID
            // directly; the SDK supplies the count to the request builder.
            var ids = new HashSet<ulong>();
            while (packet.ByteBuffer.RemainingBytes >= 9)
            {
                if (packet.ByteBuffer.PeekByte() != 10) break;
                ids.Add(packet.ByteBuffer.ReadUInt64());
            }

            var owner = DWRouter.GetIDForData(data);
            lock (MailGate)
            {
                if (Mailboxes.TryGetValue(owner, out var inbox))
                {
                    inbox.RemoveAll(message => ids.Contains(message.Id));
                }
                foreach (var id in ids)
                    LocalStore.DeleteFile(MailStoreKey(owner, id));
            }

            Log.Info(string.Format("bdMessaging deleteMail owner={0:X} ids={1}", owner, ids.Count));
            EmptyOk(data, packet, 3);
        }

        private static string MailStoreKey(ulong recipient, ulong id) =>
            string.Format("mail_{0:x16}_{1:x16}", recipient, id);

        private static void SaveMail(ulong recipient, MailMessage item)
        {
            using (var ms = new MemoryStream())
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(item.Sender);
                writer.Write(item.Payload.Length);
                writer.Write(item.Payload);
                LocalStore.SaveFile(MailStoreKey(recipient, item.Id), unchecked((int)recipient), ms.ToArray());
            }
        }

        private static List<MailMessage> LoadMail(ulong recipient)
        {
            lock (MailGate)
            {
                if (Mailboxes.TryGetValue(recipient, out var cached)) return cached;

                var inbox = new List<MailMessage>();
                var dir = Path.Combine(LocalStore.Backend.Root, "files");
                var prefix = string.Format("mail_{0:x16}_", recipient);
                if (Directory.Exists(dir))
                {
                    foreach (var path in Directory.GetFiles(dir, prefix + "*.bin"))
                    {
                        var key = Path.GetFileNameWithoutExtension(path);
                        var hexId = key.Substring(prefix.Length);
                        if (!ulong.TryParse(hexId, System.Globalization.NumberStyles.HexNumber, null, out var id)) continue;
                        try
                        {
                            var bytes = LocalStore.GetFile(key);
                            if (bytes == null) continue;
                            using (var ms = new MemoryStream(bytes))
                            using (var reader = new BinaryReader(ms))
                            {
                                var sender = reader.ReadUInt64();
                                var length = reader.ReadInt32();
                                if (length < 0 || length > 1024 * 1024 || length > ms.Length - ms.Position) continue;
                                inbox.Add(new MailMessage { Id = id, Sender = sender, Payload = reader.ReadBytes(length) });
                            }
                        }
                        catch { }
                    }
                }

                Mailboxes[recipient] = inbox;
                return inbox;
            }
        }

        private static string SenderName(ulong sender)
        {
            if (!DWRouter.Connections.TryGetValue(sender, out var cid)) return "";
            return DWRouter.CIDToName.TryGetValue(cid, out var name) ? name : "";
        }

        private static void GetMailHeaders(MessageData data, DWMessage packet)
        {
            var inbox = LoadMail(DWRouter.GetIDForData(data));
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)1);
            reply.ByteBuffer.Write((uint)inbox.Count);
            reply.ByteBuffer.Write((uint)inbox.Count);
            foreach (var item in inbox)
            {
                reply.ByteBuffer.Write(item.Id);
                reply.ByteBuffer.Write(item.Sender);
                reply.ByteBuffer.Write(SenderName(item.Sender));
                reply.ByteBuffer.Write((uint)item.Payload.Length);
            }
            reply.Send(true);
            data.Arguments["handled"] = true;
        }

        private static void GetMailBodies(MessageData data, DWMessage packet)
        {
            var ids = new List<ulong>();
            while (packet.ByteBuffer.RemainingBytes >= 9 && packet.ByteBuffer.PeekByte() == 10)
                ids.Add(packet.ByteBuffer.ReadUInt64());

            var inbox = LoadMail(DWRouter.GetIDForData(data));
            var messages = inbox.Where(item => ids.Contains(item.Id)).ToList();
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)9);
            reply.ByteBuffer.Write((uint)messages.Count);
            reply.ByteBuffer.Write((uint)messages.Count);
            foreach (var item in messages)
            {
                reply.ByteBuffer.Write(item.Id);
                reply.ByteBuffer.WriteBlob(item.Payload);
            }
            reply.Send(true);
            data.Arguments["handled"] = true;
        }

        private static void EmptyOk(MessageData data, DWMessage packet, byte call)
        {
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(call);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
            data.Arguments["handled"] = true;
        }

        private static void SendGlobalInstantMessage(MessageData mdata, DWMessage packet)
        {
            var bdOnlineID = packet.ByteBuffer.ReadUInt64();
            var payload = packet.ByteBuffer.ReadBlob();

            if (DWRouter.Connections.ContainsKey(bdOnlineID))
            {
                try
                {
                    var ourID = DWRouter.GetIDForData(mdata);
                    var cid = DWRouter.Connections[bdOnlineID];
                    var treply = packet.MakeReply(2, false, cid);
                    treply.ByteBuffer.Write((uint)21);
                    treply.ByteBuffer.Write(ourID);
                    treply.ByteBuffer.Write("someone");
                    treply.ByteBuffer.WriteBlob(payload);
                    treply.Send(true);
                    Log.Verbose("sent IM to " + bdOnlineID.ToString("X16") + " from " + ourID.ToString("X16"));
                }
                catch
                {
                    EmptyOk(mdata, packet, 14);
                    return;
                }
            }

            EmptyOk(mdata, packet, 14);
        }
    }
}
