# AliceInCradle_nomosaic_patch 优化清单

> 来源：2026-10-23 对 `LhyCloud/AliceInCradle_nomosaic_patch` 的完整审计（结论：无恶意代码）+ 代码审查。
> 状态标记：✅ 已实施于本次重写 / 🔜 未实施（保留为后续项）

## 一、应修的小 Bug

| # | 问题 | 状态 |
|---|------|------|
| 1 | `Program.cs` 参数解析：`-out` 分支条件重复 `i+1<args.Length && i+1<args.Length`；`-dll` 缺参时仍 `i++`；flag 会被当路径吞掉 | ✅ 单文件重写后无子进程/参数解析 |
| 2 | GUI ↔ CLI 用 stdout 字符串匹配（`"TRUE" / "notfound" / "repeat"`）做 IPC，前端 `find` 全文易误判 | ✅ dnlib 进程内直接调用，无 IPC |
| 3 | 中文输出按系统代码页，非中文系统 MessageBox 乱码 | ✅ 全部进程内 + Unicode API |
| 4 | `define.h` 头文件里定义全局变量（非 `extern`）、`NET_SDK.h` 带实现函数无 `static` —— 多 TU 即链接错误 | ✅ 重写为纯 C#，无此问题 |

## 二、健壮性

| # | 问题 | 状态 |
|---|------|------|
| 5 | 写回不原子（CopyFileW 覆盖 + 中途崩溃导致游戏损坏），README "请勿关闭工具否则游戏可能损坏" 即是此隐患 | ✅ 临时文件 + `File.Replace` 同卷原子替换 |
| 6 | 无备份，卸载是"假还原"（假设初值恒为 1） | ✅ 首次安装自动备份 `Assembly-CSharp.dll.bak`，卸载优先还原备份 |
| 7 | 子进程 `WaitForSingleObject(INFINITE)` 无超时，dnlib 挂死按钮永久禁用 | ✅ 无子进程；dnlib 操作同步函数，失败即返回 |
| 8 | 方法定位脆弱：仅按名字 + 只看最后一个 `ret`；无返回类型校验；大小写敏感；不搜嵌套类型 | ✅ 主返回点=最后一个 `ret`（0.30i 实测多返回点对齐上游语义）、校验返回类型 `Boolean`、大小写不敏感、`GetTypes()` 含嵌套类型 |
| 9 | Program Files 下写文件 ACCESS_DENIED 只报"写入失败" | ✅ 捕获未授权异常 → 提供 UAC 提权重启 |
| 10 | `ExtractResourceToFile` 不校验写结果即 `return true` | ✅ 不再释放资源，无此步骤 |

## 三、架构

| # | 问题 | 状态 |
|---|------|------|
| 11 | C++ 壳 + %TEMP% 释放 + 隐藏子进程，仅为"窗口+单文件"；带来可预测临时路径竞态、双消息循环、字符串 IPC | ✅ **C# WinForms 单文件工具**（`src/AIC_nomosaic_tool`），dnlib 以嵌入式资源经 `AssemblyResolve` 内存加载，零外部依赖 |
| 12 | `patch()` 安装/卸载两分支 ~80 行重复 | ✅ 合并为一个函数 |
| 13 | 参数名 `aaa`；函数体内用全局 `AssemblyDllPath` 而非入参 | ✅ 重写 |

## 四、仓库卫生

| # | 问题 | 状态 |
|---|------|------|
| 14 | `bin/ obj/ .tlog .aps .pdb packages/` 及 545KB 的 ildasm 残留 `~VCACBA.tmp` 全部入库 | ✅ 根目录新增 `.gitignore`（历史文件已归档至 `legacy/`，未删除） |
| 15 | 发布无可验证性（发行二进制与源码需手动比对） | ✅ 新增 GitHub Actions：Windows 构建 + 对 `legacy/patches/` 真实 DLL 跑验证器 + 自动产出 `SHA256SUMS` |
| 16 | 无 LICENSE | ✅ 2026-12-13 复查：上游 v1.3.0 已在 README 明确「未采用开源许可证，作者保留全部权利（禁止再分发二进制/商业用途）」；本仓库 README 与 `docs/UPSTREAM.md` 已同步该声明（两边仍无 LICENSE 文件，属作者决定） |

## 五、功能升级

