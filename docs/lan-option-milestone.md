# 「局域网联机」选项：从按钮到认证全流程跑通

时间：2026-11-29 20:45
游戏：The Escapists 2（Unity 5.5.0p4，x86）

## 交付物

主菜单右下角新增一个 IMGUI 面板（`core\LanGUI.cs`）：

- 标题「局域网联机」
- 可编辑的服务器 IP（默认 `127.0.0.1`）+ 「本机」快捷按钮
- 「连接局域网服务器」按钮
- 实时状态行

点击后调用 `Entry.ConnectTo(ip, port)` → `PhotonLan.ConnectNow()` → `PhotonNetwork.ConnectToMaster()`。

## 实机日志（完整握手）

```
[lite] ---- 收到 127.0.0.1:53166  56B  peerId=-1 cmds=1
[lite]   cmd#0 type=CONNECT ch=255   → 回 VERIFY_CONNECT
[lite] ---- 收到 ... peerId=1049 ...  → Init / InitResponse
[lite] 消息 msgType=Operation body=E6 00 04 D3 6F 01 DC 73 00 0A "1.0_1.81b1" E0 73 00 24 "237e05b6-..." D2 73 00 02 "cn"
[lite] >>> Operation opCode=230 (Authenticate)
       params={211=Boolean:True, 220=String:1.0_1.81b1,
               224=String:237e05b6-e2d4-4bb5-8685-bc3d2e5cf069, 210=String:cn}
[lite] 认证通过：Inmate286 actorNr=286
```

游戏侧 `output_log.txt`：

```
Encryption wasn't established: EncryptionFailedToEstablish. Going to authenticate anyways.
```

**说明加密可以跳过** —— 客户端在密钥交换失败后仍然继续认证。

## 已修复的 bug：InternalOperationResponse 格式

之前 Ping 响应直接把请求 body 原样回传，导致客户端崩溃：

```
Exception: Deserialize(): 1 pos: 6 bytes: 107. F3-07-...
at Protocol16.DeserializeOperationResponse
```

正确做法是用 `Protocol16.SerializeOperationResponse` 构造一个真正的
`OperationResponse{ OperationCode=opCode, ReturnCode=0 }`：

```csharp
static void SendInternalResponse(IPEndPoint to, short peerId, int challenge, byte opCode)
{
    var resp = new OperationResponse();
    resp.OperationCode = opCode;
    resp.ReturnCode = 0;
    resp.DebugMessage = null;
    resp.Parameters = new Dictionary<byte, object>();
    // 用 Proto 序列化后，msgType 用 7（InternalOperationResponse）
}
```

## 剩余问题：客户端重复发送 Authenticate

服务端回了 `opCode=230, returnCode=0, params={254:ActorNr, 255:PlayerName}`，
但客户端仍在重发（seq=29、30 连续两条）。

判断是**响应缺少客户端期望的参数**。PUN 经典版处理 `OpAuthenticateResponse`
时会读若干 `ParameterCode`（UserId、ServerTime、加密相关等），缺了就可能认为失败。

下一步需要：

1. 从 `Assembly-CSharp` 的 `NetworkingPeer.OnOperationResponse`（opCode 230 分支）
   的 IL 里读出它到底读哪些 `Parameters[xxx]`
2. 按需补齐响应参数
3. 如果客户端坚持要加密，再实现 DH（`DiffieHellmanCryptoProvider` 已经在
   `Photon3Unity3D.dll` 里，可以直接调用）

## 当前部署状态

`TheEscapists2_Data\Managed\`：

- `Assembly-CSharp.dll` = 原始 + `GlobalStart::Update` 注入 `Bootstrap.Tick()` + `NetworkingPeer.Connect` 参数改写
- `LanModLoader.dll` / `TES2LanMod.Core.dll` / `0Harmony.dll` / `MonoMod.*.dll` / `HarmonyXInterop.dll`

日志：`<游戏>\LanMod.log`（加载器）、`<游戏>\LanMod.Core.log`（Core + 服务端）

恢复原状：`tools\restore-game.ps1`