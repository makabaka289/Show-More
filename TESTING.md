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
3. 自动在选人界面就绪开局，执行 `TC-01` ~ `TC-35` 全部实机断言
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
- 主机输入 `card ANGER`，队友输入 `card ONE_FOR_ALL`。主机分别悬停刚加入的零费攻击牌和队友托盘里的「一心化万」，两次都应看到队友的「一心化万」亮金边、自己的「愤怒」亮蓝边。关闭「悬停时预览卡牌配合」后再试一次，原有放大效果应保留。
- 重新开启配合预览，关闭悬停放大，把「放大与配合预览延迟」改为 0.8 秒。重复上一步，检查关键词提示即时出现，双方描边与配合说明均在延迟后出现。快速划过队友牌时应保持小图，且不会留下配合说明。
- 开启悬停放大，在主机没有中毒配合牌时让队友输入 `card DEADLY_POISON`。将卡牌缩放从 18% 改为 42%，分别悬停「致命毒药」。检查两次放大后的牌面高度是否一致，以及右边空间足够时中毒说明是否在牌右侧。
- 把延迟设为 0，在队友的「一心化万」和自己的「愤怒」间快速切换。观察「一心化万」缩回时的金色描边，以及首次悬停时关键词提示是否从右边跳到左边。让队友打出靠左的另一张牌，观察当前悬停牌的位置变化和预览避让。
- 在 1280×720 和 1920×1080 两种窗口尺寸下分别悬停队友手牌。前者的放大牌面目标高度为 270 个实际像素，后者为 324 个实际像素。实际渲染尺寸以报告中的 `pixels` 为准。
- 主机输入 `card FEAR`，队友输入 `card DISMANTLE`。选择还没有易伤的敌人做测试。无论悬停哪张牌，主机的 `FEAR` 都应亮金边、队友的「拆卸」亮蓝边。移开鼠标时，两侧应同时恢复常态。
- `afflict ENTANGLED 1 0` / `afflict BOUND 1 1` / `afflict HEXED 1 2`（给手牌上敌方异常）

---

## 2. 隔离原则（零侵入正常游玩）

- 默认构建和 `-Interactive` 手动联机构建都排除 [CardReminderTestHarness.cs](Scripts/Testing/CardReminderTestHarness.cs)。
- 自动化测试通过 `-IncludeTestHarness` 编译探针。探针只在启动参数包含 `--cardreminder-test=<输出目录>` 时注册。
- 主机探针在内存中应用设置绑定的默认值，避免自定义缩放和首次确认干扰断言。各持久化用例结束时还原原文件，套件结束时恢复原绑定值。
- 所有测试产物写入 `test-artifacts/`（已在 `.gitignore` 忽略）。

---

## 3. 标准回归用例矩阵（TC-01 ~ TC-35）

两场战斗均等待所有实例进入出牌阶段，并关闭测试账号的战斗教程弹窗，保留教程进度。首场战斗结束后，探针等待所有实例打开战后奖励界面再切换到商店，以免较慢的客户端跳过奖励编号分配。

