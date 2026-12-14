# tools/verify — 发布前本地回归

这里放的是**验证工具**，不参与发布：`AIC_Nomosaic.sln` 不引用它们，CI 也不会构建。

## 一条命令跑完

```bash
dotnet build AIC_Nomosaic.sln -c Release
python tools/verify/run_regress.py            # 加 -v 打印各步原始输出
```

退出码 0 = 全绿（允许 SKIP），1 = 有 FAIL。逐项含义见 [CHECKLIST.md](CHECKLIST.md)。

## 三个可选环境变量

| 变量 | 用途 | 缺失时 |
|---|---|---|
| `AIC_OLD_BEPINEX_CORE` | 指向某个旧版 BepInEx 的 `core` 目录，用于「旧版升级」用例 | 该用例 SKIP |
| `AIC_GAME_ROOT` | 真实游戏目录，做只读校验（已是最新时不写盘） | 该用例 SKIP |
| `GITHUB_TOKEN` | 提高 GitHub API 限额，避免 `channel_api` 因 403 被 SKIP | 限流时相关用例 SKIP |

## 结构

| 文件 | 作用 |
|---|---|
| `run_regress.py` | 编排与断言；用 GBK/UTF-8 自适应解码子进程输出，避免中文控制台导致假失败 |
| `BepInExProbe/` | net48 控制台，`Assembly.LoadFrom` 反射调用工具内部类型（版本比较、查询、安装、校验、占用检测） |
| `UiProbe/` | WinForms 离屏壳：窗口放在 `(-6000,-6000)`、不入任务栏，跑完**备份并还原**用户的 `%AppData%\AIC_nomosaic_tool\settings.txt` |

## 设计约定

- 探针只读写 `%TEMP%` 下的一次性游戏根，**绝不触碰真实游戏目录**（真机用例只做只读 + mtime 对比）。
- 用例自己清理副作用：`sidecar` 会删掉缓存 zip，跑完立刻删除伪造旁注并重新下载，避免污染后续用例。
- UI 用例不点模态框、不抢焦点；确认框文案靠人工补测（见 CHECKLIST 末尾）。
- 涉及「API 是否限流」的断言在限流时标 SKIP 而不是 FAIL：限流下仍会验证兜底通道与缓存不变量。