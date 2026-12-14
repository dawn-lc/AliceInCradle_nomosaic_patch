# Harmony 钩子设计与反编译依据（插件 v2.9）

> 适用对象：`src/AIC_nomosaic_bepinex`（BepInEx 5 运行时插件）。
> 证据来源：2026-12-13 对真实 0.30 安装（`E:\Game\AliceInCradle\AliceInCradle_ver030`）的
> `Assembly-CSharp.dll` / `unsafeAssem.dll` / `UnityEngine.AssetBundleModule.dll` 做 dnlib IL 静态分析，
> 加上带插件启动游戏的运行时日志验证。本文只记录**钩子为什么挂在这里**，实现见
> [HookBootstrap.cs](../src/AIC_nomosaic_bepinex/HookBootstrap.cs) 与
> [ResourceReplacer.cs](../src/AIC_nomosaic_bepinex/ResourceReplacer.cs)。

## 1. 为什么是 Harmony，而不是继续写 dnlib 静态改写

| | dnlib 静态改写（`AIC_nomosaic_tool`） | Harmony 运行时补丁（`AIC_nomosaic_bepinex`） |
|---|---|---|
| 何时改 | 离线直接改 `Assembly-CSharp.dll` | 游戏进程里 JIT 后替换方法入口 |
| 游戏更新 | 补丁被覆盖，需重打 | 免重打，插件继续生效 |
| 还原 | 靠 `.bak` 备份 | 删插件 dll 即还原 |
| 依赖 | 无需 BepInEx | 需要 BepInEx（注入 + 配置 + 日志） |
| 适用 | 不想装 BepInEx 的玩家、CI 回归 | 已装 BepInEx、想免重打的玩家 |

两者不是替代关系：**静态工具里没有运行时，Harmony 根本无从下手**，所以"静态工具用 dnlib"是硬约束，
不是手搓偏好；反过来"插件里用 Harmony"才是正确工具。本次把插件里所有运行期修改统一收敛到 Harmony 钩子，
不保留任何自研的方法打洞逻辑。

## 2. 去码：为什么挂 `nel.MosaicShower.FnDrawMosaic`

反编译结论（0.30，`Assembly-CSharp`）：

```text
nel.MosaicShower.FnDrawMosaic(object XCon, ProjectionContainer JCon, Camera Cam) -> bool
  IL[0]: ldarg.0; ldfld use_mosaic; brfalse → ldc.i4.0; ret     // 总开关
  IL[2..]: get_draw_gl_only() / JCon 判空，决定 GL 直绘还是走 mesh
  ...   happy path 末尾 ldc.i4.1; ret
```

- 调用方有两个：`drawToMesh(Camera)`（**丢弃返回值** `pop`，只有 `nel.fatal.FtMosaic` 用到）和
  构造器里把方法装进 `BindCam` 委托（普通角色每帧经相机绑定回调进入）。
  也就是说 **Prefix 短路覆盖全部入口**，且返回值被调用方忽略 → 返回 `false` 只是"不画"，无副作用。
- `use_mosaic` 只在 `setTarget` / `set_BindTo` 里写；`FtMosaic.get_activated` 读它。
  我们**不碰字段**，避免影响 `FtMosaic` 的状态判断逻辑（只短路绘制这一步）。
- 类型/方法定位走 `TargetResolver` 三级回退（`Type.GetType` → 已加载程序集遍历 →
  `AccessTools.TypeByName` → 短名后缀），不写死 `Assembly.Load("Assembly-CSharp")`；
  找不到时日志会列出该类型的全部方法名，方便回报而不是静默失败。

## 3. 资源替换：为什么是"引擎加载层 + 游戏包装层"双层

反编译结论（0.30，`unsafeAssem.dll`）：

```text
XX.MTI.Load<Texture>(path)                   // 同步链
  └─ AssetBundle.LoadAsset<T>(name)          // 引擎泛型
       └─ AssetBundle.LoadAsset(string, Type) // ← 引擎泛型内部调用的非泛型重载（已实测 IL）
XX.MTIOneImage.initializeResource(bundle)    // 异步链：LoadAssetAsync<Texture>
  └─ 完成回调 <initializeResource>b__7_0
       └─ XX.MTI.LoadImage(Path.GetFileName(key))
            └─ XX.MTI.Load<Texture> → AssetBundle.LoadAsset<T> → 同上
XX.MTI.LoadImage(name) -> XX.MImage          // 纹理包装对象：字段 Tx_ (Texture)
  └─ 消费方：XX.MImage.get_Tx()（全游戏 92 处调用）/ getMtr / get_width / get_height / Dispose
```

