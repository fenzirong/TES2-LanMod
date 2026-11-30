# Photon 协议规格（实测，非推测）

来源：`Photon3Unity3D.dll` v4.1.1.9（游戏自带），通过
`tools/MetaDump`（元数据）与 `tools/IlDump`（IL 反汇编）提取，
并与**真实客户端字节流**逐字段对照验证。

复现命令：

```powershell
# 元数据
tools\MetaDump\bin\Release\net9.0\MetaDump.exe <Photon3Unity3D.dll> photon_dump.txt --all
# IL
tools\IlDump\bin\Release\net9.0\IlDump.exe <Photon3Unity3D.dll> EnetPeer CalculateInitialOffset il.txt
# 真实字节（服务端会 hexdump 每一帧）
server\PhotonLite\bin\Release\PhotonLite.exe 5055
```

---

## 1. UDP 数据报

```
[peerId:int16 BE][flags:byte][cmdCount:byte][serverSentTime:int32 BE][challenge:int32 BE]
[command] * cmdCount
```

- 固定头 **12 字节**（`EnetPeer.CalculateInitialOffset()` 返回 12；加密时返回 5；`crcEnabled` 时再 +4）
- `peerId`：客户端首次连接为 `-1 (0xFFFF)`，VERIFY_CONNECT 之后变成服务端分配的正数
- `flags`：`0xCC` 表示本包带 4 字节 CRC（CRC 覆盖全包且 CRC 字段置 0 计算）；`0x01` 表示整包加密
- `serverSentTime`：发送方 tick（毫秒），客户端用它更新 RTT
- `challenge`：客户端在 `InitPeerBase()` 里随机一次，之后每包固定不变

实测首包（56 字节）：

```
FF FF 00 01 00 00 00 2F 06 54 A5 88 | 02 FF 01 04 00 00 00 2C 00 00 00 01 | payload...
└peerId┘ f c └── time ──┘ └challenge┘  └命令头（12B）─────────────────────┘
```

---

## 2. 命令（NCommand）

`NCommand.SerializeHeader()` 实测：

```
[cmdType:byte][channelId:byte][cmdFlags:byte][reserved:byte][size:int32 BE][reliableSeq:int32 BE]
```

- `size` = **命令头 + 负载**的总长度（不是负载长度，这一点极易搞错）
- 头长度：默认 **12**；`cmdType == 7`（SEND_UNRELIABLE）→ **16**（多 `unreliableSeq`）；`cmdType == 8`（SEND_FRAGMENT）→ **32**
- `cmdFlags & 1` = 可靠命令（会进 `sentReliableCommands` 等待 ACK）

命令类型（与标准 Photon ENet 一致，已由真实流量印证 CONNECT/ACK/DISCONNECT）：

| 值 | 名称 |
| --- | --- |
| 1 | ACK |
| 2 | CONNECT |
| 3 | VERIFY_CONNECT |
| 4 | DISCONNECT |
| 5 | PING |
| 6 | SEND_RELIABLE |
| 7 | SEND_UNRELIABLE |
| 8 | SEND_FRAGMENT |

**每个 channel 有独立的可靠序号空间**。控制通道 `255` 与消息通道 `0` 互不相干；
用共享计数器会导致消息通道跳号，客户端静默丢弃 —— 这是本工程踩过的最深的坑。

---

## 3. 消息层

命令负载的格式：

```
[0xF3][msgType | (encrypted ? 0x80 : 0)][body]
```

- 魔数 **`0xF3` (243)**，另一个可用值是 `0xFD` (253)（`PeerBase.DeserializeMessageAndCallback` 里只认这两个）
- 判断顺序：`buf[0]` 必须是 243/253；`buf[1] & 0x7F` 是 msgType；`buf[1] & 0x80` 是加密标志

`EgMessageType`（枚举常量，实测）：

| 值 | 名称 | 方向 |
| --- | --- | --- |
| 0 | Init | C→S |
| 1 | **InitResponse** | S→C |
| 2 | Operation | C→S |
| 3 | OperationResponse | S→C |
| 4 | Event | S→C |
| 6 | InternalOperationRequest | C→S |
| 7 | InternalOperationResponse | S→C |
| 8 | Message | — |
| 9 | RawMessage | — |

客户端接收分派（`DeserializeMessageAndCallback`）：`switch (msgType - 1)`，
命中 1→`InitCallback`、3→`OnOperationResponse`、4→`OnEvent`、7→内部响应（Ping/InitEncryption）。

---

## 4. 握手时序（实测字节）

