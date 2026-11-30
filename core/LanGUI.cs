using System;
using UnityEngine;

namespace TES2.LanMod.Core
{
    /// <summary>
    /// 「局域网联机」IMGUI 面板：可拖拽窗口 + 可拖拽/可点击悬浮球 + 模组总开关。
    /// 不依赖游戏自己的 UI 系统（T17Button 那套改动风险太大）。
    ///
    /// 线程模型（硬约束）：
    ///   - 所有跨线程数据都放在下面 _uiLock 保护的静态字段里；
    ///   - 后台线程（Entry 的监视线程 / 连接流程）只允许调 SetStatus / PostStatus / RequestConnect，
    ///     它们内部只有 lock 与字段读写，绝不触碰 UnityEngine API；
    ///   - OnGUI / Update / Awake 只在 Unity 主线程执行，负责把快照画出来并消费待处理请求；
    ///   - _winRect / _ballRect / Texture2D / GUIStyle 全部是主线程独占，不加锁。
    /// </summary>
    public class LanGUI : MonoBehaviour
    {
        // ---------------- 布局常量（C# 7.3 / net35 / Unity 5.5 IMGUI 安全子集） ----------------
        const int WindowId = 0x54455332;      // 唯一窗口 ID（'TES2'）
        const float WinW = 264f;
        const float WinH = 164f;
        const float BallSize = 54f;
        const float DragThresholdSqr = 25f;   // 位移平方 >25（≈5px）才算拖拽，否则算点击

        // ---------------- 跨线程共享状态（唯一真源） ----------------
        static readonly object _uiLock = new object();

        static string _serverIp = "127.0.0.1";
        static int _serverPort = 5055;
        static string _status = "就绪";

        // 待处理的连接请求邮箱：任何线程投递，主线程 Update 消费
        static bool _pendingConnect;
        static string _pendingIp;
        static int _pendingPort;

        static int _uiErrors;

        static LanGUI _inst;
        string _ipInput; // 仅主线程访问（Awake/Update/OnGUI），不需要锁保护

        // ---------------- 纯主线程 UI 状态 ----------------
        static Texture2D _ballTex;   // 程序化生成的圆形贴图，只建一次
        static GUIStyle _ballStyle;
        static GUIStyle _statusStyle;

        Rect _winRect;
        Rect _ballRect;
        bool _winReady;
        bool _ballReady;
        bool _minimized;
        bool _ballPressed;
        bool _ballDragged;
        Vector2 _ballPress;          // 按下时的鼠标位置（GUI 空间）
        Vector2 _ballOffset;         // 鼠标相对球左上角的偏移
        bool _modOn;                 // 每帧从 Entry.Enabled 取的快照，供 DrawWindow 使用
        int _framePort;              // 本帧端口 / 状态快照，供 DrawWindow 使用
        string _frameStatus;

        /// <summary>已创建的实例；GUI 尚未挂载时为 null（后台线程不要依赖它）。</summary>
        public static LanGUI Instance { get { return _inst; } }

        /// <summary>UI 异常计数（诊断用）。</summary>
        public static int UiErrors { get { return _uiErrors; } }

        public static string ServerIp
        {
            get { lock (_uiLock) { return _serverIp; } }
            set { lock (_uiLock) { if (value != null) _serverIp = value; } }
        }

        public static int ServerPort
        {
            get { lock (_uiLock) { return _serverPort; } }
            set { lock (_uiLock) { if (value > 0 && value <= 65535) _serverPort = value; } }
        }

        /// <summary>最新状态文本。读=快照；写=投递（任意线程安全）。</summary>
        public static string Status
        {
            get { lock (_uiLock) { return _status; } }
            set { PostStatus(value); }
        }

        void Awake()
        {
            try
            {
                _inst = this;
                lock (_uiLock) { _ipInput = _serverIp; }
                // 只在主线程做一次屏幕相关初始化（Awake 阶段 Screen 已可用）
                EnsureRects();
            }
            catch (Exception e)
            {
                SafeLog("gui.awake", e);
            }
        }

        void Update()
        {
            try
            {
                // 主线程消费后台线程投递的连接请求
                DrainPendingConnect();

                // 主线程重定向泵：游戏自己连 ns-cn.exitgames.com 时立刻改道到内嵌服务端。
                // 内部自带 150ms 节流 + 1500ms 冷却，每帧调用是安全的；
                // 单独 try/catch，重定向出问题也不能连累 UI 其它逻辑。
                try
                {
                    Entry.PumpMainThreadRedirect();
                }
                catch (Exception e)
                {
                    SafeLog("gui.redirect", e);
                }

                EnsureRects();

                // F6：窗口 ↔ 悬浮球互切（锚点同步并夹紧屏幕内）
                if (Input.GetKeyDown(KeyCode.F6)) ToggleMinimized();

                // F7：模组开启时直接连接
                if (Input.GetKeyDown(KeyCode.F7))
                {
                    if (Entry.Enabled) DoConnect(_ipInput, ServerPort);
                    else PostStatus("模组已关闭，先点开关开启");
                }

                // F8：填回本机回环地址
                if (Input.GetKeyDown(KeyCode.F8)) _ipInput = "127.0.0.1";
            }
            catch (Exception e)
            {
                SafeLog("gui.update", e);
            }
        }

