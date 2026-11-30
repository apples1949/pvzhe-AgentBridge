# AI 调试桥（AgentBridge）

给**外部 AI / 脚本**用的游戏内调试 Mod：你在桥目录里放一条 JSON 命令，游戏自己执行并回写结果。
不用抢窗口焦点、不用截全屏、不用外挂鼠标——截图和输入都由游戏本体完成。

> 这是开发调试工具，不面向玩家分发：不进卡池、不加 UI、不改战斗数值，平时开着一句话不占事。
>
> **v0.1.5（2026-11-30）自包含分发**：把 **10 条预置脚本 + 本 README** 编译进 DLL。
> 只拿到一个 `.pmod` 的人（没有源码目录）也能立刻有示例可抄、有手册可读——
> 游戏启动时自动释放到桥目录的 `scripts\_templates\`（**不会被自动执行**）和 `README-AgentBridge.md`，
> **只补缺、不覆盖**，你手改过的文件不会被冲掉。包体 66 KB → 162 KB。
>
> - 版本：**0.1.5**
> - 适配游戏：**0.33.0**
> - 仓库：<https://github.com/apples1949/pvzhe-AgentBridge>
>
> 状态：**已实机验证一轮**（2026-11-24，见 `证据-20261124-AI调试桥\验证记录-20261124.md`）：
> 加载 / 场景直达 / `dialog Shop` / 截图 / `clickButton` / `level` 开战 / `dump cards|grid` / `console` 均通过；
> 第三轮（正式章节关卡）：**`plant`（正常扣阳光 500→375）/ `shovel` / `glove`（含目标不可放时自动回退）全部通过**。
> 第四轮：`LevelChoose` 直达通过；发现**宿主主界面按钮只认 `pressed` 信号**（合成鼠标事件无效），
> 故 `clickButton` 默认 `mode` 已改为 `signal`。
> 第五轮：新增 `adventure`（按章节/关卡号开原版关，可 `preset` 跳选卡）、`slot`（原生选卡）、
> `pause`（暂停/时间倍率）、`drag`（拖拽）、`wait` 的 `dialog`/`node`/`gone` 条件、`_cancel` 中断；
> **`key` 已判定有效**（Space → 暂停）。
> 第六轮：新增 `keys`（列植物/僵尸键）、`node`（节点详情+属性）、`scroll`（滚轮）、`waitSlot`（等卡可用）、
> `shot` 的 `clip`/`box`（区域截图与红框标注）、`key text` 逐字打字、`key Ctrl+A` 组合键；
> `bridge.py` 增加 `record`/`replay`（用例回放）；Mod 配置新增 **只读模式** 与 **op 白名单**。
> 第七轮（补齐清单）：新增 `levellist` / `audio` / `readlog` / `modsetting`（读写别的 Mod 配置）/
> `longpress` / `pixel`（取色）/ `compare`（图差）/ `clean`（目录裁剪）；`plant` 补**宽占地卡反射走 PlantFootprint**；
> `shovel`/`glove` 支持 `character` 指定角色；`adventure` 支持 `features` 注入（补 Glove 等扩展 Feature）；
> 新增配置 `keepFiles`（每类最多保留文件数，默认 200，超量自动删最旧）；桥自身日志落到 `logs/bridge.log`。
>
> **v0.1.1（2026-11-28）补齐四项遗留**（PC 实机验证通过，见 `交接-调试桥进度-20261128.md` §十一）：
> ① **多点触摸** `touch` / `pinch`（`InputEventScreenTouch`+`ScreenDrag`，带手指 `index`；
>    `pinch` 在开了战斗缩放的 27×15 超大地图上实测能把镜头 zoom 从 0.4 推到 0.8 再推回 0.4）；
> ② **中文输入** `input`（直写 `LineEdit`/`TextEdit` 的 Text，绕开 IME；`key text` 遇非 ASCII 自动回落）；
> ③ **队列撤回** `drop`（删 `inbox` 排队命令，正在执行那条不动；`bridge.py drop|queue` 在主机侧删文件，另有 `active.json` 兜底）；
> ④ **稳定截图策略**（容差稳定判定 + 加载浮层防抖 + 拍完复查重拍，修掉基线拍到"加载中"的 99.7% 假差异）。
> 另新增 `dump input`（输入状态与所有输入框内容探针）与预置脚本 `06-newfeatures-smoke`。
>
> **v0.1.2（2026-11-28）探针正确性修复**（PC 实机逐项验证，见交接文档 §十二）：
> 在系统扫全部 op 时接出 5 项缺陷并修好——① **`dump cards` 的 `rect` 全错**（取的是隐藏的手机版卡槽容器，
> PC 上指到栅栏旁）⇒ 改用 `GetGlobalRect() × finalTransform`，实测按该坐标 `click` 能真正点中卡片
> （`selected` 变 `True`）；② `dump cards` 的卡片名一直为空 ⇒ 多路兜底；③ 卡片滑入动画期间 rect 是负数
> ⇒ 新增 `rectUsable` 标记；④ `dump tree` 超 4000 行**静默截断**（会让外部误判"节点不存在"）
> ⇒ 新增 `count`/`truncated`/`truncatedAtLevel` + `cap` 参数，`note` 明确写"truncated"；
> ⑤ `assert` 无法断言图片按钮 ⇒ 新增 **`button`** / **`slotKey`** / **`count`** 三类断言。
> 新增预置脚本 `07-probe-correctness` 固化以上修复。
>
> **v0.1.3（2026-11-28）扫盲区**：盘点覆盖率发现 **60 个 op 名里有 39 个从未进过回归脚本**，逐类实测后——
> ① 修 **`console` 漏收输出**（宿主有两条输出路径：命令回调 / `PrintLine` 直接写 RichTextLabel，
> 桥只收了前者，导致 `/help`、`/debuglist` 误报 `no-output`）；② 新增 **`consoleOpen`** op（走输入框真实提交做对照）；
> ③ 确认 **`/sun` 在 0.33.0 发布版自身失效**（原生路径同样把阳光设成 0，宿主 bug，文档已标注别用）。
> 新增预置脚本 `08-blindspot-sweep` 覆盖这些 op。
>
> **v0.1.4（2026-11-29）四项能力补齐**（PC 实机验证，见 `证据-20261129-AI调试桥v0.1.4/验证记录-20261129-v0.1.4.md`）：
> ① **`shot`/`compare` 忽略区域** `ignoreRects:[[x,y,w,h],…]` —— 常驻动画的 HUD/时钟/粒子不再把基线比对逼到放宽容差；
>    坐标按**整屏窗口像素**给（内部自动减 clip 偏移），分母 = 总像素 − 忽略像素，热区图里忽略区画暗蓝。
> ② **`plant`/`shovel` 批量** `items:[…]` —— 元素可写 `{slot,row,col}` 或 `[slot,row,col]`（shovel 是 `[row,col]`），
>    桥内部**就地展开成多个单步**，每步独立占一帧、带 `batchIndex`；`batchOptional:true` 让某格失败不拖垮整条命令。
> ③ **`node` 按属性名取字段** `property:"a/b/c"`（别名 `get`）—— 支持点路径，逐段走 Godot 属性 → C# 属性/字段 →
>    无参方法；`position/x`、`config/name`、`get_children()` 都能取；取不到时**明确失败**而不是给 null。
> ④ **带上限探针统一 `truncated`** —— `keys`/`readlog`/`dump buttons`/`dump grid`/`dump cards`/`node --props`/`levellist`
>    全部回 `truncated` + `count`/`limit`/`cap`（此前只有 `dump tree` 有）。
> 新增预置脚本 `09-v014-features`（33 步）固化以上四项。
>
> **本轮实机接出并修掉的 4 个真缺陷**（改代码时踩到，都已修）：
> ① `Variant` 里的 `Vector2` 是值类型、不能逐段下钻 ⇒ 点路径先解包成 CLR 值；
> ② Godot `Object.Get(不存在的属性)` **不抛异常只返回 null** ⇒ 先查 `GetPropertyList()` 才能区分"空值"与"没这个属性"；
> ③ `JsonNode` 有父对象，`JsonArray.Add()` 后再 `Insert` 会抛 `The node already has a parent.` ⇒ 展开容器用普通 `List<T>` + 全量 `DeepClone`；
> ④ shovel 的数组写法是 `[row,col]` 两项，却按 3 项判定 ⇒ 按 op 区分。
>
> **2026-11-30 复核又补了 5 项**（同一轮改动里自己找出来的）：
> ① **全图被 `ignoreRects` 覆盖时 `changedRatio` 会算成 0 ⇒ 假通过**！现在显式回 `status:"no-pixels"` 并判失败；
> ② `batchOptional` 会把"元素写错"也吞成 `optional-skipped` ⇒ **写错的元素不吃 `batchOptional`**，
>    只有显式 `optional:true` 才允许跳过（否则全写错 = 整条假通过）；
> ③ `batchOptional` 的失败提示会被**上一次**的 `_lastBatchError` 污染 ⇒ 展开成功时清空；
> ④ `node` 的 `property` 以前取到值就 return，导致 **`props:true` 被静默忽略** ⇒ 现在两者可共存；
> ⑤ `bridge.py` 完全不支持新参数 ⇒ 已加 `--ignore-rects` / `--rebaseline` / `--items` / `--batch-optional` / `node --property`。

---

## 1. 快速开始

1. 确认游戏里已启用「AI 调试桥」（首次安装后需要**重启游戏一次**才生效）。
2. 桥目录（默认）：

   ```
   %APPDATA%\Godot\app_userdata\植物大战僵尸杂交版\Mods\AgentBridge\
   ```

   里面会自动出现 `inbox\ outbox\ done\ shots\ logs\` 和一份 `agent.md`（协议速查）。
3. 发一条命令（两种方式任选）：

   ```powershell
   # 方式 A：本仓库自带的小工具（推荐）
   python mods\AgentBridge\bridge.py status

   # 方式 B：手写文件
   # 存成 %APPDATA%\...\Mods\AgentBridge\inbox\001.json
   {"op":"status"}
   ```

   `status` 的结果写在 `outbox\001.result.json`，`bridge.py` 会直接打印出来。

---

## 2. 目录与文件

| 路径 | 谁写 | 作用 |
|---|---|---|
| `inbox\*.json` | **外部** | 命令；按文件名升序一条一条执行（同一时刻只跑一条） |
| `outbox\*.result.json` | Mod | 每条命令的结果（`ok` / `steps` / `state` / `error`） |
| `done\*.json` | Mod | 执行完的命令归档（配置 `keepDone=false` 则直接删） |
| `shots\*.png` | Mod | 截图，文件名 = `<name>_<HHmmss>.png` |
| `agent.md` | Mod | 协议速查（每次启动重写，保证文档和代码同步） |
| `logs\` | — | 预留目录，桥自身日志目前走 `godot.log` |

写入都是「临时文件 + 改名」，外部不会读到半个 JSON；读命令时若文件被占用，本轮跳过、下轮再试。

**保留策略**：两道上限——`keepFiles`（默认 **48**）限制文件数，`keepShotMB`（默认 **40**）限制 `shots` 总字节；
先按文件数裁，再按体积裁（单张 1620×900 PNG 约 1.4–2.3MB，只靠文件数压不住体积）。

每 20 条命令自动按最后写入时间删最旧；也可随时 `python bridge.py clean` 手动裁一次。
热区图（`heatmap-*`）与失败截图（`fail_*`）各自保留 `keepFiles/4` 张；基线图（`shots\baselines\*`）单独保留 30 张（`_keepBaselines`）。
`runs.jsonl` 超过 2MB 时会自动截半（保留最近 `keepRuns`=5000 行），避免每次生成报告都全量重解析。
桥自身日志写 `logs/bridge.log`（超过 256KB 自动截半），宿主日志用 `readlog` op 读。

---

## 3. 命令格式

单步：

```json
{ "id": "c1", "op": "scene", "name": "LevelChoose" }
```

多步（推荐；**一帧推进一步**，天然带等待）：

```json
{
  "id": "c2",
  "timeoutMs": 15000,
  "ops": [
    { "op": "scene", "name": "MainMenu" },
    { "op": "wait", "scene": "MainMenu" },
    { "op": "shot", "name": "menu" },
    { "op": "clickButton", "label": "冒险" },
    { "op": "wait", "ms": 800 },
    { "op": "shot", "name": "after-click" }
  ]
}
```

- 参数既可以平铺在 op 上，也可以放进 `"args": {...}`（两种等价）。
- 任一 op 失败 ⇒ 整条命令中止，`ok=false`，`error` 里是那一步的说明；后续 op 不再执行。
- 某一步加 `"optional": true` ⇒ 该步失败不算错（用于"可能不存在的按钮"这类步骤）。
- 每步默认超时 12s（命令级 `timeoutMs` 或步骤级 `timeoutMs` 可覆盖）；`wait` op 用自己的条件+超时。

结果示例：

```json
{
  "id": "c2",
  "ok": true,
  "elapsedMs": 1830,
  "steps": [
    { "op": "scene", "ok": true, "ms": 900, "note": "arrived" },
    { "op": "shot",  "ok": true, "ms": 12,
      "data": { "path": "...\\shots\\menu_201512.png", "width": 1620, "height": 900 } }
  ],
  "state": { "scene": "MainMenu", "battleReady": false, "windowSize": [1620, 900], "backgrounder": false }
}
```

`state` 是命令结束那一刻的状态快照（和 `status` op 同结构），方便外部判断"下一步该干什么"。

---

## 3.5 预设脚本（一次写好，自动执行）

不想每次都临时发指令时，把整段流程写成**脚本文件**放进桥目录 `scripts\`：

```powershell
# 存一个脚本（也可以直接用记事本写 scripts\my-run.json）
python mods\AgentBridge\bridge.py script my-run --body '[{"op":"adventure","chapter":1,"level":1},
  {"op":"choose","cards":"PlantSunflowerPea,PlantFirenut"},
  {"op":"plant","slot":1,"row":3,"col":3},
  {"op":"shot","name":"auto"}]'

