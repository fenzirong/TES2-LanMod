using System;
using System.Reflection;
using HarmonyLib;

namespace TES2.LanMod
{
    /// <summary>
    /// 实测结论（本机 Assembly-CSharp.dll 元数据 + Photon3Unity3D.dll 4.1.1.9）：
    /// 这游戏用的是 PUN 经典版（v1.8x），类名、字段、方法全部如下，可直接反射调用：
    ///   PhotonNetwork                    （静态类，无命名空间）
    ///     .PhotonServerSettings          : ServerSettings   (静态字段，ScriptableObject 实例)
    ///     .ConnectUsingSettings(string gameVersion)
    ///     .ConnectToMaster(string masterServerAddress, int port, string appID, string gameVersion)
    ///     .networkingPeer                : NetworkingPeer
    ///   ServerSettings
    ///     .AppID / .HostType / .ServerAddress / .ServerPort / .Protocol
    ///     .UseMyServer(string serverAddress, int serverPort, string application)
    ///   NetworkingPeer : LoadBalancingPeer : ExitGames.Client.Photon.PhotonPeer
    ///     .Connect(string serverAddress, string applicationName)
    ///
    /// 也就是说：官方的「Self Hosted」模式是内建的，改指局域网 IP 即可，
    /// 不需要动 socket，也不需要 Steam。
    /// </summary>
    public static class PhotonLan
    {
        public const int DefaultPort = 5055;

        static Type _pn, _ss;
        static FieldInfo _fSettings, _fAppId, _fHostType, _fServerAddress, _fServerPort;
        static MethodInfo _mUseMyServer, _mConnectToMaster, _mConnectUsingSettings, _mConnect;
        static ILog _log = NullLog.Instance;

        public static bool Available { get; private set; }
        public static string Info { get; private set; }
        public static string LastError { get; private set; }
        public static bool Applied { get; private set; }
        static string _lastIp;
        static int _lastPort;
        static string _lastAppId;
        public static void ResetAppliedFlag() { Applied = false; _lastIp = null; _lastPort = 0; _lastAppId = null; }

        public static bool Init(ILog log)
        {
            _log = log ?? NullLog.Instance;
            try
            {
                _pn = NetProbe.FindType("PhotonNetwork");
                if (_pn == null) { Info = "未找到 PhotonNetwork"; return false; }

                _fSettings = _pn.GetField("PhotonServerSettings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (_fSettings == null) { Info = "未找到 PhotonNetwork.PhotonServerSettings"; return false; }

                _ss = _fSettings.FieldType;
                _fAppId = _ss.GetField("AppID", BindingFlags.Public | BindingFlags.Instance);
                _fHostType = _ss.GetField("HostType", BindingFlags.Public | BindingFlags.Instance);
                _fServerAddress = _ss.GetField("ServerAddress", BindingFlags.Public | BindingFlags.Instance);
                _fServerPort = _ss.GetField("ServerPort", BindingFlags.Public | BindingFlags.Instance);
                _mUseMyServer = _ss.GetMethod("UseMyServer", BindingFlags.Public | BindingFlags.Instance,
                    null, new[] { typeof(string), typeof(int), typeof(string) }, null);

                _mConnectToMaster = _pn.GetMethod("ConnectToMaster", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string), typeof(int), typeof(string), typeof(string) }, null);
                _mConnectUsingSettings = _pn.GetMethod("ConnectUsingSettings", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(string) }, null);

                var peerField = _pn.GetField("networkingPeer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (peerField != null)
                {
                    _mConnect = peerField.FieldType.GetMethod("Connect", BindingFlags.Public | BindingFlags.Instance,
                        null, new[] { typeof(string), typeof(string) }, null);
                }

                Available = _mUseMyServer != null;
                Info = "PUN 就绪：UseMyServer=" + (_mUseMyServer != null) +
                       " ConnectToMaster=" + (_mConnectToMaster != null) +
                       " ConnectUsingSettings=" + (_mConnectUsingSettings != null) +
                       " PeerConnect=" + (_mConnect != null);
                _log.Info("[photon] " + Info);
                return Available;
            }
            catch (Exception e)
            {
                LastError = e.ToString();
                Info = "初始化异常: " + e.Message;
                _log.Error("[photon] " + e);
                return false;
            }
        }

        static object GetSettings()
        {
            if (_fSettings == null) return null;
            try { return _fSettings.GetValue(null); } catch { return null; }
        }

        /// <summary>读当前配置，用于日志确认游戏原本连的是哪。</summary>
        public static string Describe()
        {
            var ss = GetSettings();
            if (ss == null) return "PhotonServerSettings = null（还没初始化）";
            try
            {
                object host = _fHostType != null ? _fHostType.GetValue(ss) : null;
                object addr = _fServerAddress != null ? _fServerAddress.GetValue(ss) : null;
                object port = _fServerPort != null ? _fServerPort.GetValue(ss) : null;
                object app = _fAppId != null ? _fAppId.GetValue(ss) : null;
                return "HostType=" + host + "  ServerAddress=" + addr + "  ServerPort=" + port + "  AppID=" + Mask(app as string);
            }
            catch (Exception e) { return "读取失败: " + e.Message; }
        }

        public static string ReadAppId()
        {
            var ss = GetSettings();
            if (ss == null || _fAppId == null) return null;
            try { return _fAppId.GetValue(ss) as string; } catch { return null; }
        }

