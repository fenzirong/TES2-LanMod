using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace TES2.LanMod
{
    [BepInPlugin(LanModPlugin.PluginGuid, LanModPlugin.PluginName, LanModVersion.Value)]
    [BepInProcess("TheEscapists2.exe")]
    public class LanModPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "tes2.lanmod";
        public const string PluginName = "The Escapists 2 - LAN Co-op";

        static LanModPlugin _instance;
        ILog _log;

        ConfigEntry<bool> _enabled;
        ConfigEntry<bool> _autoHost;
        ConfigEntry<int> _gamePort;
        ConfigEntry<int> _maxPlayers;
        ConfigEntry<string> _playerName;
        ConfigEntry<string> _connectIp;
        ConfigEntry<string> _mapName;
        ConfigEntry<string> _photonAppId;
        ConfigEntry<int> _selfHostPort;
        ConfigEntry<string> _redirectMode;
        ConfigEntry<KeyCode> _probeKey;
        ConfigEntry<KeyCode> _uiKey;

        LanHost _host;
        LanClient _client;
        LanDiscovery _scanner;
        Harmony _harmony;

        bool _showUi = true;
        string _status = "未启动";
        string _stateLine = "";
        float _snapshotAccum;
        bool _stateErrorLogged;
        bool _ipEnumWarned;
        int _peerCount;
        ActorState _localState;
        ConfigEntry<bool> _autoDiscover;
        ConfigEntry<string> _probePorts;
        ConfigEntry<bool> _embedServer;
        ConfigEntry<int> _embedServerPort;
        volatile bool _scanning;
        volatile bool _scanDone;
        volatile System.Collections.Generic.List<PhotonEndpoint> _found;
        string _scanResult = "";

        // ------------------------------------------------------------------
        void Awake()
        {
            _instance = this;
            _log = new DelegateLog(
                delegate (string s) { Logger.LogInfo(s); },
                delegate (string s) { Logger.LogWarning(s); },
                delegate (string s) { Logger.LogError(s); },
                delegate (string s) { Logger.LogDebug(s); });
            PluginLog.Set(_log);

            string cfgDir = Path.Combine(Paths.PluginPath, "TES2LanMod");

            _enabled = Config.Bind("General", "Enabled", true, "总开关");
            _autoHost = Config.Bind("General", "AutoHost", false, "进游戏后自动开服");
            _gamePort = Config.Bind("Network", "GamePort", 47778, "联机 UDP 端口（主机侧）");
            _maxPlayers = Config.Bind("Network", "MaxPlayers", 4, "最大玩家数（含主机）");
            _playerName = Config.Bind("Network", "PlayerName", "Inmate", "玩家名");
            _connectIp = Config.Bind("Network", "ConnectIp", "", "非空则启动时直接连接该 IP 的主机");
            _mapName = Config.Bind("Network", "MapName", "", "广播/握手用的地图名（留空则显示场景名）");
            _photonAppId = Config.Bind("Photon", "PhotonAppId", "", "自建 Photon Server 时手填 AppId；留空则尝试从游戏配置读取");
            _selfHostPort = Config.Bind("Photon", "SelfHostPort", 5055, "自建 Photon Server 端口（UDP 5055）");
            _redirectMode = Config.Bind("Photon", "RedirectMode", "UseMyServer", "UseMyServer（官方 SelfHosted 路径，推荐）| ConnectToMaster | Off");
            _autoDiscover = Config.Bind("Photon", "AutoDiscover", true, "启动时自动扫描局域网并连接 Photon Server（ConnectIp 为空时生效）");
            _probePorts = Config.Bind("Photon", "ProbePorts", "4530,5055", "自动发现要探测的 TCP 端口（逗号分隔）");
            _embedServer = Config.Bind("Photon", "EmbedServer", true, "局域网里没有 Photon Server 时，本机自动内嵌一个（安装即可用）");
            _embedServerPort = Config.Bind("Photon", "EmbedServerPort", 5055, "内嵌服务端监听端口");
            _probeKey = Config.Bind("Keys", "ProbeKey", KeyCode.F9, "重新探测网络层并输出报告");
            _uiKey = Config.Bind("Keys", "UiKey", KeyCode.F10, "显示/隐藏面板");

            _log.Info("The Escapists 2 LAN Mod " + LanModVersion.Value + " 已加载");

            // 1) 探测（报告里能看到 AppID / HostType / ServerAddress）
            var kind = Redirect.Detect(_log);
            NetProbe.Run(cfgDir, _log);

            // 2) Photon 自建服重定向：走 PUN 自带的 SelfHosted 路径
            _harmony = new Harmony(PluginGuid);
            if (kind == TransportKind.Photon && PhotonLan.Init(_log))
            {
                string ip = string.IsNullOrEmpty(_connectIp.Value) ? "127.0.0.1" : _connectIp.Value;
                _status = PhotonLan.Patch(_harmony, ip, _selfHostPort.Value, _photonAppId.Value, _redirectMode.Value)
                    ? "Photon 已挂到 " + ip + ":" + _selfHostPort.Value
                    : "Photon 挂钩失败，见日志";
            }
            else if (kind == TransportKind.SteamSockets || kind == TransportKind.SteamLegacy)
            {
                Redirect.ExplainSteamPath(_log);
                _status = "Steam P2P：见日志中的局域网方案";
            }
            else
            {
                _status = "传输层未识别，使用独立 LAN 通道";
            }

            if (_autoDiscover.Value && string.IsNullOrEmpty(_connectIp.Value))
            {
                StartAutoScan();
            }
            if (_autoHost.Value) StartHost();
            if (!string.IsNullOrEmpty(_connectIp.Value)) StartClient(_connectIp.Value);
        }

        // ------------------------------------------------------------------
        void Update()
        {
            if (!_enabled.Value) return;

            if (Input.GetKeyDown(_probeKey.Value))
            {
                string p = NetProbe.Run(Path.Combine(Paths.PluginPath, "TES2LanMod"), _log);
                _status = p == null ? "探测失败" : "报告已输出";
            }
            if (Input.GetKeyDown(_uiKey.Value)) _showUi = !_showUi;

            // 自动扫描结果与是否在开服无关：不开服时也要消费（例如自动锁定并连接别人的服务端）
            PumpScan();

            if (_host != null)
            {
                _host.Tick();
                _peerCount = _host.PeerCount;
                _snapshotAccum += Time.deltaTime;
                if (_snapshotAccum >= 0.05f)
                {
                    _snapshotAccum = 0f;
                    PushSnapshot();
                }
            }
            if (_client != null) _client.Tick();
            if (_scanner != null) _scanner.Tick();
        }

        // ------------------------------------------------------------------
        // 开服 / 关服 / 加入
        // ------------------------------------------------------------------
        public void StartHost()
        {
            if (_host != null) return;
            if (_scanner != null) { _scanner.Dispose(); _scanner = null; }

            string map = string.IsNullOrEmpty(_mapName.Value) ? "Prison" : _mapName.Value;
            _host = new LanHost(_log, _playerName.Value, map, "", _maxPlayers.Value);
            _host.OnActorJoined += delegate (int id, string name)
            {
                _status = name + " 加入了 (id " + id + ")";
                _host.SendChat(name + " 加入了监狱");
            };
            _host.OnActorLeft += delegate (int id, string name)
            {
                _status = name + " 离开了";
            };
            _host.OnCmdReceived += delegate (int id, byte kind, byte[] body)
            {
                OnRemoteCommand(id, kind, body);
            };
            _host.OnChatReceived += delegate (int id, string text)
            {
                _log.Info("[chat] <" + id + "> " + text);
            };

            if (_host.Start(_gamePort.Value))
            {
                _status = "主机运行中 端口 " + _host.Port + "，局域网内可见";
                _log.Info("[plugin] 主机已开，端口 " + _host.Port);
            }
            else
            {
                _status = "开服失败（端口被占用？）";
                _host.Dispose();
                _host = null;
            }
        }

        public void StopHost()
        {
            if (_host == null) return;
            _host.Dispose();
            _host = null;
            _status = "主机已关闭";
            EnsureScanner();
        }

        public void StartClient(string ip)
        {
            if (_client != null) { _client.Dispose(); _client = null; }
            if (_scanner != null) { _scanner.Dispose(); _scanner = null; }

            _client = new LanClient(_log);
            _client.OnWelcome += delegate (string map)
            {
                _status = "已连接主机，地图 " + map + "，actorId=" + _client.MyActorId;
            };
            _client.OnRejected += delegate (string reason) { _status = "被拒绝: " + reason; };
            _client.OnSnapshot += ApplySnapshot;
            _client.OnChat += delegate (string text) { _log.Info("[chat] " + text); };
            _client.Connect(ip, _gamePort.Value, _playerName.Value);
            _status = "正在连接 " + ip + " ...";
        }

        /// <summary>本机内嵌服务端：局域网里没人当服务器时，自己就是服务器。</summary>
        public void StartEmbeddedServer()
        {
            if (PhotonLiteServer.Running)
            {
                _status = "内嵌服务端已在运行 udp/" + PhotonLiteServer.Port;
                return;
            }
            if (!PhotonLiteServer.Start(_embedServerPort.Value, _log, false))
            {
                _status = "内嵌服务端启动失败（端口被占用？）";
                return;
            }
            _status = "本机已作为服务器 udp/" + _embedServerPort.Value + "，其他人填本机 IP 即可加入";
            if (PhotonLan.Available)
            {
                if (PhotonLan.ApplyTo("127.0.0.1", _embedServerPort.Value, _photonAppId.Value, true))
                {
                    PhotonLan.ConnectNow("127.0.0.1", _embedServerPort.Value, _photonAppId.Value, "1.0");
                    _status = "本机服务器已就绪，已请求连接 127.0.0.1:" + _embedServerPort.Value;
                }
            }
        }
        /// <summary>后台扫描局域网里的 Photon Server，不阻塞主线程。</summary>
        public void StartAutoScan()
        {
            if (_scanning) return;
            _scanning = true;
            _scanDone = false;
            _scanResult = "扫描中…";
            _status = "正在局域网内寻找 Photon Server";
            string ports = _probePorts.Value;
            var t = new System.Threading.Thread(delegate ()
            {
                System.Collections.Generic.List<PhotonEndpoint> list = null;
                try { list = PhotonAuto.Scan(ports, 150, _log); }
                catch (Exception e) { _log.Error("[auto] 扫描异常: " + e.Message); }
                _found = list;
                _scanResult = PhotonAuto.LastReport;
                _scanDone = true;
            });
            t.IsBackground = true;
            t.Name = "TES2LanAutoScan";
            t.Start();
        }

        void PumpScan()
        {
            if (!_scanDone) return;
            _scanDone = false;
            _scanning = false;

            var list = _found;
            if (list == null || list.Count == 0)
            {
                if (_embedServer.Value)
                {
                    StartEmbeddedServer();
                    return;
                }
                _status = "没找到 Photon Server：先在局域网某台机器上启动它（或打开 EmbedServer）";
                return;
            }

            var ep = list[0];
            _status = "自动锁定 " + ep + "，正在连接";
            if (PhotonLan.ApplyTo(ep.Ip, ep.Port, _photonAppId.Value, true))
            {
                PhotonLan.ConnectNow(ep.Ip, ep.Port, _photonAppId.Value, "1.0");
                _status = "已自动连接 " + ep;
            }
            else
            {
                _status = "自动切服失败: " + PhotonLan.LastError;
            }
        }
        /// <summary>手动把 Photon 指向局域网服务器并立即连接（绕过游戏匹配流程）。</summary>
        public void ConnectSelfHost()
        {
            if (!PhotonLan.Available)
            {
                _status = "PUN 不可用: " + PhotonLan.Info;
                return;
            }
            string ip = string.IsNullOrEmpty(_connectIp.Value) ? "127.0.0.1" : _connectIp.Value;
            int port = _selfHostPort.Value;
            if (PhotonLan.ApplyTo(ip, port, _photonAppId.Value, true))
            {
                PhotonLan.ConnectNow(ip, port, _photonAppId.Value, "1.0");
                _status = "已请求连接 " + ip + ":" + port;
            }
            else
            {
                _status = "切服失败: " + PhotonLan.LastError;
            }
        }
        public void DisconnectClient()
        {
            if (_client == null) return;
            _client.Dispose();
            _client = null;
            _status = "已断开";
            EnsureScanner();
        }

        void EnsureScanner()
        {
            if (_scanner != null || _host != null) return;
            _scanner = new LanDiscovery(_log);
            _scanner.StartListening();
        }

        // ------------------------------------------------------------------
        // 状态采集（全部反射，避免硬依赖 Assembly-CSharp）
        // ------------------------------------------------------------------
        static Type GameType(string name) { return NetProbe.FindType(name); }

        ActorState CollectLocalState()
        {
            try
            {
                var gamerT = GameType("Gamer");
                if (gamerT == null) return null;
                var getPrimary = gamerT.GetMethod("GetPrimaryGamer", BindingFlags.Public | BindingFlags.Static);
                object gamer = getPrimary != null ? getPrimary.Invoke(null, null) : null;
                if (gamer == null) return null;

                var poField = gamerT.GetField("m_PlayerObject", BindingFlags.Public | BindingFlags.Instance);
                object player = poField != null ? poField.GetValue(gamer) : null;
                if (player == null) return null;

                var pt = player.GetType();
                var trField = pt.GetField("m_Transform", BindingFlags.Public | BindingFlags.Instance);
                object tr = trField != null ? trField.GetValue(player) : null;

                var st = new ActorState();
                st.Id = 0;
                st.Name = _playerName.Value;

                if (tr != null)
                {
                    var posProp = tr.GetType().GetProperty("position");
                    if (posProp != null)
                    {
                        object pos = posProp.GetValue(tr, null);
                        if (pos is Vector3) { var v = (Vector3)pos; st.X = v.x; st.Y = v.y; st.Z = v.z; }
                    }
                    var fwdProp = tr.GetType().GetProperty("forward");
                    if (fwdProp != null)
                    {
                        object fwd = fwdProp.GetValue(tr, null);
                        if (fwd is Vector3) { var f = (Vector3)fwd; st.Facing = Mathf.Atan2(f.x, f.z); }
                    }
                }

                var statsField = pt.GetField("m_CharacterStats", BindingFlags.Public | BindingFlags.Instance);
                object stats = statsField != null ? statsField.GetValue(player) : null;
                if (stats != null)
                {
                    var hpProp = stats.GetType().GetProperty("Health", BindingFlags.Public | BindingFlags.Instance);
                    if (hpProp != null)
                    {
                        object hp = hpProp.GetValue(stats, null);
                        if (hp is float) st.Hp = (float)hp;
                    }
                }
                return st;
            }
            catch (Exception e)
            {
                // 每 0.05s 调一次，只报第一次，避免刷屏
                if (!_stateErrorLogged)
                {
                    _stateErrorLogged = true;
                    _log.Debug("[plugin] 采集本地状态失败（后续同类错误不再重复）: " + e.Message);
                }
                return null;
            }
        }

        void PushSnapshot()
        {
            if (_host == null) return;
            var local = CollectLocalState();
            if (local == null) { _stateLine = "未进入关卡（找不到本地玩家）"; return; }
            _localState = local;
            _stateLine = "位置 " + local.X.ToString("F1") + "," + local.Y.ToString("F1") + "," + local.Z.ToString("F1") +
                         "  HP " + local.Hp.ToString("F0");
            var states = new ActorState[_peerCount + 1];
            states[0] = local;
            for (int i = 0; i < _peerCount; i++)
            {
                states[i + 1] = new ActorState { Id = i + 1, Name = "Remote" + (i + 1), Hp = 100f };
            }
            _host.BroadcastSnapshot(states);
        }

        /// <summary>
        /// 客户端发来的指令 -> 翻译成游戏里的 RPC。
        /// 桥接点就在这里：RPC 名从 probe_report.txt 里挑，例如
        ///   RpcInvoker.TryInvoke("Player", "SomeActionRPC", localPlayer, new object[]{ ... }, _log);
        /// </summary>
        void OnRemoteCommand(int actorId, byte kind, byte[] body)
        {
            _log.Info("[plugin] 收到指令 actor=" + actorId + " kind=" + kind + " len=" + (body == null ? 0 : body.Length));
            switch (kind)
            {
                case 1: // 握手/位置同步
                    break;
                case 2: // 交互请求
                    break;
                default:
                    break;
            }
        }

        void ApplySnapshot(ActorState[] states)
        {
            if (states == null) return;
            int n = 0;
            string first = "";
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i] == null) continue;
                if (states[i].Id == _client.MyActorId) continue;
                n++;
                if (first == "") first = states[i].Name;
            }
            _status = "同步中：远端 " + n + " 人" + (first == "" ? "" : "（" + first + "）");
            // 真正的落地：把 states[i] 写回游戏的远端玩家对象（需要知道玩家池的类型，
            // 见 README「3.2 快照落地」）。
        }

        // ------------------------------------------------------------------
        void OnGUI()
        {
            if (!_showUi) return;

            float y = 12f;
            GUI.Box(new Rect(8f, y - 4f, 470f, _host != null ? 210f : 330f), "");
            GUI.Label(new Rect(16f, y, 450f, 20f), "=== The Escapists 2 LAN ===");
            y += 22f;
            GUI.Label(new Rect(16f, y, 450f, 20f), "传输层: " + Redirect.Detected + "  " + (Redirect.DetectedDetail ?? ""));
            y += 20f;
            GUI.Label(new Rect(16f, y, 450f, 20f), "状态: " + _status);
            y += 20f;
            GUI.Label(new Rect(16f, y, 450f, 20f), "Photon: " + (PhotonLan.Available ? PhotonLan.Describe() : PhotonLan.Info));

            GUI.Label(new Rect(16f, y, 450f, 20f), "自动发现: " + (_scanning ? "扫描中…" : (_scanResult == "" ? "未扫描" : _scanResult)));
            y += 20f;
            GUI.Label(new Rect(16f, y, 450f, 20f), "本机: " + LocalIps());
            y += 24f;

            if (_host == null)
            {
                if (GUI.Button(new Rect(16f, y, 120f, 24f), "开服 (Host)")) StartHost();
                if (GUI.Button(new Rect(142f, y, 120f, 24f), "扫描局域网")) EnsureScanner();
                if (GUI.Button(new Rect(268f, y, 120f, 24f), "连自建服")) ConnectSelfHost();
                if (GUI.Button(new Rect(394f, y, 100f, 24f), "自动找服")) StartAutoScan();
                if (GUI.Button(new Rect(16f, y + 28f, 120f, 24f), "本机开服")) StartEmbeddedServer();
                y += 30f;

                if (_scanner != null)
                {
                    // 用快照：接收线程随时可能改字典，不能拿活视图去遍历
                    var rooms = _scanner.GetRoomsSnapshot();
                    GUI.Label(new Rect(16f, y, 450f, 20f), "发现 " + rooms.Count + " 个房间：");
                    y += 20f;
                    int drawn = 0;
                    for (int i = 0; i < rooms.Count; i++)
                    {
                        if (drawn++ >= 5) break;
                        var room = rooms[i];
                        GUI.Label(new Rect(24f, y, 300f, 20f), room.ToString());
                        if (GUI.Button(new Rect(330f, y - 2f, 120f, 22f), "加入")) StartClient(room.Address);
                        y += 24f;
                    }
                    if (rooms.Count == 0)
                    {
                        GUI.Label(new Rect(24f, y, 440f, 20f), "（等主机广播，最多 6 秒）");
                        y += 22f;
                    }
                }
            }
            else
            {
                GUI.Label(new Rect(16f, y, 450f, 20f), "端口 " + _host.Port + "  在线 " + _peerCount + "/" + (_maxPlayers.Value - 1));
                y += 22f;
                GUI.Label(new Rect(16f, y, 450f, 20f), "本地玩家: " + _stateLine);
                y += 24f;
                if (GUI.Button(new Rect(16f, y, 120f, 24f), "关服")) StopHost();
                y += 30f;
            }

            if (_client != null)
            {
                if (GUI.Button(new Rect(16f, y, 120f, 24f), "断开")) DisconnectClient();
                y += 30f;
            }

            GUI.Label(new Rect(16f, y, 450f, 20f), "F9 重新探测 / F10 隐藏面板");
        }

        string LocalIps()
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                        if (sb.Length > 0) sb.Append("  ");
                        sb.Append(ua.Address);
                    }
                }
                return sb.Length == 0 ? "无" : sb.ToString();
            }
            catch (Exception e)
            {
                if (!_ipEnumWarned)
                {
                    _ipEnumWarned = true;
                    PluginLog.Get().Debug("[plugin] 枚举本机 IP 失败（每帧调用，只报一次）: " + e.Message);
                }
                return "?";
            }
        }

        void OnDestroy()
        {
            try { if (_host != null) _host.Dispose(); }
            catch (Exception e) { PluginLog.Get().Warn("[plugin] 关闭主机失败: " + e.Message); }
            try { if (_client != null) _client.Dispose(); }
            catch (Exception e) { PluginLog.Get().Warn("[plugin] 关闭客户端失败: " + e.Message); }
            try { if (_scanner != null) _scanner.Dispose(); }
            catch (Exception e) { PluginLog.Get().Warn("[plugin] 关闭扫描器失败: " + e.Message); }
            try { if (_harmony != null) _harmony.UnpatchSelf(); }
            catch (Exception e) { PluginLog.Get().Warn("[plugin] 卸载 Harmony 补丁失败: " + e.Message); }
            try { PhotonLiteServer.Stop(); }
            catch (Exception e) { PluginLog.Get().Warn("[plugin] 停止内嵌服务端失败: " + e.Message); }
            _instance = null;
        }
    }
}


