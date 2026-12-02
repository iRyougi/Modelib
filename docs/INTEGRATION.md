# 把你的模型接到 Modelib

Modelib 是《杀戮尖塔2》真实客户端里的一个 mod：它在本机 `127.0.0.1` 开一个 TCP 端口，把每个决策点交给外部程序，再把外部程序的选择在真实界面上执行。本文写给想把自己的模型（强化学习策略、搜索、LLM 智能体等）接进来的作者。协议细节以 `src/Modelib/Protocol/ProtocolV1.cs` 为准，局面字段以 [`spec/visible_state.v1.schema.json`](../spec/visible_state.v1.schema.json) 为准。

## 1. 三条接入路线

| 路线 | 适合谁 | 你要写什么 |
|---|---|---|
| **A. `none` 适配器 + `visible_state`**（推荐起点） | 任何语言的模型，只要能读 JSON | 一个 TCP 客户端（可以直接拷 [`python/modelib_client.py`](../python/modelib_client.py)），从 `state` 和 `candidates` 构造你自己的观测 |
| **B. `alphadefect` 适配器** | 用 AlphaDefect 观测格式 19–29 训练的模型 | 只要解析器和网络；帧里的字节与 AlphaDefect 训练时逐字节相同（格式与验证级别见 `hello` 应答的 `formats_verified_live`） |
| **C. 插件适配器** | 观测必须在游戏进程里直接读游戏对象才能算出来 | 一个实现 `Modelib.Adapters.IObservationAdapter` 的 .NET 程序集 |

路线 A 跑起来只需要两个文件（本文的路径都相对 Modelib 根目录）：

```powershell
pwsh -NoProfile -File scripts/run_live_windows.ps1 start     # macOS：./scripts/run_live_macos.sh start
python examples/random_agent.py --seed MYSEED01 --character SILENT
```

[`examples/random_agent.py`](../examples/random_agent.py) 约 60 行：握手、开局、每帧校验 `state`、在候选里随机选、按描述符提交，直到终局。把里面的 `choose()` 换成你的模型即可。隔离客户端的准备（复制游戏、构建安装 mod、生成起始档）见 [README](../README.md) §1 / §2W。

## 2. 一局的完整时序

```
连接 ──► hello ──► reset ──► 帧 ──► step ──► 帧 ──► … ──► 帧(GameOver)
          │                   ▲                │
          └ 协商结果(JSON)     └── 每个 step 都返回下一帧 ──┘
```

1. **hello**（每个连接必须先发，否则 `reset`、`step`、`unlock_all`、`abort_run` 都会被拒）：

   ```json
   {"op":"hello","protocol":"modelib/1","adapter":{"id":"none"},"capabilities":["visible_state"]}
   ```

   应答给出：协议版本、桥与游戏版本、是否比赛模式、所选适配器的 id/版本/sha256/指纹、实际授予的能力（`granted`）、全部可用适配器、插件加载问题。**先检查 `granted` 里有没有你要的能力。**

2. **reset**：只带对局参数。

   ```json
   {"op":"reset","seq":1,"mode":"run","game_mode":"standard","seed":"MYSEED01","character":"SILENT","ascension":10,
    "auto_gold":true,"auto_relics":false,"loop_cut":true,"stall_turns":0,"wait_timeout_ms":60000}
   ```

   `character` 取 `DEFECT`、`REGENT`、`SILENT`、`FOOL`、`IRONCLAD`、`NECROBINDER`。观测参数（`obs_format`、`labels`、`route_summary`）属于适配器，写在 hello 的 `adapter` 里，写进 reset 会被拒。

3. **step**：按下标或按描述符提交一个候选。

   ```json
   {"op":"step","seq":2,"descriptor":{"kind":"PlayCard","a":{"t":"card","id":"NEUTRALIZE","upgrade":0,"pile":"Hand","pos":0},"b":{"t":"creature","id":"NIBBIT","pos":1},"key":null,"f":[0,0,0],"dup":0},"wait_timeout_ms":60000}
   ```

   推荐按描述符提交：把帧头里的某个候选原样传回。描述符在同一帧里唯一（`dup` 字段区分完全相同的候选），对不上任何候选就会被拒，不会悄悄选错。

