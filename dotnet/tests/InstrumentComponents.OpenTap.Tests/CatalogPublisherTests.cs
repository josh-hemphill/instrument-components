using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Workflows;
using OpenTap;
using CatalogUnit = InstrumentComponents.Drivers.Catalog.Unit;
namespace InstrumentComponents.OpenTap.Tests;

public sealed class CatalogPublisherTests
{
    private static readonly DeviceCandidate Candidate = new(new("opaque", "publisher"), new("Example", "Publisher"));
    private sealed class Factory(Func<CatalogRequest, CatalogReply> reply) : IDriverFactory
    {
        internal int Calls;
        public DriverDescriptor Descriptor => new("synthetic.publisher", DriverContract.Major, [new ExactIdentityRule("opaque", "Example", "Publisher")], Enum.GetValues<CatalogOperation>().Select(CatalogOperations.Runtime));
        public IReadOnlySet<ExecutionMode> ExecutionModes => Enum.GetValues<ExecutionMode>().ToFrozenSet();
        public IDeviceBackend Open(DriverOpenContext context) => new Backend(this, reply);
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IAsyncDeviceBackend>(new Backend(this, reply));
        private sealed class Backend(Factory owner, Func<CatalogRequest, CatalogReply> reply) : IDeviceBackend, IAsyncDeviceBackend, ICatalogBackend, IAsyncCatalogBackend
        {
            public IReadOnlySet<Operation> Operations => owner.Descriptor.Operations;
            public ICatalogBackend Catalog => this;
            IAsyncCatalogBackend IAsyncDeviceBackend.Catalog => this;
            public CatalogReply Invoke(CatalogRequest request) { Interlocked.Increment(ref owner.Calls); return reply(request); }
            public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default) => ValueTask.FromResult(Invoke(request));
            public void Dispose() { }
        }
    }
    private sealed class PublisherStep(Action<ResultSource> action) : TestStep
    { public override void Run() { action(Results); UpgradeVerdict(Verdict.Pass); } }
    private sealed class Tables : ResultListener
    {
        internal readonly List<ResultTable> Items = [];
        public override void OnResultPublished(Guid stepRunId, ResultTable result) { lock (Items) Items.Add(result); }
    }
    private static Tables Publish(Action<ResultSource> action)
    {
        var plan = new TestPlan(); plan.ChildTestSteps.Add(new PublisherStep(action)); var tables = new Tables();
        Assert.Equal(Verdict.Pass, plan.Execute([tables]).Verdict); return tables;
    }

    [Theory]
    [InlineData(false, CatalogUnit.Dbm, "dBm")]
    [InlineData(false, CatalogUnit.Dbv, "dBV")]
    [InlineData(true, CatalogUnit.Dbm, "dBm")]
    [InlineData(true, CatalogUnit.Dbv, "dBV")]
    public void SpectrumMarkerStepsPublishThePhysicalUnit(bool composite, CatalogUnit unit, string label)
    {
        var factory = new Factory(request => request switch
        {
            SpectrumAnalyzerMarkerPeakRequest => new CatalogReply.Empty(),
            SpectrumAnalyzerMarkerXRequest => new CatalogReply.Numeric(new(1_000_000, CatalogUnit.Hertz)),
            SpectrumAnalyzerMarkerYRequest => new CatalogReply.Numeric(new(-42.75, unit)),
            _ => throw new InvalidOperationException($"Unexpected request {request.Operation}"),
        });
        using var handle = new DriverRegistry([factory]).Open(Candidate);
        var instrument = new SpectrumAnalyzerInstrument();
        instrument.AttachDevice(handle, true);
        try
        {
            var plan = new TestPlan();
            plan.ChildTestSteps.Add(composite
                ? new SpectrumAnalyzerMarkerPeakStep { Instrument = instrument }
                : new SpectrumAnalyzerMarkerYStep { Instrument = instrument });
            var tables = new Tables();
            Assert.Equal(Verdict.Pass, plan.Execute([tables]).Verdict);
            var markers = composite
                ? tables.Items.Where(t => t.Name == PhaseIResults.ScalarTable &&
                    t.Columns.Any(c => c.Name == "Name" && Equals(c.Data.GetValue(0), "MarkerY")))
                : tables.Items.Where(t => t.Name == TypedResults.QuantityTable);
            var marker = Assert.Single(markers);
            Assert.Equal(label, marker.Columns.Single(c => c.Name == (composite ? "Unit" : "UnitSymbol")).Data.GetValue(0));
            if (!composite)
                Assert.Equal(unit.ToString(), marker.Columns.Single(c => c.Name == "Unit").Data.GetValue(0));
            Assert.Equal(-42.75, marker.Columns.Single(c => c.Name == "Value").Data.GetValue(0));
            Assert.Equal(composite ? 3 : 1, factory.Calls);
        }
        finally { instrument.Close(); }
    }
    private static (CatalogRequest Request, CatalogReply Reply, string Table) Case(int kind) => kind switch
    {
        0 => (new DmmReadNplcRequest(), new CatalogReply.Numeric(new(1, InstrumentComponents.Drivers.Catalog.Unit.PowerLineCycle)), TypedResults.QuantityTable),
        1 => (new SwitchChannelIsClosedRequest(1001), new CatalogReply.State(false), TypedResults.BooleanTable),
        2 => (new DcPowerSupplyChannelCountRequest(), new CatalogReply.Count(2), TypedResults.CountTable),
        3 => (new FunctionGeneratorReadAmplitudeRequest(), new CatalogReply.Amplitude(new(1, AmplitudeUnit.Vrms)), TypedResults.AmplitudeTable),
        4 => (new OscilloscopeCaptureWaveformRequest(2), new CatalogReply.Waveform(new([0, 1], [1, 2], WaveformRepresentation.Samples)), TypedResults.WaveformTable),
        5 => (new SpectrumAnalyzerFetchTraceRequest(), new CatalogReply.Spectrum(new([100, 200], [-20, -30], 100, 200, 10, 10, true, -10, 10)), TypedResults.SpectrumTable),
        6 => (new SpectrumAnalyzerFetchSpectrumRequest(), new CatalogReply.Capture(new([100, 200], [-20, -30], 100, 200, 10, 10, true, -10, 10, SpectrumAmplitudeUnit.Dbv)), TypedResults.SpectrumCaptureTable),
        7 => (new SpectrumAnalyzerFetchCompletedTimeTraceRequest(), new CatalogReply.TimeTrace(new([0, 1], [-20, -30], 1000, SpectrumTimeBasis.NominalSweepPositions, 10, 10, true, -10, 10, SpectrumAmplitudeUnit.Dbm, BinDurationS: 1, ReportedSweepTimeSeconds: 1)), TypedResults.SpectrumTimeTable),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public void FinitePublisherCoversEveryTypedReplyWithoutAnyFollowupDispatch(int kind)
    {
        var test = Case(kind); var factory = new Factory(_ => test.Reply); using var handle = new DriverRegistry([factory]).Open(Candidate);
        var claims = new Dictionary<string, string> { ["Inventory"] = "host-only" }; var presentation = new OpenTapDevicePresentation(hostClaims: claims);
        var execution = CatalogResultPublisher.Execute(handle, test.Request, presentation); claims["Inventory"] = "changed";
        var tables = Publish(results => Assert.Equal(CatalogPublicationDisposition.PublishedTyped, CatalogResultPublisher.Publish(results, execution).Disposition));
        var table = Assert.Single(tables.Items); Assert.Equal(test.Table, table.Name); Assert.Equal(1, factory.Calls);
        Assert.Equal(test.Request, execution.Context.Request); Assert.Equal("synthetic.publisher", execution.Context.DriverId);
        Assert.Equal("host-only", execution.Context.Presentation!.HostClaims["Inventory"]); Assert.Equal("Sync", execution.Context.ExecutionMode);
        Assert.Contains(table.Parameters, p => p.Name == "DispatchId" && p.Value?.ToString() == execution.Context.DispatchId.ToString("D"));
        if (kind == 7) Assert.Contains(table.Parameters, p => p.Name == "Representation" && p.Value?.ToString() == "PeakBins");
    }
    [Fact]
    public void NamedLegacyPolicyKeepsOldScalarAndIdentitySamplesWithoutInventedSchemas()
    {
        var factory = new Factory(request => request switch {
            DmmMeasureVoltageDcRequest => new CatalogReply.Numeric(new(1, InstrumentComponents.Drivers.Catalog.Unit.Volt)),
            QueryIdentityRequest => new CatalogReply.Identity(new("Example", "Publisher", "", "")),
            OscilloscopeCaptureVoltageTraceRequest => new CatalogReply.Trace(new([1, 2], InstrumentComponents.Drivers.Catalog.Unit.Volt)),
            _ => throw new InvalidOperationException(),
        });
        using var handle = new DriverRegistry([factory]).Open(Candidate);
        foreach (var request in new CatalogRequest[] { new DmmMeasureVoltageDcRequest(null), new QueryIdentityRequest(), new OscilloscopeCaptureVoltageTraceRequest(1) }) {
            var execution = CatalogResultPublisher.Execute(handle, request);
            var tables = Publish(results => Assert.Equal(CatalogPublicationDisposition.LegacyProjectionRequired, CatalogResultPublisher.Publish(results, execution, CatalogPublicationPolicy.LegacyCompatibleV1).Disposition));
            Assert.Empty(tables.Items);
            if (request is not DmmMeasureVoltageDcRequest) Assert.Empty(Publish(results => Assert.Equal(CatalogPublicationDisposition.LegacyProjectionRequired, CatalogResultPublisher.Publish(results, execution).Disposition)).Items);
        }
        Assert.Contains(CatalogOperation.DmmMeasureVoltageDc, LegacyPublicationOperations.Operations);
        Assert.DoesNotContain(CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace, LegacyPublicationOperations.Operations);
    }
    [Fact]
    public void CapturedContextRejectsAnotherRequestBeforePublishing()
    {
        var factory = new Factory(_ => new CatalogReply.Numeric(new(1, InstrumentComponents.Drivers.Catalog.Unit.PowerLineCycle)));
        using var handle = new DriverRegistry([factory]).Open(Candidate); var execution = CatalogResultPublisher.Execute(handle, new DmmReadNplcRequest());
        var tables = Publish(results => Assert.Throws<DriverException>(() => TypedResults.PublishQuantity(results, nameof(CatalogOperation.DmmReadNplc), execution.Reply.IntoQuantity(),
            request: new DmmConfigureVoltageDcIntegrationRequest(null, 1), context: execution.Context)));
        Assert.Empty(tables.Items); Assert.Equal(1, factory.Calls);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task OwningClientDispatchPublishesTheActualImmutableBinding(bool worker)
    {
        var factory = new Factory(_ => new CatalogReply.Numeric(new(1, InstrumentComponents.Drivers.Catalog.Unit.Volt))); var registry = new DriverRegistry([factory]);
        await using var client = worker ? await AsyncDeviceClient.OpenWorkerAsync(registry, Candidate) : await AsyncDeviceClient.OpenNativeAsync(registry, Candidate);
        var execution = await CatalogResultPublisher.ExecuteAsync(client, new DmmMeasureVoltageDcRequest(null));
        Assert.Equal(client.Binding, execution.Context.Binding); Assert.Equal(client.Binding.Mode.ToString(), execution.Context.ExecutionMode);
        var table = Assert.Single(Publish(results => CatalogResultPublisher.Publish(results, execution)).Items);
        Assert.Contains(table.Parameters, p => p.Name == "ClientGeneration" && p.Value?.ToString() == client.Binding.ClientId.ToString("D"));
        Assert.Equal(1, factory.Calls);
    }
    [Fact]
    public async Task RawWorkerExecutionWaitsForActualTerminalAndSuppressesLateSuccess()
    {
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim(); int returned = 0;
        var factory = new Factory(_ => { entered.Set(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); Interlocked.Exchange(ref returned, 1); return new CatalogReply.Empty(); });
        await using var handle = await new DriverRegistry([factory]).OpenWorkerAsync(Candidate); using var stop = new CancellationTokenSource();
        var execution = CatalogResultPublisher.ExecuteAsync(handle, new SwitchOpenAllRequest(), cancellationToken: stop.Token);
        try { Assert.True(entered.Wait(TimeSpan.FromSeconds(5))); stop.Cancel(); await Task.Yield(); Assert.False(execution.IsCompleted); Assert.Equal(0, Volatile.Read(ref returned)); }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution); Assert.Equal(1, Volatile.Read(ref returned)); Assert.False(handle.Draining);
    }
    private sealed class MalformedValues : IReadOnlyList<double>
    {
        public int Count => 1; public double this[int index] => 1;
        public IEnumerator<double> GetEnumerator() => new[] { 1d, 2d }.AsEnumerable().GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    private sealed class ThrowingValues : IReadOnlyList<double>
    {
        public int Count => throw new DriverException(DriverErrorKind.Cancelled, "untrusted collection");
        public double this[int index] => 1;
        public IEnumerator<double> GetEnumerator() => throw new DriverException(DriverErrorKind.Cancelled, "untrusted collection");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    [Fact]
    public void ExplicitPublicationSnapshotsLegacyPayloadBeforeClassificationAndReturnsOwnedFallback()
    {
        var source = new List<double> { 1, 2 }; var request = new OscilloscopeCaptureVoltageTraceRequest(1);
        var factory = new Factory(_ => new CatalogReply.Trace(new(source, InstrumentComponents.Drivers.Catalog.Unit.Volt)));
        using var handle = new DriverRegistry([factory]).Open(Candidate); var execution = CatalogResultPublisher.Execute(handle, request);
        var tables = Publish(results => {
            Assert.Throws<DriverException>(() => TypedResults.Publish(request, new CatalogReply.Trace(new(new MalformedValues(), InstrumentComponents.Drivers.Catalog.Unit.Volt)), execution.Context, results));
            Assert.Equal(DriverErrorKind.DriverContractViolation, Assert.Throws<DriverException>(() => TypedResults.Publish(request, new CatalogReply.Trace(new(new ThrowingValues(), InstrumentComponents.Drivers.Catalog.Unit.Volt)), execution.Context, results)).Kind);
            var mutable = new List<double> { 3, 4 }; var publication = TypedResults.Publish(request, new CatalogReply.Trace(new(mutable, InstrumentComponents.Drivers.Catalog.Unit.Volt)), execution.Context, results);
            mutable[0] = 99; Assert.Equal(CatalogPublicationDisposition.LegacyProjectionRequired, publication.Disposition); Assert.Equal(3, publication.Reply.IntoSamples().Values[0]);
        });
        Assert.Empty(tables.Items); Assert.Equal(1, factory.Calls);
    }

    [Theory]
    [InlineData(0, false)] [InlineData(1, false)] [InlineData(2, false)]
    [InlineData(0, true)] [InlineData(1, true)] [InlineData(2, true)]
    public async Task CompleteScopeWorkflowProjectionKeepsActualBindingAndRejectsPartialGroups(int mode, bool failSecond)
    {
        var factory = new Factory(request => request switch
        {
            OscilloscopeCaptureWaveformRequest { Channel: 2 } when failSecond => throw new DriverException(DriverErrorKind.Transport, "synthetic capture failed"),
            OscilloscopeCaptureWaveformRequest capture => new CatalogReply.Waveform(new([0, 1], [capture.Channel, capture.Channel + 1], WaveformRepresentation.Samples)),
            _ => new CatalogReply.Empty(),
        });
        var registry = new DriverRegistry([factory]);
        SyncDeviceClient? sync = mode == 0 ? SyncDeviceClient.Open(registry, Candidate) : null;
        AsyncDeviceClient? asyncClient = mode == 0 ? null : mode == 1 ? await AsyncDeviceClient.OpenNativeAsync(registry, Candidate) : await AsyncDeviceClient.OpenWorkerAsync(registry, Candidate);
        try
        {
            var plan = new ScopeCapturePlan([1, 2], [1, 2], new(TimeSpan.FromSeconds(10)));
            var report = sync is not null ? sync.CaptureChannels(plan) : await asyncClient!.CaptureChannelsAsync(plan);
            var tables = Publish(results =>
            {
                if (failSecond) Assert.Throws<WorkflowException>(() => CatalogResultPublisher.FromWorkflow(report, 1));
                else
                {
                    Assert.Throws<ArgumentOutOfRangeException>(() => CatalogResultPublisher.FromWorkflow(report, 3));
                    foreach (var channel in new uint[] { 1, 2 })
                    {
                        var execution = CatalogResultPublisher.FromWorkflow(report, channel);
                        Assert.Equal(report.FinalState.Binding, execution.Context.Binding); Assert.Equal(report.RecipeId, execution.Context.WorkflowRecipeId);
                        CatalogResultPublisher.Publish(results, execution);
                    }
                }
            });
            Assert.Equal(failSecond ? 0 : 2, tables.Items.Count); Assert.Equal(4, factory.Calls);
            Assert.All(tables.Items, table => Assert.Contains(table.Parameters, p => p.Name == "WorkflowRecipeId" && p.Value?.ToString() == report.RecipeId.ToString("D")));
        }
        finally { sync?.Dispose(); if (asyncClient is not null) await asyncClient.DisposeAsync(); }
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task CompletedZeroSpanProjectionDoesNotIssueAnotherFetch(int mode)
    {
        var factory = new Factory(request => request switch
        {
            SpectrumAnalyzerReadSweepCompleteRequest => new CatalogReply.State(true),
            SpectrumAnalyzerFetchCompletedTimeTraceRequest => new CatalogReply.TimeTrace(new([0, 1], [-20, -30], 1000, SpectrumTimeBasis.NominalSweepPositions,
                10, 10, true, 0, 10, SpectrumAmplitudeUnit.Dbv, BinDurationS: 1, InputImpedanceOhms: 1000000, ReportedSweepTimeSeconds: 1)),
            _ => new CatalogReply.Empty(),
        });
        var registry = new DriverRegistry([factory]); SyncDeviceClient? sync = mode == 0 ? SyncDeviceClient.Open(registry, Candidate) : null;
        AsyncDeviceClient? asyncClient = mode == 0 ? null : mode == 1 ? await AsyncDeviceClient.OpenNativeAsync(registry, Candidate) : await AsyncDeviceClient.OpenWorkerAsync(registry, Candidate);
        try
        {
            var plan = new ZeroSpanPlan(1000, 1000000, SpectrumAmplitudeUnit.Dbv, 0, 1, TimeSpan.FromMilliseconds(10), true, new(TimeSpan.FromSeconds(10)));
            var report = sync is not null ? sync.CaptureZeroSpan(plan) : await asyncClient!.CaptureZeroSpanAsync(plan);
            var execution = CatalogResultPublisher.FromWorkflow(report); Assert.Equal(report.RecipeId, execution.Context.WorkflowRecipeId);
            var table = Assert.Single(Publish(results => CatalogResultPublisher.Publish(results, execution)).Items);
            Assert.Equal(TypedResults.SpectrumTimeTable, table.Name); Assert.Equal(8, factory.Calls);
        }
        finally { sync?.Dispose(); if (asyncClient is not null) await asyncClient.DisposeAsync(); }
    }

}
