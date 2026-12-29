# AppGroup Fusion — 决策与进度记录

日期：2026-12-28

## 用户已确认的决策

- **U-01**：Sidecar 独立进程聚合；AppGroup 保持 MIT，RBTray Fork 按 GPL-2.0-or-later 独立分发（若公开，双仓同步公开源码）。
- **U-02**：GitHub 账号 `wuzaki12`；Fork 目标 `<wuzaki12>/AppGroup` 与 `<wuzaki12>/rbtray`（当前均为 404，尚未推送）。
- **U-03**：所有分组都不在托盘显示；托盘只保留 AppGroup 主控图标。
- **U-04**：仅方案 A。标准/WCO 窗口三键右键缩托盘；无边框纯 `HTCLIENT` 窗口默认降级为 `Shift+右键标题栏` 或 `Ctrl+Alt+Down` 热键。**不做 B 白名单热区**。
- **U-05**：首发只做 P0–P4+P7；P5 重力 Spike 与 P6 桌面 2.0 后续单独立项。

## 本地工作目录

`C:\Users\29053\RaccoonWork\gametest\activity\appgroup-fusion\`

- `upstream/AppGroup/`：iandiv/AppGroup @ `4c441bded24e921f6a36ae21483abf79a4dd0e6c`
- `upstream/rbtray/`：benbuck/rbtray @ `c458a72b30c2b2d9b2733a64d991c3b698faa3f6`
- `.tools/dotnet8/`：本机局部 .NET 8.0.428 SDK
- `NuGet.config`：局部 nuget.org 源（未改全局）
- `poc-results/`：构建日志

## 本机构建方式

AppGroup（需要 `EnableCoreMrtTooling=false`，且已修两处上游构建依赖）：

```powershell
cd upstream\AppGroup
..\..\.tools\dotnet8\dotnet.exe restore AppGroup\AppGroup.csproj --configfile ..\..\NuGet.config -p:Platform=x64
..\..\.tools\dotnet8\dotnet.exe build AppGroup\AppGroup.csproj -c Debug -p:Platform=x64 -p:EnableCoreMrtTooling=false --no-restore
```

RBTray：

```powershell
MSBuild.exe upstream\rbtray\RBTray.sln -t:Rebuild -p:Configuration=Release -p:Platform=x64 -p:PlatformToolset=v145
MSBuild.exe upstream\rbtray\RBTray.sln -t:Rebuild -p:Configuration=Release -p:Platform=x86 -p:PlatformToolset=v145
```

## 已完成的代码变更（均编译通过）

### 构建基线修复

- `FolderPopup.Extension.csproj`：`COMReference IWshRuntimeLibrary` → NuGet `Interop.IWshRuntimeLibrary 1.0.1`（主工程同款）。
- `AppGroup.csproj`：`EmbedExtensions` 去重并排除 `AppGroup.Extensibility.dll`；新增 `native_artifacts\**\*` → 输出 `native\`。

### P0 更新源收口

- 新增 `AppGroup/BuildConstants.cs`：`ForkOwner="wuzaki12"`、`ForkRepo="wuzaki12/AppGroup"`、`RbTrayForkRepo="wuzaki12/rbtray"`、Releases URL、RequireUpdateSha256Digest=true。
- `UpdateChecker.cs`：URL 改走 `BuildConstants`；缺失 SHA-256 digest 拒绝运行安装包。
- `ExtensionManager.cs`：默认 Repo 改为 `BuildConstants.ForkRepo`。
- `HomePage.xaml/.cs`：移除 Ko-fi 赞助按钮，GitHub 链接指向 `wuzaki12`。
- `MainWindow.xaml.cs`：不再实例化 `SupportDialogHelper`（停止打赏弹窗）。
- `SetupWindow.cs`、`SettingsPage.xaml`：链接指向 `wuzaki12/AppGroup`。
- `Package.appxmanifest`：Publisher 改为 `CN=wuzaki12` / `wuzaki12`。
- 扩展 JSON 的 website 字段改指 `wuzaki12/AppGroup`。

### P1 悬停与预热

- `HoverOpen.Extension.json`：v2.1.0，`delayMs` default 0 / min 0 / max 500 / step 10；新增 `velocityGuard` toggle。
- `ExtensionManager.cs`：`_disabledByDefault` 清空（HoverOpen 默认启用）；`Discover()` 开头调用 `MigrationHelper.RunStartupMigrations()`。
- 新增 `AppGroup/MigrationHelper.cs`：一次性将旧 `HoverOpen/settings.json` 的 `enabled=true, delayMs=0, velocityGuard=true`。
- `HoverOpenExtension.cs` 重写：
  - 0–500ms 夹值、默认 0、速度门 1.8px/ms（16ms 采样）；
  - `FileSystemWatcher` 监听 pinned `.lnk`，只在启动/变更时 `LoadPins`，悬停路径不扫盘；
  - 触发时通过 `ActionRequested("hovergroup", groupName, "cx,cy")` 直调；旧宿主无订阅时才回退 `ClickAtCursor()`；
  - 保留托盘目标、右键/左键/Shift 抑制与 `prewarm` 通知。
- `PopupWindow.xaml.cs`：处理 `hovergroup`（source="HoverOpen"，幂等，不触发 Toggle 关闭，不重载已打开的同组）。
- 新增 `AppGroup/MemoryIconBank.cs`：64px 预解码位图缓存（按路径 + mtime；上限 800 项）；`LoadIconAsync` 优先命中；`PreloadLastGroupAsync` 预热所有分组图标。

### P2 ShowOnTray 移除

- `AppGroup.csproj`：不再内嵌 `ShowOnTray.Extension`。
- `ExtensionManager.Discover()`：跳过并删除旧 `ShowOnTray` 扩展目录。
- 输出由 8 个扩展降为 7 个。

### P3 RBTray Sidecar（进行中）

- `RBTray.h`：专属宿主类名 `AppGroupTrayHook_{Med|Hi}{64|32}`、共享内存前缀 `Local\AppGroupTrayHookFlags_S<session>`、三键标志位、`WM_RESTORE_ALL`。
- `RBHook.cpp`：读共享内存 flags；`HTMINBUTTON/HTMAXBUTTON/HTCLOSE` + Shift 标题栏；按目标进程 IL 选择 Hi/Med 宿主；`WM_REFRTRAY` 广播到四个宿主。
- `RBTray.cpp`：256 槽位 `ManagedTrayItem`；`WINDOWPLACEMENT` + `IsZoomed` 保存后用 `SW_HIDE`；模态对话框保护；基础四层去重（顶层窗 + `HWND_MESSAGE` + `Shell_NotifyIconGetRect` + 浏览器白名单）；`--restore-all-and-exit`；`--exit`；Ctrl+Alt+Down 热键。
- `AppGroup/TrayMinimizeService.cs`：主进程创建共享内存并写默认 flags，拉起 64/32 位宿主，退出时 `--exit`。
- `AppGroup/native_artifacts/`：已放置编译后的 `AppGroupTrayHost64/32.exe`、`RBHook64/32.dll`（由 `rbtray/x64|x86` 复制）。

## 尚未完成 / 已知缺口

## 2026-12-28 实机验证记录（新构建，便携 config）

- 首跑被工具会话强制结束时留下 `.running`，下一次启动进入 SafeMode（扩展全部关闭）；删除 `.running` 后重启恢复正常。这不是旧插件冲突。
- HoverOpen 日志确认：`delay=0`、命中 `AI.lnk`、触发 `action=hovergroup a=AI b=261,1170`。
- 发现并修复 `LoadConfiguration` 竞态：原 `_isLoadingConfig` 防重入会让 `hovergroup` 或 `Window_Activated` 的调用被直接丢弃；改为实例级 `SemaphoreSlim` 串行等待。
- 实测 PopupWindow 已打开（AI 按钮上方）；从 `hovergroup` 到窗口可见约 300ms，距离 35ms 目标仍有差距，后续需砍掉 30ms 延迟与配置/图标加载开销。
- 测试实例已通过 WM_ENDSESSION + 清理退出；`config/Extension/.running` 已移除，下一次启动不会进 SafeMode。

- P1：`CardContainerPool` / `GroupModelCache` / `HotSwitch` 尚未实现；`OverTaskbar` 的前置页唤醒仅 `prewarm` 空操作；悬停路径仍有 250ms 焦点复查（普通点击路径需要）。
- P2：`EditGroupPage` 保留 legacy `showOnTray` 字段读写但不再有 UI 入口；`AppGroupTrayExtWndClass` 旧窗口由 `MigrationHelper.CloseLegacyTrayWindow()` 关闭。
- P3：RBTray 四层去重只做到前三层（无 Win11 UIA 溢出兜底）；可选提权计划任务尚未接入设置页（安装脚本支持 `-ElevatedTrayHost`）。
- P4/P7：设置页已加入托盘总开关，但未做完整的一级导航重构；Inno Setup 单文件安装器脚本已写但本机编译器安装失败未编译；CI、GitHub 仓库推送未做。
- 2026-12-28 本轮仅编译/静态与管道冒烟验证，未再启动前台 AppGroup 实例，未操纵鼠标；未实机验证 RBTray 在微信/Chrome/资源管理器等真实窗口的行为。
- GitHub 账号 `wuzaki12` 已确认存在，但尚未推送任何仓库；本地未提交 git。

## 2026-12-28 第二轮改动（P1 去重 + P3 IPC + 打包）

- `PopupWindow.xaml.cs`：悬停路径在 `ForceForegroundWindow` 到 `LoadConfiguration` 期间置 `_suppressActivationLoad`，`Window_Activated` 不再并发发起第二次 `LoadConfiguration`；构建 0 错误。
- `RBTray.cpp`：命名管道服务线程（64 位 `\\.\pipe\AppGroupTrayIPC_<SessionId>`，32 位 `..._32`），支持 `PING/LIST/RESTORE <hwnd>/RESTORE_ALL/PAUSE_HOOK/RESUME_HOOK/EXIT`；`RESTORE_ALL` 广播给四个宿主类；`RBTray.sln` x64/x86 重新编译并同步到 `native_artifacts/`。
- 管道冒烟：64/32 位宿主以 `--no-hook` 启动，`PING/LIST/PAUSE_HOOK/RESUME_HOOK/EXIT` 均返回 `OK` 且退出码 0。
- `TrayMinimizeService.cs`：增加 `PauseHook/ResumeHook/RestoreAll/RestoreWindow/ListHiddenWindows/PipeNamePrimary/PipeName32`；`SetFlags` 在总开关变化时同步暂停/恢复钩子。
- `SettingsHelper.cs` 新增 `EnableTrayMinimize=true`；`SettingsPage.xaml(.cs)` 新增「标题栏按钮右键缩托盘」开关；`App.xaml.cs` 启动时按设置写 flags；`SystemTrayManager.cs` 托盘菜单新增「恢复所有缩进托盘的窗口」；`Languages/en.json`、`zh-CN.json` 新增文案。
- 发布：`dist/AppGroup-Fusion-2.1.0-win-x64/`（166 MB，Release x64 self-contained，无 config）与 `dist/AppGroup-Fusion-2.1.0-win-x64.zip`（约 63 MB）；含 `licenses/`、`README.md`、`Install-AppGroupFusion.ps1`。
- 安装脚本实测：`Install-AppGroupFusion.ps1 -SourceDir ... -InstallDir <scratch> -Silent` 成功复制，创建开始菜单快捷方式与 HKCU Uninstall 项；`-Uninstall` 成功清理（临时目录、快捷方式、注册表均确认移除）。
- 2026-12-28 后续：Inno Setup 6.7.3 已安装到 `D:\tools\InnoSetup6`（`ISCC.exe` 就绪）；`installer\AppGroupUnified.iss` 编译成功，产出 `dist\AppGroup-Setup-v2.1.0-x64.exe`（约 45 MB）。已静默安装到临时目录并检查 `AppGroup.exe`/`native\` 文件，随后静默卸载成功（目录与开始菜单快捷方式均已移除）。
- 未完成：IExpress 自解压测试未提取成功已移除；统一设置中心完整重构、Win11 UIA 溢出兜底、提权计划任务 UI 仍未做。
- 设置页新增「悬停与性能」一级分区：`HoverEnabledToggle`（ExtensionManager.SetEnabled("HoverOpen")）、`HoverDelaySlider` 0–500ms 步长 10（SetValue delayMs）、`HoverVelocityToggle`（SetValue velocityGuard），读写通过 `ExtensionManager.IsExtensionEnabled/GetBoolSetting/GetIntSetting`；en/zh-CN 文案补齐；Debug x64 构建 0 错误。
- 已删除未使用的 `SupportDialogHelper.cs`（上游 Ko-fi 弹窗实现）；重新发布并重编 Inno 安装器，安装器内已包含最新 Release 与悬停设置页。

## 2026-12-28 扩展被自动关闭问题（已修）

- 现象：安装后 Folder Popup、Nested Groups 连续失败 3 次被自动关闭。
- 根因：`EnableCoreMrtTooling=false` 构建时 WinUI 把 `FolderPopupWindow.xbf` / `NestedGroupWindow.xbf` 留在扩展 DLL 旁，没有放进 `<Name>.Extension` 资源子目录，导致 `EmbedExtensions` 打出的 `.agx` 和内嵌 zip 都缺少 `.xbf`；与旧插件无关。
- 修复：`AppGroup.csproj` 的 `EmbedExtensions` 增加 `_ExtRootXbf` 将根目录 `*.xbf` 放进扩展资源子目录；`CopyExtensionResources` 与 `PublishExtensions` 补齐并保留这两个资源目录。Debug 构建显示 `EmbedExtensions: 7 extensions, 19 files, 0 resource files, 2 root xbf`；dist 与 Inno 安装器已包含 `FolderPopup.Extension\FolderPopupWindow.xbf`、`NestedGroups.Extension\NestedGroupWindow.xbf`。
- 直接修复了用户当前安装目录 `D:\新建文件夹\AppGroupFusion`（补两个 `.xbf`，把两个扩展 settings.json 的 enabled 改回 true），并清理旧版 `%LocalAppData%\AppGroup\Extension` 下的 ShowOnTray 残留（ShowOnTray、.res\ShowOnTray.Extension、.seeded\ShowOnTray）。

## 2026-12-28 最终修复与验收（扩展关闭问题收口）

- 补充根因：除 `.xbf` 外，`FolderPopup` / `NestedGroups` 的编译 XAML 资源索引 `.pri` 在 `EnableCoreMrtTooling=false` 下也不会生成；且旧安装目录的 `.seeded` 标记版本为 `1.0.0`，同版本不会触发重新安装，导致旧扩展目录一直缺少 `.pri`。
- 修复：
  - `FolderPopup.Extension.csproj` / `NestedGroups.Extension.csproj`：增加 `EnableMsixTooling=true`，生成 `FolderPopup.Extension.pri` / `NestedGroups.Extension.pri`。
  - `FolderPopup.Extension.json` / `NestedGroups.Extension.json`：版本升至 `1.0.1`，种子安装逻辑会自动覆盖旧 `1.0.0` 扩展目录，同时保留用户 `settings.json` 的 `enabled` 状态。
  - 发布前清理全部 Release `bin/obj` 并重新 `dotnet publish`（避免增量发布残留旧内嵌扩展包）；`EmbedExtensions` 现在打包 `.pri`、`.xbf`、`.xaml` 与 `Assets`（7 extensions, 21 files, 8 resource files, 0 root xbf）。
  - `AppGroup.csproj` 显式加入 `RuntimeHostConfigurationOption CSWINRT_USE_WINDOWS_UI_XAML_PROJECTIONS=false`，与官方发布运行时配置一致。
- 验收（短路径模拟用户安装位置，避免长 scratch 路径）：全新安装与旧配置升级各连续 8 次 `--silent` 启动，均 0 崩溃、`faults.log` 不存在；`FolderPopup` / `NestedGroups` 版本均为 `1.0.1` 且 `.pri` 存在；用户 `appgroups.json` 与 `settings.json`（`enabled: true`）保持不变。Inno 安装器静默安装后连续 8 次启动同样 0 崩溃、无 `faults.log`、扩展为 `1.0.1`，随后静默卸载成功。
- 已知环境限制：在很长的临时测试路径下（scratch 绝对路径 132 字符附近），上游 AppGroup/WinUI 存在与堆布局相关的偶发 `0xC0000374`（官方 v2.0.0 也可复现）；在用户实际短路径 `D:\新建文件夹\AppGroupFusion` 及等长短路径测试中未复现，未作为融合改动引入。

## 2026-12-28 添加图标后弹窗空白、刷新/分组拖动失效（已修）

- 根因一（弹窗空白）：`PopupWindow.LoadIconAsync` 使用 `MemoryIconBank` 的共享 `BitmapImage`，但关闭弹窗时 `Window_Activated` 的清理代码对每个 `PopupItem.Icon` 执行 `item.Icon.UriSource = null`，把缓存里的共享图像源也清空了。第一次悬停后所有缓存位图变成空图，之后每次打开弹窗只有布局没有图标；刷新主页不会清掉这份已损坏的缓存。
  - 修复：`PopupWindow.xaml.cs` 清理时只丢弃当前项的引用（`item.Icon = null`），不再改写 `BitmapImage.UriSource`；`MemoryIconBank` 增加 env-gated 的 `bank-hit` / `bank-load` 诊断（仅 `APPGROUP_POPUP_DEBUG=1` 时写入 `appgroup_popup_debug.log`）。
- 根因二（刷新与分组拖动失效）：主页 `FilterGroups` 在搜索框清空后仍把 `GroupListView.ItemsSource` 设为 `filteredGroups`（普通 `List<GroupItem>` 快照），而不是原来的 `ObservableCollection<GroupItem>`。此后列表脱离 `GroupItems`：`LoadGroupsAsync` 的增删/顺序更新不再反映，ListView 重排也因数据源是只读快照而停止工作；清空搜索不会恢复。
  - 修复：`HomePage.xaml.cs` 搜索为空时恢复 `GroupListView.ItemsSource = GroupItems` 并重新启用 `CanReorderItems` / `CanDragItems`；搜索非空时使用过滤快照且临时禁用列表重排，避免把可见子集写回配置。
  - 附带修复：`GroupIcon_DropCompleted` 清除 `_isIconDragging`，避免图标拖拽后下一次列表重排被误判并取消。
- 验证：短路径隔离副本（不含用户 `Groups` 快捷方式，避免改动任务栏固定项）中连续两次打开弹窗，关闭后再次打开 `bank-hit` 仍为 `px=40x40`（5 个图标全部命中且未清空）；UIA 模拟搜索“杂”（2→1 组）、清空（1→2 组），随后在配置文件加入第 3 个组并在 350ms 内点击刷新，列表立即变为 3 组（旧快照逻辑不会更新）；干净退出后 `.running` 不存在。

## 2026-12-28 桌面悬停与展开弹窗时全桌面图标闪烁（已修）

- 根因（全桌面图标刷新）：弹窗 `Window_Activated` 与关闭清理都会调用 `TaskbarManager.UpdateTaskbarShortcutIcon` 把固定到任务栏的分组快捷方式切换为灰度/彩色图标；该方法末尾调用 `TryRefreshTaskbarWithoutRestartAsync()`，而该方法广播了全局 `SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_FLUSH)`，导致 Explorer 重建 Shell 图片列表，所有桌面图标一起闪一下。桌面图标入口和任务栏入口打开弹窗都会走同一路径。
  - 修复：`TaskbarManager.TryRefreshTaskbarWithoutRestartAsync` / `TryRefreshTaskbarWithoutRestart` 删除全局 `SHCNE_ASSOCCHANGED`，只重绘 `Shell_TrayWnd`；`UpdateTaskbarShortcutIcon` 改为对该快捷方式路径发定向 `SHCNE_UPDATEITEM`（`SHCNF_PATH | SHCNF_FLUSH`）。`NativeMethods.cs` 增加 `SHCNE_UPDATEITEM` 常量。
- 功能缺口（桌面分组快捷方式无悬停打开）：HoverOpen 扩展 2.1.2 增加桌面快捷方式支持：
  - `DesktopPins.cs`：从用户桌面与公共桌面读取指向 `AppGroup.exe` 且参数为现有分组名的 `.lnk`，按 .lnk 标签（去除“ - 快捷方式 / - Shortcut”后缀）精确匹配分组；同一分组多个快捷方式也可用。
  - `DesktopHitTest.cs`：通过 Explorer 桌面 `SysListView32` 的 `LVM_GETITEMCOUNT/LVM_GETITEMTEXTW/LVM_GETITEMRECT` 读取当前桌面图标的标签与屏幕矩形，只在进入桌面或桌面快捷方式变化时重建快照；悬停循环只做矩形命中，不逐帧调用 UI Automation。
  - `HoverOpenExtension.cs`：仅当 `WindowFromPoint` 顶层为 Progman / 带 SHELLDLL_DefView 的 WorkerW（即桌面图标列表在最上层）时启用桌面悬停；沿用已有的悬停延迟、速度门、按键抑制与右键取消；桌面悬停跟随 Taskbar pinned icon / Both 模式（Tray-only 模式下不启用）。触发后仍走 `hovergroup` 进程内直调。
- 扩展版本升至 2.1.2（`HoverOpen.Extension.json`），让现有安装的 `.seeded` 自动重新安装并保留 `delayMs=10` 设置。
- 验证：独立 C# 程序加载 `DesktopPins` + `DesktopHitTest`，对真实桌面图标列表重建矩形，桌面图标“杂”矩形内（360,764）命中分组“杂”，非图标区域返回空；标签后缀“杂 - 快捷方式”可匹配“杂”。D 盘实际安装已同步并启动，`HoverOpen` 版本 2.1.2、`settings.json` 仍为 `{ "delayMs": 10 }`、无 `faults.log`。
- 说明：按用户要求没有移动真实鼠标，桌面悬停的最终手势由用户手动划过桌面“杂”图标验证。

## 2026-12-28 新建分组默认图标与桌面图标移动后的动态悬停

### 默认分组名图标

- 新增 `NameIconGenerator.cs`（纯 `System.Drawing`，不依赖 WinUI）：把分组名画在 256×256 纯色圆角底板的中央，白色粗体字，按名称稳定选取调色板颜色；单行、2–3 行自动换行与缩放，超过 24 个字符才截断加省略号。
- 新分组默认进入“分组名图标”模式（`_nameIconMode`）：`EditGroupPage.GroupNameTextBox_TextChanged` 在输入名称后 150ms 防抖生成预览；`CreateShortcut_Click` 保存时自动生成 `<分组名>_name.png` 与 8 个尺寸的 `<分组名>_name.ico`，写入 `groupIcon`、快捷方式 `IconLocation` 和任务栏固定图标更新流程；保存不再要求用户先手选图标。
- 图标选择弹窗增加“分组名图标”选项（`UseNameIcon`），已有分组也可切回默认图标。手选普通图标、网格图标或单项目图标会退出默认模式，不会被后续名称修改覆盖；已有 `_grid` / `_grid3` / `_item` / `_regular` 图标保持原样。重命名默认图标分组会自动按新名称重新生成；CLI `--create-group` 同步使用相同的默认图标。
- 验证：Debug / Release 隔离 CLI 各生成一组测试图标（杂、AI、笔记、工作台、学习资料、Design Notes、My Project 2026、长中文名、单字符 A、25 位数字），检查 256px PNG 与 ICO（16/20/24/32/40/48/64/256 八个帧）；白色文字包围盒中心与底板中心偏差 ≤1.5px，无裁切/重叠；长名称按 3 行换行并截断加省略号。Release 输出中 `groupIcon` 为 `..._name.ico`、快捷方式 `IconLocation` 指向 `..._name.ico,0`。

### 桌面图标移动后的动态悬停（HoverOpen 2.1.3）

- 根因：`DesktopHitTest` 只在进入桌面或桌面快捷方式文件变化时读取一次 Explorer `SysListView32` 的图标矩形；用户拖动桌面图标改变位置后，其 item index 通常不变但矩形已变，旧快照继续按旧位置命中，因此新位置悬停无反应。
- 修复：
  - `DesktopHitTest` 记录每个分组桌面图标对应的 `列项 index + 标签`；`GroupAt` 在光标坐标变化时用 `LVM_GETITEMTEXTW` 校验标签并重新读取该 index 的 `LVM_GETITEMRECT`（`RefreshRects`），不再依赖进入桌面时的固定矩形；索引/标签不匹配时不会误命中别的图标。
  - `HoverOpenExtension` 在桌面移动光标期间每 500ms（`DesktopRescanMs`）最多做一次完整 label/index 重建；主键释放（点击或拖放图标结束）后立即完整重建，并抑制当前悬停一次直到光标离开，避免拖完图标立刻弹出分组；之后移到新位置即可正常悬停打开。
  - 扩展版本升至 2.1.3，自动重新 seed 旧安装并保留设置。
- 验证：
  - 合成 `SysListView32` 测试（`dh_dyn_test`）：初始命中、移动两次后新位置命中、旧位置返回空、标签变更时不误命中、恢复标签后命中、重排 item index 后重建命中全部通过（`ALL PASS`）。
  - 真实桌面只读测试（`dh_real_test`）：重建耗时约 16ms，当前桌面两个分组图标“杂”（1235,1025–1329,1092）与“笔记”（1330,1025–1424,1092）中心均正确命中；40 次移动坐标刷新共 25ms（约 0.6ms/次）。
- 发布与 D 盘同步：重新生成便携 ZIP（490 条目，testzip 通过）、Inno 安装器与 SHA256；D 盘安装 490 个文件哈希与 dist 一致，用户 `config/appgroups.json`（4989 字节）未被改动，未启动用户实例。D 盘现有 `HoverOpen` 仍为 2.1.2（`settings.json` 保留 `delayMs: 10`），在隔离副本中从该旧扩展目录启动验证：自动升级为 2.1.3、`settings.json` 保留、无 `faults.log`。下次启动 D 盘 AppGroup 时自动完成同一 seed。

## 2026-12-28 切换/拖动分组后任务栏图标与内容串位（已修）

- 现象：任务栏固定分组图标显示成另一个分组的封面，悬停/点击后看到的图标与内容不一致（截图：高亮按钮显示“笔记”封面，弹窗却是“AI”的 4 个条目）。检查任务栏快捷方式发现 `AI.lnk`、`杂.lnk`、`笔记.lnk` 的 `Arguments` 均正确，但 `IconLocation` 被交叉写成别的分组的 `_bw.ico` / `_grid.png`。
- 根因：`PopupWindow.UpdateTaskbarIcon` 和失活清理在后台线程分别读取可变的 `_groupFilter`（分组名）和 `iconGroup`（图标路径），而 `await SettingsHelper.LoadSettingsAsync` / `CreateBlackWhiteIconAsync` / `ConvertToIco` 期间另一个分组可以开始打开并改写这两个字段。结果灰度任务把“当前分组名 + 另一个分组的图标”交给 `TaskbarManager.UpdateTaskbarShortcutIcon`，按快捷方式参数匹配后，正好把另一个分组的封面写进该快捷方式。另外，`CloseAllPopups` 直接 `Hide()` 时不会走可见窗口的失活分支，切组后上一分组的灰度图标会一直残留；这与此前“整个桌面刷新”无关（全局 `SHCNE_ASSOCCHANGED` 已在 2.1.3 前移除）。
- 修复：
  - `PopupWindow`：打开/关闭瞬间在 UI 线程同时快照 `groupName + groupIcon`；新增 `_taskbarIconQueue` 使灰度生成、恢复、快捷方式写入按事件顺序串行执行；`_taskbarIconGeneration` 让已过期的灰度任务跳过写入；失活和 `CloseAllPopups()` 都排队恢复旧分组颜色，切换后不会留下上一组的灰度图标；`_iconWithBackgroundPath` 这类跨 await 的可变字段已移除；切换分组与 `InitializeWindow` 时先清空 `iconGroup`，子弹窗不更新任务栏图标。
  - `TaskbarManager.UpdateTaskbarShortcutIcon`：新增 `_updateGate` 串行化写入，并校验图标路径必须位于 `config\Groups\<分组名>\` 下，拒绝跨组配对；新增 `ReconcilePinnedShortcutIcons()`，启动时把指向本程序的固定分组快捷方式图标校正为配置里的 `groupIcon`，修复历史遗留的错误图标。
  - `Program.Main` 在真正启动实例时调用 `ReconcilePinnedShortcutIcons()`。
- 验证（D 盘实际安装）：
  - 修复前实测 `AI.lnk` 的参数为 `"AI"`，图标却指向 `笔记\笔记_grid_bw.ico`；启动修复版后启动自校正将 `AI/杂/笔记` 三个快捷方式全部恢复为各自配置的 `_grid.ico`。
  - 在新实例上用 `WM_COPYDATA` 依次快速切换 8 次（杂→AI→笔记→AI→杂→笔记→杂→笔记）：结束后“AI/杂”为各自彩色配置图标，“笔记”只指向自己的 `_grid_bw.ico`，没有任何跨组图标；再显示主窗口触发弹窗失活，三个快捷方式均精确恢复为配置的彩色 `.ico`；全部流程完成后退出无 `faults.log`，快捷方式 `Arguments` 未变。
  - 退出后 `.running` 不存在、`.active` 256 字节清零、无 AppGroup/TrayHost 进程；`config/appgroups.json` 仍为 4989 字节未改动；D 盘 `HoverOpen` 已随上次启动完成 2.1.3 seed。
- 说明：用户提出“用纯色底板的分组名图标当封面”可避免 icon 与内容不符的观感；根因（快捷方式交叉写图标）已单独修复，已有分组的 grid 封面保持原样，可在编辑页图标选择中改选“分组名图标”。

## 2026-12-29 外审返回项 U-04-R2 / U-06 / U-07 / U-08 落地（v2.1.1）

- **U-07（≤30ms 悬停跳过动画）**：`PopupWindow.IsFastHoverReveal` 仅在来源为 `HoverOpen` 且 `delayMs <= 30` 时，让打开/图标揭示/关闭都跳过 200ms 窗口滑动与 350ms 内容滑动；点击打开（`fromClick`/`pinned`）仍按 `EnableWindowSlideAnimation` / `EnableContentSlideAnimation` 播放。设置页文案已说明。
- **U-04-R2（自绘标题栏兼容）**：
  - 新增 `CaptionButtonWatcher.cs`：后台 MTA 线程仅对当前前台窗口做进程外 UIA `ElementFromPoint` 采样（右侧 20/62/104 DIP，顶部 20 DIP），校验 `ControlType=Button`、**进程 ID 与目标窗口一致**、`Name/AutomationId` 为最小化/最大化/还原/关闭（含中英繁常见名称与“窗口”后缀），把 1–4 个按钮 RECT 发布到共享内存；前台/窗口矩形/DPI 变化立即重探，静止每 1.2s 刷新。不向被注入进程加载 UIA。
  - `RBHook.cpp`：`HOOK_FLAG_UIA_CAPTION (0x0100)`，仅在无修饰右键落在 `HTCLIENT`、顶栏 60 DIP / 右侧 180 DIP 且命中新鲜（≤3s）UIA 按钮 RECT 时吞下并发送 `WM_ADDTRAY(HTCLIENT)`；保留 Shift+右键顶栏 40 DIP 兜底与逐 EXE 兼容名单（右上 138×34 DIP，默认空）。`CaptionCache` 使用 `#pragma pack(1)` + `static_assert(sizeof==96)` 对齐 C# 写入。
  - 共享内存改名 `AppGroupTrayHookFlags2_S<session>`（256 字节，避免旧版 64 字节残留映射冲突）；C# 写入 count 放最后减少撕裂读；`RBHook.cpp` 无宿主窗口时 Fail-Closed。
  - 设置页托盘分区新增「现代无边框应用兼容（无障碍按钮识别）」二级开关（`EnableTrayModernCompat` 默认开）与折叠兼容名单；关闭仅保留标准标题栏三键；总开关关闭时不启动宿主与 UIA 线程。
  - 第四层去重：`RBTray.cpp` 增加 `HKCU\Control Panel\NotifyIconSettings` 的 `ExecutablePath`（展开环境变量/已知文件夹 GUID）与目标进程路径比对，覆盖 GUID 绑定与大 uID 图标。
  - 零丢窗：主托盘菜单每次右键动态构建「已隐藏窗口 (N)」子菜单（`TrayMinimizeService.ListHiddenWindowsDetailed(120ms)`，逐条 `RESTORE 0xHWND`），即使被去重成影子窗口也能单窗恢复。
  - 托盘宿主看门狗/禁用态：按总开关与二级开关计算初始 flags 后再启动；禁用时退出宿主；崩溃/被杀后 10s 巡检重启，原 `TrayMinimizeService.RestoreAll` 四管道广播与 32/64、Med/High 管道拆分保留。
