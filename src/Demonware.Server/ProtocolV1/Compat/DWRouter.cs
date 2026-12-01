using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Net.Sockets;
using System.Threading;
using System.Net;
using System.IO;
using Demonware.Server.Modules.Http;

namespace DWServer
{
    public class DWRouter
    {
        public static DashboardState? AdminDashboard { get; set; }
        public static void OnStart()
        {
            Connections = new Dictionary<ulong, string>();
            ConnectionsReverse = new Dictionary<string, ulong>();
            CIDToUser = new Dictionary<string, int>();
            CIDToName = new Dictionary<string, string>();
            CIDToTitle = new Dictionary<string, TitleID>();
        }

        private class PerfState
        {
            public int Min { get; set; }
            public int Max { get; set; }

            public void Add(int time)
            {
                if (time < Min || Min == 0)
                {
                    Min = time;
                }

                if (time > Max)
                {
                    Max = time;
                }
            }
        }

        private static Dictionary<int, PerfState> _states = new Dictionary<int, PerfState>();

        private static PerfState GetPerfState(int type)
        {
            if (!_states.ContainsKey(type))
            {
                _states.Add(type, new PerfState());
            }

            return _states[type];
        }

        private int _bytesRead = 0;
        private int _totalBytes = 0;
        private MemoryStream _messageBuffer;
        private byte _messageType = 0;
        private bool _encrypted = false;
        private uint _iv = 0;