python mods\AgentBridge\bridge.py script --list     # 看看有哪些排队中
```

- **游戏一启动就会自动跑**：桥会先等启动页出现、自动点「点击开始」、到主菜单后按文件名顺序执行脚本；
  执行完的脚本移到 `scripts\_done\`（不会重复跑）。
- 脚本里可以写任意多步 `ops`，语法与 inbox 命令完全一致。
- 想让它每次启动都跑同一个流程 ⇒ 把文件放回 `scripts\` 即可。
- 脚本支持 `"autoStart": false`（桥在启动页不会自动点「点击开始」，等你手动进游戏后再执行该脚本）；步骤支持 `"optional": true`（该步失败不算错）。
- `adventure` 默认 `resetBefore:true`：若当前正在战斗，会先回主菜单再开新局（否则宿主会丢弃 ChangeScene）。
- 队列规则：**inbox 优先，inbox 空了才轮到 scripts**；同一时刻只跑一条命令。

### 自带的 3 条预置脚本

Mod 目录 `scripts\` 里放着可直接用的模板，一条命令装进桥目录：

```powershell
python mods\AgentBridge\bridge.py script --install all     # 装全部
python mods\AgentBridge\bridge.py script --install 02-battle-1-1
```

| 脚本 | 做什么 |
|---|---|
| `01-smoke-status` | status → 读日志 → 截图（冒烟） |
| `02-battle-1-1` | 开 1-1 → 自动选 7 张卡 → 种一株 → 截图 |
| `03-regression-plant-shovel` | 带 6 处断言的完整回归：回主菜单 → 开战 → 战中断言 → 种 → 冷却断言 → 铲 → 图差 → 战中断言 |
| `04-assert-suite` | 主菜单断言套：场景/节点/路径/批量/单点取色/区域取色 |
| `05-assert-fail-example` | **故意失败**，用来验收"失败自动截图存证"（预期 `ok=false`） |
| `07-probe-correctness` | **探针正确性回归**（v0.1.2 修的五项）：`dump cards` 的 rect 能点中卡片、卡片名非空、`dump tree` 截断有标记、`button`/`slotKey`/`count` 三类新断言、按 rect 点击后 `selected` 变 True |
| `08-blindspot-sweep` | **盲区回归**（v0.1.3）：把以前从未进过脚本的 op 全跑一遍——`backgrounder`/`keys`/`levellist`/`levels`/`audio`/`modsetting`/`node`/`scroll`/`move`/`longpress`/`drag`/`key`/`press`/`screenshot`/`pick`/`console`/`clean`/`dialog` 计数 |
| `09-v014-features` | **v0.1.4 四项新能力**：`keys`/`readlog`/`dump buttons`/`dump grid` 的 `truncated` 口径 → `node` 点路径取 `visible`/`position/x`/`name`（含一条故意不存在的字段）→ 同基线三次截图（建基线 / 普通比对 / `ignoreRects` 忽略上下各 120px）→ 开 1-1 → **批量种两株** → **批量铲两格** → 战中断言 |
| `06-newfeatures-smoke` | v0.1.1 四项新能力冒烟：`touch` 按下/抬起（用 `dump input` 的 `mouseLeft` 证明真投递）→ 多指 `index` → `pinch` → 中文 `input` → `drop --dryRun` → 截图 |

装好后启动游戏即可全程无人值守跑完，结果在 `outbox\<脚本名>.result.json`。

### 脚本复用（`call`）

把常用前置抽成子脚本，其他脚本直接展开复用：

```json
// scripts\sub-menu-check.json
{"ops":[{"op":"scene","name":"MainMenu"},{"op":"assert","scene":"MainMenu","node":"AdventureButton"}]}

