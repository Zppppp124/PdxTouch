# AGENTS.md

本文件适用于 PdxTouch 仓库及其子目录。更深层的 `AGENTS.md` 优先。作为子模块开发时，宿主的接入代码和子模块指针遵循宿主仓库的约定。

## 开始工作

- 先运行 `git status --short --branch`，保留已有改动。阅读 [中文说明](README.zh-CN.md)、[英文接口说明](README.md) 和目标模块的测试。
- PdxTouch 的纯托管核心只处理报告、触点、坐标、时间和配置。SDK 管理发现、会话与驱动，可选 Windows 层提供 WinUSB。日志落盘、玩家分配、配置持久化、帧内边沿和 IO 上报由宿主负责。
- 独立开发和测试不需要克隆宿主、安装 Unity 或连接触摸设备。修改公开接口前，核对 AquaMai 和 MajdataPlay 的调用方式。

## 代码与测试位置

| 修改内容 | 运行时代码 | 回归测试 |
| --- | --- | --- |
| 接口号、端点、报告解析和 AT32 组帧 | `Runtime/PdxDecoder.cs` | `Tests~/DecoderTests.cs` |
| FLTouch 多点模式和 HID 描述符 | `Runtime/FlTouchProtocol.cs`、`Runtime/FlTouchDescriptor.cs` | `Tests~/FlTouchProtocolTests.cs` |
| FLTouch 布局、组帧和诊断信息 | `Runtime/PdxDecoder.cs`、`Runtime/FlTouchReportInfo.cs` | `Tests~/DecoderTests.cs`、`Tests~/PanelTests.cs` |
| 手指追踪、超时、重配置和掩码发布 | `Runtime/PdxPanel.cs` | `Tests~/PanelTests.cs` |
| 坐标校准、分区半径和多边形 | `Runtime/TouchSettings.cs`、`Runtime/SensorMapper*.cs` | `Tests~/MappingTests.cs`、`Tests~/PanelTests.cs` |
| USB 连接参数与校验 | `Runtime/UsbConnectionOptions.cs` | `Tests~/ConnectionTests.cs` |
| 自动与手动驱动、重连、状态通知和配置 | `Sdk/*.cs` | `Tests~/TouchDeviceTests.cs`、`Tests~/FakeTransport.cs` |
| Windows 设备枚举、WinUSB 和原生布局 | `Windows/*.cs` | `Tests~/WinUsbTests.cs` |

## 兼容性与代码风格

- 运行时代码使用 C# 9，同时兼容 `net472` 和 `netstandard2.1`。命名空间、程序集名和 Unity asmdef 名按层对应 `PdxTouch`、`PdxTouch.Sdk`、`PdxTouch.Sdk.Windows`。依赖方向为 Windows → Sdk → Runtime。核心不引用游戏程序集、UnityEngine、原生库或外部 NuGet 包。保持 asmdef 的 `noEngineReferences` 为 true、`autoReferenced` 为 false。
- 新增运行时源文件放在 `Runtime/`、`Sdk/` 或 `Windows/` 直属层级。独立项目和 AquaMai 都用各目录的 `*.cs` 收集源码，放入子目录会导致不同构建包含的文件不一致。
- Windows 层只公开 `TouchDeviceFactory.Create`。具体传输类、枚举、原生句柄和管道操作保持私有，在源码链接的宿主中也不能作为通用 USB 工具使用。
- 保留 `Feed(byte[], int)`。仅在 `UNITY_6000_0_OR_NEWER || PDX_SPAN` 下公开 Span 重载。两条入口共用解码逻辑，避免旧 Mono 宿主依赖 `System.Memory`。
- 遵循 `.editorconfig` 和 `.gitattributes`。C# 使用 4 空格、CRLF、块级命名空间、命名空间外的 `using` 和 `#nullable enable`。控制流使用花括号。用英文 XML 注释说明成员用途、参数、返回值和异常。
- 保留 `Build~/` 和 `Tests~/` 的目录后缀，避免 Unity 导入构建与测试代码。Unity 可见的文件和目录与 `.meta` 成对增删或移动，移动时保留 GUID。子模块根目录的 `.meta` 由宿主维护。
- 保留 `LICENSE.AquaMai` 及协议、坐标表的来源说明。调整布局时说明坐标依据，核对物理位序和边界命中。

## 必须保持的输入语义

