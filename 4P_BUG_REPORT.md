# CardReminder — 4 人联机模式 Bug 排查与修复指南

> 基于 Mod 源码（`Scripts/*.cs`）、《杀戮尖塔2》本体 `sts2.dll` 反编译代码及 `SlayTheSpire2.pck` 内置 Godot 场景（`run.tscn`、`multiplayer_player_state.tscn`、`health_bar.tscn`、`card.tscn`）交叉验证整理。  
> 本文档可直接作为修复任务的输入规格。

---

## 一、快速索引（按优先级）

| 编号 | 级别 | 问题概要 | 主要涉及文件 |
| --- | --- | --- | --- |
| BUG-01 | P0 | 3/4 号位卡牌与药水 HoverTip 坐标双重偏移，飞出屏幕外 | `Scripts/TeammateCardSlot.cs`, `Scripts/TeammateResourceBar.cs` |
| BUG-02 | P0 | 打开地图 / 牌堆 / 暂停设置 / 选牌弹窗 / 队友详情页时，3 排手牌穿透遮挡并吞点击 | `Scripts/TeammateCardSlot.cs`, `Scripts/TeammatePlayerStateAttachment.cs`, `Scripts/TeammateCardTray.cs` |
| BUG-03 | P0 | 队友出牌/弃牌退场动画卡牌瞬间消失；悬停中出牌导致 `ZIndex` 永久卡死 | `Scripts/TeammateCardTray.cs`, `Scripts/TeammateCardSlot.cs` |
| BUG-04 | P0 | `PlayerStateHitboxPatch` 延迟时序失效导致 `Hitbox` 盖住药水区并向下拉长，`_headerHeight` 被拉伸污染 | `Scripts/CardPlayReminderPatch.cs`, `Scripts/TeammatePlayerStateAttachment.cs` |
| BUG-05 | P1 | 4 人实时并发出牌导致出牌提醒在同回合反复多次拦截，违背“再次打出直接生效” | `Scripts/CardPlayReminderPatch.cs`, `Scripts/DebuffAnalyzer.cs` |
| BUG-06 | P1 | `CombatStateChanged` 刷新风暴：药水提示闪断、滑入动画中断、每帧双重刷新卡牌导致掉帧与呼吸动画卡死 | `Scripts/TeammatePlayerStateAttachment.cs`, `Scripts/TeammateResourceBar.cs`, `Scripts/TeammateCardSlot.cs` |
| BUG-07 | P1 | 4 人纵向空间溢出与战斗角色/底部手牌重叠；信息栏变宽后托盘未重算牌距导致右侧出屏 | `Scripts/TeammatePlayerStateAttachment.cs`, `Scripts/TeammateCardTray.cs` |
| BUG-08 | P2 | 队友可打出判断遗漏 `CanPlay()` 规则、掉线队友、0 能量 X 费牌（萎靡）、阵亡队友行高与额外回合边界 | `Scripts/DebuffAnalyzer.cs`, `Scripts/TeammatePlayerStateAttachment.cs`, `Scripts/TeammateCardSlot.cs` |
| BUG-09 | P2 | `ResolvePlayerInfoRightEdge` 硬编码 `< 640f` 导致高血量/长昵称/多药水时手牌托盘折回重叠 | `Scripts/TeammatePlayerStateAttachment.cs`, `Scripts/TeammateResourceBar.cs` |
| BUG-10 | P2 | 提醒弹窗长昵称/多 Debuff 不换行、缩放轴心未居中，且不拦截键盘快捷键与手柄按键 | `Scripts/PlayCardDebuffReminder.cs` |
| BUG-11 | P2 | 断线重连/状态同步（`SyncWithSerializedPlayer`）后队友药水栏不同步 | `Scripts/TeammateResourceBar.cs` |

---

## 二、游戏本体相关事实（已从 `sts2.dll` 与 `.tscn` 实测确认）

修复时可直接依赖以下已验证的本体行为，无需重复反编译：

