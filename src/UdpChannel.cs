using System;
using System.Collections.Generic;
using System.Net;

namespace TES2.LanMod
{
    public enum PktType : byte
    {
        Data = 0,
        ConnectReq = 1,
        ConnectAck = 2,
        Disconnect = 3,
        Ping = 4,
        Pong = 5,
    }

    /// <summary>
    /// 单条连接的可靠有序 UDP 通道。
    /// 协议：14 字节头 [magic T2][ver][type][seq u16][ackSeq u16][ackBits u32][len u16] + payload
    /// 可靠性：16 位序号 + 33 位 ACK 窗口 + 超时重传（RTO 100ms -> 1000ms，最多 24 次）
    /// 语义：只保证「可靠 + 有序」，用在 RPC 流上；不做分片，单包上限 MaxPayload。
    /// 
    /// 线程模型：FeedPacket / Tick 均在主线程调用；Send 可在任意线程调用（加锁）。
    /// </summary>
    public sealed class UdpChannel : IDisposable
    {
        public const byte ProtocolVersion = 1;
        public const int HeaderSize = 14;
        public const int MaxPayload = 1100;

        const int RtoInitialMs = 100;
        const int RtoMaxMs = 1000;
        const int MaxRetries = 24;
        const int MaxRecvBuffer = 512;
        const int IdleTimeoutMs = 15000;
        const int PingIntervalMs = 1500;
        const int ConnectRetryMs = 300;
        const int MaxInboxPerTick = 64;

        /// <summary>未确认包队列上限：对端不响应时也不能无限吃内存。</summary>
        public const int MaxPending = 256;

        struct Pending
        {
            public byte[] Packet;
            public long NextSendMs;
            public int RtoMs;
            public int Retries;
        }

        readonly ILog _log;
        readonly IPEndPoint _remote;
        readonly Action<byte[], int> _send;
        readonly bool _host;
        readonly object _sync = new object();

        readonly Dictionary<ushort, Pending> _pending = new Dictionary<ushort, Pending>();
        readonly Dictionary<ushort, byte[]> _recvBuf = new Dictionary<ushort, byte[]>();
        readonly Queue<byte[]> _inbox = new Queue<byte[]>();
        readonly Queue<string> _connectReqs = new Queue<string>();
        readonly List<ushort> _scratch = new List<ushort>();

        ushort _sendSeq;
        ushort _recvNext;
        ushort _recvAckSeq;
        uint _recvAckBits;
        long _lastRecvMs;
        long _lastPingMs;
        long _nextConnectRetryMs;
        long _connectDeadlineMs;
        int _connected;          // 0/1，用 int 便于跨线程
        volatile bool _closed;

        public event Action<byte[]> OnMessage;
        public event Action<string> OnDisconnected;
        public event Action<string> OnConnectRequest;
        /// <summary>可靠包重传 MaxRetries 次仍无 ACK（或队列已满）时触发，seq 为被丢弃的序号。</summary>
        public event Action<ushort> OnSendFailed;

        public bool Connected { get { return _connected == 1; } }
        public bool IsHost { get { return _host; } }
        public IPEndPoint Remote { get { return _remote; } }
        public string ClientName { get; set; }
        public int ActorId { get; set; }
        public bool Closed { get { return _closed; } }
        public long LastRecvMs { get { lock (_sync) return _lastRecvMs; } }
        public int PendingCount { get { lock (_sync) return _pending.Count; } }
        public int RoundTripMs { get; private set; }

        public UdpChannel(ILog log, IPEndPoint remote, Action<byte[], int> sendRaw, bool host)
        {
            _log = log ?? NullLog.Instance;
            _remote = remote;
            _send = sendRaw;
            _host = host;
            _lastRecvMs = NowMs();
            _lastPingMs = NowMs();
        }

        // ------------------------------------------------------------------
        // 建立连接
        // ------------------------------------------------------------------
        /// <summary>客户端：开始握手（在 timeoutMs 内每 300ms 重发一次 ConnectReq）。</summary>
        public void BeginConnect(string playerName, int timeoutMs)
        {
            _connectDeadlineMs = NowMs() + timeoutMs;
            _nextConnectRetryMs = 0;
            SendConnectRequest(playerName);
        }

