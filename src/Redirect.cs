using System;
using System.Reflection;
using HarmonyLib;

namespace TES2.LanMod
{
    public enum TransportKind
    {
        Unknown = 0,
        Photon = 1,
        SteamSockets = 2,
        SteamLegacy = 3,
        CustomNetView = 4,
    }

    /// <summary>
    /// 连接重定向：把游戏「连公网匹配服」的动作换成「连局域网某台机器」。
    /// 全部走反射，找不到就如实报告，绝不阻断游戏启动。
    /// </summary>
    public static class Redirect
    {
        public static TransportKind Detected { get; private set; }
        public static string DetectedDetail { get; private set; }

        static readonly string[] PhotonNetworkTypeNames =
        {
            "Photon.Pun.PhotonNetwork",
            "PhotonNetwork",
        };

        public static TransportKind Detect(ILog log)
        {
            DetectedDetail = "";

            if (NetProbe.FindType("Photon.Pun.PhotonNetwork") != null || NetProbe.FindType("PhotonNetwork") != null)
            {
                Detected = TransportKind.Photon;
                DetectedDetail = "PUN (Photon Unity Networking) 已加载";
                log.Info("[redirect] 检测到传输层: " + DetectedDetail);
                return Detected;
            }
            if (NetProbe.FindType("ExitGames.Client.Photon.PhotonPeer") != null)
            {
                Detected = TransportKind.Photon;
                DetectedDetail = "Photon3Unity3D 底层已加载（未找到 PUN 外观类）";
                log.Info("[redirect] 检测到传输层: " + DetectedDetail);
                return Detected;
            }
            if (NetProbe.FindType("Steamworks.SteamNetworkingSockets") != null)
            {
                Detected = TransportKind.SteamSockets;
                DetectedDetail = "SteamNetworkingSockets（Steam P2P）";
                log.Info("[redirect] 检测到传输层: " + DetectedDetail);
                return Detected;
            }
            if (NetProbe.FindType("Steamworks.SteamNetworking") != null || NetProbe.FindType("Steamworks.SteamMatchmaking") != null)
            {
                Detected = TransportKind.SteamLegacy;
                DetectedDetail = "Steamworks 旧版 P2P / 大厅";
                log.Info("[redirect] 检测到传输层: " + DetectedDetail);
                return Detected;
            }
            if (NetProbe.FindSimpleName("NetView") != null)
            {
                Detected = TransportKind.CustomNetView;
                DetectedDetail = "自研 NetView（非 Photon/Steam 外观）";
                log.Info("[redirect] 检测到传输层: " + DetectedDetail);
                return Detected;
            }

            Detected = TransportKind.Unknown;
            DetectedDetail = "未识别，请查看 probe_report.txt";
            log.Warn("[redirect] " + DetectedDetail);
            return Detected;
        }