1. **画布与层级（`scenes/run.tscn` & `NGlobalUi.cs`）**：
   - `NGlobalUi` 默认逻辑分辨率为 `1680×1080`（16:9~16:10 `ContentScaleAspect.Expand`）。
   - `Run` 根节点下：`RoomContainer`（含 `NCombatRoom` 角色 + `CombatUi` 手牌/能量球）在前，`GlobalUi` 在后。
   - `GlobalUi` 内部子节点顺序为：
     1. `OverlayScreensContainer`（选牌/奖励等 Overlay）
     2. `MapScreen`
     3. `CapstoneScreenContainer`（暂停/设置/牌堆/队友详情页）
     4. **`MultiplayerPlayerContainer`**（`VBoxContainer`，`offset_left=18`, `offset_right=407`，宽 `389px`）
     5. `RelicInventory`（`HFlowContainer`，`offset_top=82`，每行约 `68px`，`MultiplayerPlayerContainer` 位于其下方 `GetBottomOfInventory()`）
   - `NMultiplayerPlayerStateContainer.AnimHide()`（仅在打开 `NMultiplayerPlayerExpandedState` 时调用）只把 `Position.X` 移至 `-base.Size.X`（`-389px`）并将 `Modulate.A` 渐变至 `0`，**不修改 `Visible`**。
   - 打开 `NMapScreen`、`NCapstoneContainer`（牌堆/暂停）、`NOverlayStack` 时，本体**不会**隐藏 `MultiplayerPlayerContainer`。
2. **`NMultiplayerPlayerState` 场景（`scenes/ui/multiplayer_player_state.tscn` & `health_bar.tscn`）**：
   - `custom_minimum_size = Vector2(0, 64)`。
   - 子节点顺序：`CharacterIcon`(0) → `TopInfoContainer`(1) → `HealthBar`(2) → **`Hitbox`**(3, `NButton`, 初始宽 `240`, 高 `72`) → `SelectionReticle`(4, `anchors_preset = 15`, `anchor_bottom = 1.0`)。
   - `HealthBar` 继承 `anchors_preset = 15`（`anchor_bottom = 1.0`），并设 `offset_top = 41.0, offset_bottom = 9.0`，因此当 `NMultiplayerPlayerState.Size.Y` 增高时，`HealthBar.Size.Y` 会同步拉高。
   - `NMultiplayerPlayerState.UpdateSelectionReticleWidth()` 会遍历 `_topContainer` 所有可见子节点取最右侧宽度 `x`，然后调用 `Hitbox.SetDeferred(Control.PropertyName.Size, new Vector2(x, base.Size.Y))`（注意是 **Deferred**！）。
   - `NHealthBar.UpdateWidthRelativeToReferenceValue(80f, 175f)` 计算 `size.X = MaxHp / 80f * 175f`，**无上限**。
3. **`NHoverTipSet` 定位机制（`NHoverTipSet.cs`）**：
   - `NHoverTipSet` **没有**重写 `SetGlobalPosition`。
   - `CreateAndShow(owner, tips, HoverTipAlignment.Right)` 会调用 `SetAlignment`，将**子节点** `_textHoverTipContainer.GlobalPosition` 移到 `owner` 右侧（同时 `NHoverTipSet` 自身 `GlobalPosition` 为 `(0,0)`），因此子节点此时带有非零的本地 `Position`。
   - 若外部再调用 `tips.SetGlobalPosition(targetPos)`，最终渲染位置为 `targetPos + _textHoverTipContainer.Position`（双重偏移），且不会触发 `CorrectVerticalOverflow()` / `CorrectHorizontalOverflow()`。
   - 原版在需要手动指定位置时传 `HoverTipAlignment.None`（见 `NMultiplayerPlayerState.cs:706`），或直接调用 `tips.SetAlignment(Rect2 globalRect, HoverTipAlignment alignment)`。
4. **`NCard` 对象池（`NCard.cs` & `GodotTreeExtensions.cs`）**：
   - `NCard.Create(...)` 从 `NodePool<NCard>` 取出节点（预热 30 个）；`QueueFreeSafely()` 会将 `IPoolable` 从父节点移除并延迟归还对象池。
