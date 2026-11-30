using System;
using System.Threading;

namespace TES2.LanMod
{
    internal static class LoopbackTest
    {
        static int _fails;

        static void Check(string name, bool ok)
        {
            Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name);
            if (!ok) _fails++;
        }

        static int Main()
        {
            var log = new DelegateLog(
                delegate (string s) { Console.WriteLine("    [i] " + s); },
                delegate (string s) { Console.WriteLine("    [w] " + s); },
                delegate (string s) { Console.WriteLine("    [e] " + s); },
                delegate (string s) { });

            const int port = 47780;

            var host = new LanHost(log, "HostPC", "Centre_Perks", "Centre_Perks", 4);
            Check("主机启动", host.Start(port));

            var client = new LanClient(log);
            bool welcomed = false;
            ActorState[] snap = null;
            client.OnWelcome += delegate (string map) { welcomed = true; };
            client.OnSnapshot += delegate (ActorState[] s) { snap = s; };

            int cmdReceived = 0;
            byte cmdKind = 0;
            host.OnCmdReceived += delegate (int id, byte kind, byte[] body) { cmdReceived++; cmdKind = kind; };

            client.Connect("127.0.0.1", port, "ClientA");

            bool connected = false;
            for (int i = 0; i < 400; i++)
            {
                host.Tick();
                client.Tick();
                if (welcomed && client.Connected) { connected = true; break; }
                Thread.Sleep(10);
            }
            Check("握手 + Welcome", connected);
            Check("actorId 已分配", client.MyActorId > 0);

            host.BroadcastSnapshot(new[]
            {
                new ActorState { Id = 0, Name = "HostPC", X = 1.5f, Y = 2.5f, Z = 3.5f, Hp = 88f }
            });

            for (int i = 0; i < 300 && snap == null; i++)
            {
                host.Tick();
                client.Tick();
                Thread.Sleep(10);
            }
            Check("收到快照", snap != null && snap.Length == 1);
            if (snap != null && snap.Length == 1)
            {
                Check("快照数值正确", Math.Abs(snap[0].X - 1.5f) < 0.001f && Math.Abs(snap[0].Hp - 88f) < 0.001f);
            }

            client.SendCmd(7, new byte[] { 0xAA, 0xBB });
            for (int i = 0; i < 300 && cmdReceived == 0; i++)
            {
                host.Tick();
                client.Tick();
                Thread.Sleep(10);
            }
            Check("指令到达主机", cmdReceived == 1 && cmdKind == 7);

            // 断开
            client.Dispose();
            for (int i = 0; i < 100; i++) { host.Tick(); Thread.Sleep(10); }
            Check("主机感知客户端离线", host.PeerCount == 0);

            host.Dispose();

            Console.WriteLine();
            Console.WriteLine(_fails == 0 ? "== 全部通过 ==" : "== 失败 " + _fails + " 项 ==");
            return _fails == 0 ? 0 : 1;
        }
    }
}
