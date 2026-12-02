# Modelib

**Modelib** is a mod for *Slay the Spire 2* that connects AI models to the real game client. It runs inside the game, serves each decision over a loopback TCP port with a versioned protocol (`modelib/1`), and carries out the model's choice through the real UI. Observations are pluggable: a JSON snapshot of what the player can see (`visible_state/1`), the AlphaDefect observation formats 19–29, or your own adapter plugin.

Modelib 是《杀戮尖塔2》（Slay the Spire 2）的一个 mod，用来把各家 AI 模型接到真实游戏客户端。它运行在游戏进程里，按版本化协议 `modelib/1` 把每个决策点通过本机 TCP 端口交给外部程序，再在真实界面上执行外部程序的选择。观测可插拔：玩家可见局面的 JSON 快照（`visible_state/1`）、AlphaDefect 观测格式 19–29，或者你自己写的适配器插件。

> 本项目与 Mega Crit 无关，不包含任何游戏文件、反编译源码或游戏文本。使用前需要自有正版游戏副本。

**Steam 创意工坊**：
- **Modelib（接口底座）**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848138220
- **Modelib Autoplay（F8 接管 / F9 选模型面板）**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848197697
- **Modelib Runtime: ONNX & Python（通用轻量运行环境）**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848566167
- **Modelib Runtime: AlphaDefect PyTorch（AlphaDefect 权重运行环境）**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848566270
- **示例模型包 — Renaissance Silent（进阶 10 静默猎手 AI）**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848605289

## 按角色快速导览

| 你是谁 | 看哪里 | 核心体验 |
|---|---|---|
| **普通玩家** | 下方「玩家三步上手」 | 创意工坊订阅模型（自动提示连带订阅前置）→ 进游戏按 **F8** 托管/收回、按 **F9** 选模型与切换「整局 / 仅战斗」 |
| **模型开发者** | [`docs/INTEGRATION.md`](docs/INTEGRATION.md) §1、§5、§9 | 非 AlphaDefect 作者用 `python/modelib_pack.py` 打出几 MB 的 `.onnx + agent.py` 工坊包（免打 PyInstaller）；AlphaDefect 作者直接发纯 `.pt` 权重包 |
| **下游 Mod 开发者** | [`docs/INTEGRATION.md`](docs/INTEGRATION.md) §8 | 通过 `ModelibApi 0.4.0` 读取玩家局面快照、请求候选级建议（自动回传 `decision`/`candidates`/`candidate_values`/`meta`，且切换顾问不会打断正在 `play` 的模型）或控制托管 |

## 玩家三步上手（无需装 Python、无需编译）