| # | 问题 | 状态 |
|---|------|------|
| 17 | 嵌入自身载荷的哈希校验（防 %TEMP% 劫持） | ✅ 不再落地临时文件，从根源消除攻击面 |
| 18 | 链式删除 `.res/.pdb/.mod.il` 稍激进 | 🔜 未移植（新工具不产生这些文件） |
| 19 | **BepInEx/Harmony 运行时插件**：游戏更新后无需重打补丁 | ✅ **已实现**（`src/AIC_nomosaic_bepinex`），配置文件可热开关 |
| 20 | 拖拽支持 / 记住路径 / 安装进度提示 | ✅ 拖拽 + 记住路径（配置文件）已做；进度条留作后续（当前显示耗时） |

## 六、2026-12-13 上游 v1.3.0 复查（增补）

上游 `v1.3.0 = 50231fe`（2026-11-04）、HEAD `e7d1838`（2026-12-11），相对本仓库分叉点 `959c72e` 共 24 个提交。
详细分析见 [UPSTREAM.md](UPSTREAM.md)，此处只记「新增的差距项」与处理结论。

| # | 本次发现 | 状态 |
|---|------|------|
| 21 | **清单同步是硬需求**：0.30 起游戏启动校验 `StreamingAssets/_sha.txt`，静态改 DLL 后不同步清单就进不了游戏（`SceneCannotLaunch_InvalidEnviroment`）。上游 v1.3.0 用「整份重算」解决 | ✅ 已实施：`ShaManifest.cs` 只改目标条目 + `.orig` 还原，绝不新增条目；双名回退 `_sha.txt`/`hash.txt`；`.orig` 过期（游戏更新换表）时拒绝整份还原、只修正目标条目 |
| 22 | 上游无清单只读核对能力，玩家只能靠「进不进得去游戏」判断 | ✅ 已实施：菜单「完整性清单体检」+ `AIC_patch_tester --inspect`（只读，含越界/格式校验与明细） |
| 23 | 上游界面无高 DPI 处理（Win10 高分屏下模糊） | ✅ 已实施：`app.manifest` PerMonitorV2 + `App.config` `DpiAwareness` |
| 24 | 上游无合成回归用例；清单格式变化只能靠真机试 | ✅ 已实施：`AIC_patch_tester` 增加 9 组清单合成用例（CI 必跑，不依赖真实游戏目录） |
| 25 | **虚拟机检测绕过**（`-vm install`）与**自制启动器**（替换 `AliceInCradle.exe`） | ❌ 不采纳：性质上是绕过游戏反虚拟化保护/替换主程序，与本项目「诚实同步清单」路线冲突；内层 IL 补丁也绕不过外层原生壳，必须换启动器才成立。理由与 Harmony 评估详见 UPSTREAM.md |
| 26 | 上游 README 加入 WARNING 免责声明与许可证限制 | ✅ 已对齐：README 顶部 WARNING + `docs/UPSTREAM.md`「许可与再分发」 |
| 27 | 插件运行期修改是否"手搓"、目标缺失是否可见 | ✅ 2026-12-13：插件 v2.6 全部改为 Harmony 分层钩子（容错定位 + 每个钩子独立失败 + 启动补丁清单日志），反编译实证钩子位置与降级路径，运行时验证命中；详见 `docs/HARMONY.md` |
| 28 | 插件功能只能在配置文件/ConfigurationManager 里开关，玩家进游戏后没有原生入口 | ✅ 2026-12-13 已实施：v2.9 往游戏原生「设置 → 基础设置」页注入三行（去码 / 资源替换 / Dump），标题走语言表注册、值变更在 `UiCFG.changeConfigValue` 前缀拦截并落盘；反编译依据与两个坑见 `docs/HARMONY.md` 第 7 节，实机截图 `docs/assets/settings-ui.png` |
| 29 | 排查/自动化缺少不依赖键鼠与截图的调试入口 | ✅ 2026-12-13 已实施：v2.9 调试文件桥（默认关闭），主线程轮询 `BepInEx/AIC_debug_cmd.txt` 执行反射/调用/截图命令；不用端口不用线程，见 `docs/HARMONY.md` 第 8 节 |
| 30 | 插件设置混排在 general 页行尾，和原生设置挤在一起；想做成独立页签 | ✅ 2026-12-13 已实施：v2.10 改为独立「插件设置」子页（general 页底部按钮进入，与游戏「键位设置」同款，进入时隐藏页签栏），行仍由 `CfgEntry.CreateTo` 绘制 |
| 31 | 想在运行时往页签栏插第 8 个页签 | ❌ 不做：页签栏由 `ColumnRowNel.NCreateT<aBtnNel>` 一次性建，`Remake` 走容器泛型 `T=aBtn` 造裸 `aBtn`、皮肤 `row_tab` 查不到 → `initializeSkin` NRE（实测堆栈见 `docs/HARMONY.md` 7.2 坑 3） |
| 32 | 玩家要用插件必须先自己去 GitHub 找 BepInEx 发布包、手动解压到游戏根目录，"装插件"实际是两道手工工序 | ✅ 2026-12-14 已实施：工具 v2.7 新增「② 安装 BepInEx 框架（自动下载）」——校验通过后只落 `winhttp.dll`/`doorstop_config.ini`/`.doorstop_version`/`BepInEx\`，不动游戏本体；缓存复用 + 本地 zip 离线回退；已装时按钮变「重装/修复」，`config`/`plugins` 保留 |
| 33 | 工具把 BepInEx 版本与安装包 SHA256 写死在代码里（v2.7 的 `PinVersion`/`ExpectedSha256`），上游发新版就得改代码重发布，用户也无法自动拿到新版本 | ✅ 2026-12-15 已实施（工具 v2.8）：改为**运行时从 GitHub 取**——`releases/latest` 的 `tag_name` + `assets[].size` + `assets[].digest` 决定版本与校验值，代码内零版本号/零哈希；三条通道（API → `releases/latest` 302 探测 → 元数据缓存）互相兜底，`GITHUB_TOKEN` 可选抬限额；完整性用「官方 digest → 大小+包结构+包内版本绑定 → 缓存旁注哈希」逐级退让；新增启动自动检查/自动更新（游戏未运行才写盘，可复选框关闭；不降级、版本未知不覆盖） |
| 34 | 「发布前本地测完」靠临时脚本，脚本随系统清理失效；等 CI 用 `sleep` 轮询，曾因漏测「中途切换游戏目录」而多推一个 commit | ✅ 2026-12-15 已实施并已改用 xUnit：`tests/AIC_nomosaic_tool.Tests`（33 个用例，`dotnet test` 一条命令；`InternalsVisibleTo` 编译期引用内部类型，发现期 Fact 子类实现真 Skip；缓存与 settings 沙箱化后还原）；`tests/CHECKLIST.md` 把触发点列成清单；`src/README` 写明流程：本地全绿才单次推送，CI 用 `pwsh` 后台作业 + `job_output` 收结果，禁止 sleep 轮询。附带修掉真机上的一个崩溃：检查期间关窗口时 `async void` 写控件抛 `ObjectDisposedException`（已加 `TrySetStatus`） |

**兼容性实测范围更新**：静态补丁已在 0.23a / 0.24a / 0.27b / 0.28b / 0.29b2（`legacy/patches/` 真实 DLL）与 0.30（真实游戏目录临时副本）上通过；
0.30 完成 GUI 安装→卸载 round-trip（DLL 逐字节一致、`_sha.txt` 逐字节还原、无残留）。0.30 真实目录仅做只读核对。

## 目录结构

```
AliceInCradle_nomosaic_patch/
├── README.md                    # 上游说明
├── AIC_Nomosaic.sln             # 活跃项目一键构建（dotnet build AIC_Nomosaic.sln -c Release）
├── .github/workflows/build.yml  # CI：构建 + legacy 真实 DLL 验证 + SHA256SUMS
├── .gitignore
├── docs/
│   ├── OPTIMIZATION.md          # 本清单
│   └── UPSTREAM.md              # 上游更新追踪与采纳记录
├── src/                         # 活跃开发（详见 src/README.md）
│   ├── AIC_nomosaic_tool/       # C# WinForms 单文件工具（net48，dnlib 内嵌）
│   ├── AIC_nomosaic_bepinex/    # BepInEx 5 + HarmonyX 运行时插件（net48）
│   ├── AIC_patch_tester/        # 补丁逻辑验证器（net10，CI/本地回归用）
│   └── NuGet.config             # nuget.org + BepInEx 官方 feed
└── legacy/                      # 上游历史（只读归档）
    ├── source/                  # 原「自动补丁工具源码」（C++ 壳 + C# CLI）
    └── patches/                 # 原「各版本补丁」（ver023-029 静态 DLL 补丁）
```