# 决策种类对照表与编码期状态保护规范（`DECISIONS.md`）

本文档对照公开参照引擎（`hmty-CHEN/AlphaDefect-Public` 提交 `f77831b`）的 `Engine/Decision.cs`、`Engine/RunSession.cs`、`Engine/RewardsFlow.cs`、`Engine/UiFlows.cs`、`FakeScreens.cs`、`AgentCardSelector.cs`、`HeadlessFixes.cs`、`GameShim.cs` 与 `Server.cs`，定义客户端桥的决策分派顺序、全部 **13 种 `DecisionKind`（编号 `0`–`12`）** 的实现状态、就绪条件、执行入口与 20 局实机旁路对拍覆盖结果，以及编码期间被写字段的"快照—恢复—自检"方案。

---

## 1. 决策分派与候选对照

### 1.1 全局分派顺序（对照 `RunSession.cs:396-454`、`LiveRunController.cs:521-805`）

1. **严格分派优先级**（`ProbeReadiness`）：
   - ① **故障传播**：对 `session.CheckFault()`、`RewardsFlow.ConsumeTaskFault()`、`PendingEventOptionTask`、`LastRelicObtainTask` 及 `_autoRoomTask` 的异常或取消立即向调用方抛出错误（绝不在动作失败后继续出帧）。
   - ② **终局检查 `IsGameOver`**：`RunState.IsGameOver` 为真且 `RunManager.OnEnded(isVictory)` 后置钩子成功记录胜负时，立即返回 `12 GameOver`。
   - ③ **计数遗物闪烁等待**：若玩家任一在场遗物的私有字段 `_isActivating == true`（`DoActivateVisuals()` 1 秒计数闪烁尚未结束，期间 `DisplayAmount` 暂显阈值），返回 `NotReady` 等待闪烁结束再取帧。
   - ④ **嵌套选牌 `Selector.Pending`**：`CardSelectorStack.SetTestSelector(Selector)` 挂起的 `PendingCardChoice` 非空时：若满足 `max == 0 || (min == max && max == Options.Count && !cancel)` 则当场自动提交并继续跨帧等待；否则返回 `2 CardSelect`（允许嵌套在未结束的出牌、药水、事件、营火或商店动作中）。
   - ⑤ **未关闭覆盖层栈 `NOverlayStack`**（从栈顶向下跳过已离开的终结奖励屏与已完成的水晶球屏）：
     - `NCardRewardSelectionScreen` → 验全部 `NGridCardHolder` 已就绪且 `_isClickable` 后返回 `3 CardReward`；
     - `NChooseABundleSelectionScreen` → `4 Bundle`；
     - `NRewardsScreen` → 按 `RewardsSet` 独立跟踪领奖任务与活动栈（外层挂起奖励不封锁顶层子奖励屏），先自动执行非终结完成检查、`AutoGold` 与无负面独立遗物 `AutoRelics`（均走对应 `NRewardButton.GetReward` 并核验 `SuccessfullySelected == true`），核验各奖励按钮已就绪且需要离开项时继续按钮 `IsEnabled` 后返回 `5 Rewards`；
     - `NCrystalSphereScreen` → `!IsFinished` 时返回 `10 Minigame`；`IsFinished` 且继续按钮已启用时自动点击 `OnProceedButtonPressed` 打开地图。
   - ⑥ **房间自动推进等待**：无覆盖层与嵌套选牌时，若宝箱单遗物自动拾取 `_autoRoomTask` 仍在执行则继续等待。
   - ⑦ **战斗主循环**：`CombatManager.Instance.IsInProgress` 为真时走 `1 Combat`（含结束回合后的新玩家回合确认、`ActionQueueSynchronizer.CombatState == PlayPhase` 及 `NPlayerHand` 可操作检查）。
   - ⑧ **房间切换重置与房间分派**：`!ReferenceEquals(s.CurrentRoom, _room)` 时重置 `_roomLeft`、`_restChosen`、`_chestOpened`、`_relicDecided`、`_endedTurnCombat` 并清空 `_failed`；随后按 `s.CurrentRoom` 分派：
     - `EventRoom { CanonicalEvent: FakeMerchant }` 且 `!_roomLeft` 且本地 `FakeMerchant { StartedFight: false }` → `8 Shop`（假商人）；离开后调 `RunManager.Proceed()` 进 `11 Map`；
     - `EventRoom` 且本地事件 `!IsFinished`（若 `TheFutureOfPotions` 已有 `POTION` 选项而 `_cardTypes == null` 立即报错；先古之民 `NAncientEventLayout` 未到末句对话时先调 `OnDialogueHitboxClicked` 推进"下一句"；随后核验当前页可用选项均有动画结束且可点击的 `NEventOptionButton`）→ `6 Event`；`IsFinished` 后等待可点击的 `PROCEED` 按钮经 `NEventRoom.OptionButtonClicked` 进 `11 Map`；
     - `RestSiteRoom`：`TryBuildRestDecision() != null` 时返回 `7 RestSite`；返回 `null` 后调 `RunManager.Proceed()` 进 `11 Map`；
     - `MerchantRoom`：`!_roomLeft` 时返回 `8 Shop`（删牌可用性仅按 `Hook.ShouldAllowMerchantCardRemoval` 只读筛候选，不改真实库存）；离开后调 `RunManager.Proceed()` 进 `11 Map`；
     - `TreasureRoom`：首次进入调 `NTreasureRoom.OnChestButtonReleased` 开箱；单件无负面遗物且开启 `AutoRelics` 时自动拾取并等 `RelicPickingFinished` + `RelicCmd.Obtain` 完成后调 `ProceedFromTerminalRewardsScreen` 进 `11 Map`；多件或有负面遗物时返回 `9 Treasure`；
     - 其余情形统一核验 `NMapScreen` 已打开、顶层、属于当前幕 `RunState.Map`、`IsTravelEnabled && !IsTraveling` 且可达 `NMapPoint.IsEnabled` → `11 Map`。

