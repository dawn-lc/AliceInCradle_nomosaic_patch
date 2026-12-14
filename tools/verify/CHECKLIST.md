# 发布前检查清单（BepInEx 安装 / 更新链路）

推送前逐条跑 `python tools/verify/run_regress.py`，每行对应脚本里同名的断言。

## 元数据通道

| 行为 | 期望 | 断言 | 前置 |
|---|---|---|---|
| API 主通道 | 取到版本 + 官方 SHA256 | `channel_api` | 网络；API 限流时 SKIP |
| 元数据落盘 | 缓存里带 digest | `meta_digest` | 同上 |
| 兜底通道 | 302 得到 tag，版本与 API 一致 | `channel_probe` | 网络 |
| 版本比较 | 缺位按 0、数字序、忽略 build 元数据 | `ver_table` | 无 |

## 安装路径

| 行为 | 期望 | 断言 |
|---|---|---|
| 全新目录安装 | 版本 = 最新；写入 `winhttp.dll` 与 `BepInEx/core/BepInEx.dll` | `install_fresh` / `install_fresh_winhttp` / `install_fresh_core` |
| 安装包缓存 | 缓存目录里有 zip | `package_cached` |
| 本地 zip 安装 | 版本从包内读出 | `install_zip` |
| 离线缓存安装 | `HasCachedPackage=True` 且能装上 | `offline_hascache` / `offline_install` |
| 版本绑定 | 目标版本 ≠ 包内版本即拒绝 | `binding_reject` |
| 损坏 zip | 友好报错、不写盘 | `corrupt_reject` |
| 旧版升级 | `PreviousVersion` = 旧版、`Updated=True`、`config` 保留 | `upgrade_old` / `upgrade_config_kept` |

## 完整性与缓存

| 行为 | 期望 | 断言 |
|---|---|---|
| 无 digest 时的旁注守卫 | 下载内容与旁注不符即拒绝，且不残留 zip | `sidecar_guard` |
| 缓存无旁注 | 拒绝复用 | `cache_no_digest_reject` |
| 缓存有旁注 | 允许复用 | `cache_sidecar_accept` |
| 脏缓存自愈 | 磁盘上不残留 `sha256:null` | `dirty_cache_heal` |
| 脏缓存重查 | 重查后拿到官方 digest | `dirty_cache_digest`（API 限流时 SKIP） |
| 兜底不落盘 | 探测结果不写磁盘 | `fallback_no_persist` |
| 兜底内存复用 | 同会话二次查询命中内存 | `fallback_memory_reuse` |

## 游戏占用

| 行为 | 期望 | 断言 |
|---|---|---|
| 检测占用 | 锁定 `Assembly-CSharp.dll` 时判为运行中 | `running_detect` |
| 占用时拒装 | 抛异常、不写盘 | `running_refuse` |
| 解锁后恢复 | 判为未运行 | `running_release` |

## UI 触发点（离屏，不抢焦点）

| 触发点 | 期望 | 断言 |
|---|---|---|
| 启动·未装 | 按钮 = 安装；不联网、不建 `BepInEx` 目录 | `ui_fresh_no_write` / `ui_fresh_button` |
| 启动·已最新 | 状态栏「已是最新」 | `ui_latest` |
| 启动·自动更新关 | 状态栏空、按钮「点击检查更新」 | `ui_autoff` |
| 中途切换目录 | 切换后重新检查（状态栏有结果） | `ui_switch` |

## 真机只读校验（`AIC_GAME_ROOT`）

| 行为 | 期望 | 断言 |
|---|---|---|
| 已最新时不写盘 | 关键文件 mtime 不变 | `real_game_readonly` |
| 版本可读 | `installed` 能读到版本 | `real_game_version` |

## 手工补测（脚本覆盖不到的）

- 菜单「检查 BepInEx 更新」「从缓存离线安装」「打开下载页」：点击后弹窗文案是否合理（脚本不点模态框）。
- 手动点 ② 的三套确认文案：安装 / 更新 / 重装（脚本只验证按钮文案，不点确认框）。
- 极端网络：完全断网时自动检查应在状态栏提示且不卡死。