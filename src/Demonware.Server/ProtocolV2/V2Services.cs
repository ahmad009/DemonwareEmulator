using System.Text;
using System.Text.RegularExpressions;
using Demonware.Core;
using Demonware.Core.Net;
using Demonware.Core.Store;

namespace Demonware.Server.ProtocolV2;

/// <summary>
/// Union of NewDW + NewDW2 + NewDW3 + NewDW4 lobby services (AES path).
/// Real handlers where upstream has logic; otherwise Empty-OK (same as NewDW stubs).
/// </summary>
public static class V2Services
{
    private static long _tid = unchecked((long)0x8000000000000000L);
    public static ulong NextTransactionId() => unchecked((ulong)Interlocked.Increment(ref _tid));

    // Service name map for logging (NewDW* union)
    private static readonly Dictionary<byte, string> Names = new()
    {
        [3] = "bdTeams", [4] = "bdStats", [8] = "bdProfiles", [10] = "bdStorage",
        [12] = "bdTitleUtilities", [15] = "bdKeyArchive/ObjectStore", [18] = "bdBandwidthTest",
        [19] = "bdStats2", [21] = "bdMatchMaking", [23] = "bdCounter", [27] = "bdDML",
        [28] = "bdGroup", [29] = "bdCMail", [36] = "bdFacebook", [38] = "bdAnticheat",
        [50] = "bdContentStreaming", [52] = "bdTags", [58] = "bdPooledStorage",
        [63] = "bdUNK63", [65] = "bdUserGroups", [67] = "bdEventLog", [68] = "bdRichPresence",
        [80] = "bdMarketplace", [81] = "bdLeague", [82] = "bdLeague2", [91] = "bdStats3",
        [95] = "bdPublisherVariables", [96] = "bdDDL", [103] = "bdPresence",
        [104] = "bdMarketingComms", [125] = "bdUNK125", [138] = "bdMatchMaking",
        [139] = "bdReward", [145] = "bdAsyncMatchMaking", [193] = "bdObjectStore",
        [195] = "bdLootGeneration"
    };

    public static void Dispatch(TcpConnection conn, V2Session session, FileStore store, byte serviceId, byte[] serviceData)
    {
        if (serviceData.Length < 1) { session.SendEmptyOk(conn, 0); return; }

        // s1-mod byte_buffer::read_byte ? type marker 0x03 then task id
        int off;
        byte taskId;
        if (serviceData.Length >= 2 && serviceData[0] == 0x03)
        {
            taskId = serviceData[1];
            off = 2;
        }
        else
        {
            taskId = serviceData[0];
            off = 1;
        }
        var payload = serviceData.AsSpan(off).ToArray();
        var name = Names.TryGetValue(serviceId, out var n) ? n : $"svc{serviceId}";
        Log.Debug("V2", $"{name} task={taskId} ({payload.Length}b)");
        session.Dashboard?.RecordGameTask(conn.Id, "V2", name, taskId);

        try
        {
            switch (serviceId)
            {
                case 18:
                    // s1-mod does not register bdBandwidth; stock still calls it.
                    // IW6 helpDW blob is wrong for S1 ? Empty-OK like other stubs.
                    V2Services.ReplyOk(conn, session, taskId);
                    return;

                case 27:
                    if (taskId is 2 or 3) { SendDml(conn, session, taskId); return; }
                    break;

                case 12:
                    if (taskId == 6) { SendTime(conn, session, taskId); return; }
                    if (taskId == 1)
                    {
                        ReplyOk(conn, session, taskId, 1, w => WriteU32(w, 0));
                        return;
                    }
                    break;

                case 10:
                case 58:
                    if (V2Storage.Handle(conn, session, store, taskId, payload)) return;
                    break;

                case 80:
                    if (V2Marketplace.Handle(conn, session, taskId, payload)) return;
                    break;

                case 15:
                    if (V2KeyArchive.Handle(conn, session, store, taskId, payload)) return;
                    break;

                case 21:
                case 138:
                case 145:
                    if (V2MatchMaking.Handle(conn, session, taskId, payload)) return;
                    break;

                case 8:
                    if (V2Profiles.Handle(conn, session, store, taskId, payload)) return;
                    break;

                case 67:
                    if (V2EventLog.Handle(conn, session, store, taskId, payload)) return;
                    break;

                // Registered Empty-OK services (parity with NewDW* register lists)
                case 3: case 4: case 19: case 23: case 28: case 29:
                case 36: case 38: case 50: case 52: case 63: case 65: case 68:
                case 81: case 82: case 91: case 95: case 96:
                case 103: case 104: case 125: case 139: case 193: case 195:
                    break;

                default:
                    Log.Debug("V2", $"unregistered service {serviceId}");
                    break;
            }
        }
        catch (Exception ex) { Log.Error("V2", $"{name}: {ex.Message}"); }

        session.SendEmptyOk(conn, taskId);
    }