### 1.2 全部 13 种决策种类实现状态与 20 局旁路覆盖表（`LINEP0001`–`LINEP0020`，共 18,809 帧）

| 编号与种类名 | 实现状态 | 参照引擎对应成员 | 多选拆分 | 就绪条件 | 执行入口 | 20 局出现次数与旁路结果 |
|---|---|---|---|---|---|---|
| `0` `Stuck` | **已实现** | `RunSession.Fault`（`:502-509`） | 否 | 挂起任务异常、空选项或 >25s 就绪看门狗超时 | 0 候选（驱动记为 `failed` 并重启客户端） | 未遇到（0 次） |
| `1` `Combat` | **已实现** | `RunSession.CombatDecision` / `LoopRepeated`（`:74-105, 673-718`） | 否 | 无未关闭覆盖层与嵌套选牌、`NCombatRoom` 当前活跃、玩家侧且新回合 `Phase == Play`、`ActionQueueSynchronizer.CombatState == PlayPhase`、`NPlayerHand` 可操作、动作队列空、无遗物 `_isActivating` | `CardModel.TryManualPlay`（返回 `false` 立即报错）；`PotionModel.EnqueueManualUse`；`ActionQueueSynchronizer.RequestEnqueue(EndPlayerTurnAction)` | **14,660 次**（0 分叉、0 候选差异） |
| `2` `CardSelect` | **已实现** | `RunSession.CardSelectDecision`（`:541-574`）、`AgentCardSelector.GetSelectedCards` | **是**（逐张 `SelectCard` + `ConfirmSelection` + 可取消 `Leave`） | `Selector.Pending != null` 且非常量自动确认 | `CardSelectorStack.SetTestSelector(Selector)` 挂起 `PendingCardChoice.Resolve` | **1,257 次**（0 差异，覆盖手牌/牌堆/牌组升级与删变附魔） |
| `3` `CardReward` | **已实现** | `RunSession.CardRewardDecision` / `ShowRewardCards`（`:577-600`） | 否 | 顶层 `NCardRewardSelectionScreen` 已 `IsNodeReady`、`_completionSource` 等待中且全部 `NGridCardHolder` 已 `_isClickable` | 调 `NCardRewardSelectionScreen.SelectCard(GetCardHolder)` 或 `OnAlternateRewardSelected(i)` 并核验接受 | **308 次**（0 差异） |
| `4` `Bundle` | **已实现** | `RunSession.BundleDecision`（`:602-613`） | 否 | 顶层 `NChooseABundleSelectionScreen` 已 `IsNodeReady` 且 `_completionSource` 未完成 | 调用 `NChooseABundleSelectionScreen.OnBundleClicked` + `ConfirmSelection` | 未遇到（0 次，代码已就位） |
| `5` `Rewards` | **已实现** | `RewardsFlow.Select`（`:84-131`）、`RunSession.RewardsDecision`（`:644-671`） | 否 | 顶层 `NRewardsScreen` 对应 `RewardsSet` 无在途领奖、按钮已就绪、动作队列空、`AutoGold`/`AutoRelics` 完成且验 `SuccessfullySelected`、可离开时继续按钮 `IsEnabled` | 按 `RewardsSet` 跟踪并调对应 `NRewardButton.GetReward`（含 `NLinkedRewardSet` 子按钮）；离开核验 `IsEnabled` 后调 `NRewardsScreen.OnProceedButtonPressed`；腾位入队 `DiscardPotionGameAction` | **935 次**（0 候选差异；全局遗物闪烁等待前 3 局有 37 格 `RELIC.value`，修复后后 15 局 0 差异） |
| `6` `Event` | **已实现** | `RunSession.EventDecision` / `HoverObject`（`:632-640, 761-782`） | 否 | `EventRoom`（非未开战假商人）、`!IsFinished`、`_cardTypes` 已生成、先古对话已到末句、当前页各可选项均有 `IsEventOptionButtonClickable` 按钮、`PendingEventOptionTask` 已完成 | 点击前复核按钮可点，统一经 `NEventRoom.OptionButtonClicked(opt, k)`（完成页等可点击 `PROCEED` 按钮） | **215 次**（仅 `Trial` 事件因 `Rng.Chaotic` 装饰参赛号出现 6 帧 12 格 `OPTION.ev0`，其余 0 差异） |
| `7` `RestSite` | **已实现** | `RunSession.RestDecision` / `RestHealInfo`（`:846-883`） | 否 | `RestSiteRoom`、`NRestSiteRoom.IsNodeReady`、无在途休息动作且存在可用选项 | `NRestSiteRoom.DisableOptions` + `RestSiteSynchronizer.ChooseLocalOption(k)` + `AfterSelectingOption`；离开置 `_roomLeft = true` | **225 次**（0 差异） |
| `8` `Shop` | **已实现** | `RunSession.ShopDecision` / `FakeMerchantDecision` / `AddShopEntries`（`:885-955`） | 否 | `MerchantRoom`（`NMerchantRoom.IsNodeReady`）或未开战 `FakeMerchant`（`NFakeMerchant.IsNodeReady`）、`!_roomLeft`、无在途购买 | 普通商店与假商人均走 `MerchantSynchronizer.PurchaseLocalEntry(entry)` 共用购买锁；离开置 `_roomLeft = true` | **238 次**（0 差异） |
| `9` `Treasure` | **已实现** | `RunSession.TreasureDecision`（`:957-998`） | 否 | `TreasureRoom`、已开箱且 `_isRelicCollectionOpen`、多件或带负面遗物 | `TreasureRoomRelicSynchronizer.PickRelicLocally(k)` / `SkipRelicLocally()` 并等待 `RelicPickingFinished` + `RelicCmd.Obtain` | **4 次**（0 差异；单件无负面遗物按 `AutoRelics` 自动拿取亦 0 差异） |
| `10` `Minigame` | **已实现** | `RunSession.CrystalSphereDecision`（`:616-629`） | 否 | 顶层 `NCrystalSphereScreen` 已就绪、`!entity.IsFinished`、无在途占卜任务 | `CrystalSphereMinigame.SetTool(Small/Big)` + `CellClicked(cell)` | **6 次**（水晶球占卜实机与参照引擎逐字节 **0 差异**） |
| `11` `Map` | **已实现** | `RunSession.MapDecision` / `RunSessionMap.Travelable`（`:1002-1035`） | 否 | `NMapScreen` 已开、顶层、属当前幕 `RunState.Map`、`IsTravelEnabled && !IsTraveling`、可达 `NMapPoint.IsEnabled` | 提交时再次复核顶屏与当前幕地图后调 `NMapScreen.OnMapPointSelectedLocally(node)` | **942 次**（0 差异） |
| `12` `GameOver` | **已实现** | `RunSession.GetDecisionOnce`（`:418`）、`IsVictory`（`:348`） | 否 | `RunState.IsGameOver == true` 且 `RunManager.OnEnded` 已记录胜负 | 0 候选终局帧（随后 `close` 或下一局 `reset` 自动 `ReturnToMainMenu`） | **19 次**（14 胜 5 负，全部 0 差异） |

