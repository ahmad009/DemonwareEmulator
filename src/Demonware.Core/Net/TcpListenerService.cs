using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Demonware.Core.Net;

public interface IConnectionHandler
{
    void OnConnected(TcpConnection connection);
    void OnData(TcpConnection connection, byte[] data);
    void OnDisconnected(TcpConnection connection);
}

public sealed class TcpConnection
{
    private readonly object _sendGate = new();
    public required Socket Socket { get; init; }
    public required string Id { get; init; }
    public object? State { get; set; }

    public void Send(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        lock (_sendGate)
        {
            try
            {
                var offset = 0;
                while (offset < payload.Length)
                {
                    var sent = Socket.Send(payload.AsSpan(offset), SocketFlags.None);
                    if (sent <= 0) throw new IOException("TCP send stopped.");
                    offset += sent;
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                Log.Error("TCP", $"Send failed ({Id}): {ex.Message}");
                Socket.Dispose();
            }
        }
    }
}

public sealed class TcpListenerService : IAsyncDisposable
{
    private const int MaxClients = 128;
    private readonly int _port;
    private readonly IConnectionHandler _handler;
    private readonly string _name;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, TcpConnection> _clients = new();
    private readonly ConcurrentDictionary<string, Task> _tasks = new();
    private Socket? _listen;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private Task? _disposeTask;

    public TcpListenerService(string name, int port, IConnectionHandler handler)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        ArgumentNullException.ThrowIfNull(handler);
        _name = name;
        _port = port;
        _handler = handler;
    }

    public Task StartAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_disposeTask is not null) throw new ObjectDisposedException(nameof(TcpListenerService));
            if (_listen is not null) throw new InvalidOperationException("Listener already started.");
            ct.ThrowIfCancellationRequested();
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Any, _port));
                listener.Listen(MaxClients);
                _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _listen = listener;
                _acceptTask = Task.Run(() => AcceptLoop(listener, _cts.Token));
                Log.Ok(_name, $"TCP listening on {_port}");
            }
            catch
            {
                listener.Dispose();
                _cts?.Dispose();
                _cts = null;
                _listen = null;
                throw;
            }
            return Task.CompletedTask;
        }
    }

    private async Task AcceptLoop(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try { client = await listener.AcceptAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                if (ct.IsCancellationRequested) break;
                Log.Error(_name, $"Accept failed: {ex.Message}");
                try { await Task.Delay(250, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (ct.IsCancellationRequested || _clients.Count >= MaxClients)
            {
                client.Dispose();
                continue;
            }

            try
            {
                client.NoDelay = true;
                client.SendTimeout = 10000;
                var id = client.RemoteEndPoint?.ToString() ?? Guid.NewGuid().ToString("N");
                Log.Ok(_name, $"accepted {id}");
                var conn = new TcpConnection { Socket = client, Id = id };
                if (!_clients.TryAdd(id, conn)) { client.Dispose(); continue; }
                var taskId = Guid.NewGuid().ToString("N");
                var task = Task.Run(() => ReadLoop(conn, ct));
                _tasks[taskId] = task;
                _ = task.ContinueWith(completed => { _tasks.TryRemove(taskId, out var ignored); },
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                client.Dispose();
                Log.Error(_name, $"Client setup failed: {ex.Message}");
            }
        }
    }

    private async Task ReadLoop(TcpConnection conn, CancellationToken ct)
    {
        var buffer = new byte[8192];
        try
        {
            ct.ThrowIfCancellationRequested();
            _handler.OnConnected(conn);
            while (!ct.IsCancellationRequested)
            {
                var n = await conn.Socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct).ConfigureAwait(false);
                if (n == 0) break;
                _handler.OnData(conn, buffer.AsSpan(0, n).ToArray());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
        {
            // A client closing/resetting its socket is a normal end-of-session
            // condition (common when a game exits after a missing user file).
            Log.Debug(_name, $"Connection closed by peer ({conn.Id}): {ex.SocketErrorCode}");
        }
        catch (Exception ex) { Log.Error(_name, $"Connection {conn.Id}: {ex.Message}"); }
        finally
        {
            try { conn.Socket.Dispose(); } catch { }
            try { _handler.OnDisconnected(conn); }
            catch (Exception ex) { Log.Error(_name, $"Disconnect callback: {ex.Message}"); }
            _clients.TryRemove(conn.Id, out _);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposeTask ??= DisposeCoreAsync();
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync()
    {
        try { _cts?.Cancel(); } catch { }
        _listen?.Dispose();
        foreach (var conn in _clients.Values) conn.Socket.Dispose();
        try
        {
            if (_acceptTask is not null) await _acceptTask.ConfigureAwait(false);
            foreach (var conn in _clients.Values) conn.Socket.Dispose();
            await Task.WhenAll(_tasks.Values.ToArray()).ConfigureAwait(false);
        }
        finally
        {
            _clients.Clear();
            _tasks.Clear();
            _cts?.Dispose();
        }
    }
}
