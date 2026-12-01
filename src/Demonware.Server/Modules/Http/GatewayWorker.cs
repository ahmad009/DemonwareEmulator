using System.Net;
using System.Linq;
using System.Threading;
using System.Text;
using System.Text.Json;
using Demonware.Core;
using Demonware.Core.Crypto;
using Demonware.Core.Store;
using Demonware.Core.Monitoring;
using Demonware.Server.ProtocolV2;

namespace Demonware.Server.Modules.Http;

public sealed class GatewayWorker(IConfiguration config, FileStore store, DashboardState dashboard, ServiceHealthRegistry health) : BackgroundService
{
    private HttpListener? _listener;
    private readonly V2Auth3Service _v2Auth3 = new(store);
    private const int MaxJsonBytes = 256 * 1024;
    private const long MaxUploadBytes = 64L * 1024 * 1024;
    private readonly SemaphoreSlim _requestSlots = new(16, 16);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var preferred = config.GetValue("Ports:HttpBackend", Ports.GatewayBackend);
        var ports = preferred == Ports.GatewayBackend
            ? new[] { preferred, Ports.GatewayBackendFallback }
            : new[] { preferred, Ports.GatewayBackend, Ports.GatewayBackendFallback };
        var boundPort = 0;

        foreach (var port in ports)
        {
            try
            {
                var l = new HttpListener();
                l.Prefixes.Add($"http://127.0.0.1:{port}/");
                l.Start();
                _listener = l;
                boundPort = port;
                Log.Ok("HTTP", $"internal gateway on 127.0.0.1:{port}");
                break;
            }
            catch (Exception ex)
            {
                Log.Warn("HTTP", $"internal bind 127.0.0.1:{port} failed: {ex.Message}");
            }
        }

        if (_listener is null) { Log.Error("HTTP", "internal gateway bind failed"); return; }
        health.Set("HTTP backend", "TCP", boundPort, true, "Private loopback; public HTTP/TLS handled by Kestrel");