5. **多人战斗与模型（`CardModel.cs`, `Player.cs`, `CombatManager.cs`, `CombatStateTracker.cs`, `Malaise.cs`）**：
   - `CardModel.CanPlay()` 除了 `CardKeyword.Unplayable` 和 `HasEnoughResourcesFor` 外，还检查 `Hook.ShouldPlay(...)`（天鹅绒项圈、缠绕、凡庸等）和 `IsPlayable`（条件牌）。
   - `Malaise`（萎靡）构造基础费用为 `0`，`HasEnergyCostX = true`，0 能量未升级时 `CanPlay()` 为 `true` 但施加 `0` 虚弱与 `0` 降力。
   - 掉线玩家在 `RunManager.Instance.RunLobby.PlayerIds` 中会被移除，但战斗中 `Creature.IsAlive` 仍为 `true`。
   - `Player.SyncWithSerializedPlayer()` 使用 `silent: true` 清空并重载药水，不会触发 `PotionProcured` / `PotionDiscarded`。
   - 额外回合（Extra Turn）期间 `CombatState.RoundNumber` 不递增，仅对应玩家的 `PlayerCombatState.TurnNumber` 递增。

---

## 三、Bug 详情与具体修复方案

### BUG-01 [P0]：3/4 号位卡牌与药水 HoverTip 坐标双重偏移，飞出屏幕外

- **定位**：
  - `Scripts/TeammateCardSlot.cs` L550-L556
  - `Scripts/TeammateResourceBar.cs` L537-L538
- **根因**：
  调用 `NHoverTipSet.CreateAndShow(..., HoverTipAlignment.Right)` 后，又额外调用了 `SetGlobalPosition(...)`，叠加了 `_textHoverTipContainer` 已被 `SetAlignment` 写入的本地坐标偏移，导致最终位置约为目标坐标的 2 倍（4 人模式下 3/4 号位 `Y ≈ 420~650`，提示框落到 `Y ≈ 840~1300` 超出屏幕）。
- **修复方案**：
  1. 在 `TeammateCardSlot.OnMouseEntered`：
     - 用 `NHoverTipSet.CreateAndShow(this, _cardModel.HoverTips, HoverTipAlignment.None)` 创建，然后计算放大后的卡牌全局矩形 `zoomedRect = new Rect2(cardCenterGlobal - zoomedHalf, zoomedHalf * 2f)`（含 16px 间距），直接调用 `tips.SetAlignment(zoomedRect, HoverTipAlignment.Right)`（或当右侧空间不足时传 `HoverTipAlignment.Left`），让 `NHoverTipSet` 自动执行 `CorrectVerticalOverflow()` 与 `CorrectHorizontalOverflow()`。
  2. 在 `TeammateResourceBar.CreatePotionIconNode` 的 `OnEnter`：
     - 同样改用 `NHoverTipSet.CreateAndShow(holder, potion.HoverTips, HoverTipAlignment.None)`，再调用 `tipSet?.SetAlignment(new Rect2(holder.GlobalPosition, holder.Size), HoverTipAlignment.Right)`（去掉错误的 `SetGlobalPosition` 叠加）。

---

### BUG-02 [P0]：地图 / 牌堆 / 暂停设置 / 选牌弹窗 / 队友详情页被 3 排手牌穿透遮挡并吞点击

- **定位**：
  - `Scripts/TeammateCardSlot.cs` L48, L522-L558
  - `Scripts/TeammatePlayerStateAttachment.cs` L321-L352
  - `Scripts/TeammateCardTray.cs` L55-L181
- **根因**：
  1. `MultiplayerPlayerContainer` 在 `GlobalUi` 中位于 `OverlayScreensContainer`、`MapScreen`、`CapstoneScreenContainer` 之上，本体不会在打开这些界面时隐藏它。
  2. 打开 `NMultiplayerPlayerExpandedState` 时，本体 `AnimHide()` 仅把容器左移 `389px` 并把 `Modulate.A` 设为 `0`，向右伸展的 `TeammateCardTray` 仍有透明但 `MouseFilter = Stop` 的槽位覆盖在屏幕中央，且 `OnMouseEntered` 未检查父链透明度/遮挡状态，会触发幽灵 HoverTip。
