using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;

namespace TES2.LanMod
{
    public sealed class ActorState
    {
        public int Id;
        public string Name = "";
        public float X, Y, Z, Facing;
        public float Hp = 100f;
        public bool Down;
        public long StampMs;
    }

    /// <summary>协议常量。全部小端，[type][...] 二进制帧。</summary>
    public static class Msg
    {
        public const byte Hello = 0x10;      // C->H : name
        public const byte Welcome = 0x11;    // H->C : actorId, maxPlayers, hostName, map, scene
        public const byte Reject = 0x12;     // H->C : reason
        public const byte Snapshot = 0x20;   // H->C : 全部 ActorState
        public const byte Cmd = 0x21;        // C->H : actorId, kind, payload
        public const byte Chat = 0x30;       // 双向
    }

    // =====================================================================
    // 主机
    // =====================================================================
    public sealed class LanHost : IDisposable
    {
        readonly ILog _log;
        UdpListener _listener;
        LanDiscovery _discovery;

        readonly Dictionary<IPEndPoint, UdpChannel> _channels = new Dictionary<IPEndPoint, UdpChannel>();
        readonly Queue<KeyValuePair<byte[], IPEndPoint>> _raw = new Queue<KeyValuePair<byte[], IPEndPoint>>();
        readonly object _rawLock = new object();
        readonly HashSet<int> _usedIds = new HashSet<int>();
        readonly object _idsLock = new object();

        // 用户回调统一入队，在 Tick 末尾、所有锁释放之后才真正调用，
        // 避免回调里再调 Host 的 API 造成重入 / 互锁。
        readonly Queue<Action> _events = new Queue<Action>();
        readonly object _eventsLock = new object();

        readonly string _hostName;
        readonly string _mapName;
        readonly string _sceneName;
        int _maxPlayers;
        int _port;

        public event Action<int, string> OnActorJoined;
        public event Action<int, string> OnActorLeft;
        public event Action<int, byte, byte[]> OnCmdReceived;
        public event Action<int, string> OnChatReceived;

        public int Port { get { return _port; } }
        public int PeerCount { get { lock (_channels) return _channels.Count; } }
        public LanDiscovery Discovery { get { return _discovery; } }
        public bool Running { get { return _listener != null; } }

        public LanHost(ILog log, string hostName, string mapName, string sceneName, int maxPlayers)
        {
            _log = log ?? NullLog.Instance;
            _hostName = hostName ?? "Inmate";
            _mapName = mapName ?? "";
            _sceneName = sceneName ?? "";
            _maxPlayers = maxPlayers < 2 ? 4 : maxPlayers;
        }

        /// <summary>启动主机：监听游戏端口 + 开始局域网广播。</summary>
        public bool Start(int port)
        {
            if (_listener != null) return true;
            try
            {
                _listener = new UdpListener(_log);
                _listener.OnDatagram += OnRaw;
                _listener.Bind(port);
                _port = _listener.LocalPort;
            }
            catch (Exception e)
            {
                _log.Error("[host] 监听 " + port + " 失败: " + e.Message);
                _listener = null;
                return false;
            }

            _discovery = new LanDiscovery(_log);
            _discovery.StartAnnouncing(_hostName, _mapName, _port, _maxPlayers);
            _log.Info("[host] 主机已启动，端口 " + _port + "，地图 " + _mapName);
            return true;
        }

        void OnRaw(byte[] data, int len, IPEndPoint from)
        {
            byte[] copy = new byte[len];
            Buffer.BlockCopy(data, 0, copy, 0, len);
            lock (_rawLock) { _raw.Enqueue(new KeyValuePair<byte[], IPEndPoint>(copy, from)); }
        }

