// ============================================================================
//  TES2 LanMod Setup —— 单文件 Cecil 一键安装 / 卸载器（net472，Windows 自带运行时）
//
//  设计要点
//  ---------------------------------------------------------------------------
//  1. 100% 单文件：Mono.Cecil / LanModLoader.dll / TES2LanMod.Core.dll 三个载荷
//     全部以托管资源内嵌在本 exe 里，运行时按需从资源读进内存。
//  2. Mono.Cecil 不能等 CLR 去磁盘上找 —— 本 exe 旁边根本没有它。所以
//     Program.Main 第一件事就是挂 AppDomain.AssemblyResolve，把
//     Payload.Mono.Cecil.dll 以 Assembly.Load(byte[]) 的形式喂给 CLR。
//  3. 所有触碰 Mono.Cecil 类型的代码都关在 Patcher 这个独立类里，且方法统一
//     [MethodImpl(MethodImplOptions.NoInlining)]：保证 JIT 这些方法时
//     AssemblyResolve 早已就绪，绝不会抛 FileNotFoundException。
//  4. 注入点与 tools\InjectBootstrap 完全一致：
//         GlobalStart::Update() 的第 0 条指令前插入
//         call LanModLoader.Bootstrap::Tick()
//     幂等：先扫描 IL，已经存在该调用就跳过重新注入（且绝不动已有备份）。
//  5. 备份：首次注入前把原版 Assembly-CSharp.dll 复制为
//     Assembly-CSharp.dll.tes2lan.bak —— 已存在时永不覆盖。
//  6. 所有落盘都走 .tmp + File.Replace，避免半截文件把游戏搞坏。
//
//  用法
//  ---------------------------------------------------------------------------
//    TES2LanMod-Setup.exe                              交互式中文菜单
//    TES2LanMod-Setup.exe --install                    自动找游戏并安装/更新
//    TES2LanMod-Setup.exe --uninstall                  卸载并还原原版
//    TES2LanMod-Setup.exe --install --game "D:\...\The Escapists 2"
//    TES2LanMod-Setup.exe --install --whatif           只报告将要做什么，不落盘
//    TES2LanMod-Setup.exe --install --silent           无交互（脚本/CI 用）
// ============================================================================

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TES2LanMod.Setup
{
    // ---------------------------------------------------------------- 常量
    internal static class Consts
    {
        public const string InstallerVersion = "2.0.0";
        public const string ProductName = "TES2 LanMod";

        public const string ResCecil = "Payload.Mono.Cecil.dll";
        public const string ResLoader = "Payload.LanModLoader.dll";
        public const string ResCore = "Payload.TES2LanMod.Core.dll";

        public const string GameExe = "TheEscapists2.exe";
        public const string GameProcess = "TheEscapists2";
        public const string ManagedRel = @"TheEscapists2_Data\Managed";

        public const string AcsharpFile = "Assembly-CSharp.dll";
        public const string LoaderFile = "LanModLoader.dll";
        public const string CoreFile = "TES2LanMod.Core.dll";
        public const string ManifestFile = "tes2lanmod.manifest.json";
        public const string BackupExt = ".tes2lan.bak";
        public const string LegacyBackupExt = ".bak";

        public const string InjectType = "GlobalStart";
        public const string InjectMethod = "Update";
        public const string LoaderType = "LanModLoader.Bootstrap";
        public const string LoaderEntry = "Tick";

        // 退出码
        public const int ExitOk = 0;
        public const int ExitFail = 1;
        public const int ExitUsage = 2;
        public const int ExitBusy = 3;
    }

    // ---------------------------------------------------------------- 异常
    internal sealed class SetupException : Exception
    {
        public SetupException(string message) : base(message) { }
    }

    // ---------------------------------------------------------------- 参数
    internal sealed class Options
    {
        public bool Install;
        public bool Uninstall;
        public bool WhatIf;
        public bool Silent;
        public bool Help;
        public string GameDir;

        public static Options Parse(string[] args)
        {
            var o = new Options();
            if (args == null) return o;

            for (int i = 0; i < args.Length; i++)
            {
                string a = (args[i] ?? string.Empty).Trim();
                if (a.Length == 0) continue;

                switch (a.ToLowerInvariant())
                {
                    case "--install":
                    case "-i":
                    case "/install":
                        o.Install = true; break;
                    case "--uninstall":
                    case "-u":
                    case "/uninstall":
                        o.Uninstall = true; break;
                    case "--whatif":
                    case "--dry-run":
                    case "--dryrun":
                    case "-n":
                        o.WhatIf = true; break;
                    case "--silent":
                    case "-s":
                    case "--quiet":
                    case "--yes":
                        o.Silent = true; break;
                    case "--help":
                    case "-h":
                    case "/?":
                    case "/help":
                        o.Help = true; break;
                    case "--game":
                    case "--target":
                    case "--dir":
                    case "-g":
                        if (i + 1 < args.Length) { o.GameDir = args[++i]; }
                        else throw new SetupException("--game 后面要跟游戏目录路径。");
                        break;
                    default:
                        if (a.StartsWith("--game=", StringComparison.OrdinalIgnoreCase))
                        { o.GameDir = a.Substring("--game=".Length).Trim('"'); break; }
                        if (a.StartsWith("--target=", StringComparison.OrdinalIgnoreCase))
                        { o.GameDir = a.Substring("--target=".Length).Trim('"'); break; }
                        if (a.StartsWith("--dir=", StringComparison.OrdinalIgnoreCase))
                        { o.GameDir = a.Substring("--dir=".Length).Trim('"'); break; }
                        // 裸路径也接受
                        if (a.Length > 2 && (a[1] == ':' || a.StartsWith(@"\\")))
                        { o.GameDir = a.Trim('"'); break; }
                        throw new SetupException("看不懂的参数：" + a);
                }
            }
            return o;
        }
    }

    // ---------------------------------------------------------------- 控制台
    internal static class Ui
    {
        static readonly object Gate = new object();
        static bool _color = true;

        public static bool Silent { get; set; }

        static void Raw(string text, ConsoleColor color)
        {
            lock (Gate)
            {
                ConsoleColor old = Console.ForegroundColor;
                try { if (_color) Console.ForegroundColor = color; } catch { _color = false; }
                Console.WriteLine(text);
                try { if (_color) Console.ForegroundColor = old; } catch { }
            }
        }

        public static void Line(string text) { Raw(text, ConsoleColor.Gray); }
        public static void Blank() { Raw(string.Empty, ConsoleColor.Gray); }
        public static void Head(string text) { Raw(text, ConsoleColor.Cyan); }
        public static void Ok(string text) { Raw("  [成功] " + text, ConsoleColor.Green); }
        public static void Info(string text) { Raw("  [信息] " + text, ConsoleColor.Gray); }
        public static void Skip(string text) { Raw("  [跳过] " + text, ConsoleColor.DarkYellow); }
        public static void Warn(string text) { Raw("  [注意] " + text, ConsoleColor.Yellow); }
        public static void Err(string text) { Raw("  [错误] " + text, ConsoleColor.Red); }
        public static void Step(string text) { Raw("  → " + text, ConsoleColor.White); }

        public static void Banner()
        {
            Head("============================================================");
            Head("           TES2 LanMod  ·  局域网联机 Mod 安装器");
            Head("           版本 " + Consts.InstallerVersion + "   （单文件 / 无需额外运行时）");
            Head("============================================================");
        }
    }

    // ---------------------------------------------------------------- 入口
    internal static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
            try { Console.Title = "TES2 LanMod 安装器 " + Consts.InstallerVersion; } catch { }

            // 必须先挂解析器，之后任何 Mono.Cecil 类型才可能被加载成功。
            AppDomain.CurrentDomain.AssemblyResolve += OnAssemblyResolve;

            return Run(args);
        }

        /// <summary>
        /// 从自身资源里解析内嵌程序集（Mono.Cecil）。一旦解析过，CLR 会永久缓存。
        /// </summary>
        static Assembly OnAssemblyResolve(object sender, ResolveEventArgs e)
        {
            try
            {
                string name = e == null ? null : e.Name;
                if (string.IsNullOrEmpty(name)) return null;

                string simple = name;
                int comma = simple.IndexOf(',');
                if (comma > 0) simple = simple.Substring(0, comma);
                simple = simple.Trim();

                if (!string.Equals(simple, "Mono.Cecil", StringComparison.OrdinalIgnoreCase))
                    return null;

                byte[] bytes = Payload.Read(Consts.ResCecil);
                return bytes == null ? null : Assembly.Load(bytes);
            }
            catch
            {
                return null;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int Run(string[] args)
        {
            Options opt;
            try { opt = Options.Parse(args); }
            catch (SetupException ex)
            {
                Ui.Err(ex.Message);
                Ui.Line(string.Empty);
                ShowUsage();
                return Consts.ExitUsage;
            }

            Ui.Silent = opt.Silent;

            if (opt.Help)
            {
                Ui.Banner();
                Ui.Blank();
                ShowUsage();
                return Consts.ExitOk;
            }

            bool interactive = !opt.Install && !opt.Uninstall;

            try
            {
                if (interactive)
                {
                    Ui.Banner();
                    return RunMenu(opt);
                }

                if (!opt.Silent)
                {
                    Ui.Banner();
                    Ui.Blank();
                }

                if (opt.Uninstall) return Installer.Uninstall(opt);
                return Installer.Install(opt);
            }
            catch (SetupException ex)
            {
                Ui.Err(ex.Message);
                return Consts.ExitFail;
            }
            catch (Exception ex)
            {
                Ui.Err("未预期的失败：" + ex.GetType().Name + "：" + ex.Message);
                if (!opt.Silent) Ui.Line(ex.ToString());
                return Consts.ExitFail;
            }
        }

        static int RunMenu(Options opt)
        {
            while (true)
            {
                Ui.Blank();
                Ui.Head("  [1] 安装 / 更新局域网联机 Mod");
                Ui.Head("  [2] 卸载并还原原版");
                Ui.Head("  [3] 退出");
                Ui.Blank();
                Console.Write("  请选择 [1/2/3]：");

                string line;
                try { line = Console.ReadLine(); }
                catch { line = null; }
                if (line == null) line = "3";
                line = line.Trim();

                switch (line)
                {
                    case "1":
                        {
                            Ui.Blank();
                            Options o = Clone(opt); o.Install = true; o.Uninstall = false;
                            int rc = Installer.Install(o);
                            PauseIfInteractive();
                            return rc;
                        }
                    case "2":
                        {
                            Ui.Blank();
                            Options o = Clone(opt); o.Install = false; o.Uninstall = true;
                            int rc = Installer.Uninstall(o);
                            PauseIfInteractive();
                            return rc;
                        }
                    case "3":
                    case "":
                        Ui.Info("已退出。");
                        return Consts.ExitOk;
                    default:
                        Ui.Warn("输入无效，请输入 1、2 或 3。");
                        break;
                }
            }
        }

        static Options Clone(Options s)
        {
            return new Options
            {
                Install = s.Install,
                Uninstall = s.Uninstall,
                WhatIf = s.WhatIf,
                Silent = s.Silent,
                Help = s.Help,
                GameDir = s.GameDir
            };
        }

        static void PauseIfInteractive()
        {
            if (Ui.Silent) return;
            Ui.Blank();
            Console.Write("  按回车键退出……");
            try { Console.ReadLine(); } catch { }
        }

        static void ShowUsage()
        {
            Ui.Line("用法：");
            Ui.Line("  TES2LanMod-Setup.exe                          交互式中文菜单");
            Ui.Line("  TES2LanMod-Setup.exe --install                自动定位游戏并安装/更新");
            Ui.Line("  TES2LanMod-Setup.exe --uninstall              卸载并还原原版");
            Ui.Line("  TES2LanMod-Setup.exe --install --game <目录>  指定游戏根目录");
            Ui.Line("  TES2LanMod-Setup.exe --install --whatif       只检查并报告，不修改任何文件");
            Ui.Line("  TES2LanMod-Setup.exe --install --silent       静默模式（脚本用）");
            Ui.Blank();
            Ui.Line("退出码：0 成功 / 1 失败 / 2 参数错误 / 3 游戏正在运行");
        }
    }

    // ---------------------------------------------------------------- 载荷
    internal static class Payload
    {
        static readonly Dictionary<string, byte[]> Cache = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        /// <summary>按 LogicalName 从本 exe 的托管资源读取载荷字节。</summary>
        public static byte[] Read(string logicalName)
        {
            if (string.IsNullOrEmpty(logicalName)) return null;
            lock (Cache)
            {
                byte[] cached;
                if (Cache.TryGetValue(logicalName, out cached)) return cached;
            }

            Assembly self = typeof(Payload).Assembly;
            using (Stream s = self.GetManifestResourceStream(logicalName))
            {
                if (s == null) return null;
                byte[] buf = new byte[s.Length];
                int off = 0;
                while (off < buf.Length)
                {
                    int n = s.Read(buf, off, buf.Length - off);
                    if (n <= 0) break;
                    off += n;
                }
                lock (Cache) { Cache[logicalName] = buf; }
                return buf;
            }
        }

        public static byte[] Require(string logicalName, string desc)
        {
            byte[] b = Read(logicalName);
            if (b == null || b.Length == 0)
                throw new SetupException("安装器自身损坏：内嵌载荷 " + logicalName + "（" + desc +
                                         "）缺失。请重新获取 TES2LanMod-Setup.exe。");
            return b;
        }
    }

    // ---------------------------------------------------------------- 文件工具
    internal static class Fs
    {
        public static string Sha256File(string path)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                return ToHex(sha.ComputeHash(fs));
            }
        }

        public static string Sha256Bytes(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data));
            }
        }

        static string ToHex(byte[] hash)
        {
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>原子替换：先写 .tmp，再 File.Replace（失败则退化为删除+移动）。</summary>
        public static void AtomicReplace(string tmpPath, string targetPath)
        {
            string full = Path.GetFullPath(targetPath);
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                throw new SetupException("目标目录不存在：" + dir);

            if (!File.Exists(full))
            {
                File.Move(tmpPath, full);
                return;
            }

            try
            {
                File.Replace(tmpPath, full, null, true);
            }
            catch (Exception)
            {
                // 某些文件系统（网络盘 / 非 NTFS）不支持 Replace
                File.Delete(full);
                File.Move(tmpPath, full);
            }
        }

        public static void WriteAllBytesAtomic(string path, byte[] data)
        {
            string tmp = path + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            File.WriteAllBytes(tmp, data);
            AtomicReplace(tmp, path);
        }

        public static void CopyAtomic(string sourcePath, string targetPath)
        {
            string tmp = targetPath + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
            File.Copy(sourcePath, tmp, true);
            AtomicReplace(tmp, targetPath);
        }

        public static void TryDelete(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                FileAttributes attr = File.GetAttributes(path);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attr & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
            catch { }
        }

        public static string Nice(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
        }

        public static string Short(string hash, int n)
        {
            if (string.IsNullOrEmpty(hash)) return "";
            return hash.Length <= n * 2 ? hash : hash.Substring(0, n) + "..." + hash.Substring(hash.Length - n);
        }
    }

    // ---------------------------------------------------------------- 找游戏
    internal static class GameLocator
    {
        public static string Find()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();

            // 0) 环境变量
            string env = Environment.GetEnvironmentVariable("TES2_GAME_DIR");
            if (!string.IsNullOrEmpty(env)) candidates.Add(env);

            // 1) Steam 根目录（注册表）
            var steamRoots = new List<string>();
            AddReg(steamRoots, RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath");
            AddReg(steamRoots, RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath");
            AddReg(steamRoots, RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath");

            // 2) 每个 Steam 根 → libraryfolders.vdf 里的库 → common
            foreach (string root in steamRoots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                candidates.Add(Path.Combine(root, @"steamapps\common\The Escapists 2"));

                foreach (string lib in ReadLibraries(root))
                    candidates.Add(Path.Combine(lib, @"steamapps\common\The Escapists 2"));
            }

            // 3) 常见盘符 / 常见落点
            string[] fixedSpots =
            {
                @"C:\Program Files (x86)\Steam\steamapps\common\The Escapists 2",
                @"C:\Program Files\Steam\steamapps\common\The Escapists 2",
                @"D:\Steam\steamapps\common\The Escapists 2",
                @"D:\SteamLibrary\steamapps\common\The Escapists 2",
                @"E:\SteamLibrary\steamapps\common\The Escapists 2",
                @"E:\Steam\steamapps\common\The Escapists 2",
                @"D:\Games\The Escapists 2",
                @"E:\Games\The Escapists 2",
            };
            foreach (string p in fixedSpots) candidates.Add(p);

            foreach (char drive in "DEFGHIJKLMNOPQRSTUVWXYZ")
            {
                candidates.Add(drive + @":\SteamLibrary\steamapps\common\The Escapists 2");
                candidates.Add(drive + @":\Steam\steamapps\common\The Escapists 2");
                candidates.Add(drive + @":\Games\The Escapists 2");
                candidates.Add(drive + @":\Program Files (x86)\Steam\steamapps\common\The Escapists 2");
            }

            foreach (string c in candidates)
            {
                string norm = Normalize(c);
                if (norm == null) continue;
                if (!seen.Add(norm)) continue;
                if (IsGameDir(norm)) return norm;
            }
            return null;
        }

        public static string Normalize(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                string p = path.Trim().Trim('"');
                if (p.Length == 0) return null;
                p = Environment.ExpandEnvironmentVariables(p);
                p = Path.GetFullPath(p);
                p = p.TrimEnd('\\', '/');
                return p;
            }
            catch { return null; }
        }

        public static bool IsGameDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            if (File.Exists(Path.Combine(dir, Consts.ManagedRel, Consts.AcsharpFile))) return true;
            if (File.Exists(Path.Combine(dir, Consts.GameExe))) return true;
            return false;
        }

        static void AddReg(List<string> sink, RegistryHive hive, string subKey, string valueName)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry32))
                using (RegistryKey k = baseKey.OpenSubKey(subKey))
                {
                    if (k != null)
                    {
                        string v = k.GetValue(valueName) as string;
                        if (!string.IsNullOrEmpty(v)) sink.Add(v);
                    }
                }
            }
            catch { }

            if (hive == RegistryHive.LocalMachine)
            {
                try
                {
                    using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                    using (RegistryKey k = baseKey.OpenSubKey(subKey))
                    {
                        if (k != null)
                        {
                            string v = k.GetValue(valueName) as string;
                            if (!string.IsNullOrEmpty(v)) sink.Add(v);
                        }
                    }
                }
                catch { }
            }
        }

        /// <summary>解析 libraryfolders.vdf：兼容新格式 "path" "D:\\SteamLibrary" 与旧格式 "1" "D:\\SteamLibrary"。</summary>
        static List<string> ReadLibraries(string steamRoot)
        {
            var libs = new List<string>();
            try
            {
                libs.Add(steamRoot);
                string vdf = Path.Combine(steamRoot, @"steamapps\libraryfolders.vdf");
                if (!File.Exists(vdf)) return libs;
                string text = File.ReadAllText(vdf);

                foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                    Push(libs, m.Groups[1].Value);

                // 旧格式： "1"  "D:\\SteamLibrary"
                foreach (Match m in Regex.Matches(text, "\"\\d+\"\\s+\"([A-Za-z]:[^\"]*)\""))
                    Push(libs, m.Groups[1].Value);
            }
            catch { }
            return libs;
        }

        static void Push(List<string> libs, string raw)
        {
            string p = (raw ?? string.Empty).Replace(@"\\", @"\");
            p = Normalize(p);
            if (p == null) return;
            foreach (string existing in libs)
            {
                if (string.Equals(existing, p, StringComparison.OrdinalIgnoreCase)) return;
            }
            libs.Add(p);
        }
    }

    // ---------------------------------------------------------------- 进程检查
    internal static class ProcessGuard
    {
        public static bool IsGameRunning(out string detail)
        {
            detail = null;
            try
            {
                Process[] ps = Process.GetProcessesByName(Consts.GameProcess);
                if (ps == null || ps.Length == 0) return false;
                foreach (Process p in ps)
                {
                    try
                    {
                        if (p.HasExited) continue;
                        detail = p.ProcessName + " (PID " + p.Id + ")";
                        return true;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
                return false;
            }
            catch
            {
                return false;
            }
        }
    }

    // ---------------------------------------------------------------- 安装 / 卸载
    internal static class Installer
    {
        // ============================ 安装 ============================
        public static int Install(Options opt)
        {
            string gameDir = ResolveGameDir(opt);
            string managed = Path.Combine(gameDir, Consts.ManagedRel);
            string acsharp = Path.Combine(managed, Consts.AcsharpFile);

            Ui.Head("[1/5] 定位游戏目录");
            Ui.Ok("游戏目录：" + gameDir);
            Ui.Ok("托管目录：" + managed);

            if (!Directory.Exists(managed))
                throw new SetupException("找不到 " + Consts.ManagedRel + " 目录，这个路径不像 The Escapists 2 的安装目录：" + gameDir);
            if (!File.Exists(acsharp))
                throw new SetupException("找不到 " + Consts.AcsharpFile + "，游戏文件不完整：" + acsharp);

            Ui.Blank();
            Ui.Head("[2/5] 检查游戏进程");
            if (opt.WhatIf)
            {
                Ui.Skip("--whatif 模式：跳过进程检查（不会修改任何文件）");
            }
            else
            {
                string detail;
                if (ProcessGuard.IsGameRunning(out detail))
                {
                    Ui.Err("检测到 The Escapists 2 正在运行：" + detail);
                    Ui.Err("请先完全退出游戏（含后台进程）再安装，否则文件会被占用且注入可能失效。");
                    return Consts.ExitBusy;
                }
                Ui.Ok("游戏未在运行");
            }

            Ui.Blank();
            Ui.Head("[3/5] 检查 Assembly-CSharp.dll 注入状态");
            string origHash = Fs.Sha256File(acsharp);
            Ui.Info("当前 SHA256：" + Fs.Short(origHash, 8) + "  （" + Fs.Nice(new FileInfo(acsharp).Length) + "）");

            InjectState state = Patcher.Inspect(acsharp);
            bool already = state == InjectState.Injected;

            switch (state)
            {
                case InjectState.Injected:
                    Ui.Skip("已经注入过 " + Consts.InjectType + "::" + Consts.InjectMethod + " -> LanModLoader.Bootstrap::" +
                            Consts.LoaderEntry + "()，本次只更新 Mod DLL");
                    break;
                case InjectState.NotInjected:
                    Ui.Info("尚未注入，将写入调用点");
                    break;
                case InjectState.NoTargetMethod:
                    throw new SetupException("在 " + Consts.AcsharpFile + " 里找不到 " + Consts.InjectType + "::" + Consts.InjectMethod +
                                             "()。这个 dll 可能不是本游戏版本的，或者被别的整合包改过。");
            }

            string bak = acsharp + Consts.BackupExt;
            bool bakExists = File.Exists(bak);
            if (already)
                Ui.Info("备份：" + (bakExists ? "已存在，保持不动（" + Fs.Nice(new FileInfo(bak).Length) + "）" : "无（已注入状态，无需再备份）"));
            else
                Ui.Info("备份：" + (bakExists ? "已存在，不会覆盖：" + Path.GetFileName(bak) : "将创建 " + Path.GetFileName(bak)));

            byte[] loaderBytes = Payload.Require(Consts.ResLoader, "LanModLoader.dll");
            byte[] coreBytes = Payload.Require(Consts.ResCore, "TES2LanMod.Core.dll");
            Ui.Info("内嵌载荷：LanModLoader.dll " + Fs.Nice(loaderBytes.Length) + "，TES2LanMod.Core.dll " + Fs.Nice(coreBytes.Length));

            if (opt.WhatIf)
            {
                Ui.Blank();
                Ui.Head("[4/5] --whatif：以下动作不会实际执行");
                Ui.Step(already
                    ? "跳过 Assembly-CSharp.dll 注入（已注入）"
                    : (bakExists
                        ? "复用已有备份，重写 Assembly-CSharp.dll 注入调用"
                        : "创建备份 " + Path.GetFileName(bak) + " 并注入调用"));
                Ui.Step("部署 " + Consts.LoaderFile + "（" + Fs.Nice(loaderBytes.Length) + "）");
                Ui.Step("部署 " + Consts.CoreFile + "（" + Fs.Nice(coreBytes.Length) + "）");
                Ui.Step("写入 " + Consts.ManifestFile);
                Ui.Blank();
                Ui.Ok("--whatif 检查通过，未修改任何文件。");
                return Consts.ExitOk;
            }

            // ---------- 4a. 备份 + 注入 ----------
            Ui.Blank();
            Ui.Head("[4/5] 注入 " + Consts.InjectType + "::" + Consts.InjectMethod + "()");

            if (already)
            {
                Ui.Skip("已注入，保留现有 Assembly-CSharp.dll 与既有备份");
            }
            else
            {
                if (!bakExists)
                {
                    Fs.CopyAtomic(acsharp, bak);
                    string bakHash = Fs.Sha256File(bak);
                    if (!string.Equals(bakHash, origHash, StringComparison.OrdinalIgnoreCase))
                        throw new SetupException("备份校验失败：备份 SHA256 与原文件不一致，已中止：" + bak);
                    Ui.Ok("已备份原版 -> " + Path.GetFileName(bak) + "（SHA256 " + Fs.Short(bakHash, 8) + "）");
                }
                else
                {
                    Ui.Skip("备份已存在，不覆盖：" + Path.GetFileName(bak));
                }

                string patchTmp = acsharp + ".tes2lan.tmp";
                Fs.TryDelete(patchTmp);
                Ui.Step("写入调用 -> " + Consts.InjectType + "::" + Consts.InjectMethod + "() 第 0 条指令");
                Patcher.Inject(acsharp, patchTmp, loaderBytes);
                Patcher.Validate(patchTmp);

                Fs.AtomicReplace(patchTmp, acsharp);
                Ui.Ok("Assembly-CSharp.dll 已注入（SHA256 " + Fs.Short(Fs.Sha256File(acsharp), 8) + "）");
            }

            // ---------- 4b. 部署 Mod DLL ----------
            string loaderPath = Path.Combine(managed, Consts.LoaderFile);
            string corePath = Path.Combine(managed, Consts.CoreFile);

            Fs.WriteAllBytesAtomic(loaderPath, loaderBytes);
            Ui.Ok("部署 " + Consts.LoaderFile + "（" + Fs.Nice(loaderBytes.Length) + "）");

            Fs.WriteAllBytesAtomic(corePath, coreBytes);
            Ui.Ok("部署 " + Consts.CoreFile + "（" + Fs.Nice(coreBytes.Length) + "）");

            // ---------- 5. 清单 ----------
            Ui.Blank();
            Ui.Head("[5/5] 写入安装清单");
            var files = new List<ManifestEntry>
            {
                new ManifestEntry(Consts.LoaderFile, loaderBytes.Length, Fs.Sha256Bytes(loaderBytes)),
                new ManifestEntry(Consts.CoreFile, coreBytes.Length, Fs.Sha256Bytes(coreBytes)),
            };
            string manifestPath = Path.Combine(managed, Consts.ManifestFile);
            string manifest = BuildManifest(gameDir, managed, already, File.Exists(bak), files);
            Fs.WriteAllBytesAtomic(manifestPath, new UTF8Encoding(false).GetBytes(manifest));
            Ui.Ok("写入 " + Consts.ManifestFile);

            Ui.Blank();
            Ui.Head("============================================================");
            Ui.Ok(already ? "更新完成：Mod DLL 已刷新，注入点保持不变。" : "安装完成！");
            Ui.Info("启动游戏后，主菜单里会出现局域网联机入口。");
            Ui.Info("如需还原原版：TES2LanMod-Setup.exe --uninstall");
            Ui.Head("============================================================");
            return Consts.ExitOk;
        }

        // ============================ 卸载 ============================
        public static int Uninstall(Options opt)
        {
            string gameDir = ResolveGameDir(opt);
            string managed = Path.Combine(gameDir, Consts.ManagedRel);
            string acsharp = Path.Combine(managed, Consts.AcsharpFile);

            Ui.Head("[1/4] 定位游戏目录");
            Ui.Ok("游戏目录：" + gameDir);

            if (!Directory.Exists(managed))
                throw new SetupException("找不到 " + Consts.ManagedRel + " 目录：" + managed);

            Ui.Blank();
            Ui.Head("[2/4] 检查游戏进程");
            if (opt.WhatIf)
            {
                Ui.Skip("--whatif 模式：跳过进程检查");
            }
            else
            {
                string detail;
                if (ProcessGuard.IsGameRunning(out detail))
                {
                    Ui.Err("检测到 The Escapists 2 正在运行：" + detail);
                    Ui.Err("请先完全退出游戏再卸载。");
                    return Consts.ExitBusy;
                }
                Ui.Ok("游戏未在运行");
            }

            Ui.Blank();
            Ui.Head("[3/4] 还原 Assembly-CSharp.dll");

            string bakTes2 = acsharp + Consts.BackupExt;
            string bakLegacy = acsharp + Consts.LegacyBackupExt;
            string source = null;
            if (File.Exists(bakTes2)) source = bakTes2;
            else if (File.Exists(bakLegacy)) source = bakLegacy;

            if (source == null)
            {
                bool injected = false;
                if (File.Exists(acsharp))
                {
                    try { injected = Patcher.Inspect(acsharp) == InjectState.Injected; }
                    catch { injected = false; }
                }

                if (injected)
                {
                    Ui.Err("没有找到备份（" + Path.GetFileName(bakTes2) + " / " + Path.GetFileName(bakLegacy) + "），无法还原原版 dll。");
                    Ui.Err("建议在 Steam 里「验证游戏文件完整性」，或用 --game 指向正确目录后重试。");
                    return Consts.ExitFail;
                }

                Ui.Warn("没有备份，且当前 dll 也没有注入痕迹 —— 只清理 Mod 文件。");
            }
            else
            {
                string bakHash = Fs.Sha256File(source);
                if (opt.WhatIf)
                {
                    Ui.Step("将从 " + Path.GetFileName(source) + " 还原 Assembly-CSharp.dll（SHA256 " + Fs.Short(bakHash, 8) + "）");
                }
                else
                {
                    if (File.Exists(acsharp))
                    {
                        string cur = Fs.Sha256File(acsharp);
                        if (string.Equals(cur, bakHash, StringComparison.OrdinalIgnoreCase))
                            Ui.Info("当前 dll 与备份一致，仍然按备份重写一次。");
                        else
                            Ui.Info("当前 dll 已被修改，用备份覆盖还原。");
                    }

                    Fs.CopyAtomic(source, acsharp);

                    string restored = Fs.Sha256File(acsharp);
                    if (!string.Equals(restored, bakHash, StringComparison.OrdinalIgnoreCase))
                        throw new SetupException("还原校验失败：还原后的 SHA256 与备份不一致。备份仍保留在 " + source);

                    Ui.Ok("Assembly-CSharp.dll 已还原（SHA256 " + restored + "）");

                    // 确认完全一致后才清理备份
                    if (string.Equals(source, bakTes2, StringComparison.OrdinalIgnoreCase))
                    {
                        Fs.TryDelete(bakTes2);
                        if (!File.Exists(bakTes2)) Ui.Info("已清理 " + Path.GetFileName(bakTes2));
                    }
                }
            }

            Ui.Blank();
            Ui.Head("[4/4] 删除 Mod 文件");

            string[] modFiles =
            {
                Path.Combine(managed, Consts.LoaderFile),
                Path.Combine(managed, Consts.CoreFile),
                Path.Combine(managed, Consts.ManifestFile),
                acsharp + ".tes2lan.tmp",
            };

            int removed = 0;
            foreach (string f in modFiles)
            {
                if (!File.Exists(f)) continue;
                if (opt.WhatIf) { Ui.Step("将删除 " + Path.GetFileName(f)); continue; }
                Fs.TryDelete(f);
                if (!File.Exists(f)) { Ui.Ok("已删除 " + Path.GetFileName(f)); removed++; }
                else Ui.Warn("删除失败（可能被占用）：" + f);
            }
            if (removed == 0 && !opt.WhatIf) Ui.Info("没有需要清理的 Mod 文件。");

            Ui.Blank();
            Ui.Head("============================================================");
            Ui.Ok(opt.WhatIf ? "卸载预演完成，未修改任何文件。" : "卸载完成，游戏已恢复原版状态。");
            Ui.Head("============================================================");
            return Consts.ExitOk;
        }

        // ============================ 工具 ============================
        static string ResolveGameDir(Options opt)
        {
            if (!string.IsNullOrEmpty(opt.GameDir))
            {
                string norm = GameLocator.Normalize(opt.GameDir);
                if (norm == null)
                    throw new SetupException("--game 指定的路径无效：" + opt.GameDir);
                if (!Directory.Exists(norm))
                    throw new SetupException("--game 指定的目录不存在：" + norm);
                if (!File.Exists(Path.Combine(norm, Consts.ManagedRel, Consts.AcsharpFile)))
                    throw new SetupException("--game 目录里没有 " + Consts.ManagedRel + @"\" + Consts.AcsharpFile + "：" + norm);
                return norm;
            }

            string found = GameLocator.Find();
            if (found == null)
                throw new SetupException("没能自动找到 The Escapists 2。请用 --game \"<游戏根目录>\" 手动指定。");
            return found;
        }

        sealed class ManifestEntry
        {
            public readonly string Name;
            public readonly long Size;
            public readonly string Sha256;
            public ManifestEntry(string name, long size, string sha256) { Name = name; Size = size; Sha256 = sha256; }
        }

        static string BuildManifest(string gameDir, string managedDir, bool alreadyInjected, bool hasBackup, List<ManifestEntry> files)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append("  \"mod\": \"").Append(Json(Consts.ProductName)).Append("\",\n");
            sb.Append("  \"schema\": 1,\n");
            sb.Append("  \"installer\": \"TES2LanMod-Setup\",\n");
            sb.Append("  \"installerVersion\": \"").Append(Json(Consts.InstallerVersion)).Append("\",\n");
            sb.Append("  \"installedAt\": \"").Append(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)).Append("\",\n");
            sb.Append("  \"gameDir\": \"").Append(Json(gameDir)).Append("\",\n");
            sb.Append("  \"managedDir\": \"").Append(Json(managedDir)).Append("\",\n");
            sb.Append("  \"injectionPoint\": \"").Append(Json(Consts.InjectType + "::" + Consts.InjectMethod)).Append("\",\n");
            sb.Append("  \"entryCall\": \"").Append(Json(Consts.LoaderType + "::" + Consts.LoaderEntry + "()")).Append("\",\n");
            sb.Append("  \"backup\": \"").Append(Json(hasBackup ? Consts.AcsharpFile + Consts.BackupExt : null)).Append("\",\n");
            sb.Append("  \"alreadyInjected\": ").Append(alreadyInjected ? "true" : "false").Append(",\n");
            sb.Append("  \"files\": [\n");
            for (int i = 0; i < files.Count; i++)
            {
                ManifestEntry f = files[i];
                sb.Append("    { \"name\": \"").Append(Json(f.Name)).Append("\", \"size\": ")
                  .Append(f.Size.ToString(CultureInfo.InvariantCulture))
                  .Append(", \"sha256\": \"").Append(f.Sha256).Append("\" }");
                sb.Append(i == files.Count - 1 ? "\n" : ",\n");
            }
            sb.Append("  ]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        static string Json(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }
    }

    // ---------------------------------------------------------------- 注入状态
    internal enum InjectState
    {
        Unknown = 0,
        NoTargetMethod = 1,
        NotInjected = 2,
        Injected = 3,
    }

    // ============================================================================
    //  Patcher —— 唯一触碰 Mono.Cecil 的地方。
    //  所有方法都 NoInlining：调用它时 JIT 才会去解析 Mono.Cecil 的元数据，
    //  此时 Program.Main 里的 AssemblyResolve 早已挂好。
    // ============================================================================
    internal static class Patcher
    {
        static AssemblyDefinition Read(string path, out DefaultAssemblyResolver resolver)
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            resolver = new DefaultAssemblyResolver();
            if (!string.IsNullOrEmpty(dir)) resolver.AddSearchDirectory(dir);

            var rp = new ReaderParameters
            {
                ReadWrite = false,
                ReadSymbols = false,
                AssemblyResolver = resolver,
                InMemory = true,
            };
            return AssemblyDefinition.ReadAssembly(path, rp);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static InjectState Inspect(string acsharpPath)
        {
            DefaultAssemblyResolver resolver = null;
            try
            {
                using (AssemblyDefinition asm = Read(acsharpPath, out resolver))
                {
                    MethodDefinition host;
                    if (!TryFindHost(asm, out host)) return InjectState.NoTargetMethod;
                    return HasBootstrapCall(host) ? InjectState.Injected : InjectState.NotInjected;
                }
            }
            finally
            {
                if (resolver != null) { try { resolver.Dispose(); } catch { } }
            }
        }

        /// <summary>注入到 outPath（不动输入文件）；输入即使已注入也不会重复插。</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Inject(string acsharpPath, string outPath, byte[] loaderBytes)
        {
            DefaultAssemblyResolver resolver = null;
            try
            {
                using (AssemblyDefinition asm = Read(acsharpPath, out resolver))
                {
                    MethodDefinition host;
                    if (!TryFindHost(asm, out host))
                        throw new SetupException("找不到注入点 " + Consts.InjectType + "::" + Consts.InjectMethod + "()");

                    if (HasBootstrapCall(host))
                        throw new SetupException("目标方法里已经有 Bootstrap." + Consts.LoaderEntry + " 调用，拒绝重复注入。");

                    MethodReference imported;
                    using (var ms = new MemoryStream(loaderBytes, false))
                    using (AssemblyDefinition loaderAsm = AssemblyDefinition.ReadAssembly(ms))
                    {
                        TypeDefinition bs = loaderAsm.MainModule.GetType(Consts.LoaderType);
                        if (bs == null)
                            throw new SetupException("载荷 LanModLoader.dll 里没有 " + Consts.LoaderType);

                        MethodDefinition entry = null;
                        foreach (MethodDefinition m in bs.Methods)
                        {
                            if (m.Name == Consts.LoaderEntry && m.IsStatic && m.Parameters.Count == 0)
                            { entry = m; break; }
                        }
                        if (entry == null)
                            throw new SetupException("载荷 LanModLoader.dll 里没有 " + Consts.LoaderType + "::" + Consts.LoaderEntry + "()");

                        imported = asm.MainModule.ImportReference(entry);
                    }

                    if (host.Body == null || host.Body.Instructions.Count == 0)
                        throw new SetupException("注入点方法体为空，无法注入。");

                    ILProcessor il = host.Body.GetILProcessor();
                    Instruction first = host.Body.Instructions[0];
                    il.InsertBefore(first, il.Create(OpCodes.Call, imported));

                    // 保守抬高栈上限（Cecil 写回时会重算，这里只是双保险）
                    if (host.Body.MaxStackSize < 8) host.Body.MaxStackSize = 8;

                    var wp = new WriterParameters { WriteSymbols = false };
                    asm.Write(outPath, wp);
                }
            }
            finally
            {
                if (resolver != null) { try { resolver.Dispose(); } catch { } }
            }
        }

        /// <summary>回读校验：注入后的临时文件必须真的带着调用。</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Validate(string patchedPath)
        {
            InjectState st = Inspect(patchedPath);
            if (st != InjectState.Injected)
                throw new SetupException("注入校验失败：写出的 Assembly-CSharp.dll 里没有找到 Bootstrap." + Consts.LoaderEntry + " 调用。");
        }

        // ---------------- 内部 ----------------
        static bool TryFindHost(AssemblyDefinition asm, out MethodDefinition host)
        {
            host = null;
            ModuleDefinition mod = asm.MainModule;

            TypeDefinition type = null;
            foreach (TypeDefinition t in mod.Types)
            {
                if (t.Name == Consts.InjectType) { type = t; break; }
            }
            if (type == null) return false;

            foreach (MethodDefinition m in type.Methods)
            {
                if (m.Name == Consts.InjectMethod && m.Parameters.Count == 0 && m.HasBody)
                { host = m; break; }
            }
            return host != null;
        }

        static bool HasBootstrapCall(MethodDefinition host)
        {
            if (host.Body == null) return false;
            foreach (Instruction ins in host.Body.Instructions)
            {
                if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) continue;
                var mr = ins.Operand as MethodReference;
                if (mr == null) continue;
                if (!string.Equals(mr.Name, Consts.LoaderEntry, StringComparison.Ordinal)) continue;
                if (mr.Parameters.Count != 0) continue;

                TypeReference dt = mr.DeclaringType;
                if (dt == null) continue;
                if (!string.Equals(dt.Name, "Bootstrap", StringComparison.Ordinal)) continue;
                // 注入时 ImportReference 会保留命名空间；也兼容被剥掉命名空间的极端情况
                if (string.IsNullOrEmpty(dt.Namespace) ||
                    string.Equals(dt.Namespace, "LanModLoader", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
    }
}
