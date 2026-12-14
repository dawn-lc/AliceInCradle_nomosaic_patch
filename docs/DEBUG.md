# 调试文件桥（插件内置，默认关闭）

排查「设置界面渲染崩溃」「补丁没挂上」这类**只能看运行期状态**的问题时，靠截图 + 鼠标自动化很低效。
插件因此内置一条**文件桥**：往一个文本文件里写命令，插件在 Unity 主线程执行，把结果写回另一个文件。
不用端口、不开线程、不依赖窗口焦点 —— 截图也走游戏自身渲染，窗口被挡住也能拍。

> 版本：文件桥自 **v2.9.0** 起；`UI.*` 系列（设置界面自动化）随 v2.10.0 的独立「插件设置」页补齐。
> 实现：[DebugBridge.cs](../src/AIC_nomosaic_bepinex/DebugBridge.cs)（命令与泵）、
> [DebugExpr.cs](../src/AIC_nomosaic_bepinex/DebugExpr.cs)（表达式求值器）。

## 1. 打开

`BepInEx/config/me.dawnlc.aic.nomosaic.cfg`：

```ini
[Debug]
## 调试用文件桥（BepInEx/AIC_debug_cmd.txt -> AIC_debug_out.txt）。普通玩家请保持关闭。
EnableFileBridge = true
## 排查用：打印设置界面注入/行构建等详细日志。
Verbose = true
```

两项都**在插件启动时读取**，改完要重启游戏（`Verbose` 只影响日志详细程度，不影响命令可用性）。

| 配置 | 默认 | 作用 |
|---|---|---|
| `[Debug] EnableFileBridge` | `false` | 总开关。关闭时连泵对象都不创建 |
| `[Debug] Verbose` | `false` | 打印设置页注入、行构建等细节日志（`SettingsUi` 里逐处判断） |

开启后 `BepInEx/LogOutput.log` 里会有一行 `调试文件桥已启动：…AIC_debug_cmd.txt`。

## 2. 四个文件

都在 `BepInEx/` 下：

| 文件 | 方向 | 说明 |
|---|---|---|
| `AIC_debug_cmd.txt` | 你 → 插件 | 一行一条命令，UTF-8。**被读取后立即删除**（一次性消费） |
| `AIC_debug_out.txt` | 插件 → 你 | 结果。首行 `frame=… time=…`，每条命令前回显 `>>> <命令>`，整体以 `##END##` 收尾 |
| `AIC_debug_state.txt` | 插件 → 你 | 心跳：`ready` / `exec=<次数>` / `frame=<帧号>`。启动时先写 `ready` + 插件版本 |
| `AIC_debug_wait.txt` | 插件 → 你 | 只有 `WAIT.CFG` 用：`ok …` 或 `#TIMEOUT …` |

**时序**：主线程 `Update()` 里 `Time.frameCount % 10 == 0` 才看一次命令文件，所以最多延迟 10 帧（60fps 下约 0.17s）。
一次把文件里所有非空行**按序执行完**，再一次性写 out —— 不是流式输出。

**错误**：单条命令抛异常不影响后面的命令，输出里记成 `#ERR <类型>: <消息>` + 栈。

## 3. 最小客户端

协议就是「写文件 → 等 `##END##`」，语言随便。PowerShell：

```powershell
$bep = 'E:\Game\AliceInCradle\AliceInCradle_ver030\BepInEx'
function Invoke-AicDbg {
    param([string[]]$Commands, [int]$TimeoutMs = 5000)
    $cmd = Join-Path $bep 'AIC_debug_cmd.txt'
    $out = Join-Path $bep 'AIC_debug_out.txt'
    Remove-Item $out -ErrorAction SilentlyContinue
    Set-Content -LiteralPath $cmd -Value $Commands -Encoding UTF8
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $TimeoutMs) {
        if (Test-Path $out) {
            $text = Get-Content -LiteralPath $out -Raw -ErrorAction SilentlyContinue
            if ($text -and $text.Contains('##END##')) { return $text }
        }
        Start-Sleep -Milliseconds 50
    }
    throw '调试桥超时（插件是否开启 EnableFileBridge？游戏是否在前台运行？）'
}

Invoke-AicDbg @('PING', 'STATE')
```

