using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TES2.LanMod
{
    public sealed class RoomInfo
    {
        public IPEndPoint Source;
        public string Name = "";
        public string Map = "";
        public string Version = "";
        public int Players;
        public int MaxPlayers;
        public int GamePort;
        public long LastSeenMs;

        public string Address { get { return Source == null ? "?" : Source.Address.ToString(); } }
        public string Key { get { return Address + ":" + GamePort; } }
        public override string ToString()
        {
            return Name + "  [" + Map + "]  " + Players + "/" + MaxPlayers + "  " + Address + ":" + GamePort;
        }
    }

    /// <summary>
    /// 局域网房间发现：主机周期性 UDP 广播房间信息，客户端监听同一端口维护房间列表。
    /// 报文（UTF-8 文本，便于用 Wireshark 直接看）：
    ///   TES2LAN|1|游戏名|地图|当前人数|上限|游戏端口|mod版本
    /// </summary>
    public sealed class LanDiscovery : IDisposable
    {
        public const int DiscoveryPort = 47777;
        const string Magic = "TES2LAN|1|";

        readonly ILog _log;
        UdpListener _listener;
        int _announceSocketPort;
        Socket _announceSock;

        volatile bool _announcing;
        string _hostName = "";
        string _map = "";
        string _version = "0.1.0";
        int _gamePort;
        int _players = 1;
        int _maxPlayers = 4;
        long _lastAnnounceMs;

        // _rooms 由 UDP 接收线程（HandleDatagram）写入，由 Unity 主线程（Tick / OnGUI）读取，
        // 所有访问都必须走 _roomsLock。
        readonly Dictionary<string, RoomInfo> _rooms = new Dictionary<string, RoomInfo>();
        private readonly object _roomsLock = new object();

        public event Action<RoomInfo> OnRoomFound;
        public event Action<RoomInfo> OnRoomLost;

        /// <summary>
        /// 线程安全快照：返回新的列表，调用方可以随便遍历 / 排序 / Count，
        /// 不会再拿到会被接收线程改动的活字典视图。
        /// </summary>
        public List<RoomInfo> GetRoomsSnapshot()
        {
            var list = new List<RoomInfo>();
            lock (_roomsLock)
            {
                foreach (var kv in _rooms)
                    if (kv.Value != null) list.Add(kv.Value);
            }
            // 排序放在锁外，避免在锁里做不必要的 CPU 工作
            list.Sort(delegate (RoomInfo a, RoomInfo b) { return string.CompareOrdinal(a.Key, b.Key); });
            return list;
        }

        /// <summary>兼容旧调用：现在是快照副本，不再是活视图。</summary>
        public ICollection<RoomInfo> Rooms { get { return GetRoomsSnapshot(); } }

        /// <summary>房间数量（加锁读取）。</summary>
        public int RoomCount { get { lock (_roomsLock) return _rooms.Count; } }

        public bool Announcing { get { return _announcing; } }

        public LanDiscovery(ILog log) { _log = log ?? NullLog.Instance; }

        // ---------------------------------------------------------------
        // 客户端：监听广播
        // ---------------------------------------------------------------
        public void StartListening()
        {
            if (_listener != null) return;
            _listener = new UdpListener(_log);
            _listener.OnDatagram += HandleDatagram;
            try
            {
                _listener.Bind(DiscoveryPort);
            }
            catch (Exception e)
            {
                _log.Error("[lan] 无法监听发现端口 " + DiscoveryPort + ": " + e.Message +
                           "（同机双开时正常，两台机器上不会出现）");
            }
        }

        void HandleDatagram(byte[] data, int len, IPEndPoint from)
        {
            if (len < Magic.Length) return;
            string text;
            try { text = System.Text.Encoding.UTF8.GetString(data, 0, len); }
            catch (Exception e) { _log.Debug("[lan] 发现报文解码失败(" + len + "B): " + e.Message); return; }
            if (!text.StartsWith(Magic)) return;

            string[] f = text.Split('|');
            if (f.Length < 8) return;

            var room = new RoomInfo();
            room.Source = from;
            room.Name = f[2];
            room.Map = f[3];
            int.TryParse(f[4], out room.Players);
            int.TryParse(f[5], out room.MaxPlayers);
            int.TryParse(f[6], out room.GamePort);
            room.Version = f[7];
            room.LastSeenMs = NowMs();

            // 同一房间可能从多张网卡收到广播，按 ip:port 去重
            string key = room.Key;
            bool isNew;
            lock (_roomsLock)
            {
                isNew = !_rooms.ContainsKey(key);
                _rooms[key] = room;   // 已存在也覆盖，刷新 LastSeenMs
            }

            // 用户回调在锁外触发，避免在锁里跑上层代码
            if (isNew)
            {
                _log.Info("[lan] 发现房间: " + room);
                var h = OnRoomFound;
                if (h != null)
                {
                    try { h(room); }
                    catch (Exception e) { _log.Warn("[lan] OnRoomFound 回调异常: " + e.Message); }
                }
            }
        }

        // ---------------------------------------------------------------
        // 主机：广播自己
        // ---------------------------------------------------------------
        public void StartAnnouncing(string hostName, string map, int gamePort, int maxPlayers)
        {
            _hostName = hostName ?? "Inmate";
            _map = map ?? "";
            _gamePort = gamePort;
            _maxPlayers = maxPlayers;
            _version = LanModVersion.Value;
            _announcing = true;
            _lastAnnounceMs = 0;
            if (_announceSock == null)
            {
                _announceSock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                _announceSock.EnableBroadcast = true;
                _announceSock.Bind(new IPEndPoint(IPAddress.Any, 0));
                _announceSocketPort = ((IPEndPoint)_announceSock.LocalEndPoint).Port;
            }
            SendAnnounce();
            _log.Info("[lan] 开始广播房间（发现端口 " + DiscoveryPort + "）");
        }

        public void StopAnnouncing()
        {
            _announcing = false;
            if (_announceSock != null)
            {
                try { _announceSock.Close(); }
                catch (Exception e) { _log.Debug("[lan] 关闭广播 socket 失败: " + e.Message); }
                _announceSock = null;
            }
        }

        public void SetPlayers(int players) { _players = players; }

        void SendAnnounce()
        {
            if (_announceSock == null) return;
            string text = Magic + _hostName + "|" + _map + "|" + _players + "|" + _maxPlayers + "|" + _gamePort + "|" + _version;
            byte[] buf = System.Text.Encoding.UTF8.GetBytes(text);

            // 255.255.255.255 在部分交换机/防火墙上会被过滤，所以同时发每张网卡的定向广播
            var targets = new List<IPEndPoint>();
            targets.Add(new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (ua.IPv4Mask == null) continue;
                        byte[] ip = ua.Address.GetAddressBytes();
                        byte[] mask = ua.IPv4Mask.GetAddressBytes();
                        byte[] bc = new byte[4];
                        for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | (mask[i] ^ 0xFF));
                        var ep = new IPEndPoint(new IPAddress(bc), DiscoveryPort);
                        if (!targets.Contains(ep)) targets.Add(ep);
                    }
                }
            }
            catch (Exception e) { _log.Debug("[lan] 枚举网卡失败: " + e.Message); }

            for (int i = 0; i < targets.Count; i++)
            {
                try { _announceSock.SendTo(buf, targets[i]); }
                catch (Exception e) { _log.Debug("[lan] 广播到 " + targets[i] + " 失败: " + e.Message); }
            }
        }

        // ---------------------------------------------------------------
        // 主线程 tick
        // ---------------------------------------------------------------
        public void Tick()
        {
            long now = NowMs();

            if (_announcing && now - _lastAnnounceMs >= 1000)
            {
                _lastAnnounceMs = now;
                SendAnnounce();
            }

            // 先把超时的房间从字典里摘出来（持锁），再在锁外通知上层
            List<RoomInfo> lost = null;
            lock (_roomsLock)
            {
                if (_rooms.Count > 0)
                {
                    List<string> dead = null;
                    foreach (var kv in _rooms)
                    {
                        if (kv.Value == null) continue;
                        if (now - kv.Value.LastSeenMs > 6000)
                        {
                            if (dead == null) dead = new List<string>();
                            dead.Add(kv.Key);
                        }
                    }
                    if (dead != null)
                    {
                        lost = new List<RoomInfo>(dead.Count);
                        for (int i = 0; i < dead.Count; i++)
                        {
                            RoomInfo r;
                            if (_rooms.TryGetValue(dead[i], out r) && r != null) lost.Add(r);
                            _rooms.Remove(dead[i]);
                        }
                    }
                }
            }

            if (lost == null) return;
            for (int i = 0; i < lost.Count; i++)
            {
                _log.Info("[lan] 房间消失: " + lost[i]);
                var h = OnRoomLost;
                if (h != null)
                {
                    try { h(lost[i]); }
                    catch (Exception e) { _log.Warn("[lan] OnRoomLost 回调异常: " + e.Message); }
                }
            }
        }

        public void Dispose()
        {
            StopAnnouncing();
            if (_listener != null) { _listener.Dispose(); _listener = null; }
        }

        static long NowMs() { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }
    }

    public static class LanModVersion
    {
        public const string Value = "0.1.0";
    }
}