因此挂三层：

| 钩子 | 覆盖 | 失效时的表现 |
|---|---|---|
| `AssetBundle.LoadAsset(string)` Postfix | 同步加载直接调用方 | 降级到下一层 |
| `AssetBundle.LoadAsset(string, Type)` Postfix | **引擎泛型 `LoadAsset<T>` 的实际落点**（泛型内部就是调它） | 降级到下一层 |
| `AssetBundleRequest.asset` getter Postfix | 异步加载里读 `request.asset` 的消费方 | 只影响异步路径 |
| `XX.MImage..ctor(Texture)` Postfix | 纹理包装对象构造时直接改 `Tx_` 字段，`get_Tx/getMtr/width/height` 一起生效 | 只影响包装层 |

要点：

- **不走 `PatchAll`**：HarmonyX 的 `PatchAll` 遇到目标缺失会静默跳过，而本项目要求"失败必须可见"，
  所以统一 `harmony.Patch(target, ...)` 逐个挂、逐个记日志；
- **不挂泛型方法定义**：引擎泛型 `LoadAsset<T>` 内部调非泛型 `(string, Type)`，
  挂非泛型就能覆盖泛型调用链，且 Postfix 参数类型是确定的 `UnityEngine.Object`，
  不需要处理 `ref T __result` 这种泛型签名（这是 Harmony 里最容易翻车的部分）；
- **不碰 `Tx_` 之外的字段**：替换图是全局缓存、多实例共享，所以在替换时把 `dispose_texture`
  置 false，防止某个 `MImage.Dispose` 把共享替换图 `Destroy` 掉；原纹理归 AssetBundle 所有，不会因此泄漏；
- 渲染线程安全：所有替换都在主线程加载/构造路径上发生（Unity 的 AssetBundle/贴图创建本来就在主线程）。

## 4. 插件里剩下的"非 Harmony"代码，为什么必须留着

| 代码 | 作用 | 为什么不能用 Harmony |
|---|---|---|
| `ImageApi`（反射调 `ImageConversion.LoadImage/EncodeToPNG`，回落 `Texture2D` 实例方法） | PNG 解码 / Dump 导出 | 这是**调用**引擎 API，不是改游戏方法；插件编译期只有 Unity 5.6 API 存根，新 API 只能反射 |
| `AppDomain.AssemblyResolve` | 游戏自研程序集（`unsafeAssem` 等）按需从 `Managed/` 补装配 | 属于 .NET 程序集解析，不是游戏方法调用；Harmony 无法替代 |
| `TargetResolver` 反射查找 | 找 `MosaicShower` / `XX.MImage` | Harmony 的 `AccessTools` 只是封装反射；多一层容错回退才能应对程序集改名 |

## 5. 运行时验证（2026-12-13，真实 0.30）

把 v2.6.0 插件放进 `BepInEx/plugins/` 启动游戏，`BepInEx/LogOutput.log` 实测输出：

```text
[Info   :AIC NoMosaic] Loading [AIC NoMosaic 2.6.0]
[Info   :AIC NoMosaic] 已挂载：去码 nel.MosaicShower.FnDrawMosaic(Object,ProjectionContainer,Camera) -> Boolean；
  资源加载 UnityEngine.AssetBundle.LoadAsset(String) -> Object；
  资源加载 UnityEngine.AssetBundle.LoadAsset(String,Type) -> Object；
  异步资产 UnityEngine.AssetBundleRequest.get_asset() -> Object；
  纹理包装 XX.MImage..ctor(Texture) -> (void)
[Info   :AIC NoMosaic] Harmony 生效方法 ×5：...
[Info   :AIC NoMosaic] 资源替换命中：damage_a
```

- 5 个钩子全部挂载成功，无 Error/Warning；
- 打开 `ResourceReplace.DumpLoadedTextures` 后一次启动导出 **48 张原生纹理**
  （`MapChip_*.pxls.bytes.texture_0`、`damage_a.png` 等）→ 证明 Postfix 在真实加载路径上执行；
- 把同名替换图（`damage_a.png`）放进 `Replace/` 再启动，日志出现 `资源替换命中：damage_a` →
  替换管线端到端可用（关键词匹配 → PNG 解码 → 纹理替换）。

## 6. 边界（Harmony 管不到的地方）

- **注入前发生的事**：VM 检测在外层原生启动器里，进程还没到 Mono 就被拦，Harmony 没有执行机会
  （详见 [UPSTREAM.md](UPSTREAM.md) 第四节的"不采纳"）。
