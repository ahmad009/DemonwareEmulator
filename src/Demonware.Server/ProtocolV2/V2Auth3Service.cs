using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Demonware.Core;
using Demonware.Core.Crypto;
using Demonware.Core.Store;

namespace Demonware.Server.ProtocolV2;

/// <summary>
/// HTTP Auth3, LSG token exchange, and health routes for the V2 lobby.
/// The wire shape follows the Auth3 service model used by OpenPak while retaining
/// the S1 ticket format consumed by V2Session.
/// </summary>
public sealed class V2Auth3Service(FileStore store)
{
    private const int MaxBodyBytes = 256 * 1024;
    private const int TicketBytes = 128;
    private const long TicketLifetimeSeconds = 24 * 60 * 60;
    private readonly object _ticketGate = new();
    private long _logins;
    private long _refusals;

    private sealed class TicketReceipt
    {
        public List<uint> Titles { get; set; } = new();
        public ulong UserId { get; set; }
        public long Expires { get; set; }
    }

    public void HandleAuth3(HttpListenerContext context)
    {
        if (!string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            Write(context, 405, "text/plain", "Method Not Allowed", ("Allow", "POST"));
            return;
        }

        if (!TryReadJson(context, out var body)) return;
        var path = context.Request.Url?.AbsolutePath ?? "/";
        if (body.Length == 0)
        {
            Write(context, 200, "application/json", ""); // clients use an empty auth probe
            Log.Debug("Auth3", $"empty POST probe path={path}");
            return;
        }

        uint titleId;
        uint ivSeed;
        uint replyTask;
        byte[] token;
        string username;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryReadUInt32(root, "title_id", out titleId)
                || titleId == 0)
            {
                Refuse(context, 400, "title_id is missing or invalid");
                return;
            }
            _ = TryReadUInt32(root, "iv_seed", out ivSeed);
            replyTask = TryReadUInt32(root, "auth_task", out var requestTask) && requestTask < uint.MaxValue
                ? requestTask + 1
                : 29;
            ReadIdentity(root, out token, out username);
        }
        catch (JsonException)
        {
            Refuse(context, 400, "invalid JSON");
            return;
        }

        if (token.Length < 56)
            Log.Warn("Auth3", $"short token len={token.Length}; using local fallback identity");

        var authKey = new byte[24];
        if (token.Length >= authKey.Length + 32)
            Buffer.BlockCopy(token, 32, authKey, 0, authKey.Length);

        // Keep the established S1 lobby key so existing V2 clients continue to
        // derive the same AES/HMAC session keys after this HTTP exchange.
        var sessionKey = Auth3Keys.DefaultSessionKey;
        Auth3Keys.SetShared(sessionKey);

        var userId = ReadUserId(token, username);
        var clientTicket = BuildAuthTicket(titleId, userId, token, sessionKey);
        var encryptedTicket = DwCrypto.TripleDesEncrypt(DwCrypto.TigerIv(ivSeed), authKey, clientTicket);
        if (encryptedTicket.Length < TicketBytes)
            encryptedTicket = Pad(encryptedTicket, TicketBytes);
        if (encryptedTicket.Length > TicketBytes)
            Array.Resize(ref encryptedTicket, TicketBytes);

        var serverTicket = BuildServerTicket(sessionKey, userId);
        RegisterTicket(serverTicket, titleId, userId);

        var response = new Dictionary<string, object?>
        {
            ["auth_task"] = replyTask.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["code"] = "700",
            ["iv_seed"] = ivSeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["client_ticket"] = Convert.ToBase64String(encryptedTicket),
            ["server_ticket"] = Convert.ToBase64String(serverTicket),
            ["client_id"] = "",
            ["account_type"] = "steam",
            ["crossplay_enabled"] = false,
            ["loginqueue_eanbled"] = false,
            ["lsg_endpoint"] = null
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(response);
        context.Response.Headers["Server"] = "TornadoServer/4.5.3";
        context.Response.Headers["Content-Type"] = "application/json";
        context.Response.Headers["Date"] = DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " GMT";
        context.Response.StatusCode = 200;
        context.Response.ContentLength64 = json.Length;
        context.Response.OutputStream.Write(json);
        context.Response.Close();
        Interlocked.Increment(ref _logins);
        Log.Ok("Auth3", $"v2 title={titleId} user={userId:X} iv={ivSeed} token={token.Length}");
    }

    public void HandleLsg(HttpListenerContext context)
    {
        if (!string.Equals(context.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            Write(context, 405, "text/plain", "Method Not Allowed", ("Allow", "POST"));
            return;
        }
        if (!TryReadJson(context, out var body)) return;

        byte[] ticket;
        uint titleId;
        try
        {
            using var doc = JsonDocument.Parse(body.Length == 0 ? "{}" : Encoding.UTF8.GetString(body));
            var root = doc.RootElement;
            var encoded = ReadString(root, "ticket");
            if (string.IsNullOrWhiteSpace(encoded))
            {
                Refuse(context, 400, "ticket is missing");
                return;
            }
            ticket = Convert.FromBase64String(encoded);
            if (!TryReadUInt32(root, "titleID", out titleId)
                && !TryReadUInt32(root, "title_id", out titleId))
            {
                Refuse(context, 400, "titleID is missing or invalid");
                return;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            Refuse(context, 400, "invalid LSG request");
            return;
        }

        var receipt = FindTicket(ticket, titleId);
        if (receipt == null)
        {
            Refuse(context, 401, "ticket is unknown, expired, or for another title");
            return;
        }

        // S1 clients use this value as the opaque ticket token. Keep it byte-for-byte
        // compatible with the earlier local LSG endpoint while returning OpenPak's
        // additional umbrella fields alongside it.
        var accessToken = Convert.ToBase64String(ticket);
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        var reply = new Dictionary<string, object>
        {
            ["umbrellaID"] = receipt.UserId,
            ["accessToken"] = accessToken,
            ["expires"] = expires,
            ["accounts"] = Array.Empty<object>(),
            // Existing S1 aliases remain available to older callers.
            ["token"] = Convert.ToBase64String(ticket),
            ["access_token"] = accessToken,
            ["token_type"] = "Bearer",
            ["tokenType"] = "Bearer",
            ["expires_in"] = 3600,
            ["expiresIn"] = 3600,
            ["titleID"] = titleId
        };
        Write(context, 200, "application/json", JsonSerializer.Serialize(reply));
        Log.Ok("LSG", $"ticket accepted title={titleId} user={receipt.UserId:X}");
    }

    public void HandleHealth(HttpListenerContext context)
    {
        if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        {
            Write(context, 405, "text/plain", "Method Not Allowed", ("Allow", "GET"));
            return;
        }
        var body = JsonSerializer.Serialize(new
        {
            status = "ok",
            service = "demonware-v2-http",
            auth3 = "enabled",
            tls = string.Equals(context.Request.Headers["X-Forwarded-Proto"], "https", StringComparison.OrdinalIgnoreCase),
            logins = Interlocked.Read(ref _logins),
            auth_refused = Interlocked.Read(ref _refusals),
            data_root = store.Root
        });
        Write(context, 200, "application/json", body);
    }

    private void RegisterTicket(byte[] ticket, uint titleId, ulong userId)
    {
        var key = TicketKey(ticket);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_ticketGate)
        {
            var receipt = ReadReceipt(key);
            if (receipt == null || receipt.Expires <= now) receipt = new TicketReceipt();
            if (!receipt.Titles.Contains(titleId)) receipt.Titles.Add(titleId);
            if (receipt.Titles.Count > 64) receipt.Titles.RemoveAt(0);
            receipt.UserId = userId;
            receipt.Expires = now + TicketLifetimeSeconds;
            store.SaveFile(key, unchecked((int)userId), JsonSerializer.SerializeToUtf8Bytes(receipt));
        }
    }

    private TicketReceipt? FindTicket(byte[] ticket, uint titleId)
    {
        if (ticket.Length != TicketBytes) return null;
        var receipt = ReadReceipt(TicketKey(ticket));
        if (receipt == null || receipt.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        if (!receipt.Titles.Contains(titleId)) return null;
        if (!CryptographicOperations.FixedTimeEquals(ticket.AsSpan(0, 24), Auth3Keys.DefaultSessionKey)) return null;
        return receipt;
    }

    private TicketReceipt? ReadReceipt(string key)
    {
        try
        {
            var data = store.GetFile(key);
            return data == null ? null : JsonSerializer.Deserialize<TicketReceipt>(data);
        }
        catch { return null; }
    }

    private static string TicketKey(byte[] ticket) =>
        "v2_auth3_" + Convert.ToHexString(SHA256.HashData(ticket)).ToLowerInvariant();

    private void Refuse(HttpListenerContext context, int status, string reason)
    {
        Interlocked.Increment(ref _refusals);
        Log.Warn("Auth3", reason);
        Write(context, status, "application/json", JsonSerializer.Serialize(new { error = reason }));
    }

    private static void ReadIdentity(JsonElement root, out byte[] token, out string username)
    {
        token = Array.Empty<byte>();
        username = string.Empty;
        if (!root.TryGetProperty("extra_data", out var extra)) return;
        JsonDocument? owned = null;
        try
        {
            JsonElement value;
            if (extra.ValueKind == JsonValueKind.String)
            {
                var json = extra.GetString();
                if (string.IsNullOrWhiteSpace(json)) return;
                owned = JsonDocument.Parse(json);
                value = owned.RootElement;
            }
            else value = extra;
            if (value.ValueKind != JsonValueKind.Object) return;
            var encoded = ReadString(value, "token");
            if (!string.IsNullOrEmpty(encoded))
            {
                try { token = Convert.FromBase64String(encoded); }
                catch (FormatException) { token = Array.Empty<byte>(); }
            }
            username = ReadString(value, "username");
        }
        finally { owned?.Dispose(); }
    }

    private static byte[] BuildAuthTicket(uint titleId, ulong userId, byte[] token, byte[] sessionKey)
    {
        var ticket = new byte[TicketBytes];
        WriteU32(ticket, 0, 0xEFBDADDE);
        ticket[4] = 0;
        WriteU32(ticket, 5, titleId);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        WriteU32(ticket, 9, now);
        WriteU32(ticket, 13, now + 30000u);
        WriteU64(ticket, 17, 0);
        WriteU64(ticket, 25, userId);
        if (token.Length > 64)
        {
            var length = Math.Min(63, token.Length - 64);
            for (var i = 0; i < length && token[64 + i] != 0; i++) ticket[33 + i] = token[64 + i];
        }
        Buffer.BlockCopy(sessionKey, 0, ticket, 97, 24);
        return ticket;
    }

    private static ulong ReadUserId(byte[] token, string username)
    {
        if (token.Length >= 64) return BitConverter.ToUInt64(token, 56);
        var identity = Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(username) ? "offline-player" : username);
        return BitConverter.ToUInt64(SHA256.HashData(identity), 0);
    }

    private static byte[] BuildServerTicket(byte[] sessionKey, ulong userId)
    {
        var ticket = new byte[TicketBytes];
        Buffer.BlockCopy(sessionKey, 0, ticket, 0, sessionKey.Length);
        // The established S1 server_ticket is the 24-byte lobby key followed by
        // zero padding. Several game builds expect that exact 128-byte layout.
        return ticket;
    }

    private static void WriteU32(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)value;
        buffer[offset + 1] = (byte)(value >> 8);
        buffer[offset + 2] = (byte)(value >> 16);
        buffer[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteU64(byte[] buffer, int offset, ulong value)
    {
        for (var i = 0; i < 8; i++) buffer[offset + i] = (byte)(value >> (i * 8));
    }

    private static bool TryReadUInt32(JsonElement root, string name, out uint value)
    {
        value = 0;
        if (!root.TryGetProperty(name, out var item)) return false;
        if (item.ValueKind == JsonValueKind.String)
            return uint.TryParse(item.GetString(), out value);
        return item.ValueKind == JsonValueKind.Number && item.TryGetUInt32(out value);
    }

    private static string ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var item)) return string.Empty;
        return item.ValueKind switch
        {
            JsonValueKind.String => item.GetString() ?? string.Empty,
            JsonValueKind.Number => item.GetRawText(),
            _ => string.Empty
        };
    }

    private static bool TryReadJson(HttpListenerContext context, out byte[] body)
    {
        body = Array.Empty<byte>();
        if (context.Request.ContentLength64 > MaxBodyBytes)
        {
            Write(context, 413, "text/plain", "Request too large");
            return false;
        }
        using var stream = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = context.Request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (stream.Length + read > MaxBodyBytes)
            {
                Write(context, 413, "text/plain", "Request too large");
                return false;
            }
            stream.Write(buffer, 0, read);
        }
        body = stream.ToArray();
        return true;
    }

    private static string Base64Url(byte[] value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Pad(byte[] source, int size)
    {
        if (source.Length == size) return source;
        var result = new byte[size];
        Buffer.BlockCopy(source, 0, result, 0, Math.Min(source.Length, size));
        return result;
    }

    private static void Write(HttpListenerContext context, int status, string contentType, string body,
        params (string Name, string Value)[] headers)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        context.Response.StatusCode = status;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        foreach (var header in headers) context.Response.Headers[header.Name] = header.Value;
        if (bytes.Length > 0) context.Response.OutputStream.Write(bytes);
        context.Response.Close();
    }
}
