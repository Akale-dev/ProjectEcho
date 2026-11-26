# 97｜M3 Lite 界面层重构（工作代号 M3Q）

2026-11-26 · 分支 `claude/m3q-lite-ui`，基线 M3P Lite `3aeea23`。本轮只做界面层：配色、控件、页面结构和与之直接相关的界面代码。采集、存储、混音、导出器、转写服务和 CaptureHost 没有改动。版本显示仍为 `Ver. M3P Lite`，正式版本名待用户确定，"M3Q"只是文件和证据目录用的工作代号。

设计稿（用户已确认方向）：<https://claude.ai/artifact/1g5sua7tcqJFgtXbJDdtj7>。用户明确的界面要求见本文末尾。

## 界面现在的结构

| 位置 | 内容 |
| --- | --- |
| 工具栏（自绘标题栏，44 DIP） | 左：标识、名称、版本。中：`录音 / 会议库` 分段导航。右：录音状态胶囊、设置、窗口按钮。录音、暂停、保存期间胶囊在所有页面可见，工具栏下沿有一条强调色线，`录音` 分段带圆点。 |
| 录音页 | 左栏「本场设置」：录制模式分段、来源列表（可搜索）、麦克风开关与设备、自动结束、标题与项目。右栏「录音台」：状态行；居中的大计时；紧贴按钮上方的电平面板（`LevelMeterPanel`），两路电平条通栏、高 18 DIP、带峰值保持，共用 -60 到 0 dB 刻度；开始按钮，录音中换成暂停、标记、停止并保存。底部一条为上一场录音的录后处理回执。 |
| 会议库 | 左侧会议列表（搜索、刷新、筛选、导入）。右侧为所选会议，四个目的地：`回听与校订 / 识别与导入 / 导出 / 资料与日志`。回听与校订页底部是共用播放条。 |
| 设置 | 保存位置、外观（主题、语言、字体）、环境、最近诊断信息。 |

原来的五个会议标签和转写内三个子标签仍然存在，只是不再显示标签头；新导航映射到原索引，所以按索引导航的既有代码和测试继续有效。

| 新目的地 | `MeetingTabs` | `WorkspaceTabs` |
| --- | --- | --- |
| 回听与校订 | 3 | 1 |
| 识别与导入 | 3 | 0（导入表单在右侧面板；索引 2 时导入表单独占） |
| 导出 | 1 | 不变 |
| 资料与日志 | 0（日志面板在右侧；索引 4 时只显示日志面板） | 不变 |

原只读回听列表（`MeetingTabs` 索引 2）保留，`NavigateTo(5)` 仍可到达，新导航不再指向它。

## 改了哪些文件

| 文件 | 改动 |
| --- | --- |
| `App.xaml` | 全部画刷、控件样式和模板重写：按钮、分段控件、开关、弹出菜单、输入框、搜索框、列表行、滑块、滚动条、进度条。 |
| `Ui.cs`（新） | 附加属性 `Ui.Radius`、`Ui.State`；`PeakMeter` 分段电平条，保持峰值约 0.9 秒后回落。仍接收原来的 0..1 显示值。 |
| `MainWindow.xaml` | 整体重排。所有原有 `x:Name` 保留。类型有变化的见下表。 |
| `TranscriptionView.xaml`、`.xaml.cs` | 校订页改为列表加右侧编辑栏；识别页精简；导入表单移到侧栏。去掉了按高度手算列表的代码。 |
| `MainWindow.Navigation.cs` | 导航、主题表（浅色、深色、高对比）、窗口按钮、会议目的地映射、录音台显示。 |
| `MainWindow.VisualLayer.cs`（新） | 来源搜索、会议搜索、打开刚录的会议、分段导出开关、外观偏好读写。 |
| `MainWindow.Replay.cs` | 校订页"正在播放"高亮（`FollowReviewPlayback`）；校订页左右方向键快退快进 5 秒。 |
| `MainWindow.Transcription.cs` | `TranscriptRow` 增加 `Text`、`IsPlaying`。 |
| `Localization/*-m3q.json`（新） | 新增界面文字的简、繁、英三套。 |
| `scripts/Resolve-UiText.ps1`（新） | 写 XAML 时用 `@@简体原文@@` 占位，脚本换成对应的 `Loc…` 资源键并列出缺翻译的文字。 |
| 冒烟测试 | 见「测试」一节。 |

