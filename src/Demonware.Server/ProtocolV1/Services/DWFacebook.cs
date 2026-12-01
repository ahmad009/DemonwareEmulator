using System;

namespace DWServer
{
    /// <summary>IW5 bdFacebook (service 36) task acknowledgements.</summary>
    public static class DWFacebook
    {
        public static void DW_PacketReceived(MessageData data)
        {
            DWRouter.TraceService("bdFacebook", data);
            if (data.Get<int>("type") != 36 || !data.Get<bool>("crypt")) return;

            var packet = DWRouter.GetMessage(data);
            if (!packet.ByteBuffer.TryReadTask(out var task))
            {
                DWRouter.SoftOk(data, packet, 1);
                data.Arguments["handled"] = true;
                return;
            }

            // IW5 uses registerAccount (1), getRegisteredAccounts (7),
            // uploadPhoto (10), and uploadVideo (12). The emulator has no
            // external Facebook account integration, but complete each remote
            // task successfully so the game can continue its optional flow.
            switch (task)
            {
                case 1:
                case 7:
                case 10:
                case 12:
                    ReplyEmpty(data, packet, task);
                    break;
                default:
                    ReplyEmpty(data, packet, task);
                    break;
            }
            Log.Debug(string.Format("bdFacebook task={0} acknowledged", task));
        }

        private static void ReplyEmpty(MessageData data, DWMessage packet, byte task)
        {
            var reply = packet.MakeReply(1, false);
            reply.ByteBuffer.Write(0x8000000000000001UL);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write(task);
            reply.ByteBuffer.Write((uint)0);
            reply.ByteBuffer.Write((uint)0);
            reply.Send(true);
            data.Arguments["handled"] = true;
        }
    }
}
