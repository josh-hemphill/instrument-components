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
            // SDK admission proves no beta I/O; cancellation preserves a usable handle.
            Assert.False(second.RecoveryRequired);Assert.False(coordinator.NeedsRecovery(bus,new(4)));
            host.Release.TrySetResult(); Assert.Equal(1.25, (await held.WaitAsync(Limit)).IntoQuantity().Value);
            Assert.Equal(1.25,(await second.InvokeAsync(new DmmMeasureResistanceRequest(null))).IntoQuantity().Value);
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
