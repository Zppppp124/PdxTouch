# PdxTouch.Core

[中文说明](README.zh-CN.md)

A managed decoder and sensor tracker for modern PDX and AT32 touch panels.
Give each physical connection its own `PdxPanel`. Send it complete USB transfers
and receive an ordered stream of physical sensor masks and monotonic timestamps.
The runtime has no dependencies on Unity, native libraries, game code or NuGet
packages. The host owns device discovery, USB reads, the worker and frame latches.

## Run the tests

Use the .NET 9 SDK. From this repository's root, run the following commands.
The first restore downloads the test tools and framework reference assemblies.
The tests run without a game checkout, Unity, Windows or attached hardware.

```sh
dotnet build Build~/PdxTouch.Core.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release
dotnet test Tests~/PdxTouch.Tests.csproj -c Release -p:EnableSpan=false
```

The build targets .NET Framework 4.7.2 and .NET Standard 2.1. The NUnit suite
runs against the Standard build. The last command compiles the array-only path
also used by older Mono hosts. It omits the slice-specific test. Tests generate
wire bytes independently of the decoder and check callback order, malformed
reports, fragmentation, all 34 physical regions, invalid settings, fake-clock
expiry, held-contact remapping, disconnects and steady-state allocations.

## Consume a pinned commit

Keep this repository next to the host repositories when testing unpublished
commits. A relative submodule URL such as `../PdxTouch.Core` resolves against
the parent's **origin**, not the current shell directory. If the remote is
elsewhere, set a local URL override for that submodule. Only enable local file
transport for checkouts you trust. Do not commit an absolute machine path.

- **Unity** — put the submodule under `Assets/Plugins/PdxTouch.Core`. Reference
  `PdxTouch.Core` by name from the consuming asmdef. Preserve the folder meta
  in the parent and the checked-in metas in the submodule. The assembly has
  `noEngineReferences` enabled and is not auto-referenced. Unity ignores
  `Build~` and `Tests~`. Unity 6000.3 enables the span overload automatically.
- **AquaMai or another source consumer** — place the submodule outside the
  project directory and link only its runtime sources. For example, in
  `AquaMai.Mods.csproj` use the item below. This keeps the code inside the
  existing host assembly and works on net472 without System.Memory.
- **Other .NET projects** — reference `Build~/PdxTouch.Core.csproj` or its
  matching compiled DLL. Select exactly one of these integration paths.

```xml
<ItemGroup>
  <Compile Include="../ThirdParty/PdxTouch.Core/Runtime/*.cs"
           Link="PdxTouch.Core/%(Filename)%(Extension)" />
</ItemGroup>
```

## First report

The following code handles a synthetic modern contact and its release. A real
transport uses the endpoint returned by `Bind` and passes the **actual** number
of bytes returned by each USB read. The decoder never owns the input buffer.

```csharp
using System;
using PdxTouch;

var settings = new TouchSettings(radius: 0);
var panel = new PdxPanel(settings, (mask, ticks) =>
{
    Console.WriteLine($"{ticks}  0x{mask:X}");
});

var endpoint = panel.Bind(1); // 0x82
var packet = new byte[PdxDecoder.ReportSize];
packet[0] = 2;
packet[1] = 1;  // tip switch
packet[2] = 7;  // finger ID
packet[3] = 0x9A;
packet[4] = 0x38; // X = 14490
packet[6] = 0x40; // Y = 16384
panel.Feed(packet, packet.Length); // E1, bit 26
packet[1] = 4;
panel.Feed(packet, packet.Length); // release
panel.Poll();
panel.Disconnect();
```

**Retain intermediate publications.** The example emits E1, zero and zero.
Reading only the final mask loses the short press. An AquaMai adapter updates
its player-specific latch on every publication and consumes it after polling.
A MajdataPlay adapter publishes to its 35-slot buffer with the provided ticks,
then freezes a repeatable frame snapshot after polling. Slot 34 is unused.
The two center halves stay distinct until the host chooses to merge them.

| Physical sensors | Mask bits |
| --- | --- |
| A1–A8 | 0–7 |
| B1–B8 | 8–15 |
| C1, C2 | 16, 17 |
| D1–D8 | 18–25 |
| E1–E8 | 26–33 |

## Ownership and timing

Serialize `Bind`, `Feed`, `Configure`, `Poll` and `Disconnect` with the same
per-device lock that protects the host snapshot. Callbacks run synchronously
on the caller's thread. Keep them short, nonthrowing and non-reentrant.
Queue any UI work for the main thread. Low-level `IPdxSink` batches are
borrowed views valid only for the duration of the callback.