- **U-06（P5 右侧重力条 Spike）**：
  - `poc_04_v2 --self-test` 在用户机 Build 26300 返回 `GO`：`Shell_TrayWnd 1920x60 band=1 dpi=120`，`TrayNotifyWnd` rect `[1560,1140..1920,1200]`，`EstAvailGapPx=1186`。
  - 新增独立进程 `upstream/RightGravityStrip`（WinForms 单文件自包含，默认关闭）：从 `config\appgroups.json` 读取分组名，`config\right_strip_order.json` 持久化拖拽顺序；贴靠 `Shell_TrayWnd` 子窗口、右侧重力排列、挤压自动折叠、全屏/自动隐藏避让、Explorer 重启重建。已作为 `native\rightstrip\RightGravityStrip.exe` 打入 2.1.1；设置页外观分区「任务栏右侧重力分组条（实验性 · 零注入）」开关，`EnableRightGravityStrip` 默认 false，开关即时启停。
  - 限制：交互 4 步（任务栏 10 连点不被遮挡、F11 全屏避让、Explorer 重启、拖拽与 AppGroup 弹窗悬停联动）未做人工鼠标验证；当前实验版仅提供条带展示/拖拽排序/折叠，尚未与 AppGroup 弹窗互调，留给 Astra 6.3 大改。
