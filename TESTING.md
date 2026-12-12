# ShowMore 实机测试规范（标准 SOP）

本文档定义了 **ShowMore**（内部 Mod ID：`CardReminder`）的标准本地多开实机测试流程与自动化回归验收标准。  
后续每次修 Bug 或新增功能，均复用同一套脚本与用例矩阵，不再重复搭建临时测试方式。

---

## 1. 一键运行方式

### 1.1 全自动实机回归测试（默认推荐）
```powershell
.\test-mp.ps1
```
脚本会自动完成：
1. 编译带测试探针的 Release 并安装到游戏 `mods\CardReminder`。使用 `-SkipBuild` 时，需已安装带测试探针的构建。
2. 本地免 Steam 启动 2 个真实游戏实例（Host + Client，通过本地 ENet `127.0.0.1:33771` 联机，可用 `-Players 3` / `-Players 4` 扩展至 3/4 人）
3. 自动在选人界面就绪开局，执行 `TC-01` ~ `TC-17` 全部实机断言
4. 在每个关键节点截取真实游戏画面 PNG，输出结构化报告：
   - `test-artifacts/<timestamp>/report.md`（人类可读摘要）
   - `test-artifacts/<timestamp>/report.json`（机器可读详细测量数据）
   - `test-artifacts/<timestamp>/screenshots/*.png`（关键帧实机截图）
5. 测完自动关闭测试窗口，控制台打印汇总表并返回退出码（`0` = 全部通过，`1` = 存在失败或超时）。