        // ------------------------------------------------------------------
        // Photon：改成直连指定 IP 的 Photon 兼容服务器
        // ------------------------------------------------------------------
        public static bool TryPhotonConnect(string ip, int port, string appId, string gameVersion, ILog log)
        {
            Type pn = null;
            for (int i = 0; i < PhotonNetworkTypeNames.Length && pn == null; i++)
                pn = NetProbe.FindType(PhotonNetworkTypeNames[i]);
            if (pn == null) { log.Warn("[redirect] 找不到 PhotonNetwork 类型"); return false; }

            if (string.IsNullOrEmpty(appId))
            {
                appId = TryReadPhotonAppId(pn, log);
                if (string.IsNullOrEmpty(appId))
                {
                    log.Error("[redirect] 无法自动读取 Photon AppId，请在配置里手填 PhotonAppId");
                    return false;
                }
            }

            // 常见签名：ConnectToMaster(string masterServerAddress, int port, string appId, object customAuthData = null)
            var m = pn.GetMethod("ConnectToMaster", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(string), typeof(int), typeof(string), typeof(object) }, null);
            if (m == null)
            {
                m = pn.GetMethod("ConnectToMaster", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string), typeof(int), typeof(string) }, null);
            }
            if (m == null)
            {
                log.Warn("[redirect] PhotonNetwork 上没有 ConnectToMaster(string,int,string[,object])，签名可能不同");
                return false;
            }

            try
            {
                object[] args = m.GetParameters().Length == 4
                    ? new object[] { ip, port, appId, null }
                    : new object[] { ip, port, appId };
                var r = m.Invoke(null, args);
                log.Info("[redirect] PhotonNetwork.ConnectToMaster(" + ip + ":" + port + ", appId=" + Mask(appId) + ") 已调用 -> " + (r ?? "void"));
                return true;
            }
            catch (Exception e)
            {
                log.Error("[redirect] ConnectToMaster 调用失败: " + e);
                return false;
            }
        }

        static string TryReadPhotonAppId(Type pn, ILog log)
        {
            // PUN1: PhotonServerSettings.TryGetCloudSettingsContainer
            // PUN2: Photon.Realtime.PhotonAppSettings.Global
            string[] candidates =
            {
                "Photon.Realtime.PhotonAppSettings",
                "PhotonServerSettings",
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                var t = NetProbe.FindType(candidates[i]);
                if (t == null) continue;
                try
                {
                    // 静态单例：PUN2 是 PhotonAppSettings.Global，PUN1 是 PhotonServerSettings.Instance
                    object obj = ReadMemberValue(t, null, "Global");
                    if (obj == null) obj = ReadMemberValue(t, null, "Instance");

                    // AppSettings 既可能是挂在单例上的实例成员，也可能是静态成员
                    object app = obj != null ? ReadMemberValue(obj.GetType(), obj, "AppSettings") : null;
                    if (app == null) app = ReadMemberValue(t, null, "AppSettings");

                    if (app != null)
                    {
                        string v = ReadMemberValue(app.GetType(), app, "AppIdRealtime") as string;
                        if (string.IsNullOrEmpty(v)) v = ReadMemberValue(app.GetType(), app, "AppId") as string;
                        if (!string.IsNullOrEmpty(v)) { log.Info("[redirect] 从 " + candidates[i] + " 读到 AppId"); return v; }
                    }
                }
                catch (Exception e) { log.Debug("[redirect] 读 " + candidates[i] + " 失败: " + e.Message); }
            }
            return null;
        }

        /// <summary>
        /// 按名字读成员值：优先属性、其次字段；instance 为 null 时只看静态成员。
        /// 读不到或类型不匹配返回 null，由调用方决定回退。
        /// </summary>
        static object ReadMemberValue(Type t, object instance, string name)
        {
            if (t == null || string.IsNullOrEmpty(name)) return null;
            var flags = BindingFlags.Public | BindingFlags.NonPublic;
            flags |= instance != null ? (BindingFlags.Instance | BindingFlags.Static)
                                      : BindingFlags.Static;
            try
            {
                var p = t.GetProperty(name, flags);
                if (p != null && p.CanRead && p.GetIndexParameters().Length == 0)
                    return p.GetValue(instance, null);
                var f = t.GetField(name, flags);
                if (f != null) return f.GetValue(instance);
            }
            catch (Exception e)
            {
                PluginLog.Get().Debug("[redirect] 读成员 " + t.Name + "." + name + " 失败: " + e.Message);
            }
            return null;
        }

        static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= 6) return "***";
            return s.Substring(0, 4) + "***" + s.Substring(s.Length - 2);
        }

        // ------------------------------------------------------------------
        // Harmony：拦截游戏自己的 ConnectUsingSettings
        // ------------------------------------------------------------------
        public static bool TryPatchConnectUsingSettings(Harmony harmony, string ip, int port, string appId, ILog log)
        {
            Type pn = null;
            for (int i = 0; i < PhotonNetworkTypeNames.Length && pn == null; i++)
                pn = NetProbe.FindType(PhotonNetworkTypeNames[i]);
            if (pn == null) return false;

            MethodInfo target = null;
            string[] names = { "ConnectUsingSettings", "ConnectToRegionMaster", "ConnectToBestCloudServer" };
            for (int i = 0; i < names.Length && target == null; i++)
            {
                var cands = pn.GetMethods(BindingFlags.Public | BindingFlags.Static);
                for (int c = 0; c < cands.Length; c++)
                    if (cands[c].Name == names[i]) { target = cands[c]; break; }
            }
            if (target == null) { log.Warn("[redirect] 找不到 ConnectUsingSettings 系列方法"); return false; }

            try
            {
                var prefix = new HarmonyMethod(typeof(Redirect).GetMethod("Prefix_RedirectConnect",
                    BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(target, prefix, null, null);
                ConnectTarget.Ip = ip;
                ConnectTarget.Port = port;
                ConnectTarget.AppId = appId;
                log.Info("[redirect] 已挂钩 " + target.DeclaringType.Name + "." + target.Name +
                         " -> 本地 " + ip + ":" + port);
                return true;
            }
            catch (Exception e)
            {
                log.Error("[redirect] 打补丁失败: " + e);
                return false;
            }
        }

        static class ConnectTarget
        {
            public static string Ip;
            public static int Port;
            public static string AppId;
            public static bool Done;
        }

        /// <summary>Harmony Prefix：吃掉原调用，改为连局域网服务器。</summary>
        static bool Prefix_RedirectConnect(object[] __args)
        {
            if (ConnectTarget.Done) return true;
            ConnectTarget.Done = true;
            bool ok = TryPhotonConnect(ConnectTarget.Ip, ConnectTarget.Port, ConnectTarget.AppId, null, PluginLog.Get());
            return !ok; // 重定向成功则不执行原方法
        }

        /// <summary>Steam 传输层无法脱网重定向，给出可行的替代路径并如实报告。</summary>
        public static void ExplainSteamPath(ILog log)
        {
            log.Warn("[redirect] 该游戏走 Steam P2P，Steam 的 P2P 通道必须经过 Valve 中继，无法改成纯局域网直连。");
            log.Warn("[redirect] 局域网可行做法（按体验排序）：");
            log.Warn("[redirect]   1) Steam 远程同乐（Remote Play Together）：官方支持，主机开分屏，好友远程加入，走 Steam 中继，延迟可接受；");
            log.Warn("[redirect]   2) 虚拟局域网（ZeroTier / Tailscale 组网）+ 正常联机：把双方放进同一虚拟网段，Steam 直连成功率显著提高；");
            log.Warn("[redirect]   3) 若 probe_report 显示同时存在 Photon：优先按 Photon 自建服方案（README 第 2 节）。");
        }
    }

    /// <summary>把 Plugin 的日志句柄给静态 Prefix 用。</summary>
    public static class PluginLog
    {
        static ILog _log = NullLog.Instance;
        public static void Set(ILog log) { if (log != null) _log = log; }
        public static ILog Get() { return _log; }
    }
}
