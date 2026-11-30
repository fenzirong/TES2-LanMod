# 实机里程碑：内嵌服务端在游戏进程内跑通

时间：2026-11-29 20:25
游戏：The Escapists 2（Unity 5.5.0p4，x86，Steam）

## 实机日志（`<游戏>\LanMod.Core.log`）

```
=== TES2 LAN Core Install ===
app=Unity Root Domain
[redirect] 检测到传输层: PUN (Photon Unity Networking) 已加载
[photon] PUN 就绪：UseMyServer=True ConnectToMaster=True ConnectUsingSettings=True PeerConnect=True
重定向监视线程已启动（等待 ServerSettings 就绪）
ServerSettings 就绪（第 0 次轮询，appId=237e05b6…）
[photon] 已切到自建服 127.0.0.1:5055  app=237e***69
[photon] 当前 HostType=SelfHosted  ServerAddress=127.0.0.1  ServerPort=5055  AppID=237e***69
ApplyTo(127.0.0.1:5055) = True
已指向本机内嵌服务端，游戏下次 ConnectUsingSettings 会连到这里
[lite] 内嵌服务端已启动 udp/5055
embedded server = True on udp/5055
=== Install 完成 ===
```

端口确认：

```
LocalAddress  LocalPort  OwningProcess
0.0.0.0       5055       32100        ← 就是游戏进程本身
```

## 顺带解决了「AppId 从哪来」

之前扫描 `resources.assets` 得到 57 个候选 UUID，现在有了确定答案：

**游戏自带 AppId = `237e05b6-e2d4-4bb5-8685-bc3d2e5cf069`**

运行时由 `ServerSettings.AppID` 读出，会写进 `LanMod.Core.log`。

## 完整注入链（已验证）

```
Assembly-CSharp.dll  <Module>::.cctor  →  call LanModLoader.Bootstrap::Init()
        │                                 （Mono 会吞掉 cctor 里的异常，所以这里只起线程）
        └─ 后台线程 → ResolveBaseDir() → Assembly.LoadFrom("Managed\TES2LanMod.Core.dll")
                └─ TES2.LanMod.Core.Entry.Install()
                        ├─ Redirect.Detect()      → Photon (PUN)
                        ├─ PhotonLan.Init()       → UseMyServer/ConnectToMaster/ConnectUsingSettings 全部命中
                        ├─ StartRedirectWatcher() → 轮询 ServerSettings，就绪即 ApplyTo(127.0.0.1:5055)
                        └─ PhotonLiteServer.Start(5055)
```

> 注：最终选定的注入点是 `GlobalStart::Update`（每帧执行，且有幂等保护），
> 因为 `<Module>::.cctor` 里 `call` 到外部程序集会被 Mono 静默跳过。

## 部署清单（`TheEscapists2_Data\Managed\`）

| 文件 | 来源 | 大小 |
| --- | --- | --- |
| `Assembly-CSharp.dll` | 原始 + Cecil 注入 | 6,259,200 B |
| `LanModLoader.dll` | `loader\LanModLoader` | 6,144 B |
| `TES2LanMod.Core.dll` | `core\` | 34,816 B |
| `0Harmony.dll` | BepInEx 5.4.21 | 204,800 B |
| `MonoMod.RuntimeDetour.dll` | 同上 | 105,984 B |
| `MonoMod.Utils.dll` | 同上 | 187,904 B |
| `HarmonyXInterop.dll` | 同上 | 23,552 B |

`Assembly-CSharp.dll.bak` 是原始文件备份。

## 踩到的三个 Unity 5.5 专属坑

1. **`AppDomain.CurrentDomain.BaseDirectory` 返回 null**
   → `Path.Combine(null, ...)` 抛 `Argument cannot be null`。
   现在按 `argv[0]` → 当前目录 → `Assembly.Location` → TEMP 依次回退。
   这个坑曾经表现为「日志写不出来但游戏正常运行」，排查了很久。

2. **`<Module>::.cctor` 里调用外部程序集会被 Mono 静默跳过**
   → 换成注入 `GlobalStart::Update`（每帧执行 + 幂等保护）。

3. **Harmony 在 Unity 5.5 的 mono 2.0 上初始化失败**
   ```
   TypeInitializationException: HarmonyLib.AccessTools --->
   System.TypeLoadException: A type load exception has occurred
   ```
   → 放弃打补丁，改为「轮询 `PhotonServerSettings` 就绪后直接改指向」，
   完全不需要 Harmony 挂钩。这也更稳（不依赖 Harmony 兼容性）。

## 下一步

- [ ] 在游戏里点「在线联机」，观察内嵌服务端是否收到 CONNECT（需要人工操作 UI）
- [ ] 多机联机：Core 里 `ServerHost` 目前硬编码 `127.0.0.1`，需要改成可配置（读 `LanMod.ini`）
- [ ] 补齐游戏实际会发的操作码（`OpSetPropertiesOfActor/Room`、`OpGetGameList` 等）
- [ ] `Actors` 列表类型对齐（现在回空 `Dictionary<object,object>`，游戏可能要 `int[]`）