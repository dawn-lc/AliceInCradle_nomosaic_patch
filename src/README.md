# src/ — Alice In Cradle 去马赛克补丁 · 现代化重写

对上游 C++ 壳 + C# 子进程方案的**两个并行升级**（优化清单 #11 与 #19）：

| 子项目 | 形态 | 面向人群 |
|---|---|---|
| `AIC_nomosaic_tool/` | **C# WinForms 单文件工具**（net48，dnlib 内嵌进程内加载） | 想一键安装/卸载、带 GUI 的普通玩家 |
| `AIC_nomosaic_bepinex/` | **BepInEx 5 + HarmonyX 运行时插件**（net48） | 已装 BepInEx / 想要游戏更新免重装的玩家 |
| `AIC_patch_tester/` | 控制台验证器（net10，可直接在 Linux/CI 上跑） | CI 与开发者 |

## 为什么这两个产物都不是 .NET 10？

- **工具 → net48**：目标是玩家的 Windows 机器，Win10/11 自带 .NET Framework 4.8，双击即用零安装；换 net10 需要用户先装 Desktop Runtime 或自包含发布 100MB+。构建 SDK 用 .NET 10 编译 net48 目标完全没问题（SDK 版本 ≠ 目标框架）。
- **插件 → net48**：插件要被**游戏内的 Unity Mono 运行时**加载，Mono 无法加载 .NET 8/10 程序集，这是硬约束（Unity 2022.3 Mono ≈ netstandard2.1 级别）。
- **测试器 → net10.0**：跑在开发/CI 机器上，没有理由不用新版本。

## AIC_nomosaic_tool（friendly GUI 单文件）

```
AIC_nomosaic_tool.csproj   net48，dnlib.dll 作为 EmbeddedResource 打进 exe
Program.cs                 入口：单实例互斥 + AssemblyResolve 内存加载 dnlib
MosaicPatcher.cs           补丁核心（dnlib 进程内改 IL）
GameVersion.cs             globalgamemanagers 版本解析（逐行移植上游 version.h）
DebugConfig.cs             _debug.txt 编辑（逐行移植上游 debug_config.h）
GameFiles.cs               路径/占用检测/设置持久化/UAC 提权重启
ShaManifest.cs             完整性清单 _sha.txt：定位/只改不增同步/只读体检/.orig 还原
BepInExInstaller.cs        BepInEx 框架自动下载/校验/解压/落位（v2.7+，含本地 zip 回退）
MainForm.cs                主窗口（拖拽支持、记住路径、补丁状态显示、清单体检入口）
ShaManifestForm.cs         完整性清单体检窗口（只读）
DebugSettingsForm.cs       游戏调试设置窗口
app.manifest / App.config  高 DPI（PerMonitorV2）清单与运行时配置
```

相比上游的改进：dnlib 进程内调用（无临时文件释放、无 stdout 字符串 IPC）、
`File.Replace` 原子写回 + 自动备份 `.bak`、遍历全部 `ret` 返回点 + 返回类型校验、
大小写不敏感 + 嵌套类型搜索、Program Files 拒绝访问时 UAC 提权重启。

### 完整性清单同步（0.30+ 必需）

0.30 起游戏启动会校验 `AliceInCradle_Data/StreamingAssets/_sha.txt`（路径行 + SHA-256 行交替），
所以静态补丁改完 DLL 必须同步清单条目，否则进 `SceneCannotLaunch_InvalidEnviroment` 场景。
工具的处理边界（全部实现在 `ShaManifest.cs`，有 9 组合成回归 + 真实 0.30 验证）：

- **只改不增**：只在清单里找 `Managed/Assembly-CSharp.dll` 这一条并更新哈希；找不到就报告「未同步」而不是追加条目；
- **幂等**：哈希已一致时判 `Unchanged`，不写盘、不改 mtime；
- **可回滚**：首次写盘前留 `_sha.txt.orig`，卸载优先用它逐字节还原；备份过期（游戏更新换过清单）时拒绝整份还原，只修正目标条目（`IsSameManifestExceptTarget` 守住这一条）；
- **双名回退**：`_sha.txt` 不存在时回退 `hash.txt`（格式相同）；
- **严格校验**：拒绝 `..` 段、绝对路径、错误格式哈希，只读体检会把它们单独列出；
- **只读体检**：菜单「完整性清单体检(&S)…」不写任何文件，报告条目数/不一致/读不到/非法/奇数尾行与明细（最多列 200 条）。

