using System;
using System.Threading;
using ExitGames.Client.Photon;

namespace PhotonHandshake
{
    /// <summary>
    /// 用游戏自带的 Photon3Unity3D.dll 当真实客户端，连我们写的 PhotonLite 服务端。
    /// 这是唯一可信的验证方式：客户端库怎么判包、怎么转状态，全按它自己的实现走。
    /// </summary>
    internal sealed class TestListener : IPhotonPeerListener
    {
        public bool Connected;
        public bool Failed;
        public string LastStatus = "";

        public void DebugReturn(DebugLevel level, string message)
        {
            Console.WriteLine("  [peer:" + level + "] " + message);
        }

        public void OnOperationResponse(OperationResponse r)
        {
            Console.WriteLine("  [peer] OnOperationResponse op=" + r.OperationCode + " rc=" + r.ReturnCode);
        }

        public void OnStatusChanged(StatusCode status)
        {
            LastStatus = status.ToString();
            Console.WriteLine("  [peer] OnStatusChanged = " + status);
            if (status == StatusCode.Connect) Connected = true;
            if (status == StatusCode.ExceptionOnConnect || status == StatusCode.Disconnect) Failed = true;
        }

        public void OnEvent(EventData e)
        {
            Console.WriteLine("  [peer] OnEvent code=" + e.Code);
        }

        internal static class Program
        {
            private static int Main(string[] args)
            {
                string addr = args.Length > 0 ? args[0] : "127.0.0.1:5055";
                string app = args.Length > 1 ? args[1] : "TheEscapists2";
                int seconds = args.Length > 2 ? int.Parse(args[2]) : 6;

                Console.WriteLine("== PhotonHandshake: 用真实 Photon3Unity3D 连接 " + addr + " app=" + app + " ==");
                var listener = new TestListener();
                var peer = new PhotonPeer(listener, ConnectionProtocol.Udp);

                bool ok = peer.Connect(addr, app);
                Console.WriteLine("peer.Connect() -> " + ok);

                var end = DateTime.UtcNow.AddSeconds(seconds);
                int ticks = 0;
                while (DateTime.UtcNow < end)
                {
                    peer.Service();
                    ticks++;
                    Thread.Sleep(30);
                }

                Console.WriteLine();
                Console.WriteLine("service 次数 = " + ticks);
                Console.WriteLine("最终状态     = " + listener.LastStatus);
                Console.WriteLine("结果         = " + (listener.Connected ? "CONNECTED" : (listener.Failed ? "FAILED" : "TIMEOUT")));
                Console.WriteLine("PeerState    = " + peer.PeerState);
                try { peer.Disconnect(); } catch { }
                return listener.Connected ? 0 : 1;
            }
        }
    }
}