- **修复方案**：
  1. 新增统一可见性/交互守卫方法（如 `IsMultiplayerHudObscuredOrHidden()`）：
     - 检查 `NMapScreen.Instance?.IsOpen == true`
     - 检查 `NCapstoneContainer.Instance?.InUse == true`
     - 检查 `NOverlayStack.Instance?.ScreenCount > 0`
     - 检查 `NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer` 不可见或 `Modulate.A < 0.5f` 或 `Position.X < 0f`
  2. 订阅 `NMapScreen` 的 `Opened`/`Closed`、`NCapstoneContainer` 的 `Changed`、`NOverlayStack` 的 `Changed`（或结合 `ActiveScreenContext.Instance.Updated`），当界面被遮挡/隐藏时：
     - 隐藏 `_cardTray`（同时不要引起行高跳动，保持 `CustomMinimumSize` 稳定）并将槽位/药水交互关闭，同时调用 `NHoverTipSet.Remove(...)` 清理当前悬停提示。
  3. 在 `TeammateCardSlot.OnMouseEntered()` 和 `TeammateResourceBar` 的 `OnEnter()` 开头增加 `if (!IsVisibleInTree() || IsMultiplayerHudObscuredOrHidden()) return;` 兜底。

---

### BUG-03 [P0]：退场动画卡牌瞬间消失，且悬停中队友出牌导致 `ZIndex` 永久卡死

- **定位**：
  - `Scripts/TeammateCardTray.cs` L260-L272
  - `Scripts/TeammateCardSlot.cs` L91-L107, L159-L175
- **根因**：
  1. `DetachAndAnimateExit` 调用 `_row.RemoveChild(slot)` 再 `AddChild(slot)`。`RemoveChild` 立刻触发 `slot._ExitTree()`，后者立刻把 `_cardNode` 归还对象池并置空，导致退场动画期间卡面消失。
  2. `DetachAndAnimateExit` 先把 `slot.HoverStateChanged = null`，再调用 `slot.PlayExitAndFree()`，导致 `_isHovered == true` 时 `HoverStateChanged?.Invoke(false)` 被吞掉，`_hoveredSlotCount` 泄漏，`NMultiplayerPlayerState.ZIndex = 5` 卡死并盖住下方队友的放大卡牌。
- **修复方案**：
  1. 在 `DetachAndAnimateExit(TeammateCardSlot slot)` 中：
     - **先**调用 `slot.PlayExitAndFree()`（或专门的 `slot.ClearHoverBeforeDetach()`）确保 `HoverStateChanged?.Invoke(false)` 正常触发，再将 `slot.HoverStateChanged = null`。
     - 用 `slot.Reparent(this, keepGlobalTransform: true)` 替代 `_row.RemoveChild(slot); AddChild(slot);`（Godot 4 `Reparent` 不会破坏视觉位置；或者在 `TeammateCardSlot` 中加一个 `_isReparenting` 标志跳过 `_ExitTree()` 中的 `_cardNode` 释放，仅在真正离开树/销毁时释放 `_cardNode`）。
  2. 在 `TeammateCardSlot._ExitTree()` 中确认：若 `_isReparenting == true` 则保留 `_cardNode` 和事件/动画；真正销毁（`_isReparenting == false`）时才 `QueueFreeSafely()` 归还 `_cardNode` 并调用 `NHoverTipSet.Remove(this)`。

---

### BUG-04 [P0]：`PlayerStateHitboxPatch` 延迟时序失效，悬停后 `Hitbox` 盖住药水区且拉高

- **定位**：
  - `Scripts/CardPlayReminderPatch.cs` L132-L153
  - `Scripts/TeammatePlayerStateAttachment.cs` L104-L136, L417-L435, L497-L530
- **根因**：
  1. 原版 `UpdateSelectionReticleWidth()` 使用 `Hitbox.SetDeferred(Size, new Vector2(x, base.Size.Y))`。Mod 的 Postfix 同步读取 `Hitbox.Size` 读到的是旧尺寸，判定无需修改而跳过；帧末原版的 `SetDeferred` 执行，把 `Hitbox` 撑大到整行高度并覆盖整个 `_resourceBar`。
  2. `Hitbox` 在节点树中位于 `TopInfoContainer` 之后（遮挡优先级更高），一旦 `Hitbox.Size.X` 覆盖 `_resourceBar`，药水图标完全收不到鼠标悬停/点击事件。
  3. `SelectionReticle` 使用 `anchor_bottom = 1.0`，随 `playerState.CustomMinimumSize.Y` 增高而竖向拉长。
  4. `HealthBar` 同样继承 `anchor_bottom = 1.0`，导致 `ResolveHeaderHeight()` 在 `_cardTray.Visible == false` 时测出被拉长后的高度（`~131px`）污染 `_headerHeight`。
