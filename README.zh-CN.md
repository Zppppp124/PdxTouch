# PdxTouch

[English reference](README.md)

PdxTouch 将新款 PDX、AT32 和 FLTouch 报告转换为有序的 34 位物理传感器掩码和单调时间戳。每台面板使用独立的 `TouchDevice`。宿主根据自己的 IO 循环选择驱动模式，负责玩家分配、帧内边沿缓存和上报。

| 程序集 | 职责 |
| --- | --- |
| `PdxTouch.Sdk` | 设备发现、协议选择、FLTouch 握手、读取、超时调度和事件 |
| `PdxTouch.Sdk.Windows` | 可选 WinUSB 实现，支持按序列号和 USB 端口匹配 |
| `PdxTouch` | 独立的纯托管核心，提供解析、映射、追踪和离线回放能力 |

三个程序集均可脱离 Unity 构建。只有 Windows 适配层调用系统原生 API。

Windows 层只公开 `TouchDeviceFactory.Create(options, clock)`，其中时钟参数可选。返回的 `TouchDevice` 负责设备发现和 IO。即使宿主直接编译 SDK 源码，具体的 WinUSB 传输类、设备路径和原生句柄也保持私有。原先引用 `WinUsbTransport.Instance` 的触摸适配器请改用工厂。其他外设自行管理 USB 连接。自定义传输层仍可调用 `new TouchDevice(options, transport, clock)`。

## 自动驱动

AquaMai 使用该模式。SDK 创建一个后台读取线程，负责发现和重连。即使读取阻塞，单次定时器也会按触点到期时间唤醒。示例在按下回车后停止。

```csharp
using System;
using PdxTouch;
using PdxTouch.Sdk;
using PdxTouch.Sdk.Windows;

var options = new TouchDeviceOptions(
    new TouchSettings(radius: 20, b: 25, e: 30),
    connection: new UsbConnectionOptions(identifier: "2.2"));
using var device = TouchDeviceFactory.Create(options);
device.StateChanged += mask => Console.WriteLine($"0x{mask:X}");
device.Start();
Console.ReadLine();
device.Stop();
```

省略标识时选择首台匹配设备。默认每 1000 ms 重试，设置 `autoReconnect: false` 仅尝试一次。`Stop()` 中断读取并等待线程退出，随后可以再次启动。`Dispose()` 永久释放实例。

## 手动驱动

MajdataPlay 已有 IO 线程和逐帧回调，使用手动模式时 SDK 不创建线程或定时器。以下示例由宿主提供 `Publish(ulong mask, long ticks)`、取消令牌 `token` 和无参的帧快照操作 `FreezeFrame`。

```csharp
var options = new TouchDeviceOptions(
    new TouchSettings(radius: 30, b: 20, e: 25), TouchDriveMode.Manual);
using var device = TouchDeviceFactory.Create(options);
device.StateUpdated += Publish;

// 在宿主 IO 线程执行一轮连接，重试由宿主调度。
try
{
    if (device.TryConnect(token))
    {
        while (device.ReadOnce(token)) { }
    }
}
finally
{
    device.Disconnect();
}
```

游戏线程每帧调用 `device.Poll(FreezeFrame)`，无新报告时也要调用。它在同一把锁下先释放过期触点，再截取快照。两个循环均停止后再释放设备。宿主若已为取消令牌注册 `Disconnect`，可用无参 `ReadOnce()` 避免逐包注册。USB 读取超时返回 true，断线返回 false。已有报告投递机制时，可在 `TryConnect` 后用手动 `Feed` 代替 `ReadOnce`。同一实例只允许一个驱动者。

## 事件和配置

- `StateChanged` 逐次发出掩码变化，包括同一包内的按下和释放。`StateUpdated` 携带 Stopwatch 时间戳，也会收到未变化的轮询状态。仅读 `CurrentState` 会漏掉短按。
- `Connected` 表示初始化完成。`Disconnected` 在必要的释放事件后触发。可选 `Diagnostic` 包含 USB 原始报告，按需订阅。回调同步执行，可能来自读取线程或定时器线程。回调内可以读取属性，避免阻塞或重入驱动方法。游戏引擎操作转交主线程。
- `TouchDeviceType.Auto` 优先尝试配置的产品，未固定接口时再尝试 FLTouch。指定标准 FLTouch VID/PID 时一定会执行握手。可用 `Pdx`、`At32` 或 `FlTouch` 限制协议。FLTouch 默认复用校准并使用 100 ms 超时，可通过 `flTouchSettings` 覆盖。
- `Configure(newOptions)` 立即重映射已按下的触点，USB 参数在下次发现设备时生效。驱动模式在实例生命周期内固定。每次连接都会重新协商布局并清除旧触点。
- 自定义传输层实现 `ITouchTransport`、`ITouchInterface` 和 `ITouchConnection`。释放句柄时必须能安全中断挂起的 IO。在其他操作系统上 WinUSB 枚举返回空列表。