- **U-08（设置四分卡片）**：`SettingsPage.xaml` 顶部分为「悬停与响应 / 右键缩托盘 / 外观与行为 / 数据与高级」四个卡片分区，所有既有 x:Name 控件保留；新增右侧重力条开关，兼容名单折叠进 Expander。
- **构建与发布**：
  - Debug `0 错误`；RBTray MSBuild x64/x86 Release 重新编译（VS18 v145，`-m:1` 避开两项目共享中间目录并发 PDB 冲突）。
  - Release publish `EmbedExtensions: 7 extensions, 21 files, 8 resource files, 0 root xbf`，`AppGroup.exe` FileVersion `2.1.1.0`；dist 486 文件；ZIP 486 条目 `testzip None`，`126,416,365` 字节，SHA256 `be67be34e37ab966bc4045be685527acfe5c25d7193be62971eb6af4f98b85b4`；安装器 `105,527,948` 字节，SHA256 `a03dcdde534e01c9d8dfe865a6c6ff08c5329e024a09030a2fdf6ef348f2ad20`。
  - 组件验证：`CaptionButtonWatcher.Probe` 真机只读测试（未移动鼠标）对 Edge（`0x30716`）与资源管理器（`0x30446`）各命中 3 个按钮 RECT，其余被遮挡窗口在加入 PID 校验后 0 误命中；`RightGravityStrip.exe --self-test` 返回 GO。
  - **未实机运行 v2.1.1 主程序**：检测到用户 D 盘旧实例 12:02 起仍在运行（AppGroup 25320 + TrayHost64 26304 + TrayHost32 26328），为避免看门狗/管道冲突及改写用户运行中文件，未启动隔离副本、未覆盖 D 盘。关闭旧实例后运行 2.1.1 安装器即可完成升级。