- **修复方案**：
  1. 单独计算**原版头部信息右边界** `ResolveNativeHeaderRightEdge(playerState)`（遍历 `_topContainer` 时**排除 `_resourceBar`**），将 `Hitbox` 宽度钳制在 `_resourceBar` 左侧（或把 `_resourceBar` 从 `TopInfoContainer` 移出/置于 `Hitbox` 之后的顶层同级容器，保证药水永远位于 `Hitbox` 之上可悬停）。
  2. `ClampHitboxToHeader` 使用 `CallDeferred`（或在 Postfix 中无条件对 `Hitbox` 与 `SelectionReticle` 调用 `SetDeferred(Control.PropertyName.Size, new Vector2(clampedWidth, HeaderHeight))`），覆盖原版同一帧排队的 `SetDeferred`。
  3. 同步钳制 `_selectionReticle` 高度为 `HeaderHeight`（取消其受 `anchor_bottom = 1.0` 拉伸的影响，或改 `AnchorBottom = 0f; OffsetBottom = HeaderHeight`）。
  4. `ResolveHeaderHeight()` 不要读取会随父节点拉伸的 `_healthBar.Size.Y`，改为读取 `_healthBar.HpBarContainer` 的实际底边（固定高 `15~16px`）或固定以非战斗初始 `_baseMinSize.Y`（`64f`）为准。

---

### BUG-05 [P1]：4 人实时并发出牌导致出牌提醒同回合反复多次拦截

- **定位**：
  - `Scripts/CardPlayReminderPatch.cs` L17-L44, L61-L125
  - `Scripts/DebuffAnalyzer.cs` L164-L251, L290-L305
- **根因**：
  1. `ReminderTurnState` 用所有 3 名队友的 `NetId:PowerIds` 拼接字符串做精确相等比对。4 人局中另外 3 名队友随时出牌/耗能/抽牌，`signature` 在你被拦截后 1 秒内就会变化，导致你“再次打出同一张牌”时又被反复拦截。
  2. 默认 `ReminderTriggerScope = "all"`，且中毒/灾厄等 Debuff 永不跳过，导致 4 人队里有猎手或亡灵契师时，本地玩家每回合打防御/过牌等非攻击牌也会被拦。
- **修复方案**：
  1. 改进 `ReminderTurnState` 去重策略：
     - 记录本回合已提醒过的 `(teammateNetId, powerId)` 集合（而非拼接全队字符串精确匹配）：**只有当出现本回合尚未提醒过的新 `(teammate, powerId)` 时才再次弹窗**；队友用掉或消耗能量导致集合缩小时，绝不再弹。
     - 额外支持“刚刚被拦截的同一张 `CardModel` 实例在紧接着的再次打出时直接放行”（确保文案“再次打出将直接生效”严格成立）。
  2. 当 `ReminderTriggerScope == "all"` 时，对纯防御/纯过牌等 `TargetType == Self / None / AnyAlly / AllAllies` 的非伤害牌，至少在默认逻辑中避免因为队友持有“易伤”这类仅影响受击伤害的减益而拦截（或将默认 `ReminderTriggerScope` 调整为 `"attack"`，或按 Debuff 类型与所出卡牌相关性过滤）。

---

### BUG-06 [P1]：`CombatStateChanged` 刷新风暴导致药水提示闪断、动画中断与 4 人卡顿

- **定位**：
  - `Scripts/TeammatePlayerStateAttachment.cs` L274-L282, L321-L352
  - `Scripts/TeammateResourceBar.cs` L181-L199, L403-L448
  - `Scripts/TeammateCardSlot.cs` L256-L409
- **根因**：
  1. 任意玩家/敌人状态变更都会触发 4 个 `TeammatePlayerStateAttachment.PerformDeferredRefresh()`。
  2. L330 每次都调用 `_resourceBar?.RefreshAll()` → `RefreshPotions()` → `ClearPotionNodes()`，把所有队友的药水节点销毁重建，直接干掉正在显示的药水 HoverTip 和正在播放的 1.0 秒药水滑入动画。
  3. L349 `UpdateCards()` 已经刷新了所有槽位的 `UpdateVisuals` + `ApplyCardHighlightAndState`，紧接着 L350 又调用 `_cardTray?.RefreshCardVisuals()` 在同一帧把 15~30 张卡牌全部重刷第二遍，并反复销毁重建角标与重启 `_pulseTween`。