        void OnGUI()
        {
            try
            {
                if (Screen.width <= 1 || Screen.height <= 1) return;

                EnsureRects();

                // 一次性取快照：后续绘制只用局部变量，锁内不做 IO/绘制
                string statusText;
                int port;
                lock (_uiLock)
                {
                    statusText = _status;
                    port = _serverPort;
                }
                _frameStatus = statusText;
                _framePort = port;

                // 契约：Entry.Enabled 是 public static bool
                _modOn = Entry.Enabled;

                if (_minimized)
                {
                    // ---- 悬浮球：拖拽 / 单击展开，全部走 Event.current，互不干扰 ----
                    ClampBall();
                    HandleBallInput();
                    DrawBall(_modOn);
                }
                else
                {
                    // ---- 展开窗口：GUI.Window 自带拖动、聚焦与窗口层级 ----
                    _winRect = GUI.Window(WindowId, _winRect, DrawWindow, "局域网联机");
                    ClampWindow();
                }
            }
            catch (Exception e)
            {
                SafeLog("gui.ongui", e);
            }
        }

        /// <summary>窗口内容（坐标相对于窗口左上角）。</summary>
        void DrawWindow(int id)
        {
            bool modOn = _modOn;
            string statusText = _frameStatus;
            int port = _framePort > 0 ? _framePort : ServerPort;

            // 1) 右上角「最小化到悬浮球」
            if (GUI.Button(new Rect(WinW - 28f, 3f, 22f, 18f), "—"))
            {
                _minimized = true;
                SyncBallToWindow();
            }

            // 2) 模组总开关（背景色即状态提示，画完立刻还原）
            Color prevBg = GUI.backgroundColor;
            GUI.backgroundColor = modOn
                ? new Color(0.35f, 0.85f, 0.45f)   // 开：柔和绿
                : new Color(0.85f, 0.4f, 0.4f);    // 关：柔和灰红
            if (GUI.Button(new Rect(8f, 26f, WinW - 16f, 24f),
                    modOn ? "● 模组：已开启（点击关闭）" : "○ 模组：已关闭（点击开启）"))
            {
                Entry.SetEnabled(!modOn);
                _modOn = !modOn;   // 本帧立即反映新状态，避免按钮闪一帧旧色
            }
            GUI.backgroundColor = prevBg;

            // 3) 受开关控制的控件区（关闭时整体变灰，防误触连接）
            bool prevEnabled = GUI.enabled;
            GUI.enabled = _modOn;

            GUI.Label(new Rect(8f, 54f, WinW - 16f, 18f), "服务器 IP（F8 填本机）：");
            _ipInput = GUI.TextField(new Rect(8f, 74f, 168f, 22f), _ipInput ?? string.Empty, 15);

            if (GUI.Button(new Rect(180f, 74f, 76f, 22f), "本机"))
                _ipInput = "127.0.0.1";

            if (GUI.Button(new Rect(8f, 102f, WinW - 16f, 26f), "连接局域网服务器"))
                DoConnect(_ipInput, port);

            GUI.enabled = prevEnabled;   // 状态行不跟随变灰，保持可读

            // 4) 状态行 + 热键提示
            GUI.Label(new Rect(8f, 130f, WinW - 16f, 30f),
                "状态：" + (statusText ?? "…") + "  [F6]悬浮球 [F7]连接", StatusStyle);

            // 5) 标题栏拖动（避开右上角最小化按钮）
            GUI.DragWindow(new Rect(0f, 0f, WinW - 32f, 24f));
        }

        // ---------------- 悬浮球 ----------------

        /// <summary>用 Event.current 区分「拖拽」与「点击」，两者不共用同一判定。</summary>
        void HandleBallInput()
        {
            Event e = Event.current;
            if (e == null) return;

            Vector2 m = e.mousePosition;

            switch (e.type)
            {
                case EventType.MouseDown:
                    if (e.button == 0 && HitTest(_ballRect, m))
                    {
                        _ballPressed = true;
                        _ballDragged = false;
                        _ballPress = m;
                        _ballOffset = new Vector2(m.x - _ballRect.x, m.y - _ballRect.y);
                        e.Use();
                    }
                    break;

                case EventType.MouseDrag:
                    if (_ballPressed)
                    {
                        if (!_ballDragged && (m - _ballPress).sqrMagnitude > DragThresholdSqr)
                            _ballDragged = true;

                        if (_ballDragged)
                        {
                            _ballRect.x = m.x - _ballOffset.x;
                            _ballRect.y = m.y - _ballOffset.y;
                            ClampBall();
                            e.Use();
                        }
                    }
                    break;

                case EventType.MouseUp:
                    if (_ballPressed)
                    {
                        _ballPressed = false;
                        if (!_ballDragged) ExpandFromBall();   // 没拖动过 = 一次点击 = 展开窗口
                        _ballDragged = false;
                        e.Use();
                    }
                    break;
            }
        }

