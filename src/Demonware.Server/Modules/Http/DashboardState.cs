using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Demonware.Core;
using Demonware.Core.Monitoring;
using Demonware.Core.Store;
using DWServer;

namespace Demonware.Server.Modules.Http;

public sealed class DashboardState
{
    private const int EventLimit = 200;
    private readonly object _eventGate = new();
    private readonly Queue<object> _events = new();
    private readonly ConcurrentDictionary<string, long> _counts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _gameTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ClientState> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<object> _audit = new();
    private readonly string _token;
    private readonly long _started = Environment.TickCount64;
    private readonly FileStore _store;
    private readonly IConfiguration _config;

    private sealed record ClientState(string Id, string Remote, DateTimeOffset ConnectedAt,
        string Protocol, string LastTask, DateTimeOffset LastSeen, Action Close);

    public string TokenPath { get; }

    public DashboardState(FileStore store, IConfiguration config)
    {
        _store = store;
        _config = config;
        var adminDir = Path.Combine(store.Root, "admin");
        Directory.CreateDirectory(adminDir);
        TokenPath = Path.Combine(adminDir, "dashboard-token.txt");

        _token = config["Dashboard:Token"]
            ?? Environment.GetEnvironmentVariable("DEMONWARE_DASHBOARD_TOKEN")
            ?? LoadOrCreateToken(TokenPath);
        if (_token.Length < 32)
            throw new InvalidDataException("Dashboard token must be at least 32 characters.");

        Demonware.Core.Log.Info("Dashboard", $"admin token file: {TokenPath}");
    }