## 2026-12-29 v2.1.4 右键缩托盘重复图标修复

- **根因 1**：`SystemTrayManager` 的隐藏托盘窗口使用 `NativeMethods.DefWindowProc`（默认 CharSet=Ansi，实际调用 `DefWindowProcA`），窗口标题被截成 `"W"`；RBTray `HasRecoveryMenu()` 按完整标题 `"WinUI3 AppGroup Tray Window"` 查找失败，导致 `AllowShadow` 的 `recoveryAvailable` 恒为 false，所有应用的智能去重实际上从未启用，已有托盘图标的应用会被再添加一个同样的宿主图标。
  - 修复：`NativeMethods` 显式使用 `RegisterClassExW` / `CreateWindowExW` / `DefWindowProcW`（`ExactSpelling=true`）；`HasRecoveryMenu()` 只按唯一窗口类 `WinUI3AppGroupTrayWndClass` 查找，不再依赖标题。
- **根因 2**：原 `HasActiveNativeTrayIcon` 只探测窗口所在 PID，只扫固定 UID 范围且 50ms 截止；Steam 这类 `steamwebhelper.exe` 窗口 + `steam.exe` 托盘图标的多进程应用会漏判，同一应用多个窗口还会各建一个图标。
  - 修复：按同安装目录树 + 关联可执行名收集相关进程，优先扫描 tray/notify 类窗口与常见 UID，扩大到 0–300 等范围并给 160ms 总预算；去掉浏览器无条件跳过；同一 PID 的额外隐藏窗口改为影子记录共用宿主图标，点击图标恢复该应用全部隐藏窗口；恢复主窗口时把唯一图标移交给仍在隐藏的同应用窗口；Explorer 重启或 AppGroup 恢复菜单/应用原生图标仍存在时，不把影子记录提升为重复图标。