- **修复方案**：
  1. `PerformDeferredRefresh()` 中移除 `_resourceBar?.RefreshAll()`（仅在 `Bind`、`OnSettingsChanged` 和同步事件时刷新资源栏）。
  2. `TeammateResourceBar.RefreshPotions()` 改为按 `PotionModel` 引用做增量 diff（复用已有药水节点，只对新增药水创建节点并播滑入动画，只移除消失的药水），不要全删全建。
  3. `TeammatePlayerStateAttachment.PerformDeferredRefresh()` 中去掉 `UpdateCards()` 之后冗余的 `_cardTray?.RefreshCardVisuals()` 调用。
  4. `TeammateCardSlot.ApplyCardHighlightAndState()` 缓存上一次的 `(hasDebuff, primaryColor, isPlayable, debuffKeySignature)`：状态未变化时**不重建角标、不重启 `_pulseTween`**。

---

### BUG-07 [P1]：4 人纵向空间溢出重叠战斗区/底部手牌，且表头变宽后托盘未重算牌距

- **定位**：
  - `Scripts/TeammatePlayerStateAttachment.cs` L227-L242, L348-L376, L393-L415
  - `Scripts/TeammateCardTray.cs` L203-L231
- **根因**：
  1. 4 人战斗 + 2~3 行遗物时，玩家列表起点 `Y ≈ 218~286px`，3 名队友行高按 `CardScale = 26%~42%` 合计 `442~770px`，底部可达 `Y = 728~1056px`，与 2×2 布局的 4 名角色及底部能量球（`Y = 828px`）/本地手牌区重叠。
  2. `OnTopContainerResized` / `OnResourceBarWidthChanged` 仅移动 `_cardTray.Position.X`（且带 0.18s tween），未重算 `ComputeSingleRowGap`，并且 `UpdateCards` 计算 `availableWidth` 时读的是 tween 中间帧的旧 `GlobalPosition.X`，导致队友图标/药水变宽后最右侧卡牌被挤出屏幕。
- **修复方案**：
  1. 在 `TeammateCardTray.ComputeSingleRowGap` 中接收显式的 `targetTrayLocalX`（或用目标全局 X 计算 `availableWidth`），而非读取可能正在 tween 的 `GlobalPosition.X`；在 `OnTopContainerResized` / `OnResourceBarWidthChanged` 触发位置变更时同步重算牌距。
  2. 针对 4 人局（`playerCount >= 4`），可按可用视口高度（`viewportHeight - containerTopY - bottomSafeArea`）动态计算每行最大允许缩放上限（或自动压缩行间额外 padding），防止 4 号位撞进底部手牌/能量球区域。

---

### BUG-08 [P2]：队友可打出判断遗漏 `CanPlay()`、掉线队友、0 能量 X 费牌、阵亡队友与额外回合

- **定位**：
  - `Scripts/DebuffAnalyzer.cs` L164-L288
  - `Scripts/TeammatePlayerStateAttachment.cs` L332-L340
  - `Scripts/TeammateCardSlot.cs` L431-L451
- **修复方案**：
  1. `DebuffAnalyzer.IsCardLikelyPlayableByTeammate` 改为直接调用 `card.CanPlay()`（与 `TeammateCardSlot.EvaluatePlayableByOwner` 保持一致），同时特判 X 费牌：若 `card.EnergyCost.CostsX && !card.IsUpgraded && pcs.Energy <= 0`（如 0 能量未升级萎靡），视为无有效减益输出而不提醒。
  2. `CollectTeammateDebuffs` 与 `EvaluatePlayableByOwner` 增加掉线检测：若 `RunManager.Instance?.RunLobby is { } lobby && !lobby.PlayerIds.Contains(teammate.NetId)`，视为当前不可操作。
  3. `PerformDeferredRefresh` 中若 `!_player.Creature.IsAlive`，隐藏该阵亡队友的手牌托盘并恢复行高为 `_baseMinSize.Y`，为存活队友腾出纵向空间。
  4. `ReminderTurnState` 结合 `owner.PlayerCombatState?.TurnNumber` 一起判定回合（处理单人额外回合 `RoundNumber` 不变的情况）。

---

### BUG-09 [P2]：`ResolvePlayerInfoRightEdge` 的 `< 640f` 截断导致高血量/长昵称/多药水重叠