        void SendConnectRequest(string playerName)
        {
            byte[] name = System.Text.Encoding.UTF8.GetBytes(playerName ?? "Inmate");
            if (name.Length > 32) { byte[] t = new byte[32]; Buffer.BlockCopy(name, 0, t, 0, 32); name = t; }
            var payload = new byte[2 + name.Length];
            payload[0] = ProtocolVersion;
            payload[1] = (byte)name.Length;
            if (name.Length > 0) Buffer.BlockCopy(name, 0, payload, 2, name.Length);
            SendPacket(PktType.ConnectReq, 0, payload);
            _nextConnectRetryMs = NowMs() + ConnectRetryMs;
        }

        /// <summary>主机：接受这条连接并回 ACK。</summary>
        public void Accept()
        {
            if (_connected == 1) return;
            SendPacket(PktType.ConnectAck, 0, new byte[] { ProtocolVersion });
            _connected = 1;
            _lastRecvMs = NowMs();
            _log.Info("[lan] 接受连接 " + _remote);
        }

        /// <summary>主机：拒绝（发 Disconnect 后由上层丢弃 channel）。</summary>
        public void Reject(string reason)
        {
            SendPacket(PktType.Disconnect, 0, new byte[0]);
            _log.Info("[lan] 拒绝连接 " + _remote + ": " + reason);
            _closed = true;
        }

        // ------------------------------------------------------------------
        // 发送
        // ------------------------------------------------------------------
        /// <summary>
        /// 发送一条可靠数据。返回 false 表示没有写进重传队列（未连接 / 超长 / 队列已满）。
        /// socket I/O 在锁外执行，_sync 只保护状态。
        /// </summary>
        public bool Send(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return false;
            if (payload.Length > MaxPayload)
            {
                _log.Error("[lan] payload " + payload.Length + "B 超过 " + MaxPayload + "B（未实现分片），丢弃");
                return false;
            }

            byte[] pkt = null;
            ushort seq = 0;
            bool overflow = false;

            lock (_sync)
            {
                if (_connected == 0) { _log.Warn("[lan] 未连接，丢弃发送"); return false; }
                if (_pending.Count >= MaxPending)
                {
                    // 队列满了还继续塞就是给对端做内存炸弹，直接拒绝并上报
                    overflow = true;
                    seq = _sendSeq;
                }
                else
                {
                    seq = _sendSeq++;
                    pkt = BuildPacket(PktType.Data, seq, payload);
                    var p = new Pending();
                    p.Packet = pkt;
                    p.RtoMs = RtoInitialMs;
                    p.NextSendMs = NowMs() + RtoInitialMs;
                    _pending[seq] = p;
                }
            }

            if (overflow)
            {
                _log.Warn("[lan] 重传队列已满（上限 " + MaxPending + "），丢弃待发序号 " + seq + " -> " + _remote);
                RaiseSendFailed(seq);
                return false;
            }

            // 锁外做真正的 socket 写，避免阻塞持锁线程（可能是 Unity 主线程）
            DoSend(pkt);
            return true;
        }

        void SendPacket(PktType type, ushort seq, byte[] payload)
        {
            byte[] pkt = BuildPacket(type, seq, payload);
            DoSend(pkt);
        }

        void DoSend(byte[] pkt)
        {
            if (pkt == null) return;
            try { _send(pkt, pkt.Length); }
            catch (Exception e) { if (!_closed) _log.Warn("[lan] send: " + e.Message); }
        }

        /// <summary>在锁外通知上层：某个可靠包被丢弃了（重传超限或队列满）。</summary>
        void RaiseSendFailed(ushort seq)
        {
            var h = OnSendFailed;
            if (h == null) return;
            try { h(seq); }
            catch (Exception e) { _log.Error("[lan] OnSendFailed 回调异常: " + e.Message); }
        }

        byte[] BuildPacket(PktType type, ushort seq, byte[] payload)
        {
            int len = payload == null ? 0 : payload.Length;
            var b = new byte[HeaderSize + len];
            b[0] = (byte)'T';
            b[1] = (byte)'2';
            b[2] = ProtocolVersion;
            b[3] = (byte)type;
            W16(b, 4, seq);
            lock (_sync)
            {
                W16(b, 6, _recvAckSeq);
                b[8] = (byte)(_recvAckBits & 0xFF);
                b[9] = (byte)((_recvAckBits >> 8) & 0xFF);
                b[10] = (byte)((_recvAckBits >> 16) & 0xFF);
                b[11] = (byte)((_recvAckBits >> 24) & 0xFF);
            }
            W16(b, 12, (ushort)len);
            if (len > 0) Buffer.BlockCopy(payload, 0, b, HeaderSize, len);
            return b;
        }

