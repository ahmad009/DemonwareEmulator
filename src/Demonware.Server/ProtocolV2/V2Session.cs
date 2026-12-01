using System.Text;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Demonware.Core;
using Demonware.Core.Net;
using Demonware.Core.Store;
using Demonware.Server.Modules.Http;

namespace Demonware.Server.ProtocolV2;

public static class Auth3Keys
{
    /// <summary>Shared default session key (24 × 0x1337) — Auth3 HTTP and AES lobby agree on this.</summary>
    public static readonly byte[] DefaultSessionKey = Encoding.GetEncoding("ISO-8859-1").GetBytes(
        "\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37\x13\x37");

    private static byte[] _shared = DefaultSessionKey;

    public static void SetShared(byte[] key)
    {
        if (key.Length < 24) return;
        var copy = new byte[24];
        Array.Copy(key, copy, 24);
        _shared = copy;
    }

    public static byte[] Shared => _shared;
}

/// <summary>AES lobby framing (magic 0xAB) — one instance per TCP connection.</summary>
public sealed class V2Session
{
    private readonly V2Keys _keys = new();
    private readonly MemoryStream _pending = new();
    private readonly FileStore _store;
    public DashboardState? Dashboard { get; }
    private int _msgCount;
    private uint _expectedClientSeq = 1;
    private uint _maxFrame = 0x1FFFFF;
    private bool _authed;

    public V2Session(FileStore store, DashboardState? dashboard = null) { _store = store; Dashboard = dashboard; }

