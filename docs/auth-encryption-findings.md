# 认证阶段的真正卡点：加密握手

时间：2026-11-29 21:00

## 结论：客户端卡在加密握手，不是认证参数

游戏侧 `TheEscapists2_Data\output_log.txt`：

```
Establishing encryption keys failed. Server's public key is null or empty.
OperationResponse 0: ReturnCode: 0 (). Parameters: {}
Encryption wasn't established: EncryptionFailedToEstablish. Going to authenticate anyways.
```

逐条解读：

- `OperationResponse 0` = **opCode 0 的响应 = InitEncryption 的响应**
- `ReturnCode: 0` = 我服务端回了"成功"
- `Parameters: {}` = **但没给服务端公钥**
- 结果：加密建立失败 → 客户端虽然继续认证，但反复重试（日志里能看到
  每轮 Authenticate 都带递增的 `225` 参数，那是它缓存的我给的 UserId）

## 从 IL 挖出的认证成功分支

`NetworkingPeer.OnOperationResponse` 的分派是 `switch (opCode - 217)`，
**opCode 230 → IL_0202**，那里 `if (ReturnCode == 0) goto IL_03EB`。

`IL_03EB` 开始只读三个**可选**参数：

| 参数码 | 类型 | 用途 |
| --- | --- | --- |
| `225` | String | UserId → `AuthValues.UserId` / `PhotonPlayer.UserId` |
| `202` | String | NickName → `NetworkingPeer.playername` |
| `192` | Dictionary | 加密参数 → `SetupEncryption(...)` |

三者都是 `ContainsKey` 保护，缺了不会报错。所以**认证响应参数不是卡点**，
加密才是。

## 已做的修复尝试

1. **补齐 225 / 202** —— 客户端确实接收了（下一轮认证会回传我给的 UserId）
2. **去掉 254 (ActorNr)** —— 避免 NameServer 阶段出现不该有的字段
3. **反射强制 `EncryptionMode = None`**（`core\Entry.cs` 的 `TryDisableEncryption`）

```csharp
var fPeer = typeof(PhotonNetwork).GetField("networkingPeer", ...);
object peer = fPeer.GetValue(null);
var fEnc = peer.GetType().GetField("EncryptionMode", ...);
fEnc.SetValue(peer, Enum.ToObject(fEnc.FieldType, 0));   // None
```

由 `StartRedirectWatcher` 每 100ms 维持（客户端每次重连都会重置该字段）。

**这两项改动已经编译进 `TES2LanMod.Core.dll`，但没能在游戏里验证** ——
见下面的环境问题。

## 环境问题：游戏必须从 Steam 启动

排查途中发现直接运行 `TheEscapists2.exe` 会立刻退出（`exit=53`），
即使把 `Assembly-CSharp.dll` 还原成原始版本也一样 —— 说明是 Steam DRM，
不是文件损坏。

**必须用 `steam://rungameid/641990` 或 Steam 客户端启动**。
本轮末尾 Steam 侧卡住（多次 kill/重启后），游戏无法启动，
需要人工在 Steam 客户端里点一次「开始游戏」。

## 游戏当前状态

`TheEscapists2_Data\Managed\` 已完全恢复：

- `Assembly-CSharp.dll` 与 `.bak` **哈希一致**
- 注入的 6 个 dll（LanModLoader / TES2LanMod.Core / 0Harmony / MonoMod.* / HarmonyXInterop）已全部移出

备份与原文件都在，下次要恢复实验只需重新复制回去。

## 下一步

1. 人工在 Steam 里启动一次游戏，确认可玩
2. 重新部署补丁版，验证 `EncryptionMode=None` 是否让认证通过
3. 如果客户端仍坚持加密，就在服务端实现 DH：
   `Photon3Unity3D.dll` 里已有 `DiffieHellmanCryptoProvider`、`OakleyGroups`、
   `EncryptorManaged.*`，可以直接复用，不用自己写椭圆曲线