// scripts\06-call-demo.json
{"ops":[{"op":"call","script":"sub-menu-check"},{"op":"shot","name":"after-call"}]}
```

`call` 会把被调脚本的 ops **就地插入**当前命令继续执行（读 `scripts\`，禁止自调用）。

## 3.6 断言（让脚本自己判断对不对）

```jsonc
{"op":"assert","scene":"TowerDefense"}                        // 场景键
{"op":"assert","node":"TowerDefenseControlNew"}                // 节点存在且可见
{"op":"assert","path":"/root/MainMenu/Background","visible":true}
{"op":"assert","text":"点击开始"}                               // 界面上有这段文字（"contains":false 取反）
{"op":"assert","battle":true}                                  // 战斗运行中
{"op":"assert","slot":1,"ready":true}                          // 某槽位的卡可用
{"op":"assert","pixel":[10,10,"#0c4b16"],"tolerance":40}       // 截图取色（窗口像素）
{"op":"assert","region":[0,0,50,50,"#0c4b16"],"tolerance":80}  // 区域平均色
{"op":"assert","asserts":[{"kind":"scene","value":"MainMenu"},
                          {"kind":"node","value":"AdventureButton"}]}   // 一次多条

// v0.1.2 新增三类
{"op":"assert","buttonName":"AdventureButton"}                 // 按钮存在+可见+可点（图片按钮没文字，用它）
{"op":"assert","buttonLabel":"冒险","enabled":false}            // 按钮存在但要求被禁用
{"op":"assert","slotKey":1,"key":"PlantSunflowerPea"}          // 第 1 槽必须是指定卡（saveKey 或名称，子串匹配）
{"op":"assert","countName":"AdventureButton","count":1}        // 按类名/节点名统计数量（countVisible 默认 true）
```

- 同一条 `assert` 里可以同时写多个键（全部满足才算过）。
- 失败时回包带 `data.checks:[{kind,ok,detail}]`，一眼看出哪条不符。`button` 断言通过时还会回 `buttonCenter`（可直接拿去 `click`）。
- **命令失败会自动截图存证**：结果里多出 `failureShot`（绝对路径），AI 直接看图定位。
- 注意：**图片按钮没有文字**，`text` 断言对它无效 —— 用 `buttonName`/`node`/`path`。
  （`button` 断言会顺带校验"可见 + 未禁用"，比 `node` 更适合"这按钮现在能不能点"这类判断。）
- **颜色断言要先取样**：界面/背景色会随状态变（主菜单亮/暗就不同），别把色值写死在脚本里。
  先用 `{"op":"pixel","points":[[10,10]]}` 拿到当前 `hex`，再把它写进 `assert.pixel`。

## 3.7 汇总报告（每条命令自动记账）

桥目录里会多两个文件：

| 文件 | 内容 |
|---|---|
| `runs.jsonl` | 每条命令一行：`id/file/script/ok/time/elapsedMs/steps/failedStep/error/failureShot` |
| `report.json` | 按 id 汇总：`runs`（总次数）、`passes`（通过次数）、`lastOk`、`lastElapsedMs`、`lastFailedStep`、`lastError`、`lastFailureShot`，外加 `totalIds/totalRuns/totalPasses/lastRunFailed` |

```powershell
python mods\AgentBridge\bridge.py report          # 打成表看
python mods\AgentBridge\bridge.py report --raw    # 原始 JSON
```

> 脚本里写 `"expectFail": true` ⇒ 它的失败记为 **XFAIL（预期失败）**，与真故障分开统计
> （`report.json` 的 `lastRunFailed` 是真失败数，`lastRunExpectedFailed` 是预期失败数）。

输出示例：

```
报告时间 2026-11-26T23:41:29 ｜ 共 5 个 id / 7 次运行 / 通过 6 次 ｜ 最近失败 1 个
  [PASS] call-demo            runs=2 passes=2
  [FAIL] assert-fail-example  runs=1 passes=0  failedStep=assert err=断言失败 1/1 项
        shot: ...\shots\fail_assert-fail-example_234128.png