- **静态工具**：没有运行时，只能 dnlib。
- **字段/原生代码**：Harmony 只能改托管方法；改字段要走反射，改原生代码要 MonoMod/驱动级手段。
- **泛型/协程/async**：泛型要挂定义（本项目刻意避免）、协程/async 要挂状态机 `MoveNext`。

## 7. 游戏原生设置界面：独立「插件设置」页（v2.10）

目标：不额外做一套 UI 系统，而是在游戏设置界面里开一个**独立子页**（与游戏自带的
「键位设置」同款交互）：玩家在「设置 → 基础设置/游戏难度」页底部点「插件设置」进入，
页内是去码 / 资源替换 / Dump 三行 + 一个「返回」按钮；行仍由游戏的 `CfgEntry.CreateTo`
绘制，配置仍走游戏自己的保存链。

> v2.9 曾把三行直接追加在 general 页行尾；v2.10 改成独立页，避免与原生设置混排。

### 7.1 渲染管线（反编译 0.30 实证）

```text
nel.UiCFG..ctor
  → 每个 CATEG 调 PrepareEntries(List<CfgEntry>, CATEG, ref bool)   // 组装该页的行
  → fineTabVisibility / createBoxDesignerContentMain(Designer, CATEG)
      → 遍历 AAEntry[categ]，逐行调 CfgEntry.CreateTo(...)            // 行由游戏自己画
```

注入点仍在 `PrepareEntries` 的 **postfix**：判断 `categ == CATEG.general(0)` 时构造
我们的 `CfgEntry`（**不塞进**传进来的 `List<CfgEntry>`，否则会混进 general 页），存进
自己的列表；页面内容由新增的 `InjectOwnPage` 用同一套 `CfgEntry.CreateTo` 铺进独立页。

行的构造用 `nel.CfgEntry` 的 `(string key, float, Func<bool> getter)` 构造器
（内部会置 `checkbox_mode = 1`、`sliderw_sml = true`），再调一次 `DescDisEn()`
把描述键设为 `TX.Get("Disabled") / TX.Get("Enabled")`，即"禁用 / 启用"两档。

### 7.2 三个必须踩过的坑

**坑 1：行标题是空的。** `CfgEntry.getTextContentTo(STB)` 会用 `p_tx_key`
（我们设成 `"Config_" + key`）去当前语言家族查文本，查不到就渲染成空白。
修法是在 `getTextContentTo` 的 **prefix** 里把 `Config_<key>` 注册进语言表：

- 家族对象要用 `XX.TX.getCurrentFamily()`（静态方法）拿 **当前语言**的那一个；
- `XX.TX.TxCon / TxConDef / TxConEng` 三个静态字段都是 **非 public**，用
  `BindingFlags.Public | NonPublic | Static` 才取得到（这是最初"注册了却没生效"的原因）；
- `TXFamily.Add(TX)` 的 IL 就是 `OTx[tx.title] = tx`，**同 key 会覆盖**，
  所以不需要先 `Get` 判重，直接构造 `TX` + `setContent(label)` + `Add` 即可；
- `getCurrentFamily()` 只返回当前语言，切换语言后重开设置页会重新走这条 prefix，
  所以三个家族都注册一遍最稳（中文/英文/默认）。

**坑 2：三行都显示"禁用"。** 行值来自构造器传入的 `Func<bool>` getter，
最初 getter 里读 `NoMosaicPlugin.Instance.Enabled.Value`——而 BepInEx 插件对象
（MonoBehaviour）在场景切换后会被销毁，标题场景里 `Instance` 已是 `null`，
于是三个 getter 全返回 `false`。
修法：配置项本身（`ConfigEntry<bool>`）用 **静态字段** 持有，读写都走静态方法
`NoMosaicPlugin.GetToggle / ApplyUiToggleStatic`，不依赖插件对象存活。

**坑 3：想直接往页签栏插第 8 个页签，会 NRE。** 页签栏是 `UiCFG..ctor` 里
`ColumnRowNel.NCreateT<aBtnNel>(DsTabCR, "ctg_tab", "row_tab", idx, Atab_keys, fnCfgTopicChanged, ...)`
**一次性按 key 数组**建的；运行时用 `RTabCR.Remake(keys8, "row_tab")` 追加，会在
`aBtn.initializeSkin` 里空引用——因为 `Remake` 走容器泛型 `T = XX.aBtn`，造出来的是裸
`aBtn`，而容器皮肤名 `row_tab` 只在 `nel.aBtnNel.makeButtonSkin` 的大 switch 里，裸 `aBtn`
查不到 → `Skin == null` → `Skin.fine_flag = true` 直接 NRE（已实测堆栈）。除非重写整套
容器工厂，否则不要在运行时改页签栏；改用 7.4 的独立子页方案。