        // ------------------------------------------------------------------
        // 接收（由上层从 UdpListener 路由进来，主线程）
        // ------------------------------------------------------------------
        public void FeedPacket(byte[] b, int n)
        {
            if (_closed || n < HeaderSize) return;
            if (b[0] != (byte)'T' || b[1] != (byte)'2') return;
            if (b[2] != ProtocolVersion)
            {
                _log.Warn("[lan] 协议版本不匹配: 对端 " + b[2] + " 本地 " + ProtocolVersion);
                return;
            }

            var type = (PktType)b[3];
            ushort seq = R16(b, 4);
            ushort ackSeq = R16(b, 6);
            uint ackBits = (uint)(b[8] | (b[9] << 8) | (b[10] << 16) | (b[11] << 24));
            int payLen = R16(b, 12);
            if (HeaderSize + payLen > n) return;

            lock (_sync) { _lastRecvMs = NowMs(); }

            if (type == PktType.ConnectAck)
            {
                _connected = 1;
                _log.Info("[lan] 握手成功 " + _remote);
                return;
            }

            if (type == PktType.ConnectReq)
            {
                if (_connected == 1) return;
                string name = "Inmate";
                if (payLen >= 2)
                {
                    int nl = b[HeaderSize + 1];
                    if (nl > 0 && nl <= 32 && HeaderSize + 2 + nl <= n)
                        name = System.Text.Encoding.UTF8.GetString(b, HeaderSize + 2, nl);
                }
                lock (_sync) { _connectReqs.Enqueue(name); }
                return;
            }

            if (_connected == 0) return;

            if (type == PktType.Disconnect)
            {
                Close("对端断开");
                return;
            }
            if (type == PktType.Ping) { SendPacket(PktType.Pong, 0, new byte[0]); return; }
            if (type == PktType.Pong) { return; }

            AcknowledgePeer(ackSeq, ackBits);

            if (type != PktType.Data) return;

            byte[] payload;
            if (payLen == 0) payload = new byte[0];
            else { payload = new byte[payLen]; Buffer.BlockCopy(b, HeaderSize, payload, 0, payLen); }

            lock (_sync)
            {
                UpdateRecvAck(seq);
                if (seq == _recvNext)
                {
                    _inbox.Enqueue(payload);
                    _recvNext = (ushort)(_recvNext + 1);
                    while (_recvBuf.ContainsKey(_recvNext))
                    {
                        _inbox.Enqueue(_recvBuf[_recvNext]);
                        _recvBuf.Remove(_recvNext);
                        _recvNext = (ushort)(_recvNext + 1);
                    }
                }
                else if (IsNewer(seq, _recvNext))
                {
                    if (_recvBuf.Count < MaxRecvBuffer && !_recvBuf.ContainsKey(seq)) _recvBuf[seq] = payload;
                }
            }
        }

        void AcknowledgePeer(ushort ackSeq, uint ackBits)
        {
            lock (_sync)
            {
                if (_pending.Count == 0) return;
                _scratch.Clear();
                foreach (var kv in _pending)
                {
                    ushort s = kv.Key;
                    if (s == ackSeq) { _scratch.Add(s); continue; }
                    if (IsOlder(s, ackSeq) && InAckWindow(s, ackSeq, ackBits)) _scratch.Add(s);
                }
                for (int i = 0; i < _scratch.Count; i++) _pending.Remove(_scratch[i]);
            }
        }

        static bool InAckWindow(ushort s, ushort ackSeq, uint ackBits)
        {
            int diff = (ushort)(ackSeq - s);
            if (diff <= 0 || diff > 33) return false;
            return ((ackBits >> (diff - 1)) & 1u) == 1u;
        }

        void UpdateRecvAck(ushort seq)
        {
            if (seq == _recvAckSeq) return;
            if (IsNewer(seq, _recvAckSeq))
            {
                int shift = (ushort)(seq - _recvAckSeq);
                if (shift >= 32) _recvAckBits = 0;
                else _recvAckBits = (_recvAckBits << shift) | (1u << (shift - 1));
                _recvAckSeq = seq;
            }
            else if (InAckWindow(seq, _recvAckSeq, _recvAckBits))
            {
                int diff = (ushort)(_recvAckSeq - seq);
                _recvAckBits |= (1u << (diff - 1));
            }
        }