```

## 3.8 视觉基线（UI 回归）

`shot` 给一个 `baseline` 名字，就和基准图比对：

```jsonc
{"op":"shot","name":"menu","baseline":"main-menu"}                        // 首次：建基准，note=baseline-created
{"op":"shot","name":"menu","baseline":"main-menu","maxDiffRatio":0.01}     // 之后：比对
```

返回里的 `data.baseline`：

| 字段 | 含义 |
|---|---|
| `status` | `created` / `identical` / `differs` / `size-mismatch` / `missing` / `unreadable` |
| `changedRatio` / `changedPixels` / `meanDiff` | 差异比例、差异像素数、平均通道差 |
| `ok` | 是否在 `maxDiffRatio` 以内（不一致会让这一步 **失败**） |
| `heatmap` | **热区图**路径：差异像素涂红、其余压暗 |
| `diffBox` | 差异包围盒 `[x,y,w,h]` |
| `regions` | 差异最集中的前 8 个 16×16 格 `[{x,y,w,h,count}]` |

基准图存在 `shots\baselines\`（每张旁有 `.meta.json` 记录尺寸）。想重建基准：删掉那张 PNG 再跑一次即可。

**局部基线**：`shot` 同时给 `clip` 和 `baseline`，就只比对那一块（实测可用）：

```jsonc{"op":"shot","name":"btn","clip":[1000,400,320,160],"baseline":"menu-btn","maxDiffRatio":0.02}```

⚠️ 局部基线与整屏基线**要用不同名字**：尺寸不同时会报 `size-mismatch` 并给出 `sizeGolden`/`sizeCurrent` 和提示（换 clip/scale 或窗口尺寸变了）。

**画面稳定判定**（v0.1.1 起改成**容差模式**，并且拍完再复查）：

| 参数 | 默认 | 作用 |
|---|---|---|
| `stable` | `true` | 关掉就立刻截 |
| `stableTolerance` | `0.01`（1%） | 隔 `stableGapMs` 取两帧，**差异比例 ≤ 容差**就算"已稳"。主菜单常驻动画实测 0.25~0.45%，所以 1% 能判稳；设 `0` 则要求逐帧完全一致（旧行为） |
| `stableGapMs` / `stableMaxMs` | 150 / 2500 | 两帧间隔 / 最多等多久（超时照截，`stable` 标 `false`） |
| `settleMs` | 180 | 截前先静候一段，让宿主的加载浮层有机会上屏（它是 `CallDeferred` 挂的） |
| `settleRetry` | 3 | 拍完复查发现"还在过渡 / 场景刚换过"就丢弃重拍，最多几次 |

回包里的诊断字段：`stable` / `stableMode`(`tolerance`\|`exact`) / `stableFrames` / `settledDiff`（实测两帧差异）/
`waitedOverlay`（等过过渡）/ `retriedTransition` + `retriedReason`（重拍过几次、因为什么）。

> 为什么改：旧实现要求"像素签名完全相等"，主菜单这种常驻小动画永远不相等 ⇒ 每次都超时、`stable=false`，
> 基线里长期留着 0.1~0.3% 的自然抖动。现在改成容差判定，并把实测抖动写进 `settledDiff`，
> 外部据此决定基线 `maxDiffRatio` 要不要放宽。
>
> 另一类假差异（差异 99.7%）是**过渡帧**：宿主的加载浮层是 `CallDeferred` 挂上来的，`scene` op 判"到达"的那一帧
> 浮层还没上屏；等浮层出现时图已经截完。修法是「先静候 → 每帧复查浮层 → 拍完再复查、必要时丢弃重拍」，
> 并且**截图期间场景变了也算失败重拍**（例如上一条命令点中了会切场景的按钮）。

**忽略区域 `ignoreRects`（v0.1.4）**：

主菜单/战斗 HUD 上总有常驻动画（太阳表盘、波次进度条、粒子、金币），做 UI 回归时它们会把差异顶到 0.2~0.5%，
逼你一直放宽 `maxDiffRatio`——等于把"真回归"也放过去了。`ignoreRects` 让这些区域**完全不参与判定**：

```jsonc
{"op":"shot","name":"menu","baseline":"main-menu",
 "ignoreRects":[[0,0,1620,120],[0,780,1620,120]],   // 上边 120px + 下边 120px
 "maxDiffRatio":0.005}