        /// <summary>把球的右上角当作窗口右上角展开，并夹回屏幕内。</summary>
        void ExpandFromBall()
        {
            _winRect.width = WinW;
            _winRect.height = WinH;
            _winRect.x = _ballRect.x + _ballRect.width - WinW;
            _winRect.y = _ballRect.y;
            ClampWindow();
            _minimized = false;
        }

        void DrawBall(bool modOn)
        {
            if (_ballTex == null) _ballTex = BuildBallTexture(64);

            Color prevColor = GUI.color;
            GUI.color = modOn
                ? new Color(0.24f, 0.85f, 0.44f, 1f)   // 翡翠绿
                : new Color(0.62f, 0.24f, 0.26f, 1f);  // 暗红灰
            GUI.DrawTexture(_ballRect, _ballTex, ScaleMode.StretchToFill, true);
            GUI.color = prevColor;

            GUI.Label(_ballRect, modOn ? "LAN\n开" : "LAN\n关", BallStyle);
        }

        /// <summary>
        /// 程序化生成 64x64 抗锯齿圆形贴图（暗边 + 描线 + 高光），只在主线程建一次；
        /// 用 GUI.color 上色，所以一版贴图够两种状态复用。
        /// </summary>
        static Texture2D BuildBallTexture(int size)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.ARGB32, false);
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.filterMode = FilterMode.Bilinear;
            tex.wrapMode = TextureWrapMode.Clamp;

            float c = (size - 1) * 0.5f;
            float outer = c - 0.5f;          // 圆半径
            float ring = outer - 2.5f;       // 边框内边界

