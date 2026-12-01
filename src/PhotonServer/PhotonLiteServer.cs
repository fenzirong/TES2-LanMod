using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using ExitGames.Client.Photon;

// 注意：ExitGames.Client.Photon 里也有一个 Hashtable（Dictionary<object,object> 子类），
// 与 System.Collections.Hashtable 同名，这里用别名固定语义（客户端的 252/249 必须反序列化成这个类型）。
using PhotonHashtable = ExitGames.Client.Photon.Hashtable;

namespace TES2.LanMod
{
    /// <summary>
    /// Photon PUN v1（Photon3Unity3D 4.1.1.9）兼容服务端。
    ///
    /// 包格式（实测自 Photon3Unity3D.dll 的 IL，详见 docs/photon-protocol-spec.md）：
    ///   [peerId:2 BE][flags:1][cmdCount:1][serverSentTime:4 BE][challenge:4 BE][crc:4 if flags==0xCC][cmd...]
    ///   cmd: [cmdType:1][channel:1][cmdFlags:1][reserved:1][size:4 BE][reliableSeq:4 BE][额外头][payload]
    ///   消息: [0xF3][msgType|encrypted?0x80][body]
    ///
    /// ★ Authenticate(opCode=230) 的响应契约（从 Assembly-CSharp 的
    ///   NetworkingPeer.OnOperationResponse 的 IL 逐条读出，opCode 230 → IL_0202 → 成功分支 IL_03EB）：
    ///
    ///   该游戏 build 的 ServerConnection 枚举是
    ///     MasterServer = 0, GameServer = 1, NameServer = 2      （★ 与网上常见文档的顺序相反！）
    ///
    ///   IL_03EB: if (Server == NameServer(2) || Server == MasterServer(0)) 读 225 / 202 / 192
    ///            → 225(UserId) String    → AuthValues.UserId + PhotonPlayer.UserId
    ///            → 202(NickName) String  → NetworkingPeer.playername
    ///            → 192(EncryptionData) Dictionary → SetupEncryption(...)  （不要回！会触发加密握手）
    ///   IL_0504: if (Server == NameServer(2)) → MasterServerAddress = (string)Parameters[230]; DisconnectToReconnect();
    ///            ★ 用 Dictionary.get_Item 直接取，缺 key 抛 KeyNotFoundException → 状态机卡死 → 客户端重发 Authenticate。
    ///   IL_0531: if (Server == MasterServer(0)) → state = ConnectedToMaster / JoinedLobby，随后 OpJoinLobby 或建房入房
    ///            ★ 不读 230，MasterServer 阶段回 230 没有任何作用（也无需回）。
    ///   IL_0591: if (Server == GameServer(1)) → state = Joined，再按 lastJoinType 重放 OpJoinRoom / OpCreateGame
    ///            ★ 也不读 230。
    ///
    ///   结论：**只有 NameServer 阶段的 Authenticate 响应必须带 230**（MasterServer 地址）；
    ///   MasterServer / GameServer 阶段带了没用；GameServer 阶段不能带 192（加密），
    ///   否则客户端会去走 DH 握手并失败。
    ///
    ///   CreateGame(227) / JoinRandomGame(225) 在 MasterServer 阶段同样是 get_Item 读
    ///   255(RoomName, string) 与 230(GameServer 地址)，缺了同样抛异常 → 建房/入房响应两样都要给。
    ///
    /// ★ 跨 socket 的房间授权（RoomGrant）—— 实测踩到的死循环根因：
    ///   收到 230 之后，PUN 会 **断开 MasterServer，并新开一个 UDP socket**
    ///   （新的本地临时端口 → 新的 IPEndPoint → 新的 PeerCtx）去连 230 里的地址，
    ///   然后在新连接上重发 Authenticate(230)（带 221=Secret / 225=UserId）与
    ///   CreateGame(227) / JoinGame(226)。
    ///   因此「已经拿到 GameServer 地址」这个事实**不能只挂在 PeerCtx 上**：
    ///   新 socket 的 PeerCtx 是全新的，RoomGranted=false → 被误判成仍在 MasterServer 阶段
    ///   → 又回一次 255/230 → 客户端再次重连 → 无限循环。
    ///   现在改为按 221(Secret) / 225(UserId) 在 _roomGrants 里登记「Secret/UserId → RoomName」
    ///   授权（60s 过期，ResetStateLocked 清空）；新 socket 的 Authenticate 命中后即把该连接
    ///   认成 GameServer 阶段。
    ///
    /// 线程模型：只有接收线程（Loop）改状态；所有共享集合仍在 _sync 锁下访问，
    /// 以便 Stop()/淘汰/发送路径互不踩踏。
    /// </summary>
    public static class PhotonLiteServer
    {
        // ================= EgMessageType =================
        const byte MsgInit = 0;
        const byte MsgInitResponse = 1;
        const byte MsgOperation = 2;
        const byte MsgOperationResponse = 3;
        const byte MsgEvent = 4;
        const byte MsgInternalOperationRequest = 6;
        const byte MsgInternalOperationResponse = 7;

        // ================= NCommand 类型 =================
        const byte CmdAck = 1;
        const byte CmdConnect = 2;
        const byte CmdVerifyConnect = 3;
        const byte CmdDisconnect = 4;
        const byte CmdPing = 5;
        const byte CmdSendReliable = 6;
        const byte CmdSendUnreliable = 7;
        const byte CmdSendFragment = 8;      // ★ 大包（>1150B）在这里被 ENET 切成多片，必须重组

        // ================= ParameterCode（实测自 Assembly-CSharp.ParameterCode）=================
        const byte PEncryptionData = 192;
        const byte PNickName = 202;
        const byte PSecret = 221;
        const byte PUserId = 225;
        const byte PAddress = 230;
        const byte PActorList = 252;
        const byte PActorNr = 254;
        const byte PPlayerProperties = 249;
        const byte PGameProperties = 248;  // 房间属性：GameServer 阶段的 227/226 响应要让客户端读得到
        const byte PPlayerName = 255;   // auth 响应里的 PlayerName（客户端 Auth 分支不读，保留给自测/日志对齐）
        const byte PRoomName = 255;     // 建房/随机入房响应里的 255 必须是 string（客户端 castclass string）
        const byte PGameList = 222;     // GetGameList 响应
        const byte PRegionList = 210;   // GetRegions 响应：地区名数组
        const byte PAddressList = 230;  // GetRegions 响应：地址数组（与 210 等长）
        const byte PEventCode = 244;
        const byte PEventData = 245;
        const byte PGroupId = 240;

        // ================= OperationCode =================
        const byte OpAuthenticate = 230;
        const byte OpJoinLobby = 229;
        const byte OpLeaveLobby = 228;
        const byte OpCreateGame = 227;
        const byte OpJoinGame = 226;
        const byte OpJoinRandomGame = 225;
        const byte OpFindFriends = 222;
        const byte OpGetGameList = 217;
        const byte OpGetRegions = 220;
        const byte OpSetProperties = 252;
        const byte OpGetProperties = 251;
        const byte OpRaiseEvent = 253;
        const byte OpLeave = 254;

        // ================= EventCode =================
        const byte EvJoin = 255;
        const byte EvLeave = 254;
        const byte EvPropertiesChanged = 253;

        // ================= ParameterCode (补充) =================
        const byte PTargetActorNr = 253;
        const byte PProperties = 251;
        const byte PBroadcast = 250;
        const byte PReceiverGroup = 246;

        // ---- RaiseEvent 的缓存策略（ParameterCode.Cache = 247）----
        // PUN 的 PhotonNetwork.Instantiate / Buffered RPC 全部靠它：房主把 Ev 202/200 写进
        // 房间缓存，后进房的玩家由服务端重放。不处理 247 时新玩家永远看不到已生成的物体。
        const byte PCache = 247;
        const byte CacheNone = 0;
        const byte CacheAddToRoom = 4;              // AddToRoomCache
        const byte CacheAddToRoomGlobal = 5;        // AddToRoomCacheGlobal
        const byte CacheRemoveFromRoom = 6;         // RemoveFromRoomCache
        const byte CacheRemoveForActorsLeft = 7;    // RemoveFromRoomCacheForActorsLeft
        const int MaxCachedEventPerRoom = 512;      // 单房间缓存条数上限，防爆内存

        // ================= 超时 / 上限 =================
        const int IdleTimeoutMs = 30000;      // 空闲 30s 淘汰
        const int ReceiveTimeoutMs = 1000;    // 每秒醒来一次做淘汰
        const int MaxPeers = 64;              // 防御性上限，避免异常流量把内存撑爆
        const int RoomGrantTtlMs = 60000;     // 跨 socket 房间授权有效期：够 PUN 断开+重连+重发 227

        enum AuthStage { Unknown, NameServer, MasterServer, GameServer }

        // ================= 生命周期 =================
        static readonly object _sync = new object();
        static readonly Protocol16 _proto = new Protocol16();

        static UdpClient _udp;
        static Thread _rx;
        static volatile bool _running;
        static bool _verbose = true;
        static ILog _log = NullLog.Instance;
        static string _advertiseHost;         // 可选：显式广告地址（--host）

        public static int Port { get; private set; }
        public static bool Running { get { return _running; } }

        /// <summary>在线 peer 数（诊断用）。</summary>
        public static int PeerCount
        {
            get { lock (_sync) { return _peers.Count; } }
        }

        /// <summary>在后台线程启动内嵌服务端，返回是否成功。</summary>
        public static bool Start(int port, ILog log, bool verbose)
        {
            return Start(port, log, verbose, null);
        }

        /// <summary>在后台线程启动内嵌服务端；advertiseHost 为空则自动探测本机地址。</summary>
        public static bool Start(int port, ILog log, bool verbose, string advertiseHost)
        {
            lock (_sync)
            {
                if (_running) return true;

                _log = log != null ? log : NullLog.Instance;
                _verbose = verbose;
                _advertiseHost = advertiseHost;

                UdpClient udp;
                try
                {
                    udp = new UdpClient(port);
                    // 接收超时用来驱动「空闲 peer 淘汰」，比额外开 timer 线程简单且无竞态
                    udp.Client.ReceiveTimeout = ReceiveTimeoutMs;
                }
                catch (Exception e)
                {
                    Log("绑定 udp/" + port + " 失败: " + e.Message);
                    return false;
                }

                ResetStateLocked();
                _udp = udp;
                Port = port;
                _running = true;

                _rx = new Thread(Loop);
                _rx.IsBackground = true;
                _rx.Name = "PhotonLiteServer";
                _rx.Start();

                Log("内嵌服务端已启动 udp/" + port);
                return true;
            }
        }

        public static void Stop()
        {
            UdpClient udp;
            lock (_sync)
            {
                if (!_running) return;
                _running = false;
                udp = _udp;
                _udp = null;
            }

            try { if (udp != null) udp.Close(); }
            catch (Exception e) { Log("关闭 socket 时异常（忽略）: " + e.Message); }

            lock (_sync) { ResetStateLocked(); }
            Log("内嵌服务端已停止");
        }

        static void ResetStateLocked()
        {
            _peers.Clear();
            _seqByPeer.Clear();
            _fragments.Clear();      // ★ 半成品分片随服务端重启一起作废
            _roomGrants.Clear();     // ★ 跨 socket 房间授权随服务端重启一起作废
            _rooms.Clear();          // ★ 房间状态（ActorNr 序列 / MasterClient / 属性 / 缓存）
            _tokenSeq = 0;
            _peerSeq = 0;
        }

        // ================= 房间状态（per-room）=================
        // ★ 为什么要 per-room：房间属性、房间内 ActorNr 序列、MasterClient 都是「房间内」概念。
        //   原来用全局 _roomProps + 全局 _nextActor，实测两个客户端就翻车：
        //   远端先连 MasterServer 拿到 actorNr=1 → 房主建房变成 2 → 远端入房又拿到 1
        //   → 远端（actorNr 更小）被当成 MasterClient，房主的 PhotonView 归属全错。
        sealed class RoomState
        {
            public string Name = "";
            public string CreatorToken;              // 建房者的 Secret（锁住 1 号位：房主恒为 ActorNr=1）
            public string CreatorUserId;             // ★ 建房者的 225(UserId)：Token 是 per-socket 生成的，
                                                     //   MasterServer 与 GameServer 是两条不同 socket → Token 必然不同，
                                                     //   只认 Token 的话房主在 GameServer 阶段拿不到 1 号位（实测拿到 2）。
            public int NextActorNr = 2;              // 1 号位永远留给建房者，普通成员从 2 起
            public int MasterClientId;
            public PhotonHashtable Props = new PhotonHashtable();
            public List<CachedEvent> EventCache = new List<CachedEvent>();
        }

        /// <summary>RaiseEvent 缓存条目（ParameterCode.Cache = 247 / 4,5）。</summary>
        sealed class CachedEvent
        {
            public int ActorNr;      // 0 = 全局缓存（AddToRoomCacheGlobal）
            public byte Code;
            public object Data;
            public byte Group;
            public bool Global;
        }