```

| 要点 | 说明 |
|---|---|
| 坐标系 | **整屏窗口像素**（和 `click`、`dump buttons[].center`、截图一致）。给了 `clip` 时**不用自己减偏移**，桥内部会减 |
| 分母 | `总像素 − 忽略像素`。忽略 24% 面积时，剩下 76% 里差 1% 才判 1%，不会因为"忽略了一大块"把比例算歪 |
| 收窄 | 完全在图外的矩形直接丢掉；负数 `w`/`h` 视为写反、自动翻正 |
| 回包 | `data.baseline.ignoreRects`（夹到图内后的实际矩形）、`ignoredPixels`（被排除的像素数） |
| 热区图 | 忽略区画成**暗蓝**，正常差异是红色、未变化压暗——一眼能分清"这里变了但被忽略了"和"这里真的变了" |
| `compare` | 同样支持 `ignoreRects`，坐标就是这两张图自己的像素坐标（不加 clip 偏移） |

实测（主菜单 1620×900，忽略上下各 120px）：`ignoredPixels=388800`（正好 2×1620×120），
差异像素 `2257 → 1850`，`maxDiffRatio` 因此可以从 1% 收到 0.5%。

## 4. op 参考

### 4.1 场景与界面

| op | 参数 | 说明 |
|---|---|---|
| `status` | — | 场景键 / 是否加载中 / 是否战斗 / 战斗是否跑起来 / 窗口与视口尺寸 / `finalTransform` / `Backgrounder` / 格子数 / 桥目录 |
| `scene` | `name` | 直达场景，**等真正到达才返回**。白名单见 §5；传错名字直接失败（不冒险调用宿主的静默失败路径） |
| `dialog` | `name` | 开弹窗：`Shop`（商店）、`Almanac`（图鉴）；`name:"close"` 关掉全部弹窗。**要在到达对应场景之后再单独一步调用**（切场景会清空弹窗） |
| `wait` | `ms` / `scene` / `battle` / `notPaused` / `dialog` / `node` / `gone` | 等到条件成立（可组合；`gone:true` = 等它消失） |
| `dump` | `what` | 探针：`status` / `tree`（`depth` + `cap`）/ `buttons` / `dialogs` / `cards` / `grid` / **`input`** / `all` |
| `drop` | `match`,`ids`,`scripts`,`keep`,`dryRun` | **撤回排队中的命令**（不是中断当前这条 —— 那是 `cancel`）。正在执行的那条永远不动；被撤的命令补一条 `ok=false, dropped=true` 结果，免得外部一直等到超时 |
| `adventure` | `chapter`,`level`,`preset`,`features`,`difficulty`,`modeKey` | 按章节/关卡号开**原版**关（都从 1 开始）；
  `preset:"A,B"` 把卡槽改写成 PRESET 并跳过选卡；`features:"Glove"` 给原版关补挂扩展 Feature（原版关多半没有手套） |
| `slot` | `slot`,`on`,`force` | 按槽位选卡/取消（走宿主原生 `Pressed()`，自带 0.2s 去抖重试） |
| `pause` | `on`,`timeScale` | 暂停/恢复、改时间倍率（桥在暂停态照样跑命令） |
| `drag` | `from`,`to`,`steps` | 拖拽手势（按下 → 分步移动 → 抬起） |
| `keys` | `kind`=plant/zombie, `limit` | 列出可用键（拼关卡 JSON 用），返回 `total`/`count`/`limit`/`truncated` 与截断后的 `keys` |
| `node` | `path`/`name`, `props`, **`property`** | 节点详情：类名、路径、可见性、窗口像素矩形与中心、文本；`props:true` 附前 80 个属性（超量回 `truncated`）。**`property:"a/b/c"`（别名 `get`）按点路径取任意字段**，每段依次试 Godot 属性 → C# 属性/字段 → 无参方法（如 `position/x`、`config/name`、`get_children()`）；取不到则**明确失败**并给 `propertyError`，值为 `null` 只代表"这个属性确实是空的" |
| `scroll` | `x`,`y`,`notches` | 滚轮（负=向下），先把光标悬到落点再发滚轮 |
| `waitSlot` | `slot`,`timeoutMs` | 等某槽位的卡可用（`alive && !coolingDown`），默认等 60s |
| `levellist` | `modeKey`,`chapter`,`level` | 列关卡：`modes`（大类）+ 每章 `name`/`levelCount` + 每关 `saveKey`/各难度 `uid` |
| `audio` | — | 当前 `volumeSfx`/`volumeMusic`、正在播放的 `playing:[{type,stream}]`、队列长度 |
| `readlog` | `lines`,`filter` | 读宿主 `user://logs/godot.log` 尾部（共享读，游戏占用也能读） |
| `modsetting` | `mod`,`key`,`set` | 读/写任意 Mod 的 `ModSettings` 配置；`set` 写值（重启后生效） |
| `longpress` | `x`,`y`,`holdMs` | 长按（默认 800ms） |
| `pixel` | `x`,`y` 或 `points:[[x,y],…]` | 取点颜色，返回 `hex` 与 `rgba` |
| `compare` | `a`,`b`,`stride`,`threshold`,**`ignoreRects`** | 两张截图差异：`changedRatio`/`meanDiff`/`changedPixels`；`a`/`b` 可只给 `shot` 的 name（取最新）。`ignoreRects` 见 §3.8 |
| `clean` | `what`,`keepFiles` | 裁剪 `shots`/`done`/`outbox`，返回各类删除数 |
| `assert` | `scene`/`battle`/`node`/`path`/`text`/`slot`/`pixel`/`region`/`asserts`,`tolerance` | **断言**：不满足则失败并中止。详见 §3.6 |
| `call` | `script` | 把另一个脚本的 ops 就地展开（复用前置步骤），只读 `scripts\`，禁止自调用 |
| `report` | — | 刷新并返回汇总报告（一般直接读 `report.json` 更快） |
| `choose` | `cards` / `count`,`category`,`start`,`waitReadyMs` | 在**选卡界面**选卡并开打。
  `cards:"A,B"` 按名字选；`count:N` 则**按费用从低到高自动选满 N 张**（可配 `category:"White"`）。
  
'
      '  内部会先等 `OnChooseOver` 挂上订阅者再点（否则清空卡池、界面空白），并等战斗真正跑起来 |

`dump buttons` 是"盲点按钮"的关键：它列出所有可见按钮的**窗口像素矩形与中心点**，直接拿 `center` 去 `click` 即可。

```json
{"op":"dump","what":"buttons"}
→ data.buttons: [ {"path":".../AdventureButton","label":"冒险","center":[287,455],"rect":[240,420,94,70],"disabled":false}, ... ]
```

### 4.2 截图与输入

| op | 参数 | 说明 |
|---|---|---|
| `shot` | `name`,`scale`,`clip`,`box`,`baseline`,`maxDiffRatio`,`stable`,**`ignoreRects`** | 截当前画面到 `shots\`。`clip` 只截一块、`box` 画红框；**`baseline:"名字"` 与基准图比对**（首次自动建 `shots\baselines\<名字>.png`），`maxDiffRatio` 默认 `0.01`；`stable:false` 可关画面稳定等待；**`ignoreRects` 排除常驻动画区域**（见 §3.8）；**`rebaseline:true` 先删旧基准再重建**（带基线的脚本要可重复执行就得用它） |
| `click` | `x`,`y`,`button`,`holdMs`,`count`,`warp` | 按**窗口像素**快速点击（默认左键、按住 70ms、1 次）。`warp:true` 会先把真实光标挪过去、点完复原 |
| `clickButton` | `label`/`name`/`path`,`mode` | 找可见按钮并点击；`mode:"mouse"`（默认，真实事件）或 `"signal"`（直接发 `pressed`） |
| `move` | `x`,`y`,`restore` | 只移动真实光标（种植/选卡这类读系统光标的逻辑才需要） |
| `key` | `key` 或 `text` | 注入按键（Godot `Key` 枚举名，支持 `Ctrl+A`/`Shift+Tab` 组合）或**整串文本**（逐字符注入，30ms 间隔）。⚠️ 逐字符只对 ASCII 稳；**文本含非 ASCII 时自动改走 `input`**（直写控件），回包里 `fallback:"input"` |
| `input` | `text`,`path`/`name`,`mode`=`replace`\|`append`,`submit` | **直接给输入框赋值**（`LineEdit` / `TextEdit`），中文、emoji 都可靠——绕开 IME 与逐字符注入。不给 `path`/`name` 就用**当前有焦点的控件**；`submit:true` 额外触发 `text_submitted`（相当于回车）。回包给 `path`/`text`/`length`/`type` |
| `touch` | `x`,`y`,`action`=`tap`\|`down`\|`up`\|`move`,`index`,`holdMs`,`to`,`steps` | **单指/多指触摸**：发 `InputEventScreenTouch` / `InputEventScreenDrag`，`index` 就是手指编号（多指手势第二根用 1）。坐标同样是**窗口像素**。给 `to:[x,y]` 即单指拖动（分 `steps` 步移动再抬起） |
| `pinch` | `center`,`from`,`to`,`angleDeg`,`steps`,`index` | **双指缩放/旋转手势**：两指以 `center` 为中心、间距 `from → to`、整体旋转 `angleDeg` 度，分 `steps` 步走。⚠️ 宿主只对**开了战斗缩放的地图**处理捏合（见 §4.5） |

> 事件走 `Input.ParseInputEvent`（会同步更新 InputMap 动作状态，`IsActionJustPressed` 才认），
> `Device` 固定 0（`-1` 会被宿主当"触摸模拟鼠标"丢弃）。

### 4.3 战斗

| op | 参数 | 说明 |
|---|---|---|
| `level` | `file` 或 `json`,`mode` | 读一份关卡 JSON 直接开战。默认 `mode:"Sandbox"`（**不写冒险进度**）。等战斗场景进来才返回 |
| `plant` | `slot`,`row`,`col`,`free`,`useSun`,`ignoreAlive`,**`items`**,`batchOptional` | 第 `slot` 张卡（1 开始）种到 `col` 列 `row` 行（都 1 开始）。`free:true` 或 `ignoreAlive:true` = 走纯生成（不扣阳光、不进 CD，且依次尝试 `config.Plant(grid)` → `skipPlacementCheck:true` → `noLimit:true`，成功的那一档写回 `tried`）。**`items:[{slot,row,col},…]` 或 `[[slot,row,col],…]` 批量种**（展开成多步，每步带 `batchIndex`；`batchOptional:true` 时某格失败不中断） |
| `shovel` | `row`,`col`,`percentage`,`character`,**`items`**,`batchOptional` | 铲该格；`percentage` 默认 `0.5`（主植物层）；给 `character:"PlantXxx"` 则**定向**铲那株。**`items:[[row,col],…]` 批量铲**（第三项可选 = `percentage`） |
| `glove` | `fromRow`,`fromCol`,`toRow`,`toCol` | 手套搬运（先拿起、下一帧放下、再核对角色 `gridPos`） |
| `console` | `text` | 转发宿主控制台命令并收集输出：`/win` `/killall` `/skipwave` `/debug <项> on` `/help` …。回包给 `output`（已剥 BBCode）/`count`/`consoleOpen`/`logBefore`/`logAfter` |
| `consoleOpen` | `on` | 开/关宿主控制台面板（`CommandConsole.Open/Close`）。用于走"输入框真实提交"路径做对照调试 |

> ⚠️ **别用 `/sun`**：0.33.0 发布版的 `/sun <数量>` 会把阳光设成 **0**（宿主 delegate 收 `long`、其参数转换给的是 `int`，
> `Callable.Call` 类型不匹配时静默传 0）。走宿主自己的控制台输入框提交同样归零 ⇒ **宿主 bug，与本桥无关**。
> 要满阳光用 `/debug sunmax on`；`/coin`（同为 `long`）也可能有同样问题。
>
> `console` 现在同时收两条输出路径：命令回调 + `CommandConsole.PrintLine` 直接写入的日志。
> 若某条命令在发布版里静默返回（如 `/debuglist`），`note` 会明确写"宿主没往控制台写任何东西"，而不是含糊的 `no-output`。
| `backgrounder` | `on` | 写 `Backgrounder` 配置（失焦自动暂停开关；**后台点击的前提**） |

#### `dump cards` 的字段（v0.1.2 起可直接拿去点）

| 字段 | 含义 |
|---|---|
| `slot` | 槽位号（1 开始，= 界面从左到右） |
| `key` / `character` | 卡片 `saveKey` / 显示名（`config.name`，取不到时退到 `characterConfig.name`） |
| `cost` / `cooldown` / `cooldownLeft` / `coolingDown` | 费用与冷却 |
| `alive` / `locked` / `onlyDraw` / `ready` / `selected` | 可用性与选中态 |
| `rect` / `center` | **窗口像素**（与截图同坐标系），可直接 `click` |
| `rectUsable` | `false` 表示这个 rect 不可信（卡片还在**滑入动画**里，坐标可能是负数/屏幕外）⇒ 稍等再取 |
| `rectScreen` / `globalRect` | 两种原始算法结果，排查"坐标对不上"时用 |

> ⚠️ 历史坑：以前 `rect` 用的是 `GetScreenTransform()`，对卡槽这类**放在 ScrollContainer 里**的控件会整体偏
> （PC 上指到卡片右边的栅栏）。现在改用 `GetGlobalRect() × finalTransform`，实测能点中。
> 另外卡片有两套容器（PC `pcPacketContainer` / 手机 `mobilePacketContainer`），只有一套可见——
> 判坐标时要看你取到的是哪套，`visible` 字段会告诉你。

### 4.4 常用组合

```jsonc
// 开一局调试关 → 截图 → 种两株 → 看卡槽 → 胜利
{"ops":[
  {"op":"level","file":"C:\\...\\mods\\AgentBridge\\levels\\example-wave.json"},
  {"op":"wait","battle":true,"timeoutMs":20000},
  {"op":"shot","name":"battle-start"},
  {"op":"plant","slot":1,"row":3,"col":2},
  {"op":"plant","slot":2,"row":3,"col":4},
  {"op":"wait","ms":800},
  {"op":"dump","what":"cards"},
  {"op":"shot","name":"after-plant"},
  {"op":"console","text":"/win"}
]}
```

```jsonc
// 后台看一眼主界面并点"冒险"
{"ops":[
  {"op":"backgrounder","on":true},
  {"op":"scene","name":"MainMenu"},
  {"op":"shot","name":"menu"},
  {"op":"dump","what":"buttons"},
  {"op":"clickButton","label":"冒险"},
  {"op":"wait","scene":"LevelChoose","timeoutMs":12000}
]}
```

**批量种植 / 铲除（v0.1.4）**——一次铺一排，比逐条发命令省一半往返：

```jsonc
// 种 4 株（对象写法，可混用其他参数）
{"op":"plant","items":[
    {"slot":1,"row":3,"col":1},
    {"slot":1,"row":3,"col":2},
    {"slot":2,"row":4,"col":1},
    {"slot":2,"row":4,"col":2}
 ],"batchOptional":true}

