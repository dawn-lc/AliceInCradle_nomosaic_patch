# tests/ — 发布前回归（xUnit）

`AIC_nomosaic_tool.Tests` 覆盖 BepInEx 自动安装 / 自动更新链路：元数据两条通道、完整性校验、
缓存自愈、游戏占用、以及四个 UI 触发点。**不参与发布**：CI 是逐项目构建 `src/` 下的三个项目，
不会构建本测试项目；发布产物里也没有它。

## 一条命令

```bash
dotnet test tests/AIC_nomosaic_tool.Tests -c Release
```

退出码 0 = 全绿（Skip 不算失败）。逐项含义见 [CHECKLIST.md](CHECKLIST.md)。

## 三个可选环境变量

| 变量 | 用途 | 缺失时 |
|---|---|---|
| `AIC_OLD_BEPINEX_CORE` | 指向某个旧版 BepInEx 的 `core` 目录，用于「旧版升级」用例 | 该用例 Skip |
| `AIC_GAME_ROOT` | 真实游戏目录，做只读校验（关键文件 mtime 不变） | 该用例 Skip |
| `GITHUB_TOKEN` | 提高 GitHub API 限额，避免官方摘要通道因 403 被 Skip | 限流时相关用例 Skip |

```powershell
$env:AIC_OLD_BEPINEX_CORE = "D:\backup\bepinex-5.4.23.5\core"
$env:AIC_GAME_ROOT = "E:\Game\AliceInCradle\AliceInCradle_ver030"
dotnet test tests/AIC_nomosaic_tool.Tests -c Release
```

## 设计约定

- **串行执行**：`AssemblyInfo.cs` 里 `CollectionBehavior(DisableTestParallelization = true)` —— 用例共享元数据缓存、
  `%AppData%` 设置与网络，并行会互相踩。
- **沙箱隔离**：夹具把 `%LOCALAPPDATA%\AIC_NoMosaic\cache` 整体**改名**隔离、备份 `settings.txt`，
  结束时还原。测试崩溃也不会丢开发机缓存（用改名而不是删除）。
- **只写临时目录**：所有安装都写 `%TEMP%` 下的一次性游戏根；真实游戏目录只读，且**刻意不在真机上跑自动更新**，
  只验证「查询不会改动文件」。
- **跳过即跳过**：xUnit 2.x 没有运行期动态跳过，所以用「发现期决定 `Skip`」的 Fact 子类
  （`RequiresDigestChannel` / `RequiresNetwork` / `RequiresOldCore` / `RequiresGameRoot` / `RequiresUpgradePreconditions`），
  在 `dotnet test` 汇总里显示为 Skipped 并给出原因，不伪装成通过。
- **用例不写死版本**：最新版由运行时查询得到；版本比较用 `1.2.3` 这类中性夹具；
  版本绑定用例故意用 `0.0.1` 作为目标版本。
- **UI 用例离屏**：窗口放在 `(-6000,-6000)`、不进任务栏、不抢焦点，脚本不点模态框；
  确认框文案仍靠人工补测（见 CHECKLIST 末尾）。

## 相对旧 python 脚本的改动

| 旧（tools/verify） | 新（tests/） |
|---|---|
| `run_regress.py` 编排 + 断言 | xUnit `Fact`/`Theory`，`dotnet test` 直接出结论 |
| 反射调用内部类型（改方法名就静默失效） | `InternalsVisibleTo` + 编译期引用，改签名会编译失败 |
| 打印文本 `SKIP` | 真正的 Skipped 状态 + 原因 |
| 中文控制台编码导致断言假失败 | 全部进程内调用，无控制台编码问题 |

## 已知耗时

整套约 3~6 分钟，主要花在联网：GitHub API 限流时每次查询会走 3 次重试 + 302 探测（每次新建 HttpClient）。
本地已缓存元数据（6 小时 TTL）时会明显更快。
