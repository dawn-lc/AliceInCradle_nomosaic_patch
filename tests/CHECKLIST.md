# 发布前检查清单（BepInEx 安装 / 更新链路）

推送前跑 `dotnet test tests/AIC_nomosaic_tool.Tests -c Release`；下表每行对应一个测试方法。

## 元数据通道

| 行为 | 期望 | 测试 |
|---|---|---|
| API 主通道 | 版本、资源名、大小、官方 SHA256 都由 GitHub 给 | `ReleaseChannelTests.ApiChannel_YieldsOfficialDigest` |
| 元数据落盘 | 只保存带 digest 的记录 | `ReleaseChannelTests.MetadataCache_HoldsDigestOnly` |
| 兜底通道 | 302 得到 tag，版本与 API 一致 | `ReleaseChannelTests.RedirectProbe_MatchesApiVersion` |
| 版本比较 | 缺位按 0、数字序、v 前缀、忽略构建元数据 | `VersionTests.CompareVersions`（7 组）+ `VersionTests.Normalize_StripsPrefixAndSuffix` |

## 安装路径

| 行为 | 期望 | 测试 |
|---|---|---|
| 全新安装（查询入口） | 版本 = 最新；`winhttp.dll`、`BepInEx/core/BepInEx.dll` 到位 | `InstallTests.FreshInstall_WritesFramework` |
| 已装版本可读 | `GetInstalledVersion` = 最新版 | `InstallTests.Installed_ReportsVersion` |
| 安装包缓存 | 装完缓存里有可用 zip | `InstallTests.CachedPackage_AvailableAfterInstall` |
| 离线缓存安装 | 不联网也能装上 | `InstallTests.OfflineInstall_UsesCachedZip` |
| 本地 zip | 版本从包内读 | `InstallTests.LocalZip_ReadsVersionFromPackage` |
| 旧版升级 | `PreviousVersion` = 旧版、`Updated=true`、`config` 保留 | `InstallTests.Upgrade_FromOldVersion_KeepsConfig` |
| 版本绑定 | 包内版本 ≠ 目标版本即拒绝 | `InstallTests.VersionBinding_RejectsMismatchedPackage` |
| 损坏包 | 友好报错、不写盘 | `InstallTests.CorruptZip_IsRejected` |

## 完整性与缓存

| 行为 | 期望 | 测试 |
|---|---|---|
| 旁注守卫 | 无 digest 时下载内容与旁注不符即拒绝，且不残留 zip | `IntegrityTests.SidecarGuard_RejectsMismatchedPackage` |
| 缓存缺旁注 | 不可复用 | `IntegrityTests.CacheWithoutSidecar_IsNotReusable` |
| 缓存有旁注 | 可复用 | `IntegrityTests.CacheWithSidecar_IsReusable` |
| 脏缓存 | 磁盘上不残留 `sha256:null` | `IntegrityTests.DirtyCache_IsDroppedInsteadOfReused` |
| 脏缓存重查 | 重查后写回官方 digest（API 限流时 Skip） | `IntegrityTests.DirtyCache_IsRefreshedWithDigest` |
| 兜底不落盘 | 无摘要结果不写盘，且同进程第二次查询命中内存缓存 | `IntegrityTests.Fallback_DoesNotPersistDigestlessMetadata` |

## 游戏占用

| 行为 | 期望 | 测试 |
|---|---|---|
| 检测占用 | 独占打开 `Assembly-CSharp.dll` 时判为运行中；解锁后恢复 | `GameRunningTests.LockedAssembly_IsDetectedAsRunning` |
| 占用时拒装 | 抛异常且不建 `BepInEx` 目录 | `GameRunningTests.Install_IsRefusedWhileGameRunning` |

## UI 触发点（离屏，不抢焦点）

| 触发点 | 期望 | 测试 |
|---|---|---|
| 启动·未装 | 按钮 = 安装；不联网、不建 `BepInEx` 目录 | `UiTriggerTests.FreshRoot_ShowsInstallAndWritesNothing` |
| 启动·已最新 | 状态栏与按钮都是「已是最新」 | `UiTriggerTests.InstalledLatest_ReportsUpToDate` |
| 启动·自动更新关 | 状态栏空、按钮「点击检查更新」 | `UiTriggerTests.AutoUpdateDisabled_DoesNotCheck` |
| 中途切换目录 | 切换后重新检查并给出结论 | `UiTriggerTests.SwitchingRoot_TriggersFreshCheck` |

## 真机只读（`AIC_GAME_ROOT`）

| 行为 | 期望 | 测试 |
|---|---|---|
| 版本可读 | `GetInstalledVersion` 非空 | `RealGameTests.InstalledVersion_IsReadable` |
| 查询不写盘 | `winhttp.dll` / `doorstop_config.ini` / core / 插件 mtime 与长度不变 | `RealGameTests.VersionCheck_DoesNotTouchGameFiles` |

## 手工补测（脚本/测试覆盖不到的）

- 菜单「检查 BepInEx 更新」「从缓存离线安装」「打开下载页」：点击后弹窗文案是否合理（测试不点模态框）。
- 手动点 ② 的三套确认文案：安装 / 更新 / 重装。
- 极端网络：完全断网时自动检查应在状态栏提示且不卡死。
- 检查进行中关闭窗口：不得抛异常（v2.8.1 已用 `TrySetStatus` 兜住 `ObjectDisposedException`，值得手工回归一次）。