            Color32[] px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = y - c;
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);

                    // 边缘 1px 羽化 → 缩到 54x54 依然干净
                    float cover = Mathf.Clamp01(outer + 0.5f - d);

                    float shade = 1f;
                    if (d > ring) shade = 0.55f;               // 外圈暗边
                    if (d < ring * 0.58f) shade = 1.12f;       // 内部高光
                    if (d > ring && d < ring + 0.9f) shade = 0.42f; // 深色描线

                    byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(shade * 255f), 0, 255);
                    byte a = (byte)Mathf.RoundToInt(cover * 255f);
                    px[y * size + x] = new Color32(g, g, g, a);
                }
            }

            tex.SetPixels32(px);
            tex.Apply();
            return tex;
        }

        // ---------------- 布局：初始化 / 夹紧 / 互切 ----------------

        void EnsureRects()
        {
            float sw = Mathf.Max(1f, Screen.width);
            float sh = Mathf.Max(1f, Screen.height);

            if (!_winReady)
            {
                _winReady = true;
                _winRect = new Rect(sw - WinW - 16f, sh - WinH - 16f, WinW, WinH);
                ClampWindow();
            }

            if (!_ballReady)
            {
                _ballReady = true;
                _ballRect = new Rect(sw - BallSize - 16f, sh - BallSize - 16f, BallSize, BallSize);
                ClampBall();
            }
        }

        void ClampWindow()
        {
            if (_winRect.width <= 0f) _winRect.width = WinW;
            if (_winRect.height <= 0f) _winRect.height = WinH;

            float maxX = Mathf.Max(0f, Screen.width - _winRect.width);
            float maxY = Mathf.Max(0f, Screen.height - _winRect.height);
            _winRect.x = Mathf.Clamp(_winRect.x, 0f, maxX);
            _winRect.y = Mathf.Clamp(_winRect.y, 0f, maxY);
        }

        void ClampBall()
        {
            if (_ballRect.width <= 0f) _ballRect.width = BallSize;
            if (_ballRect.height <= 0f) _ballRect.height = BallSize;

            float maxX = Mathf.Max(0f, Screen.width - _ballRect.width);
            float maxY = Mathf.Max(0f, Screen.height - _ballRect.height);
            _ballRect.x = Mathf.Clamp(_ballRect.x, 0f, maxX);
            _ballRect.y = Mathf.Clamp(_ballRect.y, 0f, maxY);
        }

        /// <summary>球贴到窗口右上角（窗口收起时用）。</summary>
        void SyncBallToWindow()
        {
            ClampWindow();
            _ballReady = true;
            _ballRect = new Rect(_winRect.x + _winRect.width - BallSize - 6f, _winRect.y + 6f, BallSize, BallSize);
            ClampBall();
        }

        /// <summary>F6：窗口 ↔ 悬浮球互切，两个方向都同步锚点。</summary>
        void ToggleMinimized()
        {
            if (_minimized) ExpandFromBall();
            else { _minimized = true; SyncBallToWindow(); }
        }

        static bool HitTest(Rect r, Vector2 p)
        {
            return p.x >= r.x && p.x <= r.x + r.width && p.y >= r.y && p.y <= r.y + r.height;
        }

        static GUIStyle BallStyle
        {
            get
            {
                if (_ballStyle == null)
                {
                    _ballStyle = new GUIStyle();
                    _ballStyle.alignment = TextAnchor.MiddleCenter;
                    _ballStyle.fontSize = 14;
                    _ballStyle.fontStyle = FontStyle.Bold;
                    _ballStyle.wordWrap = false;
                    _ballStyle.richText = false;
                    _ballStyle.normal.textColor = Color.white;
                    _ballStyle.hover.textColor = Color.white;
                    _ballStyle.active.textColor = Color.white;
                }
                return _ballStyle;
            }
        }

        static GUIStyle StatusStyle
        {
            get
            {
                if (_statusStyle == null)
                {
                    _statusStyle = new GUIStyle(GUI.skin.label);
                    _statusStyle.fontSize = 11;
                    _statusStyle.wordWrap = true;
                    _statusStyle.alignment = TextAnchor.UpperLeft;
                }
                return _statusStyle;
            }
        }

        // ---------------- 连接流程（逻辑与线程约束保持不变） ----------------

        /// <summary>
        /// 发起连接。ip 显式传入（不再依赖 _inst，杜绝 GUI 未初始化时的 NRE）。
        /// 只在主线程调用（Update/OnGUI），内部对共享状态的写入仍然加锁。
        /// </summary>
        static void DoConnect(string ip, int port)
        {
            try
            {
                string target = string.IsNullOrEmpty(ip) ? "127.0.0.1" : ip.Trim();
                if (target.Length == 0) target = "127.0.0.1";
                if (port <= 0 || port > 65535) port = ServerPort;

                lock (_uiLock)
                {
                    _serverIp = target;
                    _serverPort = port;
                    _status = "正在连接 " + target + ":" + port + " …";
                }

                // Entry.ConnectTo 内部会再 SetStatus 结果（同样只走 _uiLock）
                Entry.ConnectTo(target, port);
            }
            catch (Exception e)
            {
                PostStatus("失败: " + e.Message);
                SafeLog("gui.connect", e);
            }
        }

        /// <summary>主线程：把后台投递的连接请求取出来执行（失败也不影响 UI）。</summary>
        static void DrainPendingConnect()
        {
            string ip;
            int port;
            lock (_uiLock)
            {
                if (!_pendingConnect) return;
                _pendingConnect = false;
                ip = _pendingIp;
                port = _pendingPort;
                _pendingIp = null;
                _pendingPort = 0;
            }
            DoConnect(ip, port);
        }

        /// <summary>投递状态文本。任意线程可调，只做 lock + 字段赋值。</summary>
        public static void SetStatus(string s)
        {
            PostStatus(s);
        }

        /// <summary>投递状态文本（SetStatus 的同义入口，语义更明确）。</summary>
        public static void PostStatus(string s)
        {
            if (s == null) return;
            lock (_uiLock) { _status = s; }
        }

        /// <summary>读取当前状态快照（任意线程安全）。</summary>
        public static string GetStatus()
        {
            lock (_uiLock) { return _status; }
        }

        /// <summary>
        /// 请求发起连接。任意线程可调：只入邮箱，真正的连接在主线程 Update 里执行，
        /// 避免后台线程触发 Photon 反射 / Unity 相关调用。
        /// </summary>
        public static void RequestConnect(string ip, int port)
        {
            lock (_uiLock)
            {
                _pendingConnect = true;
                _pendingIp = ip;
                _pendingPort = port;
                _status = "排队连接 " + (string.IsNullOrEmpty(ip) ? "127.0.0.1" : ip) + ":" + port;
            }
        }

        /// <summary>UI 侧异常诊断：限流写入 Core 日志，自身永不抛出。</summary>
        static void SafeLog(string channel, Exception e)
        {
            try
            {
                _uiErrors++;
                if (e == null)
                {
                    Entry.LogDiagThrottled(channel, "UI 异常（无异常对象）", 5000);
                    return;
                }
                Entry.LogDiagThrottled(channel, "UI 异常 x" + _uiErrors + ": " + e.GetType().Name + " - " + e.Message, 5000);
            }
            catch (Exception)
            {
                // 日志通道本身不可用时保持静默，UI 不能因为日志而崩
            }
        }
    }
}