    public bool IsAuthorized(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal))
            return false;
        var supplied = authorization[7..];
        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(_token));
        var suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(supplied));
        return CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash);
    }

    public void RecordRequest(string method, string path, string remote)
    {
        if (path.StartsWith("/api/dashboard/", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/dashboard", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/dashboard/", StringComparison.OrdinalIgnoreCase))
            return;

        var area = path.Contains("/tokens/lsg", StringComparison.OrdinalIgnoreCase) ? "LSG"
            : path.Contains("/auth", StringComparison.OrdinalIgnoreCase) ? "Auth3"
            : path.StartsWith("/fileshare", StringComparison.OrdinalIgnoreCase) ? "Fileshare"
            : path.StartsWith("/health", StringComparison.OrdinalIgnoreCase) ? "Health"
            : "Other";

        _counts.AddOrUpdate("requests", 1, static (_, count) => count + 1);
        _counts.AddOrUpdate(area, 1, static (_, count) => count + 1);
        AddEvent(method, path, area, remote);
    }

    public void ClientConnected(string id, string remote, Action close)
    {
        var now = DateTimeOffset.UtcNow;
        _clients[id] = new(id, remote, now, "Detecting", "Connected", now, close);
        AddEvent("TCP", "Connected", "Connections", remote);
    }

    public void ClientProtocol(string id, string protocol)
    {
        if (!_clients.TryGetValue(id, out var client)) return;
        _clients[id] = client with { Protocol = protocol, LastSeen = DateTimeOffset.UtcNow };
        AddEvent("TCP", $"Protocol {protocol}", "Connections", client.Remote);
    }

    public void ClientDisconnected(string id)
    {
        if (_clients.TryRemove(id, out var client))
            AddEvent("TCP", "Disconnected", "Connections", client.Remote);
    }

    public void RecordGameTask(string id, string protocol, string service, byte taskId)
    {
        var task = $"{service} · task {taskId}";
        _gameTasks.AddOrUpdate(task, 1, static (_, count) => count + 1);
        _counts.AddOrUpdate("gameTasks", 1, static (_, count) => count + 1);
        if (_clients.TryGetValue(id, out var client))
            _clients[id] = client with { Protocol = protocol, LastTask = task, LastSeen = DateTimeOffset.UtcNow };
        AddEvent($"Game {protocol}", task, "Game", id);
    }

    public bool DisconnectClient(string id, string reason)
    {
        if (!_clients.TryGetValue(id, out var client)) return false;
        lock (_eventGate)
        {
            _audit.Enqueue(new { at = DateTimeOffset.UtcNow, action = "Disconnect", target = id, reason });
            while (_audit.Count > EventLimit) _audit.Dequeue();
        }
        client.Close();
        return true;
    }

    public object[] StorageFiles(string folder)
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "pub", "files", "profiles", "keys", "events", "fileshare" };
        if (!allowed.Contains(folder)) throw new ArgumentException("Unknown storage folder.", nameof(folder));
        var directory = Path.Combine(_store.Root, folder);
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Select(path => new FileInfo(path))
            .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Take(1000)
            .Select(file => (object)new { name = file.Name, size = file.Length, modified = file.LastWriteTimeUtc })
            .ToArray();
    }

    private void AddEvent(string method, string path, string area, string remote)
    {
        lock (_eventGate)
        {
            _events.Enqueue(new { at = DateTimeOffset.UtcNow, method, path, area, remote });
            while (_events.Count > EventLimit) _events.Dequeue();
        }
    }

    public object Snapshot(ServiceHealthRegistry listeners)
    {
        var files = new[] { "pub", "files", "profiles", "events", "fileshare" }
            .Select(name =>
            {
                var path = Path.Combine(_store.Root, name);
                var count = Directory.Exists(path)
                    ? Directory.EnumerateFiles(path, "*", SearchOption.TopDirectoryOnly).LongCount()
                    : 0;
                return new { name, count };
            }).ToArray();

        object[] events;
        object[] audit;
        lock (_eventGate) { events = _events.Reverse().ToArray(); audit = _audit.Reverse().ToArray(); }
        var clients = _clients.Values.OrderBy(x => x.ConnectedAt).Select(x =>
        {
            int? playerId = null;
            string? playerName = null;
            string? title = null;
            try
            {
                if (DWRouter.CIDToUser is { } users && users.TryGetValue(x.Id, out var user))
                {
                    playerId = user;
                    if (DWRouter.CIDToName is { } names && names.TryGetValue(x.Id, out var foundName)) playerName = foundName;
                    if (DWRouter.CIDToTitle is { } titles && titles.TryGetValue(x.Id, out var foundTitle)) title = foundTitle.ToString();
                }
            }
            catch { }
            return new
            {
                id = x.Id, remote = x.Remote, connectedAt = x.ConnectedAt, protocol = x.Protocol,
                playerId, playerName, title, lastTask = x.LastTask, lastSeen = x.LastSeen
            };
        }).ToArray();
        var sessions = DWMatch.DashboardSnapshot();

        return new
        {
            serverTime = DateTimeOffset.UtcNow,
            uptimeSeconds = Math.Max(0, (Environment.TickCount64 - _started) / 1000),
            dataRoot = _store.Root,
            tokenPath = TokenPath,
            requests = new
            {
                total = _counts.GetValueOrDefault("requests"),
                auth3 = _counts.GetValueOrDefault("Auth3"),
                lsg = _counts.GetValueOrDefault("LSG"),
                fileshare = _counts.GetValueOrDefault("Fileshare"),
                health = _counts.GetValueOrDefault("Health"),
                other = _counts.GetValueOrDefault("Other")
            },
            game = new
            {
                activeConnections = clients.Length,
                remoteTasks = _counts.GetValueOrDefault("gameTasks"),
                connections = clients,
                sessions,
                taskMethods = _gameTasks.OrderByDescending(x => x.Value)
                    .Select(x => new { name = x.Key, count = x.Value }).ToArray()
            },
            configuration = new
            {
                lobbyTcp = _config.GetValue("Ports:LobbyTcp", Ports.LobbyTcp),
                stunUdp = _config.GetValue("Ports:Stun", Ports.StunUdp),
                reportUdp = _config.GetValue("Ports:Report", Ports.StunUdp),
                http = _config.GetValue("Ports:Http", Ports.GatewayHttp),
                https = _config.GetValue("Ports:Https", Ports.GatewayHttps),
                httpBackend = _config.GetValue("Ports:HttpBackend", Ports.GatewayBackend),
                tlsCertificate = _config["Tls:CertificatePath"] ?? "data/auth3-local.pfx"
            },
            listeners = listeners.Snapshot(),
            storage = files,
            leaderboards = DWStats.DashboardSnapshot(),
            audit,
            events
        };
    }

    private static string LoadOrCreateToken(string path)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path, Encoding.ASCII).Trim();
            if (existing.Length < 32)
                throw new InvalidDataException($"Invalid dashboard token file: {path}");
            return existing;
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(stream, Encoding.ASCII);
            writer.Write(token);
            return token;
        }
        catch (IOException) when (File.Exists(path))
        {
            var existing = File.ReadAllText(path, Encoding.ASCII).Trim();
            if (existing.Length < 32)
                throw new InvalidDataException($"Invalid dashboard token file: {path}");
            return existing;
        }
    }
}
