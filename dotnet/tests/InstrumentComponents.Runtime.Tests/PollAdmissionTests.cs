using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Runtime.Tests;

public sealed class PollAdmissionTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(1);
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    private static readonly DeviceCandidate Candidate = new(new Endpoint("test", "poll"), new());
    private static readonly DriverSelection Selection = new(DriverId: "test.poll");

    private sealed class Clock(TimeSpan now, Action? onRead) : IInvocationClock
    {
        public TimeSpan Now { get { onRead?.Invoke(); return now; } }
    }

    private static InvocationDeadline Ticket(TimeSpan now = default, Action? onRead = null)
        => new(new Clock(now, onRead), TimeSpan.Zero, Window, TimeSpan.Zero);

    private sealed class Provider : IDriverFactory, IDeviceBackend, IAsyncDeviceBackend, ICatalogBackend, IAsyncCatalogBackend
    {
        internal int Calls;
        internal bool Removed;
        internal Action? OnInvoke;
        public IReadOnlySet<Operation> Operations { get; } = new HashSet<Operation> { Operation.CatalogOscilloscopePollSingle };
        public DriverDescriptor Descriptor => new("test.poll", DriverContract.Major, [new StandardScpiRule("test")], Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes { get; } = new HashSet<ExecutionMode> { ExecutionMode.Sync, ExecutionMode.NativeAsync };
        public IDeviceBackend Open(DriverOpenContext context) => this;
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDeviceBackend>(this);
        ICatalogBackend? IDeviceBackend.Catalog => Removed ? null : this;
        IAsyncCatalogBackend? IAsyncDeviceBackend.Catalog => Removed ? null : this;
        public CatalogReply Invoke(CatalogRequest request)
        {
            Assert.IsType<OscilloscopePollSingleRequest>(request);
            Interlocked.Increment(ref Calls);
            OnInvoke?.Invoke();
            return new CatalogReply.State(false);
        }
        public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
            => new(Invoke(request));
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SyncPollHonorsAmbientStopWithOrWithoutAnotherToken(bool passToken)
    {
        var provider = new Provider();
        using var handle = new DriverRegistry([provider]).Open(Candidate, Selection);
        using var caller = new CancellationTokenSource();
        using var ambient = new CancellationTokenSource();
        using var scope = InvocationCancellation.Enter(ambient.Token);
        CatalogReply? Poll(InvocationDeadline deadline)
            => passToken ? handle.TryPollSingleBefore(deadline, caller.Token) : handle.TryPollSingleBefore(deadline);

        var during = Assert.Throws<DriverException>(() => Poll(Ticket(onRead: ambient.Cancel)));
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, during.Kind);
        Assert.Equal(ambient.Token, InvocationCancellation.Token);
        var before = Assert.Throws<DriverException>(() => Poll(Ticket()));
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, before.Kind);
        Assert.False(caller.IsCancellationRequested);
        Assert.False(handle.RecoveryRequired);
        Assert.Equal(0, provider.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollPreservesAdmissionEvidenceAndRejectsReusedTickets(bool native)
    {
        var provider = new Provider();
        var registry = new DriverRegistry([provider]);
        using var sync = native ? null : registry.Open(Candidate, Selection);
        await using var asyncHandle = native ? await registry.OpenNativeAsync(Candidate, Selection) : null;
        async Task<CatalogReply?> Poll(InvocationDeadline ticket, CancellationToken stop = default)
            => native ? await asyncHandle!.TryPollSingleBeforeAsync(ticket, stop) : sync!.TryPollSingleBefore(ticket, stop);

        var early = await Assert.ThrowsAsync<DriverException>(() => Poll(Ticket(Window), new CancellationToken(true)));
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, early.Kind);
        var expired = Ticket(Window);
        Assert.Null(await Poll(expired));
        Assert.Equal(DriverErrorKind.InvalidArgument, (await Assert.ThrowsAsync<DriverException>(() => Poll(expired))).Kind);
        using var cancelOnly = new CancellationTokenSource();
        var cancelled = await Assert.ThrowsAsync<DriverException>(() => Poll(Ticket(onRead: cancelOnly.Cancel), cancelOnly.Token));
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, cancelled.Kind);
        using var simultaneous = new CancellationTokenSource();
        Assert.Null(await Poll(Ticket(Window, simultaneous.Cancel), simultaneous.Token));
        Assert.True(simultaneous.IsCancellationRequested);
        Assert.False(sync?.RecoveryRequired ?? asyncHandle!.RecoveryRequired);
        Assert.Equal(0, provider.Calls);

        var admitted = Ticket();
        Assert.False((await Poll(admitted))!.IntoBoolean());
        Assert.Equal(DriverErrorKind.InvalidArgument, (await Assert.ThrowsAsync<DriverException>(() => Poll(admitted))).Kind);
        provider.Removed = true;
        var missing = await Assert.ThrowsAsync<DriverException>(() => Poll(Ticket(Window)));
        Assert.Equal(DriverErrorKind.DriverContractViolation, missing.Kind);
        Assert.True(sync?.RecoveryRequired ?? asyncHandle!.RecoveryRequired);
        Assert.Equal(1, provider.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeAdmissionRejectsLegacyRequestsAndPreservesProviderCancellation(bool native)
    {
        var provider = new Provider
        {
            OnInvoke = () => throw new DriverException(DriverErrorKind.CancelledBeforeDispatch, "Provider declined"),
        };
        var registry = new DriverRegistry([provider]);
        using var sync = native ? null : registry.Open(Candidate, Selection);
        await using var asyncHandle = native ? await registry.OpenNativeAsync(Candidate, Selection) : null;
        async Task<ScopeDispatch> Invoke(CatalogRequest request)
            => native ? await asyncHandle!.TryScopeBeforeAsync(request, Ticket()) : sync!.TryScopeBefore(request, Ticket());

        var legacy = await Assert.ThrowsAsync<DriverException>(() => Invoke(new OscilloscopeWaitSingleRequest()));
        Assert.Equal(DriverErrorKind.InvalidArgument, legacy.Kind);
        Assert.Equal(0, provider.Calls);
        var driver = await Assert.ThrowsAsync<DriverException>(() => Invoke(new OscilloscopePollSingleRequest()));
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, driver.Kind);
        Assert.Equal(1, provider.Calls);
        Assert.False(sync?.RecoveryRequired ?? asyncHandle!.RecoveryRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedPollCancellationDoesNotRequireRecovery(bool native)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var provider = new Provider { OnInvoke = () => { entered.Set(); Assert.True(release.Wait(Bound)); } };
        var registry = new DriverRegistry([provider]);
        using var sync = native ? null : registry.Open(Candidate, Selection);
        await using var asyncHandle = native ? await registry.OpenNativeAsync(Candidate, Selection) : null;
        async Task<CatalogReply?> Poll(CancellationToken stop = default)
            => native ? await asyncHandle!.TryPollSingleBeforeAsync(Ticket(), stop) : sync!.TryPollSingleBefore(Ticket(), stop);

        var first = Task.Run(() => Poll());
        try
        {
            Assert.True(entered.Wait(Bound));
            using var stop = new CancellationTokenSource();
            var queued = Task.Run(() => Poll(stop.Token));
            Assert.True(SpinWait.SpinUntil(() => (sync?.PendingOperations ?? asyncHandle!.PendingOperations) == 1, Bound));
            stop.Cancel();
            var refused = await Assert.ThrowsAsync<DriverException>(() => queued.WaitAsync(Bound));
            Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, refused.Kind);
        }
        finally { release.Set(); await first.WaitAsync(Bound); }
        Assert.Equal(1, provider.Calls);
        Assert.False(sync?.RecoveryRequired ?? asyncHandle!.RecoveryRequired);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationOnPollReturnStillRequiresRecovery(bool native)
    {
        using var stop = new CancellationTokenSource();
        var provider = new Provider { OnInvoke = stop.Cancel };
        var registry = new DriverRegistry([provider]);
        if (native)
        {
            await using var handle = await registry.OpenNativeAsync(Candidate, Selection);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => handle.TryPollSingleBeforeAsync(Ticket(), stop.Token).AsTask());
            Assert.True(handle.RecoveryRequired);
        }
        else
        {
            using var handle = registry.Open(Candidate, Selection);
            var cancelled = Assert.Throws<DriverException>(() => handle.TryPollSingleBefore(Ticket(), stop.Token));
            Assert.Equal(DriverErrorKind.Cancelled, cancelled.Kind);
            Assert.True(handle.RecoveryRequired);
        }
        Assert.Equal(1, provider.Calls);
    }
}