游戏 v0.115.0 和 RitsuLib 0.6.27 的回归基线包含以下 35 项实机用例。TC-24、TC-18、TC-21 和 TC-28 至 TC-33 复用 TC-16 第二场战斗的双方手牌，先测量静止时的布局，再检查悬停预览。TC-34 在第一场战斗的 TC-09 后使用已获取的药水。TC-19 复用 TC-15 第一场战斗的零能量状态。TC-35 和 TC-22 分别复用 TC-20 的移除调制与易伤组合。TC-23 验证双色描边与选目标清理。TC-25 至 TC-27 随后用 `remove_card` 替换已验证的测试牌，检查每名队友的实际手牌。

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
| **TC-09** | 手牌悬停延迟与取消 | 用真实联机手牌槽的鼠标信号模拟短暂和持续悬停 | 默认设置保持小图，提前离开或进入选目标时取消。持续停留后按 TC-30 的目标高度计算倍率，误差不超过 0.01。基础上限 7 倍，小窗按实际渲染比例补偿。通过设置滑条改为 0.9 秒后按新延迟触发，并写入全局配置。 | 悬停放大 |
| **TC-10** | 游戏语言与英文回退 | 通过原生本地化管理器切换简中、繁中、英语及法语 | 设置与提醒词条随语言变化，法语环境使用英文词条、数值格式和游戏减益名称。旧配置载入后默认使用轻提示，延迟默认 0.5 秒。 | 本地化和配置兼容 |
| **TC-11** | 可选确认及过期机会清理 | 开启首次确认，打出攻击牌后使用原生调试命令给目标施加易伤 | 第一次出牌被可选的确认弹窗暂停，目标获得易伤后对应条目自动消失，再次打牌直接通过。 | 可选确认及提醒生命周期 |
| **TC-12** | 局内非战斗设置菜单可用性（`RunPause`） | 初始房间中打开局内 `NSettingsScreen` 并进入 `RitsuModSettingsSubmenu` | `ModSettingsHostSurfaceResolver.ResolveCurrent() == RunPause`。`RitsuLibModSettings` 入口可见，ShowMore 设置页可见且可编辑。全部 10 项设置正常渲染并截屏。 | 局内设置可用性 |
| **TC-13** | 局内战斗设置菜单可用性与遮挡守卫（`CombatPause`） | 战斗进行中打开局内 `NSettingsScreen` 并进入 `RitsuModSettingsSubmenu` | `ModSettingsHostSurfaceResolver.ResolveCurrent() == CombatPause`。ShowMore 设置页可见且可编辑，全部 10 项设置正常渲染。打开期间队友手牌托盘自动隐藏，关闭后恢复。 | 战斗中设置可用性 |
| **TC-14** | 局内显示设置实时生效与持久化 | 战斗中修改 `show_gold_potions`、`show_teammate_cards`、`show_own_cards`、`card_scale`、`hover_zoom` 和 `show_combo_preview` | 全部 10 项绑定支持恢复默认。金币药水开关联动托盘位置，自己和队友的手牌可独立显隐。缩放实时改变卡槽尺寸，越界钳制到 `18..42` 并写入 `settings.json`。关闭悬停放大后牌面保持原尺寸。配合预览可独立关闭并落盘，恢复默认时重新开启，放大仍关闭。预览开关只通知 `SettingsArea.Hover`。 | 显示设置实时生效 |
| **TC-15** | 局内提醒设置实时生效与持久化 | 战斗中依次通过已注册绑定修改 `trigger_scope`（`none`/`attack`/`skill`/`all`）、`only_playable_debuffs`（队友持有 1 费双效牌 `ENRAPTURE` 并打出 3 费牌将能量耗尽为 0，双人用 `ENSEMBLE`，三至四人用 `DEMON_FORM` 避免互相减费）并落盘校验 | `none` 模式关闭提醒且立即关闭已显示提示；`attack` 模式跳过防御牌、攻击牌正常提醒；`skill` 模式跳过攻击牌、技能格挡牌正常提醒；`all` 模式全触发；`only_playable_debuffs` 在所有队友均为 0 能量且无法打出 `ENRAPTURE` 时精确控制提醒与否，全部持久化到 `settings.json` | 提醒设置实时生效 |
| **TC-16** | 通用协同提醒与跟踪虚弱联动 | 第 2 场战斗等待所有客户端进入出牌阶段后，验证 9 张协同牌图标解析、队友手牌同步 `DEADLY_POISON` / `NEUTRALIZE` / `CONCOCT` / `ONE_FOR_ALL` / `ENRAPTURE`，并动态施加 `TRACKING_POWER` | 普通毒卡不显示中毒图标也不触发提醒；`调制` 使用官方中毒图标；`一心化万` 仅在 0 费非 X 攻击触发；`欣喜若狂` 手牌显示双角标且攻击触发活力/格挡触发拉伸；无跟踪时 `中和` 不显示虚弱角标且不提醒，施加 `TRACKING_POWER` 后立即高亮并激活虚弱提醒；弹窗为纯图标行布局无固定顶部标题 | 通用协同框架 |
| **TC-17** | v0.115.0 卡牌类型与费用联动 | 第二场战斗中向主机手牌加入 `FEAR` 和 `DEATH_MARCH`，队友持有 `ONE_FOR_ALL` | `FEAR` 识别为单体易伤技能，只通过技能范围筛选。`DEATH_MARCH` 识别为 0 费非 X 攻击，能触发队友「一心化万」提醒。 | 版本兼容 |
| **TC-18** | 双向悬停配合预览与配合牌识别 | 主机通过原版悬停追踪器选中 `ANGER`，再向队友托盘的 `ONE_FOR_ALL` 卡槽发送鼠标进入信号。分别移出并在关闭配合预览后重试。同时检查六张原版卡牌模型。 | 两个方向均显示双方牌名和零费攻击配合说明，面板忽略鼠标输入，移出后消失。关闭预览后两个方向均不显示。检查 `12_combo_local.png` 和 `13_combo_teammate.png`。`FADE`、`UNDERWORLD`、`IMITATION_LEARNING` 分别使用敏捷、灾厄、模仿学习的官方图标。`DISMANTLE`、`BULLY`、`MOLTEN_FIST` 均不会被识别为易伤来源。 | 出牌前配合预览与误报 |
| **TC-19** | 补能配合与悬停中实时失效 | 队友耗尽能量后，主机悬停 `BELIEVE_IN_YOU`。保持悬停，给队友恢复能量。 | 1 费的 `ENRAPTURE` 可被 2 点补给解锁。检查 `14_energy_preview.png` 的补给和缺口，确认队友能量足够时建议和双方联动描边都自动消失。 | 资源变化刷新 |
| **TC-20** | 跨手牌出牌顺序与特殊收益 | TC-17 后通过联机命令更换测试手牌，验证两个方向的匹配结果。 | 主机的 `FEAR` 先于队友的 `DISMANTLE`，队友的 `DEADLY_POISON` 先于主机的 `MIRAGE`，队友攻击先于主机的 `GANG_UP`。三种建议均需给出对应的特殊收益。 | 条件配合 |
| **TC-21** | 队友先出牌的双向联动高亮 | 使用原版手牌焦点与队友卡槽鼠标信号，分别悬停 `ANGER` 和 `ONE_FOR_ALL`，关闭配合预览后重复。 | `12_combo_local.png` 和 `13_combo_teammate.png` 中队友牌金边、自己牌蓝边，描边忽略鼠标。悬停 `ANGER` 时，每位队友手中的 `ONE_FOR_ALL`、`CONCOCT`、`ENRAPTURE` 均高亮，`DEADLY_POISON` 不亮。移出或关闭开关时没有联动描边。 | 同时存在多组匹配与设置关闭 |
| **TC-22** | 自己先出牌的双向联动高亮 | 主机分别悬停自己的 `FEAR` 与队友的 `DISMANTLE`。 | `15_combo_fear_first.png` 和 `16_combo_dismantle_second.png` 中自己的 `FEAR` 金边、队友的 `DISMANTLE` 蓝边。描边忽略鼠标，每次移出后均恢复原状。主机日志记录卡槽和描边的全局矩形。 | 高亮按出牌顺序区分 |
| **TC-23** | 同一张牌可先可后与选目标清理 | 主机悬停 `KNOCKDOWN`，随后触发原版开始选目标的信号。 | `17_combo_both_orders.png` 中队友 `ENRAPTURE` 为金边，主机 `KNOCKDOWN` 为金蓝双色，队友 `DISMANTLE` 为蓝边。文字预览同时展示击倒先手和后手的例子。开始选目标后双方联动高亮消失。 | 同一张牌既能受益也能为队友铺垫 |
| **TC-24** | 按人数缩放队友手牌 | 分别用 `-Players 2`、`-Players 3`、`-Players 4` 开局。第二场战斗的队友牌入场后，在悬停前测量所有队友行。 | 基础设置保持 26%，双人、三人、四人局实际卡槽宽度分别为 78、66、54 个逻辑像素，误差小于 0.5。每位队友的牌数与实例顺序均和手牌一致，横向单行显示。对照 `18_compact_hands.png` 和报告中的 `bounds`、`viewport`、`coverage`。占比为所有队友卡槽的外接矩形面积占视口的比例，含行间空隙，排除左侧玩家资料和底部自己的手牌。 | 多人局战斗视野 |
| **TC-25** | 队友格挡与全身撞击 | 每名队友同时持有 `LIFT`、`INTERCEPT`，主机悬停 `BODY_SLAM`。 | `19_combo_ally_block.png` 中，能给主机格挡的 `LIFT` 亮金边，`BODY_SLAM` 亮蓝边。只给出牌者格挡的 `INTERCEPT` 不亮。预览显示格挡增伤说明，移开后所有联动描边消失。 | 区分格挡的实际接收者 |
| **TC-26** | 直接中毒与灾厄来源识别 | 主机持有 `MIRAGE` 和 `TIMES_UP`，逐一检查所有队友手中的 `SNAKEBITE`、`DEATH` 和 `OBLIVION`。 | 识别 `SNAKEBITE` 的 7 层中毒与 `DEATH` 的 66 层灾厄，分别配合 `MIRAGE` 与 `TIMES_UP`。`OBLIVION` 虽有灾厄变量，但不会直接施加灾厄，不能触发该配合。三张牌都不显示常驻角标。 | 识别实际效果并排除间接来源 |
| **TC-27** | 消耗与「午夜」降费 | 主机有 11 点能量，悬停 12 费的 `MIDNIGHT`，随后队友实际打出 `SHOCKWAVE`。 | 先检查缺口为 1、出牌顺序和双方描边，截图 `20_combo_exhaust.png`。消耗结算后，「午夜」费降低且原版 `CanPlay()` 由假变真。 | 配合预测与实际结算一致 |
| **TC-28** | 关闭放大时的双向预览延迟 | 关闭悬停放大，延迟设为 0.8 秒，短暂划过队友的 `ONE_FOR_ALL`，再分别持续悬停自己的 `ANGER` 和队友的 `ONE_FOR_ALL`。 | 短暂停留只出现原版关键词提示，移开后预览不会补弹。双向悬停 0.5 秒时均没有预览或描边，1.05 秒时配合说明与双方描边均可见，牌面保持原尺寸。检查 `21_delayed_preview_no_zoom.png`。保持悬停并关闭预览后，关键词保留，面板、描边及预留宽度均清除。 | 悬停延迟一致性 |
| **TC-29** | 无配合时关键词提示不让位 | 保持配合预览开启，在主机没有中毒配合牌时悬停队友的 `DEADLY_POISON`。 | 确认配合判定为空、无说明面板及描边、预留宽度为 0。关键词文本在牌面右侧，提示框图层高于手牌。检查 `23_zoom_large_tray_no_combo.png` 中相邻卡牌没有遮住文字。 | 空预览挤走原版提示 |
| **TC-30** | 悬停按视口高度自适应放大 | 先后将手牌缩放设为 18% 和 42%，分别悬停同一张 `DEADLY_POISON`。 | 以最终截图高度 `pixels` 为准，取其 30%，低于 270 个实际像素时补足至 270，最多占截图高度的 50%。分别检查逻辑高度和实际屏幕高度，误差均小于 0.5。小图放大倍率更高，牌面与悬停范围一致，避开顶栏和屏幕边缘。对照 `22_zoom_small_tray.png` 与 `23_zoom_large_tray_no_combo.png`。 | 多人局小图可读性 |
| **TC-31** | 配合牌关键词首帧对齐 | 设定 28% 缩放、零延迟，在右侧只能容纳单独关键词的位置悬停 `ONE_FOR_ALL`。 | 鼠标进入信号返回时即预留配合面板空间，原版提示位于牌面左侧。记录信号返回时、下一帧及放大结束时的横坐标，偏差均小于 0.5。 | 提示先右后左闪跳 |
| **TC-32** | 悬停跟随手牌位置与缩放 | 保持 TC-31 的悬停状态，右移卡槽父节点 `CardRow`，再还原位置并将缩放改为 18%。 | 牌面范围及关键词跟随同一水平位移，配合面板自动移到牌下，见 `24_hover_row_shift.png`。还原后检查面板回位、关键词所在侧、牌面中心及高度。 | 手牌重排后沿用旧坐标 |
| **TC-33** | 快速换牌时缩回描边同步 | 从放大的队友 `ONE_FOR_ALL` 立即切换到自己的 `ANGER`，逐帧采样直至缩回。 | 移出瞬间及回缩过程中，描边使用的倍率与 `VisualRoot` 当前倍率误差均小于 0.01。至少一帧在缩回途中已亮金边，完成时恢复 1 倍，双方高亮顺序正确。 | 回缩描边突然变粗 |
| **TC-34** | 药水详情位于放大手牌上方 | 悬停手牌，放大后立即移到药水栏第一瓶药水。 | 原版药水提示以绝对层级 220 显示，高于放大手牌，文字位于药水栏右侧。移开后提示消失。检查 `25_potion_over_cards.png`。 | 药水说明被手牌遮住 |
| **TC-35** | 悬停卡槽销毁时清空预览 | 主机持续悬停队友的 `CONCOCT`，出现配合预览后，客户端执行 `remove_card CONCOCT`。 | 移除前能看到金色描边和配合面板。移除后等待该卡槽被释放，检查面板、全部联动描边和关键词提示均已清除。 | 失效卡槽引用与残留提示 |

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

首次运行会还原 NuGet 依赖。测试工程直接编译 Mod 的纯逻辑源码，无需安装或启动游戏和 Godot。用例覆盖旧配置与数值规范化、回合去重、提醒与配合判定、同帧战斗上下文的复用与失效、多人 HUD 的纵向缩放预算，以及悬停放大在不同视口和卡牌尺寸下的倍率限制。实机 UI 和联机同步继续用第 1 节的回归脚本验证。