类型变了、名字没变的控件：

| 控件 | 原类型 | 现类型 | 说明 |
| --- | --- | --- | --- |
| `ModeBox`、`AutoStopMinutesBox`、`ExportFormatBox` | `ComboBox` | `ListBox`（分段样式） | 仍是 `Selector`，`SelectedIndex` 语义不变；子项由 `ComboBoxItem` 变为 `ListBoxItem`。 |
| `SourceBox`、`EndpointBox` | `ComboBox` | `ListBox`（行样式） | 仍用 `ItemsSource`、`SelectedItem`。 |
| `RemoteLevel`、`MicLevel` | `ProgressBar` | `PeakMeter` | 仍是 `RangeBase`，`Value` 0..1。 |
| `MicOffMark`、`MicIconBody` | `Image` | `Grid` | 开关的关、开两种画法；代码只切换可见性，逻辑未动。 |
| `SelectionPanel` | `StackPanel` | `Grid` | 只用到 `IsEnabled`。 |

仍在但不再显示的元素：`ScopeText`（来源范围句子，现作为状态胶囊的提示文字）、`PageContextText`、转写视图里的小播放条一组控件（镜像，处理函数仍挂着）、`MaxBytesBox`、`MaxSecondsBox`、`OverlapBox`（导出器仍读它们，由可见的分段字段同步）。

## 行为上的变化

1. **导出默认不分段。** 原来始终按 20 MB、30 分钟、重叠 5 秒分片。现在「分段保存」开关默认关闭，三个隐藏字段为 64 GiB、86400 秒、0 秒，即导出器允许的上限，实际得到单个文件。打开开关后按 MB、分钟、秒填写，换算后写入隐藏字段。导出器本身未改。
2. **点会议不再跳到资料页。** 留在当前会议目的地；首次进入落在回听与校订。
3. **启动后先显示录音页。** 原来启动落在会议库。会议库仍在启动时自动刷新。
4. **未选会议时显示占位。** 会议库右侧只显示「选择一场会议」（库为空时为「还没有会议」）和「导入已有录音…」按钮；被盖住的控件仍在界面树里，状态不变，只是退出 Tab 顺序。来源列表为空时显示「没有检测到使用声音的应用」，搜索无结果时显示「没有匹配的进程」；未选麦克风时下拉框显示「选择麦克风」。麦克风仍然不会被自动选中。
5. **麦克风由图片按钮改为开关。** 点击处理、同意与确认流程未改。
6. **主题和字体选择会保存**到语言偏好同目录的 `appearance.json`。隔离测试窗口不读不写。
7. **字体不随包。** 优先链为 `SF Pro → PingFang SC → Segoe UI → Microsoft YaHei UI`，用户电脑上装了哪个用哪个；设置里可改回系统字体。仓库与发行包不包含任何字体文件。

## 留给后续实现的部分

以下控件已按设计稿画好并命名，目前 `Visibility="Collapsed"`、没有事件处理：