        public void handlePacket(MessageData data)
        {
            var buffer = data.Get<byte[]>("data");
            var source = data.Get<EndPoint>("source");

            var stream = new MemoryStream(buffer);
            var reader = new BinaryReader(stream);

            var time = data.Get<DateTime>("time");
            var delay = (DateTime.Now - time).TotalMilliseconds;
            var delay2 = DateTime.Now;

            try
            {
                while (stream.Position < stream.Length)
                {
                    var origin = 0;
                    var len = 0;

                    if (_bytesRead == 0)
                    {
                        _totalBytes = 0;
                        try
                        {
                            _totalBytes = reader.ReadInt32();
                        }
                        catch
                        {
                            _totalBytes = 0;
                        }

                        //Log.Info("GOT A PACKET OF SIZE " + _totalBytes.ToString("X"));

                        // IW6 onConnect probe: raw [u32=200][u32 peerTieTag] (8 bytes total).
                        // helpDW replies with unencrypted message type 4 + connection id u64.
                        // Without this, m_lobbyConnectionEstablished stays false → never online.
                        if (_totalBytes == 0xC8)
                        {
                            try
                            {
                                if (stream.Position + 4 <= stream.Length)
                                    reader.ReadBytes(4); // discard PeerTieTag
                            }
                            catch { }

                            // Wire: u32 size(=10) | u8 crypt=0 | u8 type=4 | u64 connectionId
                            // No DEADBEEF — that is only for encrypted service replies.
                            var connId = BitConverter.GetBytes(0x00000000000000FDUL);
                            var reply = new byte[4 + 1 + 1 + 8];
                            Array.Copy(BitConverter.GetBytes(10), 0, reply, 0, 4);
                            reply[4] = 0;
                            reply[5] = 4;
                            Array.Copy(connId, 0, reply, 6, 8);

                            var outMsg = new MessageData("none");
                            outMsg["data"] = reply;
                            outMsg["cid"] = data.Get<string>("cid");
                            TCPHandler.Net_TcpSend(outMsg);
                            Log.Info("LSG connection-id (type 4) sent cid=" + data.Get<string>("cid"));

                            _totalBytes = 0;
                            _bytesRead = 0;
                            continue;
                        }

                        if (_totalBytes > (256 * 1024))
                        {
                            Log.Error("LENGTH IS XBOX");
                            break;
                        }

                        if (_totalBytes == 0 || _totalBytes < 0)
                        {
                            //TCPHandler.sendPacket(message, client);
                            MessageData packet = new MessageData("none");
                            packet["data"] = new byte[4];
                            packet["cid"] = data.Get<string>("cid");
                            TCPHandler.Net_TcpSend(packet);
                            continue;
                        }

                        _messageBuffer = new MemoryStream();

                        origin += 4;
                        len -= 4;
                    }

                    len += Math.Min((buffer.Length - (int)stream.Position), (_totalBytes - _bytesRead));

                    var newBytes = reader.ReadBytes(len);
                    _messageBuffer.Write(newBytes, 0, len);
                    _bytesRead += len;

                    if (_bytesRead > _totalBytes)
                    {
                        //Debugger.Break();
                    }

                    if (_bytesRead >= _totalBytes)
                    {
                        _bytesRead = 0;
                        _messageBuffer.Position = 0;

                        var breader = new BinaryReader(_messageBuffer);

                        _totalBytes--;
                        var pdtype = breader.ReadByte();
                        var encrypted = (pdtype == 1); // can be 0, 1 and 0xFF
                        var ptype = 0xFF;
                        byte[] pdata = null;

                        if (pdtype == 0xFF)
                        {
                            // TODO: handle this one
                            Log.Debug("Got a 0xFF pdtype!");
                            //return;
                            continue;
                        }
                        var initTime = DateTime.Now;

                        if (!encrypted)
                        {
                            ptype = breader.ReadByte();
                            _totalBytes -= 1;

                            pdata = breader.ReadBytes(_totalBytes);
                        }
                        else
                        {
                            try
                            {
                                var key = GetGlobalKey(data);
                                if (!HasGlobalKey(data))
                                    Log.Debug("decrypt without session key for " + data.Get<string>("cid") + " — expect garbage");
                                var iv = DWCrypto.CalculateInitialVector(breader.ReadUInt32());
                                var edata = breader.ReadBytes(_totalBytes - 4);
                                var ddata = DWCrypto.Decrypt(iv, key, edata);

                                var dstream = new MemoryStream(ddata);
                                var dreader = new BinaryReader(dstream);

                                // TODO: find out why this hash isn't just truncated SHA-1
                                var hash = dreader.ReadUInt32();

                                ptype = dreader.ReadByte();
                                pdata = dreader.ReadBytes((int)(dstream.Length - 5));

                                dreader.Close();
                                dstream.Close();

                            }
                            catch { }

                        }
                        var initTime2 = DateTime.Now;
                        var delay3 = (DateTime.Now - delay2).TotalMilliseconds;
                        //Log.Debug("Received a " + _totalBytes + " byte packet (type " + ptype + ") from DemonWare - delay " + delay + "ms. delay after reading " + delay3 + "ms.");
                        /*
                        var message = Messages.NewMessage("dw.packet-received");
                        message["data"] = pdata;
                        message["type"] = ptype;
                        message["crypt"] = encrypted;
                        message["source"] = source;
                        message["cid"] = data["cid"];
                        message["delay"] = delay;
                        message["time"] = DateTime.Now;
                        message.SendNow();
                        */
                        MessageData message = new MessageData("none");
                        message["data"] = pdata;
                        message["type"] = ptype;
                        message["crypt"] = encrypted;
                        message["source"] = source;
                        message["cid"] = data["cid"];
                        message["ci"] = data["ci"];
                        message["delay"] = delay;
                        message["time"] = DateTime.Now;
                        var taskId = pdata is { Length: > 1 } && pdata[0] == 3
                            ? pdata[1]
                            : pdata is { Length: > 0 } ? pdata[0] : (byte)0;
                        AdminDashboard?.RecordGameTask(data.Get<string>("cid") ?? "?", "V1", $"Service {ptype}", taskId);
                        redirectPacket(message);

                        /*var msec = (int)((DateTime.Now - initTime).TotalMilliseconds);
                        var state = GetPerfState(ptype);
                        state.Add(msec);

                        msec = (int)((DateTime.Now - initTime2).TotalMilliseconds);
                        var state2 = GetPerfState(ptype + 1000);
                        state2.Add(msec);

                        Log.Debug("service " + ptype + " min " + state.Min + "/" + state2.Min + " max " + state.Max + "/" + state2.Max);*/
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex.ToString());

                // disconnect to prevent further pollution of system
                TCPHandler.ForceDisconnect(data);
            }

            reader.Close();
        }

        private void redirectPacket(MessageData data)
        {
            data.Arguments["handled"] = false;

            var type = data.Get<int>("type");
            var crypt = data.Get<bool>("crypt");
            try
            {
                // Only services that DWServer-master classic router actually handles.
                // Anything else → SoftOk (see catch-all / SoftOk stubs below).
                if (!crypt && (type == 28 || type == 12 || type == 26))
                {
                    DWAuther.DW_PacketReceived(data);
                }
                if (crypt && type == 28)
                {
                    DWGroups.DW_PacketReceived(data);
                }
                if (type == 7)
                {
                    DWLobby.DW_PacketReceived(data);
                }
                if (type == 6)
                {
                    DWMessaging.DW_PacketReceived(data);
                }
                if (type == 21)
                {
                    DWMatch.DW_PacketReceived(data);
                }
                if (type == 18)
                {
                    DWBandwidth.DW_PacketReceived(data);
                }
                // DWServer: type 10 real storage; 23 counter via storage path
                if (type == 10)
                {
                    DWStorage.DW_PacketReceived(data);
                }
                if (type == 23)
                {
                    DWCounter.DW_PacketReceived(data);
                }
                if (type == 12 && crypt)
                {
                    DWTitles.DW_PacketReceived(data);
                }
                if (type == 8)
                {
                    DWProfiles.DW_PacketReceived(data);
                }
                if (type == 27)
                {
                    DWDML.DW_PacketReceived(data);
                }
                if (type == 38)
                {
                    DWAnticheat.DW_PacketReceived(data);
                }
                if (type == 86)
                {
                    DWRelay.DW_PacketReceived(data);
                }
                if (type == 67)
                {
                    DWEventLog.DW_PacketReceived(data);
                }
                // These service handlers are also used by the IW5 client paths in
                // the recovered source. Keep them behind encrypted lobby packets;
                // their handlers validate service IDs and payloads themselves.
                if (crypt && (type == 4 || type == 19))
                {
                    DWStats.DW_PacketReceived(data);
                }
                if (crypt && type == 29)
                {
                    DWMail.DW_PacketReceived(data);
                }
                if (crypt && type == 50)
                {
                    DWContentStreaming.DW_PacketReceived(data);
                }
                if (crypt && type == 52)
                {
                    DWTags.DW_PacketReceived(data);
                }
                if (crypt && type == 68)
                {
                    DWRichPresence.DW_PacketReceived(data);
                }
                if (crypt && type == 15)
                {
                    DWKeyArchive.DW_PacketReceived(data);
                }
                if (crypt && type == 36)
                {
                    DWFacebook.DW_PacketReceived(data);
                }
                // Unknown service types still receive the v1 SoftOk response.
                if (crypt && !IsImplementedService(type, crypt) && !data.Get<bool>("handled"))
                {
                    Log.Info(string.Format("stub svc type={0} — SoftOk (not in DWServer)", type));
                    SoftOk(data, GetMessage(data), PeekTaskId(data));
                }
            }
            catch (Exception e)
            {
                Log.Error("Exception: " + e.ToString());
            }

            try
            {
                if (crypt && !data.Get<bool>("handled"))
                {
                    // Unknown task inside a DWServer service, or any miss — SoftOk
                    // (DWServer Unknown/error=2 hangs IW6; SoftOk matches helpDW C++ create_reply)
                    var bytes = data.Get<byte[]>("data");
                    var len = bytes == null ? 0 : bytes.Length;
                    var first = (bytes != null && bytes.Length > 0) ? bytes[0] : (byte)0;
                    Log.Info(string.Format("unhandled svc type={0} len={1} first=0x{2:X2} — SoftOk", type, len, first));
                    SoftOk(data, GetMessage(data), PeekTaskId(data));
                }
            }
            catch
            {
                Log.Error("UNKNOWN FAILED, THIS CONNECTION CAN BE CONSIDERED DEAD.");
                TCPHandler.ForceDisconnect(data);
            }

        }

        /// <summary>
        /// Service types routed to an implemented v1 handler.
        /// </summary>
        private static bool IsImplementedService(int type, bool crypt)
        {
            if (!crypt && (type == 28 || type == 12 || type == 26)) return true;
            if (type == 7) return true;
            if (type == 6 || type == 21 || type == 18 || type == 10 || type == 23) return true;
            if (type == 12 && crypt) return true;
            if (type == 8 || type == 27 || type == 38 || type == 86 || type == 67) return true;
            if (type == 4 || type == 15 || type == 19 || type == 29 || type == 36 || type == 50 || type == 52 || type == 68) return true;
            if (crypt && type == 28) return true; // groups
            return false;
        }

        private static byte PeekTaskId(MessageData data)
        {
            try
            {
                var bytes = data.Get<byte[]>("data");
                if (bytes == null || bytes.Length < 1) return 1;
                if (bytes[0] == 3 && bytes.Length >= 2) return bytes[1];
                return bytes[0];
            }
            catch { return 1; }
        }

        /// <summary>
        /// Explicit unknown — SoftOk (not BD error 2). User policy: anything not
        /// handled like DWServer success path gets SoftOk.
        /// </summary>
        public static void Unknown(MessageData data, DWMessage packet)
        {
            SoftOk(data, packet, PeekTaskId(data));
        }

        /// <summary>Empty success so the client remote-task does not hang forever.</summary>
        public static void TraceService(string service, MessageData data)
        {
            try
            {
                var type = data.Get<int>("type");
                var crypt = data.Get<bool>("crypt");
                var cid = data.Get<string>("cid") ?? "?";
                var bytes = data.Get<byte[]>("data");
                var len = bytes == null ? 0 : bytes.Length;
                Log.Info(string.Format("svc={0} type={1} crypt={2} len={3} cid={4}", service, type, crypt, len, cid));
            }
            catch (Exception e)
            {
                Log.Debug("TraceService " + service + ": " + e.Message);
            }
        }

        public static void SoftOk(MessageData data, DWMessage packet, byte taskId = 1)
        {
            try
            {
                var reply = packet.MakeReply(1, false);
                reply.ByteBuffer.Write(0x8000000000000001UL);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write(taskId);
                reply.ByteBuffer.Write((uint)0);
                reply.ByteBuffer.Write((uint)0);
                reply.Send(true);
                data.Arguments["handled"] = true;
            }
            catch (Exception e)
            {
                Log.Debug("SoftOk failed: " + e.Message);
            }
        }

        public static bool HasGlobalKey(MessageData data)
        {
            EnsureKeyForConnection(data);
            var cid = data.Get<string>("cid");
            return _keys.ContainsKey(cid) && _keys[cid] != null && _keys[cid].Length == 24
                   && !IsZeroKey(_keys[cid]);
        }

        public static DWMessage GetMessage(MessageData data)
        {
            return new DWMessage() { Data = data, ByteBuffer = new DWByteBuffer(data.Get<byte[]>("data")), BitBuffer = new DWBitBuffer(data.Get<byte[]>("data")), Buffer = data.Get<byte[]>("data") };
        }

        public static void Net_TcpDisconnected(MessageData data)
        {
            var cid = data.Get<string>("cid");
            _keys.Remove(cid);
            CIDToUser.Remove(cid);
            CIDToName.Remove(cid);
            CIDToTitle.Remove(cid);

            if (ConnectionsReverse.ContainsKey(cid))
            {
                Connections.Remove(ConnectionsReverse[cid]);
            }

            ConnectionsReverse.Remove(cid);
            // Keep _keysByIp — auth conn may close while lobby conn still needs the key.
        }

        private static Dictionary<string, byte[]> _keys = new Dictionary<string, byte[]>();
        // Auth and lobby are often different TCP ports on the same client IP.
        private static readonly Dictionary<string, byte[]> _keysByIp = new Dictionary<string, byte[]>();
        private class IpIdentity
        {
            public ulong OnlineId;
            public int UserId;
            public string Name;
            public TitleID Title;
        }
        private static readonly Dictionary<string, IpIdentity> _identityByIp = new Dictionary<string, IpIdentity>();
        private static readonly object _keyGate = new object();

        private static string IpOf(string cid)
        {
            if (string.IsNullOrEmpty(cid)) return "";
            var idx = cid.LastIndexOf(':');
            return idx > 0 ? cid.Substring(0, idx) : cid;
        }

        private static bool IsZeroKey(byte[] key)
        {
            if (key == null || key.Length != 24) return true;
            for (int i = 0; i < key.Length; i++)
                if (key[i] != 0) return false;
            return true;
        }

        /// <summary>
        /// If this TCP connection has no key yet, inherit the latest auth key for the same IP
        /// (client opens auth on :A then lobby on :B with the ticket key).
        /// </summary>
        public static void EnsureKeyForConnection(MessageData data)
        {
            var cid = data.Get<string>("cid");
            if (string.IsNullOrEmpty(cid)) return;

            lock (_keyGate)
            {
                var ip = IpOf(cid);
                var hadKey = _keys.ContainsKey(cid) && !IsZeroKey(_keys[cid]);

                if (!hadKey)
                {
                    byte[] inherited;
                    if (!string.IsNullOrEmpty(ip) && _keysByIp.TryGetValue(ip, out inherited) && !IsZeroKey(inherited))
                    {
                        _keys[cid] = (byte[])inherited.Clone();
                        Log.Info(string.Format("inherited session key {0} <- ip {1}", cid, ip));
                    }
                }

                // Always (re)apply identity for lobby conn from IP stash / sibling cid
                IpIdentity ident;
                if (!string.IsNullOrEmpty(ip) && _identityByIp.TryGetValue(ip, out ident))
                {
                    if (!ConnectionsReverse.ContainsKey(cid) || ConnectionsReverse[cid] == 0)
                    {
                        ConnectionsReverse[cid] = ident.OnlineId;
                        Connections[ident.OnlineId] = cid;
                    }
                    if (!CIDToUser.ContainsKey(cid)) CIDToUser[cid] = ident.UserId;
                    if (!CIDToName.ContainsKey(cid)) CIDToName[cid] = ident.Name ?? "Player";
                    if (!CIDToTitle.ContainsKey(cid)) CIDToTitle[cid] = ident.Title;
                }
                else
                {
                    foreach (var other in new List<string>(_keys.Keys))
                    {
                        if (other == cid || IpOf(other) != ip) continue;
                        if (ConnectionsReverse.ContainsKey(other) && !ConnectionsReverse.ContainsKey(cid))
                        {
                            var id = ConnectionsReverse[other];
                            ConnectionsReverse[cid] = id;
                            Connections[id] = cid;
                        }
                        if (CIDToUser.ContainsKey(other) && !CIDToUser.ContainsKey(cid))
                            CIDToUser[cid] = CIDToUser[other];
                        if (CIDToName.ContainsKey(other) && !CIDToName.ContainsKey(cid))
                            CIDToName[cid] = CIDToName[other];
                        if (CIDToTitle.ContainsKey(other) && !CIDToTitle.ContainsKey(cid))
                            CIDToTitle[cid] = CIDToTitle[other];
                        break;
                    }
                }
            }
        }

        public static void RememberIdentity(MessageData data, ulong onlineId, int userId, string name, TitleID title)
        {
            var cid = data.Get<string>("cid");
            var ip = IpOf(cid);
            lock (_keyGate)
            {
                if (onlineId != 0)
                {
                    Connections[onlineId] = cid;
                    ConnectionsReverse[cid] = onlineId;
                }
                CIDToUser[cid] = userId;
                CIDToName[cid] = name ?? "Player";
                CIDToTitle[cid] = title;
                if (!string.IsNullOrEmpty(ip))
                {
                    _identityByIp[ip] = new IpIdentity
                    {
                        OnlineId = onlineId,
                        UserId = userId,
                        Name = name ?? "Player",
                        Title = title
                    };
                }
            }
            Log.Debug(string.Format("identity cid={0} online={1:X} user={2} name={3}", cid, onlineId, unchecked((uint)userId), name));
        }

        public static byte[] GetGlobalKey(MessageData data)
        {
            EnsureKeyForConnection(data);
            var cid = data.Get<string>("cid");

            lock (_keyGate)
            {
                if (_keys.ContainsKey(cid))
                    return _keys[cid];
            }

            return new byte[24];
        }

        public static void SetGlobalKey(MessageData data, byte[] key)
        {
            if (key == null || key.Length != 24)
                return;

            var cid = data.Get<string>("cid");
            var ip = IpOf(cid);

            lock (_keyGate)
            {
                _keys[cid] = key;
                if (!string.IsNullOrEmpty(ip))
                    _keysByIp[ip] = (byte[])key.Clone();
            }

            Log.Debug(string.Format("session key set cid={0} ip={1}", cid, ip));
        }

        public static ulong GetIDForData(MessageData data)
        {
            // Lobby TCP conn inherits online-id from auth via IP — must run before lookup.
            EnsureKeyForConnection(data);
            var cid = data.Get<string>("cid");

            if (!ConnectionsReverse.ContainsKey(cid))
            {
                return 0;
            }

            return ConnectionsReverse[cid];
        }

        public static TitleID GetTitleIDForData(MessageData data)
        {
            var cid = data.Get<string>("cid");

            if (!CIDToTitle.ContainsKey(cid))
            {
                return TitleID.T5;
            }

            return CIDToTitle[cid];
        }

        public static Dictionary<ulong, string> Connections { get; set; }
        public static Dictionary<string, ulong> ConnectionsReverse { get; set; }
        public static Dictionary<string, int> CIDToUser { get; set; }
        public static Dictionary<string, string> CIDToName { get; set; }
        public static Dictionary<string, TitleID> CIDToTitle { get; set; }

    }