## 独立构建与测试

安装 .NET 9 SDK，从本仓库根目录执行以下命令。第一次还原需要联网获取测试工具和参考程序集，运行测试无需连接设备。

```sh
dotnet build Build~/Windows/PdxTouch.Sdk.Windows.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release -p:EnableSpan=false
```

以上命令构建全部三层，目标为 net472 和 netstandard2.1。最后一条命令验证旧版 Mono 使用的数组路径，会跳过仅面向 Span 的切片测试。测试覆盖报告边界、跨包与重同步、全部 34 区、动态调参、断线和稳态内存分配。模拟设备覆盖重试、取消、阻塞和迟到的读取、重新协商布局。原生结构布局检查限于当前进程架构。

## 子模块接入

两个父仓库固定相同提交。相对 URL `../PdxTouch` 按父仓库的 origin 解析。未推送时应在同一父目录下保存三个仓库。若 origin 指向其他位置，应在本地配置子模块 URL 覆盖，避免提交绝对路径。

- MajdataPlay 放在 `Assets/Plugins/PdxTouch`，消费方 asmdef 引用 `PdxTouch`、`PdxTouch.Sdk`，Windows 分支额外引用 `PdxTouch.Sdk.Windows` 并用平台条件编译保护调用。父仓库保留子模块目录的 .meta，子模块内部资产与 .meta 配对。Unity 忽略 Build~ 和 Tests~。
- AquaMai 放在 `ThirdParty/PdxTouch`，通过 AquaMai.Mods.csproj 的 Compile 项链接 `Runtime/*.cs`、`Sdk/*.cs` 和 `Windows/*.cs`。无需额外加载 DLL。
- 其他 .NET 宿主可引用 Build~ 下的类库项目。源码和编译后的 DLL 仅选择一种方式。

## 直接调用核心

```csharp
var panel = new PdxPanel(
    new TouchSettings(radius: 30, b: 20, e: 25, timeoutMilliseconds: 20),
    (mask, ticks) => PublishToHost(mask, ticks));
var endpoint = panel.Bind(interfaceNumber);
panel.Feed(buffer, bytesRead);
panel.Poll();
panel.Disconnect();
```

示例中的设备参数和发布函数由宿主提供。绑定后，每次 USB 读操作都传实际长度。每次取游戏帧快照前都调用 Poll，即使这一帧没有数据。断开时先停止旧设备的报告投递，再调用 Disconnect。核心自身没有定时器。`GetExpiryDelayMilliseconds()` 返回距离下次触点过期的毫秒数，0 表示已到期，-1 表示无按下的触点。所有操作与宿主快照使用同一把设备锁。回调同步执行，不可重入。低层 IPdxSink 的批次引用只在回调内有效。

| 事项 | 约定 |
| --- | --- |
| 物理位序 | A 为 0–7，B 为 8–15，C1/C2 为 16/17，D 为 18–25，E 为 26–33。MajdataPlay 的 34 号槽保持关闭 |
| 时间戳 | 使用 Stopwatch 单调时钟。每次发布都交给宿主保留边沿，仅读最终掩码会丢掉短按 |
| 触摸配置 | Configure 接受完整的不可变 TouchSettings，立即重算已按下触点并保留原始更新时间。基础半径与分区偏移相加，最低取零 |
| 坐标 | 默认 X 从 18432 到 0，Y 从 0 到 32767，映射到 1440 画布后交换两轴。超出范围返回零 |
| 超时 | 各手指独立计时，默认超过 20 ms 后在轮询时释放。延长超时不会复活已过期的手指 |
| 连接配置 | UsbConnectionOptions 供宿主在下次连接时读取，包括 VID/PID、标识、接口、读端点、读取超时和自动挂起。默认 3356:3003，读超时 100 ms |

接口 1 对应新款 0x82，报告最短 61 字节，逐槽增量更新。接口 0 对应 AT32 0x81，报告最短 62 字节，根据宽高判断按下，先提交显式释放，收齐后用整帧替换。两者都是报告 ID 2，最长 64 字节。新帧头会丢弃旧半帧，孤立续包被忽略。Feed 返回 true 包括已接收但尚未凑齐的片段，返回 false 不等于全部释放。

## 直接用核心接入 FLTouch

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
