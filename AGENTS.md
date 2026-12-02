# AGENTS.md — ShowMore (`CardReminder`) 工程架构与代码约束

本文件是本仓库面向所有 AI 编程代理（Codex、Antigravity、Claude Code 等）的权威架构与开发约束。修改代码前必须先遵守本文件中的模块边界、硬不变量和验证门禁。

---

## 1. 项目概况与硬不变量

- **项目定位**：《杀戮尖塔 2》（Slay the Spire 2，Godot 4.5.1 + .NET 9 + `STS2-RitsuLib`）纯客户端多人联机辅助 Mod（`affects_gameplay: false`，队友无需安装）。
- **命名约定**：对外展示名为 **ShowMore**，但为兼容旧版存档与多平台目录，**严禁修改**以下标识：
  - 工程文件：`ShowMore.csproj`
  - 程序集与清单：`AssemblyName = CardReminder`、`Entry.ModId = "CardReminder"`、`CardReminder.json`
  - 全局配置文件：`settings.json`（`SaveScope.Global`）
- **本地私有配置**：`build.local.ps1`、`publish.local.ps1`、`CardReminder.Local.props` 等含本机路径或密钥的文件不得提交；严禁在源码中硬编码本机绝对路径。

---

## 2. 模块架构与依赖边界

本项目采用**单向分层依赖**，所有源码位于 `Scripts/`（统一命名空间 `CardReminder.Scripts`）：

```mermaid
flowchart TB
    GAME["杀戮尖塔 2 · Godot · RitsuLib"]

    subgraph MOD["ShowMore.csproj · CardReminder.dll"]
        ENTRY["Entry<br/>注册设置、补丁与节点挂载"]

        subgraph INTEGRATION["Integration · 游戏接入"]
            PATCH["CardPlayPatch / PlayerHudPatches / PlayerSyncPatch"]
            HUB["RunEventHub<br/>汇聚战斗、跑局、联机与界面事件"]
            ADAPTER["VanillaPlayerStateAdapter<br/>原版节点、边界测量与命中区钳制"]
        end

        CONFIG["Config<br/>配置、分域通知与本地化"]
        REMINDER["Reminder<br/>ReminderCoordinator → Toast / Modal"]
        RULES["Debuffs · 提醒判定<br/>规则引擎、纯判定、回合去重"]
        INSPECT["Debuffs · 卡牌识别<br/>减益、异常与图标"]
        HUD["Hud<br/>刷新协调、行挂载与缩放<br/>资源栏、手牌托盘与卡槽"]
    end

    GAME -->|加载 Mod| ENTRY
    GAME -->|出牌| PATCH
    GAME -->|原版事件| HUB
    ENTRY -->|注册补丁与事件节点| INTEGRATION
    ENTRY -->|注册设置| CONFIG
    ENTRY -->|注册队友行挂载| HUD

    PATCH -->|出牌请求| REMINDER
    HUB -->|战斗状态与界面遮挡| REMINDER
    HUB -->|跑局与 HUD 事件| HUD
    CONFIG -->|Reminder 变更| REMINDER
    CONFIG -->|Display / Scale 变更| HUD
    REMINDER -->|筛选机会与回合去重| RULES
    REMINDER -->|Modal 可见性| HUD
    RULES --> INSPECT
    HUD -->|读取卡牌减益与图标| INSPECT
    HUD -->|测量并调整原版玩家行| ADAPTER

    UNIT["独立 .NET 9 / xUnit 工程<br/>tests/CardReminder.UnitTests"]
    PROBE["实机测试探针<br/>Scripts/Testing/CardReminderTestHarness.cs"]
    UNIT -. 编译配置纯源码 .-> CONFIG
    UNIT -. 编译规则与回合追踪纯源码 .-> RULES
    UNIT -. 编译 HudCardScale .-> HUD
    ENTRY -. IncludeTestHarness=true 时注册 .-> PROBE
    PROBE -->|双人实机回归| GAME
```

### 目录职责与依赖规则