        public void Tick()
        {
            if (_listener == null) return;

            // 1) 分发原始包到对应 channel（未知来源则新建）
            while (true)
            {
                KeyValuePair<byte[], IPEndPoint> item;
                lock (_rawLock)
                {
                    if (_raw.Count == 0) break;
                    item = _raw.Dequeue();
                }
                var bytes = item.Key;
                var from = item.Value;
                UdpChannel ch = null;
                lock (_channels)
                {
                    if (!_channels.TryGetValue(from, out ch))
                    {
                        ch = null;
                        // 未知来源只接受握手包
                        bool isConnectReq = bytes.Length >= UdpChannel.HeaderSize &&
                                            bytes[3] == (byte)PktType.ConnectReq;
                        if (isConnectReq)
                        {
                            if (_channels.Count >= _maxPlayers - 1)
                            {
                                _log.Warn("[host] 已满（" + _channels.Count + "/" + (_maxPlayers - 1) + "），拒绝 " + from);
                            }
                            else
                            {
                                ch = CreateChannel(from);
                                _channels[from] = ch;
                                _log.Info("[host] 新客户端 " + from + " 开始握手");
                            }
                        }
                    }
                }
                if (ch == null) continue;      // 非握手包 / 已满：丢弃
                ch.FeedPacket(bytes, bytes.Length);
            }

            // 2) tick 所有 channel —— 在 _channels 锁外执行，channel 内部回调不再受该锁约束
            var snapshot = SnapshotChannels();
            for (int i = 0; i < snapshot.Count; i++)
            {
                try { snapshot[i].Tick(); }
                catch (Exception e) { _log.Error("[host] channel tick 异常(" + snapshot[i].Remote + "): " + e); }
            }

            // 3) 回收已关闭的 channel：锁内只做字典操作
            List<IPEndPoint> dead = null;
            List<int> deadIds = null;
            lock (_channels)
            {
                foreach (var kv in _channels)
                {
                    if (!kv.Value.Closed) continue;
                    if (dead == null)
                    {
                        dead = new List<IPEndPoint>();
                        deadIds = new List<int>();
                    }
                    dead.Add(kv.Key);
                    deadIds.Add(kv.Value.ActorId);
                }
                if (dead != null)
                    for (int i = 0; i < dead.Count; i++) _channels.Remove(dead[i]);
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++)
                {
                    ReleaseId(deadIds[i]);
                    _log.Info("[host] 清理连接 " + dead[i] + " (actorId=" + deadIds[i] + ")");
                }
            }

            if (_discovery != null) _discovery.Tick();

            // 4) 所有锁已释放，最后再跑用户回调
            FlushEvents();
        }

        List<UdpChannel> SnapshotChannels()
        {
            lock (_channels) return new List<UdpChannel>(_channels.Values);
        }

        void EnqueueEvent(Action a)
        {
            if (a == null) return;
            lock (_eventsLock) { _events.Enqueue(a); }
        }

        void FlushEvents()
        {
            while (true)
            {
                Action a;
                lock (_eventsLock)
                {
                    if (_events.Count == 0) return;
                    a = _events.Dequeue();
                }
                try { a(); }
                catch (Exception e) { _log.Error("[host] 事件回调异常: " + e); }
            }
        }

        UdpChannel CreateChannel(IPEndPoint from)
        {
            var ch = new UdpChannel(_log, from, delegate (byte[] b, int n) { _listener.SendTo(b, n, from); }, true);
            ch.OnMessage += delegate (byte[] payload) { HandleMessage(ch, payload); };
            ch.OnConnectRequest += delegate (string name)
            {
                if (ch.Connected) return;
                int id = AllocId();
                if (id <= 0)
                {
                    _log.Warn("[host] 没有可用的 actorId，拒绝 " + from);
                    ch.Reject("服务器已满");
                    return;
                }
                ch.ActorId = id;
                ch.Accept();
                Send(ch, BuildWelcome(id, name));
                _log.Info("[host] 玩家 " + name + " 加入，actorId=" + id);
                EnqueueEvent(delegate
                {
                    var h = OnActorJoined;
                    if (h != null)
                    {
                        try { h(id, name); }
                        catch (Exception e) { _log.Error("[host] OnActorJoined 回调异常: " + e.Message); }
                    }
                });
            };
            ch.OnDisconnected += delegate (string reason)
            {
                int id = ch.ActorId;
                string clientName = ch.ClientName;
                _log.Info("[host] 玩家断开 id=" + id + " (" + reason + ")");
                ReleaseId(id);
                EnqueueEvent(delegate
                {
                    var h = OnActorLeft;
                    if (h != null)
                    {
                        try { h(id, clientName); }
                        catch (Exception e) { _log.Error("[host] OnActorLeft 回调异常: " + e.Message); }
                    }
                });
            };
            return ch;
        }