4. 帧的 `decision.kind` 为 `GameOver` 时一局结束；`Stuck` 表示桥判定界面卡住，按失败处理。

**接管与交还**（hello 声明能力 `attach`）：
- `{"op":"attach","seq":3}`：接管当前正在进行的对局，从它当前的决策点开始，返回当前帧，之后照常 `step`。对局怎么开始的都可以：玩家在游戏界面里开的、`reset` 开的、读档继续的。可以带 `auto_gold`、`auto_relics`。对局已经走过第一个地图节点时，帧头的 `attached_mid_run` 为 `true`：`alphadefect` 适配器里需要整局累计的几项特征（例如本局赢了几场战斗）缺历史；`visible_state` 只读当前局面，不受影响。
- `{"op":"release"}`：模型停手，控制交还玩家，对局保持原样。之后任何连接都可以再 `attach`。

**只托管部分决策**：`reset` 和 `attach` 可以带 `"kinds": ["Combat"]` 这样的数组（可选 `Combat`、`CardSelect`、`CardReward`、`Bundle`、`Rewards`、`Event`、`RestSite`、`Shop`、`Treasure`、`Minigame`、`Map`），模型只处理这些类型的决策，其余由玩家在界面上操作。
- 下一个决策不在范围内时，桥等玩家操作，模型的 `step` 请求一直阻塞到下一个范围内的决策出现，所以要给足 `wait_timeout_ms` 和客户端超时。
- `GameOver`、`Stuck` 和选牌（`CardSelect`）始终交给模型：桥接管期间，游戏的选牌弹窗由桥代答，玩家没法自己选。
- 玩家操作期间，桥仍按 `auto_gold`、`auto_relics` 自动拿奖励，已完成的界面也会自动继续；不想要就在请求里关掉这两个开关。

**给建议、不执行**（hello 声明能力 `advise`）：别的 mod 通过 `ModelibApi.RequestAdvice` 问模型"这里你会怎么选"，游戏里什么都不做。模型这一侧：
- `{"op":"advice_wait","wait_timeout_ms":30000}`：等下一个建议请求。有请求时回一帧，格式和普通帧一样，帧头多了 `advice: true` 和 `request_id`；超时回 `{"timeout": true}`，接着再等就行。
- `{"op":"advice","request_id":"a1","choice":描述符,"scores":[…],"note":"…","values":{"fight_win":0.58},"candidate_values":[…],"meta":{…}}`：回答。`choice` 必须是这一帧里的某个候选，`scores` 的长度必须等于候选数，`note` 是一段文本，`values` 是模型对当前局面的估计（名字 → 有限数字，最多 16 项，名字 1–32 个字符），`candidate_values` 为与候选等长的可选逐候选指标数组，`meta` 为透传给请求方 mod 的任意 JSON 对象（上限 64 KiB）；六项至少给一项，不合格会回错误。`values` 里保留两个名字：`run_win`（赢下整局的概率）和 `fight_win`（赢下当前这场战斗的概率），都必须在 0–1 之间；其他名字由模型自己定义，例如原始价值头输出 `value`。AlphaDefect 格式的模型包给 `value`（整局价值头原值，单位是训练奖励、含塑形，不是概率）和战斗中的 `fight_win`（战斗价值头换算的近似概率），不给 `run_win`。
- 只在模型没控制对局时提供建议（玩家控制，或者只托管部分决策时轮到玩家）。模型控制部分决策期间，建议连接必须用和控制连接相同的适配器。
- 支持的决策：`Combat`、`CardSelect`（原生选牌弹窗与手牌选牌态）、`Map`、`CardReward`、`Rewards`、`Event`、`RestSite`、`Shop`（含假商人）、`Treasure`（宝箱打开之后）。其他决策（捆包、Crystal Sphere）回 `unsupported`。
- 同一时刻只能有一个建议连接，它可以和控制连接属于同一个模型进程。最小示例见 [`examples/advisor_agent.py`](../examples/advisor_agent.py)。