### 1.2 手动交互联机测试（用于目测手感、悬停动画、4 人排布等）
```powershell
.\test-mp.ps1 -Interactive -Players 2
# 或 4 人测试：
.\test-mp.ps1 -Interactive -Players 4
```
启动后会并排打开多开窗口（免 Steam），可在游戏内按 `` ` `` 打开原版 `DevConsole` 手动输入联机命令验证：
- `potion FIRE_POTION` / `potion BLOCK_POTION`（获取药水）
- `gold 123`（修改金币）
- `room MONSTER` / `room SHOP` / `room EVENT`（切换场景）
- `card SHOCKWAVE` / `card BASH` / `card NEUTRALIZE`（向手牌添加减益牌）
- `afflict ENTANGLED 1 0` / `afflict BOUND 1 1` / `afflict HEXED 1 2`（给手牌上敌方异常）

---

## 2. 隔离原则（零侵入正常游玩）

- 默认构建和 `-Interactive` 手动联机构建都排除 [CardReminderTestHarness.cs](Scripts/Testing/CardReminderTestHarness.cs)。
- 自动化测试通过 `-IncludeTestHarness` 编译探针。探针只在启动参数包含 `--cardreminder-test=<输出目录>` 时注册。
- 主机探针在内存中应用设置绑定的默认值，避免自定义缩放和首次确认干扰断言。各持久化用例结束时还原原文件，套件结束时恢复原绑定值。
- 所有测试产物写入 `test-artifacts/`（已在 `.gitignore` 忽略）。

---

## 3. 标准回归用例矩阵（TC-01 ~ TC-17）

两场战斗均等待所有实例进入出牌阶段，并关闭测试账号的战斗教程弹窗，保留教程进度。首场战斗结束后，探针等待所有实例打开战后奖励界面再切换到商店，以免较慢的客户端跳过奖励编号分配。

游戏 v0.115.0 和 RitsuLib 0.6.19 的回归基线包含以下 17 项实机用例（新增功能按编号递增 `TC-18+`）：

| 编号 | 测试项 | 触发方式（真实联机） | 自动断言 + 截图验收标准 | 对应问题 |
| --- | --- | --- | --- | --- |
| **TC-01** | Mod 加载与多人 UI 挂载 | 2P 自动联机进局 | Host 为远端队友正确挂载 `TeammateResourceBar` 与 `TeammateCardTray`；本地玩家自身不显示 `TeammateResourceBar` | 基础可用性 |
| **TC-02** | 新加入药水尺寸正常（跨房间前后一致） | Client 执行 `potion FIRE_POTION`、`potion BLOCK_POTION`，等待 1.0s 下落动画完成后测量；再切换房间（`room SHOP` → `room MONSTER`）后二次测量 | 下落动画中/结束后及换房后：`holder.Size`、`visual.Size`、`image.Size` 均为 `26×26`（误差 `<= 0.5px`），`visual.Scale == (1,1)`，不出现异常放大 | Bug #1 |
| **TC-03** | 药水无白边 | 检查已渲染药水节点树 + 截图 | 每个药水 `visual` 仅含 **1** 个 `TextureRect`（`potion.Image`），无 `Outline` 白边层；截图目视无白色描边 | Bug #2 |
| **TC-04** | 敌方给卡牌上的 Debuff 全用 Icon、无汉字 | 战斗中 Client 对手牌施加多种敌方异常（`afflict BOUND/ENTANGLED/GALVANIZED/HEXED/RINGING/SMOG/TAINTED`） | 所有异常卡牌均在 `DebuffBadgeColumn` 中渲染非空 `TextureRect` 图标，**`Label` 数量为 0**（杜绝汉字）；且 `CollectTeammateDebuffs` 不因卡牌自身异常产生误提醒 | Bug #3 |
| **TC-05** | 卡牌 Debuff 角标竖直排列 | Client 生成 `SHOCKWAVE`（易伤+虚弱）并对其施加 `afflict ENTANGLED`（3 个 Debuff） | `DebuffBadgeColumn` 为 `VBoxContainer`；角标数量 `>= 2`；相邻角标满足 `badge[i+1].GlobalPosition.Y > badge[i].GlobalPosition.Y` 且 `|ΔX| <= 1px`（严格竖直排布，不遮挡牌名/费用） | Bug #4 |
| **TC-06** | 场景切换时金币 Icon 水平零偏移 | 持续采样 `goldIcon.GlobalPosition.X` 与 `_resourceBar.Position.X`：初始房间 → Client 开关地图（触发 `LocationContainer` 显隐与 0.4s 淡出）→ `room MONSTER` 进战（含 0s/0.2s/0.6s/1.2s）→ `gold 123` → `room SHOP` → 再次 `room MONSTER` | 全程所有采样点 `max(X) - min(X) < 0.5px`，**零像素左移/抖动** | Bug #5 |
| **TC-07** | 非阻塞提醒与回合去重 | 队友持有可打出的 `SHOCKWAVE` 时，Host 连续打出两张攻击牌 | 首张及后续攻击通过。提示显示队友名称，界面不接收输入，手牌托盘保持可见。同一机会在本回合内不会再次提示。 | 轻提示 |
| **TC-08** | 模态界面遮挡守卫 | 战斗中 Host 打开和关闭地图 `NMapScreen` | 打开地图时 `_cardTray.Visible == false` 且 `IsObscured == true`，关地图后恢复可见 | 4P 遮挡修复回归 |
| **TC-09** | 手牌悬停延迟与取消 | 用真实联机手牌槽的鼠标信号模拟短暂和持续悬停 | 默认设置保持小图，提前离开或进入选目标时取消，持续停留放大 3 倍。通过设置滑条改为 0.9 秒后按新延迟触发，并写入全局配置。 | 悬停放大 |
| **TC-10** | 游戏语言与英文回退 | 通过原生本地化管理器切换简中、繁中、英语及法语 | 设置与提醒词条随语言变化，法语环境使用英文词条、数值格式和游戏减益名称。旧配置载入后默认使用轻提示，延迟默认 0.5 秒。 | 本地化和配置兼容 |
| **TC-11** | 可选确认及过期机会清理 | 开启首次确认，打出攻击牌后使用原生调试命令给目标施加易伤 | 第一次出牌被可选的确认弹窗暂停，目标获得易伤后对应条目自动消失，再次打牌直接通过。 | 可选确认及提醒生命周期 |
| **TC-12** | 局内非战斗设置菜单可用性（`RunPause`） | 初始房间中打开局内 `NSettingsScreen` 并进入 `RitsuModSettingsSubmenu` | `ModSettingsHostSurfaceResolver.ResolveCurrent() == RunPause`；`RitsuLibModSettings` 入口可见；ShowMore 设置页可见且非只读；全部 9 项设置词条与交互控件正常渲染并截屏 | 局内设置可用性 |
| **TC-13** | 局内战斗设置菜单可用性与遮挡守卫（`CombatPause`） | 战斗进行中打开局内 `NSettingsScreen` 并进入 `RitsuModSettingsSubmenu` | `ModSettingsHostSurfaceResolver.ResolveCurrent() == CombatPause`；ShowMore 设置页在战斗中同样可见且可编辑（修复缺失 `CombatPause` 导致设置消失问题）；全部 9 项设置正常渲染；打开期间队友手牌托盘自动隐藏不穿透，关闭后恢复 | 战斗中设置可用性 |
| **TC-14** | 局内显示设置实时生效与持久化 | 战斗中依次通过已注册绑定修改 `show_gold_potions`、`show_teammate_cards`、`show_own_cards`、`card_scale`、`hover_zoom` 并落盘校验 | 全部 9 项绑定支持默认值重置；金币/药水开关即时显隐并联动托盘位置；自己手牌可独立于队友手牌显示；缩放比例实时改变卡槽尺寸、越界钳制 `18..42` 且写入 `settings.json`；关闭悬停放大后不再触发 3 倍放大 | 显示设置实时生效 |
| **TC-15** | 局内提醒设置实时生效与持久化 | 战斗中依次通过已注册绑定修改 `trigger_scope`（`none`/`attack`/`skill`/`all`）、`only_playable_debuffs`（队友持有 1 费双效牌 `ENRAPTURE` 并打出 3 费牌将能量耗尽为 0，双人用 `ENSEMBLE`，三至四人用 `DEMON_FORM` 避免互相减费）并落盘校验 | `none` 模式关闭提醒且立即关闭已显示提示；`attack` 模式跳过防御牌、攻击牌正常提醒；`skill` 模式跳过攻击牌、技能格挡牌正常提醒；`all` 模式全触发；`only_playable_debuffs` 在所有队友均为 0 能量且无法打出 `ENRAPTURE` 时精确控制提醒与否，全部持久化到 `settings.json` | 提醒设置实时生效 |
| **TC-16** | 通用协同提醒与跟踪虚弱联动 | 第 2 场战斗等待所有客户端进入出牌阶段后，验证 9 张协同牌图标解析、队友手牌同步 `DEADLY_POISON` / `NEUTRALIZE` / `CONCOCT` / `ONE_FOR_ALL` / `ENRAPTURE`，并动态施加 `TRACKING_POWER` | 普通毒卡不显示中毒图标也不触发提醒；`调制` 使用官方中毒图标；`一心化万` 仅在 0 费非 X 攻击触发；`欣喜若狂` 手牌显示双角标且攻击触发活力/格挡触发拉伸；无跟踪时 `中和` 不显示虚弱角标且不提醒，施加 `TRACKING_POWER` 后立即高亮并激活虚弱提醒；弹窗为纯图标行布局无固定顶部标题 | 通用协同框架 |
| **TC-17** | v0.115.0 卡牌类型与费用联动 | 第二场战斗中向主机手牌加入 `FEAR` 和 `DEATH_MARCH`，队友持有 `ONE_FOR_ALL` | `FEAR` 识别为单体易伤技能，只通过技能范围筛选。`DEATH_MARCH` 识别为 0 费非 X 攻击，能触发队友「一心化万」提醒。 | 版本兼容 |

---

## 4. 新增测试的扩展约定

- **新增 Bug 回归**：在 [CardReminderTestHarness.cs](Scripts/Testing/CardReminderTestHarness.cs) 中追加 `TC-XX` 断言步骤，并同步补充上表。
- **保留证据**：测试完成后请检查 `test-artifacts/<timestamp>/screenshots/` 关键截图确认视觉细节（尤其是药水边缘、竖直 Debuff 图标清晰度、金币位置与弹窗样式）。

---

## 5. 纯逻辑单元测试运行方式（dotnet test）

安装 .NET 9 SDK 后，在仓库根目录运行以下命令。

```powershell
dotnet test tests/CardReminder.UnitTests/CardReminder.UnitTests.csproj
```

首次运行会还原 NuGet 依赖。测试工程直接编译 Mod 的纯逻辑源码，无需安装或启动游戏和 Godot。用例覆盖旧配置与数值规范化、回合去重、提醒判定、多人 HUD 的纵向缩放预算。实机 UI 和联机同步继续用第 1 节的回归脚本验证。
