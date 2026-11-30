# 注入方式实测结论（The Escapists 2 / Unity 5.5.0p4）

结论先行：**BepInEx 5 的 Doorstop 注入在这个游戏上完全无效，必须改 `Assembly-CSharp.dll`。**

## 1. 环境事实

| 项 | 值 |
| --- | --- |
| Unity | **5.5.0p4**（`globalgamemanagers` 版本串，2017 年） |
| Mono 运行时 | `TheEscapists2_Data\Mono\mono.dll`（**不是** `mono-2.0.dll`） |
| 游戏 exe | x86 (32 位) |
| 目标程序集 | `TheEscapists2_Data\Managed\Assembly-CSharp.dll` 6,405,120 B |

## 2. Doorstop 为什么失败（探针实测）

写了一个 `Marker.dll`，约定两个入口：

```csharp
namespace Doorstop  { public class Entrypoint { public static void Start() {...} } }  // doorstop 4.x
namespace Preloader { public class Entrypoint { public static void Start() {...} } }  // doorstop 3.x
```

让 doorstop 的 `targetAssembly` 指向它，游戏启动后检查 marker 文件。

**结果：marker 从未生成。**

同时用 `Get-Process -Module` 确认：

```
WINHTTP.dll     E:\...\The Escapists 2\WINHTTP.dll     ← 注入器确实被加载了
VERSION.dll     E:\...\The Escapists 2\VERSION.dll     ← 换代理名也一样加载
```

即：**代理 DLL 加载了，DllMain 执行了，但它从未去执行 target assembly。**

已排除的因素（全部实测过）：

| 尝试 | 结果 |
| --- | --- |
| BepInEx 5.4.23.6（doorstop 4.6，ini `[General]`) | 失败 |
| BepInEx 5.4.21（doorstop 3.x，ini `[UnityDoorstop]`) | 失败 |
| 代理名换 `version.dll`（必然被加载） | 失败 |
| `mono.dll` 复制到 exe 同级 | 失败 |
| ini 里设 `dllSearchPathOverride=TheEscapists2_Data\Mono` | 失败 |

字符串检查（Unicode，因为 ASCII 搜不到）确认 doorstop 里确实有
`doorstop_config.ini` / `targetAssembly` / `target_assembly` / `DOORSTOP_DISABLE`
/ `DOORSTOP_INVOKE_DLL_PATH` / `DOORSTOP_MANAGED_FOLDER_DIR`，
所以不是配置项名字对不上。

**判断**：doorstop 依赖 hook `mono_jit_init`，Unity 5.5 的 mono 加载时序与它不兼容。

## 3. 直接改程序集：可行

用 Mono.Cecil 往 `<Module>::.cctor`（模块初始化器）插入一段调用：

```csharp
// 工具：tools/InjectProbe
var cctor = moduleType.Methods.FirstOrDefault(m => m.Name == ".cctor" && m.IsStatic);
// 不存在就创建（Private | Static | HideBySig | SpecialName | RTSpecialName）
il.InsertBefore(ret, il.Create(OpCodes.Ldstr, markerPath));
il.InsertBefore(ret, il.Create(OpCodes.Ldstr, "cctor-hit\n"));
il.InsertBefore(ret, il.Create(OpCodes.Call, appendAllText));
```

覆盖到游戏后启动，**marker 文件成功生成**：

```
hit_200752.txt  ->  cctor-hit
```

游戏正常运行，没有崩溃。恢复备份后 `Get-FileHash` 与原文件一致。

### 两个实现要点

1. **Cecil 写回需要程序集解析器**，否则报
   `AssemblyResolutionException: Failed to resolve assembly: 'UnityEngine, Version=0.0.0.0'`：

   ```csharp
   var resolver = new DefaultAssemblyResolver();
   resolver.AddSearchDirectory(Path.GetDirectoryName(dllPath));
   AssemblyDefinition.ReadAssembly(dll, new ReaderParameters { AssemblyResolver = resolver });
   ```

2. **别写 `%TEMP%`**：对 `Assembly-CSharp.patched.dll` 这种名字写入临时目录会被
   安全软件拦成 `UnauthorizedAccessException`，写到工程目录或游戏同目录都可以。

## 4. 这解释了社区的做法

Workshop 上那个 5,600 订阅的 8 人联机 mod（id `3681245163`）说明里写的是：

> 将本 Mod 文件夹(`…\workshop\content\641990\3681245163`)中的 **Assembly-CSharp.dll
> 替换**游戏目录 `TheEscapists2_Data\Managed` 下的同名文件。

同一 Unity 版本、同一注入障碍 —— 他们也走不了 BepInEx，只能换程序集。

## 5. 下一步方案

```
Assembly-CSharp.dll（Cecil 注入 <Module>::.cctor）
        └─ call LanModLoader.Bootstrap.Init()
                ├─ Assembly.LoadFrom("Managed\0Harmony.dll")
                ├─ Assembly.LoadFrom("Managed\TES2LanMod.Core.dll")
                └─ 执行 Harmony patch + 启动内嵌 PhotonLite
```

- `LanModLoader.dll` 与 `0Harmony.dll` 放 `TheEscapists2_Data\Managed\`
- 注入的调用必须包 try/catch，加载失败不能让游戏起不来
- **所有联机玩家必须用同一个 patched `Assembly-CSharp.dll`**（版本一致性），
  这也是社区 mod 说明里强调"所有玩家均需替换该文件"的原因
- 分发仍走已做好的 Setup.exe / Workshop 一键安装脚本