```
C→S  CONNECT        ch=255 flags=1 size=44   payload=[0x000004B0, 0x00008000, 0x00000002, 0x00000002, 0x00001388, 0x00000002, 0x00000002]
S→C  ACK            ch=255 确认 CONNECT 的 seq
S→C  VERIFY_CONNECT ch=255 flags=1 size=16   payload=[challenge:4]
     ↳ 客户端接受后，peerId 从 -1 变成本端分配值，状态 → InitializingApplication
C→S  SEND_RELIABLE  ch=0   seq=1              payload=[0xF3][0x00] + Init body
S→C  ACK            ch=0   确认 seq=1
S→C  SEND_RELIABLE  ch=0   seq=1              payload=[0xF3][0x01]      ← InitResponse
     ↳ 客户端 InitCallback(): Connecting(1) → Connected(3)，OnStatusChanged(1024 = Connect)
```

`InitCallback` 实测行为：

```csharp
if (peerConnectionState == ConnectionStateValue.Connecting) peerConnectionState = Connected;
ApplicationIsInitialized = true;
FetchServerTimestamp();
Listener.OnStatusChanged(1024);
```

`ConnectionStateValue`：Disconnected=0, Connecting=1, **Connected=3**, Disconnecting=4, AcknowledgingDisconnect=5, Zombie=6

---

## 5. 已实现 / 待实现

已实现（`server/PhotonLite`），全部用真实协议栈验证：

- [x] UDP 12 字节头解析/组装
- [x] 命令头解析（含 size 语义、可靠/不可靠/分片头长）
- [x] 每通道独立可靠序号
- [x] ACK 生成
- [x] CONNECT → VERIFY_CONNECT
- [x] Init → InitResponse → 真实 `PhotonPeer` 进入 **Connected**
- [x] Operation 层：**直接复用 `Photon3Unity3D.dll` 的 `Protocol16`**
      （`DeserializeOperationRequest` / `SerializeOperationResponse`，`setType=false`）
- [x] Authenticate (230) → `OperationResponse{254: ActorNr, 255: PlayerName}`
- [x] JoinLobby (229) / LeaveLobby (228)
- [x] CreateRoom (227) / JoinRoom (226) / JoinRandomRoom (225) 的最小响应
- [x] **RaiseEvent (253) 广播**：按 actorNr 注入发送者标识，事件用 `SerializeEventData` 序列化
- [x] 每 peer 独立可靠序号（多客户端共用计数器会互相跳号）

验证输出（`test/PhotonOpTest`）：

```
-> CONNECT
<- VERIFY_CONNECT
本地 peerId = 11504
-> Init
<- InitResponse
Authenticate 响应: opCode=230 returnCode=0 参数: 254=2 255=TestInmate
  [OK] Authenticate
  [OK] JoinLobby
  [OK] CreateRoom
结果 = STAGE2 OK (Auth + Lobby + CreateRoom)
```

待实现：

- [ ] VERIFY_CONNECT 的完整负载（协议版本 + 时间戳），目前只回 challenge
- [ ] 属性同步：OpSetPropertiesOfActor (252) / OpSetPropertiesOfRoom (251)
- [ ] 断开清理：`_peers` 目前不会移除离线 peer，actorNr 会泄漏
- [ ] 房间模型：现在是「单房间，所有连接同处一室」，需要真正的多房间
- [ ] `Actors` 列表类型对齐（现在回空 `Dictionary<object,object>`，真实客户端可能要 `int[]`）
- [ ] OpGetGameList (217) 供房间列表 UI 使用
- [ ] 断线清理、actor 编号回收、主控（MasterClient）迁移
- [ ] 把服务端嵌进 BepInEx 插件，主机点一次即开服

## 7. 复用 Photon3Unity3D 与多客户端注意事项

1. **`<Private>false</Private>` 会让运行时找不到程序集** —— 编译通过、运行即
   `TypeInitializationException`，而且异常连 `ToString()` 都失败（表现为
   `EXIT=-532459699`，即 0xE0434352 CLR 未处理异常）。服务端 csproj 里必须让
   `Photon3Unity3D.dll` 复制到输出目录。

2. **`SerializeOperationResponse(..., setType: true)` 会多写一个 `0x70` 类型标记**，
   而客户端的 `DeserializeOperationResponse` 从消息体起始处直接读 opCode，
   不消费这个标记 → 必须传 **`false`**，消息包装（`0xF3` + msgType）自己做。

3. **可靠序号必须按 peer × channel 二维隔离**。单客户端时全局计数器看不出问题，
   第二个客户端一进来就会收到跳号包，客户端静默丢弃 —— 表现为「互连成功但事件收不到」。

---

## 6. 与游戏内嵌的差异

游戏走 `NetworkingPeer : LoadBalancingPeer : PhotonPeer`，最终落到同一套 `EnetPeer` /
`Protocol16`。所以上面这套格式对游戏客户端同样成立 —— 唯一需要额外处理的是
**操作码**（`OpAuthenticate` 等）与 **`Protocol16` 序列化的参数体**，
后者可以直接复用 `Photon3Unity3D.dll` 里的 `Protocol16` 实现，不必重写。