        while (!stoppingToken.IsCancellationRequested && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(stoppingToken); }
            catch { break; }
            if (!_requestSlots.Wait(0))
            {
                try { Write(ctx, 503, "text/plain", "Server busy"); } catch { }
                continue;
            }
            _ = Task.Run(() =>
            {
                try { Route(ctx); }
                finally { _requestSlots.Release(); }
            });
        }
    }

    private void Route(HttpListenerContext ctx)
    {
        try
        {
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            var raw = ctx.Request.RawUrl ?? path;
            var host = (ctx.Request.Headers["X-Forwarded-Host"] ?? ctx.Request.Headers["Host"] ?? "").ToLowerInvariant();
            if (host.Contains(':')) host = host[..host.IndexOf(':')];

            var remote = ctx.Request.Headers["X-Forwarded-For"] ?? ctx.Request.RemoteEndPoint?.ToString() ?? "unknown";
            dashboard.RecordRequest(ctx.Request.HttpMethod, path, remote);
            Log.Debug("HTTP", $"{ctx.Request.HttpMethod} path={path} host={host} remote={ctx.Request.RemoteEndPoint}");

            if (path.Equals("/dashboard", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/dashboard/", StringComparison.OrdinalIgnoreCase))
            { ServeDashboard(ctx, path); return; }

            if (path.StartsWith("/api/dashboard/", StringComparison.OrdinalIgnoreCase))
            { DashboardApi(ctx, path); return; }

            if (string.Equals(path, "/health", StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, "/healthz", StringComparison.OrdinalIgnoreCase))
            { _v2Auth3.HandleHealth(ctx); return; }

            // S1 paths look like /v1.0/:443/auth/ — match /auth anywhere before /v1.0 Uno stub
            if (IsAuthPath(path, raw) || host.Contains("auth3") || host.Contains("-auth"))
            { _v2Auth3.HandleAuth3(ctx); return; }

            if (host.Contains("fileshare") || path.StartsWith("/fileshare", StringComparison.OrdinalIgnoreCase))
            { Fileshare(ctx, path); return; }

            // Umbrella LSG token (after lobby services) — /v1.0/tokens/lsg/?client=s1steam
            if (path.Contains("/tokens/lsg", StringComparison.OrdinalIgnoreCase)
                || raw.Contains("/tokens/lsg", StringComparison.OrdinalIgnoreCase))
            { _v2Auth3.HandleLsg(ctx); return; }

            if (host.Contains("umbrella") || path.Contains("umbrella", StringComparison.OrdinalIgnoreCase))
            { WriteJson(ctx, "{}"); Log.Ok("Umbrella", path); return; }

            if (host.Contains("uno") || path.StartsWith("/v1.0", StringComparison.OrdinalIgnoreCase) || path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase))
            { WriteJson(ctx, "{\"status\":\"ok\"}"); Log.Ok("Uno", path); return; }

            Write(ctx, 200, "text/plain", "Demonware Gateway\n");
        }
        catch (Exception ex)
        {
            Log.Error("HTTP", ex.Message);
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
        }
    }

    private static bool IsAuthPath(string path, string raw) =>
        path.Contains("/auth", StringComparison.OrdinalIgnoreCase)
        || raw.Contains("/auth", StringComparison.OrdinalIgnoreCase);

    private static void ServeDashboard(HttpListenerContext ctx, string path)
    {
        if (!string.Equals(ctx.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        { Write(ctx, 405, "text/plain", "Method Not Allowed"); return; }

        var name = path.Equals("/dashboard", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/dashboard/", StringComparison.OrdinalIgnoreCase)
            ? "index.html"
            : path["/dashboard/".Length..];
        if (name is not ("index.html" or "app.js" or "style.css"))
        { Write(ctx, 404, "text/plain", "Not Found"); return; }

        var file = Path.Combine(AppContext.BaseDirectory, "wwwroot", "dashboard", name);
        if (!File.Exists(file)) { Write(ctx, 404, "text/plain", "Dashboard asset missing"); return; }
        var type = name.EndsWith(".js", StringComparison.Ordinal) ? "application/javascript; charset=utf-8"
            : name.EndsWith(".css", StringComparison.Ordinal) ? "text/css; charset=utf-8"
            : "text/html; charset=utf-8";
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = type;
        ctx.Response.Headers["Cache-Control"] = "no-store";
        using var stream = File.OpenRead(file);
        ctx.Response.ContentLength64 = stream.Length;
        stream.CopyTo(ctx.Response.OutputStream);
        ctx.Response.Close();
    }

    private void DashboardApi(HttpListenerContext ctx, string path)
    {
        if (!dashboard.IsAuthorized(ctx.Request.Headers["Authorization"]))
        { Write(ctx, 401, "application/json", "{\"error\":\"Unauthorized\"}"); return; }

        if (string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase)
            && path.Equals("/api/dashboard/connections/disconnect", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryReadBody(ctx, out var body)) return;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var id = root.TryGetProperty("connectionId", out var idEl) ? idEl.GetString() : null;
                var reason = root.TryGetProperty("reason", out var reasonEl) ? reasonEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(reason) || reason.Length > 200)
                { Write(ctx, 400, "application/json", "{\"error\":\"Connection ID and a reason are required.\"}"); return; }
                var result = dashboard.DisconnectClient(id, reason.Trim());
                Write(ctx, result ? 200 : 404, "application/json", result ? "{\"disconnected\":true}" : "{\"error\":\"Connection not found.\"}");
            }
            catch (JsonException) { Write(ctx, 400, "application/json", "{\"error\":\"Invalid JSON.\"}"); }
            return;
        }

        if (!string.Equals(ctx.Request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase))
        { Write(ctx, 405, "text/plain", "Method Not Allowed"); return; }

        object? snapshot;
        try
        {
            snapshot = path.ToLowerInvariant() switch
            {
                "/api/dashboard/status" => dashboard.Snapshot(health),
                "/api/dashboard/files" => dashboard.StorageFiles(ctx.Request.QueryString["folder"] ?? "pub"),
                "/api/dashboard/leaderboards" => DWServer.DWStats.DashboardSnapshot(),
                "/api/dashboard/publisher" => dashboard.StorageFiles("pub"),
                _ => null
            };
        }
        catch (ArgumentException ex) { Write(ctx, 400, "application/json", JsonSerializer.Serialize(new { error = ex.Message })); return; }
        if (snapshot is null)
        { Write(ctx, 404, "application/json", "{\"error\":\"Not found\"}"); return; }

        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            snapshot,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.ContentLength64 = json.Length;
        ctx.Response.OutputStream.Write(json);
        ctx.Response.Close();
    }

    /// <summary>
    /// S1x Auth3 — local emulator implementation inspired by s1-mod
    /// https://github.com/CBServers/s1-mod/.../servers/auth3_server.cpp
    /// </summary>
    private void Auth3(HttpListenerContext ctx)
    {
        if (!TryReadBody(ctx, out var body)) return;
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        var raw = ctx.Request.RawUrl ?? path;

        // s1-mod: if (packet.starts_with("POST /auth/")) return;
        // S1 real URL path is like /v1.0/:443/auth/ — not /auth/...
        if (string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.Ordinal)
            && string.IsNullOrEmpty(body)
            && IsAuthPath(path, raw))
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = 0;
            ctx.Response.Close();
            Log.Debug("Auth3", $"empty POST probe path={path}");
            return;
        }

        uint titleId = 0;
        uint ivSeed = 0;
        byte[] token = Array.Empty<byte>();

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
            var j = doc.RootElement;
            if (j.ValueKind != JsonValueKind.Object)
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = 0;
                ctx.Response.Close();
                return;
            }

            // s1-mod: title_id / iv_seed as strings only
            if (j.TryGetProperty("title_id", out var tid) && tid.ValueKind == JsonValueKind.String)
                _ = uint.TryParse(tid.GetString(), out titleId);
            if (j.TryGetProperty("iv_seed", out var ivs) && ivs.ValueKind == JsonValueKind.String)
                _ = uint.TryParse(ivs.GetString(), out ivSeed);

            if (j.TryGetProperty("extra_data", out var ed) && ed.ValueKind == JsonValueKind.String)
            {
                var edStr = ed.GetString() ?? "";
                using var extra = JsonDocument.Parse(string.IsNullOrEmpty(edStr) ? "{}" : edStr);
                if (extra.RootElement.TryGetProperty("token", out var tok) && tok.ValueKind == JsonValueKind.String)
                {
                    try { token = Convert.FromBase64String(tok.GetString() ?? ""); }
                    catch { token = Array.Empty<byte>(); }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Auth3", $"parse fail: {ex.Message}");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = 0;
            ctx.Response.Close();
            return;
        }

        if (token.Length < 56)
            Log.Warn("Auth3", $"short token len={token.Length}");

        var authKey = new byte[24];
        if (token.Length >= 56)
            Buffer.BlockCopy(token, 32, authKey, 0, 24);

        var sessionKey = Auth3Keys.DefaultSessionKey;
        Auth3Keys.SetShared(sessionKey);

        var ticket = BuildAuthTicketS1(titleId, token, sessionKey);
        var iv = DwCrypto.TigerIv(ivSeed);
        var ticketEnc = DwCrypto.TripleDesEncrypt(iv, authKey, ticket);
        if (ticketEnc.Length < 128)
            ticketEnc = Pad(ticketEnc, 128);
        var ticketB64 = Convert.ToBase64String(ticketEnc, 0, 128);

        var authData = new byte[128];
        Buffer.BlockCopy(sessionKey, 0, authData, 0, 24);
        var authDataB64 = Convert.ToBase64String(authData);

        // Exact s1-mod JSON — loginqueue_eanbled typo, NO extra_data, NO X-Signature
        var json = new StringBuilder(512);
        json.Append('{');
        json.Append("\"auth_task\":\"29\",");
        json.Append("\"code\":\"700\",");
        json.Append("\"iv_seed\":\"").Append(ivSeed.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("\",");
        json.Append("\"client_ticket\":\"").Append(ticketB64).Append("\",");
        json.Append("\"server_ticket\":\"").Append(authDataB64).Append("\",");
        json.Append("\"client_id\":\"\",");
        json.Append("\"account_type\":\"steam\",");
        json.Append("\"crossplay_enabled\":false,");
        json.Append("\"loginqueue_eanbled\":false,");
        json.Append("\"lsg_endpoint\":null");
        json.Append('}');

        var bytes = Encoding.ASCII.GetBytes(json.ToString());
        var date = DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

        // Match s1-mod raw headers (avoid charset=utf-8 from ContentType setter)
        ctx.Response.StatusCode = 200;
        ctx.Response.SendChunked = false;
        ctx.Response.Headers["Server"] = "TornadoServer/4.5.3";
        ctx.Response.Headers["Content-Type"] = "application/json";
        ctx.Response.Headers["Date"] = date + " GMT";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();

        var hostHdr = ctx.Request.Headers["Host"] ?? "";
        if (hostHdr.Equals("http", StringComparison.OrdinalIgnoreCase))
            Log.Warn("Auth3", "Host=http (double http:// in game URL) — use scheme-less steam_api URL patch");
        Log.Ok("Auth3", $"S1x title={titleId} iv={ivSeed} token={token.Length}");
    }

    /// <summary>Packed auth_ticket 128 bytes — s1-mod auth3_server.cpp #pragma pack(1).</summary>
    private static byte[] BuildAuthTicketS1(uint titleId, byte[] token, byte[] sessionKey)
    {
        var ticket = new byte[128];
        WriteU32(ticket, 0, 0x0EFBDADDE);
        ticket[4] = 0;
        WriteU32(ticket, 5, titleId);
        var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        WriteU32(ticket, 9, now);
        WriteU32(ticket, 13, now + 30000u);
        WriteU64(ticket, 17, 0);

        ulong userId = 0;
        if (token.Length >= 64)
            userId = BitConverter.ToUInt64(token, 56);
        WriteU64(ticket, 25, userId);

        // strncpy_s(m_username, 64, token+64, 64)
        if (token.Length > 64)
        {
            for (var i = 0; i < 63 && (64 + i) < token.Length; i++)
            {
                var c = token[64 + i];
                if (c == 0) break;
                ticket[33 + i] = c;
            }
        }

        Buffer.BlockCopy(sessionKey, 0, ticket, 97, 24);
        return ticket;
    }

    private static void WriteU32(byte[] buf, int offset, uint value)
    {
        buf[offset] = (byte)value;
        buf[offset + 1] = (byte)(value >> 8);
        buf[offset + 2] = (byte)(value >> 16);
        buf[offset + 3] = (byte)(value >> 24);
    }

    private static void WriteU64(byte[] buf, int offset, ulong value)
    {
        for (var i = 0; i < 8; i++)
            buf[offset + i] = (byte)(value >> (8 * i));
    }

    /// <summary>
    /// Umbrella POST /v1.0/tokens/lsg/?client=s1steam
    /// Body: { ticket: server_ticket b64, initialVectorSeed: b64(ASCII iv decimal), titleID }
    /// Existing local emulator token response; not verified against upstream.
    /// </summary>
    private void TokensLsg(HttpListenerContext ctx)
    {
        if (!TryReadBody(ctx, out var body)) return;

        byte[] reqTicket = Array.Empty<byte>();
        uint ivSeed = 0;
        uint titleId = 0;

        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
            var j = doc.RootElement;

            if (j.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.String)
            {
                try { reqTicket = Convert.FromBase64String(t.GetString() ?? ""); }
                catch { reqTicket = Array.Empty<byte>(); }
            }

            if (j.TryGetProperty("initialVectorSeed", out var ivEl) && ivEl.ValueKind == JsonValueKind.String)
            {
                try
                {
                    var ivAscii = Encoding.ASCII.GetString(Convert.FromBase64String(ivEl.GetString() ?? ""));
                    _ = uint.TryParse(ivAscii, out ivSeed);
                }
                catch { /* keep 0 */ }
            }

            if (j.TryGetProperty("titleID", out var tid))
            {
                if (tid.ValueKind == JsonValueKind.Number) titleId = tid.GetUInt32();
                else if (tid.ValueKind == JsonValueKind.String) _ = uint.TryParse(tid.GetString(), out titleId);
            }
        }
        catch (Exception ex)
        {
            Log.Error("LSG", $"parse fail: {ex.Message}");
        }

        // Token exchange: mint opaque LSG token from Auth3 server_ticket.
        // Prefer passthrough of the request ticket (already session key + pad).
        string token;
        if (reqTicket.Length >= 24)
        {
            var sk = new byte[24];
            Buffer.BlockCopy(reqTicket, 0, sk, 0, 24);
            Auth3Keys.SetShared(sk);
            token = Convert.ToBase64String(reqTicket.Length >= 128 ? reqTicket.AsSpan(0, 128).ToArray() : Pad(reqTicket, 128));
        }
        else
        {
            var fallback = new byte[128];
            Buffer.BlockCopy(Auth3Keys.Shared, 0, fallback, 0, 24);
            token = Convert.ToBase64String(fallback);
        }

        // Primary "token" matches request field style; keep OAuth aliases
        var json = new StringBuilder(384);
        json.Append('{');
        json.Append("\"token\":\"").Append(token).Append("\",");
        json.Append("\"access_token\":\"").Append(token).Append("\",");
        json.Append("\"accessToken\":\"").Append(token).Append("\",");
        json.Append("\"token_type\":\"Bearer\",");
        json.Append("\"tokenType\":\"Bearer\",");
        json.Append("\"expires_in\":36000,");
        json.Append("\"expiresIn\":36000,");
        json.Append("\"titleID\":").Append(titleId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        json.Append('}');

        WriteJsonRaw(ctx, json.ToString());
        Log.Ok("LSG", $"tokens/lsg title={titleId} iv={ivSeed} ticketIn={reqTicket.Length} token={token.Length}b");
    }

    private static bool TryReadBody(HttpListenerContext ctx, out string body)
    {
        body = string.Empty;
        if (ctx.Request.ContentLength64 > MaxJsonBytes)
        {
            Write(ctx, 413, "text/plain", "Request too large");
            return false;
        }
        using var data = new MemoryStream();
        if (!CopyBounded(ctx.Request.InputStream, data, MaxJsonBytes))
        {
            Write(ctx, 413, "text/plain", "Request too large");
            return false;
        }
        body = (ctx.Request.ContentEncoding ?? Encoding.UTF8).GetString(data.ToArray());
        return true;
    }

    private static bool CopyBounded(Stream source, Stream destination, long limit)
    {
        var buffer = new byte[81920];
        long total = 0;
        int count;
        while ((count = source.Read(buffer, 0, buffer.Length)) != 0)
        {
            total += count;
            if (total > limit) return false;
            destination.Write(buffer, 0, count);
        }
        return true;
    }

    /// <summary>JSON without charset=utf-8 (HttpListener ContentType setter adds it and can break DW clients).</summary>
    private static void WriteJson(HttpListenerContext ctx, string body) => WriteJsonRaw(ctx, body);

    private static void WriteJsonRaw(HttpListenerContext ctx, string body)
    {
        var bytes = Encoding.ASCII.GetBytes(body);
        var date = DateTime.UtcNow.ToString("ddd, dd MMM yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        ctx.Response.StatusCode = 200;
        ctx.Response.SendChunked = false;
        ctx.Response.Headers["Server"] = "TornadoServer/4.5.3";
        ctx.Response.Headers["Content-Type"] = "application/json";
        ctx.Response.Headers["Date"] = date + " GMT";
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }

    private void Fileshare(HttpListenerContext ctx, string path)
    {
        if (path.StartsWith("/fileshare/", StringComparison.OrdinalIgnoreCase))
            path = path["/fileshare/".Length..];
        path = Uri.UnescapeDataString(path).TrimStart('/');
        var root = Path.GetFullPath(store.FileshareDir);
        var segments = path.Split('/');
        if (segments.Any(x => string.IsNullOrEmpty(x) || x is "." or ".." ||
            x.Contains('\\') || x.Contains(':') || x.EndsWith('.') || x.EndsWith(' ') ||
            x.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        { Write(ctx, 403, "text/plain", "Forbidden"); return; }

        var full = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison) || ContainsReparsePoint(root, segments))
        { Write(ctx, 403, "text/plain", "Forbidden"); return; }

        if (ctx.Request.HttpMethod == "GET")
        {
            if (!File.Exists(full)) { Write(ctx, 404, "text/plain", "Not Found"); return; }
            using var fs = File.OpenRead(full);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/octet-stream";
            ctx.Response.ContentLength64 = fs.Length;
            fs.CopyTo(ctx.Response.OutputStream);
            ctx.Response.Close();
            return;
        }

        if (ctx.Request.HttpMethod is "PUT" or "POST")
        {
            if (ctx.Request.ContentLength64 > MaxUploadBytes)
            { Write(ctx, 413, "text/plain", "File too large"); return; }
            var dir = Path.GetDirectoryName(full)!;
            Directory.CreateDirectory(dir);
            var temp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                bool complete;
                using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    complete = CopyBounded(ctx.Request.InputStream, fs, MaxUploadBytes);
                if (!complete) { Write(ctx, 413, "text/plain", "File too large"); return; }
                File.Move(temp, full, overwrite: true);
                Write(ctx, 201, "text/plain", "");
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            return;
        }

        ctx.Response.Headers["Allow"] = "GET, PUT, POST";
        Write(ctx, 405, "text/plain", "Method Not Allowed");
    }

    private static bool ContainsReparsePoint(string root, string[] segments)
    {
        var current = root;
        foreach (var segment in new[] { string.Empty }.Concat(segments))
        {
            if (segment.Length != 0) current = Path.Combine(current, segment);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return false;
    }

    private static byte[] Pad(byte[] data, int size)
    {
        if (data.Length == size) return data;
        var r = new byte[size];
        Array.Copy(data, r, Math.Min(data.Length, size));
        return r;
    }

    private static void Write(HttpListenerContext ctx, int code, string type, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.StatusCode = code;
        ctx.Response.ContentType = type;
        ctx.Response.ContentLength64 = bytes.Length;
        ctx.Response.OutputStream.Write(bytes);
        ctx.Response.Close();
    }

    public override void Dispose()
    {
        try { _listener?.Stop(); } catch { }
        base.Dispose();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { _listener?.Stop(); } catch { }
        health.Set("HTTP backend", "TCP", config.GetValue("Ports:HttpBackend", Ports.GatewayBackend), false, "Stopped");
        await base.StopAsync(cancellationToken);
    }
}

public static class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSingleton(_ => new FileStore());
        builder.Services.AddHostedService<GatewayWorker>();
        builder.Build().Run();
    }
}
