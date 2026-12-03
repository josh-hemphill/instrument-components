using System.Collections.Concurrent;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using OpenTap;
using CatalogUnit = InstrumentComponents.Drivers.Catalog.Unit;

namespace InstrumentComponents.OpenTap.Tests;

public sealed class NativeBoardQueueTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    [Fact]
    public async Task TapAbortCancelsTheRealPhysicalBoardQueueBeforeAnySecondEndpointTraffic()
    {
        var host = new Host(); var coordinator = new BusCoordinator(); var bus = new BusKey("test", 0); coordinator.RegisterBus(bus);
        var alpha = new Endpoint("async", "alpha"); var beta = new Endpoint("async", "beta");
        var bindings = new[] { new BusBinding(alpha, bus, new(3)), new BusBinding(beta, bus, new(4)) };
        var profile = new ScpiProfile("synthetic.native", null, [], [new(CatalogOperation.DmmMeasureResistance, [new("CONFIG"), new("READ?", ResponseRole.Value), new("COMPLETE")])]);
        DriverRegistry Registry() => new([new AsyncScpiFactory(profile, "async", new CoordinatedAsyncConnector(host, coordinator, bindings), [new ExactIdentityRule("async", "Example", "Device")])]);
        var first = await Registry().OpenNativeAsync(new(alpha, new("Example", "Device")));
        var second = await Registry().OpenNativeAsync(new(beta, new("Example", "Device")));
        var held = first.InvokeAsync(new DmmMeasureResistanceRequest(null)); await host.Entered.Task.WaitAsync(Limit);
        var resource = new DmmInstrument(); resource.AttachNativeDevice(second);
        var plan = new TestPlan(); plan.ChildTestSteps.Add(new DmmMeasureResistanceStep { Instrument = resource });
        var tables = new ExtendedOperationOracleTests.Tables(); var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = TapThread.Start(() => { try { plan.Execute([tables]); } finally { done.TrySetResult(); } }, "Physical board queue cancellation");
        try
        {
            Assert.True(SpinWait.SpinUntil(() => coordinator.Snapshot(bus).Pending == 1, Limit));
            thread.Abort(); await done.Task.WaitAsync(Limit);
            Assert.DoesNotContain(host.Events, e => e.StartsWith("beta:")); Assert.Empty(tables.Values);
            Assert.True(coordinator.Snapshot(bus).Active); Assert.Equal(0, coordinator.Snapshot(bus).Pending);
            // The SDK already entered beta's backend before it queued on the board.
            // Preserve its conservative in-memory recovery requirement even though
            // this coordinated transport proves that no beta payload was sent.
            Assert.True(second.RecoveryRequired); Assert.False(coordinator.NeedsRecovery(bus, new(4)));
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery, (await Assert.ThrowsAsync<DriverException>(() => second.InvokeAsync(new DmmMeasureResistanceRequest(null)))).Kind);
            Assert.DoesNotContain(host.Events, e => e.StartsWith("beta:"));
            host.Release.TrySetResult(); Assert.Equal(1.25, (await held.WaitAsync(Limit)).IntoQuantity().Value);
            await second.CloseAsync();
            // The physical coordinator was never poisoned. Explicit host close/reopen
            // obtains a new driver instance; partial-I/O poison would survive reopen.
            await using var reopened = await Registry().OpenNativeAsync(new(beta, new("Example", "Device")));
            Assert.Equal(1.25, (await reopened.InvokeAsync(new DmmMeasureResistanceRequest(null))).IntoQuantity().Value);
            Assert.Equal(new[] { "alpha:CONFIG", "alpha:READ?", "alpha:COMPLETE", "beta:CONFIG", "beta:READ?", "beta:COMPLETE" }, host.Events);
        }
        finally { host.Release.TrySetResult(); await held; await first.CloseAsync(); await second.CloseAsync(); }
    }
    private sealed class Host : IAsyncScpiConnector
    {
        internal readonly ConcurrentQueue<string> Events = new();
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context, CancellationToken token = default) => ValueTask.FromResult<IAsyncMessageIo>(new Io(this, context.Candidate.Endpoint.Address));
        private sealed class Io(Host host, string endpoint) : IAsyncMessageIo
        {
            public ValueTask WriteAsync(string message, CancellationToken token = default)
            { token.ThrowIfCancellationRequested(); host.Events.Enqueue(endpoint + ":" + message); return ValueTask.CompletedTask; }
            public async ValueTask<string> QueryAsync(string message, CancellationToken token = default)
            {
                token.ThrowIfCancellationRequested(); host.Events.Enqueue(endpoint + ":" + message);
                if (endpoint == "alpha") { host.Entered.TrySetResult(); await host.Release.Task; }
                return "1.25";
            }
            public void Dispose() { }
        }
    }
}