高 DPI：exe 内嵌 `app.manifest`（`dpiAware=true` + `PerMonitorV2`），并在 `App.config` 里给 WinForms 加
`DpiAwareness=PerMonitorV2`，高分屏下界面不糊、不串行。

### BepInEx 自动安装与自动更新（v2.8+）

「② 安装 BepInEx 框架」把"先去 GitHub 找 BepInEx、再判断要不要升级"全部接管。
**工具代码里没有写死任何 BepInEx 版本号或哈希** —— 装哪个版本、用什么哈希校验，都是运行时从 GitHub 取的。

#### 版本从哪来（`BepInExRelease.cs`）

三级通道，逐级退让：

1. **API 主通道**：`GET https://api.github.com/repos/BepInEx/BepInEx/releases/latest`
   → `tag_name`（版本）+ `assets[]`（资源名、`size`、`digest: sha256:…`、`browser_download_url`）。
   资源按**规则**挑而不是拼名字：`BepInEx_win_x64_*` 优先、回退 `BepInEx_x64_*`，
   排除 `Patcher` / `x86` / `linux` / `macos` / `_be`（bleeding-edge）。
2. **兜底通道（403 限流时）**：`HEAD releases/latest` 不跟随重定向，从 302 的 `Location` 解析 tag，
   再按候选名（`_win_x64_<v>.zip` / `_x64_<v>.zip` / `…<v>.0.zip`）HEAD 探测真实资源；
   这条通道拿不到官方 digest，改由「大小 + 包结构 + 版本绑定」校验。
3. **元数据缓存**：`cache/latest-release.json`。自动检查 6 小时内直接复用（不联网）；
   联网失败时退回旧缓存并在状态栏注明。**只有带官方 `digest` 的记录才会落盘**：
   兜底通道拿不到摘要，它的结果只在内存里复用 10 分钟，避免把「无摘要」状态固化 6 小时、
   让后续安装悄悄降级校验；磁盘上若残留这类旧记录，超过 15 分钟即作废重查。

可选：设置环境变量 `GITHUB_TOKEN` 把 API 限额从 60 次/小时抬到 5000 次/小时。

#### 完整性怎么校验（不写死哈希，强度不降）

| 层级 | 手段 | 场景 |
|---|---|---|
| 主 | GitHub 官方 `digest`（sha256） | API 通道（绝大多数情况） |
| 次 | `size` 必须等于 API 值 + zip 必须含 `winhttp.dll`/`doorstop_config.ini`/`BepInEx/core/BepInEx.dll` + **包内 `BepInEx.dll` 版本 == 目标版本** | 兜底通道（无 digest）/ 本地 zip |
| 缓存 | 首次下载后写旁注 `<zip>.sha256`（实测哈希 + 版本）；无 digest 时缓存必须与旁注一致 | 复用缓存 / 离线安装 |
| 落盘 | 写完复核盘上版本 == 包内版本、`winhttp.dll` 存在 | 所有安装路径 |

「包内版本 == 目标版本」同时挡住「用最新版元数据配一个旧包」的拼接。

#### 自动检查与自动更新

- 启动后（窗体显示时）若**已装** BepInEx：读 `BepInEx/core/BepInEx.dll` 的版本资源（`FileVersionInfo`）
  与最新版比较；有新版且 **游戏未运行** → 静默下载并更新，状态栏显示进度，**不弹模态框**；
  游戏在跑则只提示「请关闭游戏后点 ② 更新」。
- 已是最新 → 状态栏一行「BepInEx x 已是最新」，不下载任何东西。
- 已装版本比最新版还新（用户自装 beta）→ **不降级**。
- 版本读不出（第三方构建）→ 视为「版本未知」，**不自动覆盖**，按钮提示「点击重装/修复」。
- 主界面复选框「启动时自动检查并更新 BepInEx」可关（写 `%AppData%\AIC_nomosaic_tool\settings.txt`
  的 `AutoUpdateBepInEx=0`）；关掉后仍可点 ② 或菜单「工具 → 检查 BepInEx 更新」手动触发。
- ② 按钮文案随状态变：未装「安装…（自动下载最新版）」／已装「BepInEx x（已是最新）」／
  有新版「BepInEx x → y（点击更新）」／版本未知「版本未知（点击重装/修复）」。

#### 菜单与离线路径

