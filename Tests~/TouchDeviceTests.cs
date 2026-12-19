using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using PdxTouch.Sdk;
using Port = PdxTouch.Tests.FakeTransport.Port;

#nullable enable
namespace PdxTouch.Tests
{
    /// <summary>Contract tests exercising both drivers with the production session and decoder.</summary>
    [TestFixture]
    public sealed class TouchDeviceTests
    {
        /// <summary>Identity-calibrated E1 bit.</summary>
        private const ulong E1 = 1UL << 26;
        /// <summary>Identity-calibrated B1 bit.</summary>
        private const ulong B1 = 1UL << 8;
        /// <summary>Bounded wait for a synchronization point, never a simulated contact lifetime.</summary>
        private const int WaitMs = 5000;
        /// <summary>Simulated device discovery for the current case.</summary>
        private FakeTransport _bus = null!;
        /// <summary>Monotonic clock shared by the reader, timer and host.</summary>
        private long _now;

        /// <summary>Builds a known identity calibration.</summary>
        /// <param name="extra">Signed E radius offset.</param>
        /// <param name="timeout">Maximum age of a contact in milliseconds.</param>
        /// <returns>Immutable calibration.</returns>
        private static TouchSettings Canvas(int extra = 0, int timeout = 20)
        {
            return new TouchSettings(0, e: extra, timeoutMilliseconds: timeout, minX: 0, maxX: 1440,
                maxY: 1440, swapAxes: false);
        }

        /// <summary>Creates a driver with a test clock.</summary>
        /// <param name="options">Optional policy overriding manual discovery.</param>
        /// <returns>A disconnected session.</returns>
        private TouchDevice Device(TouchDeviceOptions? options = null)
        {
            return new TouchDevice(options ?? new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual),
                _bus, () => Interlocked.Read(ref _now));
        }

        /// <summary>Resets the simulated transport and clock.</summary>
        [SetUp]
        public void Reset()
        {
            _bus = new FakeTransport();
            _now = 1;
        }