        static readonly Dictionary<string, RoomState> _rooms =
            new Dictionary<string, RoomState>(StringComparer.Ordinal);

        static RoomState GetOrCreateRoomLocked(string roomName)
        {
            string name = string.IsNullOrEmpty(roomName) ? "lan" : roomName;
            RoomState room;
            if (!_rooms.TryGetValue(name, out room) || room == null)
            {
                room = new RoomState();
                room.Name = name;
                _rooms[name] = room;
            }
            return room;
        }

        static RoomState FindRoomLocked(string roomName)
        {
            if (string.IsNullOrEmpty(roomName)) return null;
            RoomState room;
            _rooms.TryGetValue(roomName, out room);
            return room;
        }

        /// <summary>房间当前成员数。调用方必须持有 _sync。</summary>
        static int CountRoomMembersLocked(string roomName)
        {
            int n = 0;
            foreach (var kv in _peers)
            {
                PeerCtx p = kv.Value;
                if (!p.InRoom || p.ActorNr <= 0) continue;
                if (!string.IsNullOrEmpty(roomName) && p.RoomName != roomName) continue;
                n++;
            }
            return n;
        }

        static bool ActorInRoomLocked(string roomName, int actorNr)
        {
            if (actorNr <= 0) return false;
            foreach (var kv in _peers)
            {
                PeerCtx p = kv.Value;
                if (!p.InRoom || p.ActorNr != actorNr) continue;
                if (!string.IsNullOrEmpty(roomName) && p.RoomName != roomName) continue;
                return true;
            }
            return false;
        }

        /// <summary>房间内 ActorNr 最小的成员（MasterClient 改选用）。调用方必须持有 _sync。</summary>
        static PeerCtx FindLowestActorLocked(string roomName, int exceptActorNr)
        {
            PeerCtx best = null;
            foreach (var kv in _peers)
            {
                PeerCtx p = kv.Value;
                if (!p.InRoom || p.ActorNr <= 0) continue;
                if (p.ActorNr == exceptActorNr) continue;
                if (!string.IsNullOrEmpty(roomName) && p.RoomName != roomName) continue;
                if (best == null || p.ActorNr < best.ActorNr) best = p;
            }
            return best;
        }

