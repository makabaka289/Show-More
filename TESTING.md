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
1. 编译 Release 并安装到游戏 `mods\CardReminder`（可用 `-SkipBuild` 跳过）
2. 本地免 Steam 启动 2 个真实游戏实例（Host + Client，通过本地 ENet `127.0.0.1:33771` 联机，可用 `-Players 3` / `-Players 4` 扩展至 3/4 人）
3. 自动在选人界面就绪开局，依次执行 `TC-01` ~ `TC-08` 全部实机断言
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

- 实机测试探针 [CardReminderTestHarness.cs](Scripts/CardReminderTestHarness.cs) **仅**在启动参数包含 `--cardreminder-test=<输出目录>` 时激活。
- 玩家正常从 Steam 启动游戏时，探针在 `Entry.Init()` 中仅做一次 CLI 参数检查即直接返回，**不注册任何节点、Hook 或定时器**，零性能开销。
- 所有测试产物写入 `test-artifacts/`（已在 `.gitignore` 忽略）。

---

## 3. 标准回归用例矩阵（TC-01 ~ TC-08）

每次迭代至少应通过以下 8 项实机用例（新增功能按编号递增 `TC-09+`）：

| 编号 | 测试项 | 触发方式（真实联机） | 自动断言 + 截图验收标准 | 对应问题 |
| --- | --- | --- | --- | --- |
| **TC-01** | Mod 加载与多人 UI 挂载 | 2P 自动联机进局 | Host 为远端队友正确挂载 `TeammateResourceBar` 与 `TeammateCardTray`；本地玩家自身不显示 `TeammateResourceBar` | 基础可用性 |
| **TC-02** | 新加入药水尺寸正常（跨房间前后一致） | Client 执行 `potion FIRE_POTION`、`potion BLOCK_POTION`，等待 1.0s 下落动画完成后测量；再切换房间（`room SHOP` → `room MONSTER`）后二次测量 | 下落动画中/结束后及换房后：`holder.Size`、`visual.Size`、`image.Size` 均为 `26×26`（误差 `<= 0.5px`），`visual.Scale == (1,1)`，不出现异常放大 | Bug #1 |
| **TC-03** | 药水无白边 | 检查已渲染药水节点树 + 截图 | 每个药水 `visual` 仅含 **1** 个 `TextureRect`（`potion.Image`），无 `Outline` 白边层；截图目视无白色描边 | Bug #2 |
| **TC-04** | 敌方给卡牌上的 Debuff 全用 Icon、无汉字 | 战斗中 Client 对手牌施加多种敌方异常（`afflict BOUND/ENTANGLED/GALVANIZED/HEXED/RINGING/SMOG/TAINTED`） | 所有异常卡牌均在 `DebuffBadgeColumn` 中渲染非空 `TextureRect` 图标，**`Label` 数量为 0**（杜绝汉字）；且 `CollectTeammateDebuffs` 不因卡牌自身异常产生误提醒 | Bug #3 |
| **TC-05** | 卡牌 Debuff 角标竖直排列 | Client 生成 `SHOCKWAVE`（易伤+虚弱）并对其施加 `afflict ENTANGLED`（3 个 Debuff） | `DebuffBadgeColumn` 为 `VBoxContainer`；角标数量 `>= 2`；相邻角标满足 `badge[i+1].GlobalPosition.Y > badge[i].GlobalPosition.Y` 且 `|ΔX| <= 1px`（严格竖直排布，不遮挡牌名/费用） | Bug #4 |
| **TC-06** | 场景切换时金币 Icon 水平零偏移 | 持续采样 `goldIcon.GlobalPosition.X` 与 `_resourceBar.Position.X`：初始房间 → Client 开关地图（触发 `LocationContainer` 显隐与 0.4s 淡出）→ `room MONSTER` 进战（含 0s/0.2s/0.6s/1.2s）→ `gold 123` → `room SHOP` → 再次 `room MONSTER` | 全程所有采样点 `max(X) - min(X) < 0.5px`，**零像素左移/抖动** | Bug #5 |
| **TC-07** | 出牌 Debuff 提醒弹窗与防误出拦截 | 战斗中队友持有可打出的 `SHOCKWAVE`，Host 尝试打出攻击牌 | 首次 `TryManualPlay` 返回 `false` 且 `PlayCardDebuffReminder.IsShowing == true`（弹窗截屏）；关闭弹窗后再次打出同一张牌返回 `true` 直接放行 | 核心提醒功能 |
| **TC-08** | 模态界面遮挡守卫 | 战斗中 Host 打开/关闭地图 `NMapScreen` | 打开地图时 `_cardTray.Visible == false` 且 `IsObscured == true`；关闭地图后自动恢复可见 | 4P 遮挡修复回归 |

---

## 4. 新增测试的扩展约定

- **新增 Bug 回归**：在 [CardReminderTestHarness.cs](Scripts/CardReminderTestHarness.cs) 中追加 `TC-XX` 断言步骤，并同步补充上表。
- **保留证据**：测试完成后请检查 `test-artifacts/<timestamp>/screenshots/` 关键截图确认视觉细节（尤其是药水边缘、竖直 Debuff 图标清晰度、金币位置与弹窗样式）。