1. **订阅模型与前置**：在 Steam 创意工坊订阅你想用的 AI 模型包，按 Steam 弹窗提示把「必需物品」（`Modelib`、`Modelib Autoplay` 及对应 `Modelib Runtime`）一并订阅（若用 QQ 群离线包，解压到游戏目录 `mods/` 下即可）。
2. **启用 Mod**：启动《杀戮尖塔2》，在游戏 Mod 菜单勾选启用上述 Mod。
3. **快捷键操作**：
   - **F8**：让当前选中的 AI 模型接管对局；再按一次 **F8** 立刻拿回控制权，对局原样继续。
   - **F9**：打开悬浮控制面板——在多个已安装模型之间点选切换 `Play`（代打）与 `Advise`（建议）模型、一键切换 **「整局托管 / 仅托管战斗」**、热刷新模型列表；若漏装了对应的共享 Runtime，面板会直接提供按钮一键唤起 Steam 创意工坊订阅页。
   - **拖拽导入纯权重包（可选）**：本地调试时，可直接把纯数据 `.modelpack` / `.zip` 拖进游戏窗口异步热导入（自动存入 `%APPDATA%\Modelib\models\`，同 `id` 优先覆盖旧版，严禁且拒绝任何可执行文件或脚本）。

## 现状

- 游戏版本：v0.114.0（public-beta）。桥版本 0.11.0，协议 `modelib/1`，候选描述符 v1，可见局面 `visible_state/1`，C# 接口 `ModelibApi` 0.4.0（预览）。
- 平台：Windows 10/11 x64、macOS（Apple Silicon 与 Intel）。
- 角色：六个角色都能开局（`DEFECT`、`REGENT`、`SILENT`、`FOOL`、`IRONCLAD`、`NECROBINDER`），只支持单人标准模式整局。
- 验证：AlphaDefect 格式 19–29 在真实客户端里与 AlphaDefect 的 headless 参照引擎逐帧对拍过，帧逐字节一致（19、20、23、27、28 用公开权重跑整局，其余格式用随机动作跑）。

## 快速开始

Modelib 有两种运行模式（详见 [`docs/INTEGRATION.md`](docs/INTEGRATION.md) §3）：

- **正式客户端模式**：装进你自己的游戏（例如从创意工坊订阅，或者把 `Modelib.dll` 和 `Modelib.json` 放进游戏目录的 `mods/Modelib/`），从 Steam 正常启动。Modelib 自己不写你的存档和设置；模型可以 `reset` 开新局，也可以 `attach` 接管你已经开始的对局，`release` 交还控制。
- **隔离模式**：启动脚本把游戏复制到 `~/.local/share/sls2/live/`（Windows 为 `%USERPROFILE%\.local\share\sls2\live\`），存档也重定向到那里，每局从全解锁的固定起始档开始，适合批量测试与对拍；可以用 `unlock_all` 和测试加速。

前置条件：自有正版游戏 v0.114.0、.NET 9.0 SDK、Python 3.10+；隔离模式在 Windows 上另需 PowerShell 7.2+（`pwsh`）。

AlphaDefect 适配器和 `auto_relics`（自动拿无负面遗物）要用的 catalog（词表、别名表、无负面遗物表）已随 Modelib 附带，经 AlphaDefect 作者许可分发，不用另外准备。

### 正式客户端模式

从创意工坊订阅 Modelib 即可；自己编译时：

```powershell
dotnet build src/Modelib/Modelib.csproj -c Release -p:Sts2GameAssemblies="<游戏目录>/data_sts2_windows_x86_64"
# 把 src/Modelib/bin/Release/net9.0/ 里的 Modelib.dll 和 Modelib.json 复制到 <游戏目录>/mods/Modelib/，从 Steam 启动游戏
python examples/random_agent.py --character SILENT --ascension 0        # 开新局；--attach 改为接管你已经开始的对局
```

### 隔离模式（Windows）

隔离模式，在仓库根目录、`pwsh` 里执行：

```powershell
$Sts2 = 'C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2'   # 改成你的安装目录
$Root = "$env:USERPROFILE\.local\share\sls2"
robocopy $Sts2 "$Root\live\v0.114.0\SlayTheSpire2" /E /XD mods          # 隔离副本（不带已装的 mods）
robocopy "$Sts2\data_sts2_windows_x86_64" "$Root\game\v0.114.0" /E      # 编译用的游戏程序集

dotnet build src/Modelib/Modelib.csproj -c Release
pwsh -NoProfile -File scripts/run_live_windows.ps1 install              # 装进隔离副本并启用
pwsh -NoProfile -File scripts/run_live_windows.ps1 init-start-profile   # 一次性生成全解锁的固定起始档
pwsh -NoProfile -File scripts/run_live_windows.ps1 start                # 启动隔离客户端

python examples/random_agent.py --seed MYSEED01 --character SILENT
pwsh -NoProfile -File scripts/run_live_windows.ps1 stop
```

### 隔离模式（macOS）

隔离模式：

```bash
mkdir -p ~/.local/share/sls2/live/v0.114.0 ~/.local/share/sls2/game/v0.114.0
ditto "$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app" \
  ~/.local/share/sls2/live/v0.114.0/SlayTheSpire2.app
