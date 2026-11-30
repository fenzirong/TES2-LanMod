using System;
using System.IO;
using System.Reflection;
using System.Threading;

namespace LanModLoader
{
    /// <summary>
    /// 由 Cecil 注入到 Assembly-CSharp 的 &lt;Module&gt;::.cctor，
    /// 在程序集加载时被调用。此刻 Unity 引擎尚未初始化，
    /// 所以这里只起一个后台线程，等引擎起来后再加载 Core。
    /// 任何异常都必须吞掉 —— 否则游戏起不来。
    /// </summary>
    public static class Bootstrap
    {
        static readonly object _gate = new object();
        static bool _started;

        /// <summary>
        /// Unity 5.5 的 Mono 里 AppDomain.CurrentDomain.BaseDirectory 会返回 null，
        /// 这里按 exe 路径 / 当前目录 / 程序集位置 / TEMP 依次回退。
        /// </summary>
        static string ResolveBaseDir()
        {
            try
            {
                string[] argv = Environment.GetCommandLineArgs();
                if (argv != null && argv.Length > 0 && !string.IsNullOrEmpty(argv[0]))
                {
                    string d = Path.GetDirectoryName(argv[0]);
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
                }
            }
            catch { }
            try { string cwd = Directory.GetCurrentDirectory(); if (!string.IsNullOrEmpty(cwd)) return cwd; } catch { }
            try
            {
                string loc = System.Reflection.Assembly.GetExecutingAssembly().Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string d = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(d)) return d;
                }
            }
            catch { }
            return Path.GetTempPath();
        }

        static Action _tick;

        /// <summary>
        /// 注入到 GlobalStart::Update —— 每帧调用，运行在 Unity 主线程。
        /// 首次调用时启动初始化线程，之后把每帧转发给 Core.Tick（用于创建游戏内界面）。
        /// </summary>
        public static void Tick()
        {
            bool first = false;
            lock (_gate)
            {
                if (!_started) { _started = true; first = true; }
            }
            if (first) StartInitThread();

            Action t = _tick;
            if (t != null)
            {
                try { t(); } catch { }
            }
        }

        static void StartInitThread()
        {
            string dir = ResolveBaseDir();
            try
            {
                File.AppendAllText(Path.Combine(dir, "LanMod.log"),
                    "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] Tick 首次调用，启动初始化线程  baseDir=" + dir + Environment.NewLine);
            }
            catch { }

            try
            {
                var th = new Thread(Run);
                th.IsBackground = true;
                th.Name = "LanModLoader";
                th.Start();
            }
            catch (Exception e)
            {
                try { File.AppendAllText(Path.Combine(dir, "LanMod.log"), "线程启动失败: " + e + Environment.NewLine); } catch { }
            }
        }

        static void Run()
        {
            string baseDir = ResolveBaseDir();
            string log = Path.Combine(baseDir, "LanMod.log");
            try
            {
                Append(log, "=== LanModLoader 线程启动 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===");
                Append(log, "baseDir = " + baseDir);

                string managed = Path.Combine(baseDir, @"TheEscapists2_Data\Managed");
                if (!Directory.Exists(managed)) managed = baseDir;
                Append(log, "managed = " + managed);

                // 等引擎初始化（cctor 时机太早，Unity API 还不能用）
                Thread.Sleep(2500);

                string core = Path.Combine(managed, "TES2LanMod.Core.dll");
                if (!File.Exists(core))
                {
                    Append(log, "缺失 " + core);
                    return;
                }

                Assembly coreAsm = Assembly.LoadFrom(core);
                Append(log, "已加载 TES2LanMod.Core.dll");

                Type entry = coreAsm.GetType("TES2.LanMod.Core.Entry");
                if (entry == null)
                {
                    Append(log, "找不到 TES2.LanMod.Core.Entry");
                    return;
                }
                MethodInfo install = entry.GetMethod("Install", BindingFlags.Public | BindingFlags.Static);
                if (install == null)
                {
                    Append(log, "找不到 Entry.Install");
                    return;
                }
                install.Invoke(null, null);
                Append(log, "Entry.Install 已执行");

                MethodInfo tickMi = entry.GetMethod("Tick", BindingFlags.Public | BindingFlags.Static);
                if (tickMi != null)
                {
                    _tick = (Action)Delegate.CreateDelegate(typeof(Action), tickMi);
                    Append(log, "已接管 Entry.Tick（每帧驱动界面）");
                }
                else
                {
                    Append(log, "找不到 Entry.Tick");
                }
            }
            catch (Exception e)
            {
                Append(log, "!! " + e);
            }
        }

        static void Append(string path, string line)
        {
            try { File.AppendAllText(path, line + Environment.NewLine); } catch { }
        }
    }
}