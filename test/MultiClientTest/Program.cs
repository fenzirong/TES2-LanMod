// Track 3 — Multi-Client Protocol Test Suite
// -----------------------------------------------------------------------------
// 只读使用 src/ 的共享实现（不做任何修改）：本工程把 PhotonLiteServer 链接进来跑一份
// 内嵌服务端，然后用**裸 UDP 手搓**的 ENet + Protocol16 客户端从外部驱动它。
//
// 为什么不用真正的 PUN 客户端：4 个测试要验的是协议层契约（分房 actorNr、ENet 分片重组、
// 事件缓存重放、跨 socket 房间授权的一次性消费），需要逐字节控制包头与命令流。
//
// 线路格式（与 src/PhotonServer/PhotonLiteServer.cs 的解析器一一对应）：
//   UDP 包 = [peerId:2 BE][flags:1][cmdCount:1][serverSentTime:4 BE][challenge:4 BE][cmd...]
//   cmd    = [type:1][channel:1][flags:1][reserved:1][size:4 BE][seq:4 BE][额外头][payload]
//     SEND_UNRELIABLE(7) 额外 4B；SEND_FRAGMENT(8) 额外 20B：
//       [startSeqNum:4][fragCount:4][fragNum:4][totalLen:4][fragOffset:4] → 头 32B
//   payload 前两字节 = [0xF3][msgType]，msgType: 2=OperationRequest 3=OperationResponse 4=EventData
// -----------------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ExitGames.Client.Photon;
using TES2.LanMod;

// ExitGames.Client.Photon 里的 Hashtable 与 System.Collections.Hashtable 同名：
// 固定用别名，保证 251/249/248 这些参数序列化成 Photon 的 0x44 表（服务端按该类型读）。
using PhotonHashtable = ExitGames.Client.Photon.Hashtable;

namespace MultiClientTest
{
    // ===================== 协议常量 =====================
    static class Cmd
    {
        public const byte Ack = 1;
        public const byte Connect = 2;
        public const byte VerifyConnect = 3;
        public const byte Disconnect = 4;
        public const byte SendReliable = 6;
        public const byte SendUnreliable = 7;
        public const byte SendFragment = 8;
    }

    static class Msg
    {
        public const byte Operation = 2;
        public const byte OperationResponse = 3;
        public const byte Event = 4;
    }

    static class Op
    {
        public const byte Authenticate = 230;
        public const byte JoinLobby = 229;
        public const byte CreateGame = 227;
        public const byte JoinGame = 226;
        public const byte GetGameList = 217;
        public const byte SetProperties = 252;
        public const byte RaiseEvent = 253;
    }

    static class Pk
    {
        public const byte Secret = 221;
        public const byte UserId = 225;
        public const byte NickName = 202;
        public const byte Address = 230;
        public const byte GameList = 222;
        public const byte ActorList = 252;
        public const byte ActorNr = 254;
        public const byte PlayerProperties = 249;
        public const byte GameProperties = 248;   // 房间属性表
        public const byte MasterClientId = 248;   // 房间属性表里的 MasterClientId 键
        public const byte RoomName = 255;
        public const byte Properties = 251;
        public const byte Broadcast = 250;
        public const byte EventCode = 244;
        public const byte EventData = 245;
        public const byte Cache = 247;
        public const byte ReceiverGroup = 246;
    }

    static class Ev
    {
        public const byte Join = 255;
        public const byte Leave = 254;
        public const byte PropertiesChanged = 253;
    }

    // ===================== 日志 =====================
    sealed class ConsoleLog : ILog
    {
        readonly bool _verbose;
        public ConsoleLog(bool verbose) { _verbose = verbose; }
        public void Info(string msg) { if (_verbose) Console.WriteLine("[srv] " + msg); }
        public void Warn(string msg) { if (_verbose) Console.WriteLine("[srv][warn] " + msg); }
        public void Error(string msg) { Console.WriteLine("[srv][error] " + msg); }
        public void Debug(string msg) { if (_verbose) Console.WriteLine("[srv][dbg] " + msg); }
    }

    // ===================== 收到的 EventData（带到达序号） =====================
    sealed class RecvEvent
    {
        public EventData Data;
        public long Ord;
        public byte Code { get { return Data.Code; } }
        public Dictionary<byte, object> Parameters { get { return Data.Parameters; } }
    }

    // ===================== 裸 UDP ENet + Protocol16 客户端 =====================
    sealed class TestClient : IDisposable
    {
        /// <summary>发送侧单片负载上限（服务端 MaxFragmentPayload 同为 1100）。</summary>
        public const int MtuPayload = 1100;

        static readonly Protocol16 TxProto = new Protocol16();
        static readonly object TxGate = new object();
        static int _peerSeed;

        readonly UdpClient _udp;
        readonly IPEndPoint _server;
        readonly short _peerId;
        readonly Protocol16 _rxProto = new Protocol16();
        readonly object _gate = new object();
        readonly List<OperationResponse> _responses = new List<OperationResponse>();
        readonly List<RecvEvent> _events = new List<RecvEvent>();
        readonly Dictionary<string, FragAssembly> _frags = new Dictionary<string, FragAssembly>();
        readonly Thread _rx;
        readonly bool _verbose;
        readonly int _challenge;

        volatile bool _running = true;
        volatile bool _verified;
        int _seq;
        long _eventOrd;

        public readonly string Tag;
        public int FragmentsSent;
        public int FragmentsReceived;

        sealed class FragAssembly
        {
            public byte[] Buffer;
            public bool[] Got;
            public int Count;
            public int Have;
        }

