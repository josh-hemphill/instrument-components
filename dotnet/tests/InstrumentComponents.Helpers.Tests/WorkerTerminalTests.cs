using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;

namespace InstrumentComponents.Helpers.Tests;

public sealed partial class WorkerTerminalTests
{
    private static readonly DeviceCandidate Candidate = new(new Endpoint("test", "worker-receipts"), new());
    private sealed class Backend : IDeviceBackend, ICatalogBackend
    {
        internal readonly ManualResetEventSlim Entered = new(), Release = new();
        internal int Calls, Closes;
        internal bool Block, InvalidReply, FailClose, CheckAmbientCancellation;
        internal Exception? Failure;
        internal Action? Hook, OnClose, OnCatalog;
        internal Func<CatalogReply>? CustomReply;
        public IReadOnlySet<Operation> Operations => new HashSet<Operation> { Operation.CatalogSwitchOpenAll, Operation.CatalogSpectrumAnalyzerReadSweepComplete };
        public ICatalogBackend Catalog
        {
            get
            {
                OnCatalog?.Invoke();
                return this;
            }
        }
        public CatalogReply Invoke(CatalogRequest request)
        {
            Interlocked.Increment(ref Calls);
            Entered.Set();
            if (Block && !Release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("finite fixture provider bound");
            Hook?.Invoke();
            if (Failure is {} failure) throw failure;
            if (CustomReply is not null) return CustomReply();
            return InvalidReply ? new CatalogReply.State(true) : new CatalogReply.Empty();
        }
        public void Dispose() { OnClose?.Invoke(); if (CheckAmbientCancellation) InvocationCancellation.Check(false); Interlocked.Increment(ref Closes); if (FailClose) throw new IOException("actual release failure"); }
    }
    private sealed class Factory(Backend backend, bool synchronous = false) : IDriverFactory
    {
        internal int Opens;
        public DriverDescriptor Descriptor => new("test.receipts", DriverContract.Major,
            [new ExactIdentityRule("test", "Example", "RECEIPTS")], backend.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes => new HashSet<ExecutionMode> { synchronous ? ExecutionMode.Sync : ExecutionMode.WorkerAsync };
        public IDeviceBackend Open(DriverOpenContext context) => OpenWorker(context);
        public IDeviceBackend OpenWorker(DriverOpenContext context) { Interlocked.Increment(ref Opens); return backend; }
    }
    private static async Task<WorkerDeviceHandle> Open(Backend backend)
        => await new DriverRegistry([new Factory(backend)]).OpenWorkerAsync(Candidate, new(DriverId: "test.receipts"));

    private sealed class MutableInvocationClock : IInvocationClock
    {
        internal long Ticks;
        public TimeSpan Now => TimeSpan.FromTicks(Interlocked.Read(ref Ticks));
    }

    private sealed class RevocableAdmission : IInvocationAdmission
    {
        internal volatile bool Revoked;
        internal readonly InvalidOperationException Refusal = new("Test admission revoked.");
        public void Validate()
        {
            if (Revoked) throw Refusal;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_capability_accessor_cannot_start_provider_after_cancel_or_close(bool close)
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        using var accessorEntered = new ManualResetEventSlim();
        using var releaseAccessor = new ManualResetEventSlim();
        using var caller = new CancellationTokenSource();
        backend.OnCatalog = () =>
        {
            accessorEntered.Set();
            Assert.True(releaseAccessor.Wait(TimeSpan.FromSeconds(5)));
        };
        var invocation = handle.StartInvoke(new SwitchOpenAllRequest(), caller.Token);
        try
        {
            Assert.True(accessorEntered.Wait(TimeSpan.FromSeconds(5)));
            if (close) handle.RequestClose();
            else caller.Cancel();
            Assert.False(invocation.Terminal.IsCompleted);
            Assert.Equal(0, backend.Calls);
            Assert.Equal(0, backend.Closes);
        }
        finally { releaseAccessor.Set(); }

        var receipt = await invocation.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.ProviderTerminal);
        Assert.False(receipt.BackendStarted);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.Equal(!close, receipt.CallerCancellation);
        Assert.Null(receipt.ActualRequest);
        Assert.Equal(close ? DriverErrorKind.SessionClosing : DriverErrorKind.CancelledBeforeDispatch,
            Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal(0, backend.Calls);
        await handle.CloseAsync();
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public async Task Failed_capability_accessor_preserves_failure_without_claiming_backend_start()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        var accessorFailure = new DriverException(DriverErrorKind.CancelledBeforeDispatch, "Accessor cannot claim provider cancellation.");
        backend.OnCatalog = () => throw accessorFailure;

        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());