| 目录 | 核心文件 | 职责 | 严禁越界行为 |
| --- | --- | --- | --- |
| `Scripts/` | `Entry.cs` | 组合根：注册 Godot 脚本、设置、补丁、节点挂载与条件编译测试探针 | 不得写入业务逻辑、状态缓存或 UI 构建 |
| `Scripts/Config/` | `CardReminderConfig.cs`<br>`CardReminderSettings.cs`<br>`ShowMoreText.cs` | 配置模型、版本迁移、RitsuLib 设置页注册、分域通知、多语言文本 | 不得依赖 `Hud/`、`Reminder/` 或战斗状态 |
| `Scripts/Integration/` | `RunEventHub.cs`<br>`VanillaPlayerStateAdapter.cs`<br>`MultiplayerHudGuard.cs`<br>`MultiplayerPlayerInfo.cs`<br>`CardPlayPatch.cs`<br>`PlayerHudPatches.cs`<br>`PlayerSyncPatch.cs` | **唯一**允许直接耦合游戏本体私有节点路径、Harmony 补丁、全局单例事件订阅的适配层 | 补丁类只做转发，不得塞入复杂业务判定或 UI 拼装 |
| `Scripts/Debuffs/` | `DebuffCategory.cs`<br>`CardDebuffModels.cs`<br>`DebuffVisualCatalog.cs`<br>`CardDebuffInspector.cs`<br>`ReminderRuleLogic.cs`<br>`ReminderRules.cs`<br>`ReminderRuleEngine.cs`<br>`ReminderTurnTracker.cs` | 卡牌减益/异常识别、图标颜色目录、可插拔提醒规则管线、回合去重 | 不得直接创建或操作 Godot 界面节点 |
| `Scripts/Reminder/` | `ReminderCoordinator.cs`<br>`PlayCardDebuffReminder.cs` | 事件驱动的提醒调度与纯视图展示（被动轻提示 Toast / 可选确认 Modal） | 不得重新引入 `_Process` 轮询业务状态；不得绕过 `ReminderRuleEngine` 写硬编码过滤 |
| `Scripts/Hud/` | `HudCardScale.cs`<br>`TeammateHudCoordinator.cs`<br>`TeammatePlayerStateAttachment.cs`<br>`TeammateResourceBar.cs`<br>`TeammateCardTray.cs`<br>`TeammateCardSlot.cs` | 队友行批处理刷新、4 人纵向缩放预算、金币药水栏、单行手牌与悬停放大 | 不得各自直接订阅全局 `CombatManager`/`RunLobby`/`NMapScreen`/`NCapstoneContainer`/`NOverlayStack`（必须走 `RunEventHub`）；不得直接探测原版 `TopInfoContainer`/`HealthBar`/`Hitbox`（必须走 `VanillaPlayerStateAdapter`） |
| `Scripts/Testing/` | `CardReminderTestHarness.cs` | Opt-in 实机多开回归探针（`--cardreminder-test=...`） | 仅在 `CARDREMINDER_TEST` 定义时编译；**严禁**进入默认 Release 发布包 |

---

## 3. 各模块开发硬规则

### 3.1 配置、设置与本地化（`Scripts/Config/` + `Localization/`）
1. **局内全程可用**：设置页必须保持 `.WithVisibleOnHostSurfaces(ModSettingsHostSurface.All)`，严禁遗漏 `CombatPause`（确保主菜单、局内非战斗、局内战斗中全程可见且非只读）。
2. **默认值与重置**：所有新增设置项必须使用 `ModSettingsBindings.WithDefault(...)` 包装，确保 RitsuLib 的「恢复默认」可用；并在 `CardReminderConfig` 提供显式归一化方法（如 `Normalize*`）。
3. **分域通知**：修改设置时必须精准触发对应的 `CardReminderSettings.SettingsArea`（`Display` / `Scale` / `Hover` / `Reminder`），严禁让修改提醒或悬停设置触发队友手牌与资源栏重绘。
4. **配置兼容**：新增或变更配置字段时不得破坏既有 `settings.json` 反序列化，必要时递增 `SchemaVersion` 并编写迁移逻辑；默认保持非阻塞轻提示（`PauseFirstPlayOnReminder = false`）和 `0.5s` 悬停延迟。
5. **多语言同步**：任何面向玩家的文本（设置标签、描述、提示文案）**严禁硬编码中文或英文**，必须走 `ShowMoreText` 并同步更新 `Localization/eng.json`、`Localization/zhs.json`、`Localization/zht.json`（保留英文回退）。

### 3.2 原版适配与事件汇聚（`Scripts/Integration/`）
1. **单点订阅**：新增全局游戏事件（战斗、跑局、联机、模态界面、语言变更）必须统一在 `RunEventHub` 订阅并在 `_ExitTree()` 中成对反注册，避免 4 人局多实例重复订阅或退出时信号重复解绑警告。
2. **布局防回归**：
   - 金币与药水栏水平锚点必须通过 `VanillaPlayerStateAdapter` 的单调预留宽度（`_lockedResourceBarRightEdge`）计算，确保场景切换和 `LocationContainer` 淡出时金币图标 **0px 水平偏移**。
   - 测量头部高度时只能读 `HpBarContainer`，**严禁**读随 `anchor_bottom = 1.0` 拉伸的 `NHealthBar.Size.Y`。
   - `Hitbox` 和 `SelectionReticle` 高度钳制必须 `CallDeferred` 覆盖原版 `UpdateSelectionReticleWidth()` 的延迟 `SetDeferred`。