**`seq` 与重发**：每个写操作（`reset`、`step`）带一个新的 `seq`。超时后可以用同一个 `seq` 把同一个请求逐字节原样重发，得到的是第一次的结果（失败的也一样），不会执行两次。同一时刻只允许一个连接持有写权限。

## 3. 两种运行模式

| | 隔离模式 | 正式客户端模式 |
|---|---|---|
| 怎么进入 | 用 `scripts/run_live_*` 启动隔离副本（启动脚本设置 `MODELIB_EXPECTED_HOME`） | 从 Steam 正常启动游戏（例如从创意工坊订阅了 Modelib） |
| 存档 | 每局开局前恢复全解锁的固定起始档 | 玩家自己的存档；Modelib 自己不写任何东西 |
| 开局限制 | 任意角色和进阶 | 进阶不能超过这份存档里该角色已解锁的等级 |
| `unlock_all`、`test_speed` | 可用 | 拒绝 |
| 驱动断线 | 放弃这局、回主菜单 | 只交还控制，对局保留，可以再 `attach` |

hello 和 `status` 应答的 `mode` 字段报告当前模式。正式客户端模式里游戏自己的存盘（对局记录、进度）照常发生，和玩家自己打一局一样。

**端口**（0.7.1 起）：正式客户端模式默认不占固定端口，每次启动游戏由系统分配一个空闲端口，所以不会和别的 mod 或程序撞车。实际端口写在 `%APPDATA%\Modelibridge.json`（macOS/Linux 在 `~/.config/Modelib/`）：`{"port": 52731, "pid": 1234, "bridge": "0.7.1", "mode": "client"}`；模型包由 Modelib 启动，端口直接从环境变量 `MODELIB_PORT` 拿到。自己写的外部程序每次连接前读这个文件（`modelib_client.py` 的 `find_port()` 已经这么做：先看 `MODELIB_PORT`，再看 `bridge.json`，都没有就用旧默认 8765）。想固定端口就设 `MODELIB_PORT` 或配置文件的 `port`，被占用时自动退回系统分配的端口并在游戏日志里警告。隔离模式只用启动器给的端口，被占用就报错，不会改用别的端口。

端口和 catalog 目录除了环境变量，也可以写在可选配置文件 `%APPDATA%\Modelib\config.json`（macOS/Linux 在 .NET 的 ApplicationData 目录下）：`{"port": 8765, "catalog_dir": "…/game-v0.114.0/engine/catalog"}`。环境变量优先。

## 4. 应答与帧

应答是 4 字节小端长度加载荷；载荷首字节是类型：`0` JSON，`1` 决策帧，`2` 错误（UTF-8 文本）。决策帧 = 类型字节、4 字节小端头长度、JSON 帧头、适配器字节（`none` 适配器为空）。

帧头：

| 字段 | 内容 |
|---|---|
| `protocol`、`adapter`、`step` | 协议名、适配器指纹、本局已走的步数 |
| `decision` | `kind`（`Combat`、`Map`、`CardReward`、`CardSelect`、`Rewards`、`Shop`、`Event`、`RestSite`、`Treasure`、`Bundle`、`Minigame`、`GameOver`、`Stuck`）、`kind_id`、`selected`（选牌已选张数）、`context` |
| `candidates` | 候选描述符 v1：`{"kind", "a", "b", "key", "f":[f0,f1,f2], "dup"}`；`a`、`b` 是带类型的引用：`card`（id、upgrade、pile、pos）、`creature`（id、pos：在 `state.combat.creatures` 里的下标）、`potion`（id、slot）、`relic`、`reward`、`event_option`（key）、`rest_option`、`shop_entry`、`map_node`（col、row、type） |
| `state` | 声明了 `visible_state` 才有，见下节 |

## 5. `visible_state/1`

玩家此刻在界面上能看到的全部信息，只含 id、数值和位置，**不含任何显示文本**。顶层字段：

