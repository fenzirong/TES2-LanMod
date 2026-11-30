# The Escapists 2 · 局域网联机 Mod

把《The Escapists 2》的联机从 Photon Cloud（公网）改到局域网自建 Photon Server。
**不经 Steam、不经公网、不走 Steam 远程同乐。**

---

## 1. 实测结论（本机，已核实）

在运行中的游戏进程上直接读的，不是猜的：

```
进程      TheEscapists2.exe (PID 3412)
路径      E:\yl\steam\steamapps\common\The Escapists 2
Managed   Photon3Unity3D.dll   v4.1.1.9      ← 传输层就是 Photon
          Assembly-CSharp.dll  6.4 MB
          steam_api.dll（在根目录，只负责启动/DRM）
没有      PhotonUnityNetworking.dll → PUN 源码被编进了 Assembly-CSharp
```

用 System.Reflection.Metadata 扫 Assembly-CSharp 的 5633 个类型（命中 644），网络层是全套 **PUN 经典版（v1.8x 量级）**：

| 类型 | 关系 | 关键成员 |
| --- | --- | --- |
| `PhotonNetwork` | 静态入口 | `ConnectUsingSettings(string)`、`ConnectToMaster(string,int,string,string)`、静态字段 `PhotonServerSettings`、`networkingPeer` |
| `ServerSettings` | `ScriptableObject` | `AppID`、`HostType`、`ServerAddress`、`ServerPort`、`Protocol`、**`UseMyServer(string,int,string)`** |
| `NetworkingPeer` | `: LoadBalancingPeer : PhotonPeer` | `Connect(string serverAddress, string applicationName)`、`ConnectToRegionMaster`、`RPC(...)` |
| `LoadBalancingPeer` | Photon 协议封装 | `OpCreateRoom`、`OpJoinRoom`、`OpJoinRandomRoom`、`OpJoinLobby` |
| `T17NetView` | `: Photon.MonoBehaviour` | 包 `PhotonView`，`viewID` 为 int |
| `T17NetworkManager`、`NetConnectAndJoinRoom`、`T17NetConnectAgent` | 游戏自己的联机流程 | 建/加入房间的 Agent 体系 |

**最重要的一条**：`ServerSettings.UseMyServer(serverAddress, serverPort, application)` 是 PUN 官方给的「切换到自建服务器」API，配上 `HostType = SelfHosted` 就是官方设计的部署形态 —— 不是 hack。

也就是说：**改指局域网 IP 就完事，不用碰 socket，不用脱 Steam DRM，不用改游戏资源。**

---

## 2. 直接回答：能不能 P2P、不经 Steam 远程同乐

**能，而且和 Steam 一点关系都没有。**

| 问题 | 答案 |
| --- | --- |
| 联机数据经 Steam 吗？ | **不经**。Steam 只在启动时做 DRM 校验，数据面是 Photon 的 UDP |
| 需要 Steam 远程同乐吗？ | **不需要**，那条路是「串流主机画面」，和这里完全不同的方案 |
| 需要公网吗？ | 服务器放到局域网内就不需要 |
| 是严格 P2P 吗？ | **不是网状 P2P**。PUN 经典版是 master-client 模型，RPC 经服务器中转。把服务器放进局域网后，中转发生在 192.168.x.x 上，RTT 1–3ms，实际体验比公网 P2P 更快更稳 |
| 能不能做到「客户端之间完全不经任何服务器」？ | 做不到，也没必要。PUN 经典版协议里没有 direct-P2P 模式，要做得自己重写 PhotonView 传输层，工程量和收益完全不成比例 |

一句话：**局域网直连 + 零公网 + 零 Steam = 可以；纯对等网状 P2P = 引擎不支持。**

---

## 3. 三种部署形态

### 形态 A · 自建 Photon Server（推荐，真局域网）

需要一台局域网内的 Windows 机器跑 Photon Server（免费版 20 CCU，4 人够）。

```
[玩家1 客户端] ─┐
[玩家2 客户端] ─┼─ UDP 5055/5056 ─→ [局域网 Photon Server]
[玩家3 客户端] ─┘                        （不连公网）
```

### 形态 B · 一台玩家机当服务器

把 Photon Server 跑在主机玩家自己的机器上，其他玩家连他的局域网 IP。
效果等同 A，省一台机器。

### 形态 C · 虚拟局域网兜底（不装 Photon Server 时）

ZeroTier / Tailscale 组网，然后照常走 Photon Cloud 联机。
**这不是真局域网**，数据仍过公网，只是 NAT 好打。仅作为「懒得搭服务端」的退路。

---

## 4. 搭 Photon Server（形态 A/B）

