# 上游更新追踪与采纳记录

> 追踪对象：[`LhyCloud/AliceInCradle_nomosaic_patch`](https://github.com/LhyCloud/AliceInCradle_nomosaic_patch)
> 检查时间：**2026-12-13**；上游 HEAD：`e7d1838`（2026-12-11）；最新 tag：**v1.3.0 = `50231fe`**（2026-11-04）
> 本仓库分叉点：`959c72e`（2026-10-09，"Update README.md"）。分叉后上游共 **24 个提交**。
> 本文记录「上游改了什么 → 我们采纳了什么 / 为什么不采纳」，以及 Harmony 在本项目的能力边界。

---

## 一、上游在分叉之后做了什么

| 提交 / 时间 | 内容 |
|---|---|
| `aad0431` … `50231fe`（2026-11-04） | **v1.3.0**：新增自制启动器 `AIC_Launcher`、虚拟机检测绕过 `VmPatchWindow.h`、清单重算 `ShaRecalcWindow.h`，并删除「各版本补丁」目录 |
| `f5098ce`（v1.3.0 前） | 删除 `各版本补丁/`（历史上按版本分发的静态 DLL 压缩包） |
| `5c29455`→`8e52a65`→`69f8c72` 等 | 源码目录先删后传（`Delete 自动补丁工具源码` → `重新上传源码`），历史可读性变差 |
| `363250d` | 新增 `README_zh-TW.md`；README 增加 WARNING 声明与「许可证与使用限制」 |
| `92fcb1f`、`e7d1838` 等 | screenshots、README 反复修订 |

`959c72e..e7d1838` 的 diff 统计为 **122 个文件、+3086 / −372 行**，其中绝大部分是删除 `bin/ obj/ .tlog/ .pdb/ .iobj` 等构建缓存、随后又「重新上传源码」带来的噪声——上游仓库卫生问题（本仓库 `docs/OPTIMIZATION.md` #14）到 v1.3.0 仍未改善。

### v1.3.0 的三项新功能（与我们相关的部分）

1. **自制启动器 `AIC_Launcher`**
   `AliceInCradle.exe` 被替换为自研 launcher：加载 `UnityPlayer.dll` 并调用 `UnityMain`，原 exe 备份为 `.bak`。
   动机是绕开原启动器（约 12.9 MB）里的虚拟机检测壳——**不换启动器，内层 IL 补丁在注入前就会退出**。
2. **虚拟机检测绕过（`-vm install|uninstall`）**
   静态修改 `unsafeAssem.dll` 的硬件校验，并把 `XX.IN::Awake` 里的 `ldc.i4.0` 改为 `ldc.i4.1`。
   CLI：`AIC_nomosaic_patch_cmd.exe -vm install -dll "…\AliceInCradle_Data\Managed\unsafeAssem.dll"`。
   上游 README 明确写着「官方不建议在虚拟机游玩，仅供研究」。
3. **清单重算 `ShaRecalcWindow.h`**
   改完 DLL 后整份重算 `AliceInCradle_Data\StreamingAssets\_sha.txt` 的哈希，否则 0.30 起游戏启动会走
   `SceneCannotLaunch_InvalidEnviroment` 场景（完整性校验失败）。

---

## 二、与我们当前实现的对照

| 上游做法 | 本仓库现状 | 结论 |
|---|---|---|
| C++ 壳 + `%TEMP%` 释放 + 隐藏子进程 + stdout 字符串 IPC | 已重写为 C# WinForms 单文件（dnlib 进程内） | 不回头（`docs/OPTIMIZATION.md` #11） |
| 打补丁后必须同步 `_sha.txt` | **本次补齐**：`ShaManifest.cs` 静态补丁后自动更新目标条目 | ✅ 采纳 |
| 清单整份重算（全文件重写） | **只更新目标条目**，其余行字节不动；首次写盘才留 `.orig`，卸载还原 | 采纳思路、缩小写面 |
| 硬编码 `_sha.txt` 单文件名 | 双名回退：`_sha.txt` 优先、`hash.txt` 兜底 | ✅ 采纳 |
| 界面无高 DPI 处理 | `app.manifest`（PerMonitorV2）+ `App.config`（`DpiAwareness=PerMonitorV2`） | ✅ 采纳 |
| 无清单只读体检、无合成回归 | 菜单「完整性清单体检(&S)…」+ `--inspect` CLI + 9 组合成用例（CI 必跑） | ✅ 采纳 |
| 自制启动器替换游戏主程序 | BepInEx 插件运行时不改文件；静态补丁只改 `Assembly-CSharp.dll` | ❌ 不采纳（见下文） |
| 虚拟机检测绕过 | 未提供 | ❌ 不采纳（见下文） |
| README 多语言 | 仅中文 README（不做多语言） | ❌ 不采纳 |

---

## 三、本次已实施（A1–A7）

| 编号 | 内容 | 落点 |
|---|---|---|
| A1 | 双名清单路径回退（`_sha.txt` → `hash.txt`） | `ShaManifest.FindManifestPath` |
| A2 | 静态补丁后「只改不增」同步清单条目 + 只读体检；`.orig` 备份过期时拒绝整份还原（只修正目标条目） | `ShaManifest.UpdateEntry` / `Inspect` / `IsSameManifestExceptTarget`、`MainForm.PerformPatchWork` |
| A3 | 清单体检对话框（只读，含计数与明细） | `ShaManifestForm.cs` |
| A4 | 高 DPI 支持 | `app.manifest`、`App.config`、csproj |
| A5 | 文档：本文 + README 免责/上游关系/FAQ、`docs/OPTIMIZATION.md` 附录 | `docs/`、`README.md` |
| A6 | 合成回归：路径回退 / 只改不增 / 无变更不写盘 / 大小写 / CRLF+奇数尾行 / 体检越界防护 / `.orig` 还原 | `AIC_patch_tester` 的 `RunShaManifestSyntheticTests` |
| A7 | 兼容性措辞统一为「静态补丁已实测 0.23–0.30」 | README、关于框 |

**未做**（有意为之）：不跟随上游改版本号（本仓库工具 2.4.0 / 插件 2.5.2 是独立版本线）、不改 CI 构建与发布步骤、不动 `MosaicPatcher.cs` 与插件代码。

---

## 四、明确不采纳

### 1. 虚拟机检测绕过
- 性质上是**绕过游戏的反虚拟化/反调试保护**，与我们「打完补丁就诚实同步清单、不隐藏改动」的路线直接冲突。
- 技术上也不完整：外层检测在原启动器（12.9 MB 原生壳）里，游戏在 Mono 注入前就会退出，因此上游必须**连带替换游戏主程序**才成立；本项目只做托管层，无法在不换启动器的情况下真正生效。
- 若玩家确有虚拟机需求，应直接使用上游 v1.3.0 的 `-vm install` 流程，由上游对其行为负责。

### 2. 自制启动器
- 替换 `AliceInCradle.exe` 意味着游戏每次更新都要重新替换、失败即无法启动，还改变启动链（存档/云同步路径不变但排查困难）。
- 我们的 BepInEx 插件路线已经解决了它的核心收益（游戏更新免重打），静态工具也保留「一键卸载回原始 DLL」的退路，没有必要再引入一个主程序级 shim。

### 3. 整份清单重算
- 全文件重写把「已知差异」扩散成「全部条目都可能被无意改写」，出问题难定位、回滚面大。
- 我们只改目标条目并保留 `.orig`，卸载时逐字节还原；体检对话框可以直接报告差异。

---

## 五、Harmony 在本项目的能力边界（再评估）

| 候选用途 | 结论 | 理由 |
|---|---|---|
| Prefix 掉 `XX.SHAChecker::checkInit()`（跳过 `_sha.txt` 校验） | ❌ 不采用 | 等于关掉反篡改；与我们「改了就同步清单」的诚实路线冲突，也会让静态补丁与插件都能静默改文件、破坏可验证性 |
| Harmony 版虚拟机判定（改 `XX.IN::Awake` 内层标志） | ⚠️ 技术上可行、收益为 0 | 外层原生启动器检测在注入前就生效，Harmony 只能动托管层；不足以实现上游那套绕过 |
| 运行时热改 `debug.txt` | ❌ 不需要 | 游戏自带 `nel.NelActiveDebugger::ReloadF9`：改完文件按 F9 即重载，无需 Hook |
| 现有用途（已实现） | ✅ 继续 | `nel.MosaicShower.FnDrawMosaic` Prefix 短路 + `AssetBundle.LoadAsset` 两个重载的 Postfix 资源替换 |

**补充结论**：Harmony 的最大价值已经落在现有插件里（免改文件、热开关、资源替换）。
插件 v2.6 的钩子设计、反编译 IL 证据与运行时验证见 [HARMONY.md](HARMONY.md)。静态工具与测试器都是离线 dnlib 处理，**不能使用 Harmony**，因此「清单同步 + 只读体检」这类能力只能在静态工具里用 dnlib 实现——这也是本次把清单逻辑放在 `ShaManifest.cs` 的原因。

---

## 六、实测证据（2026-12-13）

游戏本体：`E:\Game\AliceInCradle` 下三个版本（`AliceInCradle_v009n` / `v020s` / `ver030`）。

- **0.30 清单**：`AliceInCradle_Data\StreamingAssets\_sha.txt` 共 **31 条 / 62 行 / 2824 字节**，31 条哈希全部与磁盘一致；
  含 `Managed/Assembly-CSharp.dll`（`e038781a…5cd541`）与 `Managed/unsafeAssem.dll`（`4a76d01a…b114e`）。
  **没有 `hash.txt`**（双名回退是给老版本/未来改名留的余量）。
- **0.30 只读核对**（`--inspect`）：条目 31、不一致 0、读不到 0、非法 0、无奇数尾行，目标条目哈希与磁盘一致。
- **v020s / v009n**：无 `_sha.txt`（该时期游戏不做完整性校验），`--inspect` 只输出「未找到清单文件」，不创建任何文件。
- **静态补丁回归**：0.23a / 0.24a / 0.27b / 0.28b / 0.29b2 五个历史补丁 DLL 全部通过 Inspect→翻转→幂等→round-trip（`AIC_patch_tester`）。
- **0.30 全流程**（临时副本 + 真实 GUI 自动化）：安装后 DLL 被改写、`.bak` 生成、`_sha.txt` 中 `Assembly-CSharp` 条目哈希同步更新、`.orig` 生成；
  卸载后 DLL 与原始文件**逐字节一致**（mtime 保留）、`_sha.txt` **逐字节还原**、`.bak/.orig` 无残留。
- **DPI 产物**：exe 内嵌 manifest 含 `dpiAware=true` 与 `PerMonitorV2`，`AIC_nomosaic_tool.exe.config` 含 `DpiAwareness=PerMonitorV2`。
- **过期 `.orig` 场景**（真实 GUI，临时副本）：安装后手工篡改清单另一条（模拟游戏更新换表）再卸载 —— 还原后
  DLL 与原始文件一致、目标条目哈希回到原值、被篡改的那条保持不动（证明没有拿旧表覆盖新表）、`.bak` 清理干净。

> 注：以上写盘测试全部在 `%TEMP%` 下的游戏目录副本上完成；真实 0.30 目录只做只读核对。

---

## 七、如何复查上游

```bash
git clone https://github.com/LhyCloud/AliceInCradle_nomosaic_patch upstream
cd upstream
git log --oneline -25                 # 看分叉后提交
git rev-parse v1.3.0                  # 最新 tag 指向
git show v1.3.0:README.md | head -60  # 功能与免责声明
git diff --stat 959c72e..HEAD         # 与本仓库分叉点的差异
```

本仓库复查清单（每次上游有动静时）：

1. `git log 959c72e..upstream/HEAD` 有无新的机制性改动（不只是 README）；
2. 若上游再改清单格式，先跑 `dotnet src/AIC_patch_tester/bin/Release/net10.0/AIC_patch_tester.dll --inspect <游戏根目录>` 看真实清单是否仍兼容；
3. 新增能力若涉及「绕过检测/替换主程序/整份重写文件」，默认不采纳，先在本文件记录理由。

---

## 八、许可与再分发（重要）

- 上游从 v1.3.0 起在 README 里明确：**仓库未采用开源许可证，作者保留全部权利**；允许个人下载/使用/自行编译与转载仓库链接，**禁止二次打包、重新分发二进制、商业用途**。
- 本仓库是上游的 fork，同样**没有 LICENSE**。本仓库作者不主张对上游代码/产物的额外授权。
- `legacy/` 里保留的历史补丁 DLL 是**分叉时点的归档**（当时上游尚无该条款），仅作为本地回归样本，不随构建产物发布；若要公开再分发本仓库，请先移除这些上游二进制或取得作者许可。
- 本仓库的构建产物（工具 exe / 插件 dll）遵循同样的限制：**请勿二次打包分发**。