        /// <summary>
        /// 官方 SelfHosted 路径：把 ServerSettings 指向局域网服务器。
        /// 之后游戏自己调 ConnectUsingSettings 就会连到局域网，完全不碰 Steam / 公网。
        /// </summary>
        public static bool ApplyTo(string ip, int port, string appId, bool keepGameAppIdIfEmpty)
        {
            var ss = GetSettings();
            if (ss == null) { LastError = "PhotonServerSettings 还没加载（需要在连接前调用）"; return false; }
            if (_mUseMyServer == null) { LastError = "没有 UseMyServer"; return false; }

            if (string.IsNullOrEmpty(appId) && keepGameAppIdIfEmpty)
                appId = ReadAppId();
            if (string.IsNullOrEmpty(appId))
                appId = "TheEscapists2";

            try
            {
                // 幂等：已经是目标配置就不再重复设置（否则每帧调用会刷爆日志）
                if (Applied && _lastIp == ip && _lastPort == port && _lastAppId == appId)
                    return true;

                _mUseMyServer.Invoke(ss, new object[] { ip, port, appId });
                Applied = true;
                _lastIp = ip;
                _lastPort = port;
                _lastAppId = appId;
                _log.Info("[photon] 已切到自建服 " + ip + ":" + port + "  app=" + Mask(appId));
                _log.Info("[photon] 当前 " + Describe());
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                _log.Error("[photon] UseMyServer 失败: " + e);
                return false;
            }
        }

        /// <summary>立刻连（不依赖游戏的连接流程），用于面板按钮/调试。</summary>
        public static bool ConnectNow(string ip, int port, string appId, string gameVersion)
        {
            if (_mConnectToMaster == null) { LastError = "没有 ConnectToMaster"; return false; }
            if (string.IsNullOrEmpty(appId)) appId = ReadAppId() ?? "TheEscapists2";
            if (string.IsNullOrEmpty(gameVersion)) gameVersion = "1.0";
            try
            {
                _mConnectToMaster.Invoke(null, new object[] { ip, port, appId, gameVersion });
                _log.Info("[photon] ConnectToMaster(" + ip + "," + port + ") 已调用");
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                _log.Error("[photon] ConnectToMaster 失败: " + e);
                return false;
            }
        }

        // ------------------------------------------------------------------
        // Harmony：在游戏读 settings 之前把地址改掉，然后放行原逻辑
        // ------------------------------------------------------------------
        static string _targetIp;
        static int _targetPort;
        static string _targetAppId;
        static string _mode = "UseMyServer";

        public static bool Patch(Harmony harmony, string ip, int port, string appId, string mode)
        {
            _targetIp = ip;
            _targetPort = port;
            _targetAppId = appId;
            _mode = string.IsNullOrEmpty(mode) ? "UseMyServer" : mode;

            if (_mode == "Off") { _log.Info("[photon] RedirectMode=Off，不打补丁"); return true; }
            if (harmony == null) return false;

            try
            {
                if (_targetAppId == null) { }
                var prefix = new HarmonyMethod(typeof(PhotonLan).GetMethod("Prefix_ConnectUsingSettings",
                    BindingFlags.Static | BindingFlags.NonPublic));

                if (_mode == "ConnectToMaster" && _mConnectToMaster != null)
                {
                    // ConnectUsingSettings(gameVersion) -> 换掉整个调用
                    harmony.Patch(_mConnectUsingSettings, prefix, null, null);
                    _log.Info("[photon] 已挂钩 ConnectUsingSettings -> ConnectToMaster(" + _targetIp + ":" + _targetPort + ")");
                    return true;
                }
                if (_mConnectUsingSettings != null)
                {
                    harmony.Patch(_mConnectUsingSettings, prefix, null, null);
                    _log.Info("[photon] 已挂钩 ConnectUsingSettings（UseMyServer 模式）");
                    return true;
                }
                _log.Warn("[photon] 找不到 ConnectUsingSettings，改用面板手动连接");
                return false;
            }
            catch (Exception e)
            {
                _log.Error("[photon] Patch 失败: " + e);
                LastError = e.Message;
                return false;
            }
        }

        static bool Prefix_ConnectUsingSettings(string gameVersion)
        {
            try
            {
                if (Applied)
                {
                    _log.Info("[photon] settings 已指向自建服，放行原连接");
                    return true;
                }

                if (_mode == "ConnectToMaster")
                {
                    bool ok = ConnectNow(_targetIp, _targetPort, _targetAppId, gameVersion);
                    if (ok) { Applied = true; return false; }
                    _log.Warn("[photon] 直连失败，回退原逻辑");
                    return true;
                }

                bool applied = ApplyTo(_targetIp, _targetPort, _targetAppId, true);
                if (!applied)
                {
                    _log.Warn("[photon] UseMyServer 未生效: " + LastError + "，回退原逻辑（会连公网）");
                }
                return true;
            }
            catch (Exception e)
            {
                _log.Error("[photon] Prefix 异常，放行原逻辑: " + e.Message);
                return true;
            }
        }

        static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(空)";
            if (s.Length <= 8) return s;
            return s.Substring(0, 4) + "***" + s.Substring(s.Length - 2);
        }
    }
}
