# 协作约定（给编码代理 / 贡献者）

这个仓库是 Alice in Cradle 去码补丁的现代化重写：`src/` 是 C# 工具与 BepInEx 插件，
`legacy/` 是上游历史归档，`docs/` 记录反编译证据与设计取舍，`tests/` 是发布前回归。

## 一、验证：本地说了算，不要让 CI 挡结论

**CI 不跑测试。** `.github/workflows/build.yml` 只做四件事：逐项目构建 `src/` 三个项目、
用 `legacy/patches/` 的真实 DLL 跑 `AIC_patch_tester`、打包 `dist/`、tag 推送时发 Release。

所以：

| 问题 | 谁负责回答 |
|---|---|
| 行为对不对（查询 / 校验 / 安装 / 缓存 / UI 触发点） | **本地 `dotnet test`** —— 唯一门禁 |
| 能不能编译 | 本地 `dotnet build` |
| 打包布局对不对 | 本地按 CI 同样的 `dist/` 布局出包 |

- **推送后立刻给结论，不要等 CI**。CI 结果作为附带信息后补，它的作用只是「换台干净机器再编一遍」
  这类环境兜底。让人等一次 1~2 分钟的构建来确认「刚才本地已经绿了的结论」没有意义。
- 只有确实需要干净环境验证（依赖缺失、SDK 版本差异、打包脚本问题）时才去读 CI 结果。

```bash
dotnet build AIC_Nomosaic.sln -c Release                          # 目标是 0 警告 0 错误
dotnet test tests/AIC_nomosaic_tool.Tests -c Release              # 约 4 分钟，退出码 0 = 全绿
```

测试的 3 个用例依赖 GitHub API 摘要通道，未认证限额（60 次/小时）打满时会 **Skip 而非失败**，
这是设计如此；可选环境变量见 [tests/README.md](tests/README.md)。

## 二、推送纪律

- **本地全绿再推，一次推完**。不要把「先推上去看 CI」当调试手段。
- 提交信息用中文，前缀沿用约定式提交（`fix(tool):` / `feat(plugin):` / `test(tests):` / `docs:` / `chore:`），
  正文写清「为什么」而不是复述 diff。
- 只对推送后的兜底确认才使用后台作业等待 CI（`pwsh run_in_background` + `job_output`），不要 sleep 轮询。

## 三、不要动的东西

- `.github/workflows/*`：发布流程，改动要单独讨论。
- `legacy/`：上游归档与 CI 的真实验证样本，只读。
- `src/AIC_patch_tester/`（含 `MosaicPatcher` 静态补丁逻辑）：独立于插件的另一条实现路径。

## 四、发布产物与二进制一致性

- 工具 `AIC_nomosaic_tool.exe` **内嵌**插件 dll，两者必须同源；改插件后要重建工具再核哈希。
- 构建是确定性的：**连注释改动都会改变 dll 哈希**。改注释后也要重建、重新部署、刷新 `dist/`。
- `dist/` 是发布暂存目录（已 gitignore），只放两个文件：`AIC_nomosaic_tool.exe`、`AIC_nomosaic_bepinex.dll`。

## 五、文档去处

| 想知道 | 看 |
|---|---|
| 插件钩子为什么挂在那些方法上、IL 证据、设置页注入的坑 | [docs/HARMONY.md](docs/HARMONY.md) |
| 插件调试文件桥（命令、表达式、客户端、坑） | [docs/DEBUG.md](docs/DEBUG.md) |
| 对上游的优化清单与实施状态 | [docs/OPTIMIZATION.md](docs/OPTIMIZATION.md) |
| 回归用例清单与跳过条件 | [tests/CHECKLIST.md](tests/CHECKLIST.md) / [tests/README.md](tests/README.md) |
