using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DWServer
{
    /// <summary>
    /// bdContentStreaming service 0x32 (50).
    /// IW6 / NewDW: task 2 = listFilesByOwner, task 3 = listAllPublisherFiles (empty OK).
    /// Upload path (tasks 6 / 0x10 / 0x12) returns a file id; if a blob is present we also
    /// persist it under data/files so mpdata round-trips like knackebrot user storage.
    /// </summary>
    public static class DWContentStreaming
    {
        private static long _nextFileId = 1;

        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdContentStreaming", data);
            if (data.Get<int>("type") != 50) return;
            var packet = DWRouter.GetMessage(data);
            byte call;
            if (!packet.ByteBuffer.TryReadTask(out call))
            {
                var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                Log.Debug("non-task frame in DWContentStreaming (first=0x" + first.ToString("X2") + ") — SoftOk");
                DWRouter.SoftOk(data, packet, 1);
                return;
            }
            Log.Info("  task=" + call);
            try
            {
                switch (call)
                {
                    case 1: // getFileMetaDataByID
                        GetMetadata(data, packet);
                        break;
                    case 2: // listFilesByOwner
                        ListFilesByOwner(data, packet);
                        break;
                    case 3: // listAllPublisherFiles
                        ListPublisherFiles(data, packet);
                        break;
                    case 9: // preDownloadByFileID
                        DownloadByFileId(data, packet);
                        break;
                    case 6:   // postUploadFile
                    case 0x10: // postCopy
                        ReplyWithFileId(data, packet, call);
                        break;
                    case 0x11: // preUploadSummary
                    case 0x12: // postUploadSummary
                    case 0x13: // preDownloadSummary
                        TryPersistUploadBlob(data, packet);
                        EmptyOk(packet, call);
                        data.Arguments["handled"] = true;
                        break;
                    default:
                        // Unknown CS tasks: try persist any blob then empty-ok
                        TryPersistUploadBlob(data, packet);
                        EmptyOk(packet, call);
                        data.Arguments["handled"] = true;
                        break;
                }
                data.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Error("DWContentStreaming: " + e);
                EmptyOk(packet, call);
                data.Arguments["handled"] = true;
            }
        }

        private static void ReplyWithFileId(MessageData data, DWMessage packet, byte call)
        {
            var id = TryPersistUploadBlob(data, packet);
            if (id == 0)
                id = unchecked((ulong)System.Threading.Interlocked.Increment(ref _nextFileId));
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(call);
            reply.ByteBuffer.Write((uint)1);
            reply.ByteBuffer.Write((uint)1);
            reply.ByteBuffer.Write((ulong)id);
            reply.Send(true);
            data.Arguments["handled"] = true;
            Log.Info(string.Format("bdContentStreaming task={0} fileId={1}", call, id));
        }

        /// <summary>
        /// Best-effort: pull filename + blob from CS upload payloads and save via LocalStore.
        /// </summary>
        private static ulong TryPersistUploadBlob(MessageData data, DWMessage packet)
        {
            string filename = null;
            byte[] blob = null;
            ulong owner = 0;
            try
            {
                while (packet.ByteBuffer.RemainingBytes > 0)
                {
                    var peek = packet.ByteBuffer.PeekByte();
                    if (peek == 16)
                    {
                        var s = packet.ByteBuffer.ReadString();
                        // Prefer last non-empty string that looks like a storage name
                        if (!string.IsNullOrEmpty(s) && s.Length < 128 && s.IndexOf('/') < 0 && s.IndexOf(':') < 0)
                            filename = s;
                    }
                    else if (peek == 0x13)
                    {
                        var b = packet.ByteBuffer.ReadBlob();
                        if (b != null && b.Length > 0)
                            blob = b;
                    }
                    else if (peek == 10)
                    {
                        var u = packet.ByteBuffer.ReadUInt64();
                        if (u > 0x100000000UL) owner = u; // look like an online id
                    }
                    else if (peek == 6) packet.ByteBuffer.ReadUInt16();
                    else if (peek == 8) packet.ByteBuffer.ReadUInt32();
                    else if (peek == 1) packet.ByteBuffer.ReadBool();
                    else break;
                }
            }
            catch { }

            if (blob == null || blob.Length == 0 || string.IsNullOrEmpty(filename))
                return 0;

            if (owner == 0)
                owner = DWRouter.GetIDForData(data);
            DWStorage.PersistUserFile(filename, owner, blob);
            Log.Info(string.Format("bdContentStreaming persisted {0} ({1}b)", filename, blob.Length));
            return DWStorage.StableFileId(filename);
        }

        private sealed class StoredFile
        {
            public ulong Id;
            public ulong Owner;
            public string Name;
            public byte[] Data;
            public uint Modified;
        }

        private static List<StoredFile> UserFiles(ulong owner)
        {
            var filesDir = Path.Combine(LocalStore.Backend.Root, "files");
            var result = new List<StoredFile>();
            if (!Directory.Exists(filesDir)) return result;

            foreach (var path in Directory.GetFiles(filesDir, "*" + owner.ToString("x16") + ".bin"))
            {
                var key = Path.GetFileNameWithoutExtension(path);
                var split = key.LastIndexOf('_');
                if (split <= 0) continue;
                var name = key.Substring(0, split);
                var bytes = LocalStore.GetFile(key);
                if (bytes == null) continue;
                var file = new StoredFile
                {
                    Id = DWStorage.StableFileId(name),
                    Owner = owner,
                    Name = name,
                    Data = bytes,
                    Modified = (uint)new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds()
                };
                PublishFile(file);
                result.Add(file);
            }
            return result;
        }

        private static void GetMetadata(MessageData data, DWMessage packet)
        {
            var count = packet.ByteBuffer.ReadUInt32();
            var ids = new List<ulong>();
            for (uint i = 0; i < count && packet.ByteBuffer.RemainingBytes >= 9; i++)
                ids.Add(packet.ByteBuffer.ReadUInt64());

            var files = UserFiles(DWRouter.GetIDForData(data));
            SendMetadata(data, packet, 1, files.Where(file => ids.Contains(file.Id)).ToList());
        }

        private static void ListFilesByOwner(MessageData data, DWMessage packet)
        {
            var owner = DWRouter.GetIDForData(data);
            ushort max = 50;
            ushort offset = 0;
            try
            {
                while (packet.ByteBuffer.RemainingBytes > 0)
                {
                    switch (packet.ByteBuffer.PeekByte())
                    {
                        case 10:
                            owner = packet.ByteBuffer.ReadUInt64();
                            break;
                        case 6:
                            if (max == 50) max = packet.ByteBuffer.ReadUInt16();
                            else offset = packet.ByteBuffer.ReadUInt16();
                            break;
                        case 8:
                            packet.ByteBuffer.ReadUInt32(); // optional date filter
                            break;
                        case 16:
                            packet.ByteBuffer.ReadString(); // context/filter
                            break;
                        default:
                            packet.ByteBuffer.Read(1);
                            break;
                    }
                }
            }
            catch { }

            if (max == 0) max = 50;
            var rows = UserFiles(owner).Skip(offset).Take(max).ToList();
            SendMetadata(data, packet, 2, rows);
        }

        private static void ListPublisherFiles(MessageData data, DWMessage packet)
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data", "pub");
            if (!Directory.Exists(dir)) dir = Path.Combine(LocalStore.Backend.Root, "pub");
            var rows = new List<StoredFile>();
            if (Directory.Exists(dir))
            {
                foreach (var path in Directory.GetFiles(dir))
                {
                    var name = Path.GetFileName(path);
                    var file = new StoredFile
                    {
                        Id = DWStorage.StableFileId(name),
                        Owner = 0,
                        Name = name,
                        Data = File.ReadAllBytes(path),
                        Modified = (uint)new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds()
                    };
                    PublishFile(file);
                    rows.Add(file);
                }
            }
            SendMetadata(data, packet, 3, rows);
        }

        private static void SendMetadata(MessageData data, DWMessage packet, byte task, List<StoredFile> rows)
        {
            var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(task);
            reply.ByteBuffer.Write((uint)rows.Count);
            reply.ByteBuffer.Write((uint)rows.Count);
            foreach (var file in rows)
                WriteMetadata(reply, file, now);
            reply.Send(true);
            data.Arguments["handled"] = true;
            Log.Info(string.Format("bdContentStreaming task={0} metadata rows={1}", task, rows.Count));
        }

        private static void WriteMetadata(DWMessage reply, StoredFile file, uint created)
        {
            // bdFileMetaData::deserialize field order from the IW5 SDK.
            reply.ByteBuffer.Write(file.Id);
            reply.ByteBuffer.Write(created);
            reply.ByteBuffer.Write(file.Modified);
            reply.ByteBuffer.Write((uint)file.Data.Length);
            reply.ByteBuffer.Write(file.Owner);
            reply.ByteBuffer.Write(""); // owner name
            reply.ByteBuffer.Write((ushort)0); // file slot
            reply.ByteBuffer.Write(file.Name);
            reply.ByteBuffer.Write(DownloadUrl(file.Id));
            reply.ByteBuffer.Write((ushort)0); // category
            reply.ByteBuffer.WriteBlob(Array.Empty<byte>()); // metadata
            reply.ByteBuffer.Write((uint)0); // summary size
            reply.ByteBuffer.WriteDataType(0x0A); // empty bdTag array
            reply.ByteBuffer.Write((uint)0);
        }

        private static void DownloadByFileId(MessageData data, DWMessage packet)
        {
            var id = packet.ByteBuffer.ReadUInt64();
            // IW5 bdFileID requests carry a second 32-bit component after the
            // leading 64-bit value. Try both representations to accept the
            // SDK's packed and split forms.
            var candidates = new HashSet<ulong> { id };
            if (packet.ByteBuffer.RemainingBytes >= 5)
            {
                var low = packet.ByteBuffer.ReadUInt32();
                candidates.Add((id << 32) | low);
                candidates.Add(((id & 0xFFFFFFFFUL) << 32) | low);
            }

            var owner = DWRouter.GetIDForData(data);
            var file = UserFiles(owner).Concat(PublisherFiles()).FirstOrDefault(item => candidates.Contains(item.Id));
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)9);
            reply.ByteBuffer.Write((uint)(file == null ? 0 : 1));
            reply.ByteBuffer.Write((uint)(file == null ? 0 : 1));
            if (file != null)
            {
                PublishFile(file);
                reply.ByteBuffer.Write((uint)file.Data.Length);
                WriteMetadata(reply, file, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            reply.Send(true);
            data.Arguments["handled"] = true;
            Log.Info(string.Format("bdContentStreaming download id={0:X} found={1}", id, file != null));
        }

        private static List<StoredFile> PublisherFiles()
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "data", "pub");
            if (!Directory.Exists(dir)) dir = Path.Combine(LocalStore.Backend.Root, "pub");
            var rows = new List<StoredFile>();
            if (!Directory.Exists(dir)) return rows;
            foreach (var path in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(path);
                var file = new StoredFile
                {
                    Id = DWStorage.StableFileId(name),
                    Owner = 0,
                    Name = name,
                    Data = File.ReadAllBytes(path),
                    Modified = (uint)new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds()
                };
                PublishFile(file);
                rows.Add(file);
            }
            return rows;
        }

        private static string DownloadUrl(ulong id)
        {
            var host = Environment.GetEnvironmentVariable("DW_PUBLIC_HOST");
            if (string.IsNullOrWhiteSpace(host)) host = "127.0.0.1";
            return string.Format("http://{0}/fileshare/{1:x16}.bin", host.TrimEnd('/'), id);
        }

        private static void PublishFile(StoredFile file)
        {
            var path = Path.Combine(LocalStore.Backend.FileshareDir, file.Id.ToString("x16") + ".bin");
            if (!File.Exists(path) || new FileInfo(path).Length != file.Data.Length)
                File.WriteAllBytes(path, file.Data);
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