### 3.3 减益分析与提醒规则（`Scripts/Debuffs/` + `Scripts/Reminder/`）
1. **规则扩展方式**：新增提醒过滤条件（例如按敌人意图过滤虚弱、按减益类型过滤等）必须实现 `IReminderRule` 并注册到 `ReminderRuleEngine.Default`，将无游戏依赖的纯判定逻辑放入 `ReminderRuleLogic.cs` 并补齐单元测试。
2. **卡牌异常与敌方减益分离**：敌方施加在卡牌上的 `Affliction`（束缚、缠绕、感电、妖术、嗡鸣、烟雾、污秽等）在手牌上仅渲染官方图标角标（**严禁文字/汉字回退**），且必须排除出 `ReminderRuleEngine` 的出牌提醒。
3. **事件驱动与非阻塞**：
   - 活跃提醒的过期刷新由 `ReminderCoordinator` 监听 `RunEventHub` 与 `SettingsArea.Reminder` 帧末合并触发，禁止恢复定时轮询。
   - 默认被动轻提示不得拦截输入（`MouseFilter = Ignore`、`SetProcessInput(false)`），也不得隐藏队友手牌托盘；仅可选确认弹窗（`IsBlocking`）才参与 HUD 遮挡判定。

### 3.4 多人 HUD 视图（`Scripts/Hud/`）
1. **稳定节点名**：不得随意更改以下 Godot 节点名，避免破坏挂载复用和测试定位：
   - `CardReminderRunEventHub`
   - `CardReminderPlayerStateAttachment`
   - `CardReminderResourceBar`、`GoldBox/GoldIcon`、`DedicatedPotionZone/OwnedPotionsRow`
   - `CardReminderCardTray`、`CardRow`、`VisualRoot`、`DebuffBadgeColumn`
   - `CardReminderDebuffOverlay`
2. **已知 Godot / STS2 坑位红线**：
   - 弹出 `NHoverTipSet` 时必须使用 `HoverTipAlignment.None` + `tips.SetAlignment(globalRect, alignment)`，**严禁**在带对齐参数创建后再调用 `SetGlobalPosition`（会导致 3/4 号位双重偏移飞出屏幕）。
   - 药水图标入树前使用显式 TopLeft 锚点与固定 `26×26` 尺寸，**严禁**对未入树节点设 `FullRect`，且不渲染 `potion.Outline` 白色描边层。
   - 退场卡槽切换父节点必须使用 `ReparentPreservingCard`，防止触发 `_ExitTree` 提前把 `NCard` 归还对象池导致退场白板。

### 3.5 纯源码单元测试隔离（`tests/CardReminder.UnitTests/`）
以下 6 个文件被单元测试工程以 `<Compile Include ... Link="Production/..." />` 直接源码编译：
- `Scripts/Config/CardReminderConfig.cs`
- `Scripts/Debuffs/DebuffCategory.cs`
- `Scripts/Debuffs/SynergyCatalog.cs`
- `Scripts/Debuffs/ReminderRuleLogic.cs`
- `Scripts/Debuffs/ReminderTurnTracker.cs`
- `Scripts/Hud/HudCardScale.cs`

**硬规则**：上述纯源码文件（以及后续新增给单元测试链接的纯源码文件）**严禁** `using Godot;`、`using MegaCrit.Sts2.*;` 或 `using STS2RitsuLib.*;`，保证 `dotnet test` 可在无游戏环境下独立通过。

---

## 4. 构建与测试验证门禁

任何代码改动完成后，按改动范围执行以下验证；**严禁为让测试通过而删减或弱化既有断言**。

### 4.1 纯逻辑单元测试（必跑，秒级）
```powershell
dotnet test tests/CardReminder.UnitTests/CardReminder.UnitTests.csproj
```

### 4.2 正式发布构建（验证无警告且不含测试探针）
```powershell
.\build.ps1 -Configuration Release
# 打包验证（可选）：
.\build.ps1 -Configuration Release -Package
```
- 要求：**0 错误、0 警告**；
- 默认 `IncludeTestHarness=false`，正式产出的 `CardReminder.dll` 不得包含 `CardReminderTestHarness`。

### 4.3 实机联机回归测试（改动 Config / Integration / Debuffs / Reminder / Hud 时必跑）
```powershell
.\test-mp.ps1 -Clean
```
- `test-mp.ps1` 会自动以 `-IncludeTestHarness` 编译安装并拉起本地 2P 真实游戏实例，执行 `TC-01` ~ `TC-15` 全部回归用例（详见 [TESTING.md](TESTING.md)）。
- 要求：**15/15 全部 PASS**，且 `TC-06` 金币偏移 `< 0.5px`（目标 `0.00px`）。
- 若新增功能或修复新 Bug：
  - 纯逻辑变更：在 `tests/CardReminder.UnitTests/` 补充对应单元测试；
  - 涉及实机 UI/联机/设置交互：在 `Scripts/Testing/CardReminderTestHarness.cs` 递增补充 `TC-16+` 用例并同步更新 `TESTING.md`，检查 `test-artifacts/<timestamp>/screenshots/` 截图确认视觉效果。

### 4.4 常用手动联机手感验收
```powershell
.\test-mp.ps1 -Interactive -Players 2
.\test-mp.ps1 -Interactive -Players 4
```
