using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using ExitGames.Client.Photon;

namespace PhotonOpTest
{
    /// <summary>
    /// 阶段二验证：走完 CONNECT → VERIFY → Init → InitResponse → Authenticate → OperationResponse。
    /// 包层手写（格式已由真实 PhotonPeer 流量验证），消息体用真实的协议类 Protocol16。
    /// </summary>
    internal static class Program
    {
        const byte CmdAck = 1, CmdConnect = 2, CmdVerify = 3, CmdSendReliable = 6;
        const byte MsgInit = 0, MsgInitResponse = 1, MsgOperation = 2, MsgOperationResponse = 3;

        static Socket _sock;
        static IPEndPoint _server;
        static short _peerId = -1;
        static int _challenge;
        static int _seqOut = 0;
        static bool _gotVerify;
        static readonly Protocol16 Proto = new Protocol16();

        // 真实客户端发过的 Init 请求体（appId=TheEscapists2）
        static readonly byte[] InitBody =
        {
            0x01, 0x06, 0x1F, 0x41, 0x01, 0x09, 0x00,
            0x54,0x68,0x65,0x45,0x73,0x63,0x61,0x70,0x69,0x73,0x74,0x73,0x32,
            0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00,0x00
        };

        static int Main(string[] args)
        {
            string addr = "127.0.0.1:5055";
            int raiseCode = -1, waitCode = -1;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--raise" && i + 1 < args.Length) raiseCode = int.Parse(args[++i]);
                else if (args[i] == "--wait" && i + 1 < args.Length) waitCode = int.Parse(args[++i]);
                else if (!args[i].StartsWith("--")) addr = args[i];
            }
            string[] hp = addr.Split(':');
            _server = new IPEndPoint(IPAddress.Parse(hp[0]), int.Parse(hp[1]));
            var rnd = new Random();
            _challenge = rnd.Next(int.MinValue, int.MaxValue);

            _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            _sock.Bind(new IPEndPoint(IPAddress.Any, 0));
            _sock.ReceiveTimeout = 1200;

            Console.WriteLine("== PhotonOpTest -> " + _server + " challenge=" + _challenge + " ==");

            SendConnect();
            if (!WaitVerify()) { Fail("VERIFY_CONNECT 未收到"); return 1; }
            SendInit();
            if (!WaitFor(MsgInitResponse, null, "InitResponse")) { Fail("Init 握手未完成"); return 1; }

            // Authenticate
            var prm = new Dictionary<byte, object>();
            prm[255] = "TestInmate";       // PlayerName
            prm[230] = "TheEscapists2";    // AppId
            byte[] authBody = SerializeOperationRequest(230, prm);
            SendMessage(MsgOperation, authBody);

            OperationResponse resp = ReadOperationResponse(3000);
            if (resp == null) { Fail("没有收到 Authenticate 响应"); return 1; }

            Console.WriteLine();
            Console.WriteLine("Authenticate 响应: opCode=" + resp.OperationCode + " returnCode=" + resp.ReturnCode +
                              " debug=" + (resp.DebugMessage ?? "-"));
            Console.WriteLine("  参数: " + Dump(resp.Parameters));
            bool ok = resp.OperationCode == 230 && resp.ReturnCode == 0;
            Console.WriteLine(ok ? "  [OK] Authenticate" : "  [FAIL] Authenticate");

            // JoinLobby
            SendOperation(229, new Dictionary<byte, object>());
            OperationResponse lobby = ReadOperationResponse(2500);
            bool okLobby = lobby != null && lobby.OperationCode == 229 && lobby.ReturnCode == 0;
            Console.WriteLine(okLobby ? "  [OK] JoinLobby" : "  [FAIL] JoinLobby  " + Describe(lobby));

            // CreateRoom
            var room = new Dictionary<byte, object>();
            room[255] = "LANRoom";
            room[253] = 4;
            room[250] = new string[0];
            SendOperation(227, room);
            OperationResponse create = ReadOperationResponse(2500);
            bool okCreate = create != null && create.OperationCode == 227 && create.ReturnCode == 0;
            Console.WriteLine(okCreate ? "  [OK] CreateRoom" : "  [FAIL] CreateRoom  " + Describe(create));
            if (create != null) Console.WriteLine("       参数: " + Dump(create.Parameters));

            Console.WriteLine();
            if (!ok || !okLobby || !okCreate) { Console.WriteLine("结果 = PARTIAL/FAILED"); return 1; }