- `工具 → 检查 BepInEx 更新…`：只查询并报告，不写盘。
- `工具 → 安装或更新 BepInEx 框架…`：等同点 ②（强制刷新版本信息）。
- `工具 → 从本地 zip 安装 BepInEx…`：离线兜底，版本从包内读，不预设。
- `工具 → 从缓存离线安装 BepInEx…`：完全断网时用已校验过的缓存包安装。

安装只写 `winhttp.dll` / `doorstop_config.ini` / `.doorstop_version` / `BepInEx\`，
**不碰游戏本体**，也不覆盖 `BepInEx\config` 与 `BepInEx\plugins\`（升级时配置与插件原样保留）。

#### 开发期验证（发布前必跑）

改动这条链路（查询 / 校验 / 自动更新 / UI 触发点）后，推送前跑一次：

```bash
dotnet test tests/AIC_nomosaic_tool.Tests -c Release      # 退出码 0 = 全绿（Skip 不算失败）
```

33 个 xUnit 用例：两条元数据通道、版本比较（Theory 7 组）、全新安装 / 本地 zip / 离线缓存、
旧版升级、版本绑定拒绝、损坏包、旁注守卫、脏缓存自愈、兜底不落盘、游戏占用、
UI 四态（未装 / 已最新 / 关自动更新 / 切换目录）、真机只读。
逐项见 `tests/CHECKLIST.md`，说明见 `tests/README.md`。

测试项目通过 `InternalsVisibleTo` 直接引用工具内部类型（不是反射字符串），改签名会编译失败；
用例串行执行，并把自己的缓存目录与 `settings.txt` 沙箱化后还原。

约定：**本地全绿才推送，一次推送**；等 CI 用 `pwsh` 后台作业而不是轮询：

```powershell
gh run watch <run-id> --exit-status --interval 10   # run_in_background=true
```

然后继续做别的活，需要结果时 `job_output(wait=true)` 收一次。CI 绿了再同步 M 副本与游戏内插件。

构建（任何装有 .NET 8/10 SDK 的机器，含 Linux）：
```bash
dotnet build src/AIC_nomosaic_tool -c Release
# 产物: src/AIC_nomosaic_tool/bin/Release/net48/AIC_nomosaic_tool.exe
# 或仓库根目录一键构建: dotnet build AIC_Nomosaic.sln -c Release
```

## AIC_nomosaic_bepinex（运行时插件）

原理：HarmonyX 运行时补丁（v2.6 起统一收敛为"目标解析 + 分层钩子 + 补丁清单日志"）：

- **去码**：Prefix 短路 `nel.MosaicShower.FnDrawMosaic`（反编译实测：该方法是普通角色经
  `BindCam` 委托与 `drawToMesh` 的共同入口，且调用方丢弃返回值，短路无副作用）；
- **资源替换**：三层钩子 —— 引擎加载层 `AssetBundle.LoadAsset(string)` / `(string, Type)`
  （实测引擎泛型 `LoadAsset<T>` 内部就调非泛型版本）+ 异步层 `AssetBundleRequest.asset` getter
  + 游戏包装层 `XX.MImage..ctor(Texture)`（0.30 里 `get_Tx` 有 92 处调用，是纹理总入口）；
- **容错定位**：`TargetResolver` 三级回退找类型/方法，每个钩子独立失败并打印目标签名，
  启动时输出"已挂载 / 未挂载 / Harmony 生效方法 ×N"清单，用户日志即可定位缺失层；
- **游戏内独立设置页（v2.10+）**：`nel.UiCFG` 构造后自建一个子页（与游戏「键位设置」同款）
  铺三行 `CfgEntry`（去码 / 资源替换 / Dump），并在 general 页尾部加「插件设置」入口按钮；
  标题走语言表注册、值变更在 `UiCFG.changeConfigValue` 前缀里拦截 → 见
  [SettingsUi.cs](AIC_nomosaic_bepinex/SettingsUi.cs) 与 [docs/HARMONY.md](../docs/HARMONY.md) 第 7 节；
- **调试文件桥（v2.9+，默认关闭）**：`Debug.EnableFileBridge=true` 后，主线程每 10 帧读
  `BepInEx/AIC_debug_cmd.txt` 执行命令、写回 `AIC_debug_out.txt`（另有桥内截图 `SHOT`），
  用于不开键鼠/不看画面也能读插件补丁状态、进设置页、查 Unity 对象 → 命令参考见
  [docs/DEBUG.md](../docs/DEBUG.md)，实现见 [DebugBridge.cs](AIC_nomosaic_bepinex/DebugBridge.cs)。

不做文件修改 → **游戏更新后不用重打**，删掉 dll 即还原；也能与静态补丁共存
（Harmony 层优先生效，卸载插件后静态补丁仍继续工作）。
钩子为什么挂在这些方法上、反编译 IL 证据与运行时验证见 [docs/HARMONY.md](../docs/HARMONY.md)。

```bash
dotnet build src/AIC_nomosaic_bepinex -c Release
# 产物: src/AIC_nomosaic_bepinex/bin/Release/net48/AIC_nomosaic_bepinex.dll
```

安装（当前插件版本 **2.10.0**）：
1. 用工具点「② 安装 BepInEx 框架（自动下载最新版）」——自动装好 GitHub 上最新的 BepInEx 5 正式版（见上节）；
   手动方式：从 [BepInEx releases](https://github.com/BepInEx/BepInEx/releases) 取最新 Windows x64 包解压到游戏目录，先启动一次游戏完成初始化；
2. 把 `AIC_nomosaic_bepinex.dll` 放进 `BepInEx/plugins/`（或直接用工具「③ 释放去码插件」）；
3. 开关：`BepInEx/config/me.dawnlc.aic.nomosaic.cfg`（或 F1 配置管理器热切换），或游戏内独立「插件设置」页。

找不到 `MosaicShower.FnDrawMosaic` 时插件只写日志、不打补丁、不崩溃（`TargetMethod()`/`Prepare` 防护）。

### 内置资源替换（参考 XiaoMiaoICa mod，通用化实现）

拦截 `AssetBundle.LoadAsset`（两个非泛型重载）的返回值：结果为 `Texture2D`/`Sprite` 且
资源名包含某个关键字时，用磁盘 PNG 重建纹理顶掉原资源（Sprite 沿用原图的
pivot/pixelsPerUnit，高清替换图不会改变世界显示尺寸；参考替换实现只支持固定 pivot）。

用法：
1. 首次启动后编辑器会把说明写到 `BepInEx/plugins/AIC_NoMosaic_Resources/Replace/README.txt`；
2. 在插件配置里打开 `ResourceReplace.DumpLoadedTextures`，启动游戏后原生贴图会导出
   到 `AIC_NoMosaic_Resources/Dump/`（文件名即资源名，sprite 为裁剪矩形）；找到目标资源名后关闭该开关；
3. 把替换图（png/jpg，文件名去掉扩展名 = 资源关键字，不区分大小写子串匹配）放进 `Replace/` 目录；
4. 删除图片即还原；替换时机在资源进内存时，对已显示中的资源需重新进场景/重启后生效。

替换与去码为两个独立配置节（`ResourceReplace` / `General`），互不牵连。

### 游戏内独立设置页（v2.10+）

装好插件后，进游戏「设置 → 基础设置/游戏难度」页，底部会多出一个 `插件设置` 按钮；
点进去是插件自己的设置页（与游戏自带「键位设置」同款子页，进入时页签栏隐藏）：

| 行标题 | 对应配置 | 作用 |
|---|---|---|
| `去除马赛克`（英：`Remove Mosaic`） | `[General] Enabled` | 去码总开关 |
| `替换贴图`（英：`Replace Textures`） | `[ResourceReplace] Enabled` | 内置资源替换 |
| `导出贴图`（英：`Dump Textures`） | `[ResourceReplace] DumpLoadedTextures` | 导出原生纹理（排查用） |

页尾是 `返回` 按钮（回到 general 页）。改动即时生效并写回
`BepInEx/config/me.dawnlc.aic.nomosaic.cfg`（与配置管理器同一份文件）。
实现方式（反编译依据、三个必须避开的坑：标题语言表 / 插件对象被场景销毁 /
页签栏不能在运行时 Remake）见 [docs/HARMONY.md](../docs/HARMONY.md) 第 7 节；实机截图：
[docs/assets/settings-ui.png](../docs/assets/settings-ui.png)。

### 调试文件桥（v2.9+，默认关闭；`UI.*` 命令 v2.10 补齐）

`BepInEx/config/me.dawnlc.aic.nomosaic.cfg` 里设置 `[Debug] EnableFileBridge = true` 后，
插件在主线程每 10 帧检查一次 `BepInEx/AIC_debug_cmd.txt`：逐行执行命令，把结果写到
`BepInEx/AIC_debug_out.txt`（以 `##END##` 结尾），`AIC_debug_state.txt` 是心跳。

