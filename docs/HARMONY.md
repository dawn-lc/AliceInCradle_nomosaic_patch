# Harmony 钩子设计与反编译依据（插件 v2.6）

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