            if (raiseCode >= 0)
            {
                var ev = new Dictionary<byte, object>();
                ev[244] = (byte)raiseCode;
                ev[245] = "hello-from-" + _peerId;
                SendOperation(253, ev);
                Console.WriteLine("  [OK] RaiseEvent code=" + raiseCode + " 已发出");
                Console.WriteLine("结果 = RAISE OK");
                return 0;
            }

            if (waitCode >= 0)
            {
                bool got = WaitEvent((byte)waitCode, 8000);
                Console.WriteLine(got ? "结果 = EVENT RECEIVED" : "结果 = EVENT TIMEOUT");
                return got ? 0 : 1;
            }

            Console.WriteLine("结果 = STAGE2 OK (Auth + Lobby + CreateRoom)");
            return 0;
        }

        static void Fail(string m) { Console.WriteLine("结果 = " + m + "  (FAILED)"); }

        // ---------------- 包组装 ----------------
        static void SendConnect()
        {
            // 真实客户端 CONNECT 负载（16 项配置，服务端不解析内容）
            byte[] cfg =
            {
                0x00,0x00,0x04,0xB0, 0x00,0x00,0x80,0x00, 0x00,0x00,0x00,0x02,
                0x00,0x00,0x00,0x00, 0x00,0x00,0x00,0x00, 0x00,0x00,0x13,0x88,
                0x00,0x00,0x00,0x02, 0x00,0x00,0x00,0x02
            };
            byte[] cmd = BuildCommand(CmdConnect, 0xFF, 1, 1, cfg);
            SendPacket(-1, cmd);
            Console.WriteLine("  -> CONNECT");
        }

        static void SendInit()
        {
            SendMessage(MsgInit, InitBody);
            Console.WriteLine("  -> Init");
        }

        static void SendMessage(byte msgType, byte[] body)
        {
            byte[] payload = new byte[2 + body.Length];
            payload[0] = 0xF3;
            payload[1] = msgType;
            Buffer.BlockCopy(body, 0, payload, 2, body.Length);
            byte[] cmd = BuildCommand(CmdSendReliable, 0, 1, ++_seqOut, payload);
            SendPacket(_peerId, cmd);
        }

        static byte[] BuildCommand(byte type, byte ch, byte flags, int seq, byte[] payload)
        {
            int head = 12;
            if (type == 7) head = 16; else if (type == 8) head = 32;
            byte[] c = new byte[head + payload.Length];
            int p = 0;
            c[p++] = type; c[p++] = ch; c[p++] = flags; c[p++] = 0;
            W32(c, ref p, head + payload.Length);
            W32(c, ref p, seq);
            p = head;
            Buffer.BlockCopy(payload, 0, c, p, payload.Length);
            return c;
        }

        static void SendPacket(short peerId, byte[] cmd)
        {
            int head = 12;
            byte[] buf = new byte[head + cmd.Length];
            int p = 0;
            buf[p++] = (byte)((peerId >> 8) & 0xFF);
            buf[p++] = (byte)(peerId & 0xFF);
            buf[p++] = 0;
            buf[p++] = 1;
            W32(buf, ref p, Environment.TickCount);
            W32(buf, ref p, _challenge);
            Buffer.BlockCopy(cmd, 0, buf, p, cmd.Length);
            _sock.SendTo(buf, _server);
        }

