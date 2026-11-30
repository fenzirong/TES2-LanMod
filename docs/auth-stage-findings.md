# Photon 认证的「阶段」机制 —— 反复认证的真正原因

时间：2026-11-29 21:10

## 现象

客户端连上内联服务端后，不断重复发 `Authenticate`（日志里 actorNr 一路涨到 655，
6017 行日志全是认证往返）。每次请求都带着 `225=lan_XXX`，而那个值正是
**我上一轮响应里给它的 UserId**。

## 原因：Photon 的认证是分阶段的

游戏的连接路径是 `ConnectToRegion(cn)`，内部把 `NetworkingPeer.Server` 设成
**MasterServer**，而不是 NameServer。从 `NetworkingPeer.OnOperationResponse`
（opCode 230 → `IL_0202`，成功分支 `IL_03EB`）的 IL 可以读出：

```
IL_03EB  if (Server == GameServer(2) || Server == NameServer(0)) 处理 225/202/192
IL_0504  if (Server != GameServer) goto IL_0531
IL_0531  if (Server != NameServer(0)) goto IL_0591     ← MasterServer 走这里
IL_0591  if (Server != MasterServer(1)) goto 结束
         读 Parameters[230] = 下一跳地址 → set_GameServerAddress → DisconnectToReconnect()
```

也就是说：

- **MasterServer 阶段**：认证成功后必须回 **`Parameters[230] = "ip:port"`**（下一跳 GameServer 地址），
  客户端才会重连过去。不回 → 它原地重试。
- **GameServer 阶段**：回 `AgentNr`/`PlayerName`，**不能再回 230**，否则无限跳转。

## 修复：用 225 做阶段标志

客户端只有拿到 UserId 之后，下一轮认证才会带上 `225`。所以：

```csharp
bool hasUserId = req.Parameters != null && req.Parameters.ContainsKey(225);
if (hasUserId) {
    // GameServer 阶段
    prm[254] = (byte)actorNr;
    prm[255] = name;
    // 不回 230
} else {
    // MasterServer 阶段
    prm[225] = "lan_" + actorNr;
    prm[202] = name;
    prm[230] = "127.0.0.1:" + Port;   // 下一跳，还是本机
}
```

这样一次连接会经历两次认证，然后停在 GameServer 阶段。

## 顺带的两个改进

1. **`PhotonLan.ApplyTo` 加幂等判断** —— 之前每 100ms 调一次 `UseMyServer`
   并打印两行，日志瞬间涨到 6000+ 行，把有用信息全埋了。现在只有参数变化时才打印。

2. **F7 快捷键** —— 面板上加 `Input.GetKeyDown(KeyCode.F7)` 触发连接。
   像素坐标点按钮不可靠（截图缩放比例换算对不上），按键注入稳定得多。

## 状态

- 修复已编译进 `TES2LanMod.Core.dll` 并部署到游戏
- **未能验证**：改完这版后游戏启动失败（`steam://` 反复启动触发 Steam 侧冷却），
  需要人工在 Steam 客户端里点一次「开始游戏」

## 下一步

1. 人工启动游戏
2. 按 F7 连接，看服务端日志是否出现
   `[阶段] MasterServer，回 230 -> 127.0.0.1:5055` → `[阶段] GameServer，回 ActorNr=N`
   两个阶段各一次然后停止
3. 如果停住了，说明认证通过，接着处理 `JoinLobby` / `CreateRoom`