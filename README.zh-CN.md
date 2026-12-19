# PdxTouch

[English reference](README.md)

每台设备持有一个 `PdxPanel`。宿主负责枚举设备、打开连接、读取报告、保留帧内边沿和上报 IO。核心负责解析新款 PDX、AT32 和 FLTouch 两种布局的报告、组帧、坐标映射、手指追踪和超时。运行时代码不依赖 Unity、WinUSB 或游戏程序集。

## 独立构建与测试

安装 .NET 9 SDK，从本仓库根目录执行以下命令。第一次还原需要联网获取测试工具和参考程序集，运行测试无需连接设备。

```sh
dotnet build Build~/PdxTouch.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release -p:EnableSpan=false
```

构建目标为 net472 和 netstandard2.1。最后一条命令验证旧版 Mono 使用的数组路径，会跳过仅面向 Span 的切片测试。测试覆盖报告边界、跨包与重同步、全部 34 区、动态调参、断线和稳态内存分配。

## 子模块接入

两个父仓库固定相同提交。相对 URL `../PdxTouch` 按父仓库的 origin 解析。未推送时应在同一父目录下保存三个仓库。若 origin 指向其他位置，应在本地配置子模块 URL 覆盖，避免提交绝对路径。

- MajdataPlay 放在 `Assets/Plugins/PdxTouch`，消费方 asmdef 引用 `PdxTouch`。父仓库保留子模块目录的 .meta，子模块内部资产与 .meta 配对。Unity 忽略 Build~ 和 Tests~。
- AquaMai 放在 `ThirdParty/PdxTouch`，通过 AquaMai.Mods.csproj 的 Compile 项链接 Runtime 下的 .cs。无需额外加载 DLL。
- 其他 .NET 宿主可引用 Build~ 下的类库项目。源码和编译后的 DLL 仅选择一种方式。

## 每帧调用

```csharp
var panel = new PdxPanel(
    new TouchSettings(radius: 30, b: 20, e: 25, timeoutMilliseconds: 20),
    (mask, ticks) => PublishToHost(mask, ticks));
var endpoint = panel.Bind(interfaceNumber);
panel.Feed(buffer, bytesRead);
panel.Poll();
panel.Disconnect();
```

示例中的设备参数和发布函数由宿主提供。绑定后，每次 USB 读操作都传实际长度。每次取游戏帧快照前都调用 Poll，即使这一帧没有数据。断开时先停止旧设备的报告投递，再调用 Disconnect。所有操作与宿主快照使用同一把设备锁。回调同步执行，不可重入。低层 IPdxSink 的批次引用只在回调内有效。

| 事项 | 约定 |
| --- | --- |
| 物理位序 | A 为 0–7，B 为 8–15，C1/C2 为 16/17，D 为 18–25，E 为 26–33。MajdataPlay 的 34 号槽保持关闭 |
| 时间戳 | 使用 Stopwatch 单调时钟。每次发布都交给宿主保留边沿，仅读最终掩码会丢掉短按 |
| 触摸配置 | Configure 接受完整的不可变 TouchSettings，立即重算已按下触点并保留原始更新时间。基础半径与分区偏移相加，最低取零 |
| 坐标 | 默认 X 从 18432 到 0，Y 从 0 到 32767，映射到 1440 画布后交换两轴。超出范围返回零 |
| 超时 | 各手指独立计时，默认超过 20 ms 后在轮询时释放。延长超时不会复活已过期的手指 |
| 连接配置 | UsbConnectionOptions 供宿主在下次连接时读取，包括 VID/PID、标识、接口、读端点、读取超时和自动挂起。默认 3356:3003，读超时 100 ms |

接口 1 对应新款 0x82，报告最短 61 字节，逐槽增量更新。接口 0 对应 AT32 0x81，报告最短 62 字节，根据宽高判断按下，先提交显式释放，收齐后用整帧替换。两者都是报告 ID 2，最长 64 字节。新帧头会丢弃旧半帧，孤立续包被忽略。Feed 返回 true 包括已接收但尚未凑齐的片段，返回 false 不等于全部释放。

## FLTouch 接入

FLTouch 默认使用 VID 0x227D、PID 0x0103、接口 0 和端点 0x81。AT32 也用接口 0，直接调用 `Bind(0)` 会选择 AT32。FLTouch 每次打开设备后都要重新协商布局。

```csharp
var panel = new PdxPanel(
    new TouchSettings(radius: 20, b: 25, e: 30,
        timeoutMilliseconds: FlTouchProtocol.TimeoutMilliseconds),
    PublishToHost);
var layout = FlTouchProtocol.Initialize(device.ControlTransfer, out var detail);
panel.BindFlTouch(layout);
panel.Feed(buffer, bytesRead);
panel.Poll();
// 先停止旧连接的报告投递。
panel.Disconnect();
```

宿主提供符合 `FlTouchControlTransfer` 签名的同步控制传输函数。核心先查询特性报告 3，再写入特性报告 4 以启用多点模式。任一步失败均抛出 `InvalidOperationException`，由宿主关闭候选连接。可选的 HID 描述符读取或识别失败时回退到 Eraser，原因见 `detail`。离线重放可直接调用 `BindFlTouch` 指定布局，也可以用 `PdxDecoder.CreateFlTouch(layout, sink)` 直接接收触点。

两种 FLTouch 布局的报告 ID 均为 2，最长 64 字节，偏移 1 为首包触点总数，续包填零，偏移 2 开始存放触点。Eraser 最多 6 个 10 字节槽位，宽或高非零表示按下。Compact 最多 10 个 6 字节槽位，非零状态（包括 0x04）表示按下。只要求当前应读取的槽位完整，允许省略填充。截断报告会丢弃未完成帧，无头续包忽略。先发布显式释放，整帧收齐后再替换全部触点。

两端为 FLTouch 配置 100 ms 的手指超时。诊断时可读取 `LastFlReport` 的处理结果、所需长度、丢弃数量、有效槽位数和剩余触点数。通过 `FingerExpired` 接收轮询或校准时的超时手指编号，回调中不可重入。

协议及坐标来源、英文 API 示例和上游许可证见 [README](README.md) 与 [LICENSE.AquaMai](LICENSE.AquaMai)。真实驱动、硬件时延和多面板布线需在目标设备验证。