// 同样的意思，数组写法 [slot,row,col]
{"op":"plant","items":[[1,3,1],[1,3,2],[2,4,1],[2,4,2]],"batchOptional":true}

// 铲一排（[row,col]，第三项可选 = percentage）
{"op":"shovel","items":[[3,1],[3,2],[4,1],[4,2]]}
```

| 要点 | 说明 |
|---|---|
| 执行方式 | 桥把 `items` **就地展开成多个单步**，每步独立占一帧、独立超时——不是在单帧里 for 循环，所以宿主地图/卡槽状态每步都是最新的 |
| `batchIndex` | 每个展开出来的步骤回包带 `batchIndex`（从 1 开始），失败时一眼看出是第几个元素 |
| 顶层参数继承 | `free`/`useSun`/`percentage`/`optional` 等写在**顶层**会作为默认值向下继承，元素里的同名字段覆盖它 |
| `batchOptional` | `true` 时给每个展开步骤加 `optional:true`：某格种不下/铲不到只记为 `optional-skipped`，不中断整条命令 |
| 失败定位 | 元素既不是对象也不是数组时，失败信息明确写 `items[N] 既不是对象也不是 [slot,row,col] 数组` |

> ⚠️ 踩过的坑：`JsonNode` 是**有父对象的 DOM 节点**，同一个节点不能同时挂在两个父级上
> （`The node already has a parent.`）⇒ 展开时新容器必须用普通 `List<T>`、所有取值一律 `DeepClone()`。

---

## 5. 场景直达表

宿主 `SceneManager` 只认这 8 个键（传其他名字会被静默丢弃，且旧场景已被禁用 ⇒ 画面卡死，所以本桥先做白名单校验）：

| 键（`scene.name`） | 场景根节点名 | 备注 |
|---|---|---|
| `MainMenu` | `MainMenu` | 商店/图鉴是这里的**弹窗**，不是场景 |
| `LevelChoose` | `LevelChoose` | 章节/关卡选择 |
| `TowerDefense` | `TowerDefenseControlNew` | 战斗；`isGameRunning` 为真才算就绪 |
| `ZenGarden` | `ZenGardenScreen` | 禅境花园（到达 ≠ 可用，加载失败会留在原地） |
| `Sandbox` | `SandboxScreen` | 沙盒；宿主自己的出口是 `LevelEditorStage` |
| `AwardSettlement` | `AwardSettlement` | 结算页 |
| `LevelEditorStage` | `LevelEditorStage` | 关卡编辑器 |
| `Loading` | `Loading` | 启动页，**别手动切** |

到达判定 = `SceneTree.CurrentScene` 节点名匹配 + 不在换场景中（+ 战斗还要 `isGameRunning`）。
**不能**用 `SceneManager.currentScene` / `OnSceneChange`：它们在切换**开始时**就置位了。

---

## 5.5 触摸与双指缩放（v0.1.1）

`touch` / `pinch` 发的是**真实触摸事件**（`InputEventScreenTouch` / `InputEventScreenDrag`），与鼠标事件是两条路：

- **PC 上也能用**：宿主工程开着 `input_devices/pointing/emulate_mouse_from_touch = true`，
  所以触摸会被引擎再转成一次鼠标事件——实测 `touch` 点「自制关卡」能真的进关卡编辑器，
  用 `dump input` 也能看到按住期间 `mouseLeft=true`。
- **别和鼠标事件混着发**：宿主收到触摸后会抑制鼠标 250ms。
- **双指缩放只在地图开了 `enableBattleZoom` 时才生效**。宿主源码
  `unpack\Registry\Battle\Feature\Camera\Control\TowerDefenseCameraControl.cs` 里：
  `CanProcessBattleZoomInput()` 要求 `_battleZoomEnabled`（来自地图配置 `enableBattleZoom = true`）；
  `HandleTouchInput` 只在 `_touchPositions.Count == 2` 且两指距离 ≥ 4px 时才改 `camera.Zoom`。
  目前工作区解包里**只有 27×15 的 `FrontlawnMapFrontlawnSuperBig` / `...Night` 两张图开了**这个开关。
- 实测（PC）：生存·娱乐玩法里用这张超大地图的关卡，`pinch center:[810,450] from:200 to:400`
  能把 `Camera2D.zoom` 从 `0.4` 推到 `0.8`，反向再推回 `0.4`（`node --name Camera2D --props` 可读 `zoom`）。

```powershell
python mods\AgentBridge\bridge.py touch 810 450                     # 单指点击
python mods\AgentBridge\bridge.py touch 225 193 --to 690 480 --steps 8   # 单指拖动
python mods\AgentBridge\bridge.py pinch 810 450 --from 200 --to 400      # 双指放大
python mods\AgentBridge\bridge.py pinch 810 450 --from 400 --to 200 --angle 30
```

> 手机上双指手势才是原生输入；PC 上主要用于"不抢焦点地模拟触摸类交互"。

---

## 6. 战斗内语义
- **槽位**：`seedBank.packetList` 的下标 + 1，就是界面上从左到右的卡。空槽不在列表里。
- **格子**：`col` = 列 = `gridPos.X`，`row` = 行 = `gridPos.Y`，**都从 1 开始**（宿主约定，别按 Godot 的 x/y 直觉写反）。
- **`plant`** 走 `TowerDefenseInGamePacketShow.Plant(gridPos, useSun, executeEvent)`：扣阳光、进冷却、派发行为事件，和玩家点卡再点地一样。
  `free:true` 改走 `config.Plant(gridPos)`：只生成，不扣阳光不进 CD。
- **`shovel`** 走 `cell.Shovel(shovelConfig, percentage)`；`percentage=0.5` 稳定命中主植物层，"底座+上层"结构可能只铲掉一层。
- **`glove`** 走 `GloveFeature.SelectCharacter(...)` + `PlaceCharacter(...)`，成功后核对角色 `gridPos` 是否变成目标格。
  ⚠️ 原版关卡本身**没有**手套 Feature：装了「手套」Mod 后它会自己 `AddFeature("Glove")` 并补跑 `GameInit/GameStart`，
  所以 `glove` 直接可用；**只有没装那个 Mod** 时才需要 `{"op":"gloveFeature"}` 或 `adventure` 的 `features:"Glove"`。
- **`plant` 的前置条件**（失败时 `note` 会说明是哪一条）：
  战斗运行中 → 槽位有卡 → `alive && !coldDownOpen && !lock && !onlyDraw` → 阳光够（`free` 不需要）→ 格子在界内 → 地形可种（含关卡限格数与红线）。
- **调试捷径**：`console /debuglist` 能看全部调试开关；`/debug sunmax on`、`/debug packetcolddown on`、`/debug packetopenall on`、`/debug packetselect on` 在发布版是**直接生效**的；
  `nolose` / `wavepaused` / `nozombiespawn` 需要宿主主开关 `CommandManager.debug`（发布版为 false，拨了没用）；`plantinvincible` / `braininvincible` 没有消费点。
- 注意 `TowerDefenseManager.Instance` 是常驻单例（永远不为 null），判断"在不在战斗"要看 `CurrentControl` / `isGameRunning`。

---

## 7. 坐标系（最容易错的地方）

| 用途 | 坐标系 | 来源 |
|---|---|---|
| 截图 PNG 像素 | **窗口像素**（本机 1620×900） | `Root.GetTexture().GetImage()` |
| `click` / `clickButton` 自动算的 `center` / `dump buttons.rect` | **窗口像素** | 内部用 `GetScreenTransform()` 换算 |
| `plant` / `shovel` / `glove` 的 `row`/`col` | 格子语义（1 开始） | 宿主 `gridPos` |
| `dump grid` 里的 `viewport` | 视口坐标（本机 1080×600） | `GetMapCellPosCenter()` |
| `dump grid` 里的 `window` | 窗口像素 | 视口 × `GetFinalTransform()` |

结论：**AI 只用"窗口像素"和"格子"两套语义**，与截图完全对齐，不需要自己乘 1.5。
`finalTransform` 会随窗口尺寸/全屏变化一并写进 `state`，需要精确换算时用它。

---

## 8. 后台运行、焦点与暂停

1. **默认会失焦暂停**：0.33 默认 `Backgrounder=false`，切到别的窗口后游戏自己弹暂停框（`GetTree().Paused=true`），此时注入的点击基本无效。
   → 需要后台操作时先发一条 `{"op":"backgrounder","on":true}`（会写进玩家配置，属于可见改动）。
2. 本桥的 `process_frame` 在暂停时**仍然会发**，所以 `status` / `shot` / `console` 在暂停态也能用；但 GUI 点击、战斗内操作要等游戏不暂停。
3. 合成点击**不抢窗口焦点**：事件走 `Input.ParseInputEvent`，不需要 `SetForegroundWindow`，也不会弹任何窗口。
   但如果某段逻辑读的是**真实系统光标**（战斗内"点地种植/选卡"），合成事件不会改落点 ⇒ 请改用 `plant`，或 `click` 加 `warp:true`。
4. 别把 `InputEventScreenTouch` 和鼠标事件混着发：宿主有一次触摸后会抑制鼠标 250ms。

---

## 9. 关卡 JSON（`level` op）

> **要不要转换关卡？不需要。**
> - 想玩**原版关** → 直接 `adventure chapter level`（内部 `GD.Load<TowerDefenseLevelConfig>`，不转换、不写盘）。
> - 想改**卡组/跳过选卡/补 Feature** → 才需要转换；`adventure` 的 `preset` / `features` 会自动完成这次转换
>   （走 `cfg.Export()` 出官方新格式，再 `TowerDefenseLevelNewConfig{data}` 装载），**你不需要自己造 JSON**。
> - `_work/make_level_json.py` 只是额外工具：想把某个 `.tres` 落成文件再改时用。

`level` 走的是「运行时构造 `TowerDefenseLevelNewConfig` + 直接赋 `currentLevelConfig` + 切 `TowerDefense`」。
游戏自己的**沙盒**就是这么干的，所以这条路不需要把 JSON 注册成资源、也不需要写 `res://`。