        static bool IsNewer(ushort a, ushort b) { return (short)(a - b) > 0; }
        static bool IsOlder(ushort a, ushort b) { return (short)(a - b) < 0; }

        // ------------------------------------------------------------------
        // 主线程 tick
        // ------------------------------------------------------------------
        public void Tick()
        {
            long now = NowMs();

            if (_closed) return;

            if (_host)
            {
                string pendingName;
                while (true)
                {
                    lock (_sync)
                    {
                        if (_connectReqs.Count == 0) break;
                        pendingName = _connectReqs.Dequeue();
                    }
                    ClientName = pendingName;
                    var h = OnConnectRequest;
                    if (h != null) h(pendingName);
                    else Accept();
                }
            }
            else
            {
                if (_connected == 0)
                {
                    if (now > _connectDeadlineMs) { Close("握手超时"); return; }
                    if (now >= _nextConnectRetryMs) SendConnectRequest(ClientName ?? "Inmate");
                }
            }

            // 重传：状态变更在锁内，socket 写入与失败通知在锁外
            List<byte[]> resend = null;
            List<ushort> failed = null;
            lock (_sync)
            {
                if (_pending.Count > 0)
                {
                    _scratch.Clear();
                    foreach (var kv in _pending) if (now >= kv.Value.NextSendMs) _scratch.Add(kv.Key);
                    for (int i = 0; i < _scratch.Count; i++)
                    {
                        ushort s = _scratch[i];
                        if (!_pending.ContainsKey(s)) continue;
                        var p = _pending[s];
                        if (p.Retries >= MaxRetries)
                        {
                            _pending.Remove(s);
                            if (failed == null) failed = new List<ushort>();
                            failed.Add(s);
                            continue;
                        }
                        p.Retries++;
                        p.RtoMs = Math.Min(p.RtoMs * 3 / 2, RtoMaxMs);
                        p.NextSendMs = now + p.RtoMs;
                        _pending[s] = p;
                        if (resend == null) resend = new List<byte[]>();
                        resend.Add(p.Packet);
                    }
                }
            }

            if (resend != null)
            {
                for (int i = 0; i < resend.Count; i++) DoSend(resend[i]);
            }
            if (failed != null)
            {
                for (int i = 0; i < failed.Count; i++)
                {
                    _log.Warn("[lan] 重传 " + MaxRetries + " 次仍无 ACK，丢弃序号 " + failed[i] + " -> " + _remote);
                    RaiseSendFailed(failed[i]);
                }
            }

            if (_connected == 1)
            {
                if (now - LastRecvMs > IdleTimeoutMs) { Close("心跳超时"); return; }
                if (now - _lastPingMs > PingIntervalMs)
                {
                    _lastPingMs = now;
                    SendPacket(PktType.Ping, 0, new byte[0]);
                }
            }

            // 投递到主线程
            int budget = MaxInboxPerTick;
            while (budget-- > 0)
            {
                byte[] msg;
                lock (_sync)
                {
                    if (_inbox.Count == 0) break;
                    msg = _inbox.Dequeue();
                }
                var h = OnMessage;
                if (h != null)
                {
                    try { h(msg); }
                    catch (Exception e) { _log.Error("[lan] OnMessage 异常: " + e); }
                }
            }
        }

        public void Close(string reason)
        {
            if (_closed) return;
            bool was = _connected == 1;
            _closed = true;
            _connected = 0;
            try { SendPacket(PktType.Disconnect, 0, new byte[0]); }
            catch (Exception e) { _log.Debug("[lan] 发送断开包失败: " + e.Message); }
            _log.Info("[lan] 连接关闭: " + (reason ?? "") + " (" + _remote + ")");
            if (was)
            {
                var h = OnDisconnected;
                if (h != null)
                {
                    try { h(reason); }
                    catch (Exception e) { _log.Error("[lan] OnDisconnected 回调异常: " + e.Message); }
                }
            }
        }

        public void Dispose() { Close("dispose"); }

        static void W16(byte[] b, int off, ushort v) { b[off] = (byte)(v & 0xFF); b[off + 1] = (byte)(v >> 8); }
        static ushort R16(byte[] b, int off) { return (ushort)(b[off] | (b[off + 1] << 8)); }
        static long NowMs() { return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond; }
    }
}