```text
PING / FRAME / STATE / HANDLES             # 版本、帧号、补丁与句柄状态
LOG <文本>                                 # 往 BepInEx 日志里留标记
TYPES <子串> / MEMBERS <类型> / FIND <类型>  # 反射查类型/成员/场景对象（FIND 绑定 @objN）
GET / CALL <表达式> / SET <表达式> = <表达式> # 迷你表达式求值（@句柄、.字段、.方法(...)、[i]）
HANDLE <名字> <表达式> / DUMP <表达式>       # 绑定句柄 / 递归展开对象
UI.CFG / WAIT.CFG [ms]                     # 打开游戏设置界面（后者等标题就绪）
UI.TAB aic / UI.TAB back                   # 打开插件独立页 / 返回 general 页
UI.STATE / UI.ENTRIES <categ> / UI.CLICK <key>
UI.SET <key> <值>                          # 走控件自身回调改值（含重绘）
FAMS                                       # 六个语言家族的文案注册情况
SHOT [绝对路径] / SHOT.FILE <路径>          # 排队截图 / 查截图文件是否已落盘
```

它只用于排障，默认关闭。**完整命令参考、表达式语法、客户端示例与已知坑见
[docs/DEBUG.md](../docs/DEBUG.md)**；设计取舍与实机验证记录见 [docs/HARMONY.md](../docs/HARMONY.md) 第 8 节。
另有 `[Debug] Verbose`（默认 false）：打印设置页注入/行构建的细节日志。