- 需要**新格式**：顶层 `Process{Name,Data}` + `Feature[{Name,Data}]`（字段名 PascalCase）。
  老的章节 JSON（`Map`/`PacketBank`/`WaveManager` 平铺）是给 `TowerDefenseLevelConfig`+`.tres` 用的，**不能直接喂**。
- 自带示例：[`levels/example-wave.json`](levels/example-wave.json) —— 预设 6 张卡、3 波僵尸、割草机全开。
  ⚠️ 预设卡的 JSON 键是 **`Packet`（大写 P）**，元素形如 `{"PacketName":"PlantIceSpearPea"}`；写小写 `packet` 会被宿主忽略 ⇒ 卡槽 0 张（本轮踩过）。
  该示例已验证能开战（`battleReady=true`、grid 9×5、6 张卡），但卡显示 `alive=false` ⇒ `plant` 还跑不通（见验证记录）。
- 参考素材（只读）：`unpack\Asset\Config\Level\TowerDefense\` 下的 `.json`（数据）与 `.tres`（**Feature 结构真相**，
  `Level1_1.tres` 里的 `featureData` 就是各 Feature 的 Data 长什么样）。
- `mode` 语义：`Sandbox`（默认，不写进度、退出回主界面）｜`LevelChoose`（写冒险进度，结算回选关）｜`LevelTest`。
  **不要**用 `ModLevel`：宿主会强制校验 `XWModLevelSession` 身份，不一致直接抛。
- 关卡里的 Feature/Process 名字必须已注册，否则 `NewLevelInit` 失败并回退（日志里有 `[TowerDefenseControlNew]` 报错）。
  失败时先看 `logs\godot.log`，再看 `state`。

---

## 10. 排查

| 现象 | 原因 / 处理 |
|---|---|
| `inbox` 里的文件一直不动 | Mod 未启用/未重启；`status` 也超时 ⇒ 看 Mod 管理里的启用状态与 `godot.log` 的 `[Mod:agentbridge]`；也可能是「启用调试桥」被关掉 |
| 结果 `ok=false` 且 `note` 说"当前不在战斗运行态" | 还在选卡/开场，或已结算。用 `wait battle:true`，或先 `/debug packetselect on` |
| `scene` 失败"未知场景名" | 只能用 §5 的 8 个键；商店/图鉴是 `dialog Shop` / `dialog Almanac` |
| `dialog` 说"未出现" | 切场景会清空弹窗 ⇒ 先 `wait scene:MainMenu` 再开；商店需要存档解锁 |
| `plant` 失败"card-not-ready/alive=false" | 阳光不够 / 冷却中 / 本关禁用；用 `free:true` 或 `console /debug sunmax on` |
| `click` 没反应 | 游戏在暂停（暂停框）⇒ `backgrounder on` 并关掉暂停框；或坐标用了视口像素（应给窗口像素，见 §7） |
| 截图黑/空 | 窗口最小化时不渲染；先恢复正常窗口 |
| 想确认桥自己干了什么 | 打开 Mod 配置里的「输出诊断日志」，然后看 `godot.log` 的 `[AgentBridge]` 行 |

---

## 10.5 中断与撤回（两者不同！）

| 想干什么 | 用哪个 | 作用对象 |
|---|---|---|
| **中断正在执行的那条** | `python bridge.py cancel`（写 `_cancel` 哨兵） | 当前命令，下一帧中止并回写失败结果 |
| **撤回还在排队的** | `python bridge.py drop`（删 `inbox\*.json`） | 除"正在执行"外的所有排队命令 |
| **只看队列不删** | `python bridge.py queue` | 列出会被撤回哪些 |

```powershell
python mods\AgentBridge\bridge.py queue                    # 看队列（= drop --dry-run --scripts）
python mods\AgentBridge\bridge.py drop                     # 撤回全部排队命令（保留正在跑的那条）
python mods\AgentBridge\bridge.py drop --match assert       # 只撤文件名含 assert 的
python mods\AgentBridge\bridge.py drop --ids 020841-efkm 020841-o3i6
python mods\AgentBridge\bridge.py drop --scripts            # 额外撤 scripts\ 里还没跑的预设脚本
python mods\AgentBridge\bridge.py drop --keep 1             # 保留最靠前的 1 条
```

**怎么知道哪条正在执行**：Mod 每次取到命令都会在桥目录写 `active.json`（`file`/`id`/`since`/`pid`），
执行完就删。`bridge.py drop` 读它来避开正在跑的那条；读不到（游戏没开 / 旧版 Mod）时保守地保护文件名最靠前的一条。
被撤回的命令会补一条 `ok=false, dropped=true, error="命令已被 drop 撤回（未执行）"` 的结果到 `outbox\`，
所以正在等结果的 `bridge.py` 会立刻返回，不用干等超时。

> 运行时也有同名 op `drop`（`{"op":"drop","scripts":true,"dryRun":true}`），可在脚本内部清队列；
> 但它自己也是排队执行的，**撤不掉比它更早排队的命令**——那种情况请在主机侧用 `bridge.py drop`。

## 10.6 用例与回放

```powershell
# 把一段 ops 存成用例（落到桥目录 cases\）
python mods\AgentBridge\bridge.py record smoke '[{"op":"status"},{"op":"shot","name":"smoke"}]'

