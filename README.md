# <img width="32" height="32" alt="image" src="https://github.com/user-attachments/assets/35f4f436-2f92-4e63-861a-59ca35a06d33" /> AliceInCradle_nomosaic_patch

Alice In Cradle(AIC)（摇篮里的爱丽丝）去除马赛克补丁 

> [!WARNING]
> **非官方项目：与 Alice In Cradle 官方无任何联系**，仅用于个人学习与技术研究。
>
> - 本仓库**不包含、也不会提供任何游戏本体文件**；`legacy/` 里的历史补丁 DLL 是上游仓库的分叉时点归档，仅供本地回归测试，不随构建产物发布。
> - 上游与本仓库都**未采用开源许可证**（作者保留全部权利，禁止二次打包分发二进制与商业用途），详见 [docs/UPSTREAM.md](docs/UPSTREAM.md)。
> - 使用前请自行确认当地法律法规与游戏用户协议，一切后果由使用者自行承担。

## 自动全版本补丁安装工具
补丁点由 dnlib 自动定位，旧版本与后续更新都不需要为每个版本单独出包（实测范围见下）
 - 下载工具，放到游戏主程序AliceInCradle.exe所在的目录运行（放在游戏目录可自动识别，也可以放在任意位置手动选择游戏目录）  
 - 点「**② 安装 BepInEx 框架（自动下载最新版）**」，工具会去 GitHub 取 **BepInEx 最新正式版**（约 0.6 MB）、按官方 SHA256/大小校验后解压到游戏目录（不改游戏本体文件，装完直接进插件方式）；已装过的话按钮会显示当前版本，并**自动检查更新**
 - 点「**③ 安装/释放补丁**」，等待 5-10s 即可安装成功；不需要 BepInEx 时仍可走静态补丁（自动备份原 DLL）
 - **自动维护游戏完整性清单**：静态补丁改完 `Assembly-CSharp.dll` 后会同步 `AliceInCradle_Data/StreamingAssets/_sha.txt` 中该条目的哈希（只改已有条目、绝不新增；首次修改留 `.orig` 备份，卸载时逐字节还原）
 - 菜单「**完整性清单体检**」可只读核对清单与磁盘是否一致，不写任何文件
 - 兼容性：静态补丁已实测 **0.23 / 0.24 / 0.27 / 0.28 / 0.29 / 0.30**；更老或更新的版本由 dnlib 自动定位，未逐一验证
 
<img width="453" height="404" alt="图片" src="https://github.com/user-attachments/assets/e4f1a386-9ad1-4137-b907-741b7cdfdd96" />

 - 点击游戏调试设置可快速修改debug设置

<img width="462" height="487" alt="图片" src="https://github.com/user-attachments/assets/9b940a79-1a2a-4f69-a118-97665c0a2841" />
   
## 实现原理  
1.自动补丁工具原理 
 - 根据路径定位Assembly-CSharp.dll 
 - 使用dnlib修改FnDrawMosaic返回值实现补丁

3.BepInEx 插件方式（检测到 BepInEx 时自动切换）
 - **BepInEx 由工具自动安装并保持最新（v2.8+）**：点「② 安装 BepInEx 框架」即可 —— 装哪个版本由 GitHub 的
   `releases/latest` 决定（工具内不写死版本号与哈希），完整性用官方 `digest`(sha256) + 大小 + 包内版本绑定校验；
   启动时自动比对已装版本，有新正式版就在游戏未运行时自动更新（界面上可勾选关闭）
 - 安装包缓存到 `%LOCALAPPDATA%\AIC_NoMosaic\cache`（同一版本不重复下载）；下载失败可用菜单
   「工具 → 从本地 zip 安装 BepInEx」或「从缓存离线安装」
 - 工具释放插件到 BepInEx/plugins/AIC_nomosaic_bepinex.dll，不改任何游戏文件
 - 运行时 Harmony 拦截 nel.MosaicShower.FnDrawMosaic（Prefix 短路原方法体）——
   游戏更新免重打，删除插件文件即完全还原
 - v2.6 起钩子统一为"容错定位 + 分层钩子 + 补丁清单日志"：目标缺失只降级对应功能，
   启动日志会列出"已挂载/未挂载/Harmony 生效方法"，排障不再靠猜（见 docs/HARMONY.md）
 - 开关热切换：BepInEx/config/me.dawnlc.aic.nomosaic.cfg 或 ConfigurationManager(F1)
 - 游戏内独立设置页（v2.10+）：「设置 → 基础设置/游戏难度」页底部点「插件设置」进入
   独立子页（与游戏自带「键位设置」同款），页内三行（去码 / 资源替换 / Dump）+「返回」，
   开关即时生效并写回配置，和原生设置一起保存
 - 内置资源替换（v2.5+）：把 PNG 放进 BepInEx/plugins/AIC_NoMosaic_Resources/Replace/，
   文件名（去扩展名）即资源关键字；v2.6 起覆盖引擎加载层（含泛型 AssetBundle.LoadAsset
   的实际落点）、异步资产与纹理包装层，命中会写日志，
   配置 ResourceReplace.DumpLoadedTextures=true 可先导出原生资源到 Dump/ 排查资源名