# Apple Silicon 用 data_sts2_macos_arm64；Intel 改为 data_sts2_macos_x86_64
cp -R ~/.local/share/sls2/live/v0.114.0/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64/* \
  ~/.local/share/sls2/game/v0.114.0/

dotnet build src/Modelib/Modelib.csproj -c Release
./scripts/run_live_macos.sh install
./scripts/run_live_macos.sh init-start-profile
./scripts/run_live_macos.sh start

python3 examples/random_agent.py --seed MYSEED01 --character SILENT
./scripts/run_live_macos.sh stop
```

### 使用 AlphaDefect 适配器

hello 里选 `{"id":"alphadefect"}`，需要时加 `"obs_format": N`（N 为 19–29，不填按角色取默认）。编码源码按原样放在 [`vendor/alphadefect/`](vendor/alphadefect/)（MIT），catalog 随 mod 附带，不用任何设置。

## 环境变量

| 变量 | 用途 | 默认 |
|---|---|---|
| `MODELIB_PORT` | 固定本机控制端口（也可写在配置文件的 `port`）；被占用时自动改用系统分配的端口 | 不设：每次由系统分配空闲端口，写在 `%APPDATA%\Modelib\bridge.json` |
| `MODELIB_AD_CATALOG_DIR` | 改用另一份 AlphaDefect catalog（也可写在配置文件的 `catalog_dir`） | 随 mod 附带的 `mods/Modelib/catalog/` |
| `MODELIB_AD_NO_FIX113` | `1` 时关闭 AlphaDefect 编码器的 v0.113.0 观测修正（按进程生效，换取值要重启客户端） | 未设置（修正打开） |
| `MODELIB_COMPETITION` | `1` 为比赛模式：拒绝一切测试加速；插件（`mods/Modelib/adapters/*.dll` 与 Mod 清单的 `modelib_adapter`）只在 sha256 列入 `MODELIB_ADAPTER_SHA256` 时加载 | 未设置 |
| `MODELIB_ADAPTER_SHA256` | 比赛模式下允许加载的插件 sha256（逗号分隔） | 空 |
| `MODELIB_TEST_FAST_MODE` | 测试加速：`instant` 为游戏设置里的瞬时档（启动客户端前设置） | `fast` |
| `MODELIB_TEST_TIMESCALE` | 测试加速：引擎速率倍数 1–4（启动客户端前设置） | `1` |
| `MODELIB_PYTHON` | 启动脚本调用 `python/modelib_status.py` 用的解释器 | PATH 上的 `python` |
| `MODELIB_ROOT`、`MODELIB_APP`、`MODELIB_RESOLUTION`、`MODELIB_LOG` | macOS 启动脚本的隔离根、客户端路径、窗口分辨率、日志位置 | 见 `scripts/run_live_macos.sh` |
| `STS2_GAME_ASSEMBLIES` | 编译时的游戏程序集目录 | `~/.local/share/sls2/game/v0.114.0` |

## 仓库结构

| 目录 | 内容 |
|---|---|
| `src/Modelib/` | mod 本体：TCP 服务、会话适配、协议、适配器、隔离保护 |
| `vendor/alphadefect/` | AlphaDefect-Public `f77831b` 的观测编码源码，逐字节原样（见其 `UPSTREAM.md`，`tools/verify_vendor.py` 可核对） |
| `spec/` | `visible_state/1` 的 JSON Schema 与真机样例 |
| `python/` | `modelib_client.py`（完整客户端）、`modelib_pack.py`（模型包初始化、免开游戏自检、创意工坊打包与上传 CLI）、`modelib_status.py`（状态查询） |
| `runtimes/onnx/` | 通用轻量共享运行环境 `Modelib.Runtime.Onnx`（Python + NumPy + ONNX Runtime）构建脚本与入口 |
| `examples/` | 随机智能体、建议者（`advise`）、模型包模板（`model-package-random`）、观测适配器插件示例 |
| `autoplay/` | Modelib Autoplay：F8 让模型接管/交还对局，F9 打开选模型与托管范围面板（单独发布） |
| `scripts/` | Windows / macOS 隔离启动脚本（`install`、`init-start-profile`、`start`、`stop`、`status`） |
| `tests/Modelib.Tests/` | 纯函数单测（`dotnet test tests/Modelib.Tests`，不需要游戏文件） |
| `docs/` | 接入指南、决策种类与编码期状态保护说明 |

## 说明

- `unlock_all` 能力会把**隔离副本**的存档改成全解锁，只用于测试；正式客户端模式下拒绝，`IsolationGuard` 也拒绝对真实存档执行。
- Modelib 只做接口（协议、观测适配器、接管与交还、C# 接口 `ModelibApi`）。状态显示、控制面板、设置界面等欢迎写成依赖 Modelib 的独立 mod，见 `docs/INTEGRATION.md` §8。
- 协议现在不提供存读档、跳战、读隐藏信息这类能力；需要它们的模型（例如 SL 类）以后会作为新能力加进协议，由 hello 声明。
- 本仓库由私有开发仓库单向导出（`EXPORT_MANIFEST.json` 记录来源提交与每个文件的 sha256）。问题和建议请开 issue；PR 会被人工移回开发仓库后再导出。

## 许可证

MIT，见 [`LICENSE`](LICENSE)。第三方组件见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)。