# 跑一次 / 连跑多次做回归
python mods\AgentBridge\bridge.py replay smoke
python mods\AgentBridge\bridge.py replay smoke --repeat 5
```

`replay` 逐轮打印 `PASS/FAIL`，任一失败退出码为 1 —— 可以直接接在改动后的冒烟检查里。

## 10.7 安卓真机（已验证）

电脑上一条命令就能驱动手机里的桥，**不用手工推文件**：

```powershell
$adb = "C:\Users\apples1949\Desktop\gnirehtet-rust-win64\adb.exe"   # 换成你的 adb
$serial = "192.168.1.124:5555"

python mods\AgentBridge\bridge.py --adb $adb --serial $serial status
python mods\AgentBridge\bridge.py --adb $adb --serial $serial shot phone --pull .\phone.png
python mods\AgentBridge\bridge.py --adb $adb --serial $serial --pretty seq '[{"op":"adventure","chapter":1,"level":1},{"op":"choose","count":5},{"op":"plant","slot":1,"row":2,"col":3},{"op":"assert","battle":true}]'
```

`--adb` 时所有子命令都可用（`status/shot/plant/choose/assert/...`），`--pull` 会把本次结果里最后一个截图拉到本地。

> ⚠️ `--pull` 是**全局参数**，要写在子命令**之前**：
> `bridge.py --adb $adb --serial $s --pull out.png seq '[...]'`（不能写在 `seq` 后面）。

| 平台 | 桥目录 |
|---|---|
| Windows | `%APPDATA%\Godot\app_userdata\植物大战僵尸杂交版\Mods\AgentBridge\` |
| Android | `/data/user/0/xvwugame.PlantsVsZombies/files/Mods/AgentBridge/`（= `/data/data/...`） |

### 实测记录（2026-11-28，ELP-AN00 / Android 16）

- 官方包 `flags=[ DEBUGGABLE ... ]` ⇒ `adb shell run-as xvwugame.PlantsVsZombies` 可直接用（无需 root、无需改包）。
- 装包：base64 送 `files/Mods/AgentBridge.pmod`，md5 与本地一致；再把 `agentbridge` 加进 `enabled_mods.json`（无 BOM）。
- 实机验证通过：`status`（`windowSize 2273×1080`）、`shot`（2273×1080 PNG）、`adventure` 开 1-1、`choose` 选卡、`assert battle:true`、`plant` 种下、`dialog close`、`pause`。
- 截图为**手机原生分辨率**（2273×1080），不是 PC 的 1620×900；`click`/`assert pixel` 的坐标要按手机截图的像素给。

### 手机上的两个坑

1. **二进制必须 base64**：`adb shell ... > file` 会把 PNG 截断（实测 2.2MB 只到 57 字节）。
   桥内部用 `exec-out run-as <pkg> base64 <path>` + 解码，`--pull` 已验证拿到完整 2.2MB 图。
1b. **写命令不能用 `base64 -d > target` 走 stdin**：在 `run-as sh -c` 下 stdin 会丢，
   桥读到 0 字节的 `{"ok":false,"error":"文件为空"}`（实测踩到）。
   稳健写法：先把 b64 写进设备临时文件（`cat > .upload-xxx.b64`），再用**不带 stdin** 的第二条命令
   `base64 -d tmp > target.tmp && mv target.tmp target && rm -f tmp` 落盘。
   修好后连续 3 次 `status` 全 OK，截图一次拉回 1.6MB 完整 PNG。
2. **失焦/结算会暂停**：手机上切后台或战斗结算都会 `GetTree().Paused=true`，
   此时 `battleReady=false`；先 `{"op":"dialog","name":"close"}` + `{"op":"pause","on":false}` 再继续。
   `backgrounder` 只解决"切后台自动暂停"，管不了结算暂停。
3. 手机端 `Mods` 里已有的其它 Mod（如 `mod.mobilecompatpatch`）不影响桥；桥只写自己的 `AgentBridge/` 子目录。

## 10.8 安全闸门

Mod 配置里有两项，用来把调试桥限制在安全范围：

| 配置 | 作用 |
|---|---|
| **只读模式**（`readOnly`） | 只放行查询类 op：`status` / `dump` / `keys` / `node` / `shot` / `wait`；其余（种植、铲子、点按钮、控制台…）一律拒绝并回写原因 |
| **op 白名单**（`allowOps`） | 逗号分隔的 op 名单（如 `status,scene,shot,plant`）；填了以后只有这些能跑，留空=全部 |

两项都在「Mod 管理 → AI 调试桥 → 配置」里改，**立即生效**。给别的 agent 临时开放时建议先开只读。

## 11. 开发者信息

- 源码：`runtime_src\`（`AgentBridgeEntry.cs` 状态机 + `AbOpsScene/AbOpsBattle/AbOpsInput` 三类 op + `AbFs/AbJson/AbCore` 基础设施）
- 编译/打包/装机：

  ```powershell
  python mods\AgentBridge\build_and_install.py            # 只编译
  python mods\AgentBridge\build_and_install.py --install  # 编译 + 打包 + 复制到 Mods + 清 ModsCache
  python pvz-hybrid-mod-skills\tools\pmod-toolchain\verify_pmod.py mods\AgentBridge\dist\AgentBridge.pmod
  ```

- 硬约束（踩过的坑，改代码前先看）：
  1. 手写 csproj ⇒ 无 Godot 源生成器 ⇒ 自定义 `Node` 的 `_Process`/`_Ready` **不会被调用**，逐帧只能挂 `SceneTree.Connect("process_frame", Callable)`。
  2. 入口三回调与每帧逻辑一律 `try/catch` 吞异常（抛出 = 整包回滚）。
  3. Package 内 `Runtime\` 只允许 `ModAssembly.dll`；`mod.json` 必须在 ZIP 根；`resources` 与实际文件逐字一致。
  4. 包内**不能**带 `GodotSharp.dll` / `PlantsVsZombies.dll`。
  5. **`JsonNode` 有父对象**：同一个节点不能同时挂在两个父级（`The node already has a parent.`）⇒ 重排/展开 ops 时新容器用普通 `List<T>`，取值一律 `DeepClone()`。（v0.1.4）
  6. **`GodotObject.Get(不存在的属性)` 不抛异常、返回 null** ⇒ 要区分“属性为空”和“没这个属性”，必须先查 `GetPropertyList()`。（v0.1.4）
  7. **`Variant` 里的值类型不能逐段下钻**（`Vector2`/`Rect2`/`Color`）⇒ 点路径取值前先解包成 CLR 值再反射。（v0.1.4）
- 新增一个 op 的位置：`AgentBridgeEntry.Dispatch` 加分支 → 在对应 `AbOps*` 里写 `AbStatus Xxx(AbCtx, AbStep, ulong)` → 同步 `agent.md`/本 README 的表。
- **带上限的探针必须回 `truncated`**（+ `count`/`limit`/`cap`）：外部只能看回包，静默截断会被读成“不存在”。