2.版本检测  
 - 读取文件夹名称
 - 读取游戏文件globalgamemanagers

3.调试设置  
 - 解析_debug.txt
 - 修改键值

## 游戏完整性清单（_sha.txt）

0.30 版在 `AliceInCradle_Data/StreamingAssets/` 下带一份 `_sha.txt`：奇数行是文件路径、偶数行是该文件的 SHA-256，
游戏启动时逐条校验，不一致就进 `SceneCannotLaunch_InvalidEnviroment`（无法启动）场景（0.20s 及更早没有这份清单，0.21–0.29 未逐一核实）。

因此**改完 DLL 必须同步清单里对应条目**，否则补丁装了也进不去游戏。本工具的处理原则：

- 只处理 `Managed/Assembly-CSharp.dll` 这一条：找到就更新哈希，**找不到就不写**（绝不「补一条」来猜格式）；
- 写入前先比对：内容一致时判为「无需改动」，不触碰文件；
- 首次写盘前把原清单备份成 `_sha.txt.orig`，卸载时优先用它还原；若备份已过期（游戏更新换过清单），**不拿旧表覆盖新表**，改为只把目标条目哈希改回原值；
- 路径与哈希都做严格校验（拒绝 `..`、绝对路径、非 64 位 hex），只读体检会把异常单独列出来；
- 兼容两种文件名：优先 `_sha.txt`，不存在时回退 `hash.txt`。

## 与上游的关系

