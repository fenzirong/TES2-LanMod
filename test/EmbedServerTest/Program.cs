using System;
using System.Threading;
using TES2.LanMod;

internal static class Program
{
    private static int Main(string[] args)
    {
        int port = args.Length > 0 ? int.Parse(args[0]) : 5070;
        int seconds = args.Length > 1 ? int.Parse(args[1]) : 40;

        var log = new DelegateLog(
            delegate (string s) { Console.WriteLine("    [srv] " + s); },
            delegate (string s) { Console.WriteLine("    [srv] " + s); },
            delegate (string s) { Console.WriteLine("    [srv:ERR] " + s); },
            delegate (string s) { });

        Console.WriteLine("== EmbedServerTest: 以插件同款方式启动内嵌服务端 udp/" + port + " ==");
        if (!PhotonLiteServer.Start(port, log, true))
        {
            Console.WriteLine("启动失败");
            return 1;
        }
        Console.WriteLine("running = " + PhotonLiteServer.Running + "  port = " + PhotonLiteServer.Port);

        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end) Thread.Sleep(200);

        PhotonLiteServer.Stop();
        Console.WriteLine("stopped, running = " + PhotonLiteServer.Running);
        return 0;
    }
}