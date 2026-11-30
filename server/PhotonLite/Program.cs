using System;
using System.Threading;
using TES2.LanMod;

namespace PhotonLite
{
    /// <summary>
    /// PhotonLite 命令行入口（薄封装）。
    ///
    /// 协议实现全部在 src/PhotonServer/PhotonLiteServer.cs（与 BepInEx 插件共用同一份代码），
    /// 这里只负责：解析参数 → 启动 → 等 Ctrl+C → 优雅停止。
    ///
    /// 用法：
    ///   PhotonLite                 # 默认 udp/5055，详细日志
    ///   PhotonLite 5060            # 位置参数指定端口
    ///   PhotonLite --port 5060 --host 192.168.1.10 --quiet
    /// </summary>
    internal static class Program
    {
        const int DefaultPort = 5055;

        static int Main(string[] args)
        {
            int port = DefaultPort;
            string host = null;
            bool verbose = true;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--help" || a == "-h" || a == "/?")
                {
                    PrintUsage();
                    return 0;
                }
                if (a == "--quiet" || a == "-q")
                {
                    verbose = false;
                    continue;
                }
                if ((a == "--port" || a == "-p") && i + 1 < args.Length)
                {
                    if (!int.TryParse(args[++i], out port)) { Console.Error.WriteLine("--port 需要整数"); return 2; }
                    continue;
                }
                if (a == "--host" && i + 1 < args.Length)
                {
                    host = args[++i];
                    continue;
                }

                int positional;
                if (int.TryParse(a, out positional)) { port = positional; continue; }

                Console.Error.WriteLine("未知参数: " + a);
                PrintUsage();
                return 2;
            }

            if (port <= 0 || port > 65535) { Console.Error.WriteLine("端口非法: " + port); return 2; }

            var log = new DelegateLog(Console.WriteLine, Console.WriteLine, Console.Error.WriteLine, null);

            if (!PhotonLiteServer.Start(port, log, verbose, host))
            {
                Console.Error.WriteLine("启动失败（udp/" + port + " 可能被占用）");
                return 1;
            }

            Console.WriteLine("[PhotonLite] udp/" + port + " 已启动" +
                              (host != null ? "，广告地址 " + host : "") + "，Ctrl+C 退出");

            var stop = new ManualResetEvent(false);
            Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;      // 不让运行时直接掐断，走优雅停止
                stop.Set();
            };
            AppDomain.CurrentDomain.ProcessExit += delegate { stop.Set(); };

            stop.WaitOne();
            PhotonLiteServer.Stop();
            Console.WriteLine("[PhotonLite] 已停止");
            return 0;
        }

        static void PrintUsage()
        {
            Console.WriteLine("用法: PhotonLite [端口] [--port 端口] [--host IP] [--quiet]");
            Console.WriteLine("  端口            默认 " + DefaultPort);
            Console.WriteLine("  --host IP       认证响应 230 里广告的地址（默认自动探测本机 IPv4）");
            Console.WriteLine("  --quiet, -q     不打印每个数据包的 hexdump");
        }
    }
}