    public enum TitleID
    {
        T5 = 18301,
        IW5 = 18409,
        /// <summary>Call of Duty: Ghosts (IW6) — accept client-sent title IDs mapped here.</summary>
        IW6 = unchecked((int)0x415608C0)
    }

    public class DWMessage
    {
        public MessageData Data { get; set; }
        public DWBitBuffer BitBuffer { get; set; }
        public DWByteBuffer ByteBuffer { get; set; }
        public byte[] Buffer { get; set; }

        public DWMessage MakeReply(byte type, bool isBit)
        {
            var buf = new byte[8192]; // knackebrot DWServer — Array.Resize grows when needed
            Data.Arguments["type"] = (int)type;

            var message = new DWMessage();
            message.Data = Data;
            message.Buffer = buf;

            if (isBit)
            {
                message.BitBuffer = new DWBitBuffer(buf);
            }
            else
            {
                message.ByteBuffer = new DWByteBuffer(buf);
                message.ByteBuffer.Write(new byte[] { 0xef, 0xbe, 0xad, 0xde, type });
            }

            return message;
        }

        public DWMessage MakeReply(byte type, bool isBit, string cid)
        {
            var buf = new byte[0]; // this will actually be messed up due to Array.Resize later on

            var message = new DWMessage();
            message.Data = new MessageData("none");
            message.Data.Arguments["type"] = (int)type;
            message.Data.Arguments["cid"] = cid;
            message.Buffer = buf;

            if (isBit)
            {
                message.BitBuffer = new DWBitBuffer(buf);
            }
            else
            {
                message.ByteBuffer = new DWByteBuffer(buf);
                message.ByteBuffer.Write(new byte[] { 0xef, 0xbe, 0xad, 0xde, type });
            }

            return message;
        }