本仓库 fork 自 [LhyCloud/AliceInCradle_nomosaic_patch](https://github.com/LhyCloud/AliceInCradle_nomosaic_patch)，
`modernization` 分支是**架构重写**：把上游「C++ 壳 + 子进程 + stdout IPC」换成 C# WinForms 单文件工具 + BepInEx 插件 + 回归测试器。
上游 v1.3.0 又加了自制启动器、虚拟机检测绕过、整份清单重算——我们只采纳了其中**「改完 DLL 要同步 `_sha.txt`」**这一点
（并且做得更保守），**不采纳**虚拟机绕过与替换游戏主程序。逐项对照、不采纳理由、Harmony 能力评估与实测数据见
**[docs/UPSTREAM.md](docs/UPSTREAM.md)**。

## 常见问题

**Q：0.30 装完补丁后游戏进不去 / 提示 `SceneCannotLaunch_InvalidEnviroment`？**
说明 `_sha.txt` 与实际 DLL 不一致（清单没同步上）。用本工具重新「安装」一次会自动同步；
如果手动替换过 DLL，先点菜单「完整性清单体检」看是哪一条对不上。

**Q：想在虚拟机里玩？**
本工具**不提供**虚拟机检测绕过（理由见 [docs/UPSTREAM.md](docs/UPSTREAM.md)）。
确有需要请使用上游 v1.3.0 的 `-vm install` 流程，风险与后果由该方案承担。

**Q：怎么在游戏里开关这些功能？**
装了插件后，进「设置 → 基础设置/游戏难度」页，底部会多出一个 `插件设置` 按钮；
点进去是插件自己的设置页（和游戏自带「键位设置」同款子页，打开时页签栏隐藏）：
`去除马赛克`（去码）、`替换贴图`（资源替换）、`导出贴图`（导出资源）三行 + 一个 `返回` 按钮
（文案按游戏语言自动切换：中/繁/日/韩/英 + 泰语回退英文）；
用方向键选中、←/→ 或 Z 切换，改动会立刻生效并写入
`BepInEx/config/me.dawnlc.aic.nomosaic.cfg`（和配置管理器是同一份配置）。

![游戏内「插件设置」独立页](docs/assets/settings-ui.png)

**Q：工具下载 BepInEx 失败 / 我这网络打不开 GitHub？**
工具会依次尝试：GitHub API `releases/latest` → `releases/latest` 重定向探测 → 本地缓存的版本信息。
都失败时会提示改用本地 zip：用浏览器（或代理）从 [release 页](https://github.com/BepInEx/BepInEx/releases)
下载 Windows x64 的 zip，再走菜单「工具 → 从本地 zip 安装 BepInEx」。已成功下载过一次的机器会复用缓存。

**Q：GitHub API 报限流（403）怎么办？**
未认证的 GitHub API 每小时只有 60 次（同一出口 IP 共享）。工具做了三件事：自动检查 6 小时内不重复联网、
限流时自动改走重定向探测、失败时退回本地缓存。想彻底避免，可设置环境变量 `GITHUB_TOKEN`（任意只读 PAT）后重启工具。

**Q：怎么关掉「自动更新 BepInEx」？**
主界面 ② 按钮下面的复选框「启动时自动检查并更新 BepInEx」取消勾选即可（会记住设置）。
关掉后仍可随时点 ② 或菜单「工具 → 检查 BepInEx 更新」手动检查；有新版时按钮会显示「旧版本 → 新版本」。

**Q：游戏更新后补丁失效？**
静态补丁会被更新覆盖，重新安装一次即可；装了 BepInEx 的玩家用插件方式（不改游戏文件），更新后仍然生效。

**Q：为什么仓库里不再有「各版本补丁」下载？**
上游已在 v1.3.0 前删除该目录；本仓库 `legacy/patches/` 只保留历史归档，供 CI 与本地回归测试使用。

## 手动安装方法（不推荐） 
下载对应版本补丁压缩包，解压后覆盖游戏里的 Assembly-CSharp.dll 文件（已停止支持，新版本请使用自动补丁工具！）

## 目录结构（modernization 分支）

| 目录 | 内容 |
|---|---|
| `src/` | 现代化重写：**AIC_nomosaic_tool**（C# WinForms 单文件工具）、**AIC_nomosaic_bepinex**（BepInEx/Harmony 运行时插件）、**AIC_patch_tester**（补丁逻辑验证器）。详见 [src/README.md](src/README.md) |
| `legacy/` | 上游历史归档：`source/`（C++ 壳 + C# CLI 源码）、`patches/`（ver023-029 静态补丁包，CI 用作真实验证样本） |
| `docs/OPTIMIZATION.md` | 针对上游的 20 项优化清单与实施状态 |
| `docs/UPSTREAM.md` | 上游更新追踪：v1.3.0 做了什么、采纳/不采纳理由、Harmony 能力边界、实测证据 |
| `docs/HARMONY.md` | 插件钩子为什么挂在这些方法上：反编译 IL 证据、设置页注入的坑、实机验证记录 |
| `docs/DEBUG.md` | 插件调试文件桥：开关、四个文件与协议、完整命令参考、表达式语法、客户端示例、已知坑 |
| [AGENTS.md](AGENTS.md) | 协作约定：本地 `dotnet test` 是唯一行为门禁、CI 只做构建与打包、推送纪律、产物一致性 |
| `tests/` | 发布前回归（xUnit，33 个用例）：BepInEx 查询/校验/安装/缓存自愈/游戏占用/UI 触发点，命令 `dotnet test tests/AIC_nomosaic_tool.Tests -c Release` |

一键构建：`dotnet build AIC_Nomosaic.sln -c Release`