        /// <summary>Prevents accidentally driving the same panel twice or skipping mandatory FL setup.</summary>
        [Test]
        public void ValidatesOwnershipAndPolicy()
        {
            using var manual = Device();
            using var auto = Device(new TouchDeviceOptions(Canvas()));
            Assert.Throws<InvalidOperationException>(manual.Start);
            Assert.Throws<InvalidOperationException>(() => auto.TryConnect());
            Assert.Throws<InvalidOperationException>(() => auto.ReadOnce());
            Assert.Throws<InvalidOperationException>(() => auto.Feed(Array.Empty<byte>(), 0));
            Assert.Throws<InvalidOperationException>(auto.Disconnect);
            Assert.Throws<ArgumentException>(() => manual.Configure(new TouchDeviceOptions(Canvas())));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchDeviceOptions(Canvas(), (TouchDriveMode)10));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchDeviceOptions(Canvas(), reconnectIntervalMs: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new TouchDeviceOptions(Canvas(), deviceType: (TouchDeviceType)12));
            Assert.Throws<ArgumentException>(() => new TouchDeviceOptions(Canvas(), deviceType: TouchDeviceType.At32,
                connection: new UsbConnectionOptions(0x227D, 0x0103)));
            Assert.Throws<ArgumentException>(() => new TouchDeviceOptions(Canvas(), deviceType: TouchDeviceType.Pdx,
                connection: new UsbConnectionOptions(interfaceNumber: 0)));
            Assert.That(manual.ReadOnce(), Is.False);
            Assert.That(manual.Feed(Reports.Modern(720, 308), 64), Is.False);
            manual.Dispose();
            auto.Dispose();
            Assert.Throws<ObjectDisposedException>(() => manual.TryConnect());
            Assert.Throws<ObjectDisposedException>(() => manual.Poll());
            Assert.Throws<ObjectDisposedException>(auto.Start);
        }

        /// <summary>Checks fallback, serial matching, overrides and immediate remap without refreshing timestamps.</summary>
        [Test]
        public void StagesOnlyConnectionChanges()
        {
            var blocked = new Port { Opening = () => throw new InvalidOperationException() };
            var wrong = new Port { SerialNumber = "different" };
            var first = new Port { SerialNumber = "  Serial  ", Report = Reports.Modern(760, 430) };
            var second = new Port { InterfaceNumber = 0, Path = "2.2", Report = Reports.At32(1) };
            _bus.Discover = (vid, pid) => (vid, pid) == (1, 2) ? new[] { second } : new[] { blocked, wrong, first };
            var usb = new UsbConnectionOptions(identifier: "serial");
            using var device = Device(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, usb));
            var edges = new List<ulong>();
            device.StateChanged += edges.Add;
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(wrong.Disposals, Is.EqualTo(1));
            Assert.That(first.Endpoint, Is.EqualTo(0x82));
            Assert.That(device.DeviceType, Is.EqualTo(TouchDeviceType.Pdx));
            Assert.That(device.ReadOnce(), Is.True);
            _now += Stopwatch.Frequency * 20 / 1000;
            var next = new UsbConnectionOptions(1, 2, " 2.2 ", 0, 0x88, 250, true);
            device.Configure(new TouchDeviceOptions(Canvas(40), TouchDriveMode.Manual, next));
            Assert.That(device.CurrentState, Is.EqualTo(E1 | B1));
            first.Report = Array.Empty<byte>();
            Assert.That(device.ReadOnce(), Is.True);
            Assert.That(first.Timeout, Is.EqualTo(100));
            Assert.That(first.Suspend, Is.False);
            _now++;
            device.Poll();
            Assert.That(edges, Is.EqualTo(new[] { B1, B1 | E1, 0UL }));
            device.Disconnect();
            Assert.That(first.Disposals, Is.EqualTo(1));
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(device.DeviceType, Is.EqualTo(TouchDeviceType.At32));
            Assert.That(second.Endpoint, Is.EqualTo(0x88));
            Assert.That(second.Suspend, Is.True);
            Assert.That(device.ReadOnce(), Is.True);
            Assert.That(second.Timeout, Is.EqualTo(250));
            Assert.That(device.CurrentState, Is.EqualTo(E1));
        }

        /// <summary>Preserves a short tap and its ticks including an unchanged host poll.</summary>
        [Test]
        public void PublishesEveryEdgeBeforeTheSnapshot()
        {
            var report = Reports.Modern(720, 308);
            Reports.Write(report, 7, 0, 0, 1, 4);
            var port = new Port { Report = report };
            _bus.Discover = (_, _) => new[] { port };
            using var device = Device();
            var edges = new List<ulong>();
            var states = new List<(ulong, long)>();
            device.StateUpdated += (mask, tick) => states.Add((mask, tick));
            device.StateChanged += edges.Add;
            device.TryConnect();
            device.ReadOnce();
            _now++;
            var sampled = 0;
            device.Poll(() => sampled = states.Count);
            Assert.That(sampled, Is.EqualTo(3));
            Assert.That(edges, Is.EqualTo(new[] { E1, 0UL }));
            Assert.That(states, Is.EqualTo(new[] { (E1, 1L), (0UL, 1L), (0UL, 2L) }));
            port.Report = new byte[] { 2 };
            Assert.That(device.ReadOnce(), Is.True);
            Assert.That(edges.Count, Is.EqualTo(2));
            Assert.That(device.Feed(report, 60), Is.False);
            Assert.That(device.Feed(report, 61), Is.True);
#if PDX_SPAN
            Assert.That(device.Feed(report.AsSpan(0, 61)), Is.True);
            Assert.That(edges.Count, Is.EqualTo(6));
#endif
        }

        /// <summary>Reprobes the FL layout on each connection and never binds it as AT32.</summary>
        /// <param name="explicitProduct">Whether to bypass PDX discovery by specifying the FL identifiers.</param>
        [TestCase(false)]
        [TestCase(true)]
        public void NegotiatesFlTouchAndUsesItsOwnTimeout(bool explicitProduct)
        {
            var rejected = new Port { InterfaceNumber = 0, Reject = true };
            var compact = new Port { InterfaceNumber = 0, Descriptor = Reports.Fingers(true, false),
                Report = Reports.Fl(true, 1) };
            var eraser = new Port { InterfaceNumber = 0, Report = Reports.Fl(false, 1) };
            var probes = 0;
            _bus.Discover = (vid, pid) =>
            {
                if ((vid, pid) == (0x227D, 0x0103))
                {
                    return compact.Disposals == 0 ? new[] { rejected, compact } : new[] { eraser };
                }
                probes++;
                return Array.Empty<Port>();
            };
            var usb = explicitProduct ? new UsbConnectionOptions(0x227D, 0x0103) : null;
            using var device = Device(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, usb));
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(probes, Is.EqualTo(explicitProduct ? 0 : 1));
            Assert.That(rejected.Disposals, Is.EqualTo(1));
            Assert.That(compact.Transfers, Is.EqualTo(4));
            Assert.That(compact.Endpoint, Is.EqualTo(0x81));
            Assert.That(device.DeviceType, Is.EqualTo(TouchDeviceType.FlTouch));
            Assert.That(device.FlLayout, Is.EqualTo(FlTouchLayout.Compact));
            device.ReadOnce();
            _now += Stopwatch.Frequency / 10;
            device.Poll();
            Assert.That(device.CurrentState, Is.EqualTo(E1));
            _now++;
            device.Poll();
            Assert.That(device.CurrentState, Is.Zero);
            device.Disconnect();
            Assert.That(device.FlLayout, Is.Null);
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(device.FlLayout, Is.EqualTo(FlTouchLayout.Eraser));
            device.ReadOnce();
            Assert.That(device.CurrentState, Is.EqualTo(E1));
            device.Configure(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, usb, flTouchSettings: Canvas(timeout: 0)));
            _now++;
            device.Poll();
            Assert.That(device.CurrentState, Is.Zero);
        }

        /// <summary>Prevents a pinned PDX policy from accidentally claiming an unrelated device.</summary>
        [Test]
        public void HonorsProtocolAndInterfaceFilters()
        {
            var pinned = new UsbConnectionOptions(interfaceNumber: 1);
            var wrong = new Port { InterfaceNumber = 0 };
            var probes = 0;
            _bus.Discover = (_, _) =>
            {
                probes++;
                return new[] { wrong };
            };
            using var device = Device(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, pinned));
            Assert.That(device.TryConnect(), Is.False);
            Assert.That(probes, Is.EqualTo(1));
            Assert.That(wrong.Endpoint, Is.Zero);
            device.Configure(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, deviceType: TouchDeviceType.Pdx));
            Assert.That(device.TryConnect(), Is.False);
            Assert.That(probes, Is.EqualTo(2));
            Assert.That(wrong.Endpoint, Is.Zero);
            device.Configure(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual, deviceType: TouchDeviceType.At32));
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(wrong.Endpoint, Is.EqualTo(0x81));
            Assert.That(wrong.Transfers, Is.Zero);
        }

        /// <summary>Read failures release held sensors once even when listeners fail or call back into the driver.</summary>
        /// <param name="count">Invalid result or sentinel for an exception.</param>
        [TestCase(-1)]
        [TestCase(65)]
        [TestCase(-2)]
        public void ReleasesBeforeDisconnect(int count)
        {
            var port = new Port { Report = Reports.Modern(720, 308) };
            _bus.Discover = (_, _) => new[] { port };
            using var device = Device();
            var order = new List<string>();
            device.Connected += () => device.Disconnect();
            device.Diagnostic += _ => throw new InvalidOperationException();
            device.StateChanged += mask => order.Add(mask == 0 ? "up" : "down");
            device.Disconnected += () => order.Add("closed");
            Assert.That(device.TryConnect(), Is.True);
            Assert.That(device.ReadOnce(), Is.True);
            port.Receive = _ => count == -2 ? throw new InvalidOperationException() : count;
            Assert.That(device.ReadOnce(), Is.False);
            device.Disconnect();
            Assert.That(device.IsConnected, Is.False);
            Assert.That(order, Is.EqualTo(new[] { "down", "up", "closed" }));
            Assert.That(port.Disposals, Is.EqualTo(1));
        }

        /// <summary>Tests disconnection while the OS has not yet returned an open handle.</summary>
        [Test]
        public void DisconnectInvalidatesAnOpeningHandle()
        {
            using var device = Device();
            var port = new Port { Opening = device.Disconnect };
            _bus.Discover = (_, _) => new[] { port };
            Assert.That(device.TryConnect(), Is.False);
            Assert.That(port.Disposals, Is.EqualTo(1));
            Assert.That(device.IsConnected, Is.False);
        }

        /// <summary>Rejects competing drivers and discards a read completing after cancellation.</summary>
        [Test]
        public void CancellationInterruptsManualRead()
        {
            using var cts = new CancellationTokenSource();
            using var reading = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            var port = new Port
            {
                Closing = closed.Set,
                Receive = buffer =>
                {
                    reading.Set();
                    closed.Wait(WaitMs);
                    Reports.Modern(720, 308).CopyTo(buffer, 0);
                    return 64;
                }
            };
            _bus.Discover = (_, _) => new[] { port };
            using var device = Device();
            device.TryConnect();
            var published = 0;
            device.StateChanged += _ => published++;
            var task = Task.Run(() => device.ReadOnce(cts.Token));
            Assert.That(reading.Wait(WaitMs), Is.True);
            Assert.Throws<InvalidOperationException>(() => device.ReadOnce());
            Assert.Throws<InvalidOperationException>(() => device.Feed(port.Report, 0));
            device.Poll();
            cts.Cancel();
            Assert.Catch<OperationCanceledException>(() => task.GetAwaiter().GetResult());
            Assert.That(port.Disposals, Is.EqualTo(1));
            Assert.That(published, Is.Zero);
        }

        /// <summary>Retries missing and lost devices, expires during a blocked read, then restarts cleanly.</summary>
        [Test]
        public void AutomaticDriverRetriesExpiresAndRestarts()
        {
            using var reading = new ManualResetEventSlim();
            using var closed = new ManualResetEventSlim();
            using var released = new ManualResetEventSlim();
            var attempts = 0;
            var reads = 0;
            var connections = 0;
            var disconnections = 0;
            var lost = new Port { Receive = _ => -1 };
            var blocked = new Port
            {
                Closing = closed.Set,
                Receive = buffer =>
                {
                    if (++reads == 1)
                    {
                        Reports.Modern(720, 308).CopyTo(buffer, 0);
                        return 64;
                    }
                    reading.Set();
                    closed.Wait(WaitMs);
                    return -1;
                }
            };
            _bus.Discover = (_, _) => ++attempts switch
            {
                1 => throw new InvalidOperationException("Device unavailable"),
                2 => new[] { lost },
                _ => new[] { blocked }
            };
            using var device = Device(new TouchDeviceOptions(Canvas(), deviceType: TouchDeviceType.Pdx,
                reconnectIntervalMs: 1));
            device.Connected += () => connections++;
            device.Disconnected += () => disconnections++;
            device.StateChanged += mask =>
            {
                if (mask == 0)
                {
                    released.Set();
                }
            };
            device.Start();
            device.Start();
            Assert.That(reading.Wait(WaitMs), Is.True);
            Assert.That(device.CurrentState, Is.EqualTo(E1));
            Interlocked.Add(ref _now, Stopwatch.Frequency);
            Assert.That(released.Wait(WaitMs), Is.True);
            Assert.That(device.CurrentState, Is.Zero);
            Assert.That(closed.IsSet, Is.False);
            device.Stop();
            device.Stop();
            Assert.That(attempts, Is.EqualTo(3));
            Assert.That(connections, Is.EqualTo(2));
            Assert.That(disconnections, Is.EqualTo(2));
            Assert.That(lost.Disposals, Is.EqualTo(1));
            Assert.That(blocked.Disposals, Is.EqualTo(1));

            using var finished = new ManualResetEventSlim();
            var last = new Port { Receive = _ => -1, Closing = finished.Set };
            _bus.Discover = (_, _) => new[] { last };
            device.Configure(new TouchDeviceOptions(Canvas(), autoReconnect: false));
            device.Start();
            Assert.That(finished.Wait(WaitMs), Is.True);
            device.Stop();
            Assert.That(connections, Is.EqualTo(3));
            Assert.That(disconnections, Is.EqualTo(3));
        }

        /// <summary>Preserves FLTouch diagnostic reasons without printing old bytes from the read buffer.</summary>
        [Test]
        public void DiagnosticsUseTheValidTransferPrefix()
        {
            var port = new Port { InterfaceNumber = 0, Report = Reports.Fl(false, 1) };
            _bus.Discover = (_, _) => new[] { port };
            using var device = Device(new TouchDeviceOptions(Canvas(), TouchDriveMode.Manual,
                deviceType: TouchDeviceType.FlTouch));
            var log = new List<string>();
            device.Diagnostic += log.Add;
            Assert.That(device.TryConnect(), Is.True);
            device.ReadOnce();
            port.Report = new byte[] { 2, 2, 1 };
            device.ReadOnce();
            _now += Stopwatch.Frequency;
            device.Poll();
            device.Disconnect();
            Assert.That(log[0], Does.Contain("layout=Eraser"));
            Assert.That(log[1], Does.Contain("report=1 bytes=64"));
            Assert.That(log[2], Does.Contain("report=2 bytes=3").And.Contain("truncated-slots").And.EndWith("raw=02-02-01"));
            Assert.That(log[3], Does.Contain("timeout=[0]"));
            Assert.That(log[4], Does.Contain("disconnected"));
        }

        /// <summary>Checks steady-state reads and frame snapshots with an already registered cancellation owner.</summary>
        [Test]
        public void ReusesManualBuffersAfterWarmup()
        {
            var port = new Port { Report = Reports.Modern(720, 308) };
            _bus.Discover = (_, _) => new[] { port };
            using var device = Device();
            device.TryConnect();
            var before = 0L;
            for (var i = 0; i < 11000; i++)
            {
                if (i == 1000)
                {
                    before = GC.GetAllocatedBytesForCurrentThread();
                }
                device.ReadOnce();
                device.Poll();
            }
            var delta = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(delta, Is.Zero);
        }
    }
}