- `run`：角色、进阶、幕与层、房间类型、当前遭遇 `encounter_id`、当前事件 `event_id`、金币、生命、牌组（每张牌含 `type` 与 `rarity`）、遗物（含界面显示的计数）、药水栏、本幕 Boss（地图上画着的）。
- `map`：整张当前幕地图（节点类型与连线、任务标记）、当前位置、已走过的节点、现在可前往的节点。
- `combat`（战斗外为 `null`）：回合、能量、星、全部生物（我方与敌方、生命、格挡、能力、**界面显示的**意图与攻击数值）、充能球、手牌（费用、种类 `type`、稀有度 `rarity`、能否打出、目标类型、卡面上显示的伤害/格挡/段数、动态数值字典 `vars`、与 `combat.creatures` 下标对齐的逐目标预计伤害 `target_damage`）、抽牌堆（**只给按 id 排序的内容，不给顺序**）、弃牌堆、消耗堆、打出区。
- `screen`：界面上不是候选的物品（`shown`）、商店里买不起的商品与差价（`unaffordable`）、选牌提示（最少/最多张数、能否取消、已选）、休息处回血预览 `rest_site`（`heal_amount`：本次休息实际能回的血量，已按缺失血量截断；`nominal_heal`：按回血规则算出的名义回血量，未截断）、事件页状态 `event`、Crystal Sphere 已揭开的格子。

**一律不给**：随机数状态、预先生成的遭遇或事件顺序、问号节点进入前的实际房间、商店进入前的商品、抽牌顺序、意图之外的怪物下一招、问号房几率。Crystal Sphere 的物品种类只在它的全部格子都揭开后才给。

**id 到名称**：协议里不带文本。需要名称或描述（例如给 LLM）时，从你自己的游戏副本里取本地化表做映射；游戏文本不得随你的代码或模型再分发。

**版本规则**：`schema` 固定为 `visible_state/1`。版本 1 之内只加字段、不改字段含义；改字段就升到 `/2`。你的客户端必须忽略不认识的键。`python/modelib_client.py` 的 `validate_visible_state()` 用 schema 文件校验一帧（只用标准库）。

## 6. 信息边界与比赛模式

- 协议里没有任何读隐藏信息的能力：`privileged`、`oracle`、`future_content`、`snapshots`、`reseed`、`branch` 等在 hello 里一律拒绝，`reset` 里写这些字段也会被拒。
- **比赛模式**（客户端以 `MODELIB_COMPETITION=1` 启动）：拒绝一切测试加速；只加载 sha256 列在 `MODELIB_ADAPTER_SHA256` 里的插件；hello 应答回报已加载插件的 sha256，供赛后复核。
- 插件运行在游戏进程里，技术上能读到随机数状态，桥挡不住。插件只能使用玩家看得到的信息，这一点靠白名单和代码审查保证。

## 7. 写一个插件适配器（路线 C）

```csharp
public sealed class MyAdapter : IObservationAdapter
{
    public string Id => "me.my-format";        // hello 里用这个 id
    public string Version => "1";
    public IReadOnlyDictionary<string, object?> Describe() => new Dictionary<string, object?> { ["formats"] = new[] { 1 } };
    public IObservationEncoder Open(JsonElement adapterParams) => new MyEncoder(adapterParams);
}
```

`IObservationEncoder.Encode(RunSession, Decision)` 在主线程、编码写保护之内调用，只读游戏对象，返回你的字节。适配器参数只接受你自己列出的名字（`ProtocolV1.RejectUnknownAdapterParams`）。完整示例见 [`examples/Modelib.Adapters.Example`](../examples/Modelib.Adapters.Example)。

分发和加载有两种方式，共享同一套 SHA-256 比赛白名单（`MODELIB_ADAPTER_SHA256`）与故障上报（`status`/`hello` 的 `adapter_problems`）：