    public void Handle(TcpConnection conn, byte[] chunk)
    {
        _pending.Write(chunk, 0, chunk.Length);
        _pending.Position = 0;

        try
        {
            while (_pending.Length - _pending.Position >= 4)
            {
                var start = _pending.Position;
                using var reader = new BinaryReader(_pending, Encoding.ASCII, leaveOpen: true);
                int size;
                try { size = reader.ReadInt32(); }
                catch { break; }

                if (size == 0)
                {
                    conn.Send([0, 0, 0, 0]);
                    Compact(_pending);
                    continue;
                }

                if (size < 0 || size > 0x1FFFFF)
                {
                    Log.Error("V2", $"invalid frame size={size}");
                    conn.Socket.Dispose();
                    return;
                }

                // The initial client hello is a raw, fixed 28-byte structure. TCP may
                // split it anywhere, so wait for all fields before hashing/responding.
                var buffered = (int)(_pending.Length - start);
                if (size == 0xC8 && buffered < 8)
                {
                    _pending.Position = start;
                    break;
                }
                var isClientHello = size == 0xC8
                    && BinaryPrimitives.ReadUInt32LittleEndian(_pending.GetBuffer().AsSpan((int)start + 4, 4)) == 200;
                if (isClientHello)
                {
                    const int helloLength = 28;
                    if (buffered < helloLength)
                    {
                        _pending.Position = start;
                        break;
                    }

                    var hello = _pending.GetBuffer().AsSpan((int)start, helloLength);
                    var clientLow = BinaryPrimitives.ReadUInt32LittleEndian(hello.Slice(8, 4));
                    var clientHigh = BinaryPrimitives.ReadUInt32LittleEndian(hello.Slice(12, 4));
                    if (BinaryPrimitives.ReadUInt32LittleEndian(hello.Slice(4, 4)) != 200 || clientLow > 210 || clientHigh < 210)
                    {
                        Log.Error("V2", $"unsupported client hello versions={clientLow}..{clientHigh}");
                        conn.Socket.Dispose();
                        return;
                    }
                    _maxFrame = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(hello.Slice(16, 4)), 0x1FFFFFu);
                    if (_maxFrame < 1024) _maxFrame = 0x1FFFFF;

                    _pending.Position = start + 8;
                    var transcriptHello = new byte[helloLength - 8];
                    _ = _pending.Read(transcriptHello, 0, transcriptHello.Length);
                    _keys.Queue(transcriptHello);

                    var packet2 = new byte[]
                    {
                        0x16, 0x00, 0x00, 0x00, 0xab, 0x81, 0xd2, 0x00, 0x00, 0x00,
                        0x13, 0x37, 0x13, 0x37, 0x13, 0x37, 0x13, 0x37, 0x13, 0x37,
                        0x13, 0x37, 0x13, 0x37, 0x13, 0x37
                    };
                    _keys.Queue(packet2);
                    conn.Send(packet2);
                    Log.Debug("V2", "header ack");
                    Compact(_pending);
                    continue;
                }

                if (_pending.Length - start < 4 + size)
                {
                    _pending.Position = start;
                    break;
                }

                if ((uint)size > _maxFrame)
                {
                    Log.Error("V2", $"frame exceeds negotiated max size={size} max={_maxFrame}");
                    conn.Socket.Dispose();
                    return;
                }

                var magic = reader.ReadByte();
                if (magic == 0xAB)
                {
                    var type = reader.ReadByte();
                    if (type == 0x82)
                    {
                        _pending.Position = start;
                        var full = new byte[4 + size];
                        _ = _pending.Read(full, 0, full.Length);
                        if (full.Length < 18)
                        {
                            Log.Error("V2", "short auth frame");
                            conn.Socket.Dispose();
                            return;
                        }
                        var toHash = new byte[full.Length - 8];
                        Array.Copy(full, toHash, toHash.Length);
                        _keys.Queue(toHash);
                        _keys.SetSessionKey(Auth3Keys.Shared);
                        _keys.DeriveS1();
                        if (!CryptographicOperations.FixedTimeEquals(full.AsSpan(full.Length - 8, 8), _keys.ClientChallenge))
                        {
                            Log.Error("V2", "auth challenge mismatch");
                            SendAuthError(conn, 1);
                            conn.Socket.Dispose();
                            return;
                        }
                        _authed = true;

                        var resp = new byte[14];
                        resp[0] = 0x0A;
                        resp[4] = 0xAB;
                        resp[5] = 0x83;
                        Array.Copy(_keys.ResponseId, 0, resp, 6, 8);
                        conn.Send(resp);
                        Log.Debug("V2", $"auth done rid={Convert.ToHexString(_keys.ResponseId)}");
                        Compact(_pending);
                        return;
                    }

                    if (type == 0x85)
                    {
                        _pending.Position = start;
                        var frame = new byte[4 + size];
                        _ = _pending.Read(frame, 0, frame.Length);
                        if (!_authed || frame.Length < 4 + 1 + 1 + 4 + 16 + 16 + 8)
                        {
                            Log.Error("V2", "bad encrypted frame");
                            conn.Socket.Dispose();
                            return;
                        }

                        var seq = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(6, 4));
                        if (seq != _expectedClientSeq)
                        {
                            Log.Error("V2", $"encrypted sequence mismatch expected={_expectedClientSeq} got={seq}");
                            conn.Socket.Dispose();
                            return;
                        }
                        var tagOffset = frame.Length - 8;
                        var expectedTag = V2Keys.HmacSha1(_keys.RequestHmacKey, frame.AsSpan(0, tagOffset).ToArray());
                        if (!CryptographicOperations.FixedTimeEquals(frame.AsSpan(tagOffset, 8), expectedTag.AsSpan(0, 8)))
                        {
                            Log.Error("V2", "encrypted frame HMAC mismatch");
                            conn.Socket.Dispose();
                            return;
                        }
                        _expectedClientSeq++;

                        var seed = frame.AsSpan(10, 16).ToArray();
                        var cipherLength = tagOffset - 26;
                        if (cipherLength <= 0 || cipherLength % 16 != 0)
                        {
                            Log.Error("V2", $"invalid encrypted payload length={cipherLength}");
                            conn.Socket.Dispose();
                            return;
                        }
                        var enc = frame.AsSpan(26, cipherLength).ToArray();
                        var dec = V2Keys.AesCbc(enc, seed, _keys.DecryptKey, encrypt: false);

                        using var ms = new MemoryStream(dec);
                        using var br = new BinaryReader(ms);
                        var innerLength = br.ReadUInt32();
                        var innerType = br.ReadByte();
                        if (innerType != 0x86 || innerLength > ms.Length - ms.Position || innerLength < 2)
                        {
                            Log.Error("V2", $"invalid inner message type={innerType:X2} length={innerLength}");
                            conn.Socket.Dispose();
                            return;
                        }
                        var serviceId = br.ReadByte();
                        var serviceData = br.ReadBytes((int)innerLength - 1);
                        V2Services.Dispatch(conn, this, _store, serviceId, serviceData);
                        Compact(_pending);
                        continue;
                    }
                }

                Log.Error("V2", $"unknown frame size={size} magic={magic:X2}");
                _pending.Position = start + 4 + size;
                Compact(_pending);
            }
        }
        catch (Exception ex)
        {
            Log.Error("V2", ex.ToString());
        }
    }

    public void SendServiceReply(TcpConnection conn, byte[] body)
    {
        using var encBuf = new MemoryStream();
        using (var bw = new BinaryWriter(encBuf))
        {
            bw.Write((uint)body.Length);
            bw.Write((byte)1);
            bw.Write(body);
        }

        var aligned = encBuf.ToArray();
        var size = (~15) & (aligned.Length + 15);
        Array.Resize(ref aligned, size);

        var seed = Encoding.GetEncoding("ISO-8859-1").GetBytes(
            "\x5E\xED\x5E\xED\x5E\xED\x5E\xED\x5E\xED\x5E\xED\x5E\xED\x5E\xED");
        var encData = V2Keys.AesCbc(aligned, seed, _keys.EncryptKey, encrypt: true);

        _msgCount++;
        using var resp = new MemoryStream();
        using (var rw = new BinaryWriter(resp))
        {
            rw.Write(30 + encData.Length);
            rw.Write((byte)0xAB);
            rw.Write((byte)0x85);
            rw.Write(_msgCount);
            rw.Write(seed);
            rw.Write(encData);
        }

        var soFar = resp.ToArray();
        var hash = V2Keys.HmacSha1(_keys.HmacKey, soFar);
        Array.Resize(ref hash, 8);

        using var final = new MemoryStream();
        using (var fw = new BinaryWriter(final))
        {
            fw.Write(30 + encData.Length);
            fw.Write((byte)0xAB);
            fw.Write((byte)0x85);
            fw.Write(_msgCount);
            fw.Write(seed);
            fw.Write(encData);
            fw.Write(hash);
        }
        conn.Send(final.ToArray());
    }

    private static void SendAuthError(TcpConnection conn, uint error)
    {
        var response = new byte[10];
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(0, 4), 6);
        response[4] = 0xAB;
        response[5] = 0x84;
        BinaryPrimitives.WriteUInt32LittleEndian(response.AsSpan(6, 4), error);
        conn.Send(response);
    }

    public void SendEmptyOk(TcpConnection conn, byte taskId)
        => V2Services.ReplyOk(conn, this, taskId);

    private static void Compact(MemoryStream ms)
    {
        var left = (int)(ms.Length - ms.Position);
        if (left <= 0) { ms.SetLength(0); ms.Position = 0; return; }
        var buf = new byte[left];
        _ = ms.Read(buf, 0, left);
        ms.SetLength(0);
        ms.Write(buf, 0, buf.Length);
        ms.Position = 0;
    }
}