### 兼容性策略（BepInEx / Unity 跨版本）

- **API 面**：只用 BepInEx 5.x 全系稳定 API（`BepInPlugin` / `BaseUnityPlugin` /
  `Config` / `Paths` / `ManualLogSource`）；编译锚 5.4.21、运行实测 5.4.22 / 5.4.23.6（工具自动安装的就是后者），
  5.4.x 其余小版本二进制兼容。BepInEx 6 仍无稳定 GA，不做无验证支持宣称。
- **补丁目标**：`AssetBundle.LoadAsset` 重载**运行期动态定位**（遍历排除泛型定义 +
  逐参比对），逐重载 try-catch 隔离——引擎升级增删重载时单重载降级告警、整体不失效；
  定位与注入全部手动 `harmony.Patch`（PatchAll/attribute 在 HarmonyX 下有静默跳过与
  泛型歧义两类坑）。
- **引擎 API 桥**：PNG 编解码走反射双通道（优先静态 `ImageConversion`，回落
  `Texture2D` 实例 legacy 方法），未来引擎移除 legacy API 仍可用；RGBA32/
  `Graphics.Blit`/`RenderTexture` 为远古以来的稳定面。
- **运行时 fail-soft**：资源替换 Postfix 整体吞异常（一次性告警），任何替换失败都
  不会打断游戏自身的资源加载；去码与替换互不牵连。
- 启动日志常驻一行**环境指纹**（BepInEx 程序集版本 / Unity 版本），回报问题只需
  附上该行 + 首条 Error。

## AIC_patch_tester（补丁逻辑验证器）

对真实 `Assembly-CSharp.dll` 执行 Inspect → 翻转 → 幂等 → round-trip 校验，非 0 退出码：
```bash
dotnet run --project src/AIC_patch_tester -c Release -- path/to/Assembly-CSharp.dll
```

除真实 DLL 外还会跑一组**不依赖游戏目录的合成用例**（CI 必跑）：MosaicPatcher 定位/翻转/幂等、
GameVersion 头解析、BepInExDeployer 释放/覆盖/移除，以及本次新增的 9 组 `_sha.txt` 清单用例
（双名回退 / 只改不增 / 无变更不写盘 / 大小写哈希 / CRLF+奇数尾行 / 体检计数与越界防护 / `.orig` 还原）。

只读核对真实游戏的完整性清单（不写任何文件，适合排查「装完进不去游戏」）：

```bash
dotnet src/AIC_patch_tester/bin/Release/net10.0/AIC_patch_tester.dll --inspect "E:\Game\AliceInCradle\AliceInCradle_ver030"
# 输出：条目总数 / 哈希不一致 / 读不到文件 / 非法条目 / 奇数尾行 / 目标条目记录值 vs 磁盘实际值
```
CI（`.github/workflows/build.yml`）会在 windows-latest 上构建全部三个项目，
并自动展开仓库内 ver027b/ver028b/ver029b2 三个补丁 DLL 跑验证，同时产出 `SHA256SUMS`
供使用者核对发布完整性。