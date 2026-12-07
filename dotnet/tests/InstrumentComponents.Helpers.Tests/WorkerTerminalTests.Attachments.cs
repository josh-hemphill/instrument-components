using System.Collections.Concurrent;
using System.Threading.Tasks.Sources;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;

namespace InstrumentComponents.Helpers.Tests;

public sealed partial class WorkerTerminalTests
{
    private sealed class Attachment(Action<CatalogInvocationFrame, CatalogInvocationRegistrar> enter) : ICatalogInvocationAttachment
    {
        public void Enter(CatalogInvocationFrame frame, CatalogInvocationRegistrar registrar) => enter(frame, registrar);
    }

    private sealed class Obligation(Action retire) : IDisposable
    {
        public void Dispose() => retire();
    }

    private sealed class Admission(Action validate) : IInvocationAdmission
    {
        public void Validate() => validate();
    }

    private sealed class Clock(Func<TimeSpan> now) : IInvocationClock
    {
        public TimeSpan Now => now();
    }

    private sealed class Preferences(Action inspect) : Dictionary<string, int>, IReadOnlyDictionary<string, int>
    {
        bool IReadOnlyDictionary<string, int>.TryGetValue(string key, out int value)
        {
            inspect();
            return TryGetValue(key, out value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Attached_worker_owns_the_exact_frame_and_retains_provider_result_through_retirement(bool providerFails)
    {
        var providerFailure = new DriverException(DriverErrorKind.InvalidArgument, "provider failure");
        var firstRetirement = new IOException("first retirement");
        var secondRetirement = new IOException("second retirement");
        var backend = new Backend { Failure = providerFails ? providerFailure : null };
        var nestedBackend = new Backend { Hook = () => Assert.Null(CatalogInvocationFrame.Current) };
        using var nested = new DriverRegistry([new Factory(nestedBackend, true)]).Open(Candidate, new(DriverId: "test.receipts"));
        await using var handle = await Open(backend);
        var request = new SwitchOpenAllRequest();
        CatalogInvocationFrame? enteredFrame = null;
        CatalogInvocationRegistrar? retainedRegistrar = null;
        ExecutionContext? providerContext = null;
        List<int> retirements = [];
        var attachment = new Attachment((frame, registrar) =>
        {
            enteredFrame = frame;
            retainedRegistrar = registrar;
            Assert.False(frame.IsActive);
            Assert.Null(frame.ActualRequest);
            Assert.Null(CatalogInvocationFrame.Current);
            Assert.Same(request, frame.SubmittedRequest);
            registrar.Register(new Obligation(() =>
            {
                Assert.Null(CatalogInvocationFrame.Current);
                Assert.False(frame.IsActive);
                retirements.Add(1);
                throw firstRetirement;
            }));
            registrar.Register(new Obligation(() =>
            {
                Assert.Null(CatalogInvocationFrame.Current);
                Assert.False(frame.IsActive);
                retirements.Add(2);
                throw secondRetirement;
            }));
        });
        backend.OnCatalog = () => Assert.Null(CatalogInvocationFrame.Current);
        backend.Hook = () =>
        {
            Assert.Same(enteredFrame, CatalogInvocationFrame.Current);
            Assert.Same(request, enteredFrame!.ActualRequest);
            Assert.IsType<CatalogReply.Empty>(nested.Invoke(request));
            Assert.Same(enteredFrame, CatalogInvocationFrame.Current);
            providerContext = ExecutionContext.Capture();
        };

        var receipt = await handle.StartInvoke(request, default, null, attachment).Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(receipt.AttachmentEntryFailure);
        Assert.True(receipt.BackendStarted && receipt.ProviderTerminal);
        Assert.Equal(!providerFails, receipt.ValueValidated);
        if (providerFails) Assert.Same(providerFailure, receipt.Error);
        else Assert.IsType<CatalogReply.Empty>(receipt.Value);
        Assert.Equal([2, 1], retirements);
        var faults = Assert.IsType<AggregateException>(receipt.AttachmentRetirementFailure);
        Assert.Equal([secondRetirement, firstRetirement], faults.InnerExceptions);
        Assert.Equal(receipt.Generation, enteredFrame!.Session);
        Assert.Same(request, receipt.ActualRequest);
        Assert.False(enteredFrame.IsActive);
        ExecutionContext.Run(providerContext!, _ => Assert.Null(CatalogInvocationFrame.Current), null);
        Assert.Throws<InvalidOperationException>(() => retainedRegistrar!.Register(new Obligation(() => { })));
        Assert.Equal(1, backend.Calls);
        Assert.Equal(1, nestedBackend.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Held_entry_cannot_start_after_cancel_or_close_and_rollback_keeps_worker_owned(bool close)
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        using var caller = new CancellationTokenSource();
        using var entry = new ManualResetEventSlim();
        using var releaseEntry = new ManualResetEventSlim();
        using var retirement = new ManualResetEventSlim();
        using var releaseRetirement = new ManualResetEventSlim();
        CatalogInvocationFrame? enteredFrame = null;
        var attachment = new Attachment((frame, registrar) =>
        {
            enteredFrame = frame;
            registrar.Register(new Obligation(() =>
            {
                Assert.Null(CatalogInvocationFrame.Current);
                Assert.False(frame.IsActive);
                retirement.Set();
                Assert.True(releaseRetirement.Wait(TimeSpan.FromSeconds(5)));
            }));
            entry.Set();
            Assert.True(releaseEntry.Wait(TimeSpan.FromSeconds(5)));
        });

        var invocation = handle.StartInvoke(new SwitchOpenAllRequest(), caller.Token, null, attachment);
        try
        {
            Assert.True(entry.Wait(TimeSpan.FromSeconds(5)));
            if (close) handle.RequestClose();
            else caller.Cancel();
            releaseEntry.Set();
            Assert.True(retirement.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(invocation.Terminal.IsCompleted);
            Assert.Equal(0, backend.Calls);
            Assert.Equal(0, backend.Closes);
        }
        finally
        {
            releaseEntry.Set();
            releaseRetirement.Set();
        }

        var receipt = await invocation.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(receipt.BackendStarted || receipt.DriverReportedCancelledBeforeDispatch || receipt.RecoveryRequired);
        Assert.Equal(!close, receipt.CallerCancellation);
        Assert.Null(receipt.ActualRequest);
        Assert.Null(enteredFrame!.ActualRequest);
        Assert.Null(receipt.AttachmentRetirementFailure);
        Assert.Equal(close ? DriverErrorKind.SessionClosing : DriverErrorKind.CancelledBeforeDispatch,
            Assert.IsType<DriverException>(receipt.Error).Kind);
        await handle.CloseAsync();
        Assert.Equal(1, backend.Closes);
    }

    [Fact]
    public async Task Failed_partial_entry_retires_provisional_resources_without_provider_proof()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        var entryFailure = new DriverException(DriverErrorKind.CancelledBeforeDispatch, "attachment's claimed status");
        var retirementFailure = new IOException("attachment rollback");
        var attachment = new Attachment((_, registrar) =>
        {
            registrar.Register(new Obligation(() => throw retirementFailure));
            throw entryFailure;
        });

        var receipt = await handle.StartInvoke(new SwitchOpenAllRequest(), default, null, attachment).Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Same(entryFailure, receipt.AttachmentEntryFailure);
        Assert.Same(entryFailure, Assert.IsType<DriverException>(receipt.Error).InnerException);
        Assert.Same(retirementFailure, Assert.Single(Assert.IsType<AggregateException>(receipt.AttachmentRetirementFailure).InnerExceptions));
        Assert.False(receipt.BackendStarted || receipt.DriverReportedCancelledBeforeDispatch || receipt.RecoveryRequired);
        Assert.Equal(0, backend.Calls);
    }

    [Fact]
    public async Task Reply_projection_cannot_access_the_attachment_or_forge_provider_admission()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        CatalogInvocationFrame? observedDuringProjection = null;
        var inspected = false;
        backend.CustomReply = () => new CatalogReply.Trace(new Samples(new ForgedUntouchedList(() =>
        {
            inspected = true;
            observedDuringProjection = CatalogInvocationFrame.Current;
        }), Unit.Volt));

        var receipt = await handle.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }))
            .Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(inspected);
        Assert.Null(observedDuringProjection);
        Assert.True(receipt.BackendStarted && receipt.RecoveryRequired);
        Assert.False(receipt.ValueValidated || receipt.DriverReportedCancelledBeforeDispatch);
        Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.IsType<DriverException>(receipt.Error).Kind);
    }

    [Fact]
    public async Task Worker_authority_does_not_flow_to_detached_observer_while_provider_is_held()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        using var releaseProvider = new ManualResetEventSlim();
        var observed = new TaskCompletionSource<CatalogInvocationFrame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CatalogInvocationFrame? active = null;
        backend.Hook = () =>
        {
            active = CatalogInvocationFrame.Current;
            _ = Task.Run(() => observed.SetResult(CatalogInvocationFrame.Current));
            Assert.True(releaseProvider.Wait(TimeSpan.FromSeconds(5)));
        };
        var invocation = handle.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }));
        try
        {
            Assert.Null(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(active?.IsActive);
            Assert.False(invocation.Terminal.IsCompleted);
        }
        finally { releaseProvider.Set(); }

        var receipt = await invocation.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.ValueValidated);
        Assert.False(active!.IsActive);
    }

    [Fact]
    public async Task Nested_registry_callbacks_run_with_an_inactive_shadow_and_restore_the_exact_worker_frame()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        using var cancellation = new CancellationTokenSource();
        ExecutionContext? capturedOuter = null;
        ExecutionContext? capturedNested = null;
        var cancellationCallbacks = 0;
        var visits = 0;
        void ObserveMetadata()
        {
            Assert.Null(CatalogInvocationFrame.Current);
            ExecutionContext.Run(capturedOuter!, _ => Assert.Null(CatalogInvocationFrame.Current), null);
            capturedNested = ExecutionContext.Capture();
            cancellation.Cancel();
            ++visits;
        }
        IEnumerable<IDriverFactory> Factories()
        {
            ObserveMetadata();
            yield return new Factory(new Backend());
        }
        backend.Hook = () =>
        {
            var outer = Assert.IsType<CatalogInvocationFrame>(CatalogInvocationFrame.Current);
            capturedOuter = ExecutionContext.Capture();
            using var callback = cancellation.Token.Register(() =>
            {
                ++cancellationCallbacks;
                Assert.Null(CatalogInvocationFrame.Current);
            });
            var registry = new DriverRegistry(Factories());
            Assert.Same(outer, CatalogInvocationFrame.Current);
            var candidate = new DeviceCandidate(Candidate.Endpoint, new(Manufacturer: "Example", Model: "RECEIPTS"));
            var selection = new DriverSelection(Preferences: new Preferences(ObserveMetadata));
            Assert.Equal("test.receipts", registry.Select(candidate, selection).DriverId);
            Assert.Same(outer, CatalogInvocationFrame.Current);
            Assert.Equal("test.receipts", registry.Inspect(candidate, selection).Evidence.DriverId);
            Assert.Same(outer, CatalogInvocationFrame.Current);
            ExecutionContext.Run(capturedNested!, _ => Assert.Null(CatalogInvocationFrame.Current), null);
            Assert.Same(outer, CatalogInvocationFrame.Current);
        };

        var receipt = await handle.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }))
            .Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(receipt.ValueValidated);
        Assert.Equal(3, visits);
        Assert.Equal(1, cancellationCallbacks);
    }

    [Fact]
    public async Task Nested_native_provider_entry_cannot_restore_the_enclosing_worker_frame()
    {
        var backend = new Backend();
        var nestedBackend = new Backend();
        await using var handle = await Open(backend);
        await using var nested = await new DriverRegistry([new NativeFactory(nestedBackend)])
            .OpenNativeAsync(Candidate, new(DriverId: "test.native-receipts"));
        ExecutionContext? capturedOuter = null;
        nestedBackend.Hook = () =>
        {
            Assert.Null(CatalogInvocationFrame.Current);
            ExecutionContext.Run(capturedOuter!, _ => Assert.Null(CatalogInvocationFrame.Current), null);
        };
        backend.Hook = () =>
        {
            var original = Assert.IsType<CatalogInvocationFrame>(CatalogInvocationFrame.Current);
            capturedOuter = ExecutionContext.Capture();
            Assert.IsType<CatalogReply.Empty>(nested.InvokeAsync(new SwitchOpenAllRequest()).GetAwaiter().GetResult());
            Assert.Same(original, CatalogInvocationFrame.Current);
        };

        var receipt = await handle.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }))
            .Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(receipt.ValueValidated);
        Assert.Equal(1, nestedBackend.Calls);
    }

    private sealed class ProviderSource<T> : IValueTaskSource<T>, IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<T> _source;
        private readonly T _value;
        private readonly Action<string> _observe;
        internal short Token => _source.Version;

        internal ProviderSource(T value, bool pending, Action<string> observe)
        {
            _value = value;
            _observe = observe;
            if (!pending) _source.SetResult(value);
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            _observe("status");
            return _source.GetStatus(token);
        }

        public T GetResult(short token)
        {
            _observe("result");
            return _source.GetResult(token);
        }

        void IValueTaskSource.GetResult(short token) => _ = GetResult(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            _observe("registration");
            _source.OnCompleted(continuation, state, token, flags);
            _source.SetResult(_value);
        }
    }

    private sealed class SourceFactory(Func<ValueTask<IAsyncDeviceBackend>> open, Operation operation = Operation.CatalogSwitchOpenAll) : IDriverFactory
    {
        public DriverDescriptor Descriptor => new("test.source", DriverContract.Major,
            [new ExactIdentityRule("test", "Example", "RECEIPTS")], new HashSet<Operation> { operation });
        public IReadOnlySet<ExecutionMode> ExecutionModes => new HashSet<ExecutionMode> { ExecutionMode.NativeAsync };
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default) => open();
    }

    private sealed class PendingNativeShutdown : IAsyncDeviceBackend, IAsyncSafeShutdown
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Complete = new();
        internal int Disposals;
        internal CatalogInvocationFrame? ShutdownFrame, DisposalFrame;

        public IReadOnlySet<Operation> Operations => new HashSet<Operation> { Operation.Shutdown };
        public IAsyncSafeShutdown Shutdown => this;

        public ValueTask ShutdownAsync(CancellationToken cancellationToken = default)
        {
            ShutdownFrame = CatalogInvocationFrame.Current;
            Started.SetResult();
            return new(Complete.Task);
        }

        public void Dispose()
        {
            DisposalFrame = CatalogInvocationFrame.Current;
            Interlocked.Increment(ref Disposals);
        }
    }

    [Fact]
    public async Task Attached_worker_waits_for_pending_native_shutdown_and_resource_release()
    {
        var nativeBackend = new PendingNativeShutdown();
        var registry = new DriverRegistry([new SourceFactory(() => ValueTask.FromResult<IAsyncDeviceBackend>(nativeBackend), Operation.Shutdown)]);
        await using var native = await registry.OpenNativeAsync(Candidate, new(DriverId: "test.source"));
        var workerBackend = new Backend();
        await using var worker = await Open(workerBackend);
        var window = TimeSpan.FromSeconds(5);
        workerBackend.Hook = () =>
        {
            var original = Assert.IsType<CatalogInvocationFrame>(CatalogInvocationFrame.Current);
            var close = native.CloseAsync(requireShutdown: true);
            try
            {
                Assert.True(nativeBackend.Started.Task.Wait(window));
                Assert.False(close.IsCompleted);
                Assert.Equal(0, Volatile.Read(ref nativeBackend.Disposals));
            }
            finally { nativeBackend.Complete.TrySetResult(); }
            close.WaitAsync(window).GetAwaiter().GetResult();
            Assert.Same(original, CatalogInvocationFrame.Current);
        };

        var receipt = await worker.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }))
            .Terminal.WaitAsync(window + window);

        Assert.True(receipt.ValueValidated, receipt.Error?.ToString());
        Assert.Null(nativeBackend.ShutdownFrame);
        Assert.Null(nativeBackend.DisposalFrame);
        Assert.Equal(1, Volatile.Read(ref nativeBackend.Disposals));
    }

    private sealed class SourceBackend(Func<ValueTask> recover) : IAsyncDeviceBackend, IAsyncCatalogBackend
    {
        public IReadOnlySet<Operation> Operations => new HashSet<Operation> { Operation.CatalogSwitchOpenAll };
        public IAsyncCatalogBackend Catalog => this;
        public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromException<CatalogReply>(new IOException("test recovery required"));
        public ValueTask RecoverAsync(CancellationToken cancellationToken = default) => recover();
        public void Dispose() { }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nested_native_value_task_source_callbacks_cannot_replay_the_worker_context(bool pending)
    {
        var workerBackend = new Backend();
        await using var worker = await Open(workerBackend);
        ExecutionContext? outer = null;
        var observations = new ConcurrentQueue<string>();
        var leaked = 0;
        void Observe(string label)
        {
            observations.Enqueue(label);
            ExecutionContext.Run(outer!, _ =>
            {
                if (CatalogInvocationFrame.Current is not null) Interlocked.Increment(ref leaked);
            }, null);
        }
        var registry = new DriverRegistry([new SourceFactory(() =>
        {
            var backend = new SourceBackend(() =>
            {
                var recover = new ProviderSource<bool>(true, pending, step => Observe("recover " + step));
                return new ValueTask(recover, recover.Token);
            });
            var open = new ProviderSource<IAsyncDeviceBackend>(backend, pending, step => Observe("open " + step));
            return new ValueTask<IAsyncDeviceBackend>(open, open.Token);
        })]);
        workerBackend.Hook = () =>
        {
            var current = Assert.IsType<CatalogInvocationFrame>(CatalogInvocationFrame.Current);
            outer = ExecutionContext.Capture();
            var nested = registry.OpenNativeAsync(Candidate, new(DriverId: "test.source")).GetAwaiter().GetResult();
            try
            {
                Assert.Throws<IOException>(() => nested.InvokeAsync(new SwitchOpenAllRequest()).GetAwaiter().GetResult());
                Assert.True(nested.RecoveryRequired);
                nested.RecoverAsync().GetAwaiter().GetResult();
                Assert.False(nested.RecoveryRequired);
                Assert.Same(current, CatalogInvocationFrame.Current);
            }
            finally { nested.DisposeAsync().GetAwaiter().GetResult(); }
        };

        var receipt = await worker.StartInvoke(new SwitchOpenAllRequest(), default, null, new Attachment((_, _) => { }))
            .Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(receipt.ValueValidated, receipt.Error?.ToString());
        Assert.Equal(0, leaked);
        Assert.Contains("open status", observations);
        Assert.Contains("open result", observations);
        Assert.Contains("recover status", observations);
        Assert.Contains("recover result", observations);
        Assert.Equal(pending, observations.Contains("open registration"));
        Assert.Equal(pending, observations.Contains("recover registration"));
    }

    [Theory]
    [InlineData(8.0, 0.002)]
    [InlineData(9.5, null)]
    [InlineData(10.0, null)]
    public async Task Attached_deadline_uses_time_after_final_metadata(double elapsed, double? finalSeconds)
    {
        var backend = new Backend { CustomReply = () => new CatalogReply.State(true) };
        await using var handle = await Open(backend);
        CatalogInvocationFrame? enteredFrame = null;
        var attachment = new Attachment((frame, _) => enteredFrame = frame);
        var request = new SpectrumAnalyzerReadSweepCompleteRequest(0.005);
        var clock = new MutableInvocationClock { Ticks = TimeSpan.FromMilliseconds(1).Ticks };
        var samples = 0;
        var metadata = new Admission(() =>
        {
            Assert.Null(CatalogInvocationFrame.Current);
            if (++samples == 2) Interlocked.Exchange(ref clock.Ticks, TimeSpan.FromMilliseconds(elapsed).Ticks);
        });
        var deadline = new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.Zero, metadata);

        var receipt = await handle.StartInvoke(request, default, deadline, attachment).Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, samples);
        Assert.Same(request, enteredFrame!.SubmittedRequest);
        if (finalSeconds is { } seconds)
        {
            Assert.True(receipt.BackendStarted && receipt.ValueValidated);
            Assert.Null(receipt.Error);
            Assert.Same(receipt.ActualRequest, enteredFrame.ActualRequest);
            Assert.Equal(seconds, Assert.IsType<SpectrumAnalyzerReadSweepCompleteRequest>(receipt.ActualRequest).TimeoutSeconds);
        }
        else
        {
            Assert.False(receipt.BackendStarted);
            Assert.True(receipt.DeadlineBeforeDispatch);
            Assert.Null(receipt.ActualRequest);
            Assert.Equal(DriverErrorKind.Timeout, Assert.IsType<DriverException>(receipt.Error).Kind);
            Assert.Equal(0, backend.Calls);
        }
    }

    [Fact]
    public async Task A_fence_revoked_during_the_last_clock_sample_prevents_commit()
    {
        var backend = new Backend();
        await using var handle = await Open(backend);
        var fence = new CatalogInvocationFence();
        var samples = 0;
        var clock = new Clock(() =>
        {
            Assert.Null(CatalogInvocationFrame.Current);
            if (++samples == 2) fence.Revoke();
            return TimeSpan.Zero;
        });
        var attachment = new Attachment((_, registrar) => registrar.RequireLive(fence));
        var deadline = new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.Zero);

        var receipt = await handle.StartInvoke(new SwitchOpenAllRequest(), default, deadline, attachment).Terminal.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, samples);
        Assert.False(receipt.BackendStarted || receipt.DeadlineBeforeDispatch);
        Assert.Null(receipt.ActualRequest);
        Assert.Equal(DriverErrorKind.InvalidArgument, Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal(0, backend.Calls);
    }

    [Fact]
    public async Task An_attachment_without_a_deadline_preserves_the_omitted_provider_timeout()
    {
        var backend = new Backend { CustomReply = () => new CatalogReply.State(true) };
        await using var handle = await Open(backend);
        var request = new SpectrumAnalyzerReadSweepCompleteRequest(null);
        var entered = 0;
        var attachment = new Attachment((_, _) => ++entered);
        var deadline = new InvocationDeadline(new MutableInvocationClock(), TimeSpan.Zero, TimeSpan.FromMinutes(2), TimeSpan.Zero);
        backend.Hook = () => Assert.Same(request, CatalogInvocationFrame.Current?.ActualRequest);

        var failure = Assert.Throws<DriverException>(() => handle.StartInvoke(request, default, deadline, attachment));
        Assert.Equal(DriverErrorKind.InvalidArgument, failure.Kind);
        Assert.Equal(0, entered);
        Assert.Equal(0, backend.Calls);

        var receipt = await handle.StartInvoke(request, default, null, attachment).Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(receipt.Error);
        Assert.Equal(1, entered);
        Assert.Same(request, receipt.ActualRequest);
        Assert.Equal(1, backend.Calls);
    }
}
