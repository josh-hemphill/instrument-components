using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;
namespace InstrumentComponents.Helpers.Tests;

public sealed class WorkflowClientTests
{
    private static readonly DeviceCandidate Candidate = new(new Endpoint("test", "workflows"), new());
    private static readonly DriverSelection Selection = new(DriverId: "test.workflows");
    private static WorkflowOptions Options(IWorkflowClock? clock = null) => new(TimeSpan.FromSeconds(30), clock: clock);
    private sealed class Clock : IWorkflowClock, IInvocationClock
    {
        internal TimeSpan Current;
        internal Action? OnRead, OnDelay;
        public TimeSpan Now { get { OnRead?.Invoke(); return Current; } }
        public void Delay(TimeSpan delay, CancellationToken token) { token.ThrowIfCancellationRequested(); Current += delay; OnDelay?.Invoke(); }
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) { Delay(delay, token); return ValueTask.CompletedTask; }
    }
    private sealed class Backend : IDeviceBackend, IAsyncDeviceBackend, ICatalogBackend, IAsyncCatalogBackend
    {
        internal readonly List<CatalogOperation> Calls = [];
        internal Action<CatalogRequest>? Hook;
        internal int Closes;
        internal Action? CloseHook { get; set; }
        internal bool FailClose { get; set; }
        internal int NotReadyCount;
        internal bool WrongWaveform;
        internal Func<CatalogRequest, CatalogReply?>? Result;
        internal double Carrier = 1000, Input = 50, Reference = -20, Sweep = 1;
        internal SpectrumAmplitudeUnit AmplitudeUnit = SpectrumAmplitudeUnit.Dbm;
        internal IReadOnlySet<Operation> EffectiveOperations { get; init; } = Enum.GetValues<CatalogOperation>().Select(CatalogOperations.Runtime).ToFrozenSet();
        public IReadOnlySet<Operation> Operations => EffectiveOperations;
        internal Action? OnCatalog;
        ICatalogBackend IDeviceBackend.Catalog { get { OnCatalog?.Invoke(); return this; } }
        IAsyncCatalogBackend IAsyncDeviceBackend.Catalog { get { OnCatalog?.Invoke(); return this; } }
        public CatalogReply Invoke(CatalogRequest request)
        {
            lock (Calls) Calls.Add(request.Operation);
            Hook?.Invoke(request);
            if (Result?.Invoke(request) is { } custom) return custom;
            switch (request)
            {
                case SpectrumAnalyzerSetReferenceLevelRequest r: Reference = r.Level; AmplitudeUnit = r.AmplitudeUnit; break;
                case SpectrumAnalyzerSetInputImpedanceRequest r: Input = r.Ohms; break;
                case SpectrumAnalyzerSetCenterFrequencyRequest r: Carrier = r.Hz; break;
                case SpectrumAnalyzerSetSweepTimeRequest r: Sweep = r.Seconds; break;
                case OscilloscopeConfigurePulseWidthTriggerRequest:
                    return new CatalogReply.Numeric(new(0.0120001, Unit.Second));
                case OscilloscopeCaptureWaveformRequest r:
                    return new CatalogReply.Waveform(new([0, 1], WrongWaveform ? [0, 1, 2, 3] : [r.Channel, r.Channel + 1], WrongWaveform ? WaveformRepresentation.MinMaxEnvelope : WaveformRepresentation.Samples,
                        WrongWaveform ? 1 : null));
                case OscilloscopePollSingleRequest:
                case SpectrumAnalyzerReadSweepCompleteRequest:
                    return new CatalogReply.State(NotReadyCount-- <= 0);
                case SpectrumAnalyzerFetchCompletedTimeTraceRequest:
                    return new CatalogReply.TimeTrace(new([0, Sweep], [-20, -30], Carrier, SpectrumTimeBasis.NominalSweepPositions,
                        100, 100, true, Reference, 10, AmplitudeUnit, BinDurationS: Sweep, InputImpedanceOhms: Input,
                        DbmCalibrationImpedanceOhms: AmplitudeUnit == SpectrumAmplitudeUnit.Dbm ? Input : null, ReportedSweepTimeSeconds: Sweep));
            }
            return request.Result.Kind switch
            {
                ReplyKind.Unit => new CatalogReply.Empty(), ReplyKind.Quantity => new CatalogReply.Numeric(new(2, request.Result.Unit is Unit.ConfiguredDmm ? Unit.Volt : request.Result.Unit)),
                ReplyKind.Boolean => new CatalogReply.State(false), ReplyKind.Count => new CatalogReply.Count(0),
                _ => throw new InvalidOperationException("Fixture has no reply for " + request.Operation),
            };
        }
        public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
            => new(Invoke(request));
        public void Dispose() { CloseHook?.Invoke(); Interlocked.Increment(ref Closes); if (FailClose) throw new IOException("actual resource release failed"); }
    }
    private sealed class Factory(Backend backend, bool broadEnvelope = false) : IDriverFactory
    {
        internal int Opens;
        public DriverDescriptor Descriptor => new("test.workflows", DriverContract.Major, [new StandardScpiRule("test")], broadEnvelope ? Enum.GetValues<CatalogOperation>().Select(CatalogOperations.Runtime) : backend.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes => Enum.GetValues<ExecutionMode>().ToFrozenSet();
        public IDeviceBackend Open(DriverOpenContext context) { Interlocked.Increment(ref Opens); return backend; }
        public IDeviceBackend OpenWorker(DriverOpenContext context) => Open(context);
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Opens); return ValueTask.FromResult<IAsyncDeviceBackend>(backend); }
    }
    private static SyncDeviceClient Open(Backend backend) => SyncDeviceClient.Open(new([new Factory(backend)]), Candidate, Selection);
    private static Task<AsyncDeviceClient> OpenAsync(Backend backend, bool worker)
        => worker ? AsyncDeviceClient.OpenWorkerAsync(new([new Factory(backend)]), Candidate, Selection)
            : AsyncDeviceClient.OpenNativeAsync(new([new Factory(backend)]), Candidate, Selection);
    private static readonly CatalogOperation[] PulseSequence = [
        CatalogOperation.OscilloscopeConfigurePulseWidthTrigger, CatalogOperation.OscilloscopeSingle,
        CatalogOperation.OscilloscopeWaitSingle, CatalogOperation.OscilloscopeCaptureWaveform,
    ];

    [Fact]
    public void PulseWidthSequenceRequiresAllEffectiveOperationsBeforeConfiguration()
    {
        var requirements = new WorkflowRequirements(ExecutionMode.Sync, PulseSequence);
        foreach (var missing in PulseSequence)
        {
            var backend = new Backend
            {
                EffectiveOperations = Enum.GetValues<CatalogOperation>().Where(op => op != missing)
                    .Select(CatalogOperations.Runtime).ToFrozenSet(),
            };
            var factory = new Factory(backend, broadEnvelope: true);
            var registry = new DriverRegistry([factory]);
            Assert.True(requirements.Inspect(registry, Candidate, Selection).HasUnknown);
            Assert.Equal(0, factory.Opens);
            using var client = SyncDeviceClient.Open(registry, Candidate, Selection);
            var opened = requirements.EvaluateOpened(client, new EndpointFacts(operations: [KeyValuePair.Create(missing, true)]));
            Assert.Contains(opened.Findings, f => f.Requirement == $"Operation:{missing}" && f.Availability == RequirementAvailability.Unavailable);
            var error = Assert.Throws<DriverException>(() => client.Reserve(PulseSequence, Options()));
            Assert.Equal(DriverErrorKind.UnsupportedOperation, error.Kind);
            Assert.Empty(backend.Calls);
            if (missing == CatalogOperation.OscilloscopeConfigurePulseWidthTrigger)
            {
                client.AsOscilloscope().SetTriggerSlope("Positive");
                client.CaptureChannels(new ScopeCapturePlan([1], [1], Options())).RequireComplete();
                Assert.Equal(new[] { CatalogOperation.OscilloscopeSetTriggerSlope, CatalogOperation.OscilloscopeSingle,
                    CatalogOperation.OscilloscopeWaitSingle, CatalogOperation.OscilloscopeCaptureWaveform }, backend.Calls);
            }
        }
    }

    [Fact]
    public void PulseWidthConfigurationIsOwnedAndRequiresAFreshSingle()
    {
        var backend = new Backend();
        using var client = Open(backend);
        using var owner = client.Reserve(PulseSequence, Options());
        var scope = owner.AsOscilloscope();
        Quantity Configure() => scope.ConfigurePulseWidthTrigger(PulseTriggerSource.Channel2, PulsePolarity.Negative,
            PulseWidthCondition.ShorterThan, 0.012, -0.75, 0.000001);
        Assert.Throws<WorkflowException>(() => client.AsOscilloscope().ConfigurePulseWidthTrigger(
            PulseTriggerSource.Channel1, PulsePolarity.Positive, PulseWidthCondition.LongerThan, 0.010, 0.5, 0));
        Assert.Equal(0.0120001, Configure().Value);
        Assert.Equal(BackendOwnership.None, client.Snapshot.Backend);
        Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(2));
        scope.Single();
        Assert.Throws<WorkflowException>(() => Configure());
        scope.WaitSingle();
        Assert.Throws<WorkflowException>(() => Configure());
        scope.CaptureWaveform(2);
        owner.Complete();
        Assert.Equal(PulseSequence, backend.Calls);
    }

    [Theory]
    [InlineData(ExecutionMode.WorkerAsync)]
    [InlineData(ExecutionMode.NativeAsync)]
    public async Task PulseWidthConfigurationAsyncAndWorkerPreserveEpochGuards(ExecutionMode mode)
    {
        var backend = new Backend();
        await using var client = await OpenAsync(backend, mode == ExecutionMode.WorkerAsync);
        var opened = new WorkflowRequirements(mode, PulseSequence).EvaluateOpened(client);
        Assert.False(opened.HasKnownFailure || opened.HasUnknown);
        using var owner = client.Reserve(PulseSequence, Options());
        var scope = owner.AsOscilloscope();
        Task<Quantity> Configure() => scope.ConfigurePulseWidthTriggerAsync(PulseTriggerSource.Channel2,
            PulsePolarity.Negative, PulseWidthCondition.ShorterThan, 0.012, -0.75, 0.000001);
        Assert.Equal(0.0120001, (await Configure()).Value);
        await Assert.ThrowsAsync<WorkflowException>(() => scope.CaptureWaveformAsync(2));
        await scope.SingleAsync();
        await Assert.ThrowsAsync<WorkflowException>(Configure);
        await scope.WaitSingleAsync();
        await Assert.ThrowsAsync<WorkflowException>(Configure);
        await scope.CaptureWaveformAsync(2);
        owner.Complete();
        Assert.Equal(PulseSequence, backend.Calls);
    }

    [Fact]
    public void PulseWidthReconfigurationAfterVerifiedStopRequiresRearming()
    {
        var backend = new Backend { NotReadyCount = 1 };
        using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.OscilloscopeConfigurePulseWidthTrigger,
            CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopePollSingle,
            CatalogOperation.OscilloscopeAbortAcquisition, CatalogOperation.OscilloscopeCaptureWaveform], Options());
        var scope = owner.AsOscilloscope();
        Quantity Configure() => scope.ConfigurePulseWidthTrigger(PulseTriggerSource.Channel2, PulsePolarity.Negative,
            PulseWidthCondition.ShorterThan, 0.012, -0.75, 0.000001);
        Configure();
        scope.Single();
        Assert.False(scope.PollSingle());
        Assert.Throws<WorkflowException>(() => Configure());
        scope.AbortAcquisition();
        Configure();
        Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(2));
        scope.Single();
        Assert.True(scope.PollSingle());
        scope.CaptureWaveform(2);
        owner.Complete();
        Assert.Equal(new[] {
            CatalogOperation.OscilloscopeConfigurePulseWidthTrigger, CatalogOperation.OscilloscopeSingle,
            CatalogOperation.OscilloscopePollSingle, CatalogOperation.OscilloscopeAbortAcquisition,
            CatalogOperation.OscilloscopeConfigurePulseWidthTrigger, CatalogOperation.OscilloscopeSingle,
            CatalogOperation.OscilloscopePollSingle, CatalogOperation.OscilloscopeCaptureWaveform,
        }, backend.Calls);
    }

    private static BoundedScopeCapturePlan BoundedScope(Clock clock) =>
        new(new([1], [1], new(TimeSpan.FromSeconds(1), clock: clock)), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10));

    [Theory]
    [InlineData(CatalogOperation.OscilloscopePollSingle)]
    [InlineData(CatalogOperation.OscilloscopeAbortAcquisition)]
    public void BoundedScopeRequiresBothCapabilitiesBeforeArmAndPreservesLegacyWait(CatalogOperation missing)
    {
        var backend = new Backend
        {
            EffectiveOperations = Enum.GetValues<CatalogOperation>().Where(op => op != missing)
                .Select(CatalogOperations.Runtime).ToFrozenSet(),
        };
        var factory = new Factory(backend, broadEnvelope: true);
        var registry = new DriverRegistry([factory]);
        var plan = BoundedScope(new Clock());
        var requirements = plan.Requirements(ExecutionMode.Sync);
        var passive = requirements.Inspect(registry, Candidate, Selection);
        Assert.True(passive.HasUnknown);
        Assert.Equal(0, factory.Opens);
        using var client = SyncDeviceClient.Open(registry, Candidate, Selection);
        var opened = requirements.EvaluateOpened(client, new EndpointFacts(operations: [KeyValuePair.Create(missing, true)]));
        Assert.True(opened.HasKnownFailure);
        Assert.Contains(opened.Findings, f => f.Requirement == $"Operation:{missing}" && f.Availability == RequirementAvailability.Unavailable);
        var refused = Assert.Throws<DriverException>(() => client.CaptureChannelsBounded(plan));
        Assert.Equal(DriverErrorKind.UnsupportedOperation, refused.Kind);
        Assert.Empty(backend.Calls);
        client.CaptureChannels(plan.Capture).RequireComplete();
        Assert.Equal(CatalogOperation.OscilloscopeWaitSingle, backend.Calls[1]);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(10, 0)]
    [InlineData(10, 11)]
    [InlineData(1000, 1)]
    public void BoundedScopeRejectsInvalidWindows(int window, int interval)
    {
        var capture = BoundedScope(new Clock()).Capture;
        Assert.Throws<WorkflowException>(() => new BoundedScopeCapturePlan(capture, TimeSpan.FromMilliseconds(window), TimeSpan.FromMilliseconds(interval)));
    }

    [Fact]
    public void BoundedScopePlanLimitsPollCountIncludingFractionalIntervals()
    {
        var capture = new ScopeCapturePlan([1], [1], new(TimeSpan.FromSeconds(1001)));
        var interval = TimeSpan.FromMilliseconds(1);
        var window = interval * 1_000_000;
        _ = new BoundedScopeCapturePlan(capture, window, interval);
        var error = Assert.Throws<WorkflowException>(() => new BoundedScopeCapturePlan(capture, window + TimeSpan.FromTicks(1), interval));
        Assert.Equal(WorkflowErrorCode.InvalidPlan, error.Code);
    }

    [Fact]
    public async Task BoundedScopeDefaultClockRespectsFractionalDelays()
    {
        var clock = MonotonicWorkflowClock.Instance;
        foreach (var delay in new[] { TimeSpan.FromMicroseconds(1875), TimeSpan.FromMicroseconds(500) })
        {
            var before = clock.Now;
            clock.Delay(delay, default);
            Assert.True(clock.Now - before >= delay);
            before = clock.Now;
            await clock.DelayAsync(delay, default);
            Assert.True(clock.Now - before >= delay);
        }
    }

    public static IEnumerable<object[]> ScopeCases()
    {
        foreach (var row in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "scope-acquisition.tsv")).Skip(1))
            foreach (var mode in new[] { ExecutionMode.Sync, ExecutionMode.NativeAsync, ExecutionMode.WorkerAsync })
                yield return [mode, row];
    }

    [Theory]
    [MemberData(nameof(ScopeCases))]
    public Task BoundedScopeTranscripts(ExecutionMode mode, string row)
        => RunScopeTranscript(mode, row, ambient: false);

    [Theory]
    [InlineData("cancel-admission")]
    [InlineData("expired-cancel-admission")]
    public Task BoundedScopeSyncRecordsAmbientCancellationDuringAdmission(string scenario)
    {
        var row = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "scope-acquisition.tsv"))
            .Single(line => line.StartsWith(scenario + "\t", StringComparison.Ordinal));
        return RunScopeTranscript(ExecutionMode.Sync, row, ambient: true);
    }

    private static async Task RunScopeTranscript(ExecutionMode mode, string row, bool ambient)
    {
        var fields = row.Split('\t');
        var scenario = fields[0];
        var backend = new Backend { NotReadyCount = int.Parse(fields[1], System.Globalization.CultureInfo.InvariantCulture) };
        var clock = new Clock();
        using var stop = new CancellationTokenSource();
        var plan = BoundedScope(clock);
        if (scenario == "fractional")
            plan = new(plan.Capture, TimeSpan.FromMicroseconds(20250), TimeSpan.FromMicroseconds(10125));
        if (scenario.Contains("outer", StringComparison.Ordinal) && scenario != "outer-sliver")
            plan = new(plan.Capture, TimeSpan.FromMilliseconds(25), plan.PollInterval);
        backend.OnCatalog = () =>
        {
            switch (scenario, backend.Calls.Count)
            {
                case ("cancel-admission", 2):
                    stop.Cancel();
                    break;
                case ("expired-cancel-admission", 2):
                    clock.Current = TimeSpan.FromMilliseconds(20);
                    stop.Cancel();
                    break;
                case ("expired-first", 1):
                case ("expired-admission", 2):
                    clock.Current = TimeSpan.FromMilliseconds(20);
                    break;
                case ("expired-sliver", 2) when clock.Current < TimeSpan.FromMicroseconds(19500):
                    clock.Current = TimeSpan.FromMicroseconds(19500);
                    break;
                case ("expired-outer-tick", 2):
                    clock.Current = TimeSpan.FromMilliseconds(990) + TimeSpan.FromTicks(1);
                    break;
                case ("expired-outer", 2):
                    clock.Current = TimeSpan.FromSeconds(1);
                    break;
            }
        };
        int delays = 0;
        clock.OnDelay = () =>
        {
            delays++;
            switch (scenario)
            {
                case "ready-in-tail" when delays == 1:
                    Assert.Equal(TimeSpan.FromMilliseconds(11), clock.Current);
                    backend.NotReadyCount = 0;
                    break;
                case "cancel-delay":
                case "cancel-tail" when delays == 2: stop.Cancel(); break;
                case "frozen-tail" when delays == 2: clock.Current = TimeSpan.FromMilliseconds(19); break;
                case "frozen-delay": clock.Current = TimeSpan.Zero; break;
                case "regressed-delay": clock.Current = TimeSpan.FromMilliseconds(8); break;
                case "expired-precheck":
                case "expired-precheck-workflow":
                    // Delay postcondition, loop decision, then poll admission.
                    int reads = 0;
                    var expiry = TimeSpan.FromMilliseconds(scenario == "expired-precheck" ? 20 : 1000);
                    clock.OnRead = () => { if (++reads == 3) clock.Current = expiry; };
                    break;
            }
        };
        backend.Result = request =>
        {
            if (request is OscilloscopePollSingleRequest && backend.Calls.Count == 2)
                clock.Current = TimeSpan.FromMilliseconds(int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture));
            if (request is OscilloscopePollSingleRequest && backend.Calls.Count == 3)
            {
                switch (scenario)
                {
                    case "last-sliver": clock.Current += TimeSpan.FromMilliseconds(2); break;
                    case "outer-sliver": clock.Current += TimeSpan.FromMilliseconds(6); break;
                    case "outer-late": clock.Current = TimeSpan.FromSeconds(1); break;
                    case "edge-second": clock.Current = TimeSpan.FromMilliseconds(20); break;
                    case "late-second":
                    case "late-second-pending": clock.Current = TimeSpan.FromMilliseconds(21); break;
                }
            }
            switch (scenario, request)
            {
                case (_, OscilloscopeSingleRequest) when scenario.Contains("outer", StringComparison.Ordinal):
                    clock.Current = TimeSpan.FromMilliseconds(int.Parse(fields[2], System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case ("ready-in-tail", OscilloscopeAbortAcquisitionRequest):
                    Assert.Equal(0, backend.NotReadyCount);
                    Assert.Equal(TimeSpan.FromMilliseconds(20), clock.Current);
                    break;
                case ("expired-sliver", OscilloscopeAbortAcquisitionRequest):
                case ("last-sliver", OscilloscopeAbortAcquisitionRequest):
                    Assert.Equal(TimeSpan.FromMilliseconds(20), clock.Current);
                    break;
                case ("fractional", OscilloscopeAbortAcquisitionRequest):
                    Assert.Equal(TimeSpan.FromMicroseconds(20250), clock.Current);
                    break;
                case ("malformed-poll", OscilloscopePollSingleRequest):
                    return new CatalogReply.Empty();
                case ("malformed-abort", OscilloscopeAbortAcquisitionRequest):
                    return new CatalogReply.State(true);
                case ("timeout-poll", OscilloscopePollSingleRequest):
                case ("timeout-abort", OscilloscopeAbortAcquisitionRequest):
                    throw new DriverException(DriverErrorKind.Timeout, "Synthetic transport timeout");
                case ("cancel-poll", OscilloscopePollSingleRequest):
                case ("cancel-abort", OscilloscopeAbortAcquisitionRequest):
                    stop.Cancel();
                    break;
                case ("late-abort", OscilloscopeAbortAcquisitionRequest):
                    clock.Current = TimeSpan.FromSeconds(1);
                    break;
            }
            return null;
        };

        WorkflowReport<ScopeAcquisition> report;
        if (mode == ExecutionMode.Sync)
        {
            using var client = Open(backend);
            using var scope = ambient ? InvocationCancellation.Enter(stop.Token) : null;
            report = client.CaptureChannelsBounded(plan, ambient ? default : stop.Token);
            CheckScopeTranscript(fields, backend, report);
            if (scenario == "pending")
                Assert.IsType<ScopeAcquisition.Captured>(client.CaptureChannelsBounded(plan).RequireComplete());
        }
        else
        {
            await using var client = await OpenAsync(backend, mode == ExecutionMode.WorkerAsync);
            report = await client.CaptureChannelsBoundedAsync(plan, stop.Token);
            CheckScopeTranscript(fields, backend, report);
        }
    }

    private static void CheckScopeTranscript(string[] fields, Backend backend, WorkflowReport<ScopeAcquisition> report)
    {
        Assert.Equal(fields[6].Split(',').Select(name => "Oscilloscope" + name), backend.Calls.Select(op => op.ToString()));
        var expired = fields[0].StartsWith("expired-", StringComparison.Ordinal);
        var denied = report.Dispatches.Where(d => d.Disposition == DispatchDisposition.NeverDispatched);
        if (expired || fields[0] == "cancel-admission")
        {
            var receipt = Assert.Single(denied);
            Assert.Equal(CatalogOperation.OscilloscopePollSingle, receipt.Operation);
            Assert.Equal(expired, receipt.DeadlineBeforeDispatch);
            Assert.Equal(fields[3] == "Cancelled", receipt.CallerCancellation);
            Assert.False(receipt.RuntimeRecoveryRequired);
            Assert.NotEqual(true, receipt.BackendStarted);
            if (expired)
            {
                Assert.False(receipt.BackendStarted);
                Assert.Equal(!fields[0].StartsWith("expired-precheck", StringComparison.Ordinal), receipt.RuntimeAdmissionAttempted);
            }
            Assert.True(receipt.ProviderTerminal && !receipt.ValueValidated);
        }
        else Assert.Empty(denied);
        var dispatched = report.Dispatches.Where(d => d.Disposition != DispatchDisposition.NeverDispatched);
        Assert.All(dispatched, d => Assert.False(d.DeadlineBeforeDispatch));
        Assert.Equal(backend.Calls, dispatched.Select(d => d.Operation));
        Assert.Equal(fields[3], report.Termination.ToString());
        Assert.Equal(fields[5], report.FinalState.Backend.ToString());
        Assert.Null(report.PartialPrefix);
        if (report.Termination == WorkflowTermination.Complete)
        {
            Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
            Assert.All(report.Dispatches, d => Assert.True((d.DeadlineBeforeDispatch || d.ValueValidated) && d.ProviderTerminal));
            if (fields[4] == "Captured")
            {
                var capture = Assert.IsType<ScopeAcquisition.Captured>(report.RequireComplete());
                Assert.Equal(1u, Assert.Single(capture.Group.Channels).Channel);
            }
            else
            {
                Assert.Equal("PendingAborted", fields[4]);
                Assert.IsType<ScopeAcquisition.PendingAborted>(report.RequireComplete());
            }
        }
        else
        {
            Assert.Null(report.CompletedValue);
            Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
            if (fields[4] == "InvalidPlan")
                Assert.Equal(WorkflowErrorCode.InvalidPlan, Assert.IsType<WorkflowException>(report.PrimaryFailure).Code);
            else if (report.Termination == WorkflowTermination.Failed)
                Assert.Equal(fields[4], Assert.IsType<DriverException>(report.PrimaryFailure).Kind.ToString());
        }
    }

    public static IEnumerable<object[]> ScopeAdmissionCases()
    {
        foreach (var mode in new[] { ExecutionMode.Sync, ExecutionMode.NativeAsync, ExecutionMode.WorkerAsync })
            foreach (var operation in new[] { "poll", "abort", "recipe-abort" })
                foreach (var (cancel, expire) in new[] { (true, false), (false, true), (true, true) })
                    yield return [mode, operation, cancel, expire];
    }

    [Theory]
    [MemberData(nameof(ScopeAdmissionCases))]
    public async Task OwnedScopeAdmissionAfterCatalogLookup(ExecutionMode mode, string operation, bool cancel, bool expire)
    {
        bool recipe = operation == "recipe-abort";
        CatalogRequest request = operation == "poll" ? new OscilloscopePollSingleRequest() : new OscilloscopeAbortAcquisitionRequest();
        var backend = new Backend { NotReadyCount = recipe ? 2 : 0 };
        var clock = new Clock { Current = TimeSpan.FromMilliseconds(500) };
        var options = new WorkflowOptions(TimeSpan.FromSeconds(1), clock: clock).WithForwardOrigin(TimeSpan.Zero);
        var plan = new BoundedScopeCapturePlan(new([1], [1], options), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(10));
        using var stop = new CancellationTokenSource();
        backend.OnCatalog = () =>
        {
            if (backend.Calls.Count != (recipe ? 3 : 1)) return;
            if (expire) clock.Current = TimeSpan.FromSeconds(1);
            if (cancel) stop.Cancel();
        };
        using var sync = mode == ExecutionMode.Sync ? Open(backend) : null;
        await using var asyncClient = sync is null ? await OpenAsync(backend, mode == ExecutionMode.WorkerAsync) : null;
        if (recipe)
        {
            var report = sync is null ? await asyncClient!.CaptureChannelsBoundedAsync(plan, stop.Token)
                : sync.CaptureChannelsBounded(plan, stop.Token);
            Assert.Equal(expire ? WorkflowTermination.Deadline : WorkflowTermination.Cancelled, report.Termination);
            Assert.Null(report.CompletedValue);
        }
        else if (sync is not null)
        {
            using var owner = sync.Reserve(BoundedScopeCapturePlan.RequiredOperations, options);
            owner.AsOscilloscope().Single();
            using (InvocationCancellation.Enter(stop.Token))
                CheckFailure(Record.Exception(() => owner.Invoke(request)));
            Assert.Equal(WorkflowErrorCode.UnsupportedLifecycle,
                Assert.Throws<WorkflowException>(() => owner.AsOscilloscope().CaptureWaveform(1)).Code);
        }
        else
        {
            using var owner = asyncClient!.Reserve(BoundedScopeCapturePlan.RequiredOperations, options);
            await owner.AsOscilloscope().SingleAsync();
            CheckFailure(await Record.ExceptionAsync(() => owner.InvokeAsync(request, stop.Token)));
            Assert.Equal(WorkflowErrorCode.UnsupportedLifecycle,
                (await Assert.ThrowsAsync<WorkflowException>(() => owner.AsOscilloscope().CaptureWaveformAsync(1))).Code);
        }

        var snapshot = sync?.Snapshot ?? asyncClient!.Snapshot;
        Assert.Equal(recipe ? [CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopePollSingle,
            CatalogOperation.OscilloscopePollSingle] : [CatalogOperation.OscilloscopeSingle], backend.Calls);
        Assert.Equal(ClientHealth.Quarantined, snapshot.Health);
        Assert.Equal(BackendOwnership.ScopePending, snapshot.Backend);
        var receipt = Assert.IsType<DispatchReceipt>(snapshot.LastDispatch);
        Assert.Equal(request.Operation, receipt.Operation);
        Assert.Equal(DispatchDisposition.NeverDispatched, receipt.Disposition);
        Assert.Equal(expire, receipt.DeadlineBeforeDispatch);
        Assert.Equal(cancel, receipt.CallerCancellation);
        Assert.True(receipt.ProviderTerminal && !receipt.ValueValidated && !receipt.RuntimeRecoveryRequired);
        Assert.True(receipt.RuntimeAdmissionAttempted);
        Assert.False(receipt.BackendStarted);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch);
        Assert.Null(receipt.ActualRequest);

        void CheckFailure(Exception? error)
        {
            if (expire) Assert.Equal(WorkflowErrorCode.Deadline, Assert.IsType<WorkflowException>(error).Code);
            else Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, Assert.IsType<DriverException>(error).Kind);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void OwnedScopeSyncHonorsCallTimeAmbientStop(bool abort, bool passToken)
    {
        var backend = new Backend();
        using var client = Open(backend);
        using var caller = new CancellationTokenSource();
        using (var owner = client.Reserve(BoundedScopeCapturePlan.RequiredOperations, Options()))
        {
            var scope = owner.AsOscilloscope();
            scope.Single();
            using (InvocationCancellation.Enter(new CancellationToken(true)))
            {
                Assert.ThrowsAny<OperationCanceledException>(() =>
                {
                    if (passToken)
                        owner.Invoke(abort ? new OscilloscopeAbortAcquisitionRequest() : new OscilloscopePollSingleRequest(), caller.Token);
                    else if (abort) scope.AbortAcquisition();
                    else scope.PollSingle();
                });
                Assert.True(InvocationCancellation.Token.IsCancellationRequested);
            }
            Assert.Equal(ClientHealth.Reserved, owner.Snapshot.Health);
            Assert.Equal(BackendOwnership.ScopePending, owner.Snapshot.Backend);
            Assert.Equal(WorkflowErrorCode.UnsupportedLifecycle, Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(1)).Code);
            Assert.Equal(CatalogOperation.OscilloscopeSingle, Assert.Single(owner.Dispatches).Operation);
        }
        Assert.Equal([CatalogOperation.OscilloscopeSingle], backend.Calls);
        Assert.Equal(ClientHealth.Quarantined, client.Snapshot.Health);
        Assert.Equal(BackendOwnership.ScopePending, client.Snapshot.Backend);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OwnedScopeSyncFreshCallerCannotReplaceReservationStop(bool capturedAmbient)
    {
        var backend = new Backend();
        using var client = Open(backend);
        using var stop = new CancellationTokenSource();
        using var caller = new CancellationTokenSource();
        DeviceReservation owner;
        using (InvocationCancellation.Enter(capturedAmbient ? stop.Token : default))
            owner = client.Reserve(BoundedScopeCapturePlan.RequiredOperations, Options(), capturedAmbient ? default : stop.Token);
        using (owner)
        {
            owner.AsOscilloscope().Single();
            stop.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => owner.Invoke(new OscilloscopePollSingleRequest(), caller.Token));
            Assert.ThrowsAny<OperationCanceledException>(() => owner.Invoke(new OscilloscopeAbortAcquisitionRequest(), caller.Token));
            Assert.Equal(BackendOwnership.ScopePending, owner.Snapshot.Backend);
        }
        Assert.Equal([CatalogOperation.OscilloscopeSingle], backend.Calls);
        Assert.Equal(ClientHealth.Quarantined, client.Snapshot.Health);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OwnedScopeSyncLateAmbientStopQuarantinesAfterDispatch(bool abort)
    {
        var backend = new Backend();
        using var client = Open(backend);
        using var owner = client.Reserve(BoundedScopeCapturePlan.RequiredOperations, Options());
        var scope = owner.AsOscilloscope();
        scope.Single();
        using var ambient = new CancellationTokenSource();
        backend.Hook = _ => ambient.Cancel();
        using (InvocationCancellation.Enter(ambient.Token))
        {
            var error = Assert.Throws<DriverException>(() =>
            {
                if (abort) scope.AbortAcquisition();
                else scope.PollSingle();
            });
            Assert.Equal(DriverErrorKind.Cancelled, error.Kind);
            Assert.Equal(ambient.Token, InvocationCancellation.Token);
        }
        var receipt = owner.Dispatches.Last();
        Assert.True(receipt.CallerCancellation && receipt.ProviderTerminal);
        Assert.Equal(DispatchDisposition.UncertainAfterDispatch, receipt.Disposition);
        Assert.Equal(ClientHealth.Quarantined, owner.Snapshot.Health);
        Assert.Equal(BackendOwnership.Unknown, owner.Snapshot.Backend);
        Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(1));
        Assert.Equal([CatalogOperation.OscilloscopeSingle,
            abort ? CatalogOperation.OscilloscopeAbortAcquisition : CatalogOperation.OscilloscopePollSingle], backend.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedScopeAsyncExplicitCancellationOnly(bool worker)
    {
        var backend = new Backend { NotReadyCount = 1 };
        await using var client = await OpenAsync(backend, worker);
        using var owner = client.Reserve(BoundedScopeCapturePlan.RequiredOperations, Options());
        var scope = owner.AsOscilloscope();
        await scope.SingleAsync();
        using (InvocationCancellation.Enter(new CancellationToken(true)))
        {
            Assert.False(await scope.PollSingleAsync());
            await scope.AbortAcquisitionAsync();
        }
        owner.Complete();
        Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OwnedScopePollKeepsPendingUntilReadyOrExplicitAbort(bool abort)
    {
        var backend = new Backend { NotReadyCount = 2 };
        using var c = Open(backend);
        using var owner = c.Reserve([CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopePollSingle,
            CatalogOperation.OscilloscopeAbortAcquisition, CatalogOperation.OscilloscopeCaptureWaveform], Options());
        var scope = owner.AsOscilloscope();
        Assert.Throws<WorkflowException>(() => scope.PollSingle());
        Assert.Throws<WorkflowException>(() => scope.AbortAcquisition());
        Assert.Empty(backend.Calls);
        scope.Single();
        Assert.Throws<WorkflowException>(() => c.AsOscilloscope().PollSingle());
        Assert.Throws<WorkflowException>(() => c.AsOscilloscope().AbortAcquisition());
        Assert.Throws<WorkflowException>(owner.Complete);
        for (var i = 0; i < 2; i++)
        {
            Assert.False(scope.PollSingle());
            Assert.Equal(BackendOwnership.ScopePending, c.Snapshot.Backend);
            Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(1));
        }
        Assert.Equal(3, backend.Calls.Count);
        if (abort)
        {
            scope.AbortAcquisition();
            Assert.Equal(BackendOwnership.None, c.Snapshot.Backend);
            Assert.Throws<WorkflowException>(() => scope.CaptureWaveform(1));
            Assert.Throws<WorkflowException>(() => scope.PollSingle());
            Assert.Equal(4, backend.Calls.Count);
        }
        else
        {
            Assert.True(scope.PollSingle());
            Assert.Equal(BackendOwnership.ScopeComplete, c.Snapshot.Backend);
            Assert.Throws<WorkflowException>(() => scope.AbortAcquisition());
            Assert.Throws<WorkflowException>(owner.Complete);
            scope.CaptureWaveform(1);
            Assert.Equal(5, backend.Calls.Count);
        }
        owner.Complete();
        Assert.Equal(BackendOwnership.None, c.Snapshot.Backend);
    }
    [Theory]
    [InlineData(false, "ready")]
    [InlineData(true, "ready")]
    [InlineData(false, "abort")]
    [InlineData(true, "abort")]
    [InlineData(false, "malformed")]
    [InlineData(true, "malformed")]
    public async Task OwnedScopePollAsyncAndWorkerModes(bool worker, string mode)
    {
        var backend = new Backend { NotReadyCount = 1 };
        await using var c = await OpenAsync(backend, worker);
        using var owner = c.Reserve([CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopePollSingle,
            CatalogOperation.OscilloscopeAbortAcquisition, CatalogOperation.OscilloscopeCaptureWaveform], Options());
        var scope = owner.AsOscilloscope();
        await scope.SingleAsync();
        Assert.False(await scope.PollSingleAsync());
        await Assert.ThrowsAsync<WorkflowException>(() => scope.CaptureWaveformAsync(1));
        Assert.Equal(2, backend.Calls.Count);
        if (mode == "malformed")
        {
            backend.Result = request => request is OscilloscopePollSingleRequest ? new CatalogReply.Empty() : null;
            var malformed = await Assert.ThrowsAsync<DriverException>(() => scope.PollSingleAsync());
            Assert.Equal(DriverErrorKind.DriverContractViolation, malformed.Kind);
            await Assert.ThrowsAsync<WorkflowException>(() => scope.CaptureWaveformAsync(1));
            Assert.Throws<WorkflowException>(owner.Complete);
            Assert.Equal(3, backend.Calls.Count);
            Assert.Equal(ClientHealth.Quarantined, c.Snapshot.Health);
            return;
        }
        if (mode == "abort")
        {
            await scope.AbortAcquisitionAsync();
            await Assert.ThrowsAsync<WorkflowException>(() => scope.CaptureWaveformAsync(1));
            Assert.Equal(3, backend.Calls.Count);
        }
        else
        {
            Assert.True(await scope.PollSingleAsync());
            await scope.CaptureWaveformAsync(1);
            Assert.Equal(4, backend.Calls.Count);
        }
        owner.Complete();
        Assert.Equal(BackendOwnership.None, c.Snapshot.Backend);
    }
    [Fact]
    public void OwningRolePolicyCoversEveryOperationAndUnknownRefuses()
    {
        Assert.Equal(Enum.GetValues<CatalogOperation>().Order(), CatalogLifecycles.KnownOperations.Order());
        Assert.All(CatalogLifecycles.KnownOperations, operation => Assert.True(Enum.IsDefined(CatalogLifecycles.Role(operation))));
        Assert.Throws<DriverException>(() => CatalogLifecycles.Role((CatalogOperation)int.MaxValue));
    }
    [Fact]
    public void ViewsShareReservationAndAcquiredDisposeCannotUnlock()
    {
        var backend = new Backend(); using var client = Open(backend);
        using (var owner = client.Reserve([CatalogOperation.OscilloscopeSingle], Options()))
        {
            Assert.Equal(WorkflowErrorCode.Reserved, Assert.Throws<WorkflowException>(() => client.AsSwitch().OpenAll()).Code);
            owner.AsOscilloscope().Single();
            Assert.Equal(WorkflowErrorCode.Incomplete, Assert.Throws<WorkflowException>(owner.Complete).Code);
        }
        Assert.Equal(ClientHealth.Quarantined, client.Snapshot.Health);
        Assert.Equal(BackendOwnership.ScopePending, client.Snapshot.Backend);
        Assert.Throws<WorkflowException>(() => client.Invoke(new ClearStatusRequest()));
        Assert.Throws<WorkflowException>(() => client.RetireOwnedState(false));
        Assert.Equal([CatalogOperation.OscilloscopeSingle], backend.Calls);
        client.RetireOwnedState(true);
        Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
        client.AsSwitch().OpenAll();
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ScopeRecipeHasOneArmWaitAndManyPrivateFetches(bool worker)
    {
        var backend = new Backend(); await using var client = await OpenAsync(backend, worker);
        var plan = new ScopeCapturePlan([1, 2], [1, 2], Options(), requiredRepresentation: WaveformRepresentation.Samples,
            hostDeclaredRepresentation: WaveformRepresentation.Samples);
        var report = await client.CaptureChannelsAsync(plan);
        Assert.Equal(2, report.RequireComplete().Channels.Count);
        Assert.Equal(CaptureRelationship.ExclusiveRecipeOnly, report.RequireComplete().Relationship);
        Assert.Equal(AcquisitionEpochEvidence.Unknown, report.RequireComplete().BackendEpoch);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
        Assert.Equal([CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopeWaitSingle,
            CatalogOperation.OscilloscopeCaptureWaveform, CatalogOperation.OscilloscopeCaptureWaveform], backend.Calls);
    }
    [Fact]
    public void PartialScopeCaptureStaysFencedAndNeverRearms()
    {
        var backend = new Backend(); using var client = Open(backend);
        backend.Hook = request => { if (request is OscilloscopeCaptureWaveformRequest { Channel: 2 }) throw new DriverException(DriverErrorKind.Transport, "truncated waveform"); };
        var report = client.CaptureChannels(new([1, 2], [1, 2], Options()));
        Assert.Equal(WorkflowTermination.Failed, report.Termination);
        Assert.Null(report.CompletedValue); Assert.Single(report.PartialPrefix!.Channels);
        Assert.Throws<WorkflowException>(() => report.RequireComplete());
        Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
        Assert.Equal(BackendOwnership.Unknown, report.FinalState.Backend);
        Assert.Equal(1, backend.Calls.Count(o => o == CatalogOperation.OscilloscopeSingle));
    }
    [Fact]
    public void UnsupportedSplitStateAndAbsentInventoryRefuseBeforeTraffic()
    {
        var backend = new Backend(); using var client = Open(backend);
        CatalogRequest[] unsupported = [new DmmInitiateRequest(), new DmmArmImmediateRequest(true), new DmmFetchRequest(), new DmmSoftwareTriggerRequest(),
            new PowerMeterInitiateRequest(), new PowerMeterFetchRequest(), new OscilloscopeRunRequest(), new SpectrumAnalyzerSweepContinuousRequest(true),
            new SpectrumAnalyzerSweepContinuousRequest(false), new AbortRequest(), new OscilloscopeSingleRequest()];
        foreach (var request in unsupported) Assert.Throws<WorkflowException>(() => client.Invoke(request));
        Assert.Throws<WorkflowException>(() => new ScopeCapturePlan([3], [1, 2], Options()));
        Assert.Throws<WorkflowException>(() => client.Reserve([CatalogOperation.OscilloscopeRun], Options()));
        Assert.Empty(backend.Calls);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PollingCountsOnlyAcceptedReadsAndEndsOnce(bool worker)
    {
        var backend = new Backend(); var clock = new Clock(); await using var client = await OpenAsync(backend, worker);
        var report = await client.PollVoltageDcAsync(new(3, TimeSpan.FromMilliseconds(10), true, true, Options(clock)));
        var result = report.RequireComplete();
        Assert.Equal(3, result.Observations.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(20), result.Observations[2].HostStart);
        Assert.All(result.Observations, observation => Assert.Equal(Unit.Volt, observation.Value.Unit));
        Assert.Equal(1, backend.Calls.Count(o => o == CatalogOperation.DmmBeginVoltageDcPolling));
        Assert.Equal(3, backend.Calls.Count(o => o == CatalogOperation.DmmPollVoltageDc));
        Assert.Equal(CatalogOperation.DmmEndVoltageDcPolling, backend.Calls[^1]);
        Assert.Single(report.Cleanup); Assert.True(report.Cleanup[0].Succeeded);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Fact]
    public async Task WorkerLateKnownBeginCancellationDrainsThenEndsWithFreshToken()
    {
        var backend = new Backend(); using var stop = new CancellationTokenSource();
        backend.Hook = request => { if (request is DmmBeginVoltageDcPollingRequest) stop.Cancel(); };
        await using var client = await OpenAsync(backend, true);
        var report = await client.PollVoltageDcAsync(new(2, TimeSpan.Zero, true, true, Options()), stop.Token);
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination);
        Assert.Equal([CatalogOperation.DmmBeginVoltageDcPolling, CatalogOperation.DmmEndVoltageDcPolling], backend.Calls);
        Assert.Empty(report.PartialPrefix!.Observations); Assert.Null(report.CompletedValue);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task HiddenNativeOrSyncBeginCommitCannotJustifyEnd(bool native)
    {
        var backend = new Backend(); using var stop = new CancellationTokenSource();
        backend.Hook = request => { if (request is DmmBeginVoltageDcPollingRequest) stop.Cancel(); };
        WorkflowReport<ObservationSeries> report;
        if (native)
        { await using var client = await OpenAsync(backend, false); report = await client.PollVoltageDcAsync(new(2, TimeSpan.Zero, true, true, Options()), stop.Token); }
        else
        { using var client = Open(backend); report = client.PollVoltageDc(new(2, TimeSpan.Zero, true, true, Options()), stop.Token); }
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination);
        Assert.Equal([CatalogOperation.DmmBeginVoltageDcPolling], backend.Calls);
        Assert.Equal(BackendOwnership.Unknown, report.FinalState.Backend);
        Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
        Assert.False(report.Cleanup[0].Attempted);
    }
    [Fact]
    public void EndFailurePreservesPrimaryAndNeverReplays()
    {
        var backend = new Backend(); var original = new DriverException(DriverErrorKind.CancelledBeforeDispatch, "poll untouched");
        backend.Hook = request => { if (request is DmmPollVoltageDcRequest) throw original; if (request is DmmEndVoltageDcPollingRequest) throw new DriverException(DriverErrorKind.Transport, "End admission failed"); };
        using var client = Open(backend); var report = client.PollVoltageDc(new(2, TimeSpan.Zero, true, true, Options()));
        Assert.Same(original, report.PrimaryFailure);
        Assert.Equal(1, backend.Calls.Count(o => o == CatalogOperation.DmmEndVoltageDcPolling));
        Assert.False(report.Cleanup[0].Succeeded);
        Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ZeroSpanProgramsUnitFirstAndFetchesCompletedOnce(bool worker)
    {
        var backend = new Backend { NotReadyCount = 2 }; var clock = new Clock(); await using var client = await OpenAsync(backend, worker);
        var plan = new ZeroSpanPlan(1000, 1000000, SpectrumAmplitudeUnit.Dbv, -20, 2, TimeSpan.FromMilliseconds(10), true, Options(clock));
        var report = await client.CaptureZeroSpanAsync(plan);
        var capture = report.RequireComplete();
        Assert.Equal(MetadataProvenance.BackendReported, capture.InputImpedanceProvenance);
        Assert.Equal(SpectrumAmplitudeUnit.Dbv, capture.BackendReported.AmplitudeUnit);
        Assert.Equal(CatalogOperation.SpectrumAnalyzerSetReferenceLevel, backend.Calls[0]);
        Assert.Equal(CatalogOperation.SpectrumAnalyzerSetInputImpedance, backend.Calls[1]);
        Assert.Equal(3, backend.Calls.Count(o => o == CatalogOperation.SpectrumAnalyzerReadSweepComplete));
        Assert.Equal(1, backend.Calls.Count(o => o == CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace));
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerCaptureTimeTrace, backend.Calls);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Fact]
    public void UnsafeZeroSpanAndStrictUnobservedImpedanceRefuseLocally()
    {
        var backend = new Backend(); using var client = Open(backend);
        Assert.Throws<WorkflowException>(() => new ZeroSpanPlan(1000, 1000000, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 50));
        Assert.Throws<WorkflowException>(() => new ZeroSpanPlan(1000, 1000000, SpectrumAmplitudeUnit.Dbv, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), requireActualImpedanceReadback: true));
        Assert.Empty(backend.Calls);
    }
    [Fact]
    public async Task AdmissionBusyAndCloseDoNotExposePrivateHandleOrAllowAnotherCall()
    {
        var backend = new Backend(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        backend.Hook = _ => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); };
        await using var client = await OpenAsync(backend, true);
        var invocation = client.InvokeAsync(new SwitchOpenAllRequest());
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        try
        {
            var failure = await Assert.ThrowsAsync<WorkflowException>(() => client.AsSwitch().OpenAllAsync());
            Assert.Equal(WorkflowErrorCode.Busy, failure.Code);
            Assert.Throws<WorkflowException>(() => client.Reserve([], Options()));
            client.RequestClose();
            Assert.Equal(ClientHealth.Closing, client.Snapshot.Health);
            Assert.Equal(0, backend.Closes);
        }
        finally { release.Set(); }
        await invocation;
        await client.JoinCloseAsync();
        Assert.Equal(ClientHealth.Closed, client.Snapshot.Health);
        Assert.Equal(BackendOwnership.Closed, client.Snapshot.Backend);
        Assert.Equal(1, backend.Closes);
    }
    [Fact]
    public void HostRepresentationMismatchAfterArmFencesCopiedCapture()
    {
        var backend = new Backend { WrongWaveform = true }; using var client = Open(backend);
        var report = client.CaptureChannels(new([1], [1], Options(), requiredRepresentation: WaveformRepresentation.Samples, hostDeclaredRepresentation: WaveformRepresentation.Samples));
        Assert.Equal(WorkflowTermination.Failed, report.Termination);
        Assert.Equal(WorkflowErrorCode.MetadataMismatch, Assert.IsType<WorkflowException>(report.PrimaryFailure).Code);
        Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
        Assert.Equal(BackendOwnership.ScopeComplete, report.FinalState.Backend);
        Assert.Empty(report.PartialPrefix!.Channels);
    }
    [Fact]
    public void ScalarSeriesUsesFixedDelayAndRejectsLateSample()
    {
        var backend = new Backend(); var clock = new Clock(); using var client = Open(backend);
        clock.OnDelay = () => Assert.Throws<WorkflowException>(() => client.AsSwitch().OpenAll());
        var count = 0;
        backend.Result = request => {
            if (request is DmmMeasureVoltageDcRequest && ++count == 2) clock.Current += TimeSpan.FromSeconds(40);
            return null;
        };
        var report = client.Sample(new(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 3, TimeSpan.FromMilliseconds(10), Options(clock)));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination);
        Assert.Single(report.PartialPrefix!.Observations);
        Assert.Equal(2, backend.Calls.Count);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task KnownBeginBeforeFacadeStopGetsFreshEndInEveryMode(int mode)
    {
        var backend = new Backend(); var clock = new Clock(); using var stop = new CancellationTokenSource();
        clock.OnRead = () => { if (backend.Calls.LastOrDefault() == CatalogOperation.DmmBeginVoltageDcPolling) stop.Cancel(); };
        WorkflowReport<ObservationSeries> report;
        var plan = new DcPollingPlan(2, TimeSpan.Zero, true, true, Options(clock));
        if (mode == 0) { using var client = Open(backend); report = client.PollVoltageDc(plan, stop.Token); }
        else { await using var client = await OpenAsync(backend, mode == 2); report = await client.PollVoltageDcAsync(plan, stop.Token); }
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination);
        Assert.Equal([CatalogOperation.DmmBeginVoltageDcPolling, CatalogOperation.DmmEndVoltageDcPolling], backend.Calls);
        Assert.True(report.Cleanup[0].Succeeded); Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }

    [Fact]
    public void PassivePreflightNeverOpensAndEffectiveAbsenceOverridesHostDeclaration()
    {
        var backend = new Backend(); var factory = new Factory(backend); var registry = new DriverRegistry([factory]);
        var requirements = new WorkflowRequirements(ExecutionMode.WorkerAsync, [CatalogOperation.DmmPollVoltageDc],
            channels: [2], modules: ["moduleA"], authorities: [HostAuthority.ExclusiveEndpoint], messageFeatures: [MessageFeature.RawBinary], minimumBodyBytes: 12013);
        var passive = requirements.Inspect(registry, Candidate, Selection);
        Assert.Equal(0, factory.Opens); Assert.True(passive.HasUnknown); Assert.False(passive.HasKnownFailure);
        var facts = new EndpointFacts(operations: [KeyValuePair.Create(CatalogOperation.DmmPollVoltageDc, true)],
            availableChannels: [1], presentModules: [], authorities: [KeyValuePair.Create(HostAuthority.ExclusiveEndpoint, false)]);
        var emptyBackend = new Backend { EffectiveOperations = new HashSet<Operation>() };
        var openedFactory = new Factory(emptyBackend, broadEnvelope: true);
        using var opened = SyncDeviceClient.Open(new([openedFactory]), Candidate, Selection);
        var report = requirements.EvaluateOpened(opened, facts);
        Assert.Equal(0, factory.Opens); Assert.Equal(1, openedFactory.Opens); Assert.True(report.HasKnownFailure);
        var operation = Assert.Single(report.Findings, f => f.Requirement == "Operation:DmmPollVoltageDc");
        Assert.Equal(RequirementAvailability.Unavailable, operation.Availability);
        Assert.Equal(RequirementEvidenceSource.EffectiveOpened, operation.Source);
        Assert.Contains(report.Findings, f => f.Requirement == "Module:moduleA" && f.Availability == RequirementAvailability.Unavailable);
        Assert.Contains(report.Findings, f => f.Requirement == "MessageFeature:RawBinary" && f.Availability == RequirementAvailability.Unknown);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void CleanupGatesContactMovesOnActualOutputOffReadback(bool acknowledgeOff)
    {
        var sourceBackend = new Backend(); var switchBackend = new Backend();
        sourceBackend.Result = request => request is DcPowerSupplyOutputStateQueryRequest ? new CatalogReply.State(!acknowledgeOff) : null;
        using var source = Open(sourceBackend); using var routes = Open(switchBackend);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], Options());
        using var switchOwner = routes.Reserve([CatalogOperation.SwitchOpenChannels, CatalogOperation.SwitchChannelIsClosed], Options());
        var plan = new CleanupPlan([
            new("off", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("offReadback", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"]),
            new("open", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1001])), true, ["offReadback"]),
            new("openReadback", routes.Binding.ClientId, new CleanupAction.VerifyChannelOpen(1001), true, ["open"]),
        ]);
        var outcomes = CleanupRunner.Run(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(switchOwner)], Options());
        Assert.True(outcomes[0].Succeeded);
        Assert.Equal(acknowledgeOff, outcomes[1].Succeeded);
        Assert.Equal(acknowledgeOff, outcomes[2].Attempted);
        Assert.Equal(acknowledgeOff, outcomes[3].Succeeded);
        if (!acknowledgeOff)
        { Assert.Equal(CleanupDisposition.SkippedUnsafe, outcomes[2].Disposition); Assert.Empty(switchBackend.Calls); }
        else Assert.Equal([CatalogOperation.SwitchOpenChannels, CatalogOperation.SwitchChannelIsClosed], switchBackend.Calls);
        sourceOwner.Complete(); switchOwner.Complete();
    }
    [Fact]
    public void CleanupPreflightsAllDeclaredActionsBeforeAnyTraffic()
    {
        var backend = new Backend(); using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.DcPowerSupplyOutputEnable], Options());
        var plan = new CleanupPlan([new("off", client.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("verify", client.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"])]);
        Assert.Throws<WorkflowException>(() => CleanupRunner.Run(plan, [CleanupParticipant.From(owner)], Options()));
        Assert.Empty(backend.Calls);
    }
    [Fact]
    public void AuthorizedOwnerRetirementInvalidatesReservationWithoutRequarantiningClient()
    {
        var backend = new Backend(); using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.OscilloscopeSingle], Options());
        owner.AsOscilloscope().Single(); owner.RetireOwnedState(true);
        Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
        Assert.Equal(BackendOwnership.None, client.Snapshot.Backend);
        Assert.Throws<WorkflowException>(() => owner.Invoke(new OscilloscopeSingleRequest()));
        client.AsSwitch().OpenAll();
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task RejectedProviderJoinDoesNotFenceOrRevokeOwningClient(int mode)
    {
        var backend = new Backend();
        if (mode == 0)
        {
            using var client = Open(backend);
            backend.Hook = _ => {
                Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => client.JoinClose()).Kind);
                Assert.Equal(ClientHealth.Active, client.Snapshot.Health);
                Assert.False(client.CloseReceipt.Requested);
            };
            client.AsSwitch().OpenAll(); backend.Hook = null; client.AsSwitch().OpenAll();
        }
        else
        {
            await using var client = await OpenAsync(backend, mode == 2);
            backend.Hook = _ => {
                Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => client.JoinCloseAsync().GetAwaiter().GetResult()).Kind);
                Assert.Equal(ClientHealth.Active, client.Snapshot.Health);
                Assert.False(client.CloseReceipt.Requested);
            };
            await client.AsSwitch().OpenAllAsync(); backend.Hook = null; await client.AsSwitch().OpenAllAsync();
        }
        Assert.Equal(2, backend.Calls.Count); Assert.Equal(1, backend.Closes);
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task CallerStopDuringHealthyFreshEndSuppressesCompleteWithoutLosingEndEvidence(int mode)
    {
        var backend = new Backend(); using var stop = new CancellationTokenSource();
        backend.Hook = request => { if (request is DmmEndVoltageDcPollingRequest) stop.Cancel(); };
        var plan = new DcPollingPlan(1, TimeSpan.Zero, true, true, Options());
        WorkflowReport<ObservationSeries> report;
        if (mode == 0) { using var client = Open(backend); report = client.PollVoltageDc(plan, stop.Token); }
        else { await using var client = await OpenAsync(backend, mode == 2); report = await client.PollVoltageDcAsync(plan, stop.Token); }
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination);
        Assert.Null(report.CompletedValue); Assert.Single(report.PartialPrefix!.Observations);
        Assert.True(report.Cleanup[0].Succeeded); Assert.NotNull(report.Cleanup[0].Dispatch);
        Assert.Equal(DispatchDisposition.Completed, report.Cleanup[0].Dispatch!.Disposition);
        Assert.Equal(BackendOwnership.None, report.FinalState.Backend); Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task WholeDeadlineDuringHealthyEndIsSeparateFromCleanupBound(bool worker)
    {
        var backend = new Backend(); var clock = new Clock();
        var options = new WorkflowOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), clock);
        backend.Hook = request => { if (request is DmmEndVoltageDcPollingRequest) clock.Current += TimeSpan.FromSeconds(2); };
        await using var client = await OpenAsync(backend, worker);
        var report = await client.PollVoltageDcAsync(new(1, TimeSpan.Zero, true, true, options));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination);
        Assert.True(report.Cleanup[0].Succeeded); Assert.Null(report.CompletedValue);
        Assert.Equal(BackendOwnership.None, report.FinalState.Backend); Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task CloseDuringLastPollCannotTurnSkippedEndIntoComplete(bool worker)
    {
        var backend = new Backend(); var client = await OpenAsync(backend, worker);
        backend.Hook = request => { if (request is DmmPollVoltageDcRequest) client.RequestClose(); };
        var report = await client.PollVoltageDcAsync(new(1, TimeSpan.Zero, true, true, Options()));
        Assert.NotEqual(WorkflowTermination.Complete, report.Termination); Assert.Null(report.CompletedValue);
        Assert.DoesNotContain(CatalogOperation.DmmEndVoltageDcPolling, backend.Calls);
        Assert.False(report.Cleanup[0].Attempted); Assert.Null(report.Cleanup[0].Dispatch);
        await client.JoinCloseAsync(); Assert.True(client.CloseReceipt.Resource.ResourceReleased);
    }
    [Fact]
    public void ManualCompleteCannotAcceptScopeDataThatMissedItsDeadline()
    {
        var backend = new Backend(); var clock = new Clock(); using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopeWaitSingle, CatalogOperation.OscilloscopeCaptureWaveform], Options(clock));
        owner.AsOscilloscope().Single(); owner.AsOscilloscope().WaitSingle();
        backend.Hook = request => { if (request is OscilloscopeCaptureWaveformRequest) clock.Current += TimeSpan.FromSeconds(40); };
        Assert.Equal(WorkflowErrorCode.Deadline, Assert.Throws<WorkflowException>(() => owner.AsOscilloscope().CaptureWaveform(1)).Code);
        Assert.Equal(WorkflowErrorCode.Incomplete, Assert.Throws<WorkflowException>(owner.Complete).Code);
        owner.Dispose(); Assert.Equal(ClientHealth.Quarantined, client.Snapshot.Health);
    }
    [Fact]
    public void CancellationFromLastClockCheckCannotPublishCompleteScalarSeries()
    {
        var backend = new Backend(); var clock = new Clock(); using var stop = new CancellationTokenSource(); using var client = Open(backend);
        clock.OnRead = () => { if (backend.Calls.Count > 0) stop.Cancel(); };
        var report = client.Sample(new(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 1, TimeSpan.Zero, Options(clock)), stop.Token);
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination); Assert.Null(report.CompletedValue); Assert.Empty(report.PartialPrefix!.Observations);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
    }
    [Fact]
    public void InvalidZeroSpanStaticPlanCannotTransmitPartialSetup()
    {
        var backend = new Backend(); using var client = Open(backend);
        foreach (var carrier in new[] { 0d, 0.5, double.NaN })
            Assert.Throws<WorkflowException>(() => new ZeroSpanPlan(carrier, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 50));
        Assert.Throws<WorkflowException>(() => new ZeroSpanPlan(1000, 60, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 60));
        Assert.Throws<WorkflowException>(() => new ZeroSpanPlan(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 75));
        Assert.Empty(backend.Calls);
    }
    [Fact]
    public void MismatchedZeroSpanRetainsRequestedAndReportedEvidenceAsPartialOnly()
    {
        var backend = new Backend(); using var client = Open(backend);
        backend.Result = request => request is SpectrumAnalyzerFetchCompletedTimeTraceRequest
            ? new CatalogReply.TimeTrace(new([0, 1], [-20, -30], 1001, SpectrumTimeBasis.NominalSweepPositions, 100, null, null, -20, 10,
                SpectrumAmplitudeUnit.Dbm, BinDurationS: 1, InputImpedanceOhms: 50, DbmCalibrationImpedanceOhms: 50)) : null;
        var plan = new ZeroSpanPlan(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 50);
        var report = client.CaptureZeroSpan(plan);
        Assert.Equal(WorkflowTermination.Failed, report.Termination); Assert.Null(report.CompletedValue);
        Assert.Null(report.PartialPrefix); Assert.Same(plan, report.RejectedData!.Requested); Assert.Equal(1001, report.RejectedData.BackendReported.CarrierHz);
        Assert.Equal(BackendOwnership.SweepConsumed, report.FinalState.Backend); Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
    }
    [Fact]
    public void SuccessfulZeroSpanRetainsConsumedEvidenceAfterReleasingOwner()
    {
        var backend = new Backend(); using var client = Open(backend);
        var report = client.CaptureZeroSpan(new(1000, 75, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(10), true, Options(), 75));
        Assert.NotNull(report.RequireComplete()); Assert.Equal(BackendOwnership.SweepConsumed, report.FinalState.Backend);
        Assert.Equal(ClientHealth.Idle, report.FinalState.Health);
        client.AsSwitch().OpenAll();
        Assert.Equal(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace, report.FinalState.LastDispatch!.Operation);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ProtocolFailureAndActualResourceReleaseHaveSeparateCloseReceipts(bool worker)
    {
        var backend = new Backend(); var client = await OpenAsync(backend, worker);
        backend.Hook = request => { if (request is ShutdownRequest) throw new DriverException(DriverErrorKind.Device, "shutdown was refused"); };
        await Assert.ThrowsAsync<DriverException>(() => client.JoinCloseAsync(true));
        Assert.True(client.CloseReceipt.CloseCompleted); Assert.True(client.CloseReceipt.Resource.ResourceTerminal);
        Assert.True(client.CloseReceipt.Resource.ResourceReleased); Assert.NotNull(client.CloseReceipt.CloseFailure);
        Assert.Equal(ClientHealth.Closed, client.Snapshot.Health); Assert.Equal(BackendOwnership.Closed, client.Snapshot.Backend);
        Assert.Equal(1, backend.Closes);
    }
    [Fact]
    public void FailedResourceReleaseIsTerminalWithReleaseUnknownAndCannotReopen()
    {
        var backend = new Backend { FailClose = true }; var client = Open(backend);
        Assert.Throws<DriverException>(() => client.JoinClose());
        Assert.True(client.CloseReceipt.CloseCompleted); Assert.True(client.CloseReceipt.Resource.ResourceTerminal);
        Assert.False(client.CloseReceipt.Resource.ResourceReleased); Assert.IsType<IOException>(client.CloseReceipt.Resource.ReleaseFailure);
        Assert.Equal(ClientHealth.Closed, client.Snapshot.Health); Assert.Equal(BackendOwnership.Unknown, client.Snapshot.Backend);
        Assert.Throws<WorkflowException>(() => client.AsSwitch().OpenAll()); Assert.Equal(1, backend.Closes);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task CancelingCloseWaitLeavesActualDrainJoinable(bool worker)
    {
        var backend = new Backend(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        backend.CloseHook = () => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); };
        var client = await OpenAsync(backend, worker); using var stop = new CancellationTokenSource();
        var join = client.JoinCloseAsync(cancellationToken: stop.Token);
        try {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => join);
            Assert.True(client.CloseReceipt.Requested); Assert.False(client.CloseReceipt.Resource.ResourceTerminal);
        }
        finally { release.Set(); }
        await client.JoinCloseAsync(); Assert.True(client.CloseReceipt.Resource.ResourceReleased); Assert.True(client.CloseReceipt.CloseCompleted);
        Assert.Equal(1, backend.Closes);
    }
    [Fact]
    public void FirstResourceOnlyFenceCannotBeStrengthenedIntoProtocolShutdown()
    {
        var backend = new Backend(); var client = Open(backend);
        client.RequestClose(false); client.RequestClose(true);
        Assert.Throws<DriverException>(() => client.JoinClose(true));
        Assert.False(client.CloseReceipt.RequireShutdown); Assert.True(client.CloseReceipt.Resource.ResourceReleased);
        Assert.DoesNotContain(CatalogOperation.Shutdown, backend.Calls); Assert.Equal(1, backend.Closes);
    }
    [Fact]
    public void CleanupClaimsAllParticipantsBeforeAnyActionAndRejectsStaleOwner()
    {
        var sourceBackend = new Backend(); var switchBackend = new Backend(); using var source = Open(sourceBackend); using var routes = Open(switchBackend);
        using var stale = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable], Options()); stale.Complete();
        using var replacement = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable], Options());
        using var contacts = routes.Reserve([CatalogOperation.SwitchOpenChannels], Options());
        var plan = new CleanupPlan([new("sourceOff", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("open", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1])), true, ["sourceOff"])]);
        Assert.Throws<WorkflowException>(() => CleanupRunner.Run(plan, [CleanupParticipant.From(stale), CleanupParticipant.From(contacts)], Options()));
        Assert.Empty(sourceBackend.Calls); Assert.Empty(switchBackend.Calls);
        Assert.Equal(ClientHealth.Reserved, source.Snapshot.Health);
        replacement.Complete(); contacts.Complete();
    }
    [Fact]
    public void CleanupSubOwnerBlocksSameReservationReenableBetweenReadbackAndContactAction()
    {
        var sourceBackend = new Backend(); var switchBackend = new Backend(); var clock = new Clock(); bool outputOn = true; int blocked = 0;
        using var source = Open(sourceBackend); using var routes = Open(switchBackend);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], Options());
        using var routeOwner = routes.Reserve([CatalogOperation.SwitchOpenChannels], Options());
        sourceBackend.Hook = request => { if (request is DcPowerSupplyOutputEnableRequest output) outputOn = output.Enabled; };
        sourceBackend.Result = request => request is DcPowerSupplyOutputStateQueryRequest ? new CatalogReply.State(outputOn) : null;
        clock.OnRead = () => { if (sourceBackend.Calls.Contains(CatalogOperation.DcPowerSupplyOutputStateQuery)) {
            Assert.Equal(WorkflowErrorCode.Busy, Assert.Throws<WorkflowException>(() => sourceOwner.AsDcPowerSupply().OutputEnable(1, true)).Code); blocked++;
        } };
        switchBackend.Hook = request => { if (request is SwitchOpenChannelsRequest) Assert.False(outputOn); };
        var plan = new CleanupPlan([new("off", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("offReadback", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"]),
            new("open", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1])), true, ["offReadback"])]);
        var result = CleanupRunner.Run(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(routeOwner)], Options(clock));
        Assert.All(result, outcome => Assert.True(outcome.Succeeded)); Assert.True(blocked > 0); Assert.False(outputOn);
        Assert.Equal(1, sourceBackend.Calls.Count(o => o == CatalogOperation.DcPowerSupplyOutputEnable));
        sourceOwner.Complete(); routeOwner.Complete();
    }
    [Fact]
    public void SyncAmbientCancellationAppliesToGeneratedViewsAndCleanReservation()
    {
        var backend = new Backend(); using var client = Open(backend); using var stop = new CancellationTokenSource();
        using var owner = client.Reserve([CatalogOperation.SwitchOpenAll], Options(), stop.Token);
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => owner.AsSwitch().OpenAll()); owner.Dispose();
        using (InvocationCancellation.Enter(stop.Token)) Assert.ThrowsAny<OperationCanceledException>(() => client.AsSwitch().OpenAll());
        Assert.Empty(backend.Calls); Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
    }

    [Fact]
    public void ReadinessRecomputesBoundAtAdmissionAndRefusesSubMillisecondRemainder()
    {
        var backend = new Backend(); var clock = new Clock(); int readsAfterSingle = 0; using var client = Open(backend);
        clock.OnRead = () => {
            if (backend.Calls.LastOrDefault() == CatalogOperation.SpectrumAnalyzerSingleSweep && ++readsAfterSingle >= 3)
                clock.Current = TimeSpan.FromTicks(95000); //0.5ms remains in the10ms workflow
        };
        var options = new WorkflowOptions(TimeSpan.FromMilliseconds(10), clock: clock);
        var report = client.CaptureZeroSpan(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(1), true, options, 50));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination);
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerReadSweepComplete, backend.Calls);
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace, backend.Calls);
        Assert.Equal(BackendOwnership.SweepPending, report.FinalState.Backend);
        Assert.Equal(DispatchDisposition.NeverDispatched, report.FinalState.LastDispatch!.Disposition);
    }
    [Fact]
    public void LateKnownEndKeepsRetirementEvidenceAndConservativeDeadlineFence()
    {
        var backend = new Backend(); var clock = new Clock(); using var client = Open(backend);
        backend.Hook = request => { if (request is DmmEndVoltageDcPollingRequest) clock.Current += TimeSpan.FromSeconds(6); };
        var report = client.PollVoltageDc(new(1, TimeSpan.Zero, true, true, Options(clock)));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination); Assert.Null(report.CompletedValue);
        Assert.Equal(BackendOwnership.None, report.FinalState.Backend); Assert.Equal(ClientHealth.Quarantined, report.FinalState.Health);
        Assert.Equal(DispatchDisposition.Completed, report.Cleanup[0].Dispatch!.Disposition); Assert.False(report.Cleanup[0].Succeeded);
        Assert.Equal(1, backend.Calls.Count(operation => operation == CatalogOperation.DmmEndVoltageDcPolling));
    }
    [Fact]
    public void LogicalDelayBlocksSameOwnerButAllowsIndependentClientProgressAndActualClose()
    {
        var backend = new Backend(); var otherBackend = new Backend(); var clock = new Clock();
        using var client = Open(backend); using var other = Open(otherBackend);
        using var owner = client.Reserve([CatalogOperation.SwitchOpenAll], Options(clock));
        clock.OnDelay = () => {
            Assert.Equal(WorkflowErrorCode.Busy, Assert.Throws<WorkflowException>(() => owner.AsSwitch().OpenAll()).Code);
            Assert.Equal(WorkflowErrorCode.Busy, Assert.Throws<WorkflowException>(owner.Complete).Code);
            other.AsSwitch().OpenAll();
            client.JoinClose(); // no provider/runtime/board gate is held during delay
        };
        Assert.Equal(WorkflowErrorCode.Closing, Assert.Throws<WorkflowException>(() => owner.Delay(TimeSpan.FromMilliseconds(1))).Code);
        Assert.Empty(backend.Calls); Assert.Single(otherBackend.Calls);
        Assert.Equal(ClientHealth.Closed, client.Snapshot.Health); Assert.True(client.CloseReceipt.Resource.ResourceReleased);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task EveryLaterFacadeCloseJoinKeepsItsOwnDependencyEdge(bool worker)
    {
        var aBackend = new Backend(); var bBackend = new Backend();
        var a = await OpenAsync(aBackend, worker); var b = await OpenAsync(bBackend, worker);
        using var bEntered = new ManualResetEventSlim(); using var aJoined = new ManualResetEventSlim(); bool reverseRefused = false;
        bBackend.CloseHook = () => {
            bEntered.Set(); Assert.True(aJoined.Wait(TimeSpan.FromSeconds(5)));
            using var bounded = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            try { a.JoinCloseAsync(cancellationToken: bounded.Token).GetAwaiter().GetResult(); }
            catch (DriverException error) when (error.Kind == DriverErrorKind.DriverContractViolation) { reverseRefused = true; }
            catch (OperationCanceledException) { /* bounded failure oracle; never strand actors */ }
        };
        var original = b.JoinCloseAsync(); Assert.True(bEntered.Wait(TimeSpan.FromSeconds(5)));
        aBackend.Hook = _ => { var later = b.JoinCloseAsync(); aJoined.Set(); later.GetAwaiter().GetResult(); };
        await a.AsSwitch().OpenAllAsync(); await original;
        Assert.True(reverseRefused); Assert.False(a.CloseReceipt.Requested);
        aBackend.Hook = null; await a.JoinCloseAsync();
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task RequestOnlyCloseObservesActualTerminalWithoutAnExternalJoin(bool worker)
    {
        var backend = new Backend(); var client = await OpenAsync(backend, worker); client.RequestClose();
        for (var attempt = 0; attempt < 500 && !client.CloseReceipt.CloseCompleted; attempt++) await Task.Delay(10);
        var receipt = client.CloseReceipt;
        Assert.True(receipt.Requested); Assert.True(receipt.CloseCompleted); Assert.True(receipt.Resource.ResourceReleased);
        Assert.Equal(ClientHealth.Closed, client.Snapshot.Health); Assert.Equal(1, backend.Closes);
        await client.JoinCloseAsync();
    }
    [Fact]
    public void DisposingCleanLogicalDelayNeverRequiresDeviceClearOrPoisonsNextOwner()
    {
        var backend = new Backend(); var clock = new Clock(); using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.SwitchOpenAll], Options(clock));
        clock.OnDelay = owner.Dispose;
        Assert.Throws<WorkflowException>(() => owner.Delay(TimeSpan.FromMilliseconds(1)));
        Assert.Empty(backend.Calls); Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
        Assert.Equal(BackendOwnership.None, client.Snapshot.Backend);
        client.AsSwitch().OpenAll(); Assert.DoesNotContain(CatalogOperation.DeviceClear, backend.Calls);
    }
    [Fact]
    public void ReservationClaimSpansPostProviderClockAndResultAcceptance()
    {
        var backend = new Backend(); var clock = new Clock(); bool attempted = false; using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.SwitchOpenAll, CatalogOperation.ClearStatus], Options(clock));
        clock.OnRead = () => { if (backend.Calls.Count == 1 && !attempted) {
            attempted = true;
            Assert.Equal(WorkflowErrorCode.Busy, Assert.Throws<WorkflowException>(() => owner.Invoke(new ClearStatusRequest())).Code);
        } };
        owner.AsSwitch().OpenAll(); Assert.True(attempted);
        Assert.Equal([CatalogOperation.SwitchOpenAll], backend.Calls);
        Assert.Equal(CatalogOperation.SwitchOpenAll, owner.Snapshot.LastDispatch!.Operation); owner.Complete();
    }
    [Fact]
    public void UncertainCurrentCleanupParticipantDoesNotSuppressIndependentHealthyDisable()
    {
        var sourceBackend = new Backend(); var routeBackend = new Backend(); using var source = Open(sourceBackend); using var routes = Open(routeBackend);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable], Options());
        using var routeOwner = routes.Reserve([CatalogOperation.SwitchCloseChannels, CatalogOperation.SwitchOpenChannels], Options());
        routeBackend.Hook = _ => throw new DriverException(DriverErrorKind.Transport, "forward route outcome unknown");
        Assert.Throws<DriverException>(() => routeOwner.AsSwitch().CloseChannels(new([1]))); routeBackend.Hook = null;
        var plan = new CleanupPlan([new("off", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("open", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1])), true, ["off"])]);
        var outcomes = CleanupRunner.Run(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(routeOwner)], Options());
        Assert.True(outcomes[0].Succeeded); Assert.Equal([CatalogOperation.DcPowerSupplyOutputEnable], sourceBackend.Calls);
        Assert.False(outcomes[1].Attempted); Assert.Equal(CleanupDisposition.Unknown, outcomes[1].Disposition);
        Assert.DoesNotContain(CatalogOperation.SwitchOpenChannels, routeBackend.Calls); Assert.NotNull(outcomes[1].TargetBinding);
        sourceOwner.Complete();
    }
    [Fact]
    public void RevokedPrerequisiteIsCheckedAtomicallyWithDependentRuntimeAdmission()
    {
        var sourceBackend = new Backend { FailClose = true }; var routeBackend = new Backend(); var clock = new Clock();
        var source = Open(sourceBackend); using var routes = Open(routeBackend);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], Options());
        using var routeOwner = routes.Reserve([CatalogOperation.SwitchOpenChannels], Options()); int afterReadback = 0;
        clock.OnRead = () => { if (sourceBackend.Calls.Contains(CatalogOperation.DcPowerSupplyOutputStateQuery) && ++afterReadback == 2)
            Assert.Throws<DriverException>(() => source.JoinClose()); };
        var plan = new CleanupPlan([new("off", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("offReadback", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"]),
            new("open", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1])), true, ["offReadback"])]);
        var outcomes = CleanupRunner.Run(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(routeOwner)], Options(clock));
        Assert.True(outcomes[1].Succeeded); Assert.False(outcomes[2].Succeeded); Assert.Empty(routeBackend.Calls);
        Assert.Equal(CleanupDisposition.SkippedUnsafe, outcomes[2].Disposition);
        Assert.Equal(DispatchDisposition.NeverDispatched, outcomes[2].Dispatch!.Disposition);
        Assert.False(outcomes[2].Dispatch!.RuntimeAdmissionAttempted); Assert.False(source.CloseReceipt.Resource.ResourceReleased);
        routeOwner.Complete();
    }
    [Fact]
    public void LateFinalZeroSpanStopSuppressesTheFullValidTraceRatherThanCallingItPartial()
    {
        var backend = new Backend(); var clock = new Clock(); using var client = Open(backend); using var stop = new CancellationTokenSource(); int fetchChecks = 0;
        clock.OnRead = () => { if (backend.Calls.LastOrDefault() == CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace && ++fetchChecks == 3) stop.Cancel(); };
        var report = client.CaptureZeroSpan(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(1), true, Options(clock), 50), stop.Token);
        Assert.Equal(WorkflowTermination.Cancelled, report.Termination); Assert.Null(report.CompletedValue); Assert.Null(report.PartialPrefix); Assert.Null(report.RejectedData);
        Assert.Equal(BackendOwnership.SweepConsumed, report.FinalState.Backend);
        Assert.Equal(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace, report.Dispatches[^1].Operation);
    }
    [Fact]
    public async Task WorkerDeadlineCountsQueueTimeAndHasActualUntouchedAdmissionEvidence()
    {
        var backend = new Backend(); using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        backend.Hook = request => { if (request is SwitchOpenAllRequest) { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); } };
        await using var worker = await new DriverRegistry([new Factory(backend)]).OpenWorkerAsync(Candidate, Selection);
        var first = worker.StartInvoke(new SwitchOpenAllRequest()); Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var clock = new Clock(); var queued = worker.StartInvoke(new SpectrumAnalyzerReadSweepCompleteRequest(null),
            deadline: new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.Zero));
        clock.Current = TimeSpan.FromMilliseconds(20); release.Set();
        Assert.Null((await first.Terminal.WaitAsync(TimeSpan.FromSeconds(5))).Error);
        var receipt = await queued.Terminal.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(receipt.RuntimeAdmissionAttempted); Assert.False(receipt.BackendStarted); Assert.True(receipt.DeadlineBeforeDispatch);
        Assert.False(receipt.DriverReportedCancelledBeforeDispatch); Assert.False(receipt.ValueValidated); Assert.True(receipt.ProviderTerminal);
        Assert.False(receipt.RecoveryRequired); Assert.Null(receipt.ActualRequest);
        Assert.Equal(DriverErrorKind.Timeout, Assert.IsType<DriverException>(receipt.Error).Kind);
        Assert.Equal([CatalogOperation.SwitchOpenAll], backend.Calls);
    }
    [Fact]
    public async Task WorkerReadinessPublishesItsReducedActualRequestAndNeverExtendsTheRequestedTimeout()
    {
        var backend = new Backend(); var clock = new Clock { Current = TimeSpan.FromMilliseconds(7) };
        await using var worker = await new DriverRegistry([new Factory(backend)]).OpenWorkerAsync(Candidate, Selection);
        var receipt = await worker.InvokeAndDrainAsync(new SpectrumAnalyzerReadSweepCompleteRequest(0.01),
            deadline: new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromMilliseconds(10), TimeSpan.Zero));
        Assert.Null(receipt.Error); Assert.True(receipt.BackendStarted);
        Assert.Equal(0.003, Assert.IsType<SpectrumAnalyzerReadSweepCompleteRequest>(receipt.ActualRequest).TimeoutSeconds);
        Assert.False(receipt.DeadlineBeforeDispatch);
    }
    [Fact]
    public async Task OwningSweepDoesNotQueryWhenItsBudgetExpiresOnTheActorBeforeBackendAdmission()
    {
        var backend = new Backend(); var clock = new Clock(); int actor = 0;
        backend.Hook = _ => Volatile.Write(ref actor, Environment.CurrentManagedThreadId);
        clock.OnRead = () => {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref actor) && backend.Calls.LastOrDefault() == CatalogOperation.SpectrumAnalyzerSingleSweep)
                clock.Current = TimeSpan.FromSeconds(31);
        };
        await using var client = await OpenAsync(backend, true);
        var report = await client.CaptureZeroSpanAsync(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(1), true, Options(clock), 50));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination); Assert.Equal(BackendOwnership.SweepPending, report.FinalState.Backend);
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerReadSweepComplete, backend.Calls);
        var receipt = report.Dispatches[^1]; Assert.True(receipt.DeadlineBeforeDispatch); Assert.False(receipt.BackendStarted);
        Assert.Equal(DispatchDisposition.NeverDispatched, receipt.Disposition); Assert.False(receipt.RuntimeRecoveryRequired);
    }
    [Fact]
    public void ReadinessHasAnIndependentFiniteCountLimitEvenForAStalledHostClock()
    {
        var backend = new Backend { NotReadyCount = 100 }; var clock = new Clock(); using var client = Open(backend);
        // Delays advance in this fixture; a query count is still independently observable and bounded.
        var report = client.CaptureZeroSpan(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(1), true, Options(clock), 50, maxReadinessQueries: 3));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination); Assert.Equal(3, backend.Calls.Count(op => op == CatalogOperation.SpectrumAnalyzerReadSweepComplete));
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace, backend.Calls); Assert.Null(report.PartialPrefix);
    }

    [Fact]
    public async Task WorkerCleanupRechecksAllLiveAuthoritiesAfterItsFinalActorClock()
    {
        var sourceBackend = new Backend { FailClose = true }; var routeBackend = new Backend();
        var source = await OpenAsync(sourceBackend, true); await using var routes = await OpenAsync(routeBackend, true);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], Options());
        using var routeOwner = routes.Reserve([CatalogOperation.SwitchOpenChannels], Options());
        int actor = 0; routeBackend.Hook = _ => Volatile.Write(ref actor, Environment.CurrentManagedThreadId);
        await routeOwner.InvokeAsync(new SwitchOpenChannelsRequest(new([1001]))); routeBackend.Calls.Clear();
        using var paused = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim(); var clock = new Clock();
        clock.OnRead = () => { if (Environment.CurrentManagedThreadId == Volatile.Read(ref actor)) { paused.Set(); Assert.True(resume.Wait(TimeSpan.FromSeconds(5))); } };
        var plan = new CleanupPlan([new("off", source.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("confirmed", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"]),
            new("route", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1001])), true, ["confirmed"])]);
        var run = CleanupRunner.RunAsync(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(routeOwner)], Options(clock));
        try { Assert.True(paused.Wait(TimeSpan.FromSeconds(5))); await Assert.ThrowsAsync<DriverException>(() => source.JoinCloseAsync()); Assert.Equal(BackendOwnership.Unknown, source.Snapshot.Backend); }
        finally { resume.Set(); }
        var outcomes = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(routeBackend.Calls); Assert.False(outcomes[2].Dispatch!.BackendStarted);
        Assert.Equal(DispatchDisposition.NeverDispatched, outcomes[2].Dispatch!.Disposition);
        Assert.Equal(CleanupDisposition.SkippedUnsafe, outcomes[2].Disposition);
        routeOwner.Complete();
    }
    [Fact]
    public void ContradictoryReadbackRevokesOlderFavorableCleanupProofs()
    {
        var backend = new Backend(); var contacts = new Backend(); using var source = Open(backend); using var routes = Open(contacts);
        using var sourceOwner = source.Reserve([CatalogOperation.DcPowerSupplyOutputStateQuery], Options());
        using var routeOwner = routes.Reserve([CatalogOperation.SwitchOpenChannels], Options());
        int reads = 0; backend.Result = request => request is DcPowerSupplyOutputStateQueryRequest ? new CatalogReply.State(++reads > 1) : null;
        var plan = new CleanupPlan([new("old-off", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true),
            new("new-on", source.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true),
            new("route", routes.Binding.ClientId, new CleanupAction.OpenChannels(new([1001])), true, ["old-off"])]);
        var result = CleanupRunner.Run(plan, [CleanupParticipant.From(sourceOwner), CleanupParticipant.From(routeOwner)], Options());
        Assert.True(result[0].Succeeded); Assert.False(result[1].Succeeded); Assert.Equal(CleanupDisposition.SkippedUnsafe, result[2].Disposition);
        Assert.Empty(contacts.Calls); sourceOwner.Complete(); routeOwner.Complete();
    }
    [Theory]
    [InlineData(0.0005, null)] [InlineData(0.0015, 0.001)]
    public async Task WorkerReadinessRefusesSubMillisecondAndFloorsRequestedTimeout(double requested, double? actual)
    {
        var backend = new Backend(); var clock = new Clock();
        await using var worker = await new DriverRegistry([new Factory(backend)]).OpenWorkerAsync(Candidate, Selection);
        var receipt = await worker.InvokeAndDrainAsync(new SpectrumAnalyzerReadSweepCompleteRequest(requested),
            deadline: new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.Zero));
        if (actual is null) { Assert.False(receipt.BackendStarted); Assert.True(receipt.DeadlineBeforeDispatch); Assert.Empty(backend.Calls); }
        else { Assert.Null(receipt.Error); Assert.Equal(actual, Assert.IsType<SpectrumAnalyzerReadSweepCompleteRequest>(receipt.ActualRequest).TimeoutSeconds); }
    }
    [Fact]
    public void ExhaustedReadinessCountDoesNotPerformAnUnusedDelay()
    {
        var backend = new Backend { NotReadyCount = 10 }; var clock = new Clock(); int delays = 0; clock.OnDelay = () => delays++;
        using var client = Open(backend);
        var report = client.CaptureZeroSpan(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromSeconds(4), true, Options(clock), 50, maxReadinessQueries: 1));
        Assert.Equal(WorkflowTermination.Deadline, report.Termination); Assert.Equal(0, delays); Assert.Equal(TimeSpan.Zero, clock.Current);
        Assert.Equal([CatalogOperation.SpectrumAnalyzerReadSweepComplete], backend.Calls.Where(o => o == CatalogOperation.SpectrumAnalyzerReadSweepComplete));
    }
    [Fact]
    public void ManualJournalBoundsAggregateStructuredRequestPayloadAndStillAllowsRetirement()
    {
        var backend = new Backend(); using var client = Open(backend); using var owner = client.Reserve([CatalogOperation.SwitchOpenChannels], Options());
        var request = new SwitchOpenChannelsRequest(ChannelSelection.Range(1, 1024)); int accepted = 0; WorkflowException? refusal = null;
        for (; accepted < 10000; accepted++) { try { owner.Invoke(request); } catch (WorkflowException error) { refusal = error; break; } }
        Assert.NotNull(refusal); Assert.Equal(WorkflowErrorCode.InvalidPlan, refusal.Code); Assert.InRange(accepted, 1, 9999); Assert.Equal(accepted, backend.Calls.Count);
        owner.RetireOwnedState(true); Assert.Equal(CatalogOperation.DeviceClear, backend.Calls[^1]); Assert.Equal(ClientHealth.Idle, client.Snapshot.Health);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task CancelledFirstObserverWaitDoesNotRemainInTheIndependentCloseGraph(bool worker)
    {
        var backendA = new Backend(); var backendB = new Backend(); var a = await OpenAsync(backendA, worker); var b = await OpenAsync(backendB, worker);
        using var closingB = new ManualResetEventSlim(); using var detached = new ManualResetEventSlim(); using var reverse = new ManualResetEventSlim(); using var attempted = new ManualResetEventSlim(); using var finishA = new ManualResetEventSlim(); using var stop = new CancellationTokenSource();
        Exception? reverseError = null; Task? closeA = null;
        backendB.CloseHook = () => { closingB.Set(); Assert.True(reverse.Wait(TimeSpan.FromSeconds(5))); try { closeA = a.JoinCloseAsync(); } catch (Exception failure) { reverseError = failure; } finally { attempted.Set(); } };
        // Deterministically delay only the request-only observer. Actual SDK close
        // starts in this host context; A then wins creation of the shared observer.
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var core = typeof(AsyncDeviceClient).GetField("_core", flags)!.GetValue(b)!;
        core.GetType().GetField("_observationScheduled", flags)!.SetValue(core, 1);
        b.RequestClose(); Assert.True(closingB.Wait(TimeSpan.FromSeconds(5)));
        backendA.Hook = _ => { try { b.JoinCloseAsync(cancellationToken: stop.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { detached.Set(); } Assert.True(finishA.Wait(TimeSpan.FromSeconds(5))); };
        var workA = Task.Run(() => a.InvokeAsync(new SwitchOpenAllRequest()));
        try { stop.Cancel(); Assert.True(detached.Wait(TimeSpan.FromSeconds(5))); reverse.Set(); Assert.True(attempted.Wait(TimeSpan.FromSeconds(5))); Assert.Null(reverseError); Assert.True(a.CloseReceipt.Requested); }
        finally { reverse.Set(); finishA.Set(); }
        await workA.WaitAsync(TimeSpan.FromSeconds(5)); await b.JoinCloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(closeA); await closeA.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(a.CloseReceipt.Resource.ResourceReleased);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task ManualReservationReadinessAlwaysUsesItsRemainingWholeMillisecondBudget(int mode)
    {
        var backend = new Backend(); var clock = new Clock(); double? actual = null;
        backend.Hook = request => { if (request is SpectrumAnalyzerReadSweepCompleteRequest ready) actual = ready.TimeoutSeconds; };
        var options = new WorkflowOptions(TimeSpan.FromMilliseconds(2), clock: clock);
        CatalogOperation[] operations = [CatalogOperation.SpectrumAnalyzerSingleSweep, CatalogOperation.SpectrumAnalyzerReadSweepComplete];
        if (mode == 0) {
            using var client = Open(backend); using var owner = client.Reserve(operations, options);
            owner.Invoke(new SpectrumAnalyzerSingleSweepRequest()); owner.Invoke(new SpectrumAnalyzerReadSweepCompleteRequest(600));
            Assert.Equal(0.002, actual); owner.RetireOwnedState(true);
        } else {
            await using var client = await OpenAsync(backend, mode == 2); using var owner = client.Reserve(operations, options);
            await owner.InvokeAsync(new SpectrumAnalyzerSingleSweepRequest()); await owner.InvokeAsync(new SpectrumAnalyzerReadSweepCompleteRequest(600));
            Assert.Equal(0.002, actual); await owner.RetireOwnedStateAsync(true);
        }
    }
    [Fact]
    public async Task WholeMillisecondBudgetIsEncodedOnceAtWorkerAdmission()
    {
        var backend = new Backend(); var clock = new Clock(); double? actual = null;
        backend.Hook = request => { if (request is SpectrumAnalyzerReadSweepCompleteRequest ready) actual = ready.TimeoutSeconds; };
        await using var client = await OpenAsync(backend, true);
        var report = await client.CaptureZeroSpanAsync(new(1000, 50, SpectrumAmplitudeUnit.Dbm, -20, 1, TimeSpan.FromMilliseconds(1), true,
            new WorkflowOptions(TimeSpan.FromMilliseconds(1001), clock: clock), 50));
        Assert.Equal(WorkflowTermination.Complete, report.Termination); Assert.Equal(1.001, actual);
    }
    [Fact]
    public void EmptyDeclaredFactMapsMeanKnownAbsenceWhileSparseOmissionsRemainUnknown()
    {
        var backend = new Backend(); var factory = new Factory(backend); var registry = new DriverRegistry([factory]);
        var requirements = new WorkflowRequirements(ExecutionMode.Sync, [CatalogOperation.SwitchOpenAll], authorities: [HostAuthority.ExclusiveEndpoint], messageFeatures: [MessageFeature.RawBinary]);
        var report = requirements.Inspect(registry, Candidate, Selection, new EndpointFacts(operations: [], authorities: [], messageFeatures: []));
        Assert.All(report.Findings.Where(f => f.Requirement.StartsWith("Operation:") || f.Requirement.StartsWith("Authority:") || f.Requirement.StartsWith("MessageFeature:")), finding => Assert.Equal(RequirementAvailability.Unavailable, finding.Availability));
        Assert.True(report.HasKnownFailure); Assert.Equal(0, factory.Opens);
        var sparse = requirements.Inspect(registry, Candidate, Selection, new EndpointFacts(operations: new Dictionary<CatalogOperation, bool> { [CatalogOperation.ClearStatus] = true }));
        Assert.Equal(RequirementAvailability.Unknown, sparse.Findings.Single(f => f.Requirement == "Operation:SwitchOpenAll").Availability);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ProviderInitiatedCloseKeepsOnlyLiveWaitDependenciesAfterCallerDetaches(bool worker)
    {
        var backendA = new Backend(); var backendB = new Backend(); var a = await OpenAsync(backendA, worker); var b = await OpenAsync(backendB, worker);
        using var entered = new ManualResetEventSlim(); using var detached = new ManualResetEventSlim(); using var reverse = new ManualResetEventSlim(); using var attempted = new ManualResetEventSlim(); using var finishA = new ManualResetEventSlim(); using var stop = new CancellationTokenSource();
        Exception? reverseError = null; Task? closeA = null;
        backendB.CloseHook = () => { entered.Set(); Assert.True(reverse.Wait(TimeSpan.FromSeconds(5))); try { closeA = a.JoinCloseAsync(); } catch (Exception failure) { reverseError = failure; } finally { attempted.Set(); } };
        backendA.Hook = _ => { try { b.JoinCloseAsync(cancellationToken: stop.Token).GetAwaiter().GetResult(); } catch (OperationCanceledException) { detached.Set(); } Assert.True(finishA.Wait(TimeSpan.FromSeconds(5))); };
        var workA = Task.Run(() => a.InvokeAsync(new SwitchOpenAllRequest()));
        try { Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); stop.Cancel(); Assert.True(detached.Wait(TimeSpan.FromSeconds(5))); reverse.Set(); Assert.True(attempted.Wait(TimeSpan.FromSeconds(5))); Assert.Null(reverseError); Assert.True(a.CloseReceipt.Requested); }
        finally { reverse.Set(); finishA.Set(); }
        await workA.WaitAsync(TimeSpan.FromSeconds(5)); await b.JoinCloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(closeA); await closeA.WaitAsync(TimeSpan.FromSeconds(5)); Assert.True(a.CloseReceipt.Resource.ResourceReleased);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task TimeoutBearingWaitOpcSharesManualReadinessBudgetInEveryMode(int mode)
    {
        var backend = new Backend(); var clock = new Clock(); double actual = 0;
        backend.Hook = request => { if (request is SpectrumAnalyzerWaitOpcWithTimeoutRequest wait) actual = wait.Seconds; };
        var options = new WorkflowOptions(TimeSpan.FromMilliseconds(2), clock: clock);
        CatalogOperation[] operations = [CatalogOperation.SpectrumAnalyzerSingleSweep, CatalogOperation.SpectrumAnalyzerWaitOpcWithTimeout];
        if (mode == 0) { using var client = Open(backend); using var owner = client.Reserve(operations, options); owner.Invoke(new SpectrumAnalyzerSingleSweepRequest()); owner.Invoke(new SpectrumAnalyzerWaitOpcWithTimeoutRequest(600)); Assert.Equal(0.002, actual); owner.RetireOwnedState(true); }
        else { await using var client = await OpenAsync(backend, mode == 2); using var owner = client.Reserve(operations, options); await owner.InvokeAsync(new SpectrumAnalyzerSingleSweepRequest()); await owner.InvokeAsync(new SpectrumAnalyzerWaitOpcWithTimeoutRequest(600)); Assert.Equal(0.002, actual); await owner.RetireOwnedStateAsync(true); }
    }
    [Fact]
    public async Task CanonicalReadinessNeverExceedsExplicitCeilingAndCapsLargeFiniteInputsBeforeScaling()
    {
        Assert.Equal(1001, InvocationDeadline.WholeReadinessMilliseconds(1.001));
        Assert.Equal(2, InvocationDeadline.WholeReadinessMilliseconds(Math.BitDecrement(0.003)));
        Assert.Equal(600000, InvocationDeadline.WholeReadinessMilliseconds(double.MaxValue));
        var backend = new Backend(); var clock = new Clock(); await using var worker = await new DriverRegistry([new Factory(backend)]).OpenWorkerAsync(Candidate, Selection);
        foreach (var (requested, expected) in new[] { (1.001, 1.001), (Math.BitDecrement(0.003), 0.002), (double.MaxValue, 2.0) }) {
            var receipt = await worker.InvokeAndDrainAsync(new SpectrumAnalyzerReadSweepCompleteRequest(requested), deadline: new InvocationDeadline(clock, TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.Zero));
            Assert.Null(receipt.Error); Assert.Equal(expected, Assert.IsType<SpectrumAnalyzerReadSweepCompleteRequest>(receipt.ActualRequest).TimeoutSeconds); Assert.True(expected <= requested);
        }
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task CallerStopDuringEndCannotReclassifyAnEarlierIndependentProviderFailure(int mode)
    {
        var backend = new Backend(); using var stop = new CancellationTokenSource();
        backend.Hook = request => { if (request is DmmPollVoltageDcRequest) throw new DriverException(DriverErrorKind.CancelledBeforeDispatch, "independent provider admission refusal"); if (request is DmmEndVoltageDcPollingRequest) stop.Cancel(); };
        WorkflowReport<ObservationSeries> report;
        var plan = new DcPollingPlan(1, TimeSpan.Zero, true, true, Options());
        if (mode == 0) { using var client = Open(backend); report = client.PollVoltageDc(plan, stop.Token); }
        else { await using var client = await OpenAsync(backend, mode == 2); report = await client.PollVoltageDcAsync(plan, stop.Token); }
        Assert.True(stop.IsCancellationRequested); Assert.Equal(WorkflowTermination.Failed, report.Termination);
        Assert.False(report.CallerCancellationAtPrimaryFailure); Assert.Equal(DriverErrorKind.CancelledBeforeDispatch, Assert.IsType<DriverException>(report.PrimaryFailure).Kind);
        Assert.True(Assert.Single(report.Cleanup).Succeeded); Assert.Equal([CatalogOperation.DmmBeginVoltageDcPolling, CatalogOperation.DmmPollVoltageDc, CatalogOperation.DmmEndVoltageDcPolling], backend.Calls);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task NewRecipeLocalStopCannotInheritPriorInvocationEvidence(int mode)
    {
        var backend = new Backend(); using var stop = new CancellationTokenSource();
        SyncDeviceClient? sync = mode == 0 ? Open(backend) : null;
        AsyncDeviceClient? asyncClient = mode != 0 ? await OpenAsync(backend, mode == 2) : null;
        try
        {
            backend.Hook = _ => throw new DriverException(DriverErrorKind.CancelledBeforeDispatch, "independent prior refusal");
            if (sync is not null) Assert.Throws<DriverException>(() => sync.Invoke(new SwitchOpenAllRequest()));
            else await Assert.ThrowsAsync<DriverException>(() => asyncClient!.InvokeAsync(new SwitchOpenAllRequest()));
            backend.Hook = null;
            var clock = new Clock(); int reads = 0;
            clock.OnRead = () => { if (++reads == 3) stop.Cancel(); };
            var plan = new ScalarSeriesPlan(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 1, TimeSpan.Zero, Options(clock));
            var report = sync is not null ? sync.Sample(plan, stop.Token) : await asyncClient!.SampleAsync(plan, stop.Token);
            Assert.Equal(WorkflowTermination.Cancelled, report.Termination);
            Assert.True(report.CallerCancellationAtPrimaryFailure);
            Assert.Empty(report.Dispatches); Assert.Single(backend.Calls);
        }
        finally { sync?.Dispose(); if (asyncClient is not null) await asyncClient.DisposeAsync(); }
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task NewRecipeIndependentClockCancellationCannotInheritPriorCallerStop(int mode)
    {
        var backend = new Backend(); using var previousStop = new CancellationTokenSource();
        SyncDeviceClient? sync = mode == 0 ? Open(backend) : null;
        AsyncDeviceClient? asyncClient = mode != 0 ? await OpenAsync(backend, mode == 2) : null;
        try
        {
            backend.Hook = _ => { previousStop.Cancel(); throw new DriverException(DriverErrorKind.CancelledBeforeDispatch, "stopped prior call"); };
            if (sync is not null) Assert.Throws<DriverException>(() => sync.Invoke(new SwitchOpenAllRequest(), previousStop.Token));
            else await Assert.ThrowsAsync<DriverException>(() => asyncClient!.InvokeAsync(new SwitchOpenAllRequest(), previousStop.Token));
            backend.Hook = null; var clock = new Clock(); int reads = 0;
            clock.OnRead = () => { if (++reads == 3) throw new OperationCanceledException("independent clock refusal"); };
            var plan = new ScalarSeriesPlan(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 1, TimeSpan.Zero, Options(clock));
            var report = sync is not null ? sync.Sample(plan) : await asyncClient!.SampleAsync(plan);
            Assert.Equal(WorkflowTermination.Failed, report.Termination); Assert.False(report.CallerCancellationAtPrimaryFailure);
            Assert.Empty(report.Dispatches); Assert.Single(backend.Calls);
        }
        finally { sync?.Dispose(); if (asyncClient is not null) await asyncClient.DisposeAsync(); }
    }
    [Fact]
    public void ScalarSeriesFailureEvidenceHasLinearJournalAllocation()
    {
        static long Allocations(int count)
        {
            var backend = new Backend(); using var client = Open(backend);
            var plan = new ScalarSeriesPlan(new DmmMeasureVoltageDcRequest(null), Unit.Volt, count, TimeSpan.Zero, Options(new Clock()));
            long before = GC.GetAllocatedBytesForCurrentThread(); var report = client.Sample(plan);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(count, report.RequireComplete().Observations.Count); Assert.Equal(count, report.Dispatches.Count);
            return bytes;
        }
        _ = Allocations(32); // Initialize code paths before measuring only the caller thread.
        var smaller = Allocations(4096); var larger = Allocations(8192);
        Assert.True(larger < 3 * smaller, $"Doubling samples allocated {smaller} -> {larger} bytes; journal snapshots must not grow quadratically.");
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task ForwardOriginIsSharedExpiredAndFutureRefuseBeforeDispatchWhileDefaultStaysFresh(int mode)
    {
        var backend = new Backend(); var clock = new Clock { Current = TimeSpan.FromSeconds(2) };
        var options = new WorkflowOptions(TimeSpan.FromSeconds(1), clock: clock);
        ScalarSeriesPlan Plan(WorkflowOptions candidate) => new(new DmmMeasureVoltageDcRequest(null), Unit.Volt, 1, TimeSpan.Zero, candidate);
        if (mode == 0)
        {
            using var client = Open(backend);
            Assert.Equal(WorkflowErrorCode.Deadline, Assert.Throws<WorkflowException>(() => client.Sample(Plan(options.WithForwardOrigin(TimeSpan.Zero)))).Code);
            Assert.Equal(WorkflowErrorCode.InvalidPlan, Assert.Throws<WorkflowException>(() => client.Sample(Plan(options.WithForwardOrigin(TimeSpan.FromSeconds(3))))).Code);
            Assert.Empty(backend.Calls); Assert.Null(options.ForwardOrigin);
            Assert.Single(client.Sample(Plan(options)).RequireComplete().Observations);
        }
        else
        {
            await using var client = await OpenAsync(backend, mode == 2);
            Assert.Equal(WorkflowErrorCode.Deadline, (await Assert.ThrowsAsync<WorkflowException>(() => client.SampleAsync(Plan(options.WithForwardOrigin(TimeSpan.Zero))))).Code);
            Assert.Equal(WorkflowErrorCode.InvalidPlan, (await Assert.ThrowsAsync<WorkflowException>(() => client.SampleAsync(Plan(options.WithForwardOrigin(TimeSpan.FromSeconds(3)))))).Code);
            Assert.Empty(backend.Calls); Assert.Single((await client.SampleAsync(Plan(options))).RequireComplete().Observations);
        }
        Assert.Equal([CatalogOperation.DmmMeasureVoltageDc], backend.Calls);
    }
    [Fact]
    public void FreshCleanupIgnoresAnExpiredForwardOrigin()
    {
        var backend = new Backend(); var clock = new Clock();
        var options = new WorkflowOptions(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), clock).WithForwardOrigin(TimeSpan.Zero);
        using var client = Open(backend);
        using var owner = client.Reserve([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], options);
        clock.Current = TimeSpan.FromSeconds(2);
        var cleanup = new CleanupPlan([new("off", client.Binding.ClientId, new CleanupAction.DisableDcOutput(1), true),
            new("verify", client.Binding.ClientId, new CleanupAction.VerifyDcOutputOff(1), true, ["off"])]);
        var outcomes = CleanupRunner.Run(cleanup, [CleanupParticipant.From(owner)], options);
        Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded));
        Assert.Equal([CatalogOperation.DcPowerSupplyOutputEnable, CatalogOperation.DcPowerSupplyOutputStateQuery], backend.Calls);
        owner.Complete();
    }

}