1. Select a matching device using `UsbConnectionOptions`. Bind its actual
   interface before the first report. Binding an unknown interface throws
   without replacing a valid session. A new valid binding drops old state.
2. Call `Feed(buffer, bytesRead)` or `Feed(validSlice)` once per transfer.
   True means an accepted report, possibly a fragment without a callback.
   False means ignored, not an instruction to release all fingers.
3. Call `Poll()` before every host snapshot, even during USB silence. It
   expires contacts and publishes the current state even if unchanged.
   Timestamps use `Stopwatch.GetTimestamp()`. Inject a clock with the same
   frequency for tests. Expiry occurs when age is strictly greater than the
   configured lifetime. There is no background timer.
4. On unplug, stop dispatching old reads and call `Disconnect()`. This
   drops partial frames, releases a nonzero mask and rejects late input
   until the next bind. Clear or preserve pending edges in the host latch
   according to that host's disconnect policy.

## Calibration and transport

`TouchSettings` is immutable. Raw X is scaled from 18432 to 0, raw Y from
0 to 32767, then the scaled axes are exchanged on a 1440-square canvas.
Both axes may be reversed. Zero-length axes are rejected. Out-of-bounds
contacts map to zero even when a radius would touch a polygon.

```csharp
panel.Configure(new TouchSettings(radius: 30, b: 20, e: 25,
    timeoutMilliseconds: 20));
var usb = new UsbConnectionOptions(identifier: "2.2", interfaceNumber: 1,
    endpointId: 0x82, readTimeoutMs: 100, autoSuspend: false);
```

- The effective radius is the larger of zero and the base plus the signed
  group offset. All values are canvas units. A circle can hit several sensors.
  `Configure` remaps held fingers immediately, using their last physical
  timestamp. Increasing a timeout cannot resurrect expired contacts.
- Each ID from 0 through 255 has independent coverage. Releasing one finger
  does not release a shared sensor still covered by another finger.
- Host defaults remain independent. AquaMai uses a base of 20 with B +25
  and E +30. MajdataPlay supplies a base of 30 with B +20 and E +25 by
  default. Both currently use 20 ms for PDX finger expiry.
- USB defaults are VID 0x3356, PID 0x3003, automatic interface and endpoint,
  no identifier filter, 100 ms read timeout and automatic suspend disabled.
  An endpoint override requires a pinned interface and a valid nonzero IN
  endpoint. The host stages changes for its next connection attempt.
  The core never opens a device or changes a driver setting.

## Wire contract

Both layouts use report ID 2, little-endian fields and transfers of at most
64 bytes. The controller generation is selected by interface, not by length.

| Interface | IN | Minimum | Layout and state transitions |
| --- | --- | --- | --- |
| 1, modern | 0x82 | 61 | Ten 6-byte slots from offset 1. Skip status zero. Bit 0 indicates press. Apply each nonempty slot in order. Missing fingers stay active until release or timeout. |
| 0, AT32 | 0x81 | 62 | Six 10-byte slots from offset 1. Nonzero width or height indicates press. Byte 61 gives the frame total on the first fragment. Later fragments carry zero. |

On AT32 a new nonzero count replaces a partial frame. Orphan continuations
are ignored. Explicit releases are sent immediately, then a complete frame
replaces the previous contacts, including the release of omitted IDs.
An invalid-length report with the correct ID discards pending fragments.
A completely missing transfer cannot always be detected from the count alone.
The last two scan-time bytes are not used as host timestamps.

## Source and scope

The wire behavior and geometry were adapted from
[AquaMai's PDX implementation](https://github.com/MuNET-OSS/AquaMai/tree/76e403026ccdf3c1e0f4165b314ac49ae2ca7929/AquaMai.Mods/GameSystem/PdxTouch)
and [sensor layout](https://github.com/MuNET-OSS/AquaMai/blob/76e403026ccdf3c1e0f4165b314ac49ae2ca7929/AquaMai.Mods/GameSystem/ExclusiveTouch/TouchSensorMapper.cs).
The upstream Apache-2.0 text is preserved in [LICENSE.AquaMai](LICENSE.AquaMai).
Coordinates were converted to absolute vertices and the implementation uses
managed numeric operations. This repository does not include drivers, game
assemblies or USB captures. Synthetic tests cannot validate hardware latency,
power management, a particular firmware or physical multi-panel routing.