        /// <summary>
        /// 按配置的 MaxPlayers 分配 actorId（主机自己占 0）。
        /// 名额 = MaxPlayers - 1，并夹到协议允许的 1..254。
        /// </summary>
        int AllocId()
        {
            int limit = _maxPlayers - 1;
            if (limit < 1) limit = 1;
            if (limit > 254) limit = 254;   // Welcome 里 actorId 是单字节

            lock (_idsLock)
            {
                for (int i = 1; i <= limit; i++)
                    if (!_usedIds.Contains(i)) { _usedIds.Add(i); return i; }
            }
            return 0;
        }

        void ReleaseId(int id)
        {
            if (id <= 0) return;
            lock (_idsLock) { _usedIds.Remove(id); }
        }

        void HandleMessage(UdpChannel ch, byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            byte type = payload[0];
            switch (type)
            {
                case Msg.Chat:
                    {
                        string text = ReadString(payload, 1);
                        int actor = ch.ActorId;
                        EnqueueEvent(delegate
                        {
                            var cb = OnChatReceived;
                            if (cb != null)
                            {
                                try { cb(actor, text); }
                                catch (Exception e) { _log.Error("[host] OnChatReceived 回调异常: " + e.Message); }
                            }
                        });
                        break;
                    }
                case Msg.Cmd:
                    {
                        if (payload.Length < 3) break;
                        byte kind = payload[1];
                        int plen = payload.Length - 2;
                        byte[] body = new byte[plen];
                        if (plen > 0) Buffer.BlockCopy(payload, 2, body, 0, plen);
                        int actor = ch.ActorId;
                        EnqueueEvent(delegate
                        {
                            var cb = OnCmdReceived;
                            if (cb != null)
                            {
                                try { cb(actor, kind, body); }
                                catch (Exception e) { _log.Error("[host] OnCmdReceived 回调异常: " + e.Message); }
                            }
                        });
                        break;
                    }
                default:
                    _log.Debug("[host] 未知消息 0x" + type.ToString("X2"));
                    break;
            }
        }