### 7.3 值变更

`CreateTo` 把 `DsnDataSlider.title` 设成 `entry.key`；玩家改值触发
`aBtnMeter.fnChanged → UiCFG.changeConfigValue(title, cur, this)`。
在 `UiCFG.changeConfigValue` 的 **prefix** 里按 key 拦截（`aic_no_mosaic` /
`aic_replace` / `aic_dump`），写配置 + 立即生效 + `Config.Save()`，
并置 `__result = true`、返回 `false` 跳过原方法（原方法是 key 哈希大 switch，
未知 key 只会打一条 `不明なコンフィグ指定` 日志）。

### 7.4 独立子页（v2.10 实现）

与游戏「键位设置」同款做法，全部走原生 API，不碰页签栏：

```text
UiCFG..ctor postfix
  → InjectOwnPage：
      BxOut.addTab("_DsmInner_AIC", w, h, w, h, true)     // 与 CATEG 页同款建页
      UiCFG.setBoxMainStencil()；页 alignx = -1；BxOut.endTab(true, true)
      BxOut.assignCurrentTargetTabManual(page)；页 alignx = 0；page.init()
      逐行 CfgEntry.CreateTo(ui, BxOut, page, FD_fnShowDesc, FD_fnChangeConfigValue)
      BxOut.addButton(DsnDataButton 返回按钮)
      BxOut.assignCurrentTargetTabManual(null)
      fineTabVisibility(CurShowingTab, false, true, false)  // 新 block 默认激活，必须收回
  → createBoxDesignerContentMain postfix（categ == general）：
      当前 tab 尾部 addButton(DsnDataButton「插件设置」，fnClick → 打开独立页)
```

打开：`fineTabVisibility(page, true, true, true)`（第 4 个参数 `hide_rtabCR = true` 隐藏页签栏，
与「键位设置」一致）；返回：`fineTabVisibility("general", true, true)`。按钮文案走
`TX.Get("Config_aic_open" / "Config_aic_back")`，与行标题同一套本地化逻辑。

两个实现细节：

- 自建页建好后是**激活状态**；若不立刻让当前页重新成为唯一激活页，三行会漏在当前页下方
  （表现为“飘在 确认/取消 按钮上”）。修法：建完页调一次 4 参 `fineTabVisibility(当前页, ...)`。
- 入口/返回按钮用 `XX.DsnDataButton` + `Designer.addButton`，字段
  `name / title / skin_title / w / h / fnClick / fnHover / click_snd` 用反射填；`fnClick` 是
  `XX.FnBtnBindings` 委托，用 `Delegate.CreateDelegate(delType, 静态方法)` 绑定即可
  （参数用 `object` 接收，靠委托逆变兼容）。

### 7.5 生效时机（实测）

| 开关 | 生效方式 |
|---|---|
| 去除马赛克 | **即时**：`NoMosaicPatch.SkipOriginal` 是逐帧读的 volatile 标志，改完下一帧起就不再画码，不需要重进场景 |
| 替换贴图 | **后续加载生效**：`ResourceReplacer` 的开关只影响新加载的纹理；已经加载/替换过的纹理会保持到重新加载或重进场景 |
| 导出贴图 | 同上，只对之后加载的纹理写盘 |

配置写入时机：值一变就 `Config.Save()` 落盘，**不等游戏设置页的「确认」**——
玩家随后按「取消」只会回滚游戏自己的设置项，插件配置已经保存。若要严格跟随「确认/取消」，
需要在标题页挂 `modeSubmit / modeCancel` 做补偿，当前版本没有做（按“开关即生效”设计）。

### 7.6 文案本地化

游戏里语言家族不是"一个"，0.30 实测有 6 个：
`en` / `th` / `ko-kr` / `zh-cn` / `zh-tc` / `_（日文，默认）`。

所以注册文案时要**遍历全部家族**（`XX.TX.getWholeTextFamilyObject()` 返回的 BDic，
按 key 取 indexer），再按每个家族自己的 `key / simple_name / full_name_ / is_english / is_default` 判断语种，写入对应语言的行标题：

| 语种 | 行标题（去码 / 替换 / 导出） |
|---|---|
| 简中 | 去除马赛克 / 替换贴图 / 导出贴图 |
| 繁中 | 移除馬賽克 / 替換貼圖 / 匯出貼圖 |
| 日文 | モザイク除去 / テクスチャ置換 / テクスチャ書き出し |
| 韩文 | 모자이크 제거 / 텍스처 교체 / 텍스처 덤프 |
| 英文 | Remove Mosaic / Replace Textures / Dump Textures |

