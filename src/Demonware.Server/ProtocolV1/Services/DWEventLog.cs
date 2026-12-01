using System;

namespace DWServer
{
    /// <summary>bdEventLog service 0x43 (67) — reference: task 1 recordEvent, task 2 recordEventBin</summary>
    public class DWEventLog
    {
        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdEventLog", data);
            if (data.Get<int>("type") != 67) return;
            var packet = DWRouter.GetMessage(data);
            byte call;
            if (!packet.ByteBuffer.TryReadTask(out call))
            {
                var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                Log.Debug("non-task frame in DWEventLog (first=0x" + first.ToString("X2") + ") — SoftOk");
                DWRouter.SoftOk(data, packet, 1);
                return;
            }

            
            Log.Info("  task=" + call);
            switch (call)
            {
                case 1:
                    // Not in DWServer classic (only task 2); SoftOk so boot does not hang
                    RecordEvent(data, packet);
                    break;
                case 2:
                    LogBinaryEvent(data, packet);
                    break;
                default:
                    // DWServer: no reply → SoftOk catch-all
                    break;
            }
        }

        private static void RecordEvent(MessageData mdata, DWMessage packet)
        {
            string ev = "";
            try { ev = packet.ByteBuffer.ReadString() ?? ""; } catch { }
            uint category = 0;
            try { category = packet.ByteBuffer.ReadUInt32(); } catch { }
            LocalStore.AppendEvent((int)category, System.Text.Encoding.UTF8.GetBytes(ev));
            Log.Debug("Logged event cat=" + category + " len=" + ev.Length);

            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)1);
            reply.ByteBuffer.Write((uint)1);
            reply.ByteBuffer.Write((uint)1);
            reply.ByteBuffer.Write((ulong)DateTime.UtcNow.Ticks);
            reply.Send(true);
            mdata.Arguments["handled"] = true;
        }

        private static void LogBinaryEvent(MessageData mdata, DWMessage packet)
        {
            var blob = packet.ByteBuffer.ReadBlob();
            var type = packet.ByteBuffer.ReadUInt32();
            LocalStore.AppendEvent((int)type, blob);
            Log.Debug("Logged binary event type " + type);

            // DWServer-master: reply subtype is (byte)8 (not task id 2).
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((byte)8);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
            mdata.Arguments["handled"] = true;
        }
    }
}