---

## 2. 独立观测钩子与选牌元数据钩子（`LiveHooks.cs`）

在首次开局取帧前于主线程一次性安装：
1. `Observation.DrawTop.Install`（`Sts2Headless/GameShim.cs:76`）：追踪已知抽牌堆顶。
2. `Observation.RawPreview.Install`（`Sts2Headless/GameShim.cs:77`）：有目标伤害预览口径。
3. `CardSelectCmd` 元数据钩子（`Sts2Headless/HeadlessFixes.cs:26-34, 57-82`、`GameShim.cs:62-63, 118-122`）：捕获 `CardSelectorPrefs.Cancelable`、`SelectInfo(PromptTable, PromptKey, Method, Enchantment, Source)`、`FromChooseACardScreen` 的 `canSkip` 以及 `PotionModel.OnUseWrapper` 的 `UsingPotion`（均带 `finalizer` / `finally` 兜底清零）。
4. `NEventOptionButton._Ready` 只读前缀（对齐 `Obs/Events.cs:273-275`）：在界面按钮将事件级 `DynamicVars` 并入 `Option.Description` 之前记录选项原始变量表，供编码期临时还原并在 `finally` 中恢复界面变量。
5. `EventOption.Chosen`、`RelicCmd.Obtain`、`RunManager.OnEnded` 只读跟踪钩子，以及 `GameAction.Execute` + `ActionExecutor.AfterActionExecuted` 按局非致命动作异常只读计数钩子。

---

## 3. 编码期间被写字段清单与快照—恢复—自检方案（`EncodingWriteGuard.cs`）

- 保护作用域覆盖 **`[Build*Decision + Observation.Build]` 全程**。
- 除任务 1 已覆盖的 **W1–W9**（`SurroundedPower._facing`、`MonsterMoveStateMachine.StateLog` 原 `_items`/`_size`/`_version`、在场及候选/奖励/商店展示 `CardModel._dynamicVars` 空引用与预览值、特权开关硬性关闭、惰性缓存白名单、`CardModel.DeepCloneFields` 升级预览副本事件委托隔离与 `CombatStateTracker` 零唤醒断言）外，新增对 `NEventOptionButton._Ready` 并入 `Option.Description._variables` 的临时剥离与 `finally` 完整恢复。
- 20 局共 **18,809 帧**实机运行期间，`EncodingWriteGuard` 逐帧自检全部通过（0 次异常或未撤回副作用）。
