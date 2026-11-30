# 游戏真实连接路径与拦截点

## 结论：游戏不走 ConnectUsingSettings

在游戏里点「浏览游戏」后，`TheEscapists2_Data\output_log.txt` 显示：

```
**DART** OnSelect BrowseGamesButton
T17PhotonNetworking: Setting TimePingInterval to 1000ms
**DART** Dialog 正在连接
T17PhotonNetworking: Initialising photon connection TimePingInterval: 1000
ConnectToRegion: cn
PHOTON: connecting to ns-cn.exitgames.com:5058
Can't execute Disconnect() while not connected. Nothing changed. State: PeerCreated
```

即游戏调用的是 **`PhotonNetwork.ConnectToRegion(CloudRegionCode.cn, ...)`**，
目标是区域名称服务器 `ns-cn.exitgames.com:5058`。

**这解释了为什么改 `ServerSettings` 完全无效** —— `ConnectToRegion` 根本不读
`HostType/ServerAddress/ServerPort`，直接走云区域发现流程。

## 已尝试的拦截

对 `NetworkingPeer` 的两个 `Connect` 重载在方法开头插入参数改写：

```csharp
// 注入前
public bool Connect(string serverAddress, ServerConnection type)

// 注入后 IL
IL_0000: ldstr "127.0.0.1:5055"
IL_0005: starg serverAddress
IL_0009: ldsfld PhotonHandler::AppQuits
...
```

改写后 IL 确认正确（`Assembly-CSharp.lan.dll`），但实际运行仍然：

- `output_log` 打印的原地址（那是调用前打的日志，不代表没生效）
- **游戏进程没有产生任何出站 UDP socket**（`Get-NetUDPEndpoint` 只有 5055 监听）
- `PeerCreated` 状态 —— Photon peer 从未进入 Connecting

说明连接在 `Connect` 内部更早的位置就返回了，或 `ConnectToRegion` 走的不是这条路径。

## 另一个发现：`Connect(String, String)` 是空壳

```csharp
public bool Connect(string serverAddress, string applicationName)
{
    Debug.LogError("Avoid using this directly. Thanks.");
    return false;
}
```

PUN 经典版故意让它直接失败。真正干活的是 `Connect(string, ServerConnection)`。

## 下一步应该拦截的位置（按优先级）

1. **`NetworkingPeer.ConnectToNameServer()`** —— `ConnectToRegion` 的实际起点，
   把它改写为直接 `ConnectToMaster("127.0.0.1", 5055, appId, version)`
2. **`IPhotonSocket.Connect()` / `SocketUdp.Connect()`** —— 最底层，
   把 `ServerAddress` 改成 `127.0.0.1:5055`（Photon3Unity3D 里，
   改这个 dll 也行，因为它不是原版校验对象）
3. **`NetworkingPeer.NameServerAddress` 的 getter** —— 返回固定 `127.0.0.1:5055`

第 2 条其实最省事：`Photon3Unity3D.dll` 是纯协议库，改它的 `SocketUdp` 只影响我们自己，
不影响其他逻辑。而且 `SocketUdp` 只有一个 `Connect()`，比 `NetworkingPeer` 好定位。

## 附带确认

- 游戏自带 AppId：`237e05b6-e2d4-4bb5-8685-bc3d2e5cf069`
- 区域：`cn`（中国区）
- 名称服务器端口：`5058`