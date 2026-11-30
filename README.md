# The Escapists 2 · 零云服局域网联机 Mod

让《脱逃者 2》（*The Escapists 2*）脱离官方 Photon Cloud 公网服务器，在本地/局域网直接联机。
**进程内嵌兼容 Photon 协议服务端（含原生 DH 加密握手） · 无需外部 Photon Server SDK · 无需 BepInEx · 不走公网 · 不走 Steam 远程同乐。**

[![Latest Release](https://img.shields.io/github/v/release/fenzirong/TES2-LanMod?label=%E4%B8%8B%E8%BD%BD%E5%AE%89%E8%A3%85%E5%99%A8&style=flat-square)](https://github.com/fenzirong/TES2-LanMod/releases/latest)

- **单文件安装器下载**：[**TES2LanMod-Setup.exe（GitHub Releases）**](https://github.com/fenzirong/TES2-LanMod/releases/latest)（约 469 KB，Windows 10/11 自带 `.NET Framework 4.7.2+` 双击即用，免装运行库）

---

## 核心特性

- **真正零云服、开箱即用**：启动游戏后自动在进程后台拉起内嵌 `PhotonLiteServer`（默认监听 `UDP 5055`），同时提供独立轻量命令行服务端 `PhotonLite.exe`。
- **完整建房 / 浏览 / 入房 / 加密通信闭环**：
  - 完整实现 Photon ENet 20 字节标准 `CT_ACK`、NameServer / MasterServer / GameServer 三阶段认证与跨 UDP 端口房间授权（`_roomGrants`）。
  - 反射复用游戏自带 `Photon3Unity3D.dll` 的 `DiffieHellmanCryptoProvider` 完成原生 DH 密钥交换与 AES 密文解密，`PhotonView.RpcSecure` 等加密 RPC 原生通过。
  - 支持房间属性广播（`OpSetProperties 252` → `EvPropertiesChanged 253`）、事件转发（`OpRaiseEvent 253` 含 `ReceiverGroup`）与入房事件自广播（`EvJoin 255` 触发 `OnJoinedRoom`）。
- **游戏内可拖拽面板 & 圆形悬浮球**：
  - 按住窗口标题栏即可自由拖动，自动限制在屏幕边界内。
  - 点击右上角 `—` 或按 **`F6`** 一键收起为圆形抗锯齿悬浮球（支持自由拖动、单击就近展开）。
- **一键模组启停开关**：
  - 窗口顶部内置启停按钮：关闭后立即停止内嵌服务端、释放 `UDP 5055`、暂停公网劫持并还原启动前抓取的原版 Photon Cloud 配置，**无需卸载或重启游戏即可随时切回官方联机**。
- **单文件幂等安装与无损还原**：
  - 本地对正版 `Assembly-CSharp.dll` 执行幂等 Mono.Cecil 注入，首次安装自动备份原版为 `Assembly-CSharp.dll.tes2lan.bak`，支持一键完整还原；安装包内**不含任何游戏本体受版权保护的文件**。

---

## 快速开始（玩家指南）

### 1. 一键安装 / 更新
1. 下载 [**TES2LanMod-Setup.exe**](https://github.com/fenzirong/TES2-LanMod/releases/latest)（单文件，无需解压）。
2. 关闭正在运行的《The Escapists 2》，双击运行 `TES2LanMod-Setup.exe`。
3. 安装器会自动从 Steam 注册表与 `libraryfolders.vdf` 定位游戏目录，输入 **`1`** 回车即可在数秒内完成备份与安装（重复运行可安全更新 DLL，不会二次注入）。

### 2. 局域网联机步骤
确保所有玩家处于同一局域网（同一路由器 / Wi-Fi / 校园网同网段，或使用 ZeroTier / Tailscale 等虚拟局域网组网）：

- **房主（Host）**：
  1. 启动游戏，右下角面板保持开启状态（默认 IP `127.0.0.1` 即可）。
  2. 在游戏主菜单正常选择 **「新游戏 / 继续游戏 → 选择存档 → 游戏模式设为【公开】 → 开始游戏」** 即可创建并进入房间。
  3. 首次联机请允许 Windows 防火墙放行 `TheEscapists2.exe`（或手动放行入站 **UDP 5055**）。
  > 注：若设为「私人」房间，`IsVisible=false` 不会出现在局域网浏览列表中，建议局域网联机选择**「公开」**。

- **加入者（Client）**：
  1. 启动游戏，在面板「服务器 IP」输入框中填写**房主的局域网 IPv4 地址**（例如 `192.168.1.23`）。
  2. 点击 **「连接局域网服务器」**（或按快捷键 **`F7`**）。
  3. 点击游戏主菜单 **「浏览游戏」**，即可刷出房主创建的房间并直接加入。

### 3. 游戏内快捷键

| 快捷键 | 功能 |
| :---: | --- |
| `F6` | 在「完整控制窗口」与「圆形悬浮球」之间切换 |
| `F7` | 立即连接到当前输入框填写的局域网服务器（仅模组开启时生效） |
| `F8` | 将服务器 IP 输入框快速重置为 `127.0.0.1`（本机） |

### 4. 可选配置文件 `tes2_lanmod.ini`
如需固定默认连接地址或默认关闭模组，可在游戏根目录（`TheEscapists2.exe` 同级目录）新建 `tes2_lanmod.ini`（所有项均可省略）：

```ini
# 是否在启动游戏时默认开启模组（true / false，默认 true）
Enabled=true

# 默认连接的局域网服务器地址与端口（默认 127.0.0.1:5055）
ServerIp=127.0.0.1
ServerPort=5055

# 可选：自定义 Photon AppId（默认自动读取游戏内置 AppId）
# AppId=237e05b6-e2d4-4bb5-8685-bc3d2e5cf069
```

### 5. 一键卸载还原
再次双击 `TES2LanMod-Setup.exe`，输入 **`2`** 选择「卸载并还原原版」，即可用 `.tes2lan.bak` 无损恢复原版 `Assembly-CSharp.dll` 并清理模组文件（也可直接通过 Steam「验证游戏文件的完整性」恢复）。

---

## 架构与协议原理

### 运行时调用链

```text
Assembly-CSharp.dll (GlobalStart::Update 首指令 Cecil 静态注入)
  └─▶ LanModLoader.Bootstrap.Tick()
        └─▶ TES2LanMod.Core.Entry.Install()
              ├─▶ LanGUI (IMGUI 可拖拽窗口 / 圆形悬浮球 / 启停开关)
              ├─▶ Entry.PumpMainThreadRedirect() (主线程拦截 *.exitgames.com 并改道自建服)
              └─▶ PhotonLiteServer (内嵌 UDP 5055 服务端：ENet + Protocol16 + 原生 DH/AES)
```

### 核心技术突破摘要

| 模块 / 阶段 | 实测问题 | 解决方案 |
| --- | --- | --- |
| 注入方案 | Unity 5.5.0p4 (x86 Mono) 下 Doorstop / BepInEx 不触发且 `HarmonyLib.AccessTools` 静态构造崩溃 | 采用 Mono.Cecil 向 `GlobalStart::Update` 静态注入轻量引导器 `LanModLoader.dll`，零运行时 Hook 依赖 |
| ENet 可靠传输 | 旧 12B ACK 被 `EnetPeer` 静默丢弃，引发 300ms 指数退避重传风暴与会话误删 | 实现标准 20B `CT_ACK`（回传客户端 `pktTime`），并对同 `challenge` 重传 `CONNECT` 保留会话 |
| 公网路径劫持 | 游戏主菜单及建房强制调用 `ConnectToRegion(cn)` 直连 `ns-cn.exitgames.com:5058` | 在 Unity 主线程实时监测 `ServerAddress`，自动执行 `Disconnect()` 等状态回落后重连本地 `ConnectToMaster` |
| 跨端口跳服授权 | PUN 建房后从 MasterServer 断开并以新临时 UDP 端口重连 GameServer，原连接上下文丢失 | 引入基于 `221 Secret` / `225 UserId` 的 `_roomGrants` 跨 socket 授权表（60s TTL） |
| 加密 RPC 校验 | 建房成功瞬间 `ChatFeedManager` 调用 `PhotonView.RpcSecure` 强制要求已建立加密通道 | 处理 `InternalOp 0` (`InitEncryption`)，反射调用 `Photon3Unity3D.dll` 内置 `DiffieHellmanCryptoProvider` 完成 96B 公钥协商与 `0x80` 密文解密 |
| 入房完成回调 | 建房后卡在「正在创建游戏」10 秒超时离房 | 反编译 `NetworkingPeer::OnEvent` 确认仅当房主收到发给自身的 `EvJoin(255)`（含 `252=int[]`）才触发 `OnJoinedRoom()`，补齐自广播后秒进房间 |

详细逆向与协议实测记录见 [`docs/`](docs/) 目录（[注入实测](docs/injection-findings.md) · [连接路径](docs/connect-path-findings.md) · [认证与加密](docs/auth-encryption-findings.md) · [Photon 协议规范](docs/photon-protocol-spec.md)）。

---

## 仓库结构

```text
TES2-LanMod/
├── Directory.Build.props          # 统一探测 GameDir / ManagedDir / Photon3Unity3D.dll
├── build.ps1                      # 编译与离线桩校验脚本 (-CheckOnly)
├── make-workshop-package.ps1      # 一键构建单文件安装器 + 创意工坊引导包
├── core/                          # 【核心运行时】TES2LanMod.Core.dll (net35)
│   ├── Entry.cs                   #   生命周期、启停开关、主线程公网重定向、tes2_lanmod.ini 解析
│   └── LanGUI.cs                  #   可拖拽 IMGUI 窗口、程序化圆形悬浮球、热键与跨线程状态邮箱
├── loader/LanModLoader/           # 【引导层】Cecil 注入入口 LanModLoader.dll (net35)
├── src/                           # 【共享协议与网络层】
│   ├── PhotonServer/              #   PhotonLiteServer.cs（内嵌服务端与独立服务端共用唯一真源）
│   └── *.cs                       #   PUN 反射封装、局域网探测与可靠 UDP 通道（兼顾早期插件工程）
├── server/PhotonLite/             # 【独立服务端】轻量命令行壳 PhotonLite.exe（链接编译 PhotonLiteServer.cs）
├── package/                       # 【单文件安装器】TES2LanMod-Setup.exe (net472 + 内嵌 Cecil 与双 DLL)
├── workshop/                      # Steam 创意工坊 BBCode 描述文案与纯文本安装说明
├── stubcheck/                     # 零游戏依赖的离线编译桩校验工程
├── test/                          # 回环测试 (LoopbackTest) 与 Photon 握手/操作协议测试套件
├── tools/                         # Mono.Cecil IL 反编译 (IlDump)、元数据扫描与注入辅助工具
└── docs/                          # 逆向分析、协议抓包与里程碑实测文档
```

---

## 从源码构建与开发验证

### 环境要求
- Windows 10 / 11 + PowerShell
- [.NET 9 SDK](https://dotnet.microsoft.com/download)（用于驱动 MSBuild 构建 `net35` / `net472` / `net9.0` 多目标工程）

### 游戏目录自动发现
所有工程通过根目录 [`Directory.Build.props`](Directory.Build.props) 自动解析游戏依赖（`UnityEngine.dll`、`Photon3Unity3D.dll`），优先级如下：
1. MSBuild 显式参数：`-p:GameDir="D:\SteamLibrary\steamapps\common\The Escapists 2"`
2. 环境变量：`$env:TES2_GAME_DIR`
3. 常见 Steam 库默认路径自动探测
4. 仓库本地 `.build/` 目录回退

### 常用构建与测试命令

```powershell
# 1. 一键构建发布包（产出 dist\TES2LanMod-Setup.exe 与 dist\TES2LanMod-Workshop-Guide.zip）
.\make-workshop-package.ps1

# 2. 离线编译静态校验（无需本机安装游戏，使用 stubcheck 桩编译全套协议与网络代码）
.\build.ps1 -CheckOnly

# 3. 单独构建核心模块与独立命令行服务端
dotnet build core\TES2LanMod.Core.csproj -c Release
dotnet build server\PhotonLite\PhotonLite.csproj -c Release

# 4. 运行本地 UDP 回环自动化测试
dotnet run --project test\LoopbackTest.csproj

# 5. 安装器命令行无人值守用法
.\dist\TES2LanMod-Setup.exe --install --whatif --game "E:\...\The Escapists 2"
.\dist\TES2LanMod-Setup.exe --install --silent --game "E:\...\The Escapists 2"
.\dist\TES2LanMod-Setup.exe --uninstall --silent --game "E:\...\The Escapists 2"
```

---

## 常见问题与日志排查

遇到连接或建房问题时，可直接查看游戏根目录下的运行日志：
- `LanMod.log`：`LanModLoader` 引导加载日志（确认注入是否触发）。
- `LanMod.Core.log`：核心重定向、配置加载与内嵌 `PhotonLiteServer` 报文级日志。
- `TheEscapists2_Data\output_log.txt`：Unity 引擎与游戏本体 `NetworkingPeer` 日志。

**常见排查项**：
1. **客机「浏览游戏」看不到房间**：确认房主建房时游戏模式选的是**「公开」**而非「私人」；确认客机面板填的是房主真实的局域网 IPv4（如 `192.168.x.x`），且房主 Windows 防火墙已放行 `UDP 5055`。
2. **端口冲突**：若本机 `UDP 5055` 已被其他程序占用，可在游戏根目录新建 `tes2_lanmod.ini` 将房主和客机的 `ServerPort` 统一改为其他端口（如 `5058`）。
3. **暂时想玩官方原版联机**：无需卸载，直接点击游戏内面板顶部的 **「● 模组：已开启（点击关闭）」** 切换为关闭即可。