1. 到 [photonengine.com/server](https://www.photonengine.com/server) 下载 **Photon Server SDK（Windows）**，免费版即可（需注册账号）。
2. 解压后启动 `deploy\bin_Win64\PhotonServer.exe`（或 bin_Win32）。
3. 默认 `LoadBalancing` 应用监听 **5055 (Master) / 5056 (Game)**，UDP；一般不用改。
4. 防火墙放行 UDP 5055、5056（以及本 Mod 的 47777 发现端口、47778 联机端口）。
5. **AppId 对齐**（唯一容易踩的坑，二选一）：
   - **省事**：把服务端配置里的 AppId 改成**游戏自带 AppId**。装好 Mod 启动一次游戏，看 `BepInEx\LogOutput.log` 里这行：
     ```
     [photon] HostType=Cloud  ServerAddress=...  ServerPort=...  AppID=abcd***
     ```
     完整值在 `BepInEx\plugins\TES2LanMod\probe_report.txt` 里也能看到。
   - **干净**：服务端随便配个 AppId（如 `tes2lan`），客户端在 `BepInEx\config\tes2.lanmod.cfg` 里把 `PhotonAppId = tes2lan` 填上。
6. 服务端日志出现客户端连入、`GameServer` 分配成功，就通了。

> Photon Server 的连接日志在 `deploy\log\`。连不上先看这里：AppId 不匹配会直接 deny，日志里有明确错误码。

---

## 5. 装 Mod

```powershell
# 一条命令：装 BepInEx 5(x64) + 构建 + 部署（会先要求你退出游戏）
.\install-bepinex.ps1 -GameDir "E:\yl\steam\steamapps\common\The Escapists 2"
```

或者分开来：

```powershell
.\build.ps1 -CheckOnly                                   # 离线编译校验，不需要游戏（实测 0 警告 0 错误）
.\build.ps1 -GameDir "E:\...\The Escapists 2" -Deploy     # 构建并部署
```

游戏目录不需要写进 `.csproj`：`GameDir` / `ManagedDir` / `BepInExDir` 由根目录
`Directory.Build.props` 统一发现，优先级 `-p:GameDir=...` > `$env:TES2_GAME_DIR` >
已知 Steam 路径探测 > `<repo>\.build` 离线回退。细节见下文 5.13。

装完启动游戏 → 左上角面板（`F10` 开关，`F9` 重新探测）。

**作为客户端加入**

```ini
# BepInEx\config\tes2.lanmod.cfg
[Network]
ConnectIp = 192.168.1.23      ; 跑 Photon Server 的那台机器

[Photon]
SelfHostPort = 5055
PhotonAppId  =                 ; 留空 = 沿用游戏自带 AppId
RedirectMode = UseMyServer
```

实际配置项：

| 段 | 键 | 默认 | 说明 |
| --- | --- | --- | --- |
| Network | `ConnectIp` | 空 | 服务器局域网 IP，如 `192.168.1.23` |
| Photon | `SelfHostPort` | 5055 | Photon Server Master 端口 |
| Photon | `PhotonAppId` | 空 | 留空 = 沿用游戏自带 AppId |
| Photon | `RedirectMode` | `UseMyServer` | `UseMyServer`（推荐）/ `ConnectToMaster` / `Off` |

设好后进游戏正常点「在线联机」，Mod 会在 `ConnectUsingSettings` 之前把 `ServerSettings` 改指局域网，游戏自己就连过去了。

不想改配置也行：面板上点「连自建服」。

---

---

## 5.5 Steam 创意工坊：能"订阅即安装"吗

**结论：真正的「订阅即生效」做不到；能做到「订阅 + 双击一次」。**

已核实的事实：

| 事实 | 证据 |
| --- | --- |
| 游戏**有** Workshop | `steamcommunity.com/workshop/browse/?appid=641990` 返回 66,205 个条目，分区是 **Prisons** |
| 但**没有** UGC 代码加载器 | Assembly-CSharp 的 5633 个类型里没有 `SteamUGC` / `PublishedFile` / `WorkshopItem`；`Steamworks` 命名空间只有 `CSteamID` 和大厅回调（`SteamMatchmaking`）；`Subscribe` 字段属于 Photon Chat |
| Workshop 只被当「自定义监狱」读 | 同上，没有任何 `Assembly.Load` / 脚本引擎 / mod loader 类型 |
| 社区最热的联机 mod 也是手动装 | 8 人联机 mod（5,600 订阅，id 3681245163）原文：「将本 Mod 文件夹(…\workshop\content\641990\3681245163)中的 **Assembly-CSharp.dll 替换**游戏目录…下的同名文件」 |

也就是说：Steam 只把文件同步到 `workshop/content/641990/<id>/`，**没有代码执行权限**；
游戏也不会去加载那里的程序集。任何脚本类 Mod 都必须有一次本地安装动作。

### 三条路对比

| 方案 | 玩家操作 | 自动生效 | 代价 |
| --- | --- | --- | --- |
| **本仓库：Workshop + 一键安装脚本** | 订阅 → 双击「一键安装.cmd」 | 半自动（1 次双击） | 无 |
| Workshop + 替换 `Assembly-CSharp.dll`（社区做法） | 订阅 → 手动复制覆盖 | 手动 | 游戏更新即失效、无法回滚、所有玩家 dll 版本必须完全一致 |
| 纯自动 | 只订阅 | — | 不可能：Steam 无代码执行权，游戏无 mod 加载器 |

### 已交付

```
workshop/
├─ 一键安装.cmd          双击即装（找 Steam 库 → 定位游戏 → 装 BepInEx → 部署 Mod）
├─ install.ps1           实际逻辑：多库探测、大小写去重、离线 BepInEx、写配置模板、安装清单
├─ 卸载.cmd / install.ps1 -Uninstall
├─ 使用说明.txt
├─ 创意工坊描述.txt      Workshop 页面文案，直接复制
├─ TES2LanMod.dll        62 KB，真实构建产物
└─ BepInEx_win_x64.zip   627 KB，离线兜底（无网也能装）
dist/TES2LanMod-workshop-*.zip   0.65 MB，可直接上传
```

一键安装器的行为（已用 `-WhatIf` 冒烟验证）：

```
正在定位 Steam 库...        找到 1 个 Steam 库
游戏目录: ...\The Escapists 2
== 检查 BepInEx ==          使用随包的 BepInEx
== 部署 Mod ==              已复制到 ...\BepInEx\plugins\TES2LanMod
== 安装完成 ==
```

### 上传到 Workshop

游戏只有「自定义监狱」的上传入口，所以走的是社区已用的办法：

1. 在游戏里建一个占位监狱，点上传
2. 把 `workshop/` 里的所有文件一起放进那个监狱文件夹，再上传
   （那个 5,600 订阅的 mod 就是这样把 6.28 MB 的 `Assembly-CSharp.dll` 传上去的）
3. 描述直接粘贴 `workshop/创意工坊描述.txt`

这条路径能跑通，但**本质仍是「文件分发 + 一次双击」**，不是「订阅即生效」。

---

## 5.6 一键安装包怎么用

```powershell
# 打一个可直接上传的包
.\make-workshop-package.ps1 -GameDir "E:\yl\steam\steamapps\common\The Escapists 2"

# 或本地直接装（不经过 Workshop）
.\install-bepinex.ps1 -GameDir "E:\yl\steam\steamapps\common\The Escapists 2"
```

安装器要点：

- 从 `HKCU/HKLM\Software\Valve\Steam` 拿 SteamPath，再解析 `libraryfolders.vdf` 的**所有**库
- 库路径按 `OrdinalIgnoreCase` 去重（`e:\yl\steam` 与 `E:\yl\steam` 只算一个）
- 有多个游戏安装时让你选，没有时提示手输
- 游戏在跑直接停手，不硬写
- BepInEx 优先用随包的 zip（离线可用），没有才去 GitHub 下载
- 写 `installed.json` 记录「BepInEx 是不是我装的」，卸载时据此决定是否连 BepInEx 一起删
- 所有日志落到 `%TEMP%\TES2LanMod-install.log`

---

## 5.7 把 BepInEx 打包进 Mod

**能，而且已经做成一个 623 KB 的单文件 exe，双击即装，无外部依赖。**

### 先说一个必须纠正的事实

`TheEscapists2.exe` 与 `Managed\UnityEngine.dll` 的 PE 头都是 **x86（32 位）**。
所以 BepInEx 必须用 **`win_x86`** 包 —— 用 `win_x64` 的话 `winhttp.dll` 架构不匹配，
Windows 直接拒绝加载，表现就是「装了 BepInEx 但日志里什么都没有」。

本项目此前所有脚本写的是 `win_x64`，已全部改为架构自适应：

```powershell
$arch = Get-PeMachine (Join-Path $GameDir 'TheEscapists2.exe')   # 实测 x86
$want = if ($arch -eq 'x64') { 'win_x64' } else { 'win_x86' }    # -> win_x86
# 解压后还会反向校验 winhttp.dll 的位数，不一致直接报错停下
```

已修正的文件：`install-bepinex.ps1`、`workshop/install.ps1`、`make-workshop-package.ps1`、
`package/Installer.cs`（payload 全部换成 x86）。

### 三种形态

| 形态 | 产物 | 玩家操作 | 依赖 |
| --- | --- | --- | --- |
| **单文件 Setup.exe** | `dist/TES2LanMod-Setup.exe`（623 KB） | 双击 | 无，Windows 自带 .NET 4.x |
| Workshop 包 | `dist/TES2LanMod-workshop-x86-*.zip`（0.64 MB） | 订阅 → 双击 `一键安装.cmd` | PowerShell（系统自带） |
| 平铺覆盖 | payload 目录 | 解压到游戏根目录 | 无 |

### Setup.exe 是怎么打的

不用 7z SFX、不用 IExpress、不装任何打包器 —— 因为它需要的外部组件最后都会变成
「先装解压器才能装 mod」的死循环。做法是：

1. **自定义容器** `payload.bin`：`[T2PK][ver][count]` + 每条 `[nameLen][name][rawLen][compLen][deflate(data)]`
   （17 个文件、1.34 MB → 609 KB）
2. **逐条 Deflate**（`System.IO.Compression.DeflateStream`，.NET 2.0 就有）
3. **作为嵌入资源编进 exe**，用系统自带的 `csc.exe`（`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）编译，
   只引用 `System.dll` —— 运行时不需要任何第三方 DLL

```powershell
csc /target:exe /platform:anycpu /optimize+ /out:TES2LanMod-Setup.exe `
    /resource:package\payload.bin,Payload /r:System.dll package\Installer.cs
```

载荷内容（解压后就是游戏根目录的覆盖结构）：

```
winhttp.dll                     ← doorstop 代理（x86）
doorstop_config.ini             ← target_assembly=BepInEx\core\BepInEx.Preloader.dll（相对路径）
.doorstop_version
BepInEx\core\*                  ← 11 个 dll（已剔除 ~460 KB 的 .xml 文档）
BepInEx\plugins\TES2LanMod\TES2LanMod.dll
BepInEx\config\tes2.lanmod.cfg  ← 预置配置模板
```

### Setup.exe 的行为

- 自动找 Steam：`HKCU/HKLM\Software\Valve\Steam` → 解析 `libraryfolders.vdf` 的**所有**库 → 按 `OrdinalIgnoreCase` 去重
- 多个安装让你选编号；找不到让你手输路径
- **已经有 BepInEx 时不覆盖 core**，只装 `plugins\TES2LanMod` 与缺失的 config（不会毁掉别人的插件）
- 写 `installed.json` 记录「BepInEx 是不是我装的」
- `--uninstall` 按 payload 清单精确删文件（只删自己带的），保留用户改过的 cfg
- 参数：`--silent`、`--whatif`、`--target=<dir>`、`--uninstall`
- 全部输出英文（避免 CMD 代码页乱码），说明文档是中文

### 用法

```powershell
# 双击
dist\TES2LanMod-Setup.exe

# 命令行 / 无人值守
dist\TES2LanMod-Setup.exe --target "E:\yl\steam\steamapps\common\The Escapists 2" --silent
dist\TES2LanMod-Setup.exe --uninstall
```

### 到底能不能做到「一个文件、零安装」

**注入本身绕不过落盘**：Doorstop 是 DLL 代理注入，Windows 只从 exe 同目录/系统路径找
`winhttp.dll`，所以至少要有 `winhttp.dll` + `BepInEx\core\*` 落到游戏目录。
能以「一个文件」交付的极限就是 `Setup.exe` 自带载荷、双击展开 —— 已经做到了。
再往前一步（订阅即生效）受限于 Steam 没有代码执行权限，见 5.5。

---

## 5.8 「一键安装 / 订阅即安装 / 安装即可用」分别能做到什么

三个诉求的技术判定不一样，必须分开看：

| 诉求 | 判定 | 原因 |
| --- | --- | --- |
| **一键安装** | ✅ 已交付 | `dist/TES2LanMod-Setup.exe`（630 KB），双击 → 解包 → 写完，无需任何前置 |
| **订阅即安装** | ❌ 架构上不可能 | Steam 只同步文件到 `workshop/content/641990/<id>/`，没有代码执行权；游戏也没有 mod loader（见 5.5） |
| **安装即可用（有服务器）** | ✅ 本轮已做到 | 启动即自动扫描局域网并连接 Photon Server，不用填 IP、不用点按钮 |
| **安装即可用（零服务器）** | ⚠️ 需要自建 Photon 服务端 | 见下方「路径 B」，边界已探明，是独立工程 |

### 路径 A：零配置自动发现（已实现）

`src/PhotonAuto.cs`：

- 候选地址 = `127.0.0.1` + 每张网卡的**实际子网**（掩码 > /24 时退化成 /24，防止 /16 扫爆）
- 目标上限 2048 个，每批 48 个并发 TCP connect，单次超时 150 ms
- 探测端口默认 `4530,5055`（Photon Server 的 LoadBalancing 同时监听 TCP 4530/4531 与 UDP 5055/5056；TCP 能连上就说明服务端活着，比 UDP 打洞可靠）
- 结果排序：本机优先 → 端口 4530 优先
- 命中后自动 `ServerSettings.UseMyServer(ip, port, appId)` 再 `ConnectToMaster`，全流程无需人工

配置项：

```ini
[Photon]
AutoDiscover = true          ; ConnectIp 为空时生效
ProbePorts   = 4530,5055
```

面板上还有「自动找服」按钮可手动重扫。

**这意味着**：局域网里只要**有一台机器跑着 Photon Server**，其余玩家装完 mod 启动游戏就自动连上 —— 这就是「安装即可用」。

### 路径 B：零服务器（内嵌 Photon 兼容服务端）

要做到「局域网里一台服务器都不需要」，唯一解是让 mod 在主机客户端内嵌一个 Photon 协议服务端。
可行性已经探明 —— 协议栈完整躺在 `Photon3Unity3D.dll` 里（79 个类型，已全量 dump 到 `tools/MetaDump/photon_dump.txt`）：

| 组件 | 类型 | 服务端需要做什么 |
| --- | --- | --- |
| 序列化 | `Protocol16 : IProtocol`、`GpType` | 复刻 GpBinaryV16 的类型标记与编解码 |
| 传输 | `EnetPeer : PeerBase`、`NCommand`、`EnetChannel` | 复刻 ENet 风格命令头（序号/ACK/可靠通道/分片） |
| 操作码 | `PhotonCodes`（Init/Ping/Ok/ClientKey/ModeKey/ServerKey/InitEncryption） | 实现 Init → Authenticate → JoinLobby → Create/JoinRoom → RaiseEvent |
| 状态 | `PeerStateValue`、`StatusCode` | 状态机与错误码对齐 |
| 加密 | `DiffieHellmanCryptoProvider`、`OakleyGroups`、`EncryptorManaged.*` | **可以规避**：mod 端强制 `EncryptionMode.None` 后服务端不必实现 DH |

工作量边界：这是一个**独立服务端项目**（量级 5k–15k 行 C#），不是一次会话能完成的。
但它不是黑箱：协议常量、序列化格式、命令结构都在本机 dll 里可以直接反编译对照，
而且关掉加密后复杂度下降一个数量级。

分阶段计划：

1. **握手跑通**：Init / InitResponse / Ping —— 客户端日志能显示 `Connected`
2. **认证 + 大厅**：Authenticate / JoinLobby / OpGetGameList
3. **房间**：CreateRoom / JoinRoom / LeaveRoom + actor 编号分配
4. **数据面**：RaiseEvent 广播（RPC 与 PhotonView 序列化都走这条）、属性同步
5. **稳定性**：重连、actor 迁移（主控切换）、超时清理

每一步都能用 `probe_report.txt` + `BepInEx\LogOutput.log` 里的 Photon 状态独立验证。

### 结论速查

```
有 Photon Server  → 装完即用（本轮已实现自动发现）
没有 Photon Server → 必须先起一个；想起都省掉 → 需要路径 B 的服务端工程
订阅即装           → 不做指望，Steam 给不了代码执行权
一键安装           → 已交付，630 KB 单文件
```

## 6. 代码结构

| 文件 | 作用 |
| --- | --- |
| `Directory.Build.props` | **路径总闸**：统一发现 `GameDir` / `ManagedDir` / `BepInExDir`（`-p:` > 环境变量 > Steam 探测 > `.build`） |
| `server/PhotonLite/Program.cs` | 独立 exe 的**薄 CLI 封装**：解析端口 / `--host` / `--quiet`，起停 `PhotonLiteServer` |
| `src/PhotonServer/PhotonLiteServer.cs` | Photon 兼容服务端唯一实现（插件内嵌与独立 exe 共用）：握手、Authenticate 分流、房间、事件、peer 淘汰 |
| `core/Entry.cs` | Core 入口：读 `tes2_lanmod.ini`、起内嵌服务端、可取消的自适应指向监视线程 |
| `core/LanGUI.cs` | 游戏内 IMGUI 面板，`_uiLock` + 主线程邮箱，后台只投递不碰 Unity API |
| `src/PhotonLan.cs` | **核心**：反射 `PhotonNetwork` / `ServerSettings` / `UseMyServer` / `ConnectToMaster`，Harmony 挂 `ConnectUsingSettings` |
| `src/UdpChannel.cs` | 独立可靠 UDP（14B 头、序号、33 位 ACK、重传、心跳）—— 自研通道用，Photon 路线不需要它 |
| `src/Discovery.cs` | 局域网房间发现（47777 广播 + 多网卡定向广播） |
| `src/UdpListener.cs` | socket + 收包线程 |
| `src/NetProbe.cs` | 反射探测，输出 `probe_report.txt` |
| `src/Redirect.cs` | 传输层判定 + Steam 情形的说明 |
| `src/Relay.cs` | 自研通道的主机/客户端会话 + `RpcInvoker`（形态 C 的备用方案） |
| `src/Plugin.cs` | 入口、配置、热键、IMGUI 面板 |
| `stubcheck/` | 离线编译校验（用桩顶替 BepInEx/Unity，不需要游戏） |
| `test/` | 回环功能测试：握手 / 快照 / 指令 / 断线，7 项断言 |
| `tools/MetaDump/` | 元数据扫描器，用来复现第 1 节的结论 |

`RedirectMode` 两种实现：

- `UseMyServer`：`ServerSettings.UseMyServer(ip, port, appId)` 再放行原 `ConnectUsingSettings`。走游戏原生 SelfHosted 分支，兼容性最好。
- `ConnectToMaster`：Prefix 直接吞掉原调用，改调 `ConnectToMaster(ip, port, appId, gameVersion)`。跳过游戏的区域/大厅选择，适合服务端就绪后直连。

---

## 7. 已知限制

- **必须有 Photon Server**。PUN 协议不支持客户端直连，没有服务端就没有联机 —— 这是协议层事实。
- **Photon Server 免费版 20 CCU**，4 人联机远够用。
- **HostType 必须被改成 SelfHosted**，已在 `UseMyServer` 内完成，无需手动处理。
- **自研通道（`Relay.cs`）在 Photon 路线下用不到**，保留给「万一 Photon 服跑不起来」的备用方案，游戏侧桥接仍需自己补（见 `Plugin.OnRemoteCommand` / `ApplySnapshot`）。
- **同机双开测不了房间发现**：两个进程抢 47777 会有一个 bind 失败，属预期。
- **Steam 版的 DRM**：`steam_api.dll` 仍然要求 Steam 客户端在跑，Mod 不碰这部分。

---

## 8. 验证记录

```
build.ps1 -CheckOnly（stubcheck 离线编译）  0 警告 0 错误
stubcheck（离线编译 BepInEx/Unity 桩）      0 警告 0 错误
test/LoopbackTest（真跑 UDP 回环）          7/7 通过
  主机启动 / 握手 + Welcome / actorId 分配 / 收到快照 / 快照数值 / 指令到达主机 / 离线感知
tools/MetaDump（扫 Assembly-CSharp）        5633 类型，644 命中，Photon 判据齐全
```

---

## 9. 参考

- [Photon Server（自建）](https://www.photonengine.com/server) · [PUN 经典版文档](https://doc.photonengine.com/pun/current/getting-started/pun-intro)
- [The Escapists 2 on Steam](https://store.steampowered.com/app/641990/)
- [BigCelery842906/TheEscAPists2](https://github.com/BigCelery842906/TheEscAPists2) —— 可运行的 BepInEx + net35 实例

---

## 5.9 「零服务器」推进状态：阶段一已跑通

`server/PhotonLite` —— 用真实 `Photon3Unity3D.dll` 当客户端验证，**握手成功**：

```
== PhotonHandshake: 用真实 Photon3Unity3D 连接 127.0.0.1:5059 app=TheEscapists2 ==
peer.Connect() -> True
  [peer] OnStatusChanged = Connect
最终状态     = Connect
结果         = CONNECTED
PeerState    = Connected
```

协议全部字段来自 IL 反汇编 + 真实字节对照，规格见
[docs/photon-protocol-spec.md](docs/photon-protocol-spec.md)。踩到的三个坑：

| 坑 | 现象 | 正解 |
| --- | --- | --- |
| 消息魔数记错 | 服务端收到 Init 却不回应 | 是 **`0xF3`(243)**，不是 `0xFB` |
| 命令 `size` 语义 | 「命令长度异常」 | `size` 含命令头本身，头长默认 12 |
| 通道共享可靠序号 | InitResponse 被静默丢弃、客户端反复重发 Init | 每个 channel 独立序号，控制通道 255 与消息通道 0 分开 |

复现：

```powershell
server\PhotonLite\bin\Release\PhotonLite.exe 5055
test\PhotonHandshake\bin\Release\PhotonHandshake.exe 127.0.0.1:5055 TheEscapists2 4
```

下一步（阶段二）：`Authenticate` → `JoinLobby` → `CreateRoom/JoinRoom` → `RaiseEvent`。
### 阶段二：Authenticate / JoinLobby / CreateRoom 已通

```
-> CONNECT   <- VERIFY_CONNECT   本地 peerId 自选
-> Init      <- InitResponse
-> Operation 230  Authentication  <- returnCode=0, {254: ActorNr, 255: PlayerName}
-> Operation 229  JoinLobby       <- returnCode=0
-> Operation 227  CreateRoom      <- returnCode=0
结果 = STAGE2 OK
```

关键工程决策：**消息体不自己写序列化**，直接引用 `Photon3Unity3D.dll` 用它的
`Protocol16.DeserializeOperationRequest` / `SerializeOperationResponse`。
工作量从「重写 GpBinaryV16」降到「写状态机」，代码量约 2k 行而不是 15k。

两个已经踩掉的坑记录在 `docs/photon-protocol-spec.md` 第 7 节：
`<Private>false</Private>` 导致运行时找不到程序集（CLR 异常连 ToString 都失败）、
`setType:true` 会多写 `0x70` 干扰客户端解析。

下一步：RaiseEvent 广播 → 属性同步 → `Actors` 列表类型对齐 → 嵌进插件一键开服。
### 阶段三：RaiseEvent 双客户端互连已通

两个进程同时连本机服务端，A 发事件、B 收到：

```
# B（先连，actorNr=1）
  [OK] Authenticate  参数: 254=1 255=TestInmate
  [OK] JoinLobby
  [OK] CreateRoom
  ... 等待 Event code=42
  <- Event code=42  params=245=hello-from-3731 254=2
结果 = EVENT RECEIVED

# A（后连，actorNr=2）
  [OK] Authenticate  参数: 254=2 255=TestInmate
  [OK] CreateRoom
  -> Operation 253
  [OK] RaiseEvent code=42 已发出
结果 = RAISE OK
```

`254=2` 是服务端注入的发送者 actorNr，`245` 是原样透传的负载。
收发两端都用 Photon 自己的 `Protocol16` 序列化/反序列化。

复现：

```powershell
server\PhotonLite\bin\Release\PhotonLite.exe 5064
# 终端 1（先跑）
test\PhotonOpTest\bin\Release\PhotonOpTest.exe 127.0.0.1:5064 --wait 42
# 终端 2
test\PhotonOpTest\bin\Release\PhotonOpTest.exe 127.0.0.1:5064 --raise 42
```

第三个坑（本轮新增）：**可靠序号必须按 `peer × channel` 二维隔离**。单客户端时
全局计数器看不出问题，第二个客户端一进来就收到跳号包，被静默丢弃，
现象是「连接成功但事件永远收不到」。

剩余：断开清理（`_peers` 不移除，actorNr 会泄漏）、多房间、属性同步、
`Actors` 列表类型对齐（现在回空 `Dictionary<object,object>`）、嵌进插件一键开服。
### 阶段四：服务端已内嵌进插件（零服务器形态闭环）

`src/PhotonServer/PhotonLiteServer.cs` —— 从独立 exe 移植成可嵌入组件：
`public static class`、`Start(port, ILog, verbose)` / `Stop()`、后台线程收包、
日志走插件的 `ILog`、不依赖 Console。

插件侧的判定逻辑（`Photon.EmbedServer = true` 时）：

```
启动 → 扫描局域网 4530/5055
        ├─ 找到服务器 → 连过去（客户端）
        └─ 没找到     → 本机起内嵌服务端 + 连 127.0.0.1（主机）
```

于是局域网里**第一个启动的人自动成为服务器**，后面的人扫描到就连过去 ——
这就是「零服务器 + 安装即可用」的闭环。

内嵌模式实测（`test/EmbedServerTest` 起服，`PhotonOpTest` 当客户端）：

```
[srv] 内嵌服务端已启动 udp/5070
<- InitResponse
Authenticate 响应: opCode=230 returnCode=0 参数: 254=1 255=TestInmate
  [OK] Authenticate
  [OK] JoinLobby
  [OK] CreateRoom
结果 = STAGE2 OK (Auth + Lobby + CreateRoom)
```

插件本身编译验证：net35 + 真实 BepInEx 5.4.23.6(x86) + 游戏自带 `Photon3Unity3D.dll`，
**0 警告 0 错误**。注意 `Photon3Unity3D` 引用必须 `Private=false`——
游戏已从 `Managed` 加载了它，plugins 里再放一份会类型冲突。

还没在**真实游戏**里跑过。剩余风险：

1. `Actors` 列表（252）现在回空 `Dictionary<object,object>`，游戏可能期待 `int[]`
2. 操作码覆盖：`OpSetPropertiesOfActor/Room`、`OpGetGameList`、`OpFindFriends` 目前一律回空参
3. 断开清理未做（`_peers` 不移除，actorNr 泄漏）
---

## 5.10 实机验证：BepInEx 走不通，必须改程序集

在真实游戏（Unity **5.5.0p4**，Mono 运行时是 `Mono\mono.dll`）上验证注入：

- `winhttp.dll` / `version.dll` 代理**确实被加载**（`Get-Process -Module` 可见）
- 但 doorstop 的 target assembly **从未执行**（`Doorstop.Entrypoint.Start` /
  `Preloader.Entrypoint.Start` 双入口探针文件均未生成）
- 试过 5.4.23(doorstop 4.6)、5.4.21(doorstop 3.x)、双代理名、`mono.dll` 放同级、
  `dllSearchPathOverride` —— 全部失败

**改用 Mono.Cecil 直接给 `Assembly-CSharp.dll` 注入 `<Module>::.cctor`，一次成功**：

```
hit_200752.txt  ->  cctor-hit      ← 游戏启动后探针文件生成
```

完整实测记录见 [docs/injection-findings.md](docs/injection-findings.md)。
这也正是社区那个 5,600 订阅的 8 人联机 mod 要求「替换 Assembly-CSharp.dll」的原因。

**因此 BepInEx 路线作废**，改为：

```
Assembly-CSharp.dll (Cecil 注入) → LanModLoader.Bootstrap.Init()
                                     ├─ LoadFrom 0Harmony.dll
                                     ├─ LoadFrom TES2LanMod.Core.dll
                                     └─ Harmony patch + 内嵌 PhotonLiteServer
```

`install-bepinex.ps1` / `workshop\一键安装.cmd` 里的 BepInEx 部分需要替换成
「备份并覆盖 Assembly-CSharp.dll」。
---

## 5.11 实机联机验证：找到真实连接路径

在游戏里点「浏览游戏」，`output_log.txt` 暴露了真实路径：

```
ConnectToRegion: cn
PHOTON: connecting to ns-cn.exitgames.com:5058
State: PeerCreated
```

**游戏不走 `ConnectUsingSettings`，而是 `ConnectToRegion(cn)`** —— 所以改 `ServerSettings`
无效（`ConnectToRegion` 不读那些字段）。

已验证的拦截尝试：在 `NetworkingPeer.Connect` 开头强制改写地址参数，IL 正确，
但游戏进程始终没有产生出站 UDP socket，peer 卡在 `PeerCreated`。

下一步拦截点（按优先级）：

1. `NetworkingPeer.ConnectToNameServer()` —— `ConnectToRegion` 的真正起点
2. **`Photon3Unity3D.dll` 里的 `SocketUdp.Connect()`** —— 最底层，且改它不影响游戏本体
3. `NetworkingPeer.NameServerAddress` getter

细节见 [docs/connect-path-findings.md](docs/connect-path-findings.md)。
---

## 5.12 游戏内「局域网联机」选项（已可用）

主菜单右下角新增 IMGUI 面板：可填服务器 IP（默认 `127.0.0.1`，带「本机」快捷键）、
「连接局域网服务器」按钮、实时状态。源码 `core\LanGUI.cs`。

实机验证（游戏真实连上内嵌服务端）：

```
[lite] cmd#0 type=CONNECT ch=255       → VERIFY_CONNECT
[lite] Init                            → InitResponse
[lite] >>> Operation opCode=230 (Authenticate)
       params={211:True, 220:"1.0_1.81b1", 224:"237e05b6-...", 210:"cn"}
[lite] 认证通过：Inmate286 actorNr=286
```

游戏侧同时输出：`Encryption wasn't established ... Going to authenticate anyways`
—— **说明加密可以跳过**。

剩余：客户端仍在重发 Authenticate，判断是响应缺少它期望的 ParameterCode。
下一步从 `NetworkingPeer.OnOperationResponse` 的 opCode=230 分支 IL 里读出它读哪些参数。

> **已解决（5.13）**：从 IL 读出 opCode=230 各阶段读的参数后，响应已按 NameServer / MasterServer /
> GameServer 三个阶段分别补上 `230` / `225` / `202` / `221` / `254` / `249` / `252`。

细节见 [docs/lan-option-milestone.md](docs/lan-option-milestone.md)。

---

## 5.13 工程化与并发/协议完善

### 一、构建路径统一（`Directory.Build.props`）

`GameDir` / `ManagedDir` / `BepInExDir` 不再散落在各 `.csproj` 里硬编码绝对路径，改由根目录
`Directory.Build.props` 统一发现，优先级从高到低：

| 优先级 | 来源 | 写法 |
| --- | --- | --- |
| 1 | 命令行全局属性 | `dotnet build -p:GameDir="D:\...\The Escapists 2"` |
| 2 | 环境变量 | `$env:TES2_GAME_DIR = "D:\...\The Escapists 2"` |
| 3 | 已知 Steam 路径 | `E:\yl\steam\...` → `D:\SteamLibrary\...` → `C:\Program Files (x86)\Steam\...`，按 `TheEscapists2_Data\Managed\Photon3Unity3D.dll` 是否存在判定 |
| 4 | 仓库本地回退 | `<repo>\.build`（离线 / 无游戏机器，配合 `stubcheck`） |

`ManagedDir` 额外回退：`GameDir` 下没有 `Managed`，但 `.build` 根目录直接放着
`Photon3Unity3D.dll` / `UnityEngine.dll` 时用 `.build`；`BepInExDir` 额外识别
`BepInEx` / `bepinex21` / `bepinex` / `bepinex86` 四种落位。

`build.ps1` 只做透传（`-GameDir` 参数 → `$env:TES2_GAME_DIR` → 交给 props 自己发现），
构建后自动 `dotnet msbuild -getProperty:` 回显实际解析结果；排错也可直接
`-p:Tes2EchoPaths=true`。`.\build.ps1 -CheckOnly`（桩顶替 BepInEx/Unity，不需要游戏）实测
**0 个警告 / 0 个错误**。

### 二、`server/PhotonLite` 去重 + Authenticate / peer 生命周期

- **去重**：`server/PhotonLite/Program.cs` 现在是薄 CLI 封装——只解析参数（位置端口 / `--port` /
  `--host` / `--quiet`）、调 `PhotonLiteServer.Start(...)`、等 `Ctrl+C` / `ProcessExit` 后 `Stop()`。
  协议实现只剩 `src/PhotonServer/PhotonLiteServer.cs` 一份，插件内嵌与独立 exe 共用，不会再漂移。
- **Authenticate（opCode=230）按阶段分流**，修掉 5.12 末尾那个「客户端一直重发 Authenticate」：
  - NameServer 阶段（请求里没有 `UserId`）：**必须**回 `230`（MasterServer 地址）——客户端
    `get_Item(230)` 直取，缺 key 抛 `KeyNotFoundException` 就卡住重发；
  - MasterServer 阶段：只回 `225`(UserId) / `202`(NickName) / `221`(Token)，**不回** `230`；
  - GameServer 阶段（本连接已发过 230）：回 `254`(actorNr) / `202` / `249` / `252`，不再重复回 `230`。
  - `230` 里的地址不是写死的 `127.0.0.1`：`--host` 显式指定 > 与客户端同 /24 的本机 IPv4 >
    首个非回环 IPv4，否则第二台机器会把自己当服务器。
- **peer / 序号生命周期清理**：`RemovePeer()` 统一清 `_peers` + `_seqByPeer` + 回收 actorNr，
  房间内其它成员收到 `EvLeave(254)`；客户端 `DISCONNECT` 与 30s 空闲淘汰（`IdleTimeoutMs`，
  由 1s 的 `ReceiveTimeoutMs` 唤醒驱动，先发 `DISCONNECT` 再移除）走同一条路径；
  另有 `MaxPeers=64` 上限，满时淘汰最久未见的 peer。可靠序号仍是 `peer × channel` 二维隔离。

### 三、`core/Entry.cs` & `core/LanGUI.cs` 加固

- **可选 `tes2_lanmod.ini`**（`key=value`，按 exe 目录 → CWD → 程序集目录 → 其上级依次查找）：
  支持 `AppId` / `ServerIp` / `ServerPort`，别名 `app`/`applicationid`、`host`/`ip`/`address`、`port` 都认，
  值可带引号；非法项跳过并限流记日志，找不到整份走默认值。AppId 不再散落在调用点硬编码。
- **监视线程可取消 + 自适应轮询**：退出条件改成 `_stop`（不再是固定 72000 次 ≈ 2 小时的迭代上限），
  休眠按 100ms 分片，标志一变立刻返回。节奏自适应——等 PUN 类型 / 等 `PhotonServerSettings` 用 200ms，
  已指向且空闲降到 1s，连续异常退避 2s；每 15s 强制重放一次指向，兜住游戏重连把 `ServerSettings` 重置。
  `Shutdown()` 幂等；`ProcessExit` 挂钩失败时退化为循环自然退出。
- **UI 状态交接线程安全**：`LanGUI` 跨线程数据全在 `_uiLock` 下（`Status` / `GetStatus` / `PostStatus`），
  后台线程只投递；真正的连接走 `RequestConnect()` 邮箱，由主线程 `Update()` 的
  `DrainPendingConnect()` 消费，worker 线程绝不碰 Photon 反射 / Unity API。`OnGUI` 先取快照再绘制、
  锁内不做 IO；异常计入 `UiErrors` 并限流写 Core 日志，`OnGUI` 自身不抛。

### 四、`src/` 并发与可靠性

| 位置 | 改动 |
| --- | --- |
| `Plugin.PumpScan` | 扫描线程只写 `volatile` 的 `_scanning` / `_scanDone` / `_found`，结果由主线程 `Update` 一次性消费，IMGUI 状态不在 worker 线程改 |
| `Discovery` | `GetRoomsSnapshot()` 锁内复制、锁外排序；`Rooms` 兼容入口也返回快照（不再是会被收包线程改动的活字典）；`RoomCount` 加锁读取 |
| `PhotonAuto` | 整轮扫描有总预算（`DefaultTotalTimeoutMs=9000`，配合单目标超时），到点先收集已完成结果；`Cancel()` / `Cancelled` 可中途中止 |
| `UdpChannel` | 发送时 socket I/O 挪到 `_sync` 锁外（锁内只改状态）；新增 `MaxPending=256` 未确认队列上限（满了拒绝并上报）与 `OnSendFailed` 事件；心跳 15s 无收包判超时关闭 |
| `Relay` | 按 `MaxPlayers` 算名额（`MaxPlayers-1`，夹到 1..254），满员直接拒绝握手；`Tick` 先在锁外跑各 channel，再用快照回收已关闭连接；用户回调统一进 `_events` 队列，**所有锁释放后**才 `FlushEvents()` |
| `Redirect` / `NetProbe` | `ReadMemberValue` 统一「属性优先、其次字段，`instance==null` 只看静态」，读不到返回 null 交给调用方回退；`NetProbe` 对 `ReflectionTypeLoadException` 用部分类型继续、RPC/Send 分类互斥归属，坏/动态程序集在类型查找中跳过而不刷日志 |

---

## 5.14 实机联机回归打通（零云服创房成功）

第六阶段收尾：**完全不碰 exitgames 云服**，游戏内「浏览游戏 → 创建房间 → 进入房间」全程走本机
PhotonLite，实机回归通过。六个卡点逐个从 IL / 抓包里抠出来：

**一、20 字节 ENet `CT_ACK`（带 `ackReceivedSentTime`）+ 重复 `CONNECT` 挑战校验 → 零重传**
早期只回 `VERIFY_CONNECT` 不回 ACK，客户端每 250ms 重传、日志刷屏。补齐控制层：`CT_ACK` 里
`ackReceivedSentTime` 从对端 `sentTime` 原样回填，窗口确认后重传队列才清空；同一 peer 的
**重复 `CONNECT`** 判为挑战重放，直接重发 `VERIFY_CONNECT` 而不是丢弃。结果连接期 **0 次重传**。

**二、Unity 主线程 `PumpMainThreadRedirect()` 拦截 `ns-cn.exitgames.com:5058`，`Disconnect()` 先于 `ConnectToMaster()`**
Harmony 在 Unity 5.5 的 Mono 上 `AccessTools` 找不到目标（见 5.10），改为主线程泵：`Plugin.Update()`
每帧调 `PumpMainThreadRedirect()`，赶在 socket 建立前改写 `NameServerAddress` / `MasterServerAddress`
指向本机端口；并在 `ConnectToMaster()` 之前先 `Disconnect()` 一次，让 PUN 丢掉缓存的 region 列表与
peer 状态（否则仍拿旧 MasterServer 直连）。—— 整条链上**第一个真正生效**的拦截点。

**三、跨 socket 的 `_roomGrants`（key 为 `221 Secret` / `225 UserId`）桥接 MasterServer → GameServer 换端口**
PUN 在同一进程里连两次：MasterServer 一个 UDP socket，之后按 `230` 返回地址换到 GameServer 的另一个
端口、另一条 peer。`221 Secret` / `225 UserId` 是唯一能跨连接携带的凭据，服务端以它们为 key 存
`_roomGrants`，`JoinRoom` 时找回房间与配额，不掉房、不重复创建。

**四、`252 ActorList` 定型 `int[]`，`249` 保留嵌套 map，`248` 真持久化并进 `217`**
`ParameterCode.ActorList (252)` 原来回 `Dictionary<object,object>`，客户端按 `int[]` 强转即崩，改为
actorNr 数组；`PlayerProperties (249)` 是嵌套 map（`byte → Hashtable`），扁平化会丢层；
`GameProperties (248)` 落进房间对象并在 `OpGetGameList (217)` 逐房回填，大厅才显示得出房间名/人数。

**五、原生 Photon DH `InitEncryption`（`InternalOp 0`）+ `0x80` 消息解密 → `PhotonView.RpcSecure` 原生通过**
不自己实现握手：反射复用游戏自带 `Photon3Unity3D.dll` 的 `DiffieHellmanCryptoProvider`，在 `InternalOp 0`
上完成密钥交换，随后带 `0x80` 标志的消息用协商 key 解开，`RpcSecure` 不再被
`Encryption wasn't established` 顶掉 —— 加密模式原生可用，5.12 那句「加密可以跳过」正式作废。

**六、`OpSetProperties (252) → EvPropertiesChanged (253)` 广播、`OpRaiseEvent (253) ReceiverGroup`、`EvJoin (255)` 自发广播**
房间内事件闭环：改属性后回广播 `EvPropertiesChanged (253)`，**包含发送者自己**（客户端靠它刷新本地缓存，
漏发给自己就不同步）；`OpRaiseEvent (253)` 按 `ReceiverGroup`（All / Others / MasterClient）精确投递；
新人进房时 `EvJoin (255)` **也发给它自己**且其中 `252` 必须是 `int[]` —— `NetworkingPeer.OnJoinedRoom()`
正是被这条事件触发，缺它房间永远停在「正在加入」。

六点齐备后的实机回归：

```
[lanmod] PumpMainThreadRedirect -> 127.0.0.1:5058    (CT_ACK 零重传)
[lite]   MasterServer CreateRoom -> room#1  (grant keyed by 221/225)
[lite]   GameServer  JoinRoom(grant) -> actorNr=1
[lite]   EvJoin(255) 自广播 {252:int[]} -> OnJoinedRoom()
游戏内：房间创建成功并进入（无 exitgames 云服参与）
```

> 剩余：房间内第二台机器联调、`OpLeave` 广播、以及把安装脚本里的 BepInEx 残留换成
> 「备份并覆盖 Assembly-CSharp.dll」。