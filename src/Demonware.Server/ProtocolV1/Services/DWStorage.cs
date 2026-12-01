using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace DWServer
{
    public class DWStorage
    {
        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdStorage", data);
            var type = data.Get<int>("type");
            // 10 = bdStorage, 58 = bdPooledStorage (same wire family; SoftOk if not 10)
            if (type != 10)
            {
                if (type == 58)
                {
                    Log.Debug("bdPooledStorage type=58 — SoftOk");
                    DWRouter.SoftOk(data, DWRouter.GetMessage(data), 1);
                }
                return;
            }

            try
            {
                var packet = DWRouter.GetMessage(data);
                byte call;
            if (!packet.ByteBuffer.TryReadTask(out call))
            {
                var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                Log.Debug("non-task frame in DWStorage (first=0x" + first.ToString("X2") + ") — SoftOk");
                DWRouter.SoftOk(data, packet, 1);
                return;
            }

                
            Log.Info("  task=" + call);
            switch (call)
                {
                    case 1:
                        // src get (ctx,name,owner) OR helpDW upload (name,bool,blob)
                        HandleTask1(data, packet);
                        break;
                    case 2:
                        SrcUploadFile(data, packet);
                        break;
                    case 3:
                        // helpDW get (name,owner) OR src remove (ctx,name,owner)
                        HandleTask3(data, packet);
                        break;
                    case 4:
                        SrcListFiles(data, packet);
                        break;
                    case 5:
                    case 6:
                    case 8:
                    case 10:
                    case 11:
                    case 12:
                        // DWServer: StorageEx for 5/6/8/10/11/12
                        if (!DWStorageEx.TryHandle(data, packet, call))
                        {
                            if (call == 11) RemoveFile(data, packet);
                            else if (call == 12) GetFile(data, packet);
                            else
                            {
                                Log.Debug("unhandled extended storage call " + call);
                                DWRouter.Unknown(data, packet);
                            }
                        }
                        break;
                    case 7:
                        GetPublisherFile(data, packet);
                        break;
                    case 13:
                        ListFilesByOwner(data, packet);
                        break;
                    default:
                        Log.Debug("unknown packet " + call + " in bdStorage");
                        DWRouter.Unknown(data, packet);
                        break;
                }
            }
            catch (Exception e)
            {
                Log.Error(e.ToString());
            }
        }

        public static void UploadFilePublic(MessageData mdata, DWMessage packet)
        {
            UploadFile(mdata, packet);
        }

        public static void GetFilePublic(MessageData mdata, DWMessage packet)
        {
            GetFile(mdata, packet);
        }

        public static void DeleteFileKey(string path)
        {
            LocalStore.DeleteFile(path);
        }

        /// <summary>Parse context?/filename + optional owner by peeking datatype tags.</summary>
        private static void ReadNameAndOwner(DWByteBuffer buf, out string context, out string filename, out ulong owner)
        {
            context = "";
            filename = "";
            owner = 0;

            filename = buf.ReadString() ?? "";
            if (buf.RemainingBytes > 0 && buf.PeekByte() == 16)
            {
                // First string was context; next is filename
                context = filename;
                filename = buf.ReadString() ?? "";
            }
            if (buf.RemainingBytes > 0 && buf.PeekByte() == 10)
            {
                owner = buf.ReadUInt64();
            }
        }

        private static void HandleTask1(MessageData data, DWMessage packet)
        {
            // After first string: datatype 1=bool => helpDW upload; 16=string => src get
            var first = packet.ByteBuffer.ReadString() ?? "";
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 1)
            {
                // Reconstruct UploadFile path: already consumed filename
                var priv = packet.ByteBuffer.ReadBool();
                var blob = packet.ByteBuffer.ReadBlob();
                ulong user = 0;
                try
                {
                    if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                        user = packet.ByteBuffer.ReadUInt64();
                }
                catch { }
                if (user == 0) user = DWRouter.GetIDForData(data);
                PersistUserFile(first, user, blob ?? new byte[0]);
                ReplyFileInfo(packet, first, user, (uint)(blob == null ? 0 : blob.Length), priv, replyTask: 1);
                data.Arguments["handled"] = true;
                return;
            }

            // src / IW6-style get: may have more strings + owner
            string context = first;
            string filename = first;
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
            {
                filename = packet.ByteBuffer.ReadString() ?? "";
            }
            else
            {
                context = "";
            }
            ulong owner = 0;
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                owner = packet.ByteBuffer.ReadUInt64();
            ReplyGetFile(data, packet, context, filename, owner, replyTask: 1);
        }

        private static void HandleTask3(MessageData data, DWMessage packet)
        {
            // After first string: datatype 16 => src remove; datatype 10 => helpDW get
            var first = packet.ByteBuffer.ReadString() ?? "";
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
            {
                var filename = packet.ByteBuffer.ReadString() ?? "";
                ulong owner = 0;
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                    owner = packet.ByteBuffer.ReadUInt64();
                if (owner == 0) owner = DWRouter.GetIDForData(data);
                LocalStore.DeleteFile(filename + "_" + owner.ToString("x16"));
                Log.Info(string.Format("bdStorage remove ctx={0} file={1}", first, filename));

                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)3);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((uint)0);
                reply.Send(true);
                data.Arguments["handled"] = true;
                return;
            }

            // helpDW get_v1: filename + owner
            ulong user = 0;
            if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                user = packet.ByteBuffer.ReadUInt64();
            ReplyGetFile(data, packet, "", first, user, replyTask: 7);
        }

        private static void UploadFile(MessageData mdata, DWMessage packet)
        {
            var filename = packet.ByteBuffer.ReadString();
            var priv = packet.ByteBuffer.ReadBool();
            var data = packet.ByteBuffer.ReadBlob() ?? new byte[0];
            var user = (ulong)0;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                    user = packet.ByteBuffer.ReadUInt64();
            }
            catch { }

            if (user == 0)
                user = DWRouter.GetIDForData(mdata);

            var path = filename + "_" + user.ToString("x16");
            Log.Info(string.Format("bdStorage upload {0} ({1}b) -> {2}", filename, data.Length, path));
            LocalStore.SaveFile(path, (int)user, data);
            // Also bare filename (helpDW players2/user/{name} style) for single-player lookups
            LocalStore.SaveFile(filename, (int)user, data);

            ReplyFileInfo(packet, filename, user, (uint)data.Length, priv, replyTask: 1);
            mdata.Arguments["handled"] = true;
        }

        private static void GetFile(MessageData mdata, DWMessage packet)
        {
            string context, filename;
            ulong user;
            try
            {
                ReadNameAndOwner(packet.ByteBuffer, out context, out filename, out user);
                // IW6 get_user_file may append platform string — ignore
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
                    packet.ByteBuffer.ReadString();
            }
            catch (Exception e)
            {
                Log.Debug("bdStorage getFile parse: " + e.Message);
                ReplyMissing(packet);
                mdata.Arguments["handled"] = true;
                return;
            }
            ReplyGetFile(mdata, packet, context, filename, user, replyTask: 12);
        }

        private static void ReplyGetFile(MessageData mdata, DWMessage packet, string context, string filename, ulong user, byte replyTask)
        {
            if (user == 0)
                user = DWRouter.GetIDForData(mdata);

            var path = filename + "_" + user.ToString("x16");
            Log.Debug(string.Format("bdStorage getFile ctx={0} path={1}", context, path));

            // knackebrot key, then bare name (helpDW), then path-as-filename if client already suffix'd
            var data = LocalStore.GetFile(path)
                ?? LocalStore.GetFile(filename)
                ?? (filename.IndexOf('_') >= 0 ? LocalStore.GetFile(filename) : null);

            if (data != null)
            {
                // IW6 bdFileData / knackebrot / helpDW: success body is blob ONLY
                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write(replyTask);
                reply.ByteBuffer.Write((uint)1);
                reply.ByteBuffer.Write((uint)1);
                reply.ByteBuffer.WriteBlob(data);
                reply.Send(true);
                Log.Info(string.Format("bdStorage getFile ok {0} ({1}b)", path, data.Length));
            }
            else
            {
                Log.Info(string.Format("bdStorage getFile miss {0} (BD_NO_FILE) root={1}", path, LocalStore.Backend.Root));
                ReplyMissing(packet);
            }
            mdata.Arguments["handled"] = true;
        }

        /// <summary>helpDW bdFileInfo reply used after set/upload.</summary>
        internal static void ReplyFileInfo(DWMessage packet, string filename, ulong owner, uint size, bool priv, byte replyTask)
        {
            var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var fileId = StableFileId(filename);
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(replyTask);
            reply.ByteBuffer.Write((uint)1);
            reply.ByteBuffer.Write((uint)1);
            // bdFileInfo: size, fileId, create, modified, priv, owner, name
            reply.ByteBuffer.Write(size);
            reply.ByteBuffer.Write(fileId);
            reply.ByteBuffer.Write(now);
            reply.ByteBuffer.Write(now);
            reply.ByteBuffer.Write(priv);
            reply.ByteBuffer.Write(owner);
            reply.ByteBuffer.Write(filename ?? "");
            reply.Send(true);
        }

        internal static ulong StableFileId(string filename)
        {
            // helpDW uses first 8 bytes of SHA1(filename) as file id
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(filename ?? ""));
                return BitConverter.ToUInt64(hash, 0);
            }
        }

        /// <summary>Persist user blob under knackebrot + bare-name keys.</summary>
        internal static void PersistUserFile(string filename, ulong owner, byte[] data)
        {
            data = data ?? new byte[0];
            if (owner == 0) owner = 1;
            var path = filename + "_" + owner.ToString("x16");
            LocalStore.SaveFile(path, (int)owner, data);
            LocalStore.SaveFile(filename, (int)owner, data);
            Log.Info(string.Format("bdStorage saved {0} ({1}b) under {2}", filename, data.Length, LocalStore.Backend.Root));
        }

        private static void ReplyMissing(DWMessage packet)
        {
            Log.Info("bdStorage BD_NO_FILE reply");
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0x3E8);
            reply.Send(true);
        }

        private static void RemoveFile(MessageData mdata, DWMessage packet)
        {
            // IW6 bdStorage::removeFile - context?, fileName, ownerUID
            try
            {
                string context, filename;
                ulong user;
                ReadNameAndOwner(packet.ByteBuffer, out context, out filename, out user);
                if (user == 0) user = DWRouter.GetIDForData(mdata);
                LocalStore.DeleteFile(filename + "_" + user.ToString("x16"));
                Log.Info(string.Format("bdStorage remove ctx={0} file={1}", context, filename));

                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)11);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((uint)0);
                reply.Send(true);
                mdata.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Debug("bdStorage remove soft-fail: " + e.Message);
                try
                {
                    var reply = packet.MakeReply(1, false);
                    reply.ByteBuffer.Write(0x8000000000000001UL);
                    reply.ByteBuffer.Write((uint)0);
                    reply.ByteBuffer.Write((byte)11);
                    reply.ByteBuffer.Write((uint)0);
                    reply.ByteBuffer.Write((uint)0);
                    reply.Send(true);
                }
                catch { }
                mdata.Arguments["handled"] = true;
            }
        }

        private static void ListFilesByOwner(MessageData mdata, DWMessage packet)
        {
            string context = "";
            try { context = packet.ByteBuffer.ReadString() ?? ""; } catch { }
            ulong owner = 0;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                    owner = packet.ByteBuffer.ReadUInt64();
            }
            catch { }
            uint startDate = 0;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 8)
                    startDate = packet.ByteBuffer.ReadUInt32();
            }
            catch { }
            ushort maxResults = 50;
            ushort offset = 0;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                    maxResults = packet.ByteBuffer.ReadUInt16();
            }
            catch { }
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                    offset = packet.ByteBuffer.ReadUInt16();
            }
            catch { }
            string filter = null;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 16)
                    filter = packet.ByteBuffer.ReadString();
            }
            catch { }
            if (maxResults == 0) maxResults = 50;
            if (owner == 0) owner = DWRouter.GetIDForData(mdata);

            var filesDir = Path.Combine(LocalStore.Backend.Root, "files");
            var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = new System.Collections.Generic.List<(string name, uint size)>();
            if (Directory.Exists(filesDir))
            {
                var all = Directory.GetFiles(filesDir, "*" + owner.ToString("x16") + ".bin");
                foreach (var f in all.Skip(offset).Take(maxResults))
                {
                    var bn = Path.GetFileNameWithoutExtension(f);
                    var idx = bn.LastIndexOf('_');
                    var name = idx > 0 ? bn.Substring(0, idx) : bn;
                    if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    uint size = 0;
                    try
                    {
                        var payload = LocalStore.GetFile(bn);
                        size = (uint)(payload == null ? 0 : payload.Length);
                    }
                    catch { }
                    rows.Add((name, size));
                }
            }

            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)13);
            reply.ByteBuffer.Write((uint)rows.Count);
            reply.ByteBuffer.Write((uint)rows.Count);
            // IW6 bdContextUserStorageFileInfo: size, create, modified, priv, owner, name
            foreach (var row in rows)
            {
                reply.ByteBuffer.Write(row.size);
                reply.ByteBuffer.Write(startDate != 0 ? startDate : now);
                reply.ByteBuffer.Write(now);
                reply.ByteBuffer.Write(false);
                reply.ByteBuffer.Write(owner);
                reply.ByteBuffer.Write(row.name);
            }
            reply.Send(true);
            mdata.Arguments["handled"] = true;
            Log.Info(string.Format("bdStorage listByOwner ctx={0} owner={1:X} count={2}", context, owner, rows.Count));
        }

        private static void SrcUploadFile(MessageData mdata, DWMessage packet)
        {
            string context = "";
            try { context = packet.ByteBuffer.ReadString() ?? ""; } catch { }
            var filename = packet.ByteBuffer.ReadString();
            var blob = packet.ByteBuffer.ReadBlob();
            var user = DWRouter.GetIDForData(mdata);
            if (user == 0) user = 1;
            PersistUserFile(filename, user, blob ?? new byte[0]);
            Log.Info(string.Format("bdStorage src upload ctx={0} file={1} bytes={2}", context, filename, blob == null ? 0 : blob.Length));

            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)2);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
            mdata.Arguments["handled"] = true;
        }

        private static void SrcListFiles(MessageData mdata, DWMessage packet)
        {
            string context = "";
            try { context = packet.ByteBuffer.ReadString() ?? ""; } catch { }
            ulong owner = 0;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 10)
                    owner = packet.ByteBuffer.ReadUInt64();
            }
            catch { }
            ushort maxResults = 50;
            try
            {
                if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 6)
                    maxResults = packet.ByteBuffer.ReadUInt16();
                else if (packet.ByteBuffer.RemainingBytes > 0 && packet.ByteBuffer.PeekByte() == 8)
                    maxResults = (ushort)packet.ByteBuffer.ReadUInt32();
            }
            catch { }
            if (maxResults == 0) maxResults = 50;

            var filesDir = Path.Combine(LocalStore.Backend.Root, "files");
            var names = new List<string>();
            if (Directory.Exists(filesDir))
            {
                foreach (var f in Directory.GetFiles(filesDir, "*" + owner.ToString("x16") + ".bin"))
                {
                    var bn = Path.GetFileNameWithoutExtension(f);
                    var idx = bn.LastIndexOf('_');
                    names.Add(idx > 0 ? bn.Substring(0, idx) : bn);
                    if (names.Count >= maxResults) break;
                }
            }

            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)4);
            reply.ByteBuffer.Write((uint)names.Count);
            reply.ByteBuffer.Write((uint)names.Count);
            foreach (var n in names)
            {
                reply.ByteBuffer.Write(n);
                reply.ByteBuffer.Write((ulong)0);
                reply.ByteBuffer.Write(owner);
                reply.ByteBuffer.Write((uint)0);
            }
            reply.Send(true);
            mdata.Arguments["handled"] = true;
            Log.Info(string.Format("bdStorage src list ctx={0} owner={1:X} count={2}", context, owner, names.Count));
        }

        private static Dictionary<string, byte[]> _defaultFiles = new Dictionary<string, byte[]>();

        private static IEnumerable<string> PublisherNameCandidates(string filename)
        {
            if (string.IsNullOrEmpty(filename)) yield break;
            yield return filename;
            // IW6 asks motd-sp-english.txt; on-disk often motd_sp_english.txt
            if (filename.IndexOf('-') >= 0)
                yield return filename.Replace('-', '_');
            if (filename.IndexOf('_') >= 0)
                yield return filename.Replace('_', '-');
        }

        private static string PublisherDir()
        {
            var baseDir = AppContext.BaseDirectory;
            var a = Path.Combine(baseDir, "data", "pub");
            if (Directory.Exists(a)) return a;
            var b = Path.Combine("data", "pub");
            if (Directory.Exists(b)) return Path.GetFullPath(b);
            return a;
        }

        private static byte[] ReadAllBytesShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var data = new byte[fs.Length];
                var offset = 0;
                while (offset < data.Length)
                {
                    var n = fs.Read(data, offset, data.Length - offset);
                    if (n <= 0) break;
                    offset += n;
                }
                if (offset != data.Length)
                    Array.Resize(ref data, offset);
                return data;
            }
        }

        private static bool TryValidatePlaylistAggr(byte[] data, out string detail)
        {
            detail = "";
            if (data == null || data.Length < 10)
            {
                detail = "too small";
                return false;
            }
            var ver = BitConverter.ToUInt16(data, 0);
            var off = BitConverter.ToUInt16(data, 2);
            var len = BitConverter.ToUInt16(data, 4);
            if (ver != 1)
            {
                detail = "version=" + ver;
                return false;
            }
            if (off < 8 || (long)off + len > data.Length)
            {
                detail = string.Format("bad off/len {0}+{1} vs {2}", off, len, data.Length);
                return false;
            }
            if (data[off] != 0x78)
            {
                detail = string.Format("no zlib at {0} (0x{1:X2})", off, data[off]);
                return false;
            }
            detail = string.Format("ver=1 off={0} zlib={1}b file={2}b", off, len, data.Length);
            return true;
        }

        private static byte[] LoadPublisherBytes(string filename)
        {
            lock (_defaultFiles)
            {
                if (_defaultFiles.ContainsKey(filename))
                {
                    var cached = _defaultFiles[filename];
                    Log.Debug(string.Format("publisher cache hit {0} ({1}b)", filename, cached == null ? 0 : cached.Length));
                    return cached;
                }
            }

            var dir = PublisherDir();
            byte[] data = null;
            string used = null;

            foreach (var name in PublisherNameCandidates(filename))
            {
                var path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                data = ReadAllBytesShared(path);
                used = path;
                break;
            }

            // Playlists: if primary file is bad, fall back to helpDW / knackebrot copies
            var isPlaylist = !string.IsNullOrEmpty(filename)
                && filename.IndexOf("playlist", StringComparison.OrdinalIgnoreCase) >= 0
                && filename.EndsWith(".aggr", StringComparison.OrdinalIgnoreCase);
            if (isPlaylist)
            {
                string detail = null;
                if (data == null || !TryValidatePlaylistAggr(data, out detail))
                {
                    Log.Info(string.Format("playlist {0} invalid ({1}) — trying fallbacks", filename, detail ?? "missing"));
                    foreach (var alt in new[] { "playlists_helpdw.aggr", "playlists.aggr" })
                    {
                        var path = Path.Combine(dir, alt);
                        if (!File.Exists(path)) continue;
                        var fb = ReadAllBytesShared(path);
                        string fbDetail;
                        if (TryValidatePlaylistAggr(fb, out fbDetail))
                        {
                            data = fb;
                            used = path;
                            Log.Info(string.Format("playlist fallback {0} via {1} ({2})", filename, alt, fbDetail));
                            break;
                        }
                    }
                }
                else
                {
                    Log.Info(string.Format("playlist ok {0}: {1}", filename, detail));
                }
            }

            if (data != null)
            {
                lock (_defaultFiles) { _defaultFiles[filename] = data; }
                Log.Info(string.Format("publisher loaded {0} via {1} ({2}b) from {3}", filename, Path.GetFileName(used), data.Length, used));
                return data;
            }

            // Minimal stub so the client does not hang on missing pub files
            var stub = Encoding.ASCII.GetBytes("// empty " + filename + "\n");
            lock (_defaultFiles) { _defaultFiles[filename] = stub; }
            Log.Debug("publisher missing " + filename + " - sending stub (dir=" + dir + ")");
            return stub;
        }

        private static void GetPublisherFile(MessageData mdata, DWMessage packet)
        {
            string filename = "";
            try { filename = packet.ByteBuffer.ReadString() ?? ""; } catch { }

            Log.Debug("Trying to send " + filename + "...");
            try
            {
                var data = LoadPublisherBytes(filename);
                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((byte)7);
                reply.ByteBuffer.Write((uint)1);
                reply.ByteBuffer.Write((uint)1);
                reply.ByteBuffer.WriteBlob(data);
                reply.Send(true);
                Log.Info(string.Format("publisher sent {0} ({1}b)", filename, data == null ? 0 : data.Length));
                mdata.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Error("GetPublisherFile failed: " + e);
                ReplyMissing(packet);
                mdata.Arguments["handled"] = true;
            }
        }

        public static void FlushPublisherFiles()
        {
            lock (_defaultFiles)
            {
                _defaultFiles.Clear();
            }
        }
    }
}