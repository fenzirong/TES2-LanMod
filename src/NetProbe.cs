using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace TES2.LanMod
{
    /// <summary>
    /// 反射探测器：把游戏里真实的网络层摊开写进 probe_report.txt。
    /// 这是整个 MOD 的「眼睛」—— 先跑一次，再决定用哪种重定向策略。
    /// 触发：F9，或 plugin 启动时自动跑一次。
    /// </summary>
    public static class NetProbe
    {
        static readonly string[] Keywords =
        {
            "Photon", "Steam", "NetView", "Network", "Connection", "Matchmaking",
            "Lobby", "Master", "Server", "Session", "Transport", "RPC", "P2P", "Socket",
        };

        public static string Run(string outDir, ILog log)
        {
            try
            {
                if (!Directory.Exists(outDir)) Directory.CreateDirectory(outDir);
                string path = Path.Combine(outDir, "probe_report.txt");
                var sb = new StringBuilder();
                sb.AppendLine("=== The Escapists 2 LAN Mod :: 网络层探测报告 ===");
                sb.AppendLine("时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                sb.AppendLine();

                var asms = AppDomain.CurrentDomain.GetAssemblies();
                sb.AppendLine("--- 已加载程序集（" + asms.Length + "）---");
                for (int i = 0; i < asms.Length; i++)
                {
                    try { sb.AppendLine("  " + asms[i].GetName().Name + "  v" + asms[i].GetName().Version); }
                    catch (Exception e) { sb.AppendLine("  <读取程序集信息失败: " + e.Message + ">"); }
                }
                sb.AppendLine();

                var netTypes = new List<Type>();
                var rpcMethods = new List<string>();
                var sendMethods = new List<string>();
                var netFields = new List<string>();

                for (int i = 0; i < asms.Length; i++)
                {
                    Type[] types;
                    try { types = asms[i].GetTypes(); }
                    catch (ReflectionTypeLoadException rtle)
                    {
                        types = rtle.Types;
                        log.Debug("[probe] 程序集 " + i + " 有 " + (rtle.LoaderExceptions == null ? 0 : rtle.LoaderExceptions.Length) +
                                  " 个类型加载失败，已用部分结果继续");
                    }
                    catch (Exception e)
                    {
                        log.Debug("[probe] 跳过程序集 " + i + "（GetTypes 失败）: " + e.Message);
                        continue;
                    }
                    if (types == null) continue;

                    for (int t = 0; t < types.Length; t++)
                    {
                        var ty = types[t];
                        if (ty == null) continue;
                        string full = ty.FullName ?? ty.Name;

                        if (Matches(full)) netTypes.Add(ty);

                        MethodInfo[] methods;
                        try { methods = ty.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                        catch { continue; }

                        for (int m = 0; m < methods.Length; m++)
                        {
                            var mi = methods[m];
                            bool isRpc = mi.Name.IndexOf("RPC", StringComparison.OrdinalIgnoreCase) >= 0;
                            bool isSend = mi.Name.IndexOf("Send", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (!isRpc && !isSend) continue;

                            string line = "  " + full + "." + mi.Name + "(" + Sig(mi) + ")";
                            // RPC 与 Send 各自进自己的清单（互斥归属，不再互相吞掉）
                            if (isRpc) rpcMethods.Add(line);
                            else sendMethods.Add(line);
                        }

                        FieldInfo[] fields;
                        try { fields = ty.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                        catch { continue; }
                        for (int f = 0; f < fields.Length; f++)
                        {
                            var fi = fields[f];
                            string ftn = fi.FieldType == null ? "?" : (fi.FieldType.Name ?? "?");
                            if (ftn.IndexOf("NetView", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                ftn.IndexOf("Connection", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                ftn.IndexOf("Photon", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                netFields.Add("  " + full + "." + fi.Name + " : " + ftn);
                            }
                        }
                    }
                }

                sb.AppendLine("--- 网络相关类型（" + netTypes.Count + "）---");
                for (int i = 0; i < netTypes.Count; i++)
                {
                    var ty = netTypes[i];
                    sb.AppendLine("  " + (ty.FullName ?? ty.Name) + (ty.IsAbstract ? " [abstract]" : ""));
                }
                sb.AppendLine();

                sb.AppendLine("--- 含 RPC 的方法（" + rpcMethods.Count + "）---");
                foreach (var s in rpcMethods) sb.AppendLine(s);
                sb.AppendLine();

                sb.AppendLine("--- 含 Send 的方法（" + sendMethods.Count + "）---");
                foreach (var s in sendMethods) sb.AppendLine(s);
                sb.AppendLine();

                sb.AppendLine("--- 网络相关字段（" + netFields.Count + "）---");
                foreach (var s in netFields) sb.AppendLine(s);
                sb.AppendLine();

                sb.AppendLine("--- 传输层判定 ---");
                sb.AppendLine("  Photon 家族: " + (FindType("Photon.Pun.PhotonNetwork") != null || FindType("PhotonNetwork") != null ? "命中" : "未命中"));
                sb.AppendLine("  Photon3Unity3D: " + (FindType("ExitGames.Client.Photon.PhotonPeer") != null ? "命中" : "未命中"));
                sb.AppendLine("  Steamworks: " + (FindType("Steamworks.SteamClient") != null ? "命中" : "未命中"));
                sb.AppendLine("  SteamNetworkingSockets: " + (FindType("Steamworks.SteamNetworkingSockets") != null ? "命中" : "未命中"));
                sb.AppendLine("  Unity NetView(自定义): " + (FindSimpleName("NetView") != null ? "命中" : "未命中"));

                File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
                log.Info("[probe] 报告已写入 " + path);
                return path;
            }
            catch (Exception e)
            {
                log.Error("[probe] 失败: " + e);
                return null;
            }
        }

        static bool Matches(string name)
        {
            for (int i = 0; i < Keywords.Length; i++)
                if (name.IndexOf(Keywords[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        static string Sig(MethodInfo mi)
        {
            var ps = mi.GetParameters();
            var sb = new StringBuilder();
            for (int i = 0; i < ps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                string tn = ps[i].ParameterType == null ? "?" : ps[i].ParameterType.Name;
                sb.Append(tn).Append(' ').Append(ps[i].Name);
            }
            return sb.ToString();
        }

        // ---------------------------------------------------------------
        // 供 Redirect 复用的类型查找
        // ---------------------------------------------------------------
        public static Type FindType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                try
                {
                    var t = asms[i].GetType(fullName, false);
                    if (t != null) return t;
                }
                catch (Exception)
                {
                    // GetType 在个别动态/损坏程序集上会抛，这里逐个跳过即可：
                    // FindType 是 Redirect/Plugin 的高频调用点，不打日志以免刷屏
                }
            }
            return null;
        }

        public static Type FindSimpleName(string simpleName)
        {
            var asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                Type[] types;
                try { types = asms[i].GetTypes(); }
                catch (Exception) { continue; }   // 动态程序集/坏程序集：跳过，全量扫描里不值得刷日志
                for (int t = 0; t < types.Length; t++)
                {
                    var ty = types[t];
                    if (ty != null && ty.Name == simpleName) return ty;
                }
            }
            return null;
        }
    }
}
