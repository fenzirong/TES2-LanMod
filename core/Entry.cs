using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace TES2.LanMod.Core
{
    /// <summary>
    /// Core 的唯一入口，由 LanModLoader 在引擎启动后调用（后台线程）。
    /// 这里不碰 Unity API —— 只做 Photon 指向 + 起内嵌服务端 + 主线程重定向泵。
    /// 目标运行时：.NET Framework 3.5 / Mono 2.0 + C# 7.3（禁止 Task / Concurrent* / CancellationToken 等 net40+ API）。
    /// 不引用 HarmonyLib：Unity 5.5 的 mono 2.0 上 AccessTools.cctor 必炸（Round 2 LanMod.Core.log:987）。
    /// </summary>
    public static class Entry
    {
        // ---------------- 配置默认值 ----------------
        public const string IniFileName = "tes2_lanmod.ini";
        public const string DefaultAppId = "237e05b6-e2d4-4bb5-8685-bc3d2e5cf069";
        public const string DefaultServerHost = "127.0.0.1";
        public const int DefaultServerPort = 5055;

        /// <summary>内嵌服务端监听地址（可由 tes2_lanmod.ini 覆盖）。</summary>
        public static string ServerHost = DefaultServerHost;

        /// <summary>内嵌服务端监听端口（可由 tes2_lanmod.ini 覆盖）。</summary>
        public static int ServerPort = DefaultServerPort;

        /// <summary>PUN AppId（可由 tes2_lanmod.ini 覆盖，替代原先硬编码的魔数）。</summary>
        public static string AppId = DefaultAppId;

        /// <summary>实际生效的 ini 路径；null 表示未找到、走默认值。</summary>
        public static string ConfigPath { get; private set; }

        // ---------------- 服务端详细日志（默认关闭！） ----------------
        /// <summary>
        /// 内嵌服务端的逐包详细日志开关。默认 false：绝不能在正常对局里打开 ——
        /// 真机 2 人联机复盘里 verbose=true 让 PhotonLiteServer 在 UDP 收包线程上同步
        /// File.AppendAllText 刷出 77MB 的 LanMod.Core.log，把 PING/ACK 的时序全堵死，
        /// 两名玩家被同时踢下线。需要抓包时改 tes2_lanmod.ini 里的 VerboseLog=true。
        /// </summary>
        private static bool _verboseLog = false;

        /// <summary>当前是否开启服务端详细日志（诊断用）。</summary>
        public static bool VerboseLog { get { return _verboseLog; } }

        // ---------------- 生命周期状态 ----------------
        static bool _installed;
        static readonly object _gate = new object();

        static string _logPath;
        static ILog _log;

        /// <summary>停止标志：monitor 线程的唯一退出条件（替代固定 72000 次迭代上限）。</summary>
        private static volatile bool _stop;

        static Thread _watcher;
        static readonly object _watchGate = new object();
        static bool _exitHooked;

        // ---------------- 模组开关（LanGUI 面板读写，见 SetEnabled） ----------------
        /// <summary>
        /// 模组是否启用。关闭时完全退回原版 Photon Cloud 行为：
        /// 不重定向、不拦公网连接、不跑内嵌服务端、不动加密。
        /// </summary>
        private static volatile bool _enabled = true;

        /// <summary>开关状态迁移的唯一互斥（Stop/Start 服务端 + 反射还原必须串行）。</summary>
        static readonly object _toggleLock = new object();

        /// <summary>当前是否启用（面板读取；任意线程安全）。</summary>
        public static bool Enabled { get { return _enabled; } }

        // ---------------- 自适应轮询参数 ----------------
        const int PollWaitingMs = 200;       // 等 PUN 类型 / ServerSettings / 首次指向
        const int PollIdleMs = 1000;         // 已指向且空闲
        const int PollErrorBackoffMs = 2000; // 连续异常退避
        const int ModDisabledPollMs = 500;   // 模组关闭时的纯待机轮询（不碰 Photon）
        const int WatcherStateDisabled = 2;  // RedirectLoop.lastState 的第三态：关闭待机
        const int SleepSliceMs = 100;
        const int ReapplyIntervalMs = 15000; // 定时强制重放一次指向，兜住游戏重连重置

        static int _nextReapplyTick;

        // ---------------- 主线程重定向泵参数 ----------------
        // 实测 output_log.txt:264-296：进主菜单 / 点「浏览游戏」「开始游戏」时游戏自己会
        // ConnectToRegion(cn) → ns-cn.exitgames.com:5058，等玩家点「连接局域网服务器」时
        // Photon 卡在 Connecting，ConnectToMaster 直接被 PUN 拒绝。
        // 因为 PUN 的连接状态只能在 Unity 主线程可靠地观察与切换，所以改由 LanGUI.Update
        // 每帧驱动 PumpMainThreadRedirect()（150ms 节流 + 1500ms 冷却，绝不会自激循环）。
        const int RedirectPumpIntervalMs = 150;   // 主线程泵最小间隔
        const int RedirectCooldownMs = 1500;      // 触发改道后的冷却，防「自己连自己又被自己拦」
        const string PublicMasterHostFragment = "exitgames.com";

        static int _nextPumpTick;                 // 下次允许泵的时间点（Environment.TickCount 空间）
        static bool _pumpThrottleActive;          // _nextPumpTick 是否已初始化（TickCount 上电 24.8 天后会转负，不能用 0 当哨兵）
        static int _redirectCooldownUntil;        // 冷却截止时间点
        static bool _redirectCooldownActive;      // 是否处于冷却期（同上，不用 0 当哨兵）
        static int _redirectStreak;               // 连续改道次数（连续失败时退避）
        static int _redirectCount;                // 累计改道次数（诊断用）

        /// <summary>运行时重定向（拦截公网连接）累计次数，诊断用。</summary>
        public static int RedirectCount { get { return _redirectCount; } }

        // ---------------- 日志（带限流） ----------------
        static readonly object _logLock = new object();
        static readonly Dictionary<string, int> _throttleTicks = new Dictionary<string, int>(StringComparer.Ordinal);
        static int _logFailures;
        static string _lastLogError;
        static readonly List<string> _resolveNotes = new List<string>();

        /// <summary>日志落盘失败次数（诊断用；日志本身无法记录自己的失败）。</summary>
        public static int LogWriteFailures { get { return _logFailures; } }

        /// <summary>最后一次日志落盘错误。</summary>
        public static string LastLogError { get { return _lastLogError; } }

        // ---------------- 日志体积守卫（防 77MB 落在 UDP 收包线程上堵死 I/O） ----------------
        /// <summary>每写多少行才 stat 一次文件（stat 本身也有开销，不能每行做）。</summary>
        const int LogSizeCheckEveryWrites = 200;

        /// <summary>单文件体积上限 2MB；超过就轮转，LanMod.Core.log 永不会无界增长。</summary>
        const long LogMaxBytes = 2L * 1024 * 1024;

        /// <summary>轮转后备文件名后缀（覆盖式，只保留一份历史）。</summary>
        const string LogRotationSuffix = ".old";

        static int _logWriteCount;
        static int _logRotations;

        /// <summary>日志轮转次数（诊断用）。</summary>
        public static int LogRotations { get { return _logRotations; } }

        public static void Install()
        {
            lock (_gate)
            {
                if (_installed) return;
                _installed = true;
            }

            _stop = false;

            try
            {
                _logPath = CombinePath(ResolveBaseDir(), "LanMod.Core.log");
                _log = new DelegateLog(
                    delegate (string s) { Write("INFO  " + s); },
                    delegate (string s) { Write("WARN  " + s); },
                    delegate (string s) { Write("ERROR " + s); },
                    delegate (string s) { });

                Write("=== TES2 LAN Core Install ===");
                Write("app=" + AppDomain.CurrentDomain.FriendlyName);
                Write("time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Write("log=" + _logPath + "  (dir 探测: " + DescribeResolveNotes() + ")");

                // 0) 先挂退出钩子，保证进程结束时能停掉监视线程
                HookProcessExit();

                // 1) 可选配置（AppId / ServerIp / ServerPort / Enabled / VerboseLog）
                LoadConfig();
                Write("enabled=" + _enabled + "（Enabled=false 时完全走原版 Photon Cloud）");
                Write("verboseLog=" + _verboseLog +
                      "（false = 不在 UDP 收包线程上逐包落盘；ini 里 VerboseLog=true 可开）");

                // 2) 探测传输层
                TransportKind kind = Redirect.Detect(_log);
                Write("transport=" + kind + " (" + (Redirect.DetectedDetail ?? "") + ")");

                // 3) Photon 重定向（把游戏连到本机内嵌服务端）
                bool photonReady = PhotonLan.Init(_log);
                Write("photonReady=" + photonReady + "  " + (PhotonLan.Info ?? ""));

                // 3.5) 说明：不再尝试 Harmony 打补丁（Unity 5.5 / mono 2.0 上必抛
                //      HarmonyLib.AccessTools TypeInitializationException），
                //      公网连接改为运行时由 PumpMainThreadRedirect() 在主线程拦截改道。
                // ★ 监视线程「始终」启动：关闭态它只在 500ms 待机里空转，PUN 未就绪也一样，
                //   这样后面在面板上打开开关能立刻接管，不需要重启游戏。
                if (!photonReady)
                    Write("Photon 尚未就绪：监视线程仍会启动并待机等 PUN 类型出现");
                StartRedirectWatcher();

                // 3.6) 首次 ApplyTo 之前抓一份原版 Photon 配置，供关闭模组时干净还原。
                //      关闭态下不会 ApplyTo，抓取推迟到 SetEnabled(true) 里再做。
                if (_enabled) EnsureOriginalSettingsCaptured();

                // 4) 内嵌服务端
                if (_enabled)
                {
                    // ★ verbose 必须是 _verboseLog（默认 false）。硬编码 true 会让 PhotonLiteServer
                    //   在 UDP 收包线程上同步刷文件，真机 2 人局直接刷到 77MB 堵死 PING/ACK。
                    bool srv = PhotonLiteServer.Start(ServerPort, _log, _verboseLog);
                    Write("embedded server = " + srv + " on " + ServerHost + ":udp/" + ServerPort +
                          "  verbose=" + _verboseLog);
                }
                else
                {
                    Write("模组已关闭（Enabled=false）：不启动内嵌服务端，也不重定向 Photon");
                    PostStatusSafe("模组已关闭（原版模式）");
                }

                Write("redirectPump=主线程拦截已就绪（节流 " + RedirectPumpIntervalMs +
                      "ms / 冷却 " + RedirectCooldownMs + "ms，由 LanGUI.Update 驱动）");

                Write("=== Install 完成 ===");
            }
            catch (Exception e)
            {
                Write("!! Install 异常: " + e);
            }
        }

        /// <summary>停止监视线程（可重复调用；进程退出时自动触发）。</summary>
        public static void Shutdown()
        {
            bool already = _stop;
            _stop = true;

            Thread t;
            lock (_watchGate) { t = _watcher; }

            try
            {
                if (t != null && t.IsAlive && !object.ReferenceEquals(t, Thread.CurrentThread))
                    t.Join(500);
            }
            catch (Exception e)
            {
                LogDiagThrottled("shutdown", "等待监视线程退出失败（忽略）: " + e.Message, 60000);
            }

            if (!already)
                LogDiag("shutdown", "Shutdown: _stop=true，重定向监视线程已停止");
        }

        static void HookProcessExit()
        {
            if (_exitHooked) return;
            try
            {
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                _exitHooked = true;
                LogDiag("shutdown", "已挂钩 AppDomain.ProcessExit");
            }
            catch (Exception e)
            {
                // 某些 Mono 版本不允许在非主线程加 ProcessExit 处理器；退化为主线程自己调 Shutdown()
                LogDiagThrottled("shutdown", "ProcessExit 挂钩失败（离开游戏时改由 Tick 兜底）: " + e.Message, 60000);
            }
        }

        static void OnProcessExit(object sender, EventArgs e)
        {
            // ProcessExit 里再抛异常会被 CLR 吞掉并打断后续处理器，这里必须自吞
            try { Shutdown(); }
            catch (Exception) { }
        }

        // ==================================================================
        // 模组总开关（面板 LanGUI 调用）
        // ------------------------------------------------------------------
        // 关闭 = 完全回到原版：停内嵌服务端（释放 udp/5055）、把 ServerSettings 还原成
        // 首启动时快照里的值、断开本机连接、主线程泵与监视线程全部停手。
        // 开启 = 反向再来一遍：起服务端、重指向、关加密、就绪。
        // 全程 net35 反射 + lock，不引任何 net40+ API。
        // ==================================================================

        /// <summary>
        /// 打开/关闭模组。任意线程可调（内部 lock 串行化）；重复设置同一状态直接返回。
        /// </summary>
        public static void SetEnabled(bool enabled)
        {
            lock (_toggleLock)
            {
                if (_enabled == enabled) return;   // 已经是目标状态：不重复动作（避免重复 Stop/Start）
                _enabled = enabled;

                if (!enabled)
                {
                    Write("[toggle] 模组已关闭（恢复原版模式）");

                    // 1) 先停服务端，释放 udp/5055，免得原版模式还占着端口
                    try { PhotonLiteServer.Stop(); }
                    catch (Exception e) { LogDiagThrottled("toggle.error", "停止内嵌服务端失败: " + e.Message, 10000); }

                    // 2) 还原原版 Photon 配置（HostType / ServerAddress / ServerPort / EncryptionMode）
                    try { RestoreOriginalSettings(); }
                    catch (Exception e) { LogDiagThrottled("toggle.error", "还原原版 Photon 配置异常: " + e.Message, 10000); }

                    // 3) 断开仍挂在「本机内嵌服务端」上的那条连接，并清理 peer 缓存的局域网 MasterServerAddress
                    try { TryDisconnectIfBusy(); }
                    catch (Exception e) { LogDiagThrottled("toggle.error", "断开本机连接异常: " + e.Message, 5000); }
                    try { ClearPeerLanMasterAddress(); }
                    catch (Exception e) { LogDiagThrottled("toggle.error", "清理 MasterServerAddress 异常: " + e.Message, 5000); }

                    // 4) 面板状态
                    PostStatusSafe("模组已关闭（原版模式）");
                    return;
                }

                Write("[toggle] 模组已启用");

                // 1) 起内嵌服务端（可能在关闭期间被 Stop 过；Running 为 false 才重开）
                try
                {
                    if (!PhotonLiteServer.Running)
                    {
                        bool srv = PhotonLiteServer.Start(ServerPort, _log, _verboseLog);
                        Write("[toggle] 内嵌服务端 = " + srv + " on " + ServerHost + ":udp/" + ServerPort +
                              "  verbose=" + _verboseLog);
                    }
                }
                catch (Exception e) { LogDiagThrottled("toggle.error", "启动内嵌服务端失败: " + e.Message, 10000); }

                // 2) 重新指向 + 关加密（ApplyTo 有幂等缓存，先清标志再打）
                try
                {
                    EnsureOriginalSettingsCaptured();   // 首次 ApplyTo 之前抓原版配置
                    PhotonLan.ResetAppliedFlag();
                    TryDisableEncryption();
                    bool ok = PhotonLan.ApplyTo(ServerHost, ServerPort, null, true);
                    Write("[toggle] 重新指向 " + ServerHost + ":" + ServerPort + " ok=" + ok +
                          (ok ? "" : "  err=" + (PhotonLan.LastError ?? "未知")));
                }
                catch (Exception e) { LogDiagThrottled("toggle.error", "重新指向异常: " + e.Message, 10000); }

                // 3) 面板状态
                PostStatusSafe("模组已启用，就绪");
            }
        }

        /// <summary>投递面板状态；UI 通道不可用（如 GUI 尚未创建）时静默忽略。</summary>
        static void PostStatusSafe(string text)
        {
            try { LanGUI.PostStatus(text); }
            catch (Exception) { }
        }

        /// <summary>取 PhotonNetwork.PhotonServerSettings 实例（未初始化时为 null）。</summary>
        static object GetSettingsObject()
        {
            EnsurePhotonReflection();
            if (_pnSettingsField == null) return null;
            try { return _pnSettingsField.GetValue(null); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 首次覆盖前抓一份原版 Photon 配置（只抓一次）。必须在第一次 PhotonLan.ApplyTo 之前调用，
        /// 否则抓到的是我们自己写进去的 127.0.0.1:5055，关闭时"还原"等于没还原。
        /// 返回 true 表示快照可用。
        /// </summary>
        static bool EnsureOriginalSettingsCaptured()
        {
            lock (_origGate)
            {
                if (_origCaptured) return true;

                object ss = GetSettingsObject();
                if (ss == null)
                {
                    LogDiagThrottled("toggle", "PhotonServerSettings 未就绪，暂不抓取原版 Photon 配置（稍后重试）", 30000);
                    return false;
                }

                try
                {
                    if (PhotonLan.Applied)
                    {
                        LogDiagThrottled("toggle", "Photon 已被重定向，原版配置无法再完整捕获（关闭时使用兜底还原）", 60000);
                        return false;
                    }

                    string appId = PhotonLan.ReadAppId();
                    if (string.IsNullOrEmpty(appId))
                    {
                        LogDiagThrottled("toggle", "AppID 为空（PhotonServerSettings 尚未初始化），稍后重试抓取", 30000);
                        return false;
                    }

                    // 注意：原版 Photon Cloud / BestRegion 模式下 ServerAddress 本来就是空串 ""，
                    // 不能因为空串就拒绝捕获！但要避免误抓已经写进去的局域网地址。
                    object addr = _ssServerAddrField != null ? _ssServerAddrField.GetValue(ss) : null;
                    string addrStr = (addr as string) ?? string.Empty;
                    if (addrStr == "127.0.0.1" || (!string.IsNullOrEmpty(ServerHost) && addrStr == ServerHost))
                    {
                        LogDiagThrottled("toggle", "ServerAddress 已是局域网地址(" + addrStr + ")，跳过捕获原版快照", 60000);
                        return false;
                    }

                    _origHostType = _ssHostTypeField != null ? _ssHostTypeField.GetValue(ss) : null;
                    _origServerAddress = addrStr;
                    _origAppId = appId;

                    _origPortCaptured = false;
                    if (_ssPortField != null)
                    {
                        try
                        {
                            _origServerPort = Convert.ToInt32(_ssPortField.GetValue(ss));
                            _origPortCaptured = true;
                        }
                        catch (Exception) { _origPortCaptured = false; }
                    }

                    CaptureOriginalEncryptionMode(ss);
                    _origCaptured = true;

                    Write("[toggle] 已记录原版 Photon 配置：HostType=" + (_origHostType ?? "(空)") +
                          " ServerAddress=" + (_origServerAddress.Length == 0 ? "(空/云模式)" : _origServerAddress) +
                          " ServerPort=" + (_origPortCaptured ? _origServerPort.ToString() : "(空)") +
                          " EncryptionMode=" + DescribeEncSnapshot());
                    return true;
                }
                catch (Exception e)
                {
                    LogDiagThrottled("toggle.error", "抓取原版 Photon 配置失败: " + e.Message, 10000);
                    return false;
                }
            }
        }

        /// <summary>EncryptionMode 优先从 ServerSettings 抓，退化到 networkingPeer（大多数 PUN 版本只在 peer 上）。</summary>
        static void CaptureOriginalEncryptionMode(object ss)
        {
            _origEncSource = EncSourceNone;
            _origEncValue = null;

            try
            {
                if (_ssEncProp != null)
                {
                    _origEncValue = _ssEncProp.GetValue(ss, null);
                    _origEncSource = EncSourceSettings;
                    return;
                }
                if (_ssEncField != null)
                {
                    _origEncValue = _ssEncField.GetValue(ss);
                    _origEncSource = EncSourceSettings;
                    return;
                }
            }
            catch (Exception e)
            {
                LogDiagThrottled("toggle.error", "读取 ServerSettings.EncryptionMode 失败: " + e.Message, 30000);
            }

            try
            {
                object peer = GetNetworkingPeer();
                if (peer == null) return;   // 还没连接过：没有可抓的 peer 级加密状态

                if (_peerEncProp != null)
                {
                    _origEncValue = _peerEncProp.GetValue(peer, null);
                    _origEncSource = EncSourcePeer;
                }
                else if (_peerEncField != null)
                {
                    _origEncValue = _peerEncField.GetValue(peer);
                    _origEncSource = EncSourcePeer;
                }
            }
            catch (Exception e)
            {
                LogDiagThrottled("toggle.error", "读取 NetworkingPeer.EncryptionMode 失败: " + e.Message, 30000);
            }
        }

        /// <summary>把快照写回 Photon（关闭模组时调用）；即使未捕获到快照也会兜底恢复 Photon Cloud 模式。</summary>
        static bool RestoreOriginalSettings()
        {
            lock (_origGate)
            {
                object ss = GetSettingsObject();
                if (ss == null)
                {
                    LogDiagThrottled("toggle", "PhotonServerSettings 未就绪，无法还原原版配置", 30000);
                    return false;
                }

                try
                {
                    if (_origCaptured)
                    {
                        if (_ssHostTypeField != null && _origHostType != null)
                            _ssHostTypeField.SetValue(ss, _origHostType);
                        // 必须无条件写回（包含空串 ""），否则官方 Photon Cloud 模式下仍残留 127.0.0.1
                        if (_ssServerAddrField != null)
                            _ssServerAddrField.SetValue(ss, _origServerAddress ?? string.Empty);
                        if (_ssPortField != null && _origPortCaptured)
                            _ssPortField.SetValue(ss, _origServerPort);
                        if (_ssAppIdField != null && !string.IsNullOrEmpty(_origAppId))
                            _ssAppIdField.SetValue(ss, _origAppId);

                        if (_origEncSource == EncSourceSettings && _origEncValue != null)
                        {
                            if (_ssEncProp != null) _ssEncProp.SetValue(ss, _origEncValue, null);
                            else if (_ssEncField != null) _ssEncField.SetValue(ss, _origEncValue);
                        }
                        else if (_origEncSource == EncSourcePeer && _origEncValue != null)
                        {
                            object peer = GetNetworkingPeer();
                            if (peer != null)
                            {
                                if (_peerEncProp != null) _peerEncProp.SetValue(peer, _origEncValue, null);
                                else if (_peerEncField != null) _peerEncField.SetValue(peer, _origEncValue);
                            }
                        }

                        PhotonLan.ResetAppliedFlag();

                        Write("[toggle] 已还原原版 Photon 配置：HostType=" + (_origHostType ?? "(空)") +
                              " ServerAddress=" + (string.IsNullOrEmpty(_origServerAddress) ? "(空/云模式)" : _origServerAddress) +
                              " ServerPort=" + (_origPortCaptured ? _origServerPort.ToString() : "(空)") +
                              " EncryptionMode=" + DescribeEncSnapshot());
                        return true;
                    }

                    // 兜底：若此前未能抓到快照，仍把 HostType 切回 BestRegion/PhotonCloud 并清空 ServerAddress，
                    // 绝不能把游戏留在 SelfHosted + 127.0.0.1:5055
                    object fallbackHost = null;
                    if (_ssHostTypeField != null && _ssHostTypeField.FieldType.IsEnum)
                    {
                        try { fallbackHost = Enum.Parse(_ssHostTypeField.FieldType, "BestRegion", true); }
                        catch (Exception)
                        {
                            try { fallbackHost = Enum.Parse(_ssHostTypeField.FieldType, "PhotonCloud", true); }
                            catch (Exception) { fallbackHost = null; }
                        }
                        if (fallbackHost != null) _ssHostTypeField.SetValue(ss, fallbackHost);
                    }
                    if (_ssServerAddrField != null) _ssServerAddrField.SetValue(ss, string.Empty);
                    if (_ssPortField != null) _ssPortField.SetValue(ss, 5055);
                    PhotonLan.ResetAppliedFlag();

                    Write("[toggle] 无原版快照，已按兜底恢复 Photon Cloud：HostType=" + (fallbackHost ?? "(未改)") +
                          " ServerAddress=(空/云模式) ServerPort=5055");
                    return true;
                }
                catch (Exception e)
                {
                    LogDiagThrottled("toggle.error", "还原原版 Photon 配置失败: " + e.Message, 10000);
                    return false;
                }
            }
        }

        /// <summary>清理 NetworkingPeer.MasterServerAddress 里残留的局域网地址，避免关闭模组后重连继续找 127.0.0.1。</summary>
        static void ClearPeerLanMasterAddress()
        {
            object peer = GetNetworkingPeer();
            if (peer == null) return;
            try
            {
                string cur = null;
                if (_peerMasterAddrProp != null) cur = _peerMasterAddrProp.GetValue(peer, null) as string;
                else if (_peerMasterAddrField != null) cur = _peerMasterAddrField.GetValue(peer) as string;

                if (string.IsNullOrEmpty(cur)) return;
                if (cur.IndexOf("127.0.0.1", StringComparison.OrdinalIgnoreCase) < 0 &&
                    (string.IsNullOrEmpty(ServerHost) || cur.IndexOf(ServerHost, StringComparison.OrdinalIgnoreCase) < 0))
                    return;

                if (_peerMasterAddrProp != null && _peerMasterAddrProp.CanWrite)
                    _peerMasterAddrProp.SetValue(peer, string.Empty, null);
                else if (_peerMasterAddrField != null)
                    _peerMasterAddrField.SetValue(peer, string.Empty);

                Write("[toggle] 已清理 networkingPeer.MasterServerAddress（原值=" + cur + "）");
            }
            catch (Exception) { }
        }

        static string DescribeEncSnapshot()
        {
            if (_origEncSource == EncSourceNone) return "(未捕获)";
            return (_origEncValue == null ? "(空)" : _origEncValue.ToString()) +
                   (_origEncSource == EncSourceSettings ? " @ServerSettings" : " @networkingPeer");
        }

        // ==================================================================
        // 配置：可选 tes2_lanmod.ini（key=value）
        // ==================================================================

        static void LoadConfig()
        {
            ServerHost = DefaultServerHost;
            ServerPort = DefaultServerPort;
            AppId = DefaultAppId;
            _enabled = true;      // 缺省启用；只有显式 Enabled=false/0 才进原版模式
            _verboseLog = false;  // ★ 缺省关闭：详细日志会把 UDP 收包线程拖死
            ConfigPath = null;

            string path = FindIni();
            if (path == null)
            {
                Write("config=默认值（未找到 " + IniFileName +
                      "：AppId=" + Mask(AppId) + " Host=" + ServerHost + " Port=" + ServerPort +
                      " Enabled=" + _enabled + " VerboseLog=" + _verboseLog + "）");
                return;
            }

            ConfigPath = path;
            int accepted = 0, skipped = 0;

            try
            {
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i] == null ? string.Empty : lines[i].Trim();
                    if (line.Length == 0) continue;
                    if (line[0] == '#' || line[0] == ';' || line[0] == '[') continue;

                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                    {
                        skipped++;
                        LogDiagThrottled("config", "第 " + (i + 1) + " 行缺少 '='，已跳过: " + line, 60000);
                        continue;
                    }

                    string key = line.Substring(0, eq).Trim();
                    string val = Unquote(line.Substring(eq + 1).Trim());

                    if (ApplySetting(key, val)) accepted++;
                    else
                    {
                        skipped++;
                        LogDiagThrottled("config", "未知/无效配置项，已跳过: " + key + "=" + val, 60000);
                    }
                }
            }
            catch (Exception e)
            {
                Write("读取 " + IniFileName + " 失败（回退默认值）: " + e.Message);
                return;
            }

            Write("config=" + ConfigPath + "  生效=" + accepted + " 跳过=" + skipped +
                  "  AppId=" + Mask(AppId) + " Host=" + ServerHost + " Port=" + ServerPort +
                  " Enabled=" + _enabled + " VerboseLog=" + _verboseLog);
        }

        static bool ApplySetting(string key, string val)
        {
            if (key == null) return false;
            if (val == null) val = string.Empty;

            string k = key.Replace("_", string.Empty).Replace("-", string.Empty).Replace(" ", string.Empty).ToLowerInvariant();
            if (k.Length == 0) return false;

            switch (k)
            {
                case "appid":
                case "app":
                case "applicationid":
                    if (val.Length == 0) return false;
                    AppId = val;
                    return true;

                case "serverip":
                case "serveraddress":
                case "host":
                case "ip":
                case "address":
                    if (val.Length == 0) return false;
                    ServerHost = val;
                    return true;

                case "serverport":
                case "port":
                    int p;
                    if (!int.TryParse(val, out p) || p <= 0 || p > 65535) return false;
                    ServerPort = p;
                    return true;

                case "enabled":
                case "enable":
                case "modenabled":
                    bool on;
                    if (!TryParseBool(val, out on)) return false;
                    _enabled = on;
                    return true;

                case "verboselog":
                case "verbose":
                case "logverbose":
                case "serververbose":
                    bool vlog;
                    if (!TryParseBool(val, out vlog)) return false;
                    _verboseLog = vlog;
                    return true;
            }
            return false;
        }

        /// <summary>解析 ini 里的布尔值：true/false、1/0、yes/no、on/off（大小写不敏感）。</summary>
        static bool TryParseBool(string val, out bool result)
        {
            result = false;
            if (string.IsNullOrEmpty(val)) return false;

            string v = val.Trim().ToLowerInvariant();
            if (v == "1" || v == "true" || v == "yes" || v == "on" || v == "开" || v == "启用")
            {
                result = true;
                return true;
            }
            if (v == "0" || v == "false" || v == "no" || v == "off" || v == "关" || v == "关闭" || v == "禁用")
            {
                result = false;
                return true;
            }
            return false;
        }

        static string Unquote(string v)
        {
            if (v == null) return string.Empty;
            if (v.Length >= 2)
            {
                char a = v[0], b = v[v.Length - 1];
                if ((a == '"' && b == '"') || (a == '\'' && b == '\''))
                    return v.Substring(1, v.Length - 2);
            }
            return v;
        }

        static string FindIni()
        {
            List<string> dirs = new List<string>();
            AddDir(dirs, SafeExeDir());
            AddDir(dirs, SafeCwd());
            string asmDir = SafeAssemblyDir();
            AddDir(dirs, asmDir);
            AddDir(dirs, SafeParent(asmDir)); // 插件放在子目录（如 BepInEx/plugins/xxx）时的上一级

            for (int i = 0; i < dirs.Count; i++)
            {
                try
                {
                    string full = CombinePath(dirs[i], IniFileName);
                    if (File.Exists(full)) return full;
                }
                catch (Exception e)
                {
                    LogDiagThrottled("config", "探测 " + dirs[i] + " 失败: " + e.Message, 60000);
                }
            }
            return null;
        }

        static void AddDir(List<string> dirs, string dir)
        {
            if (dirs == null || string.IsNullOrEmpty(dir)) return;
            string norm;
            try { norm = Path.GetFullPath(dir); }
            catch (Exception e)
            {
                LogDiagThrottled("config", "规范化路径失败(" + dir + "): " + e.Message, 60000);
                return;
            }
            for (int i = 0; i < dirs.Count; i++)
            {
                if (string.Equals(dirs[i], norm, StringComparison.OrdinalIgnoreCase)) return;
            }
            dirs.Add(norm);
        }

        static string SafeExeDir()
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
            catch (Exception e)
            {
                _resolveNotes.Add("argv[0] 探测异常: " + e.Message);
            }
            return null;
        }

        static string SafeCwd()
        {
            try
            {
                string cwd = Directory.GetCurrentDirectory();
                if (!string.IsNullOrEmpty(cwd)) return cwd;
                _resolveNotes.Add("cwd 为空");
            }
            catch (Exception e)
            {
                _resolveNotes.Add("cwd 探测异常: " + e.Message);
            }
            return null;
        }

        static string SafeAssemblyDir()
        {
            try
            {
                string loc = typeof(Entry).Assembly.Location;
                if (!string.IsNullOrEmpty(loc))
                {
                    string d = Path.GetDirectoryName(loc);
                    if (!string.IsNullOrEmpty(d)) return d;
                }
                _resolveNotes.Add("Assembly.Location 为空");
            }
            catch (Exception e)
            {
                _resolveNotes.Add("Assembly.Location 探测异常: " + e.Message);
            }
            return null;
        }

        /// <summary>
        /// 日志落盘目录。Unity 5.5 的 Mono 里 BaseDirectory 可能返回 null，
        /// 所以按 exe 目录 → 当前目录 → 程序集目录 → 临时目录依次回退，并把回退原因记进 _resolveNotes。
        /// </summary>
        static string ResolveBaseDir()
        {
            string d = SafeExeDir();
            if (!string.IsNullOrEmpty(d)) return d;

            d = SafeCwd();
            if (!string.IsNullOrEmpty(d)) return d;

            d = SafeAssemblyDir();
            if (!string.IsNullOrEmpty(d)) return d;

            _resolveNotes.Add("全部目录均不可用，回退到临时目录");
            try { return Path.GetTempPath(); }
            catch (Exception e)
            {
                _resolveNotes.Add("临时目录探测异常: " + e.Message);
                return ".";
            }
        }

        static string SafeParent(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return null;
            try
            {
                DirectoryInfo p = Directory.GetParent(dir);
                return p == null ? null : p.FullName;
            }
            catch (Exception e)
            {
                _resolveNotes.Add("父目录探测异常: " + e.Message);
                return null;
            }
        }

        static string DescribeResolveNotes()
        {
            if (_resolveNotes.Count == 0) return "无回退";
            return string.Join(" | ", _resolveNotes.ToArray());
        }

        static string CombinePath(string a, string b)
        {
            // net35 的 Path.Combine 只有 2 参重载
            if (string.IsNullOrEmpty(a)) return b;
            if (string.IsNullOrEmpty(b)) return a;
            return Path.Combine(a, b);
        }

        static string Mask(string s)
        {
            if (string.IsNullOrEmpty(s)) return "(空)";
            if (s.Length <= 10) return s;
            return s.Substring(0, 4) + "***" + s.Substring(s.Length - 2);
        }

        // ==================================================================
        // Photon 重定向
        // ==================================================================

        /// <summary>
        /// 关掉 Photon 的载荷加密。客户端会先发 InitEncryption 期待服务端公钥，
        /// 自建服务端不实现 DH 时它会一直重试认证。EncryptionMode 枚举的 None = 0。
        /// 反射成员只解析一次（PUN 类型晚加载时会自动重试）。
        /// </summary>
        static bool TryDisableEncryption()
        {
            try
            {
                EnsurePhotonReflection();
                if (_pnType == null)
                {
                    LogDiagThrottled("enc", "PhotonNetwork 未就绪，跳过关闭加密", 30000);
                    return false;
                }

                object peer = GetNetworkingPeer();
                if (peer == null)
                {
                    LogDiagThrottled("enc", "networkingPeer 为 null（尚未连接），跳过关闭加密", 30000);
                    return false;
                }

                FieldInfo fEnc = _peerEncField;
                PropertyInfo pEnc = _peerEncProp;
                if (fEnc == null && pEnc == null)
                {
                    LogDiagThrottled("enc", "NetworkingPeer 上找不到 EncryptionMode 成员", 120000);
                    return false;
                }

                if (fEnc != null) fEnc.SetValue(peer, Enum.ToObject(fEnc.FieldType, 0));
                else pEnc.SetValue(peer, Enum.ToObject(pEnc.PropertyType, 0), null);

                LogDiagThrottled("enc", "EncryptionMode 已置 None", 120000);
                return true;
            }
            catch (Exception e)
            {
                LogDiagThrottled("enc.error", "关闭加密异常: " + e.Message, 10000);
                return false;
            }
        }

        static void StartRedirectWatcher()
        {
            lock (_watchGate)
            {
                if (_watcher != null && _watcher.IsAlive)
                {
                    LogDiag("watcher", "重定向监视线程已在运行，跳过重复启动");
                    return;
                }

                Thread t = new Thread(RedirectLoop);
                t.IsBackground = true;
                t.Name = "LanModRedirectWatcher";
                _watcher = t;
                _nextReapplyTick = Environment.TickCount + ReapplyIntervalMs;
                t.Start();
            }
            Write("重定向监视线程已启动（自适应轮询 " + PollWaitingMs + "/" + PollIdleMs + "ms，_stop 控制退出）");
        }

        /// <summary>
        /// 监视线程主体：不再按固定 72000 次（2 小时）自杀，也不再 10Hz 无脑反射。
        /// 未就绪/刚指向时快轮询，已指向且空闲时降到 1s；连续异常退避到 2s。
        /// </summary>
        static void RedirectLoop()
        {
            int lastState = -1; // -1 未判定 / 0 等待就绪 / 1 已指向
            int errorStreak = 0;

            LogDiag("watcher", "进入轮询循环");

            while (!_stop)
            {
                int sleepMs;

                // 关闭态：完全不碰 Photon（不读 settings、不关加密、不重放指向），
                // 只在 500ms 待机里空转，等面板把开关打开后立刻接管。
                if (!_enabled)
                {
                    if (lastState != WatcherStateDisabled)
                    {
                        lastState = WatcherStateDisabled;
                        Write("模组已关闭：监视线程进入待机（" + ModDisabledPollMs + "ms 轮询，不触碰 Photon）");
                    }
                    errorStreak = 0;
                    SleepInterruptible(ModDisabledPollMs);
                    continue;
                }
                if (lastState == WatcherStateDisabled) lastState = -1;   // 刚被打开：重新判定状态

                try
                {
                    // PUN 类型未就绪时连反射都不做，直接快轮询等它出现
                    if (!PhotonLan.Available)
                    {
                        if (lastState != 0) { lastState = 0; Write("等待 PUN 类型就绪（" + PollWaitingMs + "ms 快轮询）"); }
                        errorStreak = 0;
                        SleepInterruptible(PollWaitingMs);
                        continue;
                    }

                    string appId = PhotonLan.ReadAppId();
                    if (string.IsNullOrEmpty(appId))
                    {
                        if (lastState != 0)
                        {
                            lastState = 0;
                            Write("等待 PhotonServerSettings 就绪（" + PollWaitingMs + "ms 快轮询）");
                        }
                        sleepMs = PollWaitingMs;
                    }
                    else
                    {
                        // 必须在第一次改写 EncryptionMode / ServerSettings 之前抓好原版快照
                        EnsureOriginalSettingsCaptured();

                        // 每次重连都会被重置，所以持续维持
                        TryDisableEncryption();

                        // 定时强制重放：游戏重连可能把 settings 改回去，而 ApplyTo 的幂等缓存看不到这点
                        if (PhotonLan.Applied && unchecked(Environment.TickCount - _nextReapplyTick) >= 0)
                        {
                            _nextReapplyTick = Environment.TickCount + ReapplyIntervalMs;
                            PhotonLan.ResetAppliedFlag();
                            LogDiagThrottled("watcher", "定时强制重放指向（兜住重连重置）", 60000);
                        }

                        bool ok = PhotonLan.ApplyTo(ServerHost, ServerPort, null, true);
                        if (ok)
                        {
                            if (lastState != 1)
                            {
                                lastState = 1;
                                Write("已指向 " + ServerHost + ":" + ServerPort +
                                      "，并强制关闭加密（EncryptionMode=None），转入 " + PollIdleMs + "ms 低频维持");
                            }
                            sleepMs = PollIdleMs;
                        }
                        else
                        {
                            // settings 就绪但 UseMyServer 还没打上（游戏初始化中）→ 快轮询
                            lastState = 0;
                            LogDiagThrottled("watcher", "ApplyTo 未生效: " + (PhotonLan.LastError ?? "未知"), 5000);
                            sleepMs = PollWaitingMs;
                        }
                    }

                    errorStreak = 0;
                }
                catch (Exception e)
                {
                    errorStreak++;
                    sleepMs = errorStreak >= 3 ? PollErrorBackoffMs : PollWaitingMs;
                    LogDiagThrottled("watcher.error", "轮询异常(" + errorStreak + "): " + e.Message, 5000);
                }

                SleepInterruptible(sleepMs);
            }

            Write("重定向监视线程已退出（_stop=true，正常收尾）");
        }

        /// <summary>可被 _stop 打断的分片休眠（net35 没有 CancellationToken）。</summary>
        static void SleepInterruptible(int totalMs)
        {
            int remaining = totalMs;
            while (remaining > 0 && !_stop)
            {
                int slice = remaining > SleepSliceMs ? SleepSliceMs : remaining;
                try
                {
                    Thread.Sleep(slice);
                }
                catch (ThreadInterruptedException e)
                {
                    LogDiagThrottled("watcher", "休眠被中断，退出循环: " + e.Message, 60000);
                    return;
                }
                remaining -= slice;
            }
        }

        // ==================================================================
        // Photon 连接控制 / 主线程重定向
        // ------------------------------------------------------------------
        // Round 2 实测（output_log.txt:264-296）：
        //   进主菜单 / 点「浏览游戏」「开始游戏」时，游戏自己会调
        //   PhotonNetwork.ConnectToRegion(CloudRegionCode.cn) → ns-cn.exitgames.com:5058，
        //   于是点「连接局域网服务器」时 PUN 已经处于 Connecting，ConnectToMaster 直接报
        //   「Can only connect while in state 'Disconnected'. Current state: Connecting」。
        // 对策（不用 Harmony，全靠反射 + 主线程泵）：
        //   1) ConnectTo 之前先 TryDisconnectIfBusy()，把状态清回 Disconnected；
        //   2) LanGUI.Update 驱动 PumpMainThreadRedirect()：发现 ServerAddress 指向
        //      exitgames.com 且正在握手 → 立刻断掉并改连本机内嵌服务端。
        // 所有反射成员只解析一次；任何异常都在内部吞掉，绝不把异常抛回游戏线程。
        // ==================================================================

        static readonly BindingFlags BfStatic =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        static readonly BindingFlags BfInstance =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        static readonly object _rtGate = new object();
        static bool _rtResolved;                  // 反射成员已尝试解析（类型未就绪时保持 false，下次再试）

        static Type _pnType;                      // PhotonNetwork
        static FieldInfo _pnPeerField;            // PhotonNetwork.networkingPeer
        static PropertyInfo _pnStateProp;         // PhotonNetwork.connectionState           (PeerState)
        static FieldInfo _pnStateField;           // 同上（个别版本是字段）
        static PropertyInfo _pnStateDetailProp;   // PhotonNetwork.connectionStateDetailed   (ClientState)
        static FieldInfo _pnStateDetailField;
        static PropertyInfo _pnGameVersionProp;   // PhotonNetwork.gameVersion
        static FieldInfo _pnGameVersionField;
        static MethodInfo _pnDisconnect;          // PhotonNetwork.Disconnect()

        static Type _peerType;                    // NetworkingPeer
        static PropertyInfo _peerAddrProp;        // NetworkingPeer.ServerAddress（继承自 PhotonPeer）
        static FieldInfo _peerAddrField;
        static PropertyInfo _peerMasterAddrProp;  // NetworkingPeer.MasterServerAddress
        static FieldInfo _peerMasterAddrField;
        static PropertyInfo _peerEncProp;         // NetworkingPeer.EncryptionMode
        static FieldInfo _peerEncField;
        static MethodInfo _peerDisconnect;        // NetworkingPeer.Disconnect()

        // ---------------- 原版 Photon 配置快照（关闭模组时还原） ----------------
        static FieldInfo _pnSettingsField;        // PhotonNetwork.PhotonServerSettings（静态字段）
        static Type _ssType;                      // ServerSettings
        static FieldInfo _ssHostTypeField;        // ServerSettings.HostType
        static FieldInfo _ssServerAddrField;      // ServerSettings.ServerAddress
        static FieldInfo _ssPortField;            // ServerSettings.ServerPort
        static FieldInfo _ssAppIdField;           // ServerSettings.AppID
        static PropertyInfo _ssEncProp;           // 个别 PUN 版本的 ServerSettings 也带 EncryptionMode
        static FieldInfo _ssEncField;

        const int EncSourceNone = 0;              // 未捕获
        const int EncSourceSettings = 1;          // 捕获自 ServerSettings
        const int EncSourcePeer = 2;              // 捕获自 NetworkingPeer

        static readonly object _origGate = new object();
        static bool _origCaptured;                // 快照是否已落地（只抓一次）
        static object _origHostType;
        static string _origServerAddress;
        static string _origAppId;
        static int _origServerPort;
        static bool _origPortCaptured;
        static int _origEncSource = EncSourceNone;
        static object _origEncValue;

        /// <summary>实际生效的 AppId：优先游戏自身的，其次 ini，最后默认值。</summary>
        public static string EffectiveAppId()
        {
            string appId = null;
            try { appId = PhotonLan.ReadAppId(); }
            catch (Exception e) { LogDiagThrottled("appid", "读取游戏 AppId 失败: " + e.Message, 60000); }

            if (string.IsNullOrEmpty(appId)) appId = AppId;
            if (string.IsNullOrEmpty(appId)) appId = DefaultAppId;
            return appId;
        }

        /// <summary>
        /// 解析并缓存 Photon 反射成员。类型尚未加载时保持未解析状态，下次调用自动重试。
        /// 任意线程可调（内部 lock）。
        /// </summary>
        static void EnsurePhotonReflection()
        {
            lock (_rtGate)
            {
                if (_rtResolved) return;

                if (_pnType == null)
                {
                    try { _pnType = NetProbe.FindType("PhotonNetwork"); }
                    catch (Exception) { _pnType = null; }
                    if (_pnType == null) return; // 类型还没加载：只是遍历已加载程序集，很便宜
                }

                Type t = _pnType;
                if (_pnPeerField == null) _pnPeerField = SafeGetField(t, "networkingPeer", BfStatic);
                if (_pnStateProp == null) _pnStateProp = SafeGetProperty(t, "connectionState", BfStatic);
                if (_pnStateProp == null && _pnStateField == null) _pnStateField = SafeGetField(t, "connectionState", BfStatic);
                if (_pnStateDetailProp == null) _pnStateDetailProp = SafeGetProperty(t, "connectionStateDetailed", BfStatic);
                if (_pnStateDetailProp == null && _pnStateDetailField == null) _pnStateDetailField = SafeGetField(t, "connectionStateDetailed", BfStatic);
                if (_pnGameVersionProp == null) _pnGameVersionProp = SafeGetProperty(t, "gameVersion", BfStatic);
                if (_pnGameVersionProp == null && _pnGameVersionField == null) _pnGameVersionField = SafeGetField(t, "gameVersion", BfStatic);
                if (_pnDisconnect == null) _pnDisconnect = SafeGetMethod(t, "Disconnect", BfStatic, true);

                if (_pnPeerField != null && _peerType == null)
                {
                    try { _peerType = _pnPeerField.FieldType; }
                    catch (Exception) { _peerType = null; }

                    if (_peerType != null)
                    {
                        _peerAddrProp = SafeGetProperty(_peerType, "ServerAddress", BfInstance);
                        if (_peerAddrProp == null) _peerAddrField = SafeGetField(_peerType, "ServerAddress", BfInstance);
                        _peerMasterAddrProp = SafeGetProperty(_peerType, "MasterServerAddress", BfInstance);
                        if (_peerMasterAddrProp == null) _peerMasterAddrField = SafeGetField(_peerType, "MasterServerAddress", BfInstance);
                        _peerEncProp = SafeGetProperty(_peerType, "EncryptionMode", BfInstance);
                        if (_peerEncProp == null) _peerEncField = SafeGetField(_peerType, "EncryptionMode", BfInstance);
                        _peerDisconnect = SafeGetMethod(_peerType, "Disconnect", BfInstance, true);
                    }
                }

                // PhotonServerSettings：原版配置快照/还原要靠它
                if (_pnSettingsField == null) _pnSettingsField = SafeGetField(t, "PhotonServerSettings", BfStatic);
                if (_pnSettingsField != null && _ssType == null)
                {
                    try { _ssType = _pnSettingsField.FieldType; }
                    catch (Exception) { _ssType = null; }

                    if (_ssType != null)
                    {
                        _ssHostTypeField = SafeGetField(_ssType, "HostType", BfInstance);
                        _ssServerAddrField = SafeGetField(_ssType, "ServerAddress", BfInstance);
                        _ssPortField = SafeGetField(_ssType, "ServerPort", BfInstance);
                        _ssAppIdField = SafeGetField(_ssType, "AppID", BfInstance);
                        _ssEncProp = SafeGetProperty(_ssType, "EncryptionMode", BfInstance);
                        if (_ssEncProp == null) _ssEncField = SafeGetField(_ssType, "EncryptionMode", BfInstance);
                    }
                }

                _rtResolved = true;
            }
        }

        static FieldInfo SafeGetField(Type t, string name, BindingFlags flags)
        {
            try { return t.GetField(name, flags); }
            catch (Exception) { return null; }
        }

        static PropertyInfo SafeGetProperty(Type t, string name, BindingFlags flags)
        {
            try { return t.GetProperty(name, flags); }
            catch (Exception) { return null; }
        }

        static MethodInfo SafeGetMethod(Type t, string name, BindingFlags flags, bool noArgs)
        {
            try
            {
                return noArgs
                    ? t.GetMethod(name, flags, null, Type.EmptyTypes, null)
                    : t.GetMethod(name, flags);
            }
            catch (Exception) { return null; }
        }

        /// <summary>取 PhotonNetwork.networkingPeer 实例（未初始化时为 null）。</summary>
        static object GetNetworkingPeer()
        {
            EnsurePhotonReflection();
            if (_pnPeerField == null) return null;
            try { return _pnPeerField.GetValue(null); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// 读当前连接状态字符串。优先 connectionState（PeerState），退化到
        /// connectionStateDetailed（ClientState，才有 ConnectingToNameServer 这类细分值）。
        /// </summary>
        static string ReadConnectionState()
        {
            EnsurePhotonReflection();
            object v = null;
            try
            {
                if (_pnStateProp != null) v = _pnStateProp.GetValue(null, null);
                else if (_pnStateField != null) v = _pnStateField.GetValue(null);
                if (v == null && _pnStateDetailProp != null) v = _pnStateDetailProp.GetValue(null, null);
                if (v == null && _pnStateDetailField != null) v = _pnStateDetailField.GetValue(null);
            }
            catch (Exception e)
            {
                LogDiagThrottled("photon.state", "读取连接状态失败: " + e.Message, 30000);
                return null;
            }
            return v == null ? null : v.ToString();
        }

        /// <summary>读 PhotonNetwork.networkingPeer.ServerAddress（当前真实连接目标）。</summary>
        static string ReadServerAddress()
        {
            object peer = GetNetworkingPeer();
            if (peer == null) return null;
            try
            {
                object v = null;
                if (_peerAddrProp != null) v = _peerAddrProp.GetValue(peer, null);
                else if (_peerAddrField != null) v = _peerAddrField.GetValue(peer);
                return v as string;
            }
            catch (Exception e)
            {
                LogDiagThrottled("redirect-rt", "读取 ServerAddress 失败: " + e.Message, 30000);
                return null;
            }
        }

        /// <summary>读 PhotonNetwork.gameVersion；读不到返回 null（ConnectNow 会补默认值）。</summary>
        static string ReadGameVersion()
        {
            EnsurePhotonReflection();
            try
            {
                object v = null;
                if (_pnGameVersionProp != null) v = _pnGameVersionProp.GetValue(null, null);
                else if (_pnGameVersionField != null) v = _pnGameVersionField.GetValue(null);
                return v as string;
            }
            catch (Exception) { return null; }
        }

        /// <summary>状态是否已经「可安全 ConnectToMaster」：Disconnected / PeerCreated / Uninitialized。</summary>
        static bool IsIdleState(string state)
        {
            if (string.IsNullOrEmpty(state)) return true; // 读不到状态时不乱动
            return string.Equals(state, "Disconnected", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "PeerCreated", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state, "Uninitialized", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>状态是否属于「正在连公网名字服务器」——重定向泵只在这种状态下动手。</summary>
        static bool IsPublicConnectingState(string state)
        {
            if (string.IsNullOrEmpty(state)) return false;
            if (string.Equals(state, "Connecting", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(state, "ConnectingToNameServer", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(state, "ConnectedToNameServer", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// 若 Photon 当前不在空闲状态，就先断开再重连（PUN 只允许从 Disconnected 发起 ConnectToMaster）。
        /// 返回 true 表示确实执行过断开。任意线程可调。
        /// </summary>
        public static bool TryDisconnectIfBusy()
        {
            EnsurePhotonReflection();

            string state = ReadConnectionState();
            if (IsIdleState(state)) return false;

            bool called = false;
            try
            {
                if (_pnDisconnect != null)
                {
                    _pnDisconnect.Invoke(null, null);
                    called = true;
                }
            }
            catch (Exception e)
            {
                LogDiagThrottled("photon.disconnect", "PhotonNetwork.Disconnect 失败: " + e.Message, 5000);
            }

            // NetworkingPeer 自己的 Disconnect 会同步把对端 socket 关掉：
            // 只有 PhotonNetwork 那一层没生效（或状态仍旧不是空闲）时才补一刀。
            if (!IsIdleState(ReadConnectionState()))
            {
                try
                {
                    object peer = GetNetworkingPeer();
                    if (peer != null && _peerDisconnect != null)
                    {
                        _peerDisconnect.Invoke(peer, null);
                        called = true;
                    }
                }
                catch (Exception e)
                {
                    LogDiagThrottled("photon.disconnect", "NetworkingPeer.Disconnect 失败: " + e.Message, 5000);
                }
            }

            Write("[photon] 断开当前状态 " + (state ?? "(未知)") + " 后重连");
            return called;
        }

        /// <summary>
        /// 等 Photon 真正回落为空闲状态。Disconnect() 的状态下降是异步的
        /// （要等 OnStatusChanged 回调），紧接着调 ConnectToMaster 仍会被 PUN 拒绝，
        /// 所以这里在有限时间内等它落定（最多 maxMs，5ms 一片，绝不无限阻塞）。
        /// 返回 true 表示现在可以安全连接。
        /// </summary>
        static bool WaitForIdleState(int maxMs)
        {
            int waited = 0;
            while (true)
            {
                if (IsIdleState(ReadConnectionState())) return true;
                if (waited >= maxMs) return false;
                try { Thread.Sleep(5); }
                catch (Exception) { return false; }
                waited += 5;
            }
        }

        /// <summary>
        /// Unity 主线程泵：拦下游戏自己发起的公网连接并改道到本机内嵌服务端。
        /// 由 LanGUI.Update() 每帧调用；内部 150ms 节流 + 触发后 1500ms 冷却，绝不会自激循环。
        /// 非主线程调用也不会崩（全部是反射读 + 立即返回），但只有主线程调用才有意义。
        /// </summary>
        public static void PumpMainThreadRedirect()
        {
            if (!_enabled) return;   // 原版模式：绝不拦游戏自己的公网连接

            int now = Environment.TickCount;

            // 节流：150ms 一次足够跟上刚点的按钮，也不会每帧反射
            if (_pumpThrottleActive && unchecked(now - _nextPumpTick) < 0) return;
            _nextPumpTick = unchecked(now + RedirectPumpIntervalMs);
            _pumpThrottleActive = true;

            // 冷却中直接返回：防止「自己刚 ConnectToMaster 又被自己拦一次」
            if (_redirectCooldownActive)
            {
                if (unchecked(now - _redirectCooldownUntil) < 0) return;
                _redirectCooldownActive = false;
            }

            if (!PhotonLan.Available) return;

            string addr = ReadServerAddress();
            if (string.IsNullOrEmpty(addr) || addr.IndexOf(PublicMasterHostFragment, StringComparison.OrdinalIgnoreCase) < 0)
            {
                _redirectStreak = 0; // 已经不在公网目标上了，清空连续改道计数
                return;
            }

            string state = ReadConnectionState();
            if (!IsPublicConnectingState(state))
            {
                _redirectStreak = 0;
                return;
            }

            // 进入改道流程：先上冷却（连续失败时指数级退避，避免每 1.5s 刷一条日志）
            _redirectStreak++;
            int cooldown = _redirectStreak > 5 ? RedirectCooldownMs * 4 : RedirectCooldownMs;
            _redirectCooldownUntil = unchecked(now + cooldown);
            _redirectCooldownActive = true;
            try { Interlocked.Increment(ref _redirectCount); }
            catch (Exception) { }

            string gameVersion = null;
            try { gameVersion = ReadGameVersion(); }
            catch (Exception e) { LogDiagThrottled("redirect-rt", "读取 gameVersion 失败: " + e.Message, 30000); }

            bool enc = false;
            try { enc = TryDisableEncryption(); }
            catch (Exception e) { LogDiagThrottled("redirect-rt", "关闭加密异常: " + e.Message, 30000); }

            try { TryDisconnectIfBusy(); }
            catch (Exception e) { LogDiagThrottled("redirect-rt", "断开公网连接异常: " + e.Message, 5000); }

            // 等状态真正落回 Disconnected，否则紧接着的 ConnectToMaster 仍会被 PUN 拒绝
            try
            {
                if (!WaitForIdleState(300))
                    LogDiagThrottled("redirect-rt", "等待状态回落超时（300ms），仍尝试改连", 30000);
            }
            catch (Exception e)
            {
                LogDiagThrottled("redirect-rt", "等待状态回落异常: " + e.Message, 30000);
            }

            bool ok = false;
            try
            {
                // ConnectNow 内部就是 PhotonNetwork.ConnectToMaster(ip, port, appId, gameVersion)
                ok = PhotonLan.ConnectNow(ServerHost, ServerPort, EffectiveAppId(), gameVersion);
            }
            catch (Exception e)
            {
                LogDiagThrottled("redirect-rt", "ConnectToMaster 调用异常: " + e.Message, 5000);
            }

            Write("[redirect-rt] 拦截公网连接 " + addr + " (state=" + (state ?? "?") + ") → 重定向到 " +
                  ServerHost + ":" + ServerPort + "  ok=" + ok + (enc ? " enc=None" : "") +
                  (ok ? "" : "  err=" + (PhotonLan.LastError ?? "未知")));

            try
            {
                LanGUI.PostStatus(ok
                    ? ("已拦截公网连接 → " + ServerHost + ":" + ServerPort)
                    : ("改道失败: " + (PhotonLan.LastError ?? "未知错误")));
            }
            catch (Exception)
            {
                // UI 通道不可用时忽略：重定向本身已经做完
            }
        }

        // ==================================================================
        // Unity 主线程入口
        // ==================================================================

        static bool _guiCreated;

        /// <summary>
        /// 由 Loader 每帧调用（注入点在 GlobalStart::Update，属于 Unity 主线程），
        /// 所以这里可以安全地创建 GameObject。
        /// </summary>
        public static void Tick()
        {
            if (_guiCreated) return;
            try
            {
                var go = new GameObject("TES2LanModGUI");
                UnityEngine.Object.DontDestroyOnLoad(go);
                go.AddComponent<LanGUI>();
                _guiCreated = true;
                Write("局域网联机入口已创建（右下角）");
            }
            catch (Exception e)
            {
                Write("创建界面失败: " + e);
            }
        }

        /// <summary>把 Photon 指向指定服务器并立刻发起连接。</summary>
        public static void ConnectTo(string ip, int port)
        {
            if (!_enabled)
            {
                Write("ConnectTo(" + ip + ":" + port + ") 已忽略：模组已关闭（Enabled=false）");
                PostStatusSafe("模组已关闭，请先开启模组");
                return;
            }

            // ---------------- 先把「用户选的地址」变成唯一权威地址 ----------------
            // 真机复盘（Round 3）：客户端在面板里填房主的局域网 IP（如 192.168.1.23）点连接，
            // 但 ConnectTo 只把 ip/port 传给了 ConnectNow，没动 Entry.ServerHost/ServerPort。
            // 于是 15 秒后 RedirectLoop 的定时重放、以及 PumpMainThreadRedirect 的改道，
            // 全都按默认的 127.0.0.1:5055 把玩家拽回本机 —— 远程连接 15 秒后必被"自动回退"。
            // 所以这里必须在任何重定向逻辑之前就更新全局目标。
            if (string.IsNullOrEmpty(ip)) ip = ServerHost;
            if (port <= 0 || port > 65535) port = ServerPort;

            string target = ip;
            int targetPort = port;

            ServerHost = target;
            ServerPort = targetPort;

            // 面板也要同步：LanGUI 的 F7 / 端口下拉都读自己的 ServerIp / ServerPort
            try
            {
                LanGUI.ServerIp = target;
                LanGUI.ServerPort = targetPort;
            }
            catch (Exception e)
            {
                LogDiagThrottled("photon.connect", "同步面板地址失败（忽略）: " + e.Message, 30000);
            }

            Write("ConnectTo(" + target + ":" + targetPort + ")");
            try
            {
                // 先清掉 ApplyTo 的幂等缓存再把目标地址重新打进去：
                // 不清缓存的话，从 127.0.0.1:5055 换到 192.168.1.x:5055 会被判成"已应用"而跳过，
                // 监视线程随后的重放又会把旧地址写回去。
                try
                {
                    PhotonLan.ResetAppliedFlag();
                    bool applied = PhotonLan.ApplyTo(ServerHost, ServerPort, EffectiveAppId(), true);
                    Write("[photon.connect] ApplyTo " + ServerHost + ":" + ServerPort +
                          " ok=" + applied + (applied ? "" : "  err=" + (PhotonLan.LastError ?? "未知")));
                }
                catch (Exception e)
                {
                    LogDiagThrottled("photon.connect", "ApplyTo 指向异常（继续尝试连接）: " + e.Message, 5000);
                }

                // 关键：游戏进主菜单时自己会 ConnectToRegion(cn)，把 Photon 卡在 Connecting；
                // PUN 只允许从 Disconnected 发起 ConnectToMaster，所以先把状态清干净再连，
                // 否则这里必然失败（Round 2 output_log.txt:264-296）。
                try
                {
                    if (TryDisconnectIfBusy())
                    {
                        // Disconnect() 是异步回落，等它真正到 Disconnected 再连，否则必被 PUN 拒绝
                        if (!WaitForIdleState(300))
                            LogDiagThrottled("photon.connect", "等待状态回落超时（300ms），仍尝试连接", 30000);
                    }
                }
                catch (Exception e)
                {
                    LogDiagThrottled("photon.connect", "断开旧连接异常（继续尝试连接）: " + e.Message, 5000);
                }

                bool ok = PhotonLan.ConnectNow(target, targetPort, EffectiveAppId(), "1.0");
                Write("ConnectToMaster -> " + ok + "  " + (PhotonLan.LastError ?? ""));

                // LanGUI.SetStatus 本身线程安全（纯 lock，不碰 Unity API）
                LanGUI.SetStatus(ok
                    ? ("已连接请求 " + target + ":" + targetPort)
                    : ("失败 " + (PhotonLan.LastError ?? "未知错误")));
            }
            catch (Exception e)
            {
                Write("ConnectTo 异常: " + e);
                LanGUI.SetStatus("连接异常: " + e.Message);
            }
        }

        // ==================================================================
        // 日志落地
        // ==================================================================

        /// <summary>给其它 Core 模块（如 LanGUI）用的诊断日志入口；任意线程可调。</summary>
        public static void LogDiag(string channel, string message)
        {
            Write("[" + (channel ?? "diag") + "] " + (message ?? string.Empty));
        }

        /// <summary>限流诊断日志：同一 key 在 minIntervalMs 内只落一条，用于热路径。</summary>
        public static void LogDiagThrottled(string channel, string message, int minIntervalMs)
        {
            string key = channel ?? "diag";
            int now = Environment.TickCount;
            lock (_logLock)
            {
                int last;
                if (_throttleTicks.TryGetValue(key, out last) && unchecked(now - last) < minIntervalMs)
                    return;
                _throttleTicks[key] = now;
            }
            Write("[" + key + "] " + (message ?? string.Empty));
        }

        static void Write(string line)
        {
            string path = _logPath;
            if (string.IsNullOrEmpty(path)) return; // 日志尚未初始化（Install 最早期）→ 无处可写

            try
            {
                lock (_logLock)
                {
                    // 体积守卫放在写入前：先轮转，让本次写入落进全新的小文件
                    if (MaybeRotateLog(path))
                    {
                        try
                        {
                            File.AppendAllText(path,
                                "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] [log] 已轮转到 " +
                                path + LogRotationSuffix + "（超过 " + (LogMaxBytes / 1024 / 1024) +
                                "MB，重新开始写）" + Environment.NewLine);
                        }
                        catch (Exception) { }
                    }

                    File.AppendAllText(path, "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + line + Environment.NewLine);
                }
            }
            catch (Exception e)
            {
                // 日志自身失败时不能再写日志：只记计数 + 最后错误，避免无限递归
                int n = Interlocked.Increment(ref _logFailures);
                _lastLogError = e.Message;
                if (n == 1 || (n % 500) == 0)
                {
                    try { Console.Error.WriteLine("[LanMod.Core] 日志写入失败 x" + n + ": " + e.Message); }
                    catch (Exception) { }
                }
            }
        }

        /// <summary>
        /// 轻量体积守卫：每 <see cref="LogSizeCheckEveryWrites"/> 次写入才 FileInfo 一次，
        /// 超过 <see cref="LogMaxBytes"/> 就把当前日志覆盖搬到 ".old" 并重新开始写。
        /// 调用方必须已持有 _logLock（保证 stat/搬移/续写三者不打架）。
        /// 返回 true 表示刚刚发生过轮转。
        /// </summary>
        static bool MaybeRotateLog(string path)
        {
            _logWriteCount++;
            if (_logWriteCount < LogSizeCheckEveryWrites) return false;
            _logWriteCount = 0;

            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists || fi.Length <= LogMaxBytes) return false;

                string old = path + LogRotationSuffix;

                // 1) 先清掉上一份历史（覆盖式，磁盘上最多两份日志）
                try { if (File.Exists(old)) File.Delete(old); }
                catch (Exception) { }

                // 2) 搬移；搬不动（被占用/Mono 限制）时退化为复制 + 截断
                bool moved = false;
                try
                {
                    File.Move(path, old);
                    moved = true;
                }
                catch (Exception)
                {
                    try
                    {
                        File.Copy(path, old, true);
                        File.Delete(path);
                        moved = true;
                    }
                    catch (Exception) { moved = false; }
                }

                if (!moved) return false;

                try { Interlocked.Increment(ref _logRotations); }
                catch (Exception) { }
                return true;
            }
            catch (Exception)
            {
                // stat 失败（文件被独占等）时静默放过，下次再判
                return false;
            }
        }
    }
}