- **定位**：
  - `Scripts/TeammatePlayerStateAttachment.cs` L446-L495
  - `Scripts/TeammateResourceBar.cs` L25, L67-L76, L205-L217
- **修复方案**：
  1. 放宽或基于视口宽度动态计算 `ResolvePlayerInfoRightEdge` 的合理上限（例如 `visibleRect.Size.X * 0.5f` 而非硬编码 `640f`），并对单节点异常宽值做钳制而非直接丢弃回退。
  2. `TeammateResourceBar` 的 `GoldAreaFixedWidth` 适当加宽（如 `76~80f`）或监听 `_goldLabel` 宽度变化后延迟触发 `LayoutWidthChanged`，避免 4 位数金币（`>= 1000`）撑出框外。

---

### BUG-10 [P2]：提醒弹窗长昵称/多 Debuff 不换行、缩放轴心偏左上、未拦截快捷键与手柄

- **定位**：
  - `Scripts/PlayCardDebuffReminder.cs` L65-L82, L94-L113, L221-L270
- **修复方案**：
  1. 弹窗内对 `playerLabel` 设定 `CustomMinimumSize` / `TextOverrunBehavior = TrimEllipsis` 最大宽度限制，Debuff 胶囊容器改用 `HFlowContainer`（设定最大宽度）自动换行。
  2. `_Ready()` 中延迟一帧或用 `GetCombinedMinimumSize()` 设置 `_cardPanel.PivotOffset = _cardPanel.Size * 0.5f`，使入场缩放居中。
  3. `_Input` 中补充手柄确认/取消输入（`MegaInput.select` / `MegaInput.cancel`）关闭弹窗，并在弹窗激活期间（含 120ms 保护期内）吞掉所有按键与点击事件（`SetInputAsHandled()`），防止数字快捷键 `1-9` 或结束回合键 `E` 穿透。

---

### BUG-11 [P2]：断线重连/状态同步后队友药水栏不同步

- **定位**：
  - `Scripts/TeammateResourceBar.cs` L225-L276
- **修复方案**：
  - 订阅 `RunManager.Instance?.RunLobby?.PlayerRejoined`（或房间切换 / 回合开始事件），当对应 `Player.NetId` 重连同步时调用 `RefreshPotions(animateNewPotions: false)` 与 `RefreshGold(animate: false)` 同步最新状态。

---

## 四、建议修复顺序与验证方式

1. **第一批（先解决 P0 交互破坏）**：BUG-01（HoverTip 双重偏移）→ BUG-03（退场空卡与 ZIndex 泄漏）→ BUG-04（Hitbox 覆盖药水）→ BUG-02（地图/弹窗/详情页穿透遮挡）。
2. **第二批（解决 P1 4 人高频体验问题）**：BUG-06（刷新风暴与药水闪断）→ BUG-05（4 人反复拦截）→ BUG-07（4 人纵向溢出与牌距重算）。
3. **第三批（P2 边界加固）**：BUG-08 → BUG-09 → BUG-10 → BUG-11。
4. **编译命令**（注意在沙箱外执行或确保可访问 NuGet 配置与本地 SDK）：
   ```powershell
   .\build.ps1 -Configuration Release -Package
   ```
5. **4 人联机重点验收清单**：
   - [ ] 悬停 1/2/3/4 号位任意队友的卡牌和药水，提示框均紧贴目标且不超出屏幕边缘；
   - [ ] 战斗中打开地图、抽/弃牌堆、暂停设置、选牌弹窗、点击队友查看详情页时，3 排队友手牌完全不遮挡、不吞点击、不弹幽灵提示；
   - [ ] 悬停队友某张牌期间该队友打出此牌，退场动画可见卡面淡出，且之后悬停下方队友卡牌不会被上方行盖住；
   - [ ] 悬停队友名牌后再移到药水图标，药水 Tooltip 正常弹出；战斗中队友高频出牌时，药水 Tooltip 不闪断、新药水 1 秒滑入动画完整播放；
   - [ ] 4 人局中 3 名队友同时持有 Debuff 且并行出牌时，本地玩家被拦截一次后再次出牌可直接生效，不会连续被拦；
   - [ ] 队友阵亡、掉线、重连、持有 0 能量萎靡、高血量/长 ID/多药水/4 位数金币、中后期 2~3 行遗物 + 36%~42% 缩放下均无明显重叠或误报。