    /// <summary>s1-mod service_reply::send ? typed Demonware fields.</summary>
    internal static void ReplyOk(TcpConnection conn, V2Session session, byte taskId, int resultCount = 0, Action<BinaryWriter>? writeResults = null)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteU64(bw, NextTransactionId());
        WriteU32(bw, 0);          // error
        WriteByte(bw, taskId);
        WriteU32(bw, (uint)resultCount);
        if (resultCount > 0)
        {
            WriteU32(bw, (uint)resultCount);
            writeResults?.Invoke(bw);
        }
        session.SendServiceReply(conn, ms.ToArray());
    }

    internal static void ReplyError(TcpConnection conn, V2Session session, byte taskId, uint error)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        var tid = NextTransactionId();
        WriteU64(bw, tid);
        WriteU32(bw, error);
        WriteByte(bw, taskId);
        WriteU64(bw, tid); // s1-mod error path echoes transaction id
        session.SendServiceReply(conn, ms.ToArray());
    }

    private static void SendDml(TcpConnection conn, V2Session session, byte taskId)
    {
        ReplyOk(conn, session, taskId, 1, bw =>
        {
            WriteString(bw, "US");
            WriteString(bw, "United States of America");
            WriteString(bw, "New York");
            WriteString(bw, "New York");
            WriteFloat(bw, 0f);
            WriteFloat(bw, 0f);
            WriteU32(bw, 0x2119);
            WriteString(bw, "+01:00");
        });
    }

    private static void SendTime(TcpConnection conn, V2Session session, byte taskId)
    {
        ReplyOk(conn, session, taskId, 1, bw =>
            WriteU32(bw, (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
    }

    // Demonware byte_buffer typed writers (use_data_types = true)
    internal static void WriteByte(BinaryWriter bw, byte v) { bw.Write((byte)3); bw.Write(v); }
    internal static void WriteBool(BinaryWriter bw, bool v) { bw.Write((byte)1); bw.Write(v ? (byte)1 : (byte)0); }
    internal static void WriteU32(BinaryWriter bw, uint v) { bw.Write((byte)8); bw.Write(v); }
    internal static void WriteU64(BinaryWriter bw, ulong v) { bw.Write((byte)10); bw.Write(v); }
    internal static void WriteFloat(BinaryWriter bw, float v) { bw.Write((byte)13); bw.Write(v); }

    internal static void WriteString(BinaryWriter bw, string s)
    {
        bw.Write((byte)16);
        bw.Write(Encoding.ASCII.GetBytes(s ?? ""));
        bw.Write((byte)0);
    }

    /// <summary>V1 alias ? prefer WriteString.</summary>
    internal static void WriteZ(BinaryWriter bw, string s) => WriteString(bw, s);

    internal static void WriteBlob(BinaryWriter bw, byte[] data)
    {
        data ??= [];
        bw.Write((byte)0x13);
        WriteU32(bw, (uint)data.Length);
        bw.Write(data);
    }

    internal static List<string> ExtractStrings(byte[] payload)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        foreach (var b in payload)
        {
            if (b is >= 32 and < 127) sb.Append((char)b);
            else if (sb.Length > 0) { parts.Add(sb.ToString()); sb.Clear(); }
        }
        if (sb.Length > 0) parts.Add(sb.ToString());
        return parts;
    }
}

/// <summary>NewDW bdStorage (10) / NewDW2 bdPooledStorage (58).</summary>
public static class V2Storage
{
    private const uint BdNoFile = 0x3E8;

    public static bool Handle(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        // S1x bdStorage: 6 list pub, 7 get pub, 10 set user, 12 get user, 13 unk
        // task=3 is NOT get-file on S1 (was mis-mapped) ? fall through to Empty-OK
        return taskId switch
        {
            6 or 20 => ListPublisher(conn, session, store, taskId, payload),
            // Stock S1 uses task=3 for get_publisher_file; s1-mod uses 7
            3 or 7 or 21 => GetPublisher(conn, session, store, taskId, payload),
            10 or 18 or 24 => Upload(conn, session, store, taskId, payload),
            16 => GetFiles(conn, session, store, taskId, payload),
            12 => GetFile(conn, session, store, taskId, payload),
            13 => ReplyEmpty(conn, session, taskId),
            _ => LogUnhandled(taskId, payload)
        };
    }

    private static bool ReplyEmpty(TcpConnection conn, V2Session session, byte taskId)
    {
        V2Services.ReplyOk(conn, session, taskId);
        return true;
    }

    private static bool LogUnhandled(byte taskId, byte[] payload)
    {
        var hex = Convert.ToHexString(payload.AsSpan(0, Math.Min(48, payload.Length)));
        var strs = string.Join(",", V2Services.ExtractStrings(payload));
        Log.Debug("V2", $"bdStorage task={taskId} unhandled hex={hex} strs=[{strs}]");
        return false; // Dispatch ? SendEmptyOk
    }

    private static bool ListPublisher(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        // s1-mod: read_uint32 date, uint16 num, uint16 offset, string filename
        // then return 0?1 bdFileInfo for that name (regex match against publisher set)
        var filter = "";
        try
        {
            using var ms = new MemoryStream(payload);
            using var br = new BinaryReader(ms);
            if (ReadTypedU32(br, out _)) { /* date */ }
            if (ReadTypedU16(br, out _)) { /* num_results */ }
            if (ReadTypedU16(br, out _)) { /* offset */ }
            filter = ReadTypedString(br) ?? "";
        }
        catch { /* fall through */ }

        if (string.IsNullOrEmpty(filter))
            filter = V2Services.ExtractStrings(payload).LastOrDefault() ?? "";

        var path = ResolvePublisherPath(store.PubDir, filter);
        // Also try regex-style: filter is a Demonware pattern / exact name
        if (path is null && Directory.Exists(store.PubDir) && !string.IsNullOrEmpty(filter))
        {
            try
            {
                var rx = new Regex("^" + filter + "$", RegexOptions.IgnoreCase);
                path = Directory.GetFiles(store.PubDir)
                    .FirstOrDefault(f => rx.IsMatch(Path.GetFileName(f)));
            }
            catch { /* ignore bad regex */ }
        }

        if (path is null)
        {
            Log.Debug("V2", $"publisher list miss: '{filter}'");
            V2Services.ReplyOk(conn, session, taskId); // empty ? s1-mod does this
            return true;
        }

        var name = Path.GetFileName(path);
        var data = File.ReadAllBytes(path);
        var fileId = FileIdFromName(name);
        Log.Ok("V2", $"publisher list '{filter}' -> {name} ({data.Length}b)");
        V2Services.ReplyOk(conn, session, taskId, 1, bw =>
        {
            V2Services.WriteU32(bw, (uint)data.Length);
            V2Services.WriteU64(bw, fileId);
            V2Services.WriteU32(bw, 0);
            V2Services.WriteU32(bw, 0);
            V2Services.WriteBool(bw, false);
            V2Services.WriteU64(bw, 0);
            V2Services.WriteString(bw, name);
        });
        return true;
    }

    private static ulong FileIdFromName(string name)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(name));
        return BitConverter.ToUInt64(hash, 0);
    }

    private static bool ReadTypedU32(BinaryReader br, out uint v)
    {
        v = 0;
        if (br.BaseStream.Position >= br.BaseStream.Length) return false;
        if (br.ReadByte() != 8) { br.BaseStream.Position--; return false; }
        v = br.ReadUInt32();
        return true;
    }

    private static bool ReadTypedU16(BinaryReader br, out ushort v)
    {
        v = 0;
        if (br.BaseStream.Position >= br.BaseStream.Length) return false;
        if (br.ReadByte() != 6) { br.BaseStream.Position--; return false; }
        v = br.ReadUInt16();
        return true;
    }

    private static string? ReadTypedString(BinaryReader br)
    {
        if (br.BaseStream.Position >= br.BaseStream.Length) return null;
        if (br.ReadByte() != 16) { br.BaseStream.Position--; return null; }
        var sb = new StringBuilder();
        while (br.BaseStream.Position < br.BaseStream.Length)
        {
            var c = br.ReadByte();
            if (c == 0) break;
            sb.Append((char)c);
        }
        return sb.ToString();
    }

    private static bool GetPublisher(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        var strings = V2Services.ExtractStrings(payload);
        // Prefer a filename-looking string (playlists_tu22.aggr etc.)
        var filename = strings.FirstOrDefault(s => s.Contains('.') && s.Length > 3)
                       ?? (strings.Count >= 2 ? strings[1] : strings.FirstOrDefault());
        if (string.IsNullOrEmpty(filename))
        {
            V2Services.ReplyError(conn, session, taskId, BdNoFile);
            return true;
        }

        filename = Path.GetFileName(filename);
        var path = ResolvePublisherPath(store.PubDir, filename);
        if (path is null)
        {
            Log.Debug("V2", $"publisher miss: {filename} (pub={store.PubDir})");
            V2Services.ReplyError(conn, session, taskId, BdNoFile);
            return true;
        }

        var data = File.ReadAllBytes(path);
        Log.Ok("V2", $"publisher {filename} ({data.Length}b)");
        // Log request shape ? entitlement is 40b vs mm.cfg 24b
        if (payload.Length != 24)
            Log.Debug("V2", $"publisher req hex={Convert.ToHexString(payload)} strs=[{string.Join(",", strings)}]");
        V2Services.ReplyOk(conn, session, taskId, 1, bw => V2Services.WriteBlob(bw, data));
        return true;
    }

    /// <summary>Exact name, then case-insensitive, then simple wildcard (playlists*.aggr).</summary>
    private static string? ResolvePublisherPath(string pubDir, string filename)
    {
        if (!Directory.Exists(pubDir)) return null;
        var exact = Path.Combine(pubDir, filename);
        if (File.Exists(exact)) return exact;

        var files = Directory.GetFiles(pubDir);
        var ci = files.FirstOrDefault(f =>
            Path.GetFileName(f).Equals(filename, StringComparison.OrdinalIgnoreCase));
        if (ci != null) return ci;

        // playlists_tu22.aggr ? playlists*.aggr style soft match on stem prefix before _tu
        var stem = filename;
        var tu = filename.IndexOf("_tu", StringComparison.OrdinalIgnoreCase);
        if (tu > 0) stem = filename[..tu];
        var ext = Path.GetExtension(filename);
        return files.FirstOrDefault(f =>
        {
            var n = Path.GetFileName(f);
            return n.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                   && n.EndsWith(ext, StringComparison.OrdinalIgnoreCase);
        });
    }

    private static bool Upload(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        // Best-effort: pull printable filenames + trailing blob-ish regions
        var strings = V2Services.ExtractStrings(payload);
        var filename = strings.Skip(1).FirstOrDefault() ?? strings.FirstOrDefault() ?? $"upload_{DateTime.UtcNow.Ticks}";
        // raw payload after last string as data
        var data = payload;
        store.SaveFile(filename, 1, data);
        Log.Ok("V2", $"user file set: {filename} ({data.Length}b)");
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        V2Services.ReplyOk(conn, session, taskId, 1, bw =>
        {
            V2Services.WriteU32(bw, (uint)data.Length);
            V2Services.WriteU64(bw, 0);
            V2Services.WriteU32(bw, now);
            V2Services.WriteU32(bw, now);
            V2Services.WriteBool(bw, false);
            V2Services.WriteU64(bw, 0);
            V2Services.WriteString(bw, filename);
        });
        return true;
    }

    private static bool GetFiles(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        var names = V2Services.ExtractStrings(payload);
        var found = new List<(string name, byte[] data)>();
        foreach (var name in names)
        {
            var bytes = store.GetFile(name);
            if (bytes != null) found.Add((name, bytes));
        }

        V2Services.ReplyOk(conn, session, taskId, found.Count, bw =>
        {
            foreach (var (_, data) in found)
                V2Services.WriteBlob(bw, data);
        });
        return true;
    }

    private static bool GetFile(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        var strs = V2Services.ExtractStrings(payload);
        // S1 get_user_file: game, filename, owner, platform
        var name = strs.Count >= 2 ? strs[1] : strs.FirstOrDefault();
        Log.Debug("V2", $"user file get: {name ?? "(null)"} strs=[{string.Join(",", strs)}]");
        if (string.IsNullOrEmpty(name))
        {
            V2Services.ReplyError(conn, session, taskId, BdNoFile);
            return true;
        }
        var bytes = store.GetFile(name);
        if (bytes == null)
        {
            Log.Debug("V2", $"user file miss: {name} (data root={store.Root})");
            V2Services.ReplyError(conn, session, taskId, BdNoFile);
            return true;
        }
        V2Services.ReplyOk(conn, session, taskId, 1, bw => V2Services.WriteBlob(bw, bytes));
        return true;
    }
}