        Assert.True(receipt.ProviderTerminal);
        Assert.False(receipt.BackendStarted);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.True(receipt.RecoveryRequired);
        Assert.Null(receipt.ActualRequest);
        var error = Assert.IsType<DriverException>(receipt.Error);
        Assert.Equal(DriverErrorKind.DriverContractViolation, error.Kind);
        Assert.Same(accessorFailure, error.InnerException);
        Assert.Equal(0, backend.Calls);
    }

    [Theory]
    [InlineData("expire")]
    [InlineData("regress")]
    [InlineData("revoke")]
    public async Task Held_capability_accessor_does_not_preserve_old_deadline_or_admission(string change)
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        using var accessorEntered = new ManualResetEventSlim();
        using var releaseAccessor = new ManualResetEventSlim();
        var clock = new MutableInvocationClock { Ticks = 10 };
        var admission = new RevocableAdmission();
        backend.OnCatalog = () =>
        {
            accessorEntered.Set();
            Assert.True(releaseAccessor.Wait(TimeSpan.FromSeconds(5)));
        };
        var deadline = new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromTicks(100), TimeSpan.Zero, admission);
        var invocation = handle.StartInvoke(new SwitchOpenAllRequest(), deadline: deadline);
        try
        {
            Assert.True(accessorEntered.Wait(TimeSpan.FromSeconds(5)));
            if (change == "expire") Interlocked.Exchange(ref clock.Ticks, 100);
            if (change == "regress") Interlocked.Exchange(ref clock.Ticks, 9);
            if (change == "revoke") admission.Revoked = true;
        }
        finally { releaseAccessor.Set(); }

        var receipt = await invocation.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.ProviderTerminal);
        Assert.False(receipt.BackendStarted);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.False(receipt.RecoveryRequired);
        Assert.Equal(change == "expire", receipt.DeadlineBeforeDispatch);
        Assert.Null(receipt.ActualRequest);
        if (change == "revoke") Assert.Same(admission.Refusal, receipt.Error);
        else Assert.Equal(change == "expire" ? DriverErrorKind.Timeout : DriverErrorKind.DriverContractViolation,
            Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal(0, backend.Calls);
    }

    [Fact]
    public async Task Readiness_request_is_clipped_to_budget_remaining_after_capability_lookup()
    {
        var backend = new Backend { CustomReply = static () => new CatalogReply.State(true) };
        await using var handle = await Open(backend);
        var clock = new MutableInvocationClock { Ticks = TimeSpan.FromMilliseconds(1).Ticks };
        backend.OnCatalog = () => Interlocked.Exchange(ref clock.Ticks, TimeSpan.FromMilliseconds(8).Ticks);
        var deadline = new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.Zero);

        var receipt = await handle.InvokeAndDrainAsync(new SpectrumAnalyzerReadSweepCompleteRequest(0.005), deadline: deadline);