        /// <summary>
        /// 该 ActorNr 是否已被房间内某个 peer 占用。★ 判据是 ActorRoom/RoomName 而不是 InRoom：
        /// GameServer 阶段 Authenticate 时就已分配号位，CreateGame/JoinGame 才置 InRoom，
        /// 只认 InRoom 会让两个同时认证的连接抢到同一个号。调用方必须持有 _sync。
        /// </summary>
        static bool ActorSlotTakenLocked(string roomName, int actorNr)
        {
            if (actorNr <= 0) return false;
            foreach (var kv in _peers)
            {
                PeerCtx p = kv.Value;
                if (p == null || p.ActorNr != actorNr) continue;
                string rn = !string.IsNullOrEmpty(p.ActorRoom) ? p.ActorRoom : p.RoomName;
                if (string.IsNullOrEmpty(rn) || rn != roomName) continue;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 该 peer 是不是本房间的建房者。★ 身份要同时认 Secret 与 UserId：
        /// MasterServer 阶段建房的 socket 与 GameServer 阶段真正入房的 socket 是两条不同连接，
        /// 各自生成的 Token 不同（只有客户端回传 221 时才可能相同），所以只比 Token 会让房主丢 1 号位。
        /// 调用方必须持有 _sync。
        /// </summary>
        static bool IsCreatorLocked(RoomState room, PeerCtx ctx)
        {
            if (room == null || ctx == null) return false;
            if (!string.IsNullOrEmpty(room.CreatorToken) && !string.IsNullOrEmpty(ctx.Token) &&
                room.CreatorToken == ctx.Token) return true;
            if (!string.IsNullOrEmpty(room.CreatorUserId) && !string.IsNullOrEmpty(ctx.UserId) &&
                room.CreatorUserId == ctx.UserId) return true;
            return false;
        }

        /// <summary>
        /// 房间内 ActorNr 分配：房主（建房者，靠 CreatorToken / CreatorUserId 认人）恒为 1，其他人按入房顺序 2,3,4…
        /// ★ 与旧的全局计数器相比，这里只看「本房间」的占用情况：大厅 / MasterServer 阶段的
        ///   连接不参与房间号位，所以 2 一定属于第二个真正进房的人。调用方必须持有 _sync。
        /// </summary>
        static int AllocateRoomActorLocked(RoomState room, PeerCtx ctx)
        {
            if (room == null) return 0;

            bool isCreator = IsCreatorLocked(room, ctx);

            // 1 号位被 CreatorToken 预留：只有建房者能拿，且没被别人占着
            if (isCreator && !ActorSlotTakenLocked(room.Name, 1)) return 1;

            if (room.NextActorNr < 2) room.NextActorNr = 2;
            int guard = 0;
            while (ActorSlotTakenLocked(room.Name, room.NextActorNr) && guard++ < 256) room.NextActorNr++;
            return room.NextActorNr++;
        }

        /// <summary>
        /// 给 peer 补齐房间号位（幂等）：同一 peer 在同一房间重复调用只会得到同一个 ActorNr。
        /// 顺手把房间的 MasterClientId(248) 补齐。调用方必须持有 _sync。
        /// </summary>
        static int ResolveRoomActorLocked(PeerCtx ctx, RoomState room)
        {
            if (ctx == null || room == null) return 0;

            if (ctx.ActorNr > 0 && ctx.ActorRoom == room.Name)
            {
                if (room.MasterClientId <= 0) SetMasterLocked(room, ctx.ActorNr);
                return ctx.ActorNr;
            }

            ctx.ActorNr = AllocateRoomActorLocked(room, ctx);
            ctx.ActorRoom = room.Name;
            if (room.MasterClientId <= 0) SetMasterLocked(room, ctx.ActorNr);
            return ctx.ActorNr;
        }

        /// <summary>建立/接管的房间把建房者钉在 1 号位（1 号还没被别人占时才动手）。调用方必须持有 _sync。</summary>
        static void ClaimCreatorSlotLocked(RoomState room, PeerCtx ctx)
        {
            if (room == null || ctx == null) return;

            if (string.IsNullOrEmpty(room.CreatorToken)) room.CreatorToken = ctx.Token;
            if (string.IsNullOrEmpty(room.CreatorUserId)) room.CreatorUserId = ctx.UserId;
            if (!IsCreatorLocked(room, ctx)) return;
            if (room.NextActorNr < 2) room.NextActorNr = 2;
            if (ctx.ActorNr == 1) { ctx.ActorRoom = room.Name; SetMasterLocked(room, 1); return; }

            foreach (var kv in _peers)
            {
                PeerCtx p = kv.Value;
                if (p == null || p == ctx || p.ActorNr != 1) continue;
                string rn = !string.IsNullOrEmpty(p.ActorRoom) ? p.ActorRoom : p.RoomName;
                if (rn != room.Name) continue;
                return;                       // 1 号已被别人（先入房的人）占着，让位保持稳定
            }

            ctx.ActorNr = 1;
            ctx.ActorRoom = room.Name;
            SetMasterLocked(room, 1);
        }

        /// <summary>写 MasterClientId(248)：房间状态与 Props 同步（客户端从 248 认房主）。调用方必须持有 _sync。</summary>
        static void SetMasterLocked(RoomState room, int masterActorNr)
        {
            if (room == null) return;
            room.MasterClientId = masterActorNr;
            if (masterActorNr > 0) room.Props[PGameProperties] = masterActorNr;
        }

        /// <summary>MasterClient 缺失或已不在房间时，补成房间内 ActorNr 最小的成员。调用方必须持有 _sync。</summary>
        static void EnsureMasterLocked(RoomState room)
        {
            if (room == null) return;
            if (room.MasterClientId > 0 && ActorInRoomLocked(room.Name, room.MasterClientId)) return;

            PeerCtx lowest = FindLowestActorLocked(room.Name, 0);
            SetMasterLocked(room, lowest != null ? lowest.ActorNr : 0);
        }

        /// <summary>收回 peer 的房间号位（离房但连接仍在：OpLeave）。调用方必须持有 _sync。</summary>
        static void ReleaseRoomActorLocked(PeerCtx ctx)
        {
            if (ctx == null) return;
            ctx.ActorNr = 0;
            ctx.ActorRoom = null;
            ctx.InRoom = false;
            ctx.JoinAnnounced = false;
        }

        /// <summary>房间空了出来就整体回收（属性 / 缓存 / ActorNr 序列一起丢掉）。调用方必须持有 _sync。</summary>
        static void RemoveRoomLocked(string roomName)
        {
            if (string.IsNullOrEmpty(roomName)) return;
            if (CountRoomMembersLocked(roomName) > 0) return;
            if (_rooms.Remove(roomName)) Log("房间 \"" + roomName + "\" 已无成员，回收房间状态");
        }

        // ---- 房间事件缓存（ParameterCode.Cache = 247）----

        /// <summary>写入房间缓存（超上限先丢最旧的一条）。调用方必须持有 _sync。</summary>
        static void CacheEventLocked(RoomState room, CachedEvent ev)
        {
            if (room == null || ev == null) return;
            while (room.EventCache.Count >= MaxCachedEventPerRoom) room.EventCache.RemoveAt(0);
            room.EventCache.Add(ev);
        }

        /// <summary>Cache=6 RemoveFromRoomCache：按 Code / Data / ActorNr 过滤删除。调用方必须持有 _sync。</summary>
        static int RemoveCachedEventsLocked(RoomState room, byte code, object data, int actorNr)
        {
            if (room == null || room.EventCache.Count == 0) return 0;
            int removed = 0;
            for (int i = room.EventCache.Count - 1; i >= 0; i--)
            {
                CachedEvent e = room.EventCache[i];
                if (code != 0 && e.Code != code) continue;
                if (data != null && !Equals(e.Data, data)) continue;
                if (actorNr != 0 && e.ActorNr != actorNr) continue;
                room.EventCache.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        /// <summary>玩家离场：清掉他的非全局缓存事件。调用方必须持有 _sync。</summary>
        static int RemoveCachedEventsForActorLocked(RoomState room, int actorNr)
        {
            if (room == null || room.EventCache.Count == 0 || actorNr <= 0) return 0;
            int removed = 0;
            for (int i = room.EventCache.Count - 1; i >= 0; i--)
            {
                CachedEvent e = room.EventCache[i];
                if (e.Global || e.ActorNr != actorNr) continue;
                room.EventCache.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        /// <summary>Cache=7 RemoveFromRoomCacheForActorsLeft：清掉「已不在房间」的 actor 的非全局事件。</summary>
        static int RemoveCachedEventsForActorsLeftLocked(RoomState room)
        {
            if (room == null || room.EventCache.Count == 0) return 0;
            int removed = 0;
            for (int i = room.EventCache.Count - 1; i >= 0; i--)
            {
                CachedEvent e = room.EventCache[i];
                if (e.Global || e.ActorNr <= 0) continue;
                if (ActorInRoomLocked(room.Name, e.ActorNr)) continue;
                room.EventCache.RemoveAt(i);
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// 玩家离场后统一维护房间状态：清其非全局缓存、必要时改选 MasterClient、空房间回收。
        /// 返回被清掉的缓存条数；newMasterId &gt; 0 时 promo 是需要广播 EvPropertiesChanged 的成员快照。
        /// 调用方必须持有 _sync。
        /// </summary>
        static int LeaveRoomStateLocked(string roomName, int leftActorNr, out int newMasterId, out List<PeerCtx> promo)
        {
            newMasterId = 0;
            promo = null;

            RoomState room = FindRoomLocked(roomName);
            if (room == null) return 0;

            int purged = leftActorNr > 0 ? RemoveCachedEventsForActorLocked(room, leftActorNr) : 0;

            PeerCtx next = FindLowestActorLocked(roomName, 0);
            if (next == null)
            {
                RemoveRoomLocked(roomName);     // 房间空了：MasterClient / 缓存 / 序列一起丢
                return purged;
            }

            // 走的人正好是房主（或房主号位已失效）→ 提拔房间内 ActorNr 最小的成员
            if (leftActorNr > 0 && room.MasterClientId == leftActorNr)
            {
                SetMasterLocked(room, next.ActorNr);       // 248 = MasterClientId，客户端据它认 master
                newMasterId = next.ActorNr;
                promo = SnapshotRoomLocked(roomName, null);
            }
            else
            {
                EnsureMasterLocked(room);
            }
            return purged;
        }

        /// <summary>MasterClient 改选后广播 EvPropertiesChanged(253)：251 = {(byte)248: 新 master}。</summary>
        static void BroadcastMasterChanged(List<PeerCtx> targets, int newMasterId)
        {
            if (newMasterId <= 0 || targets == null || targets.Count == 0) return;

            var props = new PhotonHashtable();
            props[PGameProperties] = newMasterId;

            var prm = new Dictionary<byte, object>();
            prm[PActorNr] = newMasterId;
            prm[PProperties] = props;

            int sent = SendEventTo(targets, EvPropertiesChanged, prm, null);
            Log("     MasterClient 改选 → actorNr=" + newMasterId + "（广播给 " + sent + " 个成员）");
        }

        // ================= ENet 分片重组 =================
        // 客户端把 >1150B 的可靠包（例：SetProperties 里 2042B 的 NPC 数据）拆成
        // CMD_SEND_FRAGMENT(8)。不重组就会在 Deserialize 处报 255 pos: 1150 bytes: 1150。
        struct FragmentKey : IEquatable<FragmentKey>
        {
            public readonly IPEndPoint Ep;
            public readonly byte Channel;
            public readonly int StartSeqNum;

            public FragmentKey(IPEndPoint ep, byte channel, int startSeqNum)
            {
                Ep = ep;
                Channel = channel;
                StartSeqNum = startSeqNum;
            }

            public bool Equals(FragmentKey other)
            {
                return StartSeqNum == other.StartSeqNum && Channel == other.Channel && Equals(Ep, other.Ep);
            }

            public override bool Equals(object obj)
            {
                return obj is FragmentKey && Equals((FragmentKey)obj);
            }

            public override int GetHashCode()
            {
                int h = StartSeqNum;
                h = unchecked((h * 397) ^ Channel);
                h = unchecked((h * 397) ^ (Ep == null ? 0 : Ep.GetHashCode()));
                return h;
            }
        }

        sealed class FragmentAssembly
        {
            public byte[] Buffer;
            public bool[] Received;
            public int FragmentCount;
            public int ReceivedCount;
            public int TotalLength;
            public DateTime LastUpdateUtc = DateTime.UtcNow;
        }

        const int MaxFragmentCount = 128;
        const int MaxFragmentTotalLength = 524288;      // 512KB 单包上限
        const int MaxFragmentAssemblies = 256;          // 同时在拼的批次上限
        const int FragmentAssemblyTimeoutMs = 15000;    // 15s 收不齐就丢
        const int MaxFragmentPayload = 1100;            // 发送侧单片负载上限

        static readonly Dictionary<FragmentKey, FragmentAssembly> _fragments =
            new Dictionary<FragmentKey, FragmentAssembly>();

        /// <summary>丢弃该 peer 的所有半成品分片（RemovePeer 用）。调用方必须持有 _sync。</summary>
        static void DropFragmentsLocked(IPEndPoint ep)
        {
            if (_fragments.Count == 0) return;
            List<FragmentKey> dead = null;
            foreach (var kv in _fragments)
            {
                if (!Equals(kv.Key.Ep, ep)) continue;
                if (dead == null) dead = new List<FragmentKey>();
                dead.Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _fragments.Remove(dead[i]);
        }

        /// <summary>丢弃超过 FragmentAssemblyTimeoutMs 没收齐的分片（EvictStalePeers 用）。调用方必须持有 _sync。</summary>
        static void EvictStaleFragmentsLocked()
        {
            if (_fragments.Count == 0) return;
            DateTime now = DateTime.UtcNow;
            List<FragmentKey> dead = null;
            foreach (var kv in _fragments)
            {
                if ((now - kv.Value.LastUpdateUtc).TotalMilliseconds < FragmentAssemblyTimeoutMs) continue;
                if (dead == null) dead = new List<FragmentKey>();
                dead.Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _fragments.Remove(dead[i]);
            Log("清理超时未收齐的分片批次 " + dead.Count + " 个");
        }

        // ================= 接收循环 =================
        static void Loop()
        {
            while (_running)
            {
                UdpClient udp = _udp;
                if (udp == null) break;

                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    byte[] buf = udp.Receive(ref from);
                    if (buf == null || buf.Length < 12) continue;
                    Handle(buf, from);
                }
                catch (SocketException se)
                {
                    if (!_running) break;
                    if (se.SocketErrorCode == SocketError.TimedOut)
                    {
                        EvictStalePeers();     // 空闲超时：每秒一次
                        continue;
                    }
                    Log("接收 SocketException(" + se.SocketErrorCode + "): " + se.Message);
                    Thread.Sleep(10);
                }
                catch (ObjectDisposedException)
                {
                    break;                     // Stop() 关掉了 socket
                }
                catch (Exception e)
                {
                    if (!_running) break;
                    LogError("处理数据包时未预期异常: " + e);   // 不再静默吞掉
                    Thread.Sleep(10);
                }
            }
        }

        static void Log(string s)
        {
            ILog log = _log;
            if (log != null) log.Info("[lite] " + s);
        }

        static void LogError(string s)
        {
            ILog log = _log;
            if (log != null) log.Error("[lite] " + s);
        }

        // ================= 数据包解析 =================
        static void Handle(byte[] b, IPEndPoint from)
        {
            if (b.Length < 12) { if (_verbose) Log("包太短 " + b.Length + "B"); return; }

            Touch(from);

            int pos = 0;
            short peerId = ReadI16(b, ref pos);
            byte flags = b[pos++];
            byte cmdCount = b[pos++];
            int serverSentTime = ReadI32(b, ref pos);
            int challenge = ReadI32(b, ref pos);
            uint crc = 0;
            bool hasCrc = flags == 0xCC;
            if (hasCrc) crc = (uint)ReadI32(b, ref pos);
            if (pos >= b.Length) { if (_verbose) Log("无命令体"); return; }

            if (_verbose)
            {
                Log("---- 收到 " + from + "  " + b.Length + "B  peerId=" + peerId +
                    " flags=0x" + flags.ToString("X2") + " cmds=" + cmdCount +
                    " time=" + serverSentTime + " challenge=" + challenge +
                    (hasCrc ? (" crc=0x" + crc.ToString("X8")) : ""));
                Log("     " + Hex(b));
            }

            for (int i = 0; i < cmdCount; i++)
            {
                if (pos + 12 > b.Length) { Log("命令头截断"); break; }
                byte cmdType = b[pos++];
                byte channel = b[pos++];
                byte cmdFlags = b[pos++];
                pos++;                                   // reserved
                int size = ReadI32(b, ref pos);
                int seq = ReadI32(b, ref pos);

                // Size 字段包含命令头本身（NCommand.SerializeHeader 行为）
                int headLen = 12;
                int fragStartSeqNum = 0, fragCount = 0, fragNumber = 0, fragTotal = 0, fragOffset = 0;

                if (cmdType == CmdSendUnreliable)
                {
                    if (pos + 4 > b.Length) { if (_verbose) Log("不可靠命令头截断"); break; }
                    pos += 4;                                   // unreliableSeq
                    headLen = 16;
                }
                else if (cmdType == CmdSendFragment)
                {
                    // ★ 20 字节分片头（紧跟在 12 字节 ENet 命令头之后），不带它就是 255 vs 1150 的错位
                    if (pos + 20 > b.Length) { if (_verbose) Log("分片命令头截断"); break; }
                    fragStartSeqNum = ReadI32(b, ref pos);
                    fragCount = ReadI32(b, ref pos);
                    fragNumber = ReadI32(b, ref pos);
                    fragTotal = ReadI32(b, ref pos);
                    fragOffset = ReadI32(b, ref pos);
                    headLen = 32;
                }

                int len = size - headLen;
                bool reliable = (cmdFlags & 1) != 0;

                if (len < 0 || pos + len > b.Length)
                {
                    if (_verbose)
                        Log("命令长度异常 size=" + size + " head=" + headLen + " 剩余=" + (b.Length - pos));
                    break;
                }
                byte[] payload = new byte[len];
                Buffer.BlockCopy(b, pos, payload, 0, len);
                pos += len;

                if (_verbose)
                {
                    Log("   cmd#" + i + " type=" + CmdName(cmdType) + " ch=" + channel +
                        " flags=0x" + cmdFlags.ToString("X2") + (reliable ? (" seq=" + seq) : "") +
                        " len=" + len + "  payload=" + Hex(payload));
                }

                // ACK 必须回传「被确认包」的 serverSentTime，客户端靠它算 RTT；
                // 长度/字段错一个字节，EnetPeer 就整包丢弃并重传（本工程踩过的最深坑）。
                if (reliable) SendAck(from, peerId, challenge, channel, seq, serverSentTime);

                if (cmdType == CmdConnect)
                {
                    // CONNECT 会一直被重传，直到拿到有效 ACK 为止。只要 challenge 相同就是同一个
                    // ENet 会话 —— 绝不能 RemovePeer（那会清 peer / 重置 seq，客户端永远握不上手）。
                    PeerCtx existing = null;
                    lock (_sync) { _peers.TryGetValue(from, out existing); }

                    if (existing != null && existing.Challenge == challenge)
                    {
                        if (!reliable) SendAck(from, peerId, challenge, channel, seq, serverSentTime);
                        Log("     >>> 重传 CONNECT（challenge 相同 → 会话保留），重发 VERIFY_CONNECT");
                        SendVerify(from, peerId, challenge);
                        continue;
                    }

                    // 只有 challenge 变了才说明是全新会话（同一 endpoint 上残留上一轮的 peer / actorNr）
                    if (existing != null) RemovePeer(from, "重新 CONNECT（challenge 变化，旧会话作废）");

                    Log("     >>> CONNECT 命令，回 VERIFY_CONNECT（challenge=" + challenge + "）");
                    // 先登记 peer/challenge，后续重传的 CONNECT 才能被识别成同一会话
                    GetPeer(from, peerId, challenge);
                    SendVerify(from, peerId, challenge);
                    continue;
                }

                if (cmdType == CmdDisconnect)
                {
                    RemovePeer(from, "客户端 DISCONNECT 命令");
                    continue;
                }

                if (cmdType == CmdPing)
                {
                    continue;   // 只靠 ACK 维持
                }

                if (cmdType == CmdSendFragment)
                {
                    HandleFragment(from, peerId, challenge, channel,
                                   fragStartSeqNum, fragCount, fragNumber, fragTotal, fragOffset, payload);
                    continue;
                }

                ProcessPayload(from, peerId, challenge, payload);
            }
        }

        /// <summary>
        /// 0xF3 消息统一入口：解密（若加密）→ OnMessage。
        /// 普通命令的 payload 直接进来；分片收齐后的整包也从这里进，行为与不分片时完全一致。
        /// </summary>
        static void ProcessPayload(IPEndPoint from, short peerId, int challenge, byte[] payload)
        {
            if (payload == null || payload.Length < 2 || payload[0] != 0xF3) return;

            byte msgType = (byte)(payload[1] & 0x7F);
            bool enc = (payload[1] & 0x80) != 0;
            byte[] body = Slice(payload, 2);
            if (enc)
            {
                object crypto = null;
                lock (_sync)
                {
                    PeerCtx c;
                    if (_peers.TryGetValue(from, out c)) crypto = c.Crypto;
                }
                if (crypto != null)
                {
                    try
                    {
                        body = DecryptWithProvider(crypto, body);
                    }
                    catch (Exception de)
                    {
                        Log("     解密加密消息失败 (msgType=" + MsgName(msgType) + "): " + de.Message);
                        return;
                    }
                }
                else
                {
                    Log("     收到加密消息但未建立 DH 密钥，跳过 (msgType=" + MsgName(msgType) + ")");
                    return;
                }
            }
            if (_verbose) Log("     消息 msgType=" + MsgName(msgType) + " encrypted=" + enc + " body=" + Hex(body));
            OnMessage(from, peerId, challenge, msgType, body);
        }

        /// <summary>
        /// CMD_SEND_FRAGMENT(8) 收片：按 (IPEndPoint, channel, startSeqNum) 归组，齐了整包送管线。
        /// 典型来源：SetProperties 里 2042B 的 NPC 数据（客户端 >1150B 一律分片发）。
        /// </summary>
        static void HandleFragment(IPEndPoint from, short peerId, int challenge, byte channel,
                                   int startSeqNum, int fragmentCount, int fragmentNumber,
                                   int totalLength, int fragmentOffset, byte[] chunk)
        {
            int len = chunk != null ? chunk.Length : 0;

            bool invalid =
                fragmentCount < 1 || fragmentCount > MaxFragmentCount ||
                fragmentNumber < 0 || fragmentNumber >= fragmentCount ||
                totalLength <= 0 || totalLength > MaxFragmentTotalLength ||
                fragmentOffset < 0 || (long)fragmentOffset + len > totalLength;

            if (invalid)
            {
                Log("     分片头非法 startSeq=" + startSeqNum + " count=" + fragmentCount +
                    " no=" + fragmentNumber + " total=" + totalLength + " off=" + fragmentOffset +
                    " len=" + len + "，丢弃");
                return;
            }

            byte[] complete = null;
            var key = new FragmentKey(from, channel, startSeqNum);

            lock (_sync)
            {
                FragmentAssembly asm;
                if (!_fragments.TryGetValue(key, out asm) || asm == null ||
                    asm.Buffer == null || asm.Received == null ||
                    asm.TotalLength != totalLength || asm.FragmentCount != fragmentCount)
                {
                    if (_fragments.Count >= MaxFragmentAssemblies)
                    {
                        EvictStaleFragmentsLocked();
                        if (_fragments.Count >= MaxFragmentAssemblies) _fragments.Clear();
                    }
                    asm = new FragmentAssembly();
                    asm.Buffer = new byte[totalLength];
                    asm.Received = new bool[fragmentCount];
                    asm.FragmentCount = fragmentCount;
                    asm.TotalLength = totalLength;
                    _fragments[key] = asm;
                }

                asm.LastUpdateUtc = DateTime.UtcNow;
                if (len > 0) Buffer.BlockCopy(chunk, 0, asm.Buffer, fragmentOffset, len);

                if (!asm.Received[fragmentNumber])
                {
                    asm.Received[fragmentNumber] = true;
                    asm.ReceivedCount++;
                }

                if (asm.ReceivedCount >= asm.FragmentCount)
                {
                    _fragments.Remove(key);
                    complete = asm.Buffer;
                }
            }

            if (complete != null)
            {
                if (_verbose)
                    Log("     ≈ 分片重组完成 startSeq=" + startSeqNum + " " + fragmentCount + " 片 → " +
                        complete.Length + "B，交给消息管线");
                ProcessPayload(from, peerId, challenge, complete);
            }
        }

        static void OnMessage(IPEndPoint to, short peerId, int challenge, byte msgType, byte[] body)
        {
            if (msgType == MsgInit)
            {
                Log("     >>> Init 请求，回 InitResponse");
                SendMessage(to, peerId, challenge, MsgInitResponse, new byte[0], true);
                return;
            }
            if (msgType == MsgOperation)
            {
                HandleOperation(to, peerId, challenge, body);
                return;
            }
            if (msgType == MsgInternalOperationRequest)
            {
                // InternalOperationResponse 的 body 必须是 Protocol16 序列化的 OperationResponse，
                // 直接把请求 body 原样回传会让客户端 Deserialize 崩（pos:6 错误）。
                byte op = (body != null && body.Length > 0) ? body[0] : (byte)0;
                Dictionary<byte, object> respPrm = null;

                if (op == 0 && body != null && body.Length > 1)
                {
                    try
                    {
                        OperationRequest ireq;
                        using (var sb = new StreamBuffer(body))
                        {
                            ireq = _proto.DeserializeOperationRequest(sb);
                        }
                        object pkObj;
                        if (ireq != null && ireq.Parameters != null &&
                            ireq.Parameters.TryGetValue(1, out pkObj) && pkObj is byte[])
                        {
                            byte[] serverPubKey;
                            object crypto = CreateDhAndDerive((byte[])pkObj, out serverPubKey);
                            if (crypto != null && serverPubKey != null && serverPubKey.Length > 0)
                            {
                                PeerCtx ctx = GetPeer(to, peerId, challenge);
                                lock (_sync) { ctx.Crypto = crypto; }
                                respPrm = new Dictionary<byte, object>();
                                respPrm[1] = serverPubKey;
                                Log("     >>> InternalOperation opCode=0 (InitEncryption) → DH 密钥交换成功，回 " +
                                    serverPubKey.Length + "B 公钥");
                            }
                            else
                            {
                                Log("     >>> InternalOperation opCode=0：未能加载 DiffieHellmanCryptoProvider，回空参数");
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log("     >>> InternalOperation opCode=0 DH 处理异常: " + ex.Message);
                    }
                }
                else if (_verbose)
                {
                    Log("     >>> InternalOperation opCode=" + op + "，回格式正确的 InternalOperationResponse");
                }

                SendInternalResponse(to, peerId, challenge, op, respPrm);
                return;
            }
        }

        // ================= Photon 内置 DH 密钥交换（反射复用 Photon3Unity3D.dll）=================
        static Type _dhType;
        static bool _dhTypeSearched;

        static Type ResolveDhType()
        {
            if (_dhTypeSearched) return _dhType;
            _dhTypeSearched = true;
            try
            {
                var asm = typeof(Protocol16).Assembly;
                _dhType = asm.GetType("Photon.SocketServer.Security.DiffieHellmanCryptoProvider", false);
                if (_dhType == null)
                {
                    Type[] all = asm.GetTypes();
                    for (int i = 0; i < all.Length; i++)
                    {
                        if (all[i] != null && all[i].Name.IndexOf("DiffieHellman", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _dhType = all[i];
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("查找 DiffieHellmanCryptoProvider 失败: " + ex.Message);
            }
            return _dhType;
        }

        static object CreateDhAndDerive(byte[] clientPublicKey, out byte[] serverPublicKey)
        {
            serverPublicKey = null;
            Type t = ResolveDhType();
            if (t == null || clientPublicKey == null || clientPublicKey.Length == 0) return null;

            const System.Reflection.BindingFlags BF =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            object inst = Activator.CreateInstance(t, true);
            var pubProp = t.GetProperty("PublicKey", BF);
            var derive = t.GetMethod("DeriveSharedKey", BF, null, new Type[] { typeof(byte[]) }, null);
            if (pubProp == null || derive == null) return null;

            serverPublicKey = pubProp.GetValue(inst, null) as byte[];
            derive.Invoke(inst, new object[] { clientPublicKey });
            return inst;
        }

        static byte[] DecryptWithProvider(object crypto, byte[] data)
        {
            const System.Reflection.BindingFlags BF =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            Type t = crypto.GetType();
            var m1 = t.GetMethod("Decrypt", BF, null, new Type[] { typeof(byte[]) }, null);
            if (m1 != null) return (byte[])m1.Invoke(crypto, new object[] { data });
            var m3 = t.GetMethod("Decrypt", BF, null, new Type[] { typeof(byte[]), typeof(int), typeof(int) }, null);
            if (m3 != null) return (byte[])m3.Invoke(crypto, new object[] { data, 0, data.Length });
            throw new InvalidOperationException("DiffieHellmanCryptoProvider 缺少 Decrypt 方法");
        }

        // ================= peer 表（含空闲淘汰 / 线程安全）=================
        sealed class PeerCtx
        {
            public IPEndPoint Ep;
            public short PeerId = -1;
            public int Challenge;
            public int Seq;               // ★ 连接序号（全局单调）：名字 / UserId 的兜底来源，不占房间号位
            public int ActorNr;           // ★ 房间内号位：只在房间里才有值（0 = 还没进任何房间）
            public string Name = "";
            public string UserId;
            public string Token;
            public DateTime LastSeenUtc = DateTime.UtcNow;
            public int AuthCount;
            public bool RoomGranted;      // 已确认处于 GameServer 阶段（本 socket 发过 230，或按 Secret/UserId 继承授权）
            public bool InRoom;           // 只有 GameServer 阶段的建房/入房才算真正入房
            public bool JoinAnnounced;    // EvJoin 已广播过（Authenticate 与 227/226 走同一条路，别发两遍）
            public string RoomName = "";
            public string ActorRoom;      // ★ 该 ActorNr 是在哪个房间分配的（per-room 号位，换房要重新分配）
            public object Crypto;         // Photon.SocketServer.Security.DiffieHellmanCryptoProvider 实例
        }

        static readonly Dictionary<IPEndPoint, PeerCtx> _peers = new Dictionary<IPEndPoint, PeerCtx>();
        static readonly Dictionary<IPEndPoint, Dictionary<byte, int>> _seqByPeer =
            new Dictionary<IPEndPoint, Dictionary<byte, int>>();
        // ★ 全局 _freeActors / _nextActor 已删除：ActorNr 现在是 per-room 概念（见 RoomState/AllocateRoomActorLocked），
        //   旧的全局计数器会让大厅连接也吃掉号位，两个客户端就会出现「房主拿到 2、外人拿到 1」。
        static int _tokenSeq;     // Secret 必须全程唯一：actorNr 会被回收复用，用 actorNr 派生 token 会撞车
        static int _peerSeq;      // 连接序号：NameServer/MasterServer 阶段还没有 ActorNr，名字与 UserId 靠它区分

        // ================= 跨 socket 房间授权 =================
        // MasterServer 阶段回 230 之后，PUN 会断开并新开一个 UDP socket（新 IPEndPoint → 新 PeerCtx）
        // 去 GameServer 重发 Authenticate + CreateGame/JoinGame。这个事实只能用 Secret/UserId 记住。
        sealed class RoomGrant
        {
            public string RoomName = "lan";
            public string UserId;
            public DateTime CreatedUtc = DateTime.UtcNow;
        }

        static readonly Dictionary<string, RoomGrant> _roomGrants =
            new Dictionary<string, RoomGrant>(StringComparer.Ordinal);

        static string SecretGrantKey(string secret) { return "s:" + secret; }
        static string UserGrantKey(string userId) { return "u:" + userId; }

        /// <summary>清掉超过 RoomGrantTtlMs 的授权。调用方必须持有 _sync。</summary>
        static void PurgeExpiredRoomGrantsLocked()
        {
            if (_roomGrants.Count == 0) return;
            DateTime now = DateTime.UtcNow;

            List<string> dead = null;
            foreach (var kv in _roomGrants)
            {
                if ((now - kv.Value.CreatedUtc).TotalMilliseconds < RoomGrantTtlMs) continue;
                if (dead == null) dead = new List<string>();
                dead.Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _roomGrants.Remove(dead[i]);
        }

        /// <summary>master 阶段建房/入房成功后登记授权：Secret 优先，UserId 非空时一并登记作兜底。</summary>
        static void RecordRoomGrantLocked(PeerCtx ctx, string roomName)
        {
            if (ctx == null) return;
            PurgeExpiredRoomGrantsLocked();

            var grant = new RoomGrant();
            grant.RoomName = string.IsNullOrEmpty(roomName) ? "lan" : roomName;
            grant.UserId = ctx.UserId;

            if (!string.IsNullOrEmpty(ctx.Token)) _roomGrants[SecretGrantKey(ctx.Token)] = grant;
            if (!string.IsNullOrEmpty(ctx.UserId)) _roomGrants[UserGrantKey(ctx.UserId)] = grant;
        }

        /// <summary>
        /// 新 socket 的 Authenticate 认领授权。**221(Secret) 是权威身份**：请求里只要带了 Secret
        /// 就只用 Secret 命中，绝不回退到 UserId —— 多个客户端可能共用同一个 UserId，回退会把
        /// 仍处于 MasterServer 阶段的连接误判成 GameServer 阶段（它就拿不到 230 了）。
        /// ★ 命中即**消费**（连同 Secret/UserId 两个键一起删）：授权是「一次性换乘票」，同一条
        ///   连接上的重发 Authenticate 靠 ctx.RoomGranted 认，不需要再查表；不删的话同一个
        ///   UserId 之后再开的新 socket 会被残留授权直接认成 GameServer 阶段，永远拿不到 230。
        /// </summary>
        static bool TryGetRoomGrantLocked(string secret, string userId, out RoomGrant grant)
        {
            grant = null;
            PurgeExpiredRoomGrantsLocked();

            if (!string.IsNullOrEmpty(secret))
            {
                if (!_roomGrants.TryGetValue(SecretGrantKey(secret), out grant) || grant == null) return false;
            }
            else if (!string.IsNullOrEmpty(userId))
            {
                if (!_roomGrants.TryGetValue(UserGrantKey(userId), out grant) || grant == null) return false;
            }
            else
            {
                return false;
            }

            ConsumeRoomGrantLocked(grant);
            return true;
        }

        /// <summary>把指向同一个授权对象的所有键（s: / u:）一起摘掉。调用方必须持有 _sync。</summary>
        static void ConsumeRoomGrantLocked(RoomGrant grant)
        {
            if (grant == null || _roomGrants.Count == 0) return;

            List<string> dead = null;
            foreach (var kv in _roomGrants)
            {
                if (!ReferenceEquals(kv.Value, grant)) continue;
                if (dead == null) dead = new List<string>();
                dead.Add(kv.Key);
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) _roomGrants.Remove(dead[i]);
        }

        static bool HasPeer(IPEndPoint ep)
        {
            lock (_sync) { return _peers.ContainsKey(ep); }
        }

        static void Touch(IPEndPoint ep)
        {
            lock (_sync)
            {
                PeerCtx ctx;
                if (_peers.TryGetValue(ep, out ctx)) ctx.LastSeenUtc = DateTime.UtcNow;
            }
        }

        static PeerCtx GetPeer(IPEndPoint ep, short peerId, int challenge)
        {
            lock (_sync) { return GetPeerLocked(ep, peerId, challenge); }
        }

        static PeerCtx GetPeerLocked(IPEndPoint ep, short peerId, int challenge)
        {
            PeerCtx ctx;
            if (!_peers.TryGetValue(ep, out ctx))
            {
                if (_peers.Count >= MaxPeers) EvictOldestLocked();
                ctx = new PeerCtx();
                ctx.Ep = ep;
                ctx.Seq = ++_peerSeq;
                _peers[ep] = ctx;
            }
            if (peerId > 0) ctx.PeerId = peerId;
            if (challenge != 0) ctx.Challenge = challenge;
            ctx.LastSeenUtc = DateTime.UtcNow;
            return ctx;
        }

        /// <summary>移除 peer：清 _peers / _seqByPeer / 半成品分片，维护房间号位与 MasterClient，并尽力广播 Leave。</summary>
        static void RemovePeer(IPEndPoint ep, string reason)
        {
            PeerCtx ctx;
            List<PeerCtx> others = null;
            List<PeerCtx> promo = null;
            string roomName = null;
            int leftActor = 0;
            int newMasterId = 0;

            lock (_sync)
            {
                if (!_peers.TryGetValue(ep, out ctx))
                {
                    _seqByPeer.Remove(ep);
                    DropFragmentsLocked(ep);
                    return;
                }
                _peers.Remove(ep);
                _seqByPeer.Remove(ep);
                DropFragmentsLocked(ep);

                roomName = ctx.RoomName;
                if (ctx.InRoom && ctx.ActorNr > 0)
                {
                    leftActor = ctx.ActorNr;
                    others = SnapshotRoomLocked(roomName, null);   // 走的人已从 _peers 里摘掉
                    LeaveRoomStateLocked(roomName, leftActor, out newMasterId, out promo);
                }
                ReleaseRoomActorLocked(ctx);
            }

            if (leftActor > 0 && others != null && others.Count > 0)
            {
                Log("peer " + ep + " 离开房间（" + reason + "），广播 Leave actorNr=" + leftActor +
                    " 给 " + others.Count + " 个成员");
                SendEventTo(others, EvLeave, BuildLeaveParameters(leftActor), null);
                if (newMasterId > 0) BroadcastMasterChanged(promo, newMasterId);
            }
            else
            {
                Log("peer " + ep + " 已移除（" + reason + "），剩余 " + PeerCount + " 个 peer");
            }
        }

        static List<PeerCtx> SnapshotOthersLocked(IPEndPoint except)
        {
            var list = new List<PeerCtx>();
            foreach (var kv in _peers)
            {
                if (kv.Key.Equals(except)) continue;
                if (!kv.Value.InRoom || kv.Value.ActorNr <= 0) continue;
                list.Add(kv.Value);
            }
            return list;
        }

        static void EvictOldestLocked()
        {
            IPEndPoint oldestEp = null;
            DateTime oldest = DateTime.MaxValue;
            foreach (var kv in _peers)
            {
                if (kv.Value.LastSeenUtc < oldest) { oldest = kv.Value.LastSeenUtc; oldestEp = kv.Key; }
            }
            if (oldestEp == null) return;

            PeerCtx drop = _peers[oldestEp];
            _peers.Remove(oldestEp);
            _seqByPeer.Remove(oldestEp);
            DropFragmentsLocked(oldestEp);
            // 房间号位 / MasterClient 必须跟着维护，否则被淘汰的房主会一直挂在 248 上
            if (drop.InRoom && drop.ActorNr > 0)
            {
                string rn = drop.RoomName;
                int newMasterId;
                List<PeerCtx> promo;
                LeaveRoomStateLocked(rn, drop.ActorNr, out newMasterId, out promo);
                ReleaseRoomActorLocked(drop);
                if (newMasterId > 0) BroadcastMasterChanged(promo, newMasterId);
            }
            Log("peer 数达到上限，" + oldestEp + " 被强制淘汰");
        }

        /// <summary>周期性淘汰空闲超过 IdleTimeoutMs 的 peer（防止 _peers / _seqByPeer / 房间成员无界增长）。</summary>
        static void EvictStalePeers()
        {
            List<IPEndPoint> stale = null;
            DateTime now = DateTime.UtcNow;

            lock (_sync)
            {
                PurgeExpiredRoomGrantsLocked();   // 授权也跟着每秒扫一遍，避免过期条一直挂在表里
                foreach (var kv in _peers)
                {
                    if ((now - kv.Value.LastSeenUtc).TotalMilliseconds < IdleTimeoutMs) continue;
                    if (stale == null) stale = new List<IPEndPoint>();
                    stale.Add(kv.Key);
                }
            }

            if (stale == null) return;

            for (int i = 0; i < stale.Count; i++)
            {
                PeerCtx ctx;
                lock (_sync) { _peers.TryGetValue(stale[i], out ctx); }
                if (ctx != null && ctx.PeerId > 0)
                {
                    // 尽力通知客户端：服务端主动断开
                    SendCommand(stale[i], ctx.PeerId, ctx.Challenge,
                                BuildCommand(CmdDisconnect, 0xFF, 1, NextSeq(stale[i], 0xFF), new byte[0]));
                }
                RemovePeer(stale[i], "空闲超过 " + (IdleTimeoutMs / 1000) + "s");
            }
        }

        // ================= Operation 分发 =================
        static void HandleOperation(IPEndPoint to, short peerId, int challenge, byte[] body)
        {
            OperationRequest req;
            try
            {
                using (var sbIn = new StreamBuffer(body))
                {
                    req = _proto.DeserializeOperationRequest(sbIn);
                }
            }
            catch (Exception e)
            {
                LogError("Operation 解析失败: " + e.Message + "  body=" + Hex(body));
                return;
            }

            byte op = req.OperationCode;
            Log("     >>> Operation opCode=" + op + " (" + OpName(op) + ") params=" + DumpParams(req.Parameters));

            switch (op)
            {
                case OpAuthenticate:
                    HandleAuthenticate(to, peerId, challenge, req);
                    break;

                case OpJoinLobby:
                    {
                        // 大厅响应：returnCode=0 + 空房间列表（222 必须是 Hashtable，客户端按 Hashtable 读）。
                        // 一个参数都不给时，部分 PUN 版本的 JoinLobby 回调会去取 222 → KeyNotFoundException。
                        Log("     加入大厅");
                        var prm = new Dictionary<byte, object>();
                        prm[PGameList] = new PhotonHashtable();
                        SendOperationResponse(to, peerId, challenge, op, 0, prm);
                        break;
                    }

                case OpLeaveLobby:
                    Log("     离开大厅");
                    SendOperationResponse(to, peerId, challenge, op, 0, null);
                    break;

                case OpCreateGame:
                case OpJoinGame:
                case OpJoinRandomGame:
                    HandleRoomOperation(to, peerId, challenge, op, req);
                    break;

                case OpGetGameList:
                    {
                        var prm = new Dictionary<byte, object>();
                        prm[PGameList] = BuildGameList();
                        SendOperationResponse(to, peerId, challenge, op, 0, prm);
                        break;
                    }

                case OpLeave:
                    {
                        PeerCtx ctxLeave = GetPeer(to, peerId, challenge);
                        List<PeerCtx> others = null;
                        List<PeerCtx> promo = null;
                        int leaveActor = 0;
                        int newMasterId = 0;
                        int purged = 0;
                        lock (_sync)
                        {
                            if (ctxLeave.InRoom && ctxLeave.ActorNr > 0)
                            {
                                leaveActor = ctxLeave.ActorNr;
                                string rn = ctxLeave.RoomName;
                                // ★ 先回收号位再算「谁是下一个 master」：FindLowestActorLocked 遍历的是
                                //   InRoom 的 peer，走的人还挂在 _peers 里，不先摘掉就会把自己抬成新房主。
                                ReleaseRoomActorLocked(ctxLeave);
                                others = SnapshotRoomLocked(rn, null);
                                purged = LeaveRoomStateLocked(rn, leaveActor, out newMasterId, out promo);
                            }
                            else
                            {
                                ReleaseRoomActorLocked(ctxLeave);
                            }
                        }

                        SendOperationResponse(to, peerId, challenge, op, 0, null);

                        if (leaveActor > 0 && others != null && others.Count > 0)
                        {
                            Log("OpLeave：actorNr=" + leaveActor + " 离房 → 广播 EvLeave(254) 给 " +
                                others.Count + " 个成员（清缓存 " + purged + " 条）");
                            SendEventTo(others, EvLeave, BuildLeaveParameters(leaveActor), null);
                            if (newMasterId > 0) BroadcastMasterChanged(promo, newMasterId);
                        }
                        else if (leaveActor > 0)
                        {
                            Log("OpLeave：actorNr=" + leaveActor + " 离房，房间已无其他成员 → 回收房间状态");
                        }
                        break;
                    }

                case OpGetRegions:
                    {
                        // 客户端把 210 / 230 当 string[] 读，且要求两者非 null 且等长，否则直接报错
                        var prm = new Dictionary<byte, object>();
                        prm[PRegionList] = new string[] { "cn" };
                        prm[PAddressList] = new string[] { AdvertiseAddress(to) };
                        SendOperationResponse(to, peerId, challenge, op, 0, prm);
                        break;
                    }

                case OpSetProperties:
                    {
                        PeerCtx ctxProp = GetPeer(to, peerId, challenge);
                        PhotonHashtable props = null;
                        int targetActor = 0;
                        bool broadcast = true;
                        if (req.Parameters != null)
                        {
                            object v;
                            if (req.Parameters.TryGetValue(PProperties, out v) && v is PhotonHashtable)
                                props = (PhotonHashtable)v;
                            if (req.Parameters.TryGetValue(PActorNr, out v) && v != null)
                                targetActor = Convert.ToInt32(v);
                            if (req.Parameters.TryGetValue(PBroadcast, out v) && v is bool)
                                broadcast = (bool)v;
                        }

                        List<PeerCtx> targets = null;
                        lock (_sync)
                        {
                            if (props != null)
                            {
                                if (targetActor <= 0 && !string.IsNullOrEmpty(ctxProp.RoomName))
                                {
                                    // ★ per-room 房间属性：不再写全局 _roomProps
                                    RoomState propRoom = GetOrCreateRoomLocked(ctxProp.RoomName);
                                    // 走 CopyEntries 的双路枚举（真 DLL 是 DictionaryEntry，桩是 KeyValuePair），
                                    // 直接 foreach (DictionaryEntry ...) 会在 stubcheck 上 CS0030。
                                    CopyEntries(props, propRoom.Props);
                                }
                                else if (targetActor > 0 && props.ContainsKey((byte)255))
                                {
                                    string pn = props[(byte)255] as string;
                                    if (!string.IsNullOrEmpty(pn))
                                    {
                                        foreach (var kv in _peers)
                                        {
                                            if (kv.Value.ActorNr == targetActor) { kv.Value.Name = pn; break; }
                                        }
                                    }
                                }
                            }
                            if (broadcast && props != null)
                                targets = SnapshotRoomLocked(ctxProp.RoomName, null);   // 包含发送者自己！
                        }

                        SendOperationResponse(to, peerId, challenge, op, 0, null);

                        if (targets != null && targets.Count > 0 && props != null)
                        {
                            var evPrm = new Dictionary<byte, object>();
                            evPrm[PActorNr] = ctxProp.ActorNr;          // 254: 发起者
                            evPrm[PTargetActorNr] = targetActor;        // 253: 0=房间属性, >0=玩家属性
                            evPrm[PProperties] = CloneHashtable(props); // 251: 变更表
                            int sent = SendEventTo(targets, EvPropertiesChanged, evPrm, null);
                            Log("     SetProperties target=" + targetActor + " keys=" + props.Count +
                                " → 广播 EvPropertiesChanged(253) 给 " + sent + " 个 peer（含自己）");
                        }
                        break;
                    }

                case OpGetProperties:
                    SendOperationResponse(to, peerId, challenge, op, 0, null);
                    break;

                case OpFindFriends:
                    {
                        var prm = new Dictionary<byte, object>();
                        prm[1] = new bool[0];
                        prm[2] = new string[0];
                        SendOperationResponse(to, peerId, challenge, op, 0, prm);
                        break;
                    }

                case OpRaiseEvent:
                    {
                        byte code = 0;
                        object data = null;
                        byte group = 0;
                        byte receiverGroup = 0; // 0=Others, 1=All, 2=MasterClient
                        byte cache = 0;         // 247 = Cache 策略
                        int[] targetActors = null;
                        if (req.Parameters != null)
                        {
                            if (req.Parameters.ContainsKey(PEventCode)) code = Convert.ToByte(req.Parameters[PEventCode]);
                            if (req.Parameters.ContainsKey(PEventData)) data = req.Parameters[PEventData];
                            if (req.Parameters.ContainsKey(PGroupId)) group = Convert.ToByte(req.Parameters[PGroupId]);
                            if (req.Parameters.ContainsKey(PReceiverGroup)) receiverGroup = Convert.ToByte(req.Parameters[PReceiverGroup]);
                            if (req.Parameters.ContainsKey(PCache)) cache = Convert.ToByte(req.Parameters[PCache]);
                            object al;
                            if (req.Parameters.TryGetValue(PActorList, out al) && al is int[]) targetActors = (int[])al;
                        }

                        PeerCtx ctxEv = GetPeer(to, peerId, challenge);
                        var prm = new Dictionary<byte, object>();
                        if (data != null) prm[PEventData] = data;
                        prm[PActorNr] = ctxEv.ActorNr;
                        if (group != 0) prm[PGroupId] = group;

                        List<PeerCtx> targets;
                        lock (_sync)
                        {
                            if (targetActors != null && targetActors.Length > 0)
                            {
                                targets = new List<PeerCtx>();
                                foreach (var kv in _peers)
                                {
                                    if (!kv.Value.InRoom || kv.Value.ActorNr <= 0) continue;
                                    for (int ti = 0; ti < targetActors.Length; ti++)
                                    {
                                        if (kv.Value.ActorNr == targetActors[ti]) { targets.Add(kv.Value); break; }
                                    }
                                }
                            }
                            else if (receiverGroup == 1) // All
                            {
                                targets = SnapshotRoomLocked(ctxEv.RoomName, null);
                            }
                            else if (receiverGroup == 2) // MasterClient (lowest ActorNr in room)
                            {
                                PeerCtx master = null;
                                foreach (var kv in _peers)
                                {
                                    PeerCtx p = kv.Value;
                                    if (!p.InRoom || p.ActorNr <= 0) continue;
                                    if (!string.IsNullOrEmpty(ctxEv.RoomName) && p.RoomName != ctxEv.RoomName) continue;
                                    if (master == null || p.ActorNr < master.ActorNr) master = p;
                                }
                                targets = new List<PeerCtx>();
                                if (master != null) targets.Add(master);
                            }
                            else // 0 = Others
                            {
                                targets = SnapshotRoomLocked(ctxEv.RoomName, to);
                            }
                        }
                        int sent = SendEventTo(targets, code, prm, null);
                        Log("     RaiseEvent code=" + code + " rg=" + receiverGroup + " from actorNr=" + ctxEv.ActorNr +
                            " -> 广播给 " + sent + " 个 peer");

                        // ★ Cache 策略（247）：不处理时后进房的玩家永远拿不到在他之前生成的物体。
                        //   4/5 = 写进房间缓存（5 为全局缓存，不随 actor 离场丢弃）
                        //   6   = 按 code/data 删缓存；7 = 清掉「已不在房间」的 actor 的缓存
                        if (cache != CacheNone)
                        {
                            lock (_sync)
                            {
                                RoomState evRoom = FindRoomLocked(ctxEv.RoomName);
                                if (evRoom != null)
                                {
                                    if (cache == CacheAddToRoom || cache == CacheAddToRoomGlobal)
                                    {
                                        var cev = new CachedEvent();
                                        cev.Global = cache == CacheAddToRoomGlobal;
                                        cev.ActorNr = cev.Global ? 0 : ctxEv.ActorNr;
                                        cev.Code = code;
                                        cev.Data = data;
                                        cev.Group = group;
                                        CacheEventLocked(evRoom, cev);
                                    }
                                    else if (cache == CacheRemoveFromRoom)
                                    {
                                        RemoveCachedEventsLocked(evRoom, code, data, 0);
                                    }
                                    else if (cache == CacheRemoveForActorsLeft)
                                    {
                                        RemoveCachedEventsForActorsLeftLocked(evRoom);
                                    }
                                }
                            }
                        }
                        break;
                    }

                default:
                    Log("     未处理的操作，回 returnCode=0 空参数");
                    SendOperationResponse(to, peerId, challenge, op, 0, null);
                    break;
            }
        }

        // ================= Authenticate（核心修正点）=================
        static void HandleAuthenticate(IPEndPoint to, short peerId, int challenge, OperationRequest req)
        {
            PeerCtx ctx;
            lock (_sync)
            {
                ctx = GetPeerLocked(to, peerId, challenge);
                ctx.AuthCount++;
                // ★ 这里不再分配 ActorNr：号位是「房间内」概念，全局计数器已删除（见 AllocateRoomActorLocked）。
                //   NameServer / MasterServer 阶段没有房间，ActorNr 保持 0，等 GameServer 阶段拿到房间授权再补齐。
                // ★ Secret / UserId / Name 的兜底改用连接序号 _peerSeq：ActorNr 会随房间变化，不能拿来派生身份。
                if (string.IsNullOrEmpty(ctx.Token)) ctx.Token = "lan_token_" + (++_tokenSeq);
                if (string.IsNullOrEmpty(ctx.UserId)) ctx.UserId = "lan_user_" + ctx.Seq;
                if (string.IsNullOrEmpty(ctx.Name)) ctx.Name = "Inmate" + ctx.Seq;
            }

            Dictionary<byte, object> p = req.Parameters;
            bool hasUserId = p != null && p.ContainsKey(PUserId);

            if (p != null)
            {
                object v;
                if (p.TryGetValue(PUserId, out v) && v is string && ((string)v).Length > 0) ctx.UserId = (string)v;
                if (p.TryGetValue(PNickName, out v) && v is string && ((string)v).Length > 0) ctx.Name = (string)v;
                if (string.IsNullOrEmpty(ctx.Name) && p.TryGetValue(PPlayerName, out v) &&
                    v is string && ((string)v).Length > 0) ctx.Name = (string)v;
            }
            if (string.IsNullOrEmpty(ctx.Name)) ctx.Name = "Inmate" + ctx.Seq;

            // ★ 跨 socket 认领：客户端在 GameServer 的新 socket 上重发 Authenticate 时会带回
            //   221(Secret) / 225(UserId)。命中 MasterServer 阶段登记的授权，这条新连接就是
            //   GameServer 阶段的连接 —— 否则它会被当成仍在 MasterServer，又收一次 230 → 无限重连。
            string reqSecret = null;
            if (p != null)
            {
                object sv;
                if (p.TryGetValue(PSecret, out sv) && sv is string && ((string)sv).Length > 0) reqSecret = (string)sv;
            }

            AuthStage stage;
            if (!hasUserId && string.IsNullOrEmpty(reqSecret))
            {
                // 既没有 225 也没有 221 = NameServer 的首次认证（全新 AuthValues，无 token）。
                // 这里绝不能消费授权，否则会跳过 230 下发，客户端永远到不了 MasterServer。
                stage = AuthStage.NameServer;
            }
            else
            {
                bool inherited;
                RoomGrant grant;
                lock (_sync)
                {
                    inherited = TryGetRoomGrantLocked(reqSecret, ctx.UserId, out grant);
                    if (inherited)
                    {
                        // ★ 关键：把「已在 GameServer 阶段」绑到这条新连接上，
                        //   随后该 socket 上的 227/226 才会走 GameServer 分支。
                        ctx.RoomGranted = true;
                        if (!string.IsNullOrEmpty(grant.RoomName)) ctx.RoomName = grant.RoomName;
                        if (!string.IsNullOrEmpty(reqSecret)) ctx.Token = reqSecret;   // 沿用同一身份
                    }
                }

                if (inherited)
                {
                    Log("       [授权] 按 " + (string.IsNullOrEmpty(reqSecret) ? "225(UserId)" : "221(Secret)") +
                        " 命中房间授权 → 本连接升级为 GameServer 阶段，room=\"" + ctx.RoomName + "\"");
                }

                stage = ctx.RoomGranted ? AuthStage.GameServer : AuthStage.MasterServer;
            }

            var prm = new Dictionary<byte, object>();
            prm[PSecret] = ctx.Token;      // 221：客户端缓存为 AuthValues.Token / tokenCache
            prm[PUserId] = ctx.UserId;     // 225
            prm[PNickName] = ctx.Name;     // 202

            switch (stage)
            {
                case AuthStage.NameServer:
                    // ★ 必须给 230：客户端 get_Item 直取，缺 key 抛 KeyNotFoundException → 卡住并重发 Authenticate
                    prm[PAddress] = AdvertiseAddress(to);
                    Log("       [阶段] NameServer → 回 230=" + prm[PAddress] + "（下一跳 MasterServer）");
                    break;

                case AuthStage.MasterServer:
                    // MasterServer 分支不读 230（回了也没用），只回 UserId / NickName / Token
                    Log("       [阶段] MasterServer → 回 225=" + ctx.UserId + " / 202=" + ctx.Name);
                    break;

                case AuthStage.GameServer:
                    // ★ GameServer 阶段这条连接已经在房间里（授权里有 RoomName），这里按「本房间」补号位：
                    //   房主（CreatorToken 命中）钉在 1，其余成员 2,3,4…，254 才有正确值。
                    //   房间状态一定已在 MasterServer 阶段建好，所以这里只用 FindRoom，绝不新建空房间。
                    lock (_sync)
                    {
                        RoomState authRoom = FindRoomLocked(ctx.RoomName);
                        if (authRoom != null)
                        {
                            if (IsCreatorLocked(authRoom, ctx))
                                ClaimCreatorSlotLocked(authRoom, ctx);
                            else
                                ResolveRoomActorLocked(ctx, authRoom);
                        }
                    }
                    prm[PActorNr] = ctx.ActorNr;                    // 254（int）
                    prm[PPlayerName] = ctx.Name;                     // 255（Auth 分支不读，留作对齐）
                    prm[PPlayerProperties] = BuildPlayerProperties(ctx.RoomName);   // 249
                    prm[PActorList] = BuildActorList(ctx.RoomName, ctx.ActorNr);    // 252（必须是 int[]）
                    Log("       [阶段] GameServer → 回 254=" + ctx.ActorNr + " 202=" + ctx.Name +
                        "（不回 230 / 不回 192）");
                    break;
            }

            Log("     认证通过：" + ctx.Name + " actorNr=" + ctx.ActorNr +
                " stage=" + stage + " auth#" + ctx.AuthCount + "（在线 " + PeerCount + "）");
            SendOperationResponse(to, peerId, challenge, OpAuthenticate, 0, prm);
        }

        /// <summary>
        /// EvJoin(255) 必须同时发给房间内所有成员（包含刚建房/入房的发送者自己！）。
        /// 实测 Assembly-CSharp.dll NetworkingPeer::OnEvent(255) IL_0647..IL_06A3：
        /// 客户端只有收到 actorNr == LocalPlayer.ID 的 EvJoin(255)（带 252=int[] actorList），
        /// 才会触发 SendMonoMessage(OnJoinedRoom)，否则一直卡在「正在创建游戏」直到 10s 超时！
        /// </summary>
        static void AnnounceJoin(PeerCtx ctx, IPEndPoint to)
        {
            if (ctx == null || ctx.ActorNr <= 0) return;

            List<PeerCtx> allInRoom;
            int[] actorList;
            string name;
            lock (_sync)
            {
                if (ctx.JoinAnnounced) return;
                allInRoom = SnapshotRoomLocked(ctx.RoomName, null);   // 包含自己！
                if (allInRoom.Count == 0) allInRoom.Add(ctx);
                ctx.JoinAnnounced = true;
                name = ctx.Name ?? ("Inmate" + ctx.ActorNr);
            }
            actorList = BuildActorList(ctx.RoomName, ctx.ActorNr);

            var props = new PhotonHashtable();
            props[(byte)255] = name;

            var joinPrm = new Dictionary<byte, object>();
            joinPrm[PActorNr] = ctx.ActorNr;          // 254 (int)
            joinPrm[PActorList] = actorList;          // 252 (int[] — IL_0659 强转 int[])
            joinPrm[PPlayerProperties] = props;       // 249 (Hashtable)
            int sent = SendEventTo(allInRoom, EvJoin, joinPrm, null);
            Log("     广播 EvJoin(255) actorNr=" + ctx.ActorNr + " actors=" + actorList.Length +
                " → 发给 " + sent + " 个 peer（含自己，触发 OnJoinedRoom）");

            ReplayRoomCache(ctx);
        }

        /// <summary>
        /// 把房间缓存里的事件补发给刚入房的 peer（Cache=4/5 记录的那些）。
        /// PUN 的 AddToRoomCache 语义就是「后进房的人也要看到」，所以只发给新人，不重播给老成员。
        /// </summary>
        static void ReplayRoomCache(PeerCtx joiner)
        {
            if (joiner == null || joiner.ActorNr <= 0) return;

            List<CachedEvent> snapshot = null;
            lock (_sync)
            {
                RoomState room = FindRoomLocked(joiner.RoomName);
                if (room != null && room.EventCache.Count > 0) snapshot = new List<CachedEvent>(room.EventCache);
            }
            if (snapshot == null || snapshot.Count == 0) return;

            var only = new List<PeerCtx>();
            only.Add(joiner);

            int replayed = 0;
            for (int i = 0; i < snapshot.Count; i++)
            {
                CachedEvent cev = snapshot[i];
                if (cev == null) continue;
                var prm = new Dictionary<byte, object>();
                if (cev.Data != null) prm[PEventData] = cev.Data;
                prm[PActorNr] = cev.ActorNr > 0 ? cev.ActorNr : joiner.ActorNr;
                if (cev.Group != 0) prm[PGroupId] = cev.Group;
                replayed += SendEventTo(only, cev.Code, prm, null);
            }
            Log("     房间缓存重放：给 actorNr=" + joiner.ActorNr + " 补发 " + replayed + " 个事件");
        }

        // ================= 建房 / 入房 =================
        static void HandleRoomOperation(IPEndPoint to, short peerId, int challenge, byte op, OperationRequest req)
        {
            PeerCtx ctx = GetPeer(to, peerId, challenge);

            // 建房/入房请求里的 255 = 房间名（CreateGame 一定带，JoinGame 也带）
            string reqRoomName = null;
            if (req.Parameters != null && req.Parameters.ContainsKey(PRoomName))
            {
                object rn = req.Parameters[PRoomName];
                if (rn is string && ((string)rn).Length > 0) reqRoomName = (string)rn;
            }

            bool masterStage;
            string roomName;
            lock (_sync)
            {
                if (!string.IsNullOrEmpty(reqRoomName)) ctx.RoomName = reqRoomName;
                if (string.IsNullOrEmpty(ctx.RoomName)) ctx.RoomName = "lan";

                masterStage = !ctx.RoomGranted;
                ctx.RoomGranted = true;
                roomName = ctx.RoomName;

                if (masterStage)
                {
                    // ★ MasterServer 阶段：把房间授权按 Secret / UserId 记下来。
                    //   客户端马上会断开这条 socket，换一个新端口重连到 230 里的 GameServer 地址；
                    //   新连接就是靠这份授权把自己认成 GameServer 阶段的。
                    // ★ 同时把「谁建的房」钉在房间状态上（CreatorToken）：房主在 GameServer 阶段
                    //   靠它拿回 1 号位，别的人一律从 2 起。旧代码没有这层，房主和外人会互相抢占 1。
                    RoomState masterRoom = GetOrCreateRoomLocked(roomName);
                    if (op == OpCreateGame && string.IsNullOrEmpty(masterRoom.CreatorToken))
                        masterRoom.CreatorToken = ctx.Token;
                    if (op == OpCreateGame && string.IsNullOrEmpty(masterRoom.CreatorUserId))
                        masterRoom.CreatorUserId = ctx.UserId;
                    RecordRoomGrantLocked(ctx, roomName);
                }
                else
                {
                    // ★ GameServer 阶段才是真正入房：EvJoin / EvLeave / OpRaiseEvent 都以它为准。
                    //   MasterServer 阶段那条 socket 建完房立刻被客户端关闭，标记 InRoom 会往外广播
                    //   一条莫名其妙的 Leave。号位也在这里补齐（幂等，Authenticate 已经发过就拿同一个）。
                    RoomState room = GetOrCreateRoomLocked(roomName);
                    if (IsCreatorLocked(room, ctx))
                        ClaimCreatorSlotLocked(room, ctx);
                    else
                        ResolveRoomActorLocked(ctx, room);
                    ctx.InRoom = true;
                }
            }

            PhotonHashtable reqGameProps = null;
            PhotonHashtable reqPlayerProps = null;
            if (req.Parameters != null)
            {
                object gp;
                if (req.Parameters.TryGetValue(PGameProperties, out gp) && gp is PhotonHashtable)
                    reqGameProps = (PhotonHashtable)gp;
                object pp;
                if (req.Parameters.TryGetValue(PPlayerProperties, out pp) && pp is PhotonHashtable)
                    reqPlayerProps = (PhotonHashtable)pp;
            }

            PhotonHashtable mergedGameProps = null;
            lock (_sync)
            {
                if (reqPlayerProps != null && reqPlayerProps.ContainsKey((byte)255))
                {
                    string pn = reqPlayerProps[(byte)255] as string;
                    if (!string.IsNullOrEmpty(pn)) ctx.Name = pn;
                }

                if (!masterStage)
                {
                    // ★ 房间属性挂在 RoomState 上（per-room）：旧的全局 _roomProps 会让 A 房间的属性
                    //   出现在 B 房间，GetGameList 还会把没人的房间列出来。
                    RoomState propRoom = GetOrCreateRoomLocked(roomName);
                    if (reqGameProps != null)
                    {
                        CopyEntries(reqGameProps, propRoom.Props);
                    }
                    mergedGameProps = CloneHashtable(propRoom.Props);
                }
            }

            var prm = new Dictionary<byte, object>();
            prm[PActorList] = BuildActorList(roomName, ctx.ActorNr);      // 252 (int[] — GameEnteredOnGameServer 强转 int[])
            prm[PPlayerProperties] = BuildPlayerProperties(roomName);     // 249 (Hashtable: actorNr -> props)

            if (masterStage)
            {
                // ★ 254(ActorNr) 只在 GameServer 阶段给：MasterServer 阶段这条 socket 根本没有号位
                //   （ActorNr 恒为 0），塞一个 254=0 出去既自相矛盾，也会让「按有没有 254 判断阶段」
                //   的客户端/测试误判成已经入房。
                // ★ MasterServer 阶段的 227/225/226 用 get_Item 读 255(string RoomName) 与 230(下一跳 GameServer)
                prm[PRoomName] = roomName;
                prm[PAddress] = AdvertiseAddress(to);
                Log("     " + OpName(op) + "（MasterServer 阶段）→ 回 255=\"" + roomName +
                    "\" 230=" + prm[PAddress] +
                    " 252(int[]) 249(props)（不回 254，已登记房间授权）");
            }
            else
            {
                // ★ GameServer 阶段：PUN 的 NetworkingPeer.GameEnteredOnGameServer 读 254(int)、252(int[])、
                //   249(Hashtable actorNr->props)、248(Hashtable gameProps)
                prm[PActorNr] = ctx.ActorNr;                              // 254 (int)
                prm[PGameProperties] = mergedGameProps != null ? mergedGameProps : new PhotonHashtable();
                Log("     " + OpName(op) + "（GameServer 阶段）→ 回 254=" + ctx.ActorNr +
                    " 252(int[]) 249(props) 248(gameProps=" + ((PhotonHashtable)prm[PGameProperties]).Count +
                    ") room=\"" + roomName + "\"");
            }

            SendOperationResponse(to, peerId, challenge, op, 0, prm);

            if (!masterStage) AnnounceJoin(ctx, to);
        }

        static Dictionary<byte, object> BuildLeaveParameters(int actorNr)
        {
            var prm = new Dictionary<byte, object>();
            prm[PActorNr] = actorNr;
            return prm;
        }

        /// <summary>房间内所有活跃 actor 编号数组。
        /// PUN 的 NetworkingPeer.GameEnteredOnGameServer 会用 (int[])Parameters[252] 强转！</summary>
        static int[] BuildActorList(string roomName, int includeActorNr)
        {
            var list = new List<int>();
            if (includeActorNr > 0) list.Add(includeActorNr);
            lock (_sync)
            {
                foreach (var kv in _peers)
                {
                    PeerCtx p = kv.Value;
                    if (p.ActorNr <= 0) continue;
                    if (!p.InRoom) continue;
                    if (!string.IsNullOrEmpty(roomName) && !string.IsNullOrEmpty(p.RoomName) && p.RoomName != roomName)
                        continue;
                    if (!list.Contains(p.ActorNr)) list.Add(p.ActorNr);
                }
            }
            return list.ToArray();
        }

        /// <summary>房间内各 actor 的属性表：Hashtable{ (int)actorNr -> Hashtable{ (byte)255 -> Name } }。</summary>
        static PhotonHashtable BuildPlayerProperties(string roomName)
        {
            var table = new PhotonHashtable();
            lock (_sync)
            {
                foreach (var kv in _peers)
                {
                    PeerCtx p = kv.Value;
                    if (p.ActorNr <= 0) continue;
                    if (!p.InRoom) continue;
                    if (!string.IsNullOrEmpty(roomName) && !string.IsNullOrEmpty(p.RoomName) && p.RoomName != roomName)
                        continue;
                    var props = new PhotonHashtable();
                    props[(byte)255] = p.Name ?? ("Inmate" + p.ActorNr);
                    table[p.ActorNr] = props;
                }
            }
            return table;
        }

        static PhotonHashtable BuildGameList()
        {
            var games = new PhotonHashtable();
            lock (_sync)
            {
                foreach (var kv in _rooms)
                {
                    RoomState room = kv.Value;
                    if (room == null) continue;
                    int count = CountRoomMembersLocked(room.Name);
                    if (count <= 0) continue;                      // 空房间不列（旧代码靠 _roomProps 会残留）
                    var info = CloneHashtable(room.Props);
                    info[(byte)252] = (byte)Math.Min(count, 255);  // PlayerCount
                    games[room.Name] = info;
                }
            }
            return games;
        }

        static List<PeerCtx> SnapshotRoomLocked(string roomName, IPEndPoint except)
        {
            var list = new List<PeerCtx>();
            foreach (var kv in _peers)
            {
                if (except != null && kv.Key.Equals(except)) continue;
                PeerCtx p = kv.Value;
                if (p.ActorNr <= 0 || !p.InRoom) continue;
                if (!string.IsNullOrEmpty(roomName) && !string.IsNullOrEmpty(p.RoomName) && p.RoomName != roomName)
                    continue;
                list.Add(p);
            }
            return list;
        }

        /// <summary>房间空了出来就整体回收（属性 / 缓存 / ActorNr 序列一起丢掉）。调用方必须持有 _sync。</summary>
        static void CleanupEmptyRoomLocked(string roomName)
        {
            RemoveRoomLocked(roomName);
        }

        static PhotonHashtable CloneHashtable(PhotonHashtable src)
        {
            var dst = new PhotonHashtable();
            CopyEntries(src, dst);
            return dst;
        }

        // 枚举 PhotonHashtable 的键值对并整体拷贝。
        // 为什么要两条路：PhotonHashtable 的真实类型是 ExitGames.Client.Photon.Hashtable。
        //   - 真实 Photon3Unity3D.dll 里它的枚举元素是 DictionaryEntry（走非泛型 IDictionary）；
        //   - 离线校验（stubcheck\ExitGamesPhotonStubs.cs）的桩是 Dictionary<object,object> 子类，
        //     枚举元素是 KeyValuePair<object,object>。
        // 直接写 foreach (DictionaryEntry de in src) 在桩上会 CS0030，直接写 var kv 在真 DLL 上又不保证，
        // 所以按运行时实际实现的接口分派，两边都能编译、都能跑。
        static void CopyEntries(PhotonHashtable src, PhotonHashtable dst)
        {
            if (src == null || dst == null) return;

            var idict = src as System.Collections.IDictionary;
            if (idict != null)
            {
                foreach (System.Collections.DictionaryEntry de in idict) dst[de.Key] = de.Value;
                return;
            }

            var generic = src as System.Collections.Generic.IEnumerable<KeyValuePair<object, object>>;
            if (generic != null)
            {
                foreach (var kv in generic) dst[kv.Key] = kv.Value;
            }
        }

        // ================= 事件广播 =================
        static int SendEventTo(List<PeerCtx> targets, byte code, Dictionary<byte, object> prm, IPEndPoint except)
        {
            if (targets == null || targets.Count == 0) return 0;

            var ev = new EventData();
            ev.Code = code;
            ev.Parameters = prm != null ? prm : new Dictionary<byte, object>();

            byte[] bodyBytes;
            using (var sb = new StreamBuffer())
            {
                _proto.SerializeEventData(sb, ev, false);
                bodyBytes = sb.ToArray();
            }

            byte[] payload = new byte[2 + bodyBytes.Length];
            payload[0] = 0xF3;
            payload[1] = MsgEvent;
            Buffer.BlockCopy(bodyBytes, 0, payload, 2, bodyBytes.Length);

            int sent = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                PeerCtx ctx = targets[i];
                if (ctx.PeerId <= 0) continue;
                if (except != null && ctx.Ep.Equals(except)) continue;
                SendPayloadReliable(ctx.Ep, ctx.PeerId, ctx.Challenge, payload);
                sent++;
            }
            return sent;
        }

        // ================= 发送 =================

        /// <summary>
        /// ENet `CT_ACK` 必须是 **20 字节**（实测客户端真实 ACK 包：UDP 12B 包头 + 20B 命令 = 32B）。
        /// 形态：
        ///   [0]      CmdAck (1)
        ///   [1]      channel
        ///   [2]      0            flags（ACK 永不可靠）
        ///   [3]      4            reserved（与 Photon3Unity3D 的 NCommand ack 头一致）
        ///   [4..7]   20           size = 12B 头 + 8B ACK 负载
        ///   [8..11]  0            reliableSeq（ACK 自身不带可靠序号）
        ///   [12..15] ackReceivedReliableSequenceNumber = 被确认命令的 seq
        ///   [16..19] ackReceivedSentTime                = 被确认包包头的 serverSentTime
        ///
        /// ★ 之前这里发的是 12 字节（size=12、无负载），客户端 EnetPeer 按 size 跳字节，
        ///   于是每个 ACK 都被静默丢弃 → CONNECT 每 300ms 重传 → 会话永远握不上手。
        /// </summary>
        static byte[] BuildAckCommand(byte channel, int ackedSeq, int ackedSentTime)
        {
            byte[] cmd = new byte[20];
            int p = 0;
            cmd[p++] = CmdAck;
            cmd[p++] = channel;
            cmd[p++] = 0;                        // flags
            cmd[p++] = 4;                        // reserved
            WriteI32(cmd, ref p, 20);            // size = 头 + 负载
            WriteI32(cmd, ref p, 0);             // reliableSeq
            WriteI32(cmd, ref p, ackedSeq);
            WriteI32(cmd, ref p, ackedSentTime);
            return cmd;
        }

        /// <param name="pktTime">被确认 UDP 包包头的 serverSentTime（客户端用它算 RTT，必须原样回传）。</param>
        static void SendAck(IPEndPoint to, short peerId, int challenge, byte channel, int seq, int pktTime)
        {
            byte[] cmd = BuildAckCommand(channel, seq, pktTime);
            SendCommand(to, peerId, challenge, cmd);
        }

        static void SendVerify(IPEndPoint to, short peerId, int challenge)
        {
            // VERIFY_CONNECT：先把 challenge 回传，客户端据此确认链路
            byte[] body = BE(challenge);
            byte[] cmd = BuildCommand(CmdVerifyConnect, 0xFF, 1, NextSeq(to, 0xFF), body);
            SendCommand(to, peerId, challenge, cmd);
        }

        static void SendMessage(IPEndPoint to, short peerId, int challenge, byte msgType, byte[] body, bool reliable)
        {
            byte[] payload = new byte[2 + body.Length];
            payload[0] = 0xF3;
            payload[1] = msgType;
            Buffer.BlockCopy(body, 0, payload, 2, body.Length);
            if (reliable) { SendPayloadReliable(to, peerId, challenge, payload); return; }

            byte[] cmd = BuildCommand(CmdSendUnreliable, 0, 0, NextSeq(to, 0), payload);
            SendCommand(to, peerId, challenge, cmd);
        }

        /// <summary>
        /// 发一整条消息体：超过 MaxFragmentPayload 自动切成 CMD_SEND_FRAGMENT(8)。
        /// ★ ENET 的 MTU 让 &gt;1150B 的包根本装不进一个 UDP 数据报；真实客户端（Photon3Unity3D 的
        ///   ClientPeer）收到 8 号命令会自己按 startSeqNum/fragCount/fragNum/fragOffset 重组。
        ///   之前事件 / 操作响应一律用 CmdSendReliable 单包直发：2500B 的负载照样写进一个包，
        ///   线下回环能收，真实链路会被 IP 分片或直接丢，而且接收端永远不走重组路径。
        /// </summary>
        static void SendPayloadReliable(IPEndPoint to, short peerId, int challenge, byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;

            if (payload.Length <= MaxFragmentPayload)
            {
                SendCommand(to, peerId, challenge,
                            BuildCommand(CmdSendReliable, 0, 1, NextSeq(to, 0), payload));
                return;
            }

            int count = (payload.Length + MaxFragmentPayload - 1) / MaxFragmentPayload;
            if (count > MaxFragmentCount)
            {
                Log("     负载 " + payload.Length + "B 需要 " + count + " 片，超过上限 " +
                    MaxFragmentCount + " 片，丢弃");
                return;
            }

            int startSeq = NextSeq(to, 0);          // 首片序号 = startSeqNum（接收端按它归组）
            for (int i = 0; i < count; i++)
            {
                int off = i * MaxFragmentPayload;
                int len = Math.Min(MaxFragmentPayload, payload.Length - off);
                byte[] cmd = new byte[32 + len];
                int p = 0;
                cmd[p++] = CmdSendFragment;
                cmd[p++] = 0;                                    // channel
                cmd[p++] = 1;                                    // flags：reliable（接收端必须回 ACK）
                cmd[p++] = 0;                                    // reserved
                WriteI32(cmd, ref p, 32 + len);                  // size = 32B 分片头 + 负载
                WriteI32(cmd, ref p, i == 0 ? startSeq : NextSeq(to, 0));   // 本片自身的可靠序号
                WriteI32(cmd, ref p, startSeq);                  // startSeqNum
                WriteI32(cmd, ref p, count);                     // fragCount
                WriteI32(cmd, ref p, i);                         // fragNum
                WriteI32(cmd, ref p, payload.Length);            // totalLen
                WriteI32(cmd, ref p, off);                       // fragOffset
                Buffer.BlockCopy(payload, off, cmd, 32, len);
                SendCommand(to, peerId, challenge, cmd);
            }
        }

        /// <summary>内部操作（Ping / InitEncryption）的响应，走 msgType=7。</summary>
        static void SendInternalResponse(IPEndPoint to, short peerId, int challenge, byte opCode,
                                         Dictionary<byte, object> prm)
        {
            var resp = new OperationResponse();
            resp.OperationCode = opCode;
            resp.ReturnCode = 0;
            resp.DebugMessage = null;
            resp.Parameters = prm != null ? prm : new Dictionary<byte, object>();

            byte[] bodyBytes;
            using (var sbOut = new StreamBuffer())
            {
                _proto.SerializeOperationResponse(sbOut, resp, false);
                bodyBytes = sbOut.ToArray();
            }
            SendMessage(to, peerId, challenge, MsgInternalOperationResponse, bodyBytes, true);
        }

        static void SendOperationResponse(IPEndPoint to, short peerId, int challenge,
                                          byte opCode, short returnCode, Dictionary<byte, object> prm)
        {
            var resp = new OperationResponse();
            resp.OperationCode = opCode;
            resp.ReturnCode = returnCode;
            resp.DebugMessage = null;
            resp.Parameters = prm != null ? prm : new Dictionary<byte, object>();

            byte[] bodyBytes;
            using (var sbOut = new StreamBuffer())
            {
                _proto.SerializeOperationResponse(sbOut, resp, false);   // false：不写 0x70，客户端从消息体起始处直读
                bodyBytes = sbOut.ToArray();
            }

            byte[] payload = new byte[2 + bodyBytes.Length];
            payload[0] = 0xF3;
            payload[1] = MsgOperationResponse;
            Buffer.BlockCopy(bodyBytes, 0, payload, 2, bodyBytes.Length);
            SendPayloadReliable(to, peerId, challenge, payload);
        }

        /// <summary>每个 peer、每个 channel 独立的可靠序号（多客户端共用一个计数器会互相跳号）。</summary>
        static int NextSeq(IPEndPoint to, byte channel)
        {
            lock (_sync)
            {
                Dictionary<byte, int> per;
                if (!_seqByPeer.TryGetValue(to, out per))
                {
                    per = new Dictionary<byte, int>();
                    _seqByPeer[to] = per;
                }
                int v;
                per.TryGetValue(channel, out v);
                v++;
                per[channel] = v;
                return v;
            }
        }

        static byte[] BuildCommand(byte cmdType, byte channel, byte cmdFlags, int seq, byte[] payload)
        {
            int headLen = 12;                       // NCommand.SerializeHeader 默认 12
            if (cmdType == 7) headLen = 16;         // SEND_UNRELIABLE 多一个 seq
            if (cmdType == 8) headLen = 32;         // SEND_FRAGMENT
            int size = headLen + payload.Length;    // Size 字段 = 头 + 负载
            byte[] cmd = new byte[headLen + payload.Length];
            int p = 0;
            cmd[p++] = cmdType;
            cmd[p++] = channel;
            cmd[p++] = cmdFlags;
            cmd[p++] = 0;
            WriteI32(cmd, ref p, size);
            WriteI32(cmd, ref p, seq);
            p = headLen;                            // 跳过不可靠/fragment 的额外字段
            Buffer.BlockCopy(payload, 0, cmd, p, payload.Length);
            return cmd;
        }

        /// <summary>
        /// 包头 12 字节（实测自 EnetPeer.CalculateInitialOffset + 客户端真实字节）：
        ///   [peerId:2][flags:1][cmdCount:1][serverSentTime:4][challenge:4]
        /// crcEnabled 时追加 4 字节 CRC（这里不发 CRC）。
        /// </summary>
        static void SendCommand(IPEndPoint to, short peerId, int challenge, byte[] cmd)
        {
            UdpClient udp = _udp;
            if (udp == null) return;

            int headLen = 12;
            byte[] buf = new byte[headLen + cmd.Length];
            int p = 0;
            buf[p++] = (byte)((peerId >> 8) & 0xFF);
            buf[p++] = (byte)(peerId & 0xFF);
            buf[p++] = 0;                            // flags
            buf[p++] = 1;                            // cmdCount
            WriteI32(buf, ref p, NowMs());           // serverSentTime
            WriteI32(buf, ref p, challenge);         // challenge（回传客户端给的）
            Buffer.BlockCopy(cmd, 0, buf, p, cmd.Length);

            try
            {
                udp.Send(buf, buf.Length, to);
                if (_verbose) Log("     <<< 发送 " + buf.Length + "B  " + Hex(buf));
            }
            catch (ObjectDisposedException) { /* Stop() 竞态，忽略 */ }
            catch (SocketException se) { Log("发送失败 " + to + ": " + se.SocketErrorCode); }
        }

        // ================= 地址广告 =================
        static string AdvertiseAddress(IPEndPoint peer)
        {
            return LocalHostFor(peer) + ":" + Port;
        }

        /// <summary>客户端拿到 230 后会立刻重连过去，所以必须给「客户端能访问到本机」的地址，
        /// 不能一律 127.0.0.1（否则第二台机器会连到它自己）。</summary>
        static string LocalHostFor(IPEndPoint peer)
        {
            if (!string.IsNullOrEmpty(_advertiseHost)) return _advertiseHost;
            if (peer != null && peer.Address != null && IPAddress.IsLoopback(peer.Address)) return "127.0.0.1";

            try
            {
                IPAddress[] addrs = Dns.GetHostAddresses(Dns.GetHostName());
                string firstV4 = null;
                for (int i = 0; i < addrs.Length; i++)
                {
                    IPAddress a = addrs[i];
                    if (a == null || a.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (IPAddress.IsLoopback(a)) continue;
                    if (firstV4 == null) firstV4 = a.ToString();
                    if (peer != null && SameSubnet24(a, peer.Address)) return a.ToString();
                }
                if (firstV4 != null) return firstV4;
            }
            catch (Exception e)
            {
                Log("枚举本机地址失败: " + e.Message);
            }
            return "127.0.0.1";
        }

        static bool SameSubnet24(IPAddress a, IPAddress b)
        {
            if (a == null || b == null) return false;
            byte[] x = a.GetAddressBytes();
            byte[] y = b.GetAddressBytes();
            if (x.Length != 4 || y.Length != 4) return false;
            return x[0] == y[0] && x[1] == y[1] && x[2] == y[2];
        }

        // ================= 小工具 =================
        static string OpName(byte op)
        {
            switch (op)
            {
                case OpAuthenticate: return "Authenticate";
                case OpJoinLobby: return "JoinLobby";
                case OpLeaveLobby: return "LeaveLobby";
                case OpCreateGame: return "CreateGame";
                case OpJoinGame: return "JoinGame";
                case OpJoinRandomGame: return "JoinRandomGame";
                case OpRaiseEvent: return "RaiseEvent";
                case OpGetGameList: return "GetGameList";
                case OpGetRegions: return "GetRegions";
                case OpSetProperties: return "SetProperties";
                case OpGetProperties: return "GetProperties";
                default: return "?";
            }
        }

        static string DumpParams(Dictionary<byte, object> p)
        {
            if (p == null || p.Count == 0) return "{}";
            var sb = new StringBuilder("{");
            bool first = true;
            foreach (var kv in p)
            {
                if (!first) sb.Append(", ");
                first = false;
                sb.Append(kv.Key).Append('=');
                sb.Append(kv.Value == null ? "null" : (kv.Value.GetType().Name + ":" + kv.Value));
            }
            sb.Append('}');
            return sb.ToString();
        }

        static byte[] BE(int v)
        {
            return new byte[]
            {
                (byte)((v >> 24) & 0xFF), (byte)((v >> 16) & 0xFF),
                (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF)
            };
        }

        static int NowMs() { return Environment.TickCount; }

        static short ReadI16(byte[] b, ref int p) { short v = (short)((b[p] << 8) | b[p + 1]); p += 2; return v; }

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

        static byte[] Slice(byte[] b, int from)
        {
            if (from >= b.Length) return new byte[0];
            byte[] r = new byte[b.Length - from];
            Buffer.BlockCopy(b, from, r, 0, r.Length);
            return r;
        }

        static string Hex(byte[] b)
        {
            int n = Math.Min(b.Length, 96);
            var sb = new StringBuilder(n * 3);
            for (int i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(b[i].ToString("X2"));
            }
            if (b.Length > n) sb.Append(" …(+" + (b.Length - n) + "B)");
            return sb.ToString();
        }

        static string CmdName(byte t)
        {
            switch (t)
            {
                case CmdAck: return "ACK";
                case CmdConnect: return "CONNECT";
                case CmdVerifyConnect: return "VERIFY";
                case CmdDisconnect: return "DISCONNECT";
                case CmdPing: return "PING";
                case CmdSendReliable: return "RELIABLE";
                case CmdSendUnreliable: return "UNRELIABLE";
                default: return "0x" + t.ToString("X2");
            }
        }

        static string MsgName(byte t)
        {
            switch (t)
            {
                case MsgInit: return "Init";
                case MsgInitResponse: return "InitResponse";
                case MsgOperation: return "Operation";
                case MsgOperationResponse: return "OperationResponse";
                case MsgEvent: return "Event";
                case MsgInternalOperationRequest: return "InternalOpRequest";
                case MsgInternalOperationResponse: return "InternalOpResponse";
                default: return "0x" + t.ToString("X2");
            }
        }
    }
}
