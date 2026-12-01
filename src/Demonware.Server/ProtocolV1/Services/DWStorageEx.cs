using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace DWServer
{
    /// <summary>
    /// Extended bdStorage tasks matching helpDW C++ / knackebrot DWServer.
    /// Task 5 empty list, 6 listPublisher, 8 update/upload, 10 set_user_file.
    /// </summary>
    public static class DWStorageEx
    {
        public static bool TryHandle(MessageData data, DWMessage packet, byte call)
        {
            switch (call)
            {
                case 5:
                    ListV1UserFiles(data, packet);
                    return true;
                case 6:
                    ListPublisherFiles(data, packet);
                    return true;
                case 8:
                    UpdateOrUpload(data, packet);
                    return true;
                case 10:
                    SetUserFile(data, packet);
                    return true;
                default:
                    return false;
            }
        }

        private static void ListV1UserFiles(MessageData data, DWMessage packet)
        {
            try
            {
                // helpDW: u64, u32 date, u16 max, u16 offset, string filter
                try
                {
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 0x0A)
                        packet.ByteBuffer.ReadUInt64();
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 8)
                        packet.ByteBuffer.ReadUInt32();
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                        packet.ByteBuffer.ReadUInt16();
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                        packet.ByteBuffer.ReadUInt16();
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
                        Log.Debug("task5 name hint: " + (packet.ByteBuffer.ReadString() ?? ""));
                }
                catch { }

                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)5);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((uint)0);
                reply.Send(true);
                data.Arguments["handled"] = true;
                Log.Info("bdStorage task=5 empty list (knackebrot/helpDW style)");
            }
            catch (Exception e)
            {
                Log.Error(e.ToString());
                DWRouter.Unknown(data, packet);
            }
        }

        private static void ListPublisherFiles(MessageData data, DWMessage packet)
        {
            try
            {
                // IW6: u32 startDate, u16 max, u16 offset, string filter
                // helpDW short list also accepts a lone filter string
                string filter = "";
                uint startDate = 0;
                try
                {
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 8)
                    {
                        startDate = packet.ByteBuffer.ReadUInt32();
                        if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                            packet.ByteBuffer.ReadUInt16();
                        if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                            packet.ByteBuffer.ReadUInt16();
                    }
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
                        filter = packet.ByteBuffer.ReadString() ?? "";
                }
                catch { }

                var dir = Path.Combine(AppContext.BaseDirectory, "data", "pub");
                if (!Directory.Exists(dir))
                    dir = Path.Combine(LocalStore.Backend.Root, "pub");

                string[] files = Directory.Exists(dir) ? Directory.GetFiles(dir) : new string[0];
                if (!string.IsNullOrEmpty(filter))
                {
                    try
                    {
                        var rx = new Regex(filter.Replace("*", ".*"), RegexOptions.IgnoreCase);
                        files = files.Where(f => rx.IsMatch(Path.GetFileName(f))).ToArray();
                    }
                    catch
                    {
                        files = files.Where(f => Path.GetFileName(f).IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
                    }
                }

                var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)6);
                reply.ByteBuffer.Write((uint)files.Length);
                reply.ByteBuffer.Write((uint)files.Length);
                foreach (var path in files)
                {
                    var name = Path.GetFileName(path);
                    var len = (uint)new FileInfo(path).Length;
                    // IW6 bdFileInfo order (also what helpDW C++ writes)
                    reply.ByteBuffer.Write(len);
                    reply.ByteBuffer.Write(DWStorage.StableFileId(name));
                    reply.ByteBuffer.Write(startDate != 0 ? startDate : now);
                    reply.ByteBuffer.Write(now);
                    reply.ByteBuffer.Write(false);
                    reply.ByteBuffer.Write(0UL);
                    reply.ByteBuffer.Write(name);
                }
                reply.Send(true);
                data.Arguments["handled"] = true;
                Log.Info(string.Format("bdStorage task=6 listPublisher count={0} filter={1}", files.Length, filter));
            }
            catch (Exception e)
            {
                Log.Error(e.ToString());
                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)6);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((uint)0);
                reply.Send(true);
            }
        }

        private static void UpdateOrUpload(MessageData data, DWMessage packet)
        {
            // helpDW update_v1: u64 fileId + blob
            // knackebrot / upload shape: string name + bool + blob
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                {
                    var id = packet.ByteBuffer.ReadUInt64();
                    var blob = packet.ByteBuffer.ReadBlob() ?? new byte[0];
                    var owner = DWRouter.GetIDForData(data);
                    var key = id.ToString("X") + "_" + owner.ToString("x16");
                    LocalStore.SaveFile(key, (int)owner, blob);
                    LocalStore.SaveFile(id.ToString("X"), (int)owner, blob);
                    Log.Info(string.Format("bdStorage task=8 update id={0:X} ({1}b)", id, blob.Length));
                    DWStorage.ReplyFileInfo(packet, "<>", owner, (uint)blob.Length, false, replyTask: 8);
                    data.Arguments["handled"] = true;
                    return;
                }
            }
            catch (Exception e)
            {
                Log.Debug("task=8 update parse fallthrough: " + e.Message);
            }

            DWStorage.UploadFilePublic(data, packet);
        }

        /// <summary>
        /// helpDW set_user_file: game, filename, priv, blob, owner → bdFileInfo.
        /// Also accepts knackebrot upload shape (filename, bool, blob[, owner]).
        /// </summary>
        private static void SetUserFile(MessageData data, DWMessage packet)
        {
            try
            {
                var first = packet.ByteBuffer.ReadString() ?? "";
                string filename;
                bool priv;
                byte[] blob;
                ulong owner = 0;

                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
                {
                    // helpDW: game + filename + bool + blob + owner
                    filename = packet.ByteBuffer.ReadString() ?? "";
                    priv = packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 1
                        ? packet.ByteBuffer.ReadBool()
                        : false;
                    blob = packet.ByteBuffer.ReadBlob() ?? new byte[0];
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                        owner = packet.ByteBuffer.ReadUInt64();
                    Log.Debug(string.Format("bdStorage set_user_file game={0} file={1}", first, filename));
                }
                else
                {
                    // knackebrot: filename + bool + blob [+ owner]
                    filename = first;
                    priv = packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 1
                        ? packet.ByteBuffer.ReadBool()
                        : false;
                    blob = packet.ByteBuffer.ReadBlob() ?? new byte[0];
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                        owner = packet.ByteBuffer.ReadUInt64();
                }

                if (owner == 0)
                    owner = DWRouter.GetIDForData(data);

                DWStorage.PersistUserFile(filename, owner, blob);
                DWStorage.ReplyFileInfo(packet, filename, owner, (uint)blob.Length, priv, replyTask: 10);
                data.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Error("bdStorage set_user_file: " + e);
                DWRouter.Unknown(data, packet);
            }
        }
    }
}