        Assert.Null(receipt.Error);
        Assert.True(receipt.BackendStarted && receipt.ValueValidated && receipt.ProviderTerminal);
        Assert.Equal(0.002, Assert.IsType<SpectrumAnalyzerReadSweepCompleteRequest>(receipt.ActualRequest).TimeoutSeconds);
        Assert.Equal(1, backend.Calls);
    }

    [Fact]
    public async Task LateSuccessReceiptRetainsValidatedValueAfterCancellationAndActualDrain()
    {
        var backend = new Backend { Block = true };
        var handle = await Open(backend);
        using var caller = new CancellationTokenSource();
        var invocation = handle.StartInvoke(new SwitchOpenAllRequest(), caller.Token);
        try
        {
            Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(5)));
            caller.Cancel();
            handle.RequestClose();
            Assert.False(invocation.Terminal.IsCompleted);
            Assert.Equal(0, backend.Closes);
        }
        finally { backend.Release.Set(); }
        var receipt = await invocation.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(invocation.Generation, receipt.Generation);
        Assert.Equal(invocation.JobId, receipt.JobId);
        Assert.True(receipt.RuntimeAdmissionAttempted);
        Assert.True(receipt.BackendStarted);
        Assert.True(receipt.ProviderTerminal);
        Assert.True(receipt.ValueValidated);
        Assert.True(receipt.CallerCancellation);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.False(receipt.RecoveryRequired); // retained validated success is known; publication cancellation is separate
        Assert.Null(receipt.Error);
        Assert.IsType<CatalogReply.Empty>(receipt.Value);
        await handle.CloseAsync();
        Assert.Equal(1, backend.Calls);
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public async Task CanceledQueuedJobGetsTerminalReceiptWithoutEnteringProvider()
    {
        var backend = new Backend { Block = true };
        var handle = await Open(backend);
        var first = handle.InvokeAsync(new SwitchOpenAllRequest());
        using var caller = new CancellationTokenSource();
        WorkerCatalogInvocation? queued = null;
        try
        {
            Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(5)));
            queued = handle.StartInvoke(new SwitchOpenAllRequest(), caller.Token);
            caller.Cancel();
            Assert.False(queued.Terminal.IsCompleted);
            Assert.Equal(1, backend.Calls);
        }
        finally { backend.Release.Set(); }
        await first;
        var receipt = await queued!.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.RuntimeAdmissionAttempted);
        Assert.False(receipt.BackendStarted);
        Assert.True(receipt.ProviderTerminal);
        Assert.True(receipt.CallerCancellation);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch); // runtime skip, no driver report
        Assert.False(receipt.ValueValidated);
        Assert.False(receipt.RecoveryRequired);
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal(1, backend.Calls);
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task LocalCancellationAndClosedAdmissionHaveReceiptsAndUniqueIds()
    {
        var backend = new Backend();
        var handle = await Open(backend);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        var local = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest(), canceled.Token);
        Assert.False(local.RuntimeAdmissionAttempted);
        Assert.False(local.BackendStarted);
        Assert.True(local.CallerCancellation);
        Assert.True(local.ProviderTerminal);
        Assert.Equal(0, backend.Calls);
        await handle.CloseAsync();
        var closed = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.True(closed.RuntimeAdmissionAttempted);
        Assert.False(closed.BackendStarted);
        Assert.Equal(DriverErrorKind.SessionClosed, Assert.IsType<DriverException>(closed.Error).Kind);
        Assert.NotEqual(local.JobId, closed.JobId);
        Assert.Equal(local.Generation, closed.Generation);
    }

    [Fact]
    public async Task InvalidReplyIsNotPublishedAsValidatedValue()
    {
        var backend = new Backend { InvalidReply = true };
        var handle = await Open(backend);
        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.True(receipt.BackendStarted);
        Assert.True(receipt.ProviderTerminal);
        Assert.False(receipt.ValueValidated);
        Assert.Null(receipt.Value);
        Assert.IsType<DriverException>(receipt.Error);
        Assert.True(receipt.RecoveryRequired);
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task ProviderUntouchedProofAndReentryRemainDistinctFromActorAdmission()
    {
        var backend = new Backend { Failure = new DriverException(DriverErrorKind.CancelledBeforeDispatch, "driver admission proof") };
        var handle = await Open(backend);
        backend.Hook = () =>
        {
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => handle.Close()).Kind);
            handle.RequestClose(); // permitted fence, no join or provider callback
        };
        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.True(receipt.BackendStarted);
        Assert.True(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.False(receipt.RecoveryRequired);
        Assert.False(receipt.CallerCancellation);
        await handle.CloseAsync();
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public void InspectIsPassiveAndContainsOnlyFrozenRegistrationMetadata()
    {
        var backend = new Backend();
        var factory = new Factory(backend);
        var registry = new DriverRegistry([factory]);
        var inspected = registry.Inspect(Candidate, new(DriverId: "test.receipts"));
        Assert.Equal(0, factory.Opens);
        Assert.Contains(Operation.CatalogSwitchOpenAll, inspected.Operations);
        Assert.Contains(ExecutionMode.WorkerAsync, inspected.ExecutionModes);
        Assert.Equal("test.receipts", inspected.Evidence.DriverId);
    }
    [Fact]
    public async Task AlreadyRequestedCancellationCannotBeDelayedIntoBackendDispatchByAnotherCallback()
    {
        var backend = new Backend { Block = true };
        var handle = await Open(backend);
        var first = handle.InvokeAsync(new SwitchOpenAllRequest());
        using var caller = new CancellationTokenSource();
        using var callbackEntered = new ManualResetEventSlim();
        using var callbackRelease = new ManualResetEventSlim();
        Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(5)));
        var queued = handle.StartInvoke(new SwitchOpenAllRequest(), caller.Token);
        using var blocker = caller.Token.Register(() => { callbackEntered.Set(); callbackRelease.Wait(); });
        var cancellation = Task.Run(caller.Cancel); // LIFO callback delays WorkerJob.Cancel
        try
        {
            Assert.True(callbackEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(caller.IsCancellationRequested);
            backend.Release.Set();
            await first;
            var receipt = await queued.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(receipt.BackendStarted);
            Assert.True(receipt.CallerCancellation);
            Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
            Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, Assert.IsType<DriverException>(receipt.Error).Kind);
            Assert.Equal(1, backend.Calls);
        }
        finally { backend.Release.Set(); callbackRelease.Set(); await cancellation; await handle.CloseAsync(); }
    }

    private sealed class ForgedUntouchedList(Action? inspect = null) : IReadOnlyList<double>
    {
        public int Count
        {
            get
            {
                inspect?.Invoke();
                throw new DriverException(DriverErrorKind.CancelledBeforeDispatch, "post-return list failure");
            }
        }
        public double this[int index] => throw new NotSupportedException();
        public IEnumerator<double> GetEnumerator() => Enumerable.Empty<double>().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    [Fact]
    public async Task ReplySnapshotFailureCannotForgeUntouchedProviderEvidence()
    {
        var backend = new Backend { CustomReply = () => new CatalogReply.Trace(new Samples(new ForgedUntouchedList(), Unit.Volt)) };
        var handle = await Open(backend);
        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.True(receipt.BackendStarted);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.False(receipt.ValueValidated);
        Assert.True(receipt.RecoveryRequired);
        Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal(1, backend.Calls);
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task ManagedWorkerProviderChildrenCannotJoinOrInvokeTheirParent()
    {
        var backend = new Backend();
        var handle = await Open(backend);
        backend.Hook = () => Task.Run(async () =>
        {
            Assert.Equal(DriverErrorKind.DriverContractViolation, (await Assert.ThrowsAsync<DriverException>(() => handle.CloseAsync())).Kind);
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => handle.StartInvoke(new SwitchOpenAllRequest())).Kind);
            handle.RequestClose(); // nonwaiting remains allowed in the child
        }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.Null(receipt.Error);
        await handle.DisposeAsync();
    }
    [Fact]
    public void ManagedSyncProviderChildrenCannotJoinAndFirstFencedDisposeStillReportsFailure()
    {
        var backend = new Backend { FailClose = true };
        var handle = new DriverRegistry([new Factory(backend, true)]).Open(Candidate, new(DriverId: "test.receipts"));
        backend.Hook = () => Task.Run(() =>
        {
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => handle.Close()).Kind);
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => handle.Invoke(new SwitchOpenAllRequest())).Kind);
            handle.RequestClose();
        }).WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        handle.Invoke(new SwitchOpenAllRequest());
        Assert.Equal(DriverErrorKind.Shutdown, Assert.Throws<DriverException>(() => handle.Dispose()).Kind);
        Assert.Equal(1, backend.Closes);
        handle.Dispose(); // already attempted; no implicit second hardware release
        Assert.Equal(1, backend.Closes);
    }
    [Fact]
    public async Task FinishedProviderContextDoesNotRejectAnUnrelatedLaterContinuation()
    {
        var backend = new Backend();
        var handle = await Open(backend);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? later = null;
        backend.Hook = () =>
        {
            backend.Hook = null;
            later = Task.Run(async () => { await proceed.Task; await handle.InvokeAsync(new SwitchOpenAllRequest()); });
        };
        var receipt = await handle.InvokeAndDrainAsync(new SwitchOpenAllRequest());
        Assert.Null(receipt.Error);
        proceed.SetResult();
        await later!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, backend.Calls);
        await handle.DisposeAsync();
    }

    private sealed class NativeAdapter(Backend backend) : IAsyncDeviceBackend, IAsyncCatalogBackend
    {
        public IReadOnlySet<Operation> Operations => backend.Operations;
        public IAsyncCatalogBackend Catalog => this;
        public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(backend.Invoke(request));
        public void Dispose() => backend.Dispose();
    }
    private sealed class NativeFactory(Backend backend) : IDriverFactory
    {
        public DriverDescriptor Descriptor => new("test.native-receipts", DriverContract.Major,
            [new ExactIdentityRule("test", "Example", "RECEIPTS")], backend.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes => new HashSet<ExecutionMode> { ExecutionMode.NativeAsync };
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDeviceBackend>(new NativeAdapter(backend));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherModesCannotInterpretPostReturnCopyFailureAsUntouched(bool native)
    {
        var backend = new Backend { CustomReply = () => new CatalogReply.Trace(new Samples(new ForgedUntouchedList(), Unit.Volt)) };
        if (native)
        {
            var handle = await new DriverRegistry([new NativeFactory(backend)]).OpenNativeAsync(Candidate, new(DriverId: "test.native-receipts"));
            Assert.Equal(DriverErrorKind.DriverContractViolation, (await Assert.ThrowsAsync<DriverException>(() => handle.InvokeAsync(new SwitchOpenAllRequest()))).Kind);
            Assert.True(handle.RecoveryRequired);
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery, (await Assert.ThrowsAsync<DriverException>(() => handle.InvokeAsync(new SwitchOpenAllRequest()))).Kind);
            await handle.DisposeAsync();
        }
        else
        {
            using var handle = new DriverRegistry([new Factory(backend, true)]).Open(Candidate, new(DriverId: "test.receipts"));
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => handle.Invoke(new SwitchOpenAllRequest())).Kind);
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery, Assert.Throws<DriverException>(() => handle.Invoke(new SwitchOpenAllRequest())).Kind);
        }
        Assert.Equal(1, backend.Calls);
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public async Task NestedWorkerDispatchCarriesLiveAncestryAndRejectsReturnJoin()
    {
        var backendA = new Backend(); var backendB = new Backend();
        var handleA = await Open(backendA); var handleB = await Open(backendB);
        backendA.Hook = () => handleB.Invoke(new SwitchOpenAllRequest());
        backendB.Hook = () => Assert.Equal(DriverErrorKind.DriverContractViolation,
            Assert.Throws<DriverException>(() => { _ = handleA.CloseAsync(); }).Kind);
        var receipt = await handleA.InvokeAndDrainAsync(new SwitchOpenAllRequest()).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(receipt.Error);
        Assert.Equal(1, backendA.Calls); Assert.Equal(1, backendB.Calls);
        await handleA.DisposeAsync(); await handleB.DisposeAsync();
    }
    [Fact]
    public async Task WorkerResourceCleanupDoesNotInheritTheOpeningInvocationCancellation()
    {
        var backend = new Backend { CheckAmbientCancellation = true };
        WorkerDeviceHandle handle;
        using var previous = new CancellationTokenSource();
        using (InvocationCancellation.Enter(previous.Token)) handle = await Open(backend);
        previous.Cancel();
        await handle.CloseAsync();
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public async Task PendingSameWorkerReceiptCannotBeJoinedFromTheActiveProvider()
    {
        var backend = new Backend { Block = true };
        var handle = await Open(backend);
        var active = handle.InvokeAsync(new SwitchOpenAllRequest());
        Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(5)));
        var queued = handle.StartInvoke(new SwitchOpenAllRequest());
        backend.Hook = () => Assert.Equal(DriverErrorKind.DriverContractViolation,
            Assert.Throws<DriverException>(() => { _ = queued.Terminal; }).Kind);
        backend.Release.Set();
        await active;
        Assert.Null((await queued.Terminal.WaitAsync(TimeSpan.FromSeconds(5))).Error);
        await handle.DisposeAsync();
    }
    [Fact]
    public async Task LaterJoinAddsDependencyToAnAlreadyStartedIndependentClose()
    {
        var backendA = new Backend(); var backendB = new Backend();
        var handleA = await Open(backendA); var handleB = await Open(backendB);
        using var closing = new ManualResetEventSlim(); using var proceed = new ManualResetEventSlim();
        backendB.OnClose = () =>
        {
            closing.Set();
            Assert.True(proceed.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(DriverErrorKind.DriverContractViolation,
                Assert.Throws<DriverException>(() => { _ = handleA.CloseAsync(); }).Kind);
        };
        handleB.RequestClose();
        Assert.True(closing.Wait(TimeSpan.FromSeconds(5)));
        backendA.Hook = () =>
        {
            var join = handleB.CloseAsync(); // live dependency published before provider B resumes
            proceed.Set(); join.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        };
        try { Assert.Null((await handleA.InvokeAndDrainAsync(new SwitchOpenAllRequest()).WaitAsync(TimeSpan.FromSeconds(5))).Error); }
        finally { proceed.Set(); await handleA.CloseAsync(); await handleB.CloseAsync(); }
        Assert.Equal(1, backendB.Closes);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference<NativeDeviceHandle>, WorkerDeviceHandle, Backend)> OpenIndependentWorkerInsideNativeCall()
    {
        var backend = new Backend(); WorkerDeviceHandle? independent = null;
        var native = await new DriverRegistry([new NativeFactory(backend)]).OpenNativeAsync(Candidate, new(DriverId: "test.native-receipts"));
        backend.Hook = () => independent = Open(new Backend()).GetAwaiter().GetResult();
        await native.InvokeAsync(new SwitchOpenAllRequest());
        backend.Hook = null;
        return (new(native), independent!, backend);
    }
    [Fact]
    public async Task ExpiredOpeningContextCannotKeepAnUnrelatedNativeResourceAlive()
    {
        var (weak, independent, backend) = await OpenIndependentWorkerInsideNativeCall();
        try
        {
            var bound = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref backend.Closes) == 0 && bound.Elapsed < TimeSpan.FromSeconds(5))
            { GC.Collect(); GC.WaitForPendingFinalizers(); await Task.Delay(10); }
            Assert.Equal(1, backend.Closes);
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            Assert.False(weak.TryGetTarget(out _));
            Assert.IsType<CatalogReply.Empty>(await independent.InvokeAsync(new SwitchOpenAllRequest()));
        }
        finally { await independent.DisposeAsync(); }
    }

}