- 每个物理连接独占一个 `PdxPanel`。SDK 或直接使用核心的宿主在同一把设备锁下串行调用 `Bind` / `BindFlTouch`、`Feed`、`Configure`、`Poll`、`Disconnect` 和帧采样。回调同步执行，避免重入或抛出异常。`IPdxSink` 批次只在回调期间有效。
- 自动驱动由 SDK 负责读取、重试与定时过期。手动模式不启动线程或定时器，由宿主调用 `TryConnect`、`ReadOnce`、`Poll` 和 `Disconnect`。USB 等待和释放句柄必须在状态锁外执行，取消后丢弃迟到的报告。
- 每次 `Feed` 只处理一次 USB 传输的有效字节，按小端读取。报告 ID 为 2，最大 64 字节。PDX 接口 1 对应新款 0x82，最短 61 字节。接口 0 对应 AT32 0x81，最短 62 字节。无效报告不得读到缓冲区残留数据。
- `Feed` 返回 true 可能只收到了半帧，返回 false 表示忽略该报告。两者都不能代替触点回调。断线时先停止旧连接投递，再调用 `Disconnect()`，重连后重新绑定接口。
- 新款按槽位顺序逐指发布，跳过状态零，按最低位判断按下。AT32 按宽或高非零判断按下，先提交显式释放，收齐后再整体替换。新帧头丢弃未完成帧，无头续包忽略。
- FLTouch 每次连接后通过传输层回调协商多点模式和 HID 布局，使用 `BindFlTouch` 绑定。Eraser 由宽高判断按下，Compact 由非零状态判断按下。偏移 1 为总数，2 起为槽位，按实际槽位长度校验。默认超时为 100 ms，保留截断与超时诊断。
- 输出 `ulong` 的低 34 位。A 对应 0–7，B 对应 8–15，C1/C2 对应 16/17，D 对应 18–25，E 对应 26–33。保留两个中心位和同区多指覆盖。每次发布都要传递给宿主，即使一次传输内先按下再松开，也不能只上报最终掩码。
- 使用 `Stopwatch` 时间戳。每帧采样前调用 `Poll()`，即使没有新报告。触点年龄严格大于超时阈值才过期。重配置立即重映射仍有效的触点，不刷新最后物理更新时间，也不复活过期触点。USB 读超时与手指超时相互独立。
- 复用触点和批次存储。解码、映射和轮询热路径避免 LINQ、装箱、临时集合、字符串格式化及每帧分配。

## 验证与交付

行为变化和缺陷修复应在对应 NUnit 测试中补充回归用例。用 `Tests~/Reports.cs` 独立构造报告，用注入的单调时钟推进时间。不要依赖真实等待或用生产解码器生成预期值。

使用 .NET 9 SDK，在仓库根目录运行以下命令。运行时代码改动需覆盖两个目标框架和两条输入路径。

```sh
dotnet build Build~/Windows/PdxTouch.Sdk.Windows.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release -p:EnableSpan=false
```

最后一条命令在 .NET Standard 构建上验证数组路径，省略 Span 专用测试。它不能证明 .NET Framework、Unity Player 或真实硬件已通过验证。

- 公开 API、配置默认值、协议语义或接入流程改变时，同步更新两份 README。涉及宿主时，分别检查 AquaMai 的 `ThirdParty/PdxTouch` 源码接入与打包烟雾测试，以及 MajdataPlay 的 `Assets/Plugins/PdxTouch` 程序集引用和 Windows 目标下的 EditMode、PlayMode 测试。
- 宿主按提交固定子模块版本。核心变更先在本仓库提交，任务涉及宿主升级时再分别更新指针。不要把本机绝对路径、SSH 别名或游戏引用 DLL 写入仓库。
- 完成前运行 `git diff --check`、`git status --short` 并核对最终差异。排除 `bin/`、`obj/`、`TestResults/`、本地配置、日志和设备捕获数据。
- 提交前检查 `git diff --cached` 和 `git diff --cached --check`。使用英文 Conventional Commits，主题使用小写祈使句、无句号、最多 72 个字符。正文说明动机和兼容性影响，每行最多 72 个字符。每次提交聚焦一个逻辑变更并包含对应测试。不要将 AI 工具列为共同作者。未经明确要求不推送或改写历史。
- 交付时说明改动、实际运行的命令和结果，区分独立测试、宿主集成与真机验证，明确列出未验证项。