        public TestClient(string tag, int port, bool verbose)
        {
            Tag = tag;
            _verbose = verbose;
            _server = new IPEndPoint(IPAddress.Loopback, port);
            _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _udp.Client.ReceiveTimeout = 200;
            _peerId = (short)(Interlocked.Increment(ref _peerSeed));
            _challenge = (int)(DateTime.UtcNow.Ticks & 0x7FFFFFFF) ^ (_peerId * 7919);
            _rx = new Thread(RxLoop);
            _rx.IsBackground = true;
            _rx.Name = "rx-" + tag;
            _rx.Start();
        }

        public long LastEventOrd { get { lock (_gate) { return _eventOrd; } } }

        // ---------------- 连接（CONNECT → VERIFY_CONNECT） ----------------
        public void Connect(int timeoutMs)
        {
            byte[] cmd = BuildCommand(Cmd.Connect, 0, 1, NextSeq(), new byte[0]);
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (_verified) return;
                SendPacket(cmd);
                // CONNECT 是可靠命令：服务端对同 challenge 的重传保留会话并重发 VERIFY_CONNECT
                DateTime tick = DateTime.UtcNow.AddMilliseconds(120);
                while (DateTime.UtcNow < tick)
                {
                    if (_verified) return;
                    Thread.Sleep(5);
                }
            }
            throw new TimeoutException("[" + Tag + "] CONNECT 超时：未收到 VERIFY_CONNECT (peerId=" + _peerId +
                                       ", challenge=0x" + _challenge.ToString("X8") + ")");
        }

        public void Connect() { Connect(5000); }