- **实机验证（未操纵鼠标、无截屏）**：
  - 托盘窗口标题实测恢复为 `WinUI3 AppGroup Tray Window`，精确 `FindWindowW` 命中。
  - Steam：`steam.exe` 原生图标 uid=1 存在；向宿主发送 `WM_ADDTRAY(8, steamwebhelper 窗口 0x530C8C / PID 3472)` 后窗口隐藏、宿主图标槽仍为空、LIST 记录 1 条；`RESTORE` 后窗口恢复、记录清空。
  - Qoder CN：同进程原生图标 uid=3 存在；同样隐藏后宿主不新增图标，恢复成功。
  - Tk 测试进程两个窗口（同 PID，无原生图标）：隐藏第 1 个后宿主只有 1 个图标（uid=0），隐藏第 2 个后图标仍只有 1 个、LIST 2 条；发送托盘回调 `WM_TRAYCMD(0, NIN_SELECT)` 后两个窗口同时恢复、图标移除。
  - 完整构建脚本通过（493 条便携目录条目、ZIP/安装器校验、C++ policy + 三个 .NET 探针），D 盘安装后 493 个文件与 dist 哈希全部一致；配置保留且 `EnableTrayMinimize=true`、`EnableTrayModernCompat=true`、`ShowSystemTrayIcon=true`；无 `faults.log`。
- **2.1.4 发布物**：`dist\AppGroup-Setup-v2.1.4-x64.exe` 46,611,550 字节 SHA256 `4a15c5c9a13a6c380fe35234315f560a06ae12d0493952f9839f0cbb9f5d7712`；`dist\AppGroup-Fusion-2.1.4-win-x64.zip` 66,234,109 字节 SHA256 `5f3773f9a8506b424be7aab004527ce7c528cd926e282c9168b041c03f3f2600`；`dist
btray-source.zip` 36,758 字节 SHA256 `f4207e94dbf8e60250802207cb5ca9517fde0b3fcc9347f16176f5abfa052b87`。

## 2026-12-29 v2.1.5 右侧重力分组条可见性修复

- **现象**：设置中 `EnableRightGravityStrip=true`，`RightGravityStrip.exe` 与子窗口存在，但用户屏幕看不到。
- **根因**：把 WinForms 窗体设成 `WS_CHILD` 并 `SetParent` 到 `Shell_TrayWnd` 后，Windows 11 任务栏的 `Windows.UI.Composition.DesktopWindowContentBridge` 覆盖了该子窗口；`IsWindowVisible`、`WindowFromPoint` 都报告可见，`PrintWindow` 只有任务栏背景色，说明实际未绘制。
- **修复**：`RightGravityStrip` 改为独立无边框置顶弹窗（`WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE`），按同一测量好的任务栏空隙坐标用 `SetWindowPos(HWND_TOPMOST)` 显示在系统托盘左侧，不再 `SetParent` 到任务栏；悬停/单击/拖动排序/折叠/全屏隐藏/Explorer 重启重建逻辑不变。
- **操作面处理**：按用户“分组靠右、不要左边那一排”的要求，将左侧任务栏原先固定的 `杂.lnk / AI.lnk / 笔记.lnk` 取消固定（原文件备份在 `D:\AppGroupFusion_Backups\pinned_groups_before_right_gravity_2026-12-29\`）；左侧任务栏只保留普通应用图标，分组由右侧重力条呈现。
- **验证**：实机枚举到 `AppGroupRightStrip` 为顶层可见窗口，物理 rect `(1370,1145)-(1555,1195)`，样式含 `WS_EX_TOPMOST`，位于系统托盘 `TrayNotifyWnd` 左侧；`PrintWindow` 采样出现自绘底色 `0x1e2026`、按钮底色 `0x343844` 与图标颜色；`WindowFromPoint` 命中该窗口。完整构建 493 条目通过，D 盘安装后文件哈希全部一致，无 `faults.log`。
- **2.1.5 发布物**：`dist\AppGroup-Setup-v2.1.5-x64.exe` 46,628,889 字节 SHA256 `f123de7f0980bda81f489c9b58646cafed4e622d9a7e05c8ace329ba52b21acc`；`dist\AppGroup-Fusion-2.1.5-win-x64.zip` 66,234,205 字节 SHA256 `cd23b1ed6f55e6cfa1b8e14391a1a07f8d07274526e89272df041d59fdeeaae8`。

## 2026-12-29 v2.1.6 右侧重力条置顶层级修复

- **现象**：v2.1.5 改为顶层置顶窗后仍“有时候看到有时候看不到”。实测 `EnumWindows` 中 `Shell_TrayWnd` 与 `AppGroupRightStrip` 同为 topmost，点击任务栏/托盘后 Explorer 会把 `Shell_TrayWnd` 抬到同层的条目前面，遮住条子。
- **修复**：`RightGravityStrip.AttachAndSync` 在 200ms 的 placement tick 内每次都重新 `SetWindowPos(HWND_TOPMOST, SWP_NOACTIVATE|SWP_SHOWWINDOW)`（仅尺寸/缩放/主题/折叠变化时才加 `SWP_FRAMECHANGED` 并重绘），保持在最上层。
- **验证**：顶层条物理 rect `(1370,1145)-(1555,1195)` 可见；`GetTopWindow` 顺序初始条在任务栏前（above=true）；模拟 Explorer 抬升任务栏后条被压到其后（above=false），等待 0.6s 后条重新回到任务栏前（above=true）。
- **2.1.6 发布物**：`dist\AppGroup-Setup-v2.1.6-x64.exe` 46,631,447 字节 SHA256 `ff806ca79c9ad2b80c23ad92a6243d77a099129f08a66212dc8e94e33adb143a`；`dist\AppGroup-Fusion-2.1.6-win-x64.zip` 66,234,030 字节 SHA256 `19e10f4f24c1cccf6fa40411acc31975eb991d21d9f31c1b8df2c76b2766a3a0`。D 盘 493 个文件哈希一致、无 faults.log。

## 2026-12-30 v2.1.7 右侧分组条 R20 工程化整合

- **来源**：外部复核返回包 `D:\download\AppGroupFusion_RightStrip_R20_2026-12-29.zip`（216,106 字节，SHA256 `8a5ff8492614bccebcb9eac246e8ef5bd47074eacdee5b98ce137711018eeaae`）。结论为“可集成验证、不可直接部署”，R5（左侧固定分组图标自动迁移/恢复）保持未解决，功能继续默认关闭。
- **纠正证据误判**：上一版把 `--self-test` 的 `HIDDEN` 推测成 UIA 超时，但 R20 指出该文字只在预检阶段输出。新 helper 复测输出 `HIDDEN stage=preflight reason=fullscreen perMonitor=True`，当时前台是覆盖整屏的 Unity 游戏；这说明预检诊断确实分离了原因。
- **合入内容**：以 R20 的 19 个替换文件覆盖源码；新增 helper 源文件 `Interaction.cs / ProbeClient.cs / ScanPolicy.cs / ShellEvents.cs / StripData.cs / StripForm.cs`，helper 由约 948 行扩到 1832 行。`RightStripService` 改为串行转换与 Ready/Stop 命名事件；PopupWindow 识别 `AppGroup.RightStrip.v1` 标记并让条带请求走不抢前台、不直接开文件夹的分组网格路径；`HoverOpen` 增加条带命中短路；`NativeMethods.PositionWindowAboveTaskbar` 修正有符号多屏/底栏锚点与缩放 clamp；`verify_strip.py` 扩为 13 项契约检查。`tests/popup/check_popup.py` 同步接受新的 `LoadConfiguration(trace, stripCurrent)` 调用。
- **版本**：AppGroup、安装器、清单统一升到 2.1.7；`HoverOpen.Extension.json` 采用 R20 的 2.1.4（扩展独立版本）。备份位于 `D:\AppGroupFusion_Backups\pre_r20_integration_2026-12-29\`；安装前配置备份位于 `D:\AppGroupFusion_Backups\pre_v217_install_2026-12-29\`。
- **构建与检验**：
  - `verify_package.py` 校验 57 个包内文件通过；`stage.py` 对当前 v2.1.6 源码 19 个替换路径全匹配。
  - helper x64 Release 编译 0 警告 0 错误，`--test-logic` PASS；13 项 `verify_strip.py` 契约全 PASS；完整 `tools/build_windows.py --stage D:\AF217C --toolset v143` 通过：493 条便携目录、7 个扩展嵌入、安装器与 ZIP 校验全部通过。
  - v2.1.7 安装器静默安装到 D 盘用户目录，493 个文件与暂存区哈希全部一致；配置保留（`EnableRightGravityStrip=true` 等），无 `faults.log`。
  - 正常启动后为 `RightGravityStrip.exe --owner ... normal` 与 `--uia-worker <pid>` 两个进程；条带窗口物理 rect `(1370,1145)-(1555,1195)`，`GetPropW` 标记 `AppGroup.RightStrip.v1 = 1`，样式 `0x08010088`，`EnumWindows` 顺序在 `Shell_TrayWnd` 之前（在任务栏上层），当前为 3 组 185×50、全宽模式。
  - 只读 Windows 探针 `probe_windows.py --samples 20 --interval 1 --worker-smoke --require-visible`：20/20 CANDIDATE、20/20 full-match、0 HIDDEN、0 errors；helper 探针 p95 222 ms，墙钟 p95 297 ms。
  - 曾因强制结束旧进程留下 `.running` 而首次启动进入安全模式（helper 参数为 `safe`）；随后用 `PostMessage(WM_COMMAND 1002)` 正常退出、确认 `.running` 清除并重启，恢复 `normal`。
- **尚未自动化验证**：真实鼠标悬停/点击时序、拖动与外部释放手感、紧凑 chooser、快速点击任务栏、开始菜单/搜索/输入法浮层遮挡、F11/无边框全屏、Explorer 重启、100–200% DPI 与混合 DPI 多屏、竖排/副屏/自动隐藏任务栏、提权宿主、只读/便携副本；这些保留为手动验收项。R5 未实现自动 unpin/恢复，用户此前手动取消固定的分组快捷方式仍依赖外部备份。
- **2.1.7 发布物**：`dist\AppGroup-Setup-v2.1.7-x64.exe` 46,636,290 字节 SHA256 `72dd377000c1a95384650bd8ee9f8f2ea7c92f9091fcb81c17f5a0fb94e10c83`；`dist\AppGroup-Fusion-2.1.7-win-x64.zip` 66,246,716 字节 SHA256 `e6c0c37b15bf4f7afdd40ba423fc621ffda37dcf8ea1ce6dc9a083787d6422d2`；`dist\rbtray-source.zip` 36,758 字节 SHA256 `f4207e94dbf8e60250802207cb5ca9517fde0b3fcc9347f16176f5abfa052b87`。