Python 等价写法（无第三方依赖）：

```python
import os, time

BEP = r'E:\Game\AliceInCradle\AliceInCradle_ver030\BepInEx'
CMD = os.path.join(BEP, 'AIC_debug_cmd.txt')
OUT = os.path.join(BEP, 'AIC_debug_out.txt')

def run(*commands, timeout=5.0):
    if os.path.exists(OUT): os.remove(OUT)
    with open(CMD, 'w', encoding='utf-8') as f:
        f.write('\n'.join(commands))
    deadline = time.time() + timeout
    while time.time() < deadline:
        if os.path.exists(OUT):
            with open(OUT, encoding='utf-8') as f:
                text = f.read()
            if '##END##' in text:
                return text
        time.sleep(0.05)
    raise TimeoutError('调试桥超时')

print(run('PING', 'STATE'))
```

## 4. 命令参考

`HELP` 会把这些打印一遍。

### 4.1 状态

| 命令 | 输出 |
|---|---|
| `HELP` | 命令摘要 |
| `PING` | `pong AIC_NoMosaic <版本>` |
| `FRAME` | `frame=<帧号> time=<realtimeSinceStartup>` |
| `STATE` | 插件版本、Unity 版本、当前场景、帧号、`cfg.Enabled/ReplaceEnabled/ReplaceDump`、Harmony 已生效方法数、全部句柄 |
| `HANDLES` | 只列句柄（`@名字 = 描述`） |
| `LOG <文本>` | 写进 BepInEx 日志（前缀 `[debug-rpc]`），返回 `ok` —— 用来在游戏日志里留标记 |

### 4.2 反射

| 命令 | 说明 |
|---|---|
| `TYPES <子串> [上限]` | 在已加载程序集里按 `FullName` 忽略大小写找类型，默认上限 **200**，超出打印 `... (截断)` |
| `MEMBERS <类型全名>` | 该类型的字段 / 属性 / 方法 / 嵌套类型（含非公开） |
| `FIND <类型名>` | `Resources.FindObjectsOfTypeAll` 找活动对象，命中依次绑定成 `@obj0`、`@obj1`… 并打印 `count=` |

### 4.3 求值

| 命令 | 说明 |
|---|---|
| `GET <表达式>` | 求值并打印结果 |
| `CALL <表达式>` | 与 `GET` 同一实现（别名，方便表达「这是在调方法」） |
| `SET <表达式> = <表达式>` | 赋值，等号两侧**必须各有一个空格** |
| `DUMP <表达式>` | 递归展开对象的字段/属性（深度 2），用于看未知结构 |
| `HANDLE <名字> <表达式>` | 把结果绑定为 `@名字`，后续表达式都能用 |

### 4.4 设置界面（v2.10+）

