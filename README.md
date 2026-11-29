# Modelib

**Modelib** is a mod for *Slay the Spire 2* that connects AI models to the real game client. It runs inside the game, serves each decision over a loopback TCP port with a versioned protocol (`modelib/1`), and carries out the model's choice through the real UI. Observations are pluggable: a JSON snapshot of what the player can see (`visible_state/1`), the AlphaDefect observation formats 19–29, or your own adapter plugin.

Modelib 是《杀戮尖塔2》（Slay the Spire 2）的一个 mod，用来把各家 AI 模型接到真实游戏客户端。它运行在游戏进程里，按版本化协议 `modelib/1` 把每个决策点通过本机 TCP 端口交给外部程序，再在真实界面上执行外部程序的选择。观测可插拔：玩家可见局面的 JSON 快照（`visible_state/1`）、AlphaDefect 观测格式 19–29，或者你自己写的适配器插件。

> 本项目与 Mega Crit 无关，不包含任何游戏文件、反编译源码或游戏文本。使用前需要自有正版游戏副本。

**Steam 创意工坊**：https://steamcommunity.com/sharedfiles/filedetails/?id=3848138220 （订阅后从 Steam 启动游戏即为正式客户端模式）

**接入你的模型**：读 [`docs/INTEGRATION.md`](docs/INTEGRATION.md)。想让玩家拷进 `mods/` 就能用，把模型做成**模型包**（§9）。最快的路线是拷 [`python/modelib_client.py`](python/modelib_client.py)（单文件、只用标准库），照 [`examples/random_agent.py`](examples/random_agent.py) 写一个智能体。

## 现状

- 游戏版本：v0.114.0（public-beta）。桥版本 0.6.0，协议 `modelib/1`，候选描述符 v1，可见局面 `visible_state/1`，C# 接口 `ModelibApi` 0.2.0（预览）。
- 平台：Windows 10/11 x64、macOS（Apple Silicon 与 Intel）。
- 角色：六个角色都能开局（`DEFECT`、`REGENT`、`SILENT`、`FOOL`、`IRONCLAD`、`NECROBINDER`），只支持单人标准模式整局。
- 验证：AlphaDefect 格式 19–29 在真实客户端里与 AlphaDefect 的 headless 参照引擎逐帧对拍过，帧逐字节一致（19、20、23、27、28 用公开权重跑整局，其余格式用随机动作跑）。

## 快速开始

Modelib 有两种运行模式（详见 [`docs/INTEGRATION.md`](docs/INTEGRATION.md) §3）：

- **正式客户端模式**：装进你自己的游戏（例如从创意工坊订阅，或者把 `Modelib.dll` 和 `Modelib.json` 放进游戏目录的 `mods/Modelib/`），从 Steam 正常启动。Modelib 自己不写你的存档和设置；模型可以 `reset` 开新局，也可以 `attach` 接管你已经开始的对局，`release` 交还控制。
- **隔离模式**：启动脚本把游戏复制到 `~/.local/share/sls2/live/`（Windows 为 `%USERPROFILE%\.local\share\sls2\live\`），存档也重定向到那里，每局从全解锁的固定起始档开始，适合批量测试与对拍；可以用 `unlock_all` 和测试加速。

前置条件：自有正版游戏 v0.114.0、.NET 9.0 SDK、Python 3.10+；隔离模式在 Windows 上另需 PowerShell 7.2+（`pwsh`）。

**AlphaDefect 的 `catalog/` 是可选的**：只有 `alphadefect` 适配器和 `auto_relics`（自动拿无负面遗物）要用它，`none` 适配器加 `visible_state` 不需要。这些表由游戏数据派生，不在 MIT 范围内，不随本仓库分发；要用时从你自己检出的 [AlphaDefect-Public](https://github.com/hmty-CHEN/AlphaDefect-Public) `f77831b` 里取 `game-v0.114.0/engine/catalog`（见下面的"使用 AlphaDefect 适配器"）。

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

hello 里选 `{"id":"alphadefect","obs_format":N}`（N 为 19–29，不填按角色取默认）。编码源码已按原样放在 [`vendor/alphadefect/`](vendor/alphadefect/)（MIT）；catalog 要自己准备。Windows 上 AlphaDefect-Public 有带冒号的文件名，无法整库检出，只导出这一个目录：

```powershell
git -c core.protectNTFS=false clone --no-checkout https://github.com/hmty-CHEN/AlphaDefect-Public.git ad-src
git -C ad-src -c core.protectNTFS=false archive --format=tar f77831b game-v0.114.0 -o ad.tar
New-Item -ItemType Directory -Force alphadefect-public | Out-Null; tar -xf ad.tar -C alphadefect-public
$env:MODELIB_AD_CATALOG_DIR = (Resolve-Path alphadefect-public\game-v0.114.0\engine\catalog).Path
```

macOS：`git clone https://github.com/hmty-CHEN/AlphaDefect-Public.git && git -C AlphaDefect-Public checkout f77831b`，再把 `MODELIB_AD_CATALOG_DIR` 指到 `AlphaDefect-Public/game-v0.114.0/engine/catalog`。从 Steam 启动游戏时设不了环境变量，改写配置文件 `%APPDATA%\Modelib\config.json`：`{"catalog_dir": "D:/alphadefect-public/game-v0.114.0/engine/catalog"}`。

### 让模型帮你打：模型包 + Modelib Autoplay

装三个 mod：Modelib、一个模型包（模型做成的 mod）、[`autoplay/`](autoplay) 里的 **Modelib Autoplay**。进游戏开局后按 **F8**，模型接管这一局；再按 F8 收回控制。只装模型包不装 Autoplay 时，模型不会自己开始打，只在有提示类 mod 要建议时才启动。做模型包见 [`docs/INTEGRATION.md`](docs/INTEGRATION.md) §9。

## 环境变量

| 变量 | 用途 | 默认 |
|---|---|---|
| `MODELIB_PORT` | 本机控制端口（也可写在配置文件的 `port`） | `8765` |
| `MODELIB_AD_CATALOG_DIR` | AlphaDefect `catalog/` 目录，只读、可选（也可写在配置文件的 `catalog_dir`） | `~/workspace/sts2-ai-artifacts/alphadefect-public/game-v0.114.0/engine/catalog` |
| `MODELIB_AD_NO_FIX113` | `1` 时关闭 AlphaDefect 编码器的 v0.113.0 观测修正（按进程生效，换取值要重启客户端） | 未设置（修正打开） |
| `MODELIB_COMPETITION` | `1` 为比赛模式：拒绝一切测试加速；插件只在 sha256 列入 `MODELIB_ADAPTER_SHA256` 时加载 | 未设置 |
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
| `python/` | `modelib_client.py`（完整客户端）、`modelib_status.py`（状态查询，启动脚本也用它） |
| `examples/` | 随机智能体、建议者（`advise`）、模型包模板（`model-package-random`）、观测适配器插件示例 |
| `autoplay/` | Modelib Autoplay：按 F8 让模型包接管或交还当前对局的小 mod（单独发布） |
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