        // ---------------- 收包线程 ----------------
        void RxLoop()
        {
            while (_running)
            {
                byte[] buf;
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    buf = _udp.Receive(ref from);
                }
                catch (SocketException se)
                {
                    if (se.SocketErrorCode == SocketError.TimedOut) continue;
                    if (!_running) return;
                    Thread.Sleep(10);
                    continue;
                }
                catch (ObjectDisposedException) { return; }
                catch (Exception)
                {
                    if (!_running) return;
                    Thread.Sleep(10);
                    continue;
                }

                if (buf == null || buf.Length < 12) continue;
                try { HandlePacket(buf); }
                catch (Exception e)
                {
                    if (_verbose) Console.WriteLine("[" + Tag + "] 解析包失败: " + e.Message);
                }
            }
        }

        void HandlePacket(byte[] b)
        {
            int pos = 0;
            short peerId = ReadI16(b, ref pos);
            byte flags = b[pos++];
            byte cmdCount = b[pos++];
            int sentTime = ReadI32(b, ref pos);
            int challenge = ReadI32(b, ref pos);
            if (flags == 0xCC) pos += 4;                 // 本工程不发 CRC，容错跳过

            for (int i = 0; i < cmdCount; i++)
            {
                if (pos + 12 > b.Length) return;
                byte cmdType = b[pos++];
                byte channel = b[pos++];
                byte cmdFlags = b[pos++];
                pos++;                                   // reserved
                int size = ReadI32(b, ref pos);
                int seq = ReadI32(b, ref pos);
                int headLen = 12;

                int fragStart = 0, fragCount = 0, fragNum = 0, fragTotal = 0, fragOff = 0;
                if (cmdType == Cmd.SendUnreliable)
                {
                    pos += 4;                            // unreliableSeq
                    headLen = 16;
                }
                else if (cmdType == Cmd.SendFragment)
                {
                    if (pos + 20 > b.Length) return;
                    fragStart = ReadI32(b, ref pos);
                    fragCount = ReadI32(b, ref pos);
                    fragNum = ReadI32(b, ref pos);
                    fragTotal = ReadI32(b, ref pos);
                    fragOff = ReadI32(b, ref pos);
                    headLen = 32;
                }

                int len = size - headLen;
                if (len < 0 || pos + len > b.Length) return;
                byte[] payload = new byte[len];
                Buffer.BlockCopy(b, pos, payload, 0, len);
                pos += len;

                // 可靠命令（含分片）必须回 ACK，且 serverSentTime 要原样回传（客户端据此算 RTT）
                if ((cmdFlags & 1) != 0) SendAck(channel, seq, sentTime);

                if (cmdType == Cmd.VerifyConnect)
                {
                    _verified = true;
                    if (_verbose) Console.WriteLine("[" + Tag + "] <-> VERIFY_CONNECT peerId=" + peerId +
                                                    " challenge=0x" + challenge.ToString("X8"));
                    continue;
                }
                if (cmdType == Cmd.SendFragment)
                {
                    byte[] whole = OnFragment(channel, fragStart, fragCount, fragNum, fragTotal, fragOff, payload);
                    if (whole != null) OnPayload(whole);
                    continue;
                }
                if (payload.Length >= 2 && payload[0] == 0xF3) OnPayload(payload);
            }
        }

        /// <summary>收片重组：按 (channel, startSeqNum) 归组，齐了返回整包。</summary>
        byte[] OnFragment(byte channel, int startSeq, int count, int num, int total, int offset, byte[] chunk)
        {
            int len = chunk != null ? chunk.Length : 0;
            if (count < 1 || num < 0 || num >= count || total <= 0 || offset < 0 || (long)offset + len > total)
            {
                if (_verbose) Console.WriteLine("[" + Tag + "] 非法分片 startSeq=" + startSeq + " count=" + count +
                                                " num=" + num + " total=" + total + " off=" + offset + " len=" + len);
                return null;
            }

            string key = channel + ":" + startSeq;
            FragAssembly asm;
            if (!_frags.TryGetValue(key, out asm) || asm == null || asm.Count != count ||
                asm.Buffer == null || asm.Buffer.Length != total)
            {
                asm = new FragAssembly();
                asm.Buffer = new byte[total];
                asm.Got = new bool[count];
                asm.Count = count;
                _frags[key] = asm;
            }

            if (len > 0) Buffer.BlockCopy(chunk, 0, asm.Buffer, offset, len);
            if (!asm.Got[num])
            {
                asm.Got[num] = true;
                asm.Have++;
                FragmentsReceived++;
            }

            if (asm.Have >= asm.Count)
            {
                _frags.Remove(key);
                if (_verbose) Console.WriteLine("[" + Tag + "] ≈ 分片重组完成 " + count + " 片 → " + total + "B");
                return asm.Buffer;
            }
            return null;
        }

        void OnPayload(byte[] payload)
        {
            if (payload == null || payload.Length < 2 || payload[0] != 0xF3) return;
            byte msgType = (byte)(payload[1] & 0x7F);
            byte[] body = new byte[payload.Length - 2];
            Buffer.BlockCopy(payload, 2, body, 0, body.Length);

            if (msgType == Msg.OperationResponse)
            {
                OperationResponse r;
                using (var sb = new StreamBuffer(body)) { r = _rxProto.DeserializeOperationResponse(sb); }
                if (r == null) return;
                if (_verbose) Console.WriteLine("[" + Tag + "] << OpResp " + r.OperationCode + " rc=" + r.ReturnCode + H.Desc(r.Parameters));
                lock (_gate) { _responses.Add(r); Monitor.PulseAll(_gate); }
                return;
            }

            if (msgType == Msg.Event)
            {
                EventData ev;
                using (var sb = new StreamBuffer(body)) { ev = _rxProto.DeserializeEventData(sb); }
                if (ev == null) return;
                var rec = new RecvEvent();
                rec.Data = ev;
                if (_verbose) Console.WriteLine("[" + Tag + "] << Event " + ev.Code + H.Desc(ev.Parameters));
                lock (_gate)
                {
                    rec.Ord = ++_eventOrd;
                    _events.Add(rec);
                    Monitor.PulseAll(_gate);
                }
            }
        }

        // ---------------- 发包 ----------------
        void SendAck(byte channel, int ackedSeq, int ackedSentTime)
        {
            byte[] cmd = new byte[20];
            int p = 0;
            cmd[p++] = Cmd.Ack;
            cmd[p++] = channel;
            cmd[p++] = 0;                    // flags：ACK 永不可靠
            cmd[p++] = 4;                    // reserved（与 Photon3Unity3D 的 NCommand ack 头一致）
            WriteI32(cmd, ref p, 20);        // size = 12B 头 + 8B ACK 负载
            WriteI32(cmd, ref p, 0);         // 自身 reliableSeq
            WriteI32(cmd, ref p, ackedSeq);  // 被确认命令的 seq
            WriteI32(cmd, ref p, ackedSentTime);
            SendPacket(cmd);
        }

        void SendPacket(byte[] cmd)
        {
            byte[] buf = new byte[12 + cmd.Length];
            int p = 0;
            buf[p++] = (byte)((_peerId >> 8) & 0xFF);
            buf[p++] = (byte)(_peerId & 0xFF);
            buf[p++] = 0;                          // flags：不发 CRC
            buf[p++] = 1;                          // cmdCount
            WriteI32(buf, ref p, Environment.TickCount);   // serverSentTime
            WriteI32(buf, ref p, _challenge);              // challenge
            Buffer.BlockCopy(cmd, 0, buf, p, cmd.Length);
            try { _udp.Send(buf, buf.Length, _server); }
            catch (Exception e)
            {
                if (_verbose) Console.WriteLine("[" + Tag + "] 发送失败: " + e.Message);
            }
        }

        /// <summary>发一整条消息；超过 MTU 自动切成 CMD_SEND_FRAGMENT(8)。</summary>
        void SendPayload(byte[] payload)
        {
            if (payload.Length <= MtuPayload)
            {
                SendPacket(BuildCommand(Cmd.SendReliable, 0, 1, NextSeq(), payload));
                return;
            }

            int count = (payload.Length + MtuPayload - 1) / MtuPayload;
            int startSeq = NextSeq();        // 首片 seq 作为 startSeqNum（服务端按 (ep, channel, startSeq) 归组）
            for (int i = 0; i < count; i++)
            {
                int off = i * MtuPayload;
                int len = Math.Min(MtuPayload, payload.Length - off);
                byte[] cmd = new byte[32 + len];
                int p = 0;
                cmd[p++] = Cmd.SendFragment;
                cmd[p++] = 0;                            // channelId
                cmd[p++] = 1;                            // flags: reliable
                cmd[p++] = 0;                            // reserved
                WriteI32(cmd, ref p, 32 + len);          // cmdLen(size) = 32B 分片头 + 负载
                WriteI32(cmd, ref p, i == 0 ? startSeq : NextSeq());   // seqNum（本片自身可靠序号）
                WriteI32(cmd, ref p, startSeq);          // startSeqNum
                WriteI32(cmd, ref p, count);             // fragCount
                WriteI32(cmd, ref p, i);                 // fragNum
                WriteI32(cmd, ref p, payload.Length);    // totalLen
                WriteI32(cmd, ref p, off);               // fragOffset
                Buffer.BlockCopy(payload, off, cmd, 32, len);
                SendPacket(cmd);
                FragmentsSent++;
                Thread.Sleep(2);                         // 让服务端逐片进入重组表
            }
        }

        // ---------------- 操作 / 事件 ----------------
        public void SendOperation(byte opCode, Dictionary<byte, object> prm)
        {
            byte[] body;
            lock (TxGate)
            {
                using (var sb = new StreamBuffer())
                {
                    TxProto.SerializeOperationRequest(sb, opCode, prm ?? new Dictionary<byte, object>(), false);
                    body = sb.ToArray();
                }
            }
            byte[] payload = new byte[2 + body.Length];
            payload[0] = 0xF3;
            payload[1] = Msg.Operation;
            Buffer.BlockCopy(body, 0, payload, 2, body.Length);
            SendPayload(payload);
        }

        public OperationResponse Request(byte opCode, Dictionary<byte, object> prm, int timeoutMs)
        {
            SendOperation(opCode, prm);
            OperationResponse r = WaitResponse(opCode, timeoutMs);
            if (r == null) throw new TimeoutException("[" + Tag + "] op=" + opCode + "（" + H.OpName(opCode) + "）超时未响应");
            return r;
        }

        public OperationResponse Request(byte opCode, Dictionary<byte, object> prm) { return Request(opCode, prm, 5000); }

        public OperationResponse WaitResponse(byte opCode, int timeoutMs)
        {
            OperationResponse found = null;
            WaitLocked(delegate
            {
                for (int i = 0; i < _responses.Count; i++)
                {
                    if (_responses[i].OperationCode != opCode) continue;
                    found = _responses[i];
                    _responses.RemoveAt(i);
                    return true;
                }
                return false;
            }, timeoutMs);
            return found;
        }

        public RecvEvent WaitEvent(byte code, int timeoutMs) { return WaitEventWhere(code, -1, timeoutMs); }

        /// <summary>等待 code 事件；minOrd &gt;= 0 时只接受「到达序号 &gt; minOrd」的事件（用于验证重放顺序）。</summary>
        public RecvEvent WaitEventWhere(byte code, long minOrd, int timeoutMs)
        {
            RecvEvent found = null;
            WaitLocked(delegate
            {
                for (int i = 0; i < _events.Count; i++)
                {
                    RecvEvent e = _events[i];
                    if (e.Code != code) continue;
                    if (minOrd >= 0 && e.Ord <= minOrd) continue;
                    found = e;
                    _events.RemoveAt(i);
                    return true;
                }
                return false;
            }, timeoutMs);
            return found;
        }

        bool WaitLocked(Func<bool> cond, int timeoutMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (_gate)
            {
                while (!cond())
                {
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) return false;
                    Monitor.Wait(_gate, left);
                }
                return true;
            }
        }

        // ---------------- 高层操作封装 ----------------
        public OperationResponse Authenticate(string userId)
        {
            var prm = new Dictionary<byte, object>();
            prm[Pk.UserId] = userId;             // 225：MasterServer 阶段；命中房间授权时即升级为 GameServer 阶段
            return Request(Op.Authenticate, prm);
        }

        public OperationResponse CreateGame(string roomName) { return RoomOperation(Op.CreateGame, roomName); }

        public OperationResponse JoinGame(string roomName) { return RoomOperation(Op.JoinGame, roomName); }

        OperationResponse RoomOperation(byte opCode, string roomName)
        {
            var prm = new Dictionary<byte, object>();
            prm[Pk.RoomName] = roomName;                      // 255
            prm[Pk.GameProperties] = new PhotonHashtable();   // 248
            prm[Pk.PlayerProperties] = new PhotonHashtable(); // 249
            prm[Pk.Broadcast] = true;                         // 250
            return Request(opCode, prm);
        }

        public OperationResponse SetProperties(PhotonHashtable props, bool broadcast)
        {
            var prm = new Dictionary<byte, object>();
            prm[Pk.Properties] = props;      // 251
            prm[Pk.ActorNr] = 0;             // 254 = 0 → 房间属性（不是某个玩家的属性）
            prm[Pk.Broadcast] = broadcast;   // 250
            return Request(Op.SetProperties, prm);
        }

        /// <summary>RaiseEvent 没有 OperationResponse，发出去即返回。</summary>
        public void RaiseEvent(byte evCode, object data, byte cache, byte receiverGroup)
        {
            var prm = new Dictionary<byte, object>();
            prm[Pk.EventCode] = evCode;                   // 244
            if (data != null) prm[Pk.EventData] = data;   // 245
            prm[Pk.Cache] = cache;                        // 247
            prm[Pk.ReceiverGroup] = receiverGroup;        // 246
            SendOperation(Op.RaiseEvent, prm);
        }

        public OperationResponse GetGameList()
        {
            return Request(Op.GetGameList, new Dictionary<byte, object>());
        }

        // ---------------- 字节序工具 ----------------
        int NextSeq() { return Interlocked.Increment(ref _seq); }

        static byte[] BuildCommand(byte cmdType, byte channel, byte cmdFlags, int seq, byte[] payload)
        {
            int headLen = 12;
            if (cmdType == Cmd.SendUnreliable) headLen = 16;
            if (cmdType == Cmd.SendFragment) headLen = 32;
            byte[] cmd = new byte[headLen + payload.Length];
            int p = 0;
            cmd[p++] = cmdType;
            cmd[p++] = channel;
            cmd[p++] = cmdFlags;
            cmd[p++] = 0;
            WriteI32(cmd, ref p, headLen + payload.Length);   // size = 头 + 负载
            WriteI32(cmd, ref p, seq);
            p = headLen;
            Buffer.BlockCopy(payload, 0, cmd, p, payload.Length);
            return cmd;
        }

        static short ReadI16(byte[] b, ref int p)
        {
            short v = (short)((b[p] << 8) | b[p + 1]);
            p += 2;
            return v;
        }

        static int ReadI32(byte[] b, ref int p)
        {
            int v = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];
            p += 4;
            return v;
        }

        static void WriteI32(byte[] b, ref int p, int v)
        {
            b[p++] = (byte)((v >> 24) & 0xFF);
            b[p++] = (byte)((v >> 16) & 0xFF);
            b[p++] = (byte)((v >> 8) & 0xFF);
            b[p++] = (byte)(v & 0xFF);
        }

        public void Dispose()
        {
            try
            {
                if (_verified) SendPacket(BuildCommand(Cmd.Disconnect, 0, 1, NextSeq(), new byte[0]));
                Thread.Sleep(20);
            }
            catch (Exception) { }

            _running = false;
            try { _udp.Close(); } catch (Exception) { }
            try { if (_rx != null && _rx.IsAlive) _rx.Join(500); } catch (Exception) { }
        }
    }

    // ===================== 断言收集 =====================
    sealed class Checks
    {
        readonly List<string> _fails = new List<string>();
        readonly List<string> _info = new List<string>();

        public void That(bool cond, string desc) { if (!cond) _fails.Add(desc); }
        public void Info(string s) { _info.Add(s); }
        public bool Ok { get { return _fails.Count == 0; } }

        public string Detail()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _info.Count; i++)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(_info[i]);
            }
            for (int i = 0; i < _fails.Count; i++)
            {
                if (sb.Length > 0) sb.Append("  |  ");
                if (i == 0) sb.Append("失败: ");
                else sb.Append(" / ");
                sb.Append(_fails[i]);
            }
            return sb.ToString();
        }
    }

    // ===================== 通用小工具 =====================
    static class H
    {
        /// <summary>按 key 取值，兼容 byte/int 键混用（协议里 Hashtable 的键可能是 byte 也可能被当成 int）。</summary>
        public static bool TryGet(IDictionary d, object key, out object v)
        {
            v = null;
            if (d == null) return false;
            if (d.Contains(key)) { v = d[key]; return true; }

            int want;
            bool numeric = TryInt(key, out want);
            foreach (DictionaryEntry e in d)
            {
                int k;
                if (numeric && TryInt(e.Key, out k) && k == want) { v = e.Value; return true; }
                if (Equals(e.Key, key)) { v = e.Value; return true; }
            }
            return false;
        }

        public static bool TryInt(object o, out int v)
        {
            v = 0;
            if (o is byte) { v = (byte)o; return true; }
            if (o is short) { v = (short)o; return true; }
            if (o is int) { v = (int)o; return true; }
            if (o is long) { v = (int)(long)o; return true; }
            return false;
        }

        public static bool Has(Dictionary<byte, object> prm, byte key)
        {
            return prm != null && prm.ContainsKey(key);
        }

        public static string Str(Dictionary<byte, object> prm, byte key)
        {
            object v;
            if (prm != null && prm.TryGetValue(key, out v)) return v as string;
            return null;
        }

        public static int Int(Dictionary<byte, object> prm, byte key, int def)
        {
            object v;
            if (prm == null || !prm.TryGetValue(key, out v) || v == null) return def;
            try { return Convert.ToInt32(v); }
            catch (Exception) { return def; }
        }

        public static int[] IntArray(Dictionary<byte, object> prm, byte key)
        {
            object v;
            if (prm != null && prm.TryGetValue(key, out v)) return v as int[];
            return null;
        }

        /// <summary>从 248(房间属性表) 里取 MasterClientId（键 248）；也兼容直接把 248 给成整数的实现。</summary>
        public static int MasterClientId(Dictionary<byte, object> prm)
        {
            object v;
            if (prm == null || !prm.TryGetValue(Pk.GameProperties, out v) || v == null) return -1;

            int direct;
            if (v is int) return (int)v;
            if (v is byte || v is short || v is long) { TryInt(v, out direct); return direct; }

            object id;
            if (TryGet(v as IDictionary, Pk.MasterClientId, out id) && id != null)
            {
                try { return Convert.ToInt32(id); }
                catch (Exception) { return -1; }
            }
            return -1;
        }

        public static string Join(int[] a)
        {
            if (a == null) return "<null>";
            var sb = new StringBuilder();
            for (int i = 0; i < a.Length; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append(a[i]);
            }
            return sb.ToString();
        }

        public static string Desc(Dictionary<byte, object> prm)
        {
            if (prm == null || prm.Count == 0) return "";
            var sb = new StringBuilder(" {");
            bool first = true;
            foreach (var kv in prm)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(kv.Key).Append('=').Append(Short(kv.Value));
            }
            sb.Append('}');
            return sb.ToString();
        }

        static string Short(object v)
        {
            if (v == null) return "<null>";
            string s;
            var str = v as string;
            if (str != null) s = "\"" + (str.Length > 40 ? str.Substring(0, 40) + "…" : str) + "\"";
            else if (v is int[]) s = "int[" + ((int[])v).Length + "]";
            else if (v is IDictionary) s = "table(" + ((IDictionary)v).Count + ")";
            else s = v.ToString();
            if (s.Length > 60) s = s.Substring(0, 60) + "…";
            return s;
        }

        public static string OpName(byte op)
        {
            switch (op)
            {
                case Op.Authenticate: return "Authenticate";
                case Op.JoinLobby: return "JoinLobby";
                case Op.CreateGame: return "CreateGame";
                case Op.JoinGame: return "JoinGame";
                case Op.GetGameList: return "GetGameList";
                case Op.SetProperties: return "SetProperties";
                case Op.RaiseEvent: return "RaiseEvent";
                default: return "op" + op;
            }
        }

        /// <summary>生成恰好 bytes 个 ASCII 字节的 JSON 串（UTF8 长度 = bytes）。</summary>
        public static string MakeJson(int bytes)
        {
            const string head = "{\"blob\":\"";
            const string tail = "\"}";
            int pad = bytes - head.Length - tail.Length;
            if (pad < 1) pad = 1;
            var sb = new StringBuilder(bytes + 8);
            sb.Append(head);
            sb.Append('x', pad);
            sb.Append(tail);
            return sb.ToString();
        }
    }

    // ===================== 4 个测试 =====================
    sealed class Suite : IDisposable
    {
        const string Room = "Room1";

        readonly int _port;
        readonly bool _verbose;

        TestClient aMaster, aGame, bMaster, bGame, cMaster, cGame, aFresh;
        int _passed;

        public Suite(int port, bool verbose)
        {
            _port = port;
            _verbose = verbose;
        }

        public int Passed { get { return _passed; } }

        TestClient New(string tag) { return new TestClient(tag, _port, _verbose); }

        public void Run()
        {
            if (Test1()) _passed++;
            if (Test2()) _passed++;
            if (Test3()) _passed++;
            if (Test4()) _passed++;
        }

        static bool Report(string name, Checks ck)
        {
            Console.WriteLine((ck.Ok ? "[PASS] " : "[FAIL] ") + name);
            string d = ck.Detail();
            if (d.Length > 0) Console.WriteLine("       " + d);
            return ck.Ok;
        }

        // ---------------- 测试 1 ----------------
        bool Test1()
        {
            const string name = "1. Per-Room ActorNr & MasterClientId Isolation";
            var ck = new Checks();
            try
            {
                // B 先进来认证：旧「全局 actorNr 计数器」下 B 会先拿到 actorNr=1
                bMaster = New("B-master");
                bMaster.Connect();
                OperationResponse bAuthM = bMaster.Authenticate("clientB");
                ck.That(bAuthM.ReturnCode == 0, "B 在 MasterServer 认证 ReturnCode=" + bAuthM.ReturnCode);
                ck.That(!H.Has(bAuthM.Parameters, Pk.ActorNr), "B 的 MasterServer 认证不该带 254(actorNr)");

                // A 后进：MasterServer 认证 → 建房 → 拿 230(GameServer 地址)
                aMaster = New("A-master");
                aMaster.Connect();
                aMaster.Authenticate("clientA");
                OperationResponse aCreateM = aMaster.CreateGame(Room);
                string gsAddr = H.Str(aCreateM.Parameters, Pk.Address);
                ck.That(!string.IsNullOrEmpty(gsAddr), "MasterServer 阶段 CreateGame 未回 230(GameServer 地址)");
                // ★ 契约（两条不矛盾，各管一个阶段）：
                //   MasterServer 阶段的 CreateGame 只回 230(下一跳地址) + 255(房间名)，**不带** 254(actorNr)；
                //   254 == 1 / 248 == 1 是 GameServer 阶段真正入房后才成立的（见下面的 aCreateG 段）。
                ck.That(!H.Has(aCreateM.Parameters, Pk.ActorNr),
                        "MasterServer 阶段 CreateGame 不该带 254(actorNr)=" +
                        H.Int(aCreateM.Parameters, Pk.ActorNr, -1) + "，号位是 GameServer 阶段才分配的");

                // A 换新 UDP socket 连 GameServer：命中跨 socket 授权 → actorNr 必须是 1（分房独立计数器）
                aGame = New("A-game");
                aGame.Connect();
                OperationResponse aAuthG = aGame.Authenticate("clientA");
                int aActor = H.Int(aAuthG.Parameters, Pk.ActorNr, -1);
                ck.That(aActor == 1, "A 在 GameServer 的 actorNr=" + aActor + "，期望 1");

                // A 在 GameServer 阶段真正入房
                OperationResponse aCreateG = aGame.CreateGame(Room);
                ck.That(aCreateG.ReturnCode == 0, "A 的 GameServer CreateGame ReturnCode=" + aCreateG.ReturnCode);
                int aActor2 = H.Int(aCreateG.Parameters, Pk.ActorNr, -1);
                ck.That(aActor2 == 1, "A 入房后 actorNr=" + aActor2 + "，期望 1");
                int mcA = H.MasterClientId(aCreateG.Parameters);
                ck.That(mcA == 1, "A 入房后 248 里的 MasterClientId=" + mcA + "，期望 1");

                RecvEvent aJoinEv = aGame.WaitEvent(Ev.Join, 3000);
                ck.That(aJoinEv != null, "A 没收到自己的 EvJoin(255)");
                if (aJoinEv != null)
                    ck.That(H.Int(aJoinEv.Parameters, Pk.ActorNr, -1) == 1, "A 的 EvJoin 里 254(actorNr) 不是 1");

                // B 入房：actorNr=2，ActorList=[1,2]，房主仍是 A
                OperationResponse bJoinM = bMaster.JoinGame(Room);
                ck.That(!string.IsNullOrEmpty(H.Str(bJoinM.Parameters, Pk.Address)), "B 的 MasterServer JoinGame 未回 230");
                ck.Info("B 是本次会话第一个认证的客户端（MasterServer 阶段）");

                bGame = New("B-game");
                bGame.Connect();
                OperationResponse bAuthG = bGame.Authenticate("clientB");
                int bActor = H.Int(bAuthG.Parameters, Pk.ActorNr, -1);
                ck.That(bActor == 2, "B 在 GameServer 的 actorNr=" + bActor + "，期望 2");

                OperationResponse bJoinG = bGame.JoinGame(Room);
                ck.That(bJoinG.ReturnCode == 0, "B 入房 ReturnCode=" + bJoinG.ReturnCode);
                int bActor2 = H.Int(bJoinG.Parameters, Pk.ActorNr, -1);
                ck.That(bActor2 == 2, "B 入房后 actorNr=" + bActor2 + "，期望 2");

                int[] actorsB = H.IntArray(bJoinG.Parameters, Pk.ActorList);
                ck.That(actorsB != null && actorsB.Length == 2 &&
                        Array.IndexOf(actorsB, 1) >= 0 && Array.IndexOf(actorsB, 2) >= 0,
                        "B 的 252(ActorList)=[" + H.Join(actorsB) + "]，期望含 [1,2]");
                int mcB = H.MasterClientId(bJoinG.Parameters);
                ck.That(mcB == 1, "B 看到的 MasterClientId=" + mcB + "，期望 1（A 保持房主）");

                RecvEvent bJoinEv = bGame.WaitEvent(Ev.Join, 3000);
                ck.That(bJoinEv != null, "B 没收到自己的 EvJoin(255)");

                RecvEvent aSeesB = aGame.WaitEvent(Ev.Join, 3000);
                ck.That(aSeesB != null, "A 没收到 B 入房的 EvJoin(255) 广播");
                if (aSeesB != null)
                {
                    int[] actorsA = H.IntArray(aSeesB.Parameters, Pk.ActorList);
                    ck.That(actorsA != null && Array.IndexOf(actorsA, 1) >= 0 && Array.IndexOf(actorsA, 2) >= 0,
                            "A 侧 EvJoin 的 252(ActorList)=[" + H.Join(actorsA) + "]，期望含 [1,2]");
                    if (H.Has(aSeesB.Parameters, Pk.GameProperties))
                    {
                        int mcA2 = H.MasterClientId(aSeesB.Parameters);
                        ck.That(mcA2 == 1, "A 侧 EvJoin 里 MasterClientId=" + mcA2 + "，期望 1");
                    }
                }

                ck.Info("actorNr: A=" + aActor + "/" + aActor2 + " B=" + bActor + "/" + bActor2);
                ck.Info("MasterClientId: A 入房=" + mcA + " B 入房=" + mcB);
                ck.Info("230=" + gsAddr);
            }
            catch (Exception e) { ck.That(false, "异常: " + e.GetType().Name + ": " + e.Message); }
            return Report(name, ck);
        }

        // ---------------- 测试 2 ----------------
        bool Test2()
        {
            const string name = "2. ENet Fragment Reassembly & Fragmented Broadcast (>2500B)";
            var ck = new Checks();
            try
            {
                if (aGame == null || bGame == null)
                {
                    ck.That(false, "前置测试 1 未建立 A/B 的 GameServer 连接");
                    return Report(name, ck);
                }

                string big = H.MakeJson(2500);
                ck.That(Encoding.UTF8.GetByteCount(big) == 2500, "构造的 JSON 串不是 2500 字节");

                var props = new PhotonHashtable();
                props["19"] = big;

                int sentBefore = aGame.FragmentsSent;
                OperationResponse resp = aGame.SetProperties(props, true);
                int fragsSent = aGame.FragmentsSent - sentBefore;

                ck.That(resp.ReturnCode == 0, "SetProperties ReturnCode=" + resp.ReturnCode + "，期望 0");
                ck.That(fragsSent > 1, "2500B 负载只发了 " + fragsSent + " 个 CMD_SEND_FRAGMENT(8)，期望 >1（MTU 1100B）");

                RecvEvent ev = bGame.WaitEvent(Ev.PropertiesChanged, 6000);
                ck.That(ev != null, "B 没收到 EvPropertiesChanged(253)");

                string back = null;
                if (ev != null && ev.Parameters != null)
                {
                    object tbl;
                    if (ev.Parameters.TryGetValue(Pk.Properties, out tbl))
                    {
                        object v;
                        if (H.TryGet(tbl as IDictionary, "19", out v)) back = v as string;
                    }
                }

                ck.That(back != null, "B 收到的 251 里没有键 \"19\"");
                ck.That(back != null && back.Length == 2500, "回传键 \"19\" 长度=" + (back == null ? -1 : back.Length) + "，期望 2500");
                ck.That(back == big, "回传键 \"19\" 内容与原串不一致（重组错位）");
                ck.That(bGame.FragmentsReceived > 0,
                        "B 收到的 253 事件没走 CMD_SEND_FRAGMENT(8) 分片（收到分片数=" + bGame.FragmentsReceived + "）");

                ck.Info("A 发出分片=" + fragsSent + "，B 收到分片=" + bGame.FragmentsReceived);
                ck.Info("回传长度=" + (back == null ? -1 : back.Length) + "B");
            }
            catch (Exception e) { ck.That(false, "异常: " + e.GetType().Name + ": " + e.Message); }
            return Report(name, ck);
        }

        // ---------------- 测试 3 ----------------
        bool Test3()
        {
            const string name = "3. Photon Event Caching (Cache=4) & Replay on Late Join";
            var ck = new Checks();
            try
            {
                if (aGame == null)
                {
                    ck.That(false, "前置测试 1 未建立 A 的 GameServer 连接");
                    return Report(name, ck);
                }

                var data = new PhotonHashtable();
                data[(byte)0] = "PlayerPrefab";
                data[(byte)7] = 1001;

                // 202 = Instantiate；cache=4 = AddToRoomCache：后进房的人由服务端重放
                aGame.RaiseEvent(202, data, 4, 1 /* All */);
                Thread.Sleep(400);

                cMaster = New("C-master");
                cMaster.Connect();
                cMaster.Authenticate("clientC");
                OperationResponse cJoinM = cMaster.JoinGame(Room);
                ck.That(!string.IsNullOrEmpty(H.Str(cJoinM.Parameters, Pk.Address)), "C 的 MasterServer JoinGame 未回 230");

                cGame = New("C-game");
                cGame.Connect();
                OperationResponse cAuthG = cGame.Authenticate("clientC");
                int cActor = H.Int(cAuthG.Parameters, Pk.ActorNr, -1);
                ck.That(cActor == 3, "C 在 GameServer 的 actorNr=" + cActor + "，期望 3");

                OperationResponse cJoinG = cGame.JoinGame(Room);
                ck.That(cJoinG.ReturnCode == 0, "C 入房 ReturnCode=" + cJoinG.ReturnCode);
                int cActor2 = H.Int(cJoinG.Parameters, Pk.ActorNr, -1);
                ck.That(cActor2 == 3, "C 入房后 actorNr=" + cActor2 + "，期望 3");

                RecvEvent joinEv = cGame.WaitEvent(Ev.Join, 4000);
                ck.That(joinEv != null, "C 没收到 EvJoin(255)");
                ck.That(joinEv != null && H.Int(joinEv.Parameters, Pk.ActorNr, -1) == 3, "C 的 EvJoin 里 254(actorNr) 不是 3");

                long ordAfterJoin = joinEv != null ? joinEv.Ord : -1;
                RecvEvent cached = cGame.WaitEventWhere(202, ordAfterJoin, 4000);
                ck.That(cached != null, "C 在 EvJoin 之后没收到重放的 evCode=202 缓存事件");

                string prefab = null;
                int instId = -1;
                if (cached != null && cached.Parameters != null)
                {
                    object tbl;
                    if (cached.Parameters.TryGetValue(Pk.EventData, out tbl))
                    {
                        var d = tbl as IDictionary;
                        object v0, v7;
                        if (H.TryGet(d, (byte)0, out v0)) prefab = v0 as string;
                        if (H.TryGet(d, (byte)7, out v7) && v7 != null)
                        {
                            try { instId = Convert.ToInt32(v7); }
                            catch (Exception) { instId = -1; }
                        }
                    }
                }

                ck.That(prefab == "PlayerPrefab", "缓存事件 245[(byte)0]=" + (prefab ?? "<null>") + "，期望 \"PlayerPrefab\"");
                ck.That(instId == 1001, "缓存事件 245[(byte)7]=" + instId + "，期望 1001");

                ck.Info("C actorNr=" + cActor + "/" + cActor2 + "，EvJoin ord=" + ordAfterJoin +
                        "，缓存 202 ord=" + (cached != null ? cached.Ord : -1));
            }
            catch (Exception e) { ck.That(false, "异常: " + e.GetType().Name + ": " + e.Message); }
            return Report(name, ck);
        }

        // ---------------- 测试 4 ----------------
        bool Test4()
        {
            const string name = "4. _roomGrants Consumption";
            var ck = new Checks();
            try
            {
                // A 已经在自己的 GameServer socket 上消费过授权；再开一条全新 socket 用同一个 UserId 认证，
                // 必须回到 MasterServer 阶段（拿得到 230），而不是被残留授权直接认成 GameServer 阶段。
                aFresh = New("A-fresh-master");
                aFresh.Connect();
                OperationResponse auth = aFresh.Authenticate("clientA");
                ck.That(auth.ReturnCode == 0, "重开 socket 的 Authenticate ReturnCode=" + auth.ReturnCode);
                ck.That(!H.Has(auth.Parameters, Pk.ActorNr),
                        "重开 socket 的 Authenticate 带了 254(actorNr)=" + H.Int(auth.Parameters, Pk.ActorNr, -1) +
                        "，说明授权未消费、被误判成 GameServer 阶段");

                OperationResponse create = aFresh.CreateGame(Room);
                string addr = H.Str(create.Parameters, Pk.Address);
                ck.That(!string.IsNullOrEmpty(addr),
                        "重开 socket 的 CreateGame 没回 230(GameServer 地址)，说明没按 MasterServer 阶段处理");
                ck.That(!H.Has(create.Parameters, Pk.GameProperties),
                        "重开 socket 的 CreateGame 回了 248(gameProps)，说明直接进了 GameServer 阶段");

                OperationResponse gl = aFresh.GetGameList();
                ck.That(gl.ReturnCode == 0, "GetGameList ReturnCode=" + gl.ReturnCode);
                ck.That(H.Has(gl.Parameters, Pk.GameList), "GetGameList 未回 222(GameList)");

                ck.Info("重开 socket: 230=" + (addr ?? "<null>") + "，带 248=" + H.Has(create.Parameters, Pk.GameProperties));
            }
            catch (Exception e) { ck.That(false, "异常: " + e.GetType().Name + ": " + e.Message); }
            return Report(name, ck);
        }

        public void Dispose()
        {
            TestClient[] all = { aFresh, cGame, cMaster, bGame, bMaster, aGame, aMaster };
            for (int i = 0; i < all.Length; i++)
            {
                try { if (all[i] != null) all[i].Dispose(); }
                catch (Exception) { }
            }
        }
    }

    // ===================== 入口 =====================
    static class Program
    {
        static int Main(string[] args)
        {
            bool verbose = Environment.GetEnvironmentVariable("MULTICLIENT_VERBOSE") == "1";
            int port = ChoosePort(15066);
            var log = new ConsoleLog(verbose);

            Console.WriteLine("== MultiClientTest (Track 3) — 多客户端协议测试套件 ==");
            if (!PhotonLiteServer.Start(port, log, verbose))
            {
                Console.WriteLine("[FATAL] 内嵌 PhotonLiteServer 启动失败（udp/" + port + "）");
                return 1;
            }
            Console.WriteLine("内嵌 PhotonLiteServer 已启动：udp/" + port + "，verbose=" + verbose);
            Console.WriteLine("（设 MULTICLIENT_VERBOSE=1 可打印逐包日志）");
            Console.WriteLine();

            int passed = 0;
            try
            {
                Thread.Sleep(150);
                using (var suite = new Suite(port, verbose))
                {
                    suite.Run();
                    passed = suite.Passed;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("[FATAL] 测试套件异常: " + e);
            }
            finally
            {
                try { PhotonLiteServer.Stop(); } catch (Exception) { }
            }

            Console.WriteLine();
            Console.WriteLine("结果：" + passed + "/4 通过 → " + (passed == 4 ? "SUCCESS" : "FAILURE"));
            return passed == 4 ? 0 : 1;
        }

        /// <summary>从 first 开始找一个能绑上的本地 UDP 端口（服务端随后 bind 同一端口）。</summary>
        static int ChoosePort(int first)
        {
            for (int p = first; p < first + 20; p++)
            {
                try
                {
                    var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, p));
                    probe.Close();
                    return p;
                }
                catch (SocketException) { }
            }
            return first;
        }
    }
}