        public void Send(bool encrypted)
        {
            // Plaintext = WrittenLength only (not unused MakeReply capacity).
            // helpDW encrypted_reply: [size][crypt=1][seed][3DES( 8-aligned(deadbeef|type|body) )].
            byte[] buffer;
            if (BitBuffer != null)
            {
                buffer = BitBuffer.Bytes;
            }
            else
            {
                var full = ByteBuffer.Bytes;
                var len = ByteBuffer.WrittenLength;
                if (len <= 0)
                    buffer = Array.Empty<byte>();
                else if (len < full.Length)
                {
                    buffer = new byte[len];
                    Array.Copy(full, 0, buffer, 0, len);
                }
                else
                {
                    buffer = full;
                }
            }

            byte[] array;

            if (!encrypted)
            {
                array = new byte[buffer.Length + 6];
                Array.Copy(BitConverter.GetBytes(buffer.Length + 2), 0, array, 0, 4);
                array[4] = 0;
                array[5] = (byte)Data.Get<int>("type");
                Array.Copy(buffer, 0, array, 6, buffer.Length);
            }
            else
            {
                // Align plaintext to 8 before encrypt (helpDW: size = ~7 & (size + 7)).
                var plain = buffer;
                var align = (8 - (plain.Length & 7)) & 7;
                if (align != 0)
                {
                    var padded = new byte[plain.Length + align];
                    Array.Copy(plain, 0, padded, 0, plain.Length);
                    plain = padded;
                }

                var iv = DWCrypto.CalculateInitialVector(0x13371337);
                var key = DWRouter.GetGlobalKey(Data);
                var crypted = DWCrypto.Encrypt(iv, key, plain);

                // wire: u32 (1 + 4 + cryptLen), u8=1, u32 seed, ciphertext
                array = new byte[4 + 1 + 4 + crypted.Length];
                Array.Copy(BitConverter.GetBytes(1 + 4 + crypted.Length), 0, array, 0, 4);
                array[4] = 1;
                Array.Copy(BitConverter.GetBytes(0x13371337), 0, array, 5, 4);
                Array.Copy(crypted, 0, array, 9, crypted.Length);

                if (plain.Length >= 5)
                {
                    Log.Debug(string.Format(
                        "tcp reply plain={0}b crypt={1}b wire={2}b magic={3:X8} msgType={4}",
                        plain.Length, crypted.Length, array.Length,
                        BitConverter.ToUInt32(plain, 0), plain[4]));
                }
            }

            Data.Arguments["handled"] = true;
            if (!encrypted)
                Log.Debug(string.Format("tcp reply wire={0}b encrypted=False", array.Length));

            MessageData message = new MessageData("none");
            message["data"] = array;
            message["cid"] = Data["cid"];
            TCPHandler.Net_TcpSend(message);
        }
        //public DWByteBuffer ByteBuffer { get; set; }
    }
}