        byte[] BuildWelcome(int actorId, string clientName)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Msg.Welcome);
            w.Write((byte)actorId);
            w.Write((byte)_maxPlayers);
            w.Write(_hostName);
            w.Write(_mapName);
            w.Write(_sceneName);
            w.Flush();
            return ms.ToArray();
        }

        public void BroadcastSnapshot(ActorState[] states)
        {
            if (states == null) return;
            byte[] frame = BuildSnapshot(states);
            // 先快照连接列表，锁外逐个发送（Send 内部自己做 socket I/O）
            var targets = SnapshotChannels();
            for (int i = 0; i < targets.Count; i++) Send(targets[i], frame);
        }

        static byte[] BuildSnapshot(ActorState[] states)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Msg.Snapshot);
            w.Write((byte)states.Length);
            for (int i = 0; i < states.Length; i++)
            {
                var s = states[i];
                w.Write((byte)s.Id);
                w.Write(s.Name ?? "");
                w.Write(s.X); w.Write(s.Y); w.Write(s.Z); w.Write(s.Facing);
                w.Write(s.Hp);
                w.Write(s.Down);
            }
            w.Flush();
            return ms.ToArray();
        }

        public void SendChat(string text)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Msg.Chat);
            w.Write(text ?? "");
            w.Flush();
            byte[] frame = ms.ToArray();
            var targets = SnapshotChannels();
            for (int i = 0; i < targets.Count; i++) Send(targets[i], frame);
        }

        static void Send(UdpChannel ch, byte[] frame)
        {
            if (ch != null && ch.Connected) ch.Send(frame);
        }

        static string ReadString(byte[] b, int off)
        {
            if (b == null || off >= b.Length) return "";
            int len = b.Length - off;
            return System.Text.Encoding.UTF8.GetString(b, off, len);
        }

        public void Dispose()
        {
            List<UdpChannel> all;
            lock (_channels)
            {
                all = new List<UdpChannel>(_channels.Values);
                _channels.Clear();
            }
            for (int i = 0; i < all.Count; i++)
            {
                try { all[i].Dispose(); }
                catch (Exception e) { _log.Warn("[host] 关闭连接失败(" + all[i].Remote + "): " + e.Message); }
            }
            if (_discovery != null) { _discovery.Dispose(); _discovery = null; }
            if (_listener != null) { _listener.Dispose(); _listener = null; }
            lock (_eventsLock) { _events.Clear(); }
            _log.Info("[host] 已停止");
        }
    }

    // =====================================================================
    // 客户端
    // =====================================================================
    public sealed class LanClient : IDisposable
    {
        readonly ILog _log;
        UdpListener _listener;
        UdpChannel _ch;
        readonly Queue<byte[]> _inbox = new Queue<byte[]>();

        public int MyActorId { get; private set; }
        public string HostName { get; private set; }
        public string MapName { get; private set; }
        public string SceneName { get; private set; }
        public bool Connected { get { return _ch != null && _ch.Connected; } }
        public ActorState[] LastSnapshot { get; private set; }
        public int LastSnapshotMs { get; private set; }

        public event Action<string> OnWelcome;
        public event Action<string> OnRejected;
        public event Action<ActorState[]> OnSnapshot;
        public event Action<string> OnChat;

        public LanClient(ILog log) { _log = log ?? NullLog.Instance; _listener = new UdpListener(_log); }

        public void Connect(string ip, int port, string playerName)
        {
            if (_ch != null) Disconnect("重连");
            _listener = new UdpListener(_log);
            _listener.OnDatagram += delegate (byte[] data, int len, IPEndPoint from)
            {
                if (_ch != null) { lock (_inbox) { byte[] c = new byte[len]; Buffer.BlockCopy(data, 0, c, 0, len); _inbox.Enqueue(c); } }
            };
            try { _listener.Bind(0); }
            catch (Exception e) { _log.Error("[client] 绑定本地端口失败: " + e.Message); return; }

            var ep = new IPEndPoint(IPAddress.Parse(ip), port);
            _ch = new UdpChannel(_log, ep, delegate (byte[] b, int n) { _listener.SendTo(b, n, ep); }, false);
            _ch.OnMessage += delegate (byte[] payload) { Handle(payload); };
            _ch.OnDisconnected += delegate (string reason) { _log.Warn("[client] 与主机断开: " + reason); };
            _ch.BeginConnect(playerName ?? "Inmate", 5000);
            _log.Info("[client] 正在连接 " + ip + ":" + port);
        }

        void Handle(byte[] payload)
        {
            if (payload == null || payload.Length < 2) return;
            byte type = payload[0];
            try
            {
                using (var ms = new MemoryStream(payload, 1, payload.Length - 1))
                using (var r = new BinaryReader(ms))
                {
                    switch (type)
                    {
                        case Msg.Welcome:
                            MyActorId = r.ReadByte();
                            int max = r.ReadByte();
                            HostName = r.ReadString();
                            MapName = r.ReadString();
                            SceneName = r.ReadString();
                            _log.Info("[client] 加入成功 actorId=" + MyActorId + " 主机=" + HostName + " 地图=" + MapName + " 上限=" + max);
                            _ch.ActorId = MyActorId;
                            _ch.ClientName = HostName;
                            var hw = OnWelcome;
                            if (hw != null)
                            {
                                try { hw(MapName); }
                                catch (Exception e) { _log.Error("[client] OnWelcome 回调异常: " + e.Message); }
                            }
                            break;
                        case Msg.Reject:
                            string reason = r.ReadString();
                            _log.Warn("[client] 被拒绝: " + reason);
                            var hr = OnRejected;
                            if (hr != null)
                            {
                                try { hr(reason); }
                                catch (Exception e) { _log.Error("[client] OnRejected 回调异常: " + e.Message); }
                            }
                            break;
                        case Msg.Snapshot:
                            int n = r.ReadByte();
                            var states = new ActorState[n];
                            for (int i = 0; i < n; i++)
                            {
                                var s = new ActorState();
                                s.Id = r.ReadByte();
                                s.Name = r.ReadString();
                                s.X = r.ReadSingle(); s.Y = r.ReadSingle(); s.Z = r.ReadSingle(); s.Facing = r.ReadSingle();
                                s.Hp = r.ReadSingle();
                                s.Down = r.ReadBoolean();
                                s.StampMs = Environment.TickCount;
                                states[i] = s;
                            }
                            LastSnapshot = states;
                            LastSnapshotMs = Environment.TickCount;
                            var hs = OnSnapshot;
                            if (hs != null) { try { hs(states); } catch (Exception e) { _log.Error("[client] 应用快照异常: " + e.Message); } }
                            break;
                        case Msg.Chat:
                            string text = r.ReadString();
                            var hc = OnChat;
                            if (hc != null)
                            {
                                try { hc(text); }
                                catch (Exception e) { _log.Error("[client] OnChat 回调异常: " + e.Message); }
                            }
                            break;
                    }
                }
            }
            catch (Exception e) { _log.Error("[client] 解析消息异常: " + e); }
        }

        public void SendCmd(byte kind, byte[] payload)
        {
            if (_ch == null || !_ch.Connected) return;
            int plen = payload == null ? 0 : payload.Length;
            byte[] frame = new byte[2 + plen];
            frame[0] = Msg.Cmd;
            frame[1] = kind;
            if (plen > 0) Buffer.BlockCopy(payload, 0, frame, 2, plen);
            _ch.Send(frame);
        }

        public void SendChat(string text)
        {
            if (_ch == null || !_ch.Connected) return;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(Msg.Chat);
            w.Write(text ?? "");
            w.Flush();
            _ch.Send(ms.ToArray());
        }

        public void Tick()
        {
            if (_ch == null) return;
            while (true)
            {
                byte[] pkt;
                lock (_inbox) { if (_inbox.Count == 0) break; pkt = _inbox.Dequeue(); }
                _ch.FeedPacket(pkt, pkt.Length);
            }
            _ch.Tick();
        }

        public void Disconnect(string reason)
        {
            if (_ch != null) { _ch.Dispose(); _ch = null; }
            if (_listener != null) { _listener.Dispose(); _listener = null; }
            _log.Info("[client] 已断开: " + reason);
        }

        public void Dispose() { Disconnect("dispose"); }
    }

    // =====================================================================
    // 反射调用器：把网络消息翻译成游戏里的 RPC
    // =====================================================================
    public static class RpcInvoker
    {
        /// <summary>
        /// 在指定类型上按名字找方法并调用。参数按目标参数类型做基础转换。
        /// 这是「通道 → 游戏」的桥，具体 RPC 名请从 probe_report.txt 里挑。
        /// </summary>
        public static bool TryInvoke(string typeFullName, string methodName, object instance, object[] args, ILog log)
        {
            Type t = instance != null ? instance.GetType() : NetProbe.FindType(typeFullName);
            if (t == null) { log.Warn("[rpc] 找不到类型 " + typeFullName); return false; }

            var flags = BindingFlags.Public | BindingFlags.NonPublic | (instance != null ? BindingFlags.Instance : BindingFlags.Static);
            var cands = t.GetMethods(flags);
            for (int i = 0; i < cands.Length; i++)
            {
                var mi = cands[i];
                if (mi.Name != methodName) continue;
                var ps = mi.GetParameters();
                if (ps.Length != (args == null ? 0 : args.Length)) continue;
                try
                {
                    object[] conv = new object[ps.Length];
                    for (int p = 0; p < ps.Length; p++) conv[p] = ConvertTo(args[p], ps[p].ParameterType);
                    mi.Invoke(instance, conv);
                    return true;
                }
                catch (Exception e)
                {
                    log.Warn("[rpc] 调用 " + t.Name + "." + methodName + " 失败: " + (e.InnerException ?? e).Message);
                }
            }
            log.Debug("[rpc] 未找到匹配方法 " + t.Name + "." + methodName);
            return false;
        }

        static object ConvertTo(object v, Type target)
        {
            if (v == null) return target.IsValueType ? Activator.CreateInstance(target) : null;
            if (target.IsInstanceOfType(v)) return v;
            try { return Convert.ChangeType(v, target); }
            catch { return v; }
        }
    }
}



