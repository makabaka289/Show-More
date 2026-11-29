# Show-More

《杀戮尖塔2》（Slay the Spire 2）多人联机辅助 Mod —— **队友手牌与 Debuff 提醒（CardReminder）**。

纯客户端界面增强，不影响游戏本体机制，队友无需安装。

## 主要功能

1. **队友手牌实时显示**：战斗中在队友状态栏右侧单行按手牌顺序显示队友完整手牌（包含卡图、费用、升级与实时数值），抽牌/弃牌平滑过渡，超过 5 张也不换行。
2. **Debuff 卡牌高亮与可打出状态区分**：
   - 可对敌人施加易伤的卡牌：淡红色外框高亮 + 右上角易伤图标
   - 可对敌人施加虚弱的卡牌：淡绿色外框高亮 + 右上角虚弱图标
   - 中毒/灾厄等其他减益：对应颜色外框高亮 + 右上角图标
   - 普通可打出卡牌采用原版边缘高亮；队友不可打出的 Debuff 牌自动压暗并保留对应颜色外框。
3. **悬浮原位 3 倍放大**：鼠标悬停任意队友手牌可在原位平滑放大 3 倍并显示关键词提示，查看细节更轻松。
4. **出牌 Debuff 提醒**：当你打出卡牌而队友手里还有敌人未挂上的易伤/虚弱等减益牌时，弹出提醒（含游戏内 Debuff 图标），点击任意位置关闭；默认暂停首次出牌防误出（可在设置中关闭）。
5. **队友金币与药水状态**：在队友 ID 右侧显示金币数量（变动时平滑数字滚动 + 飘字）与独立药水区（获得新药水时 1 秒平滑滑入，隐藏原版药水动画，悬停可查看药水详情）。

## 依赖

- 游戏版本：`>= 0.113.1`
- [STS2-RitsuLib](https://steamcommunity.com/sharedfiles/filedetails/?id=3747602295) `>= 0.6.15`

支持在主菜单或局内暂停的 RitsuLib 模组设置中自由调整各项开关与缩放比例。

## 构建

需要 .NET 9 SDK，以及本机《杀戮尖塔2》与 `STS2-RitsuLib` 目录：

```powershell
.\build.ps1 -Configuration Release -Sts2GameDir "<游戏目录>" -RitsuLibRoot "<RitsuLib目录>" -Package
```

添加 `-Install` 可直接部署至游戏 `mods/CardReminder` 目录。

## 多平台一键发布（Steam 创意工坊 / N网）

使用根目录的 `publish.ps1` 可一次完成 Release 构建、打包并同步推送到 **Steam 创意工坊** 与 **Nexus Mods（N网）**（也支持可选推送 **GitHub Release**）。

### 首次配置

1. 复制 `publish.local.ps1.example` 为 `publish.local.ps1`（已被 `.gitignore` 忽略，不会提交）。
2. 在 N网网页端先手动创建 Mod 页面并上传首个版本，然后把 **API Key**、`Mod ID`、`File ID` 填入 `publish.local.ps1`（或配置环境变量 `NEXUSMODS_API_KEY`、`NEXUSMODS_MOD_ID`、`NEXUSMODS_FILE_ID`）。
3. 确保 `build.local.ps1`（或 `publish.local.ps1`）已配置好 Steam 官方 `ModUploader.exe` 路径，且本机已登录 Steam 客户端。

### 常用命令

```powershell
# 试运行：仅构建、打包并校验配置和压缩包结构（不实际上传）
.\publish.ps1 -DryRun

# 同时发布到 Steam 创意工坊 和 N网
.\publish.ps1 -ChangeNote "v0.1.1 更新说明"

# 自动更新 CardReminder.json 版本号并同步发布到双平台
.\publish.ps1 -Version "0.1.1" -ChangeNote "v0.1.1 更新说明"

# 仅发布到单个平台，或附带 GitHub Release
.\publish.ps1 -Targets Steam -ChangeNote "v0.1.1 更新说明"
.\publish.ps1 -Targets Nexus -ChangeNote "v0.1.1 更新说明"
.\publish.ps1 -Targets Steam,Nexus,GitHub -ChangeNote "v0.1.1 更新说明"
```

## 更新日志

### v0.1.1
- **修复 HoverTip 偏移与遮挡**：修复 3/4 号位队友卡牌与药水提示框坐标双重偏移飞出屏幕外的问题；修正药水图标尺寸并将提示框对齐到药水条右侧，避免被相邻药水遮挡。
- **修复模态界面穿透**：打开地图、抽/弃牌堆、暂停设置、选牌弹窗或队友详情页时，自动隐藏队友手牌托盘并禁用交互，防止穿透遮挡、吞点击或弹出幽灵提示。
- **修复退场动画与层级泄漏**：修复悬停期间队友出牌/弃牌时退场卡面瞬间消失及 `ZIndex` 永久卡死遮挡下方队友的问题。
- **修复 Hitbox 覆盖药水区与行高污染**：将金币/药水栏置于 `Hitbox` 之上并延迟钳制 `Hitbox` 与 `SelectionReticle` 高度，修复行高测量被血条拉伸污染的问题。
- **优化 4 人并发出牌提醒**：改为按 `(队友, 减益)` 集合去重并保证被拦截的同一张牌再次打出直接生效；非攻击且不指向敌人的卡牌跳过易伤提醒；兼容额外回合重置。
- **消除高频刷新风暴**：药水栏改为按实例增量更新（悬停提示不闪断、1 秒滑入动画不中断），卡牌高亮与角标增加状态缓存并移除同帧重复刷新。
- **优化 4 人布局适配**：多行遗物与高缩放比例下自动约束行高防止与底部手牌/能量球重叠；信息栏宽度变化时即时重算托盘牌距防止右侧出屏。
- **完善边界条件**：队友可打出判定对齐原版 `CanPlay()`，排除掉线队友与 0 能量未升级 X 费牌（如萎靡），阵亡队友自动收回行高；放宽右边界动态钳制与 4 位数金币宽度。
- **优化提醒弹窗体验**：修复弹窗定位偏移使其稳定居中与居中缩放，支持超长昵称省略、多 Debuff 自动换行、手柄确认/取消关闭及完整拦截快捷键穿透。
- **支持重连/同步刷新药水**：断线重连或状态同步（`SyncWithSerializedPlayer`）后自动静默同步队友药水与金币栏。

### v0.1.0
- 首次发布：支持队友单行完整手牌显示、Debuff 边框与右上角图标高亮、悬浮 3 倍放大、出牌 Debuff 提醒以及队友金币与药水过渡显示。