| 命令 | 说明 |
|---|---|
| `UI.CFG` | 找标题控制器并打开游戏设置界面；标题未就绪会返回错误（改用 `WAIT.CFG`） |
| `WAIT.CFG [毫秒]` | 等标题就绪的那一刻再打开设置界面（默认 180000ms），结果写 `AIC_debug_wait.txt` |
| `UI.STATE` | `UiCFG` 实例状态：`state`/`is_title`/页签数/行组数 + 每组行 key |
| `UI.ENTRIES <categ>` | 打印某页的行清单（key、标题、当前值） |
| `UI.BUILD <categ 数字>` | 手动调 `createBoxDesignerContentMain` 重建某页 |
| `UI.CREATE <categ> <index>` | 手动调某行的 `CreateTo` |
| `UI.CLICK <key>` | 直接调 `changeConfigValue(key, !current, ui)` 翻转开关 —— **不经过控件重绘** |
| `UI.SET <key> <值>` | 找到该行的控件，调它自己的 `setValueAndCallFunc(value, true)` —— 等同玩家操作，含重绘与回调 |
| `UI.TAB` | 打印页签键表 `Atab_keys` |
| `UI.TAB aic` / `UI.TAB back` | 打开插件独立设置页 / 返回 general 页 |
| `UI.OPEN [@句柄] <state>` | 打开指定的 UI 状态（默认用 `@title` / `SceneTitleTemp.Instance`） |
| `FAMS` | 6 个语言家族（ja/en/zh-cn/zh-tw/ko/th）的语种判定与该行文案注册情况 |

### 4.5 截图

| 命令 | 说明 |
|---|---|
| `SHOT [绝对路径]` | `ScreenCapture.CaptureScreenshot(path)`，**排队到下一帧才落盘**；省略路径写 `%TEMP%\aic_shot.png`，返回 `ok queued=… screen=WxH` |
| `SHOT.FILE <路径>` | 只查文件状态：`exists bytes=… mtime=…` 或 `missing …` —— 用来确认上一条 `SHOT` 写成功了没 |

## 5. 表达式语法

求值器是纯反射的（不编译 C#），只用于本地排障，**没有任何沙箱隔离**：能调到的游戏方法都能调。

```text
primary := '@句柄' | 'null' | 'true' | 'false' | 数字 | '"字符串"' | 类型全名
suffix  := '.'字段或属性 | '.'方法(参数, ...) | '['下标']'
```

类型名解析顺序：`Type.GetType` → 各已加载程序集 `GetType`（外层类/嵌套类 `+` 与 `.` 互转）→ 嵌套探测。

```text
@uicfg.AAEntry[0].Count                       # 句柄的字段 → 数组下标 → 属性
@uicfg.BxOut                                  # 读字段
nel.UiCFG.changeConfigValue("aic_no_mosaic", 1, @uicfg)   # 静态方法 + 字符串 + 句柄参数
SET @uicfg.enable_fullscreen = false          # 赋值（两侧各一个空格）
```

## 6. 坑与限制

1. **`UI.CLICK` 不重绘**：它直接调 `changeConfigValue`，配置真的改了、也落盘了，但截图里那行不会立刻变色。
   要「像玩家点了」的效果用 `UI.SET`；这只是调试手段的差异，玩家真实操作永远走控件。
2. **`SHOT` 是异步排队**：同一条命令里紧跟 `SHOT.FILE` 一定查不到文件；要下一批命令再查。
3. **cmd 文件读后即删**：别保持句柄打开，也别两批命令同时写同一个文件。
4. **`FIND` 覆盖同名句柄**：每次都会重置 `@obj0..@objN`；重要对象先 `HANDLE` 起个自己的名字。
5. **全在主线程跑**：`TYPES` 上限调很大、或 `DUMP` 展开深结构会掉帧（排查时可以接受，别在录视频时用）。
6. **`SET` 的空格**：必须是 `SET <左> = <右>`；写成 `SET a=b` 会报用法错误。
7. **只在本机进程内**：没有网络端口，别人连不上；但也意味着必须在游戏进程里执行。

## 7. 为什么不用 TCP / 后台线程

早期版本试过 TCP + 后台线程，放弃了：排查期游戏进程曾多次「莫名消失」（最后定位是**启动方式**把游戏挂在了调用方的作业对象里，
命令结束即被杀，与插件无关），当时误以为是 RPC 线程导致；而文件桥不需要端口、不需要线程，
所有命令都在 Unity 主线程执行，读写的都是引擎 API（`Resources`/`GameObject`/`ScreenCapture`），没有跨线程安全问题。
代价是有最多 10 帧的延迟，对排障无影响。
