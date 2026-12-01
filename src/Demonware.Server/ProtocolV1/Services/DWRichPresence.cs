using System;

namespace DWServer
{
    /// <summary>
    /// bdRichPresence service 0x44 (68) — NewDW setInfo(1) / getInfo(2) empty success.
    /// </summary>
    public static class DWRichPresence
    {
        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdRichPresence", data);
            if (data.Get<int>("type") != 68) return;

            try
            {
                var packet = DWRouter.GetMessage(data);
                byte call;
                if (!packet.ByteBuffer.TryReadTask(out call))
                {
                    var first = packet.ByteBuffer.RemainingBytes > 0 ? packet.ByteBuffer.PeekByte() : (byte)0;
                    Log.Debug("non-task frame in bdRichPresence (first=0x" + first.ToString("X2") + ") — SoftOk");
                    DWRouter.SoftOk(data, packet, 1);
                    return;
                }

                Log.Info("  task=" + call);
                // Consume optional payload (setInfo blob / getInfo ids) then empty-ok.
                try
                {
                    while (packet.ByteBuffer.RemainingBytes > 0)
                        packet.ByteBuffer.Read(1);
                }
                catch { }

                DWRouter.SoftOk(data, packet, call);
                data.Arguments["handled"] = true;
                Log.Debug("bdRichPresence SoftOk task=" + call);
            }
            catch (Exception e)
            {
                Log.Error("bdRichPresence: " + e.Message);
                try
                {
                    DWRouter.SoftOk(data, DWRouter.GetMessage(data), 1);
                    data.Arguments["handled"] = true;
                }
                catch { }
            }
        }
    }
}