/// <summary>NewDW bdMatchMaking 138 / BO3 21 / Async 145.</summary>
public static class V2Marketplace
{
    /// <summary>
    /// Stock S1 bdMarketplace (80). s1-mod stubs 42/49/60/130/165/193 as empty success.
    /// </summary>
    public static bool Handle(TcpConnection conn, V2Session session, byte taskId, byte[] payload)
    {
        var ctx = V2Services.ExtractStrings(payload).FirstOrDefault(s => s.Contains('_')) ?? "";
        Log.Debug("V2", $"bdMarketplace task={taskId} ctx={ctx} hex={Convert.ToHexString(payload)}");
        V2Services.ReplyOk(conn, session, taskId);
        Log.Ok("V2", $"marketplace {taskId} empty-ok");
        return true;
    }
}

/// <summary>bdKeyArchive (15) ? entitlement unlock bits. Empty-OK until real task shapes are known.</summary>
public static class V2KeyArchive
{
    public static bool Handle(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        Log.Debug("V2", $"bdKeyArchive task={taskId} hex={Convert.ToHexString(payload.AsSpan(0, Math.Min(48, payload.Length)))}");
        if (taskId is 4 or 7 or 8)
            store.SaveFile($"keyarchive_{taskId}", 1, payload);
        V2Services.ReplyOk(conn, session, taskId);
        Log.Ok("V2", $"keyArchive task={taskId} empty-ok");
        return true;
    }
}