只往 `TxCon/TxConDef/TxConEng` 三个静态字段注册是不够的——`ko-kr / th / zh-tc` 那三个家族不在其中，切语言后标题会变空白。桥命令 `FAMS` 可打印每个家族的
语种判定与已注册文案，用来核对。

### 7.7 运行验证

[assets/settings-ui.png](assets/settings-ui.png) 是 0.30 实机截图（独立「插件设置」页）：
三行标题、开关状态（启用/启用/禁用）与「返回」按钮；
`UI.SET` 走控件自身 `setValueAndCallFunc` 拨动后行立刻重绘、`Enabled` 同时从 `true` 变 `false`
并落盘；`UI.TAB back` 返回 general 页、再点入口可反复进入；关闭设置后重新打开（新的 `UiCFG` 实例）
入口与页面会按新实例重建，不会重复。

## 8. 调试文件桥（v2.9 起，默认关闭；`UI.*` 命令随 v2.10 独立设置页补齐）

完整命令参考、表达式语法与客户端示例见 [DEBUG.md](DEBUG.md)，本节只记设计取舍与实机验证。

默认关闭（`[Debug] EnableFileBridge = false`）。开启后插件在主线程 **每 10 帧**
看一次 `BepInEx/AIC_debug_cmd.txt`：把文件里的命令逐行执行，结果写到
`BepInEx/AIC_debug_out.txt` 并以 `##END##` 结尾；`AIC_debug_state.txt` 是心跳。

为什么不用 TCP + 后台线程：一是排查期游戏进程曾多次"莫名消失"（最后定位为**启动方式**
把游戏挂在了调用方的作业对象里，命令结束即被杀，与插件无关）；二是文件桥不需要端口、
不需要线程，桥内命令全在 Unity 主线程执行，读写的都是引擎 API，没有跨线程安全问题。

命令一览（`HELP` 可查）：

| 命令 | 作用 |
|---|---|
| `PING` / `FRAME` / `STATE` / `HANDLES` | 版本、帧号、插件与补丁状态、已绑定句柄 |
| `LOG <文本>` | 往 BepInEx 日志写一条 `[debug-rpc]` 标记（长流程里当检查点用） |
| `TYPES <子串> [上限]` / `MEMBERS <类型全名>` / `FIND <类型名>` | 反射查类型、成员、场景内活动对象（`FIND` 会把命中对象绑定成 `@objN`） |
| `GET` / `CALL` / `SET <表达式> = <表达式>` / `DUMP <表达式>` | 迷你表达式求值：`@句柄`、`类型全名`、`.字段`、`.方法(参数)`、`[下标]`；`CALL` 是 `GET` 的别名，`DUMP` 递归展开（深度 2） |
| `HANDLE <名字> <表达式>` | 把表达式结果绑定成 `@名字` |
| `UI.STATE` / `UI.ENTRIES <categ>` / `UI.BUILD <categ>` / `UI.CREATE <categ> <index>` / `UI.CLICK <key>` | 设置界面实例、某页行清单、手动重建某页 / 某行、按 key 触发值变更 |
| `UI.OPEN [@句柄] <state>` | 打开指定 UI 状态（默认用 `@title` / `SceneTitleTemp.Instance`） |
| `UI.CFG` / `WAIT.CFG <ms>` | 打开游戏设置界面；`WAIT.CFG` 会等到标题就绪的那一刻再打开（实测 0.4–0.5s 返回） |
| `UI.SET <key> <值>` | 走控件自身 `setValueAndCallFunc`（等同玩家操作，含重绘与回调） |
| `UI.TAB` | 打印页签键表；`UI.TAB aic` 打开插件独立页，`UI.TAB back` 返回 general 页 |
| `FAMS` | 打印 6 个语言家族的语种判定与已注册文案 |
| `HELP` | 打印命令摘要（漏记时的第一手段） |
| `SHOT [绝对路径]` | 走 `ScreenCapture.CaptureScreenshot` 截图（不依赖窗口位置/焦点），**排队到下一帧才落盘**，省略路径写 `%TEMP%\aic_shot.png` |
| `SHOT.FILE <路径>` | 只查文件状态（`exists bytes=… mtime=…` / `missing`），用来确认上一条 `SHOT` 写没写成功 |

另有一项 `[Debug] Verbose = false`：开启后打印设置页注入 / 行构建的细节日志（不含命令输出）。

限制：`UI.CLICK` 是直接调 `changeConfigValue`，绕过控件自身的重绘，所以截图里
那一行不会立刻变色（配置已改，重开设置页即同步）；玩家真实操作走控件，不存在这个问题。