        /// <summary>VERIFY_CONNECT 之后客户端自选 peerId（真实客户端就是这么做的）。</summary>
        static bool WaitVerify()
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            var rnd = new Random();
            while (DateTime.UtcNow < deadline)
            {
                ReceiveOne(600);
                if (_gotVerify)
                {
                    _peerId = (short)rnd.Next(1000, 30000);
                    Console.WriteLine("  本地 peerId = " + _peerId);
                    return true;
                }
            }
            return false;
        }
        // ---------------- 收包 ----------------
        /// <summary>收包直到出现期望的 msgType，期间用回调处理先前消息（如 VERIFY 更新 peerId）。</summary>
        static bool WaitFor(byte wantMsg, Action onReady, string label)
        {
            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                byte[] msg = ReceiveOne(800);
                if (msg == null) continue;
                if (msg.Length < 2 || msg[0] != 0xF3) continue;
                byte mt = (byte)(msg[1] & 0x7F);
                if (mt == wantMsg)
                {
                    Console.WriteLine("  <- " + label);
                    if (onReady != null) onReady();
                    return true;
                }
            }
            return false;
        }

        static bool WaitEvent(byte code, int timeoutMs)
        {
            Console.WriteLine("  ... 等待 Event code=" + code);
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                byte[] msg = ReceiveOne(600);
                if (msg == null) continue;
                if (msg.Length < 2 || msg[0] != 0xF3) continue;
                byte mt = (byte)(msg[1] & 0x7F);
                if (mt != 4) continue;                         // 4 = Event
                byte[] body = new byte[msg.Length - 2];
                Buffer.BlockCopy(msg, 2, body, 0, body.Length);
                try
                {
                    using (var sb = new StreamBuffer(body))
                    {
                        EventData ev = Proto.DeserializeEventData(sb);
                        Console.WriteLine("  <- Event code=" + ev.Code + "  params=" + Dump(ev.Parameters));
                        if (ev.Code == code) return true;
                    }
                }
                catch (Exception e) { Console.WriteLine("  解析 Event 失败: " + e.Message); }
            }
            return false;
        }
        static void SendOperation(byte opCode, Dictionary<byte, object> prm)
        {
            SendMessage(MsgOperation, SerializeOperationRequest(opCode, prm));
            Console.WriteLine("  -> Operation " + opCode);
        }

        static string Describe(OperationResponse r)
        {
            if (r == null) return "(无响应)";
            return "opCode=" + r.OperationCode + " rc=" + r.ReturnCode + " dbg=" + (r.DebugMessage ?? "-");
        }
        static OperationResponse ReadOperationResponse(int timeoutMs)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                byte[] msg = ReceiveOne(600);
                if (msg == null) continue;
                if (msg.Length < 2 || msg[0] != 0xF3) continue;
                byte mt = (byte)(msg[1] & 0x7F);
                if (mt != MsgOperationResponse) continue;
                byte[] body = new byte[msg.Length - 2];
                Buffer.BlockCopy(msg, 2, body, 0, body.Length);
                try
                {
                    using (var sb = new StreamBuffer(body))
                        return Proto.DeserializeOperationResponse(sb);
                }
                catch (Exception e) { Console.WriteLine("  解析 OperationResponse 失败: " + e.Message); }
            }
            return null;
        }

        /// <summary>收一个 UDP 包，返回其消息体（跳过包头的 12B 与命令头）。</summary>
        static byte[] ReceiveOne(int timeoutMs)
        {
            _sock.ReceiveTimeout = timeoutMs;
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            byte[] buf = new byte[4096];
            int n;
            try { n = _sock.ReceiveFrom(buf, ref from); }
            catch (SocketException) { return null; }

            int pos = 0;
            short peerId = R16(buf, ref pos);
            byte flags = buf[pos++];
            byte cmdCount = buf[pos++];
            int time = R32(buf, ref pos);
            int challenge = R32(buf, ref pos);
            if (flags == 0xCC) R32(buf, ref pos);

            if (peerId > 0 && _peerId < 0)
            {
                _peerId = peerId;
                Console.WriteLine("  peerId 已分配 = " + peerId);
            }

            for (int i = 0; i < cmdCount; i++)
            {
                if (pos + 12 > n) break;
                byte type = buf[pos++];
                byte ch = buf[pos++];
                byte cflags = buf[pos++];
                pos++;
                int size = R32(buf, ref pos);
                int seq = R32(buf, ref pos);
                int head = 12;
                if (type == 7) { pos += 4; head = 16; } else if (type == 8) { pos += 20; head = 32; }
                int len = size - head;
                if (len < 0 || pos + len > n) break;

                byte[] payload = new byte[len];
                Buffer.BlockCopy(buf, pos, payload, 0, len);
                pos += len;

                if (type == CmdVerify)
                {
                    _gotVerify = true;
                    Console.WriteLine("  <- VERIFY_CONNECT");
                }
                if (type == CmdSendReliable && len >= 2 && payload[0] == 0xF3)
                    return payload;
            }
            return null;
        }

        // ---------------- 工具 ----------------
        static byte[] SerializeOperationRequest(byte opCode, Dictionary<byte, object> prm)
        {
            using (var sb = new StreamBuffer())
            {
                Proto.SerializeOperationRequest(sb, opCode, prm, false);
                return sb.ToArray();
            }
        }

        static void W32(byte[] b, ref int p, int v)
        {
            b[p++] = (byte)((v >> 24) & 0xFF); b[p++] = (byte)((v >> 16) & 0xFF);
            b[p++] = (byte)((v >> 8) & 0xFF); b[p++] = (byte)(v & 0xFF);
        }
        static short R16(byte[] b, ref int p) { short v = (short)((b[p] << 8) | b[p + 1]); p += 2; return v; }
        static int R32(byte[] b, ref int p) { int v = (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]; p += 4; return v; }

        static string Dump(Dictionary<byte, object> p)
        {
            if (p == null || p.Count == 0) return "{}";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in p) sb.Append(kv.Key).Append('=').Append(kv.Value).Append(' ');
            return sb.ToString();
        }
    }
}