| 功能 | 已有的界面骨架 | 需要的实现 |
| --- | --- | --- |
| 定时录音 | `StartModeBox`、`SchedulePanel`（`ScheduleDateBox`、`ScheduleDateText`、`ScheduleHourBox`、`ScheduleMinuteBox`、四个快捷按钮、`ScheduleSummaryText`、`ScheduleRelativeText`、`ScheduleRestartBox`、`ScheduleKeepAwakeBox`）、`ScheduleConfirmButton`、`ScheduleArmedPanel`（`ScheduleCountdownText`、`ScheduleArmedTimeText`、三条检查文字）、`ScheduleArmedActions`（立即开始、修改时间、取消预约） | 调度与持久化。用户已定：只做单次预约；程序重启后保留预约；到点时应用已重启，默认按同一程序重新匹配。等待期间不得打开采集流或麦克风。预约时工具栏胶囊应显示预约时间。 |
| 全部进程列表 | 来源列表与搜索框已就位 | 目前列表只含有音频会话的进程。需要枚举全部进程并加「有音频会话 / 全部进程」范围切换；未发声的进程也要能选。 |
| 等待预约时阻止睡眠 | `ScheduleKeepAwakeBox` | 系统调用与释放。 |
| 拖放导入录音 | 无 | 会议库接受拖入 WAV、MP3、M4A。 |
| 工具栏识别进度胶囊 | 无 | 识别进行时在工具栏显示进度并可跳转；目前只有列表行里的「识别中…」。 |

显示这些骨架的方法见 `MainWindow.M3qVisualShots.cs` 中的定时录音两张截图。

## 测试

环境：Windows 11 build 26300，x64，SDK 10.0.401，Debug 构建。全部为合成数据和不采集的隔离窗口；没有启动采集、没有打开麦克风、没有运行识别引擎，回放检查只静音播放合成文件。

| 检查 | 结果 | 证据（`lite/.local/M3Q/`） |
| --- | --- | --- |
| 构建 `ProjectEcho.App`（Debug） | 0 警告 0 错误 | `../m3q-build.log` |
| 单元回归 `tests/ProjectEcho.Tests` | 384 通过，0 失败 | `unit-regression.log` |
| WPF 界面冒烟，33 个入口 | 29 通过，4 失败 | `smokes-final4/summary.json` |
| 同样 4 个入口在 M3P 基线源码上 | 同样失败 | `baseline-smokes/` |
| 界面截图 21 张（浅色、深色、最小窗口、无来源、录音中、暂停、定时骨架、未选会议） | 已生成，录音页、校订页、识别页、空状态和定时骨架逐张看过 | `shots-162139399/` |
| 正常启动一次（真实窗口、真实来源枚举），抓取本程序窗口后正常关闭 | 窗口与自绘标题栏正常，退出后无残留进程 | `real-window.png` |

4 个失败入口都不是产品功能缺陷，也都不在 M3P 交付时的 19 项清单里（`.local/M3P/bundled-ui-summary.json`）；它们在导出的 M3P 基线（`git archive codex/m3p-lite`，同机同法构建运行）上结果相同：

| 入口 | 失败原因 |
| --- | --- |
| `--export-history-smoke` | 测试读取 `.local/TestResults/M3D-EndpointFix/…` 下某次旧测试留下的文件，本工作树没有。测试自身应生成夹具。 |
| `--m3-replay-smoke`、`--m3-whisper-progress-smoke` | 必须用 `--audio` 传入音频文件，本轮没有传，实际是未运行。 |
| `--playback-smoke` | M2 时期的检查，已过时。现在每次打开文件都会新建播放器对象（`ReplaceTranscriptPlayer`），测试却在点击播放前把事件挂在旧对象上，所以等不到「已打开」。报告里播放位置走到了文件末尾，说明播放本身正常。播放功能由 `--m3n-playback-smoke`、`--m3k-timestamp-input-smoke` 覆盖并通过。 |

建议在下一轮后端工作里顺手清理，优先级低：`--playback-smoke` 已被新测试取代，可删除或改为在播放器创建后再挂事件；`--export-history-smoke` 改为自己生成夹具；两个 `--audio` 入口用合成音频跑一次，或并入交付清单时写明所需参数。

M3P 交付时在 1920×1000 英文界面失败的 `--m3j-compact-layout-smoke`（验收表 T263）现在通过，但它的断言已按新布局重写，见下表，不能当作同一检查的修复。

### 改过断言的冒烟测试

这些测试原来写死了旧布局的尺寸或位置。隐私、锁定、数据不变这类断言全部保留；只把布局断言换成新布局上的等价检查。

| 文件 | 原断言 | 现断言 |
| --- | --- | --- |
| `M3hUiSmoke` | 麦克风为 76×76 图片按钮，关闭标记 64×64 | 麦克风为 36×22 开关，关、开两种画法互斥显示 |
| `M3gUiSmoke` | 麦克风按钮内容是 `Image` | 内容是开关画法，其余不变 |
| `M3hPreviewSmoke` | 电平条用指定的 `ProgressBar` 样式 | 电平条是 `PeakMeter`，取值 0..1，纯色画刷，保持峰值不低于当前值 |
| `M3jCompactLayoutSmoke` | `ScopeText` 可见；麦克风 76/64；状态卡占比；页眉高度随页面变化 | 来源列表与模式可见且范围文字非空；开关 36×22；四种窗口尺寸、三种语言下，开始按钮、来源、麦克风、自动结束、标题和录后处理回执都不用滚动即可见；工具栏恒为 44 |
| `M3jUiSmoke` | 标识在侧栏 | 标识在工具栏，工具栏高度 44 |
| `M3jTranscriptEditingSmoke` | 时间框在文字框下方同一行 | 时间框在右侧编辑栏、文字框上方 |
| `M3kTimestampInputSmoke` | 时间列宽恰为 118 | 时间列宽不小于 118 |
| `M3mAutoStopSmoke` | 自动结束控件位于旧卡片坐标内 | 位于「本场设置」卡片内且不被裁切 |
| `M3nPlaybackSmoke` | 回听页与校订页各有一套播放条 | 两页共用 `ReplayPlayerBar` |
| `M3dTranscriptVersionSmoke` | 用校订页自带的进度条；回听页含版本选择器 | 用共用进度条；版本选择器在导出页 |
| `M3dNavigationSmoke` | 在设置页点侧栏会议行；语言按钮左对齐 | 会议列表只在会议库页，改为在该页点击；去掉对齐检查 |
| `M3cLibrarySmoke` | 侧栏五个按钮左缘对齐 | 导航与语言控件在最小窗口内可见、不越界 |
| `M3eUiSmoke` | 语言按钮是侧栏页脚最后一项；识别按钮父容器是 `WrapPanel` | 语言控件存在且设置入口可见；父容器是任意 `Panel`，仍须排第一并使用主按钮样式 |
| `LayoutSmoke` | `ScopeText` 只在录音页与设置页可见 | 开始按钮只在录音页；播放条只在回听列表与校订页 |
| `TranscriptionSmoke` | 选中会议后立即检查按钮状态 | 先等会议打开时的版本读取完成再检查 |

### 没有做的检查

- 真实会议、真实采集、真实麦克风：未做，没有授权。
- 实际启动后的鼠标键盘操作、原生文件对话框、拖动与最大化、系统缩放切换：未做。真实窗口只启动并抓图一次；其余截图来自隔离窗口的 WPF 渲染。
- Release 发布、便携包、四进程启动、clean Windows、目标机：未做。本轮没有打包。
- 繁体、英文界面：冒烟测试覆盖了切换和不溢出，没有逐页看截图。

## 用户对界面的明确要求

- 配色用 Claude 风格（象牙白、石板黑、陶土橙），控件偏 macOS 风格。
- 不要防御性、解释性的小字。控件旁只留状态和操作；必须告知的后果放到触发时的提示里。
- 电平条要带峰值保持。
- 来源必须能选任意进程，超出可见行数时用滚动列表加搜索，不用下拉菜单。
- 录音开始后所有页面都要能看到正在录音的标志。
- 导出分段默认关闭，打开后才显示分段参数。
- 窗口默认 1280×720。