1. **本地插件目录**：把编译好的 `.dll` 放进 `mods/Modelib/adapters/`（在 `hello`/`status` 里 `source` 记为 `plugin:<文件名>`）。
2. **独立 Mod / 创意工坊分发（推荐）**：把插件打成依赖 `Modelib` 的独立 Mod，在 Mod 清单里声明 `"modelib_adapter"`（`has_dll` 与 `has_pck` 均可为 `false`，路径必须位于 Mod 目录内且为 `.dll`；支持 `"assembly"` 单路径或 `"assemblies"` 数组；`source` 记为 `mod:<modId>/<相对路径>`）：

   ```json
   {
     "id": "Modelib.Adapter.MyFormat",
     "name": "Modelib adapter: MyFormat",
     "version": "1.0.0",
     "has_pck": false,
     "has_dll": false,
     "dependencies": [{"id": "Modelib", "min_version": "0.10.0"}],
     "affects_gameplay": false,
     "modelib_adapter": {"assembly": "adapter/MyAdapter.dll"}
   }
   ```

   安全边界：`"modelib_adapter"` 仅从已启用的游戏 Mod 清单加载，用户目录 `%APPDATA%\Modelib\models\` 与拖拽导入的 `.modelpack` / `.zip` 严禁包含或加载任何观测适配器程序集。比赛模式下 `MODELIB_ADAPTER_SHA256` 仅校验 Modelib 加载的适配器程序集；若插件 Mod 同时声明 `"has_dll": true`，其主 DLL 由游戏本体直接加载，不受该白名单管辖，因此纯观测适配器 Mod 建议保持 `"has_dll": false`。

## 8. 在 Modelib 上写别的 mod（C# 接口）

Modelib 只做接口：协议、观测适配器、接管与交还。状态显示、控制面板、设置界面这些功能交给社区写成独立的 mod。这类 mod 用 `ModelibApi`：

- 在自己的清单里声明依赖：`"dependencies": [{"id": "Modelib", "min_version": "0.9.1"}]`，游戏会先加载 Modelib；项目里引用 `Modelib.dll`，不要复制它。
- 可读：`ModelibApi.Version`（C# 接口版本，当前为 `0.4.0`，语义化版本；**现在是 0.x 预览版**，1.0 之前次版本之间仍可能改动，1.0 起同一主版本内只增不改）、`Protocol`、`Mode`、`Port`、`CatalogLoaded`、`Control`（`Waiting` / `Player` / `Model`）、`CurrentDecisionJson`（模型手上还没回答的那一帧的帧头 JSON：决策、候选描述符，模型声明了 visible_state 时还有局面；没有时为 null）、`WaitingForPlayer`（模型正在等玩家处理范围外的决策）。
- 事件：`ControlChanged`（控制方变化）、`DecisionReady`（一帧交给模型时，参数为帧头 JSON）、`DecisionTaken`（模型的选择执行之后，参数为所选候选的描述符 JSON）。都在主线程触发；订阅者抛出的异常会被记进日志，不影响模型的帧。
- 方法：`Release()`，立刻把控制交还玩家，对局保持原样。
- 接管与模型偏好：`RequestPlay()`、`RequestPlay(ModelibPlayOptions)`（可指定 `ModelId`、半托管 `Kinds`、`AutoGold`、`AutoRelics`）、`CancelPlay()`、`PlayRequested`、`SetPreferredModel(role, modelId)`、`GetPreferredModel(role)`（按角色位 `play` / `advise` 读写偏好；偏好只存在内存里，需要跨重启保留时由调用方自己存，例如 Autoplay 写在它的设置文件里，见第 9 节）。
- 玩家局面快照：`SnapshotPlayerDecisionJson(includeVisibleState = true)`，在玩家控制期间于主线程只读返回与帧头同构的 JSON（`decision`、`candidates`、`state`）。
- 建议：`AdvisorConnected`（是否有模型以 `advise` 能力连着）；`RequestAdvice(onAnswer, timeoutMs = 10000[, modelId])`，回调在主线程收到 JSON：`{"request_id","decision","candidates","choice","choice_index","scores","note","values","candidate_values","meta"}`（自带当次请求的 `decision` 与 `candidates`，方便把 `scores`/`candidate_values` 精确对齐到候选；默认与指定 `modelId` 都会按当前对局角色匹配顾问包的 `characters`，且切换 `advise` 模型采取角色隔离，不会停掉正在 `play` 的模型），出错时为 `{"request_id","error"}`；事件 `PlayerDecisionChanged`，玩家控制时，面前的决策换了就触发，参数为决策类型，没有决策时为空串，只在有订阅者时才检查。
- 诊断与热加载：`Models`（`ModelibModelInfo` 含 `Runtime`、`Weights`、`MetaJson`、`Source`、`MissingRuntimeWorkshopId`，并保留旧版 8 参数构造与 `Deconstruct` 兼容）、`Runtimes`、`ModelProblems`、`AdapterProblems`、`BridgeFault`、`ReloadModels()`、`ImportModelPack(archivePath)`、`ImportModelPackAsync(archivePath, onComplete)`、`ModelsChanged` 事件。
- 都在 Godot 主线程上调用。

Modelib 本身不带任何界面元素。

## 9. 模型包与共享运行环境（Runtime）：让玩家装上就能用

Modelib 协议 `modelib/1` 在同一主版本内保持向后兼容（只增不改），因此升级 Modelib 本体不会破坏已发布的模型包。模型包与共享运行环境的信任边界如下：
1. **游戏 Mod 目录 / 创意工坊**（`mods/`）：可安装传统的自包含模型包（声明 `"command"`）、共享推理运行环境（声明 `"modelib_runtime"`）或纯权重模型包（声明 `"runtime"` + `"weights"`）。
2. **用户纯权重目录与窗口拖拽导入**（`%APPDATA%\Modelib\models\<id>\`，macOS/Linux 在 `~/.config/Modelib/`）：**仅接受纯数据权重包**（只含 `model.json` + `.pt`/`.onnx`/`.safetensors` 等数据文件，严禁包含 `.exe`/`.dll`/脚本或 `"command"` / `"entry"` 配置）。拖拽导入时校验一次，每次加载用户目录时还会按同一份扩展名白名单再查一遍：手动拷进来的文件夹里只要有一个不允许的文件（例如 `agent.py`），整个包就会被跳过，并在问题列表里写明原因。模型 id 同时用作文件夹名，只能用英文字母、数字、点、下划线、连字符，以字母或数字开头，不能以点结尾。安装 `Modelib.Autoplay` 后，玩家把 `.modelpack` / `.zip` 拖进游戏窗口即可在后台异步校验解压并热生效，无需重启游戏，并优先覆盖同 `id` 的创意工坊旧版。

**共享 Runtime + 模型包发布流程（推荐，免手打 PyInstaller）**：
- **通用轻量运行环境 `Modelib.Runtime.Onnx`**（工坊 ID `3848566167`）：内置 **完整 Python 3.12 标准库**（共 195 个标准库模块，如 `heapq`、`dataclasses`、`bisect`、`statistics`、`csv`、`sqlite3`、`gzip`、`decimal`、`fractions` 等均可直接 `import`）+ `numpy` + `onnxruntime` + `modelib_client`。
  - 你的模型目录只需放 `model.json`、`agent.py` 与可选的权重文件（`model.json` 必须用 `"entry": "agent.py"` 显式声明入口，运行环境不会隐式执行目录里的 `agent.py`；因此这条路线只能经游戏 Mod / 创意工坊发布，不能放进用户纯权重目录）（如 `policy.onnx` / `.npz` / `.json`）。当 `weights` 为 `.onnx` 时，运行环境会自动创建单线程 CPU `onnxruntime.InferenceSession` 并传入你的回调：
    ```python
    def init(weights, session, model_dir):  # 可选：启动时调用一次
        ...

    def choose(frame, session=None) -> int: # Play 角色：返回候选下标 0..len(frame.candidates)-1
        ...

    def advise(frame, session=None):        # Advise 角色（可选）：返回 (idx, scores, note) 或完整字典
        ...
    ```
- **跨平台 `commands` 规范**：共享 Runtime 与独立模型包支持按平台声明 `"commands": {"windows": ["runner/windows/…"], "macos": ["runner/macos/…"]}`（单平台旧写法 `"command"` 仍兼容；`build_onnx_runtime.py --merge` 可将 Windows 与 macOS 构建合并到同一工坊物品中，非 Windows 平台启动前自动补齐可执行权限）。
- **一键打包、离线自检与上传**（`python/modelib_pack.py` 仅依赖标准库，未装 `numpy`/`onnxruntime` 的机器也能完成清单校验与打包）：
  ```bash
  python python/modelib_pack.py init ./my-agent --id my-agent --name "My Agent" --character SILENT
  python python/modelib_pack.py validate ./my-agent
  python python/modelib_pack.py build ./my-agent --out ./dist
  python python/modelib_pack.py upload ./dist/my-agent-0.1.0 --user <steam用户名> --steamcmd <steamcmd路径>
  ```
- **为什么模型包 `dependencies` 只写 `Modelib`**：游戏的 `ModManager` 会跳过缺少 `dependencies` 的 mod；模型包只在 `dependencies` 写 `Modelib`、用 `runtime_workshop_id` 关联运行环境，并在 Steam 创意工坊页面设置「必需物品（Required Items）」。这样即便玩家漏订了 Runtime，游戏仍会加载模型包并在 `Modelib.Autoplay` 的 `F9` 面板显示一键前往工坊订阅按钮。
- **AlphaDefect 纯权重包**：使用 `runtime: "alphadefect-torch"`（工坊 ID `3848566270`）+ `weights: "model.pt"`。

**装上并启用只表示"有这个模型可用"，它不会自己开始打**：
- **给建议**：有 mod 调用 `RequestAdvice` 时自动启动。
- **接管对局**：只在被要求时才接管，例如玩家在 `Modelib.Autoplay` 里按 F8。

模型包文件夹里有：

- 游戏的 mod 清单（如 `MyModel.json`）：`has_dll` 和 `has_pck` 都写 `false`，依赖里写 `{"id": "Modelib", "min_version": "0.6.0"}`，再加一个 `modelib_model` 字段（游戏不认识这个字段，会直接忽略）：

  ```json
  "modelib_model": {"id": "my-silent-model", "name": "My Silent model", "version": "1.0.0",
                    "roles": ["play", "advise"], "command": ["runner/runner.exe"], "characters": ["SILENT"],
                    "catalog": "runner/engine/catalog", "description": "…"}
  ```

  - `roles`：这个模型能做什么，`play`（接管并打）、`advise`（给建议），可以都写。同一个进程同时服务它写的所有用途。旧的 `"role": "play"` 写法仍然认。
  - `command`：第一项是模型包目录里的程序（目录里找不到时按 PATH 查找），参数里可以用 `{port}`、`{host}`。
  - `characters`：可选，写了就只用于这些角色。
  - `catalog`：可选，包内一个 AlphaDefect catalog 目录。Modelib 0.7.0 起自带 catalog，一般用不到；只在 Modelib 找不到 catalog 时作为后备。
  - 不要另外放一个描述用的 `.json` 文件：游戏会把 mod 文件夹里的每个 `.json` 都当成 mod 清单来读。
- 运行程序和权重。最好打包成不依赖本机环境的程序（例如 Python 模型用 PyInstaller 打包），这样玩家不用装 Python。启动时游戏日志会出现一条"没有加载 DLL 或 PCK"的警告，属于正常现象。

**什么时候启动、谁来决定打**：同一时刻最多运行一个 `play` 模型和一个 `advise` 模型（一个包可以同时占两个）。

- **给建议**：有 mod 调用 `ModelibApi.RequestAdvice` 而没有建议模型连着时，Modelib 启动第一个启用的、能 `advise` 的模型包，请求等它连上后再处理（启动期间额外等待最多 60 秒）。
- **接管对局**：`ModelibApi.RequestPlay()` 请求让模型打当前这一局，没有对局时就等下一局。Modelib 会启动能打这个角色的模型包，运行程序看到请求后接管。`CancelPlay()` 撤回请求，并立刻把控制交还玩家，对局保持原样。官方的 **`Modelib.Autoplay`**（本仓库 [`autoplay/`](../autoplay)）就是做这件事的小 mod：按 F8 让模型打，再按一次收回来，右上角一行文字说明当前状态。
- **配置文件**（给高级用户，可选）：`%APPDATA%\Modelib\config.json` 的 `"model"` 写一个 id，或者写按角色对应的表，如 `{"SILENT": "my-silent-model"}`。写了就表示"每一局都让模型打"，也就是对每一局自动发出 `RequestPlay`。`"advise_model"` 指定用哪个模型给建议。
- 别的 mod 还能用 `ModelibApi.Models` 列出模型包，用 `StartModel(id)`、`StopModel(id)`、`RunningModel(role)` 直接控制，`ModelExited` 事件通知程序退出（不会自动重启）。

**运行程序怎么写**：它就是一个普通客户端，Modelib 通过环境变量 `MODELIB_PORT`、`MODELIB_HOST`、`MODELIB_MODEL_ID`、`MODELIB_MODEL_ROLES`（如 `play,advise`）告诉它往哪里连、要做什么。最简单的写法是调用 `python/modelib_client.py` 的 `run_model(choose=…, advise=…)`，它按 `MODELIB_MODEL_ROLES` 同时运行：

- `run_play_loop(choose)`：只在 `status` 显示 `play_requested` 时接管，用 `choose(frame) -> 候选下标` 打到终局或玩家收回控制，然后交还。每个请求只接管一次（`play_request_id`）。
- `run_advise_loop(advise)`：回答建议请求，`advise(frame) -> (候选下标或 None, 各候选分数或 None, 说明或 None)`。

模板见 [`examples/model-package-random`](../examples/model-package-random)：`python build.py` 生成 `dist/Modelib.Model.Random/`，拷进 `mods/` 即可。

**日志与安全**：
- 运行程序的输出写到 `%APPDATA%\Modelib\logs\<id>.log`；游戏退出时它会一并结束（Windows 上用 Job Object）。
- 模型包运行的是本地程序，信任级别和安装一个 mod 相同，只装你信任的模型包。比赛模式下只启动 sha256 列在 `MODELIB_MODEL_SHA256` 里的运行程序。
- `status` 应答里的 `models`、`model_problems`、`play_requested`、`play_request_id` 分别给出发现的模型包、加载问题和接管请求的状态。

## 10. 常见错误

| 错误 | 原因 |
|---|---|
| `请先发送 hello（协议 modelib/1）再执行 …` | 连接上第一条写请求前没发 `hello` |
| `… 需要在 hello 的 capabilities 里声明` | 用 `unlock_all`、`abort_run`、`attach`、`release` 前没在 hello 里声明 |
| `正式客户端模式不提供 …` | 在玩家自己的游戏里请求了 `unlock_all` 或 `test_speed` |
| `这份存档的 … 只解锁到进阶 …` | 正式客户端模式下请求的进阶超过存档已解锁的等级 |
| `没有进行中的对局可接管` | `attach` 时不在对局里 |
| `auto_relics 需要 AlphaDefect 的 catalog` | catalog 被删掉或 `MODELIB_AD_CATALOG_DIR` 指向了不存在的目录时请求了 `auto_relics: true` |
| `已有建议连接 #…` | 已经有一个以 `advise` 能力连着的连接 |
| `未知或已结束的 request_id` | 回答的请求已经超时，或者 `request_id` 写错了 |
| `未知能力: …` / `不支持: …` | 拼错能力名，或请求了被禁的能力 |
| `reset 字段 "obs_format" 在 modelib/1 里移到了 hello 的 adapter 参数中` | 观测参数写进了 `reset` |
| `描述符不匹配当前决策的任何候选` | 传回的描述符被改过；要原样传回帧头里的那个 |
| `序号 seq=… 已被用于不同的请求` | 同一个 `seq` 发了不同内容；换新的 `seq` |
| `拒绝并发写操作：已有活动控制连接 #… 持有写权限` | 另一个驱动还连着；同一时刻只允许一个写者 |
| `no_fix113` 与客户端实际取值不一致 | `alphadefect` 适配器的这个开关按进程生效，换取值要重启客户端 |