public static class V2MatchMaking
{
    public static bool Handle(TcpConnection conn, V2Session session, byte taskId, byte[] payload)
    {
        switch (taskId)
        {
            case 1: // createSession
                V2Services.ReplyOk(conn, session, taskId, 1, bw =>
                {
                    ulong sid = (ulong)Environment.TickCount64 ^ (ulong)DateTime.UtcNow.Ticks;
                    V2Services.WriteU64(bw, sid);
                });
                return true;
            case 10: // getPerformanceValues
                V2Services.ReplyOk(conn, session, taskId, 1, bw =>
                {
                    V2Services.WriteU64(bw, 1);
                    V2Services.WriteFloat(bw, 10.0f);
                });
                return true;
            case 2: case 3: case 4: case 5: case 6: case 8: case 9:
            case 11: case 12: case 13: case 14: case 15: case 16:
                V2Services.ReplyOk(conn, session, taskId);
                return true;
            default:
                return false;
        }
    }
}

public static class V2Profiles
{
    public static bool Handle(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        switch (taskId)
        {
            case 1: // getPublicInfos ? empty list
                V2Services.ReplyOk(conn, session, taskId);
                return true;
            case 3: // setPublicInfo
            {
                store.SaveProfile(1, 0, payload);
                V2Services.ReplyOk(conn, session, taskId);
                return true;
            }
            case 2: case 4: case 5: case 6: case 7: case 8:
                V2Services.ReplyOk(conn, session, taskId);
                return true;
            default:
                return false;
        }
    }
}

public static class V2EventLog
{
    public static bool Handle(TcpConnection conn, V2Session session, FileStore store, byte taskId, byte[] payload)
    {
        if (taskId == 2)
        {
            store.AppendEvent(2, payload);
            V2Services.ReplyOk(conn, session, taskId);
            return true;
        }
        return false;
    }
}

public sealed class V2LobbyHandler(FileStore store) : IConnectionHandler
{
    public void OnConnected(TcpConnection connection)
    {
        connection.State = new V2Session(store);
        Log.Debug("V2", $"conn + {connection.Id}");
    }

    public void OnData(TcpConnection connection, byte[] data)
    {
        if (connection.State is V2Session s) s.Handle(connection, data);
    }

    public void OnDisconnected(TcpConnection connection)
    {
        Log.Debug("V2", $"conn - {connection.Id}");
        connection.State = null;
    }
}
