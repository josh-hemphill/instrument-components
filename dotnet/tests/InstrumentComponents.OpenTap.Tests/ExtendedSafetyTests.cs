using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using OpenTap;
using static InstrumentComponents.OpenTap.Tests.ExtendedOperationOracleTests;
using CatalogUnit = InstrumentComponents.Drivers.Catalog.Unit;

namespace InstrumentComponents.OpenTap.Tests;

public sealed class ExtendedSafetyTests
{
    [Fact]
    public void EveryNewStepRefusesMissingCapabilityBeforeDispatch()
    {
        foreach (var row in Cases())
        {
            var factory = new ExpectedDevice(row.GetProperty("result"));
            var missing = Enum.Parse<CatalogOperation>(row.GetProperty("operation").GetString()!).Runtime();
            factory.Supported = factory.Supported.Where(o => o != missing).ToHashSet();
            var (plan, _, _) = Plan(row.GetProperty("stepTypeName").GetString()!, factory);
            var listener = new Tables(); Assert.Equal(Verdict.Error, plan.Execute([listener]).Verdict);
            Assert.Empty(factory.Calls); Assert.Empty(listener.Values); Assert.Equal(1, factory.Closes);
        }
    }
    [Fact]
    public void EveryNewStepWithDispatchedFailurePublishesNoSuccessfulResult()
    {
        foreach (var row in Cases())
        {
            var factory = new ExpectedDevice(row.GetProperty("result")) { Override = _ => throw new DriverException(DriverErrorKind.Timeout, "Independent injected timeout") };
            var (plan, step, _) = Plan(row.GetProperty("stepTypeName").GetString()!, factory);
            foreach (var setting in row.GetProperty("properties").EnumerateObject())
            {
                var member = step.GetType().GetProperty(setting.Name)!; member.SetValue(step, ConvertProperty(setting.Value, member.PropertyType));
            }
            var listener = new Tables(); Assert.Equal(Verdict.Error, plan.Execute([listener]).Verdict);
            Assert.Single(factory.Calls); Assert.Empty(listener.Values); Assert.Equal(1, factory.Closes);
        }
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public void LegacyCompositePreflightsAllCapabilitiesBeforeItsFirstMutation(bool shutdown)
    {
        var factory = EmptyDevice();
        var missing = shutdown ? CatalogOperation.Reset : CatalogOperation.FunctionGeneratorOutputEnable;
        factory.Supported = factory.Supported.Where(o => o != missing.Runtime()).ToHashSet();
        var (plan, _, _) = Plan(shutdown ? nameof(SafeShutdownStep) : nameof(FgenConfigureOutputStep), factory);
        Assert.Equal(Verdict.Error, plan.Execute().Verdict); Assert.Empty(factory.Calls);
        // Standalone shutdown has no hidden reset requirement.
        if (shutdown)
        {
            var (single, _, _) = Plan(nameof(ShutdownStep), factory);
            Assert.Equal(Verdict.Pass, single.Execute().Verdict); Assert.IsType<ShutdownRequest>(Assert.Single(factory.Calls));
        }
    }
    [Theory] [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void LegacyCompositeInvalidArgumentsRefuseBeforeEarlierMutations(int invalid)
    {
        var factory = EmptyDevice();
        var (plan, step, _) = Plan(invalid==2?nameof(PsuConfigureOutputStep):nameof(FgenConfigureOutputStep),factory);
        if(invalid==0)((FgenConfigureOutputStep)step).AmplitudeVpp=0;
        if(invalid==1)((FgenConfigureOutputStep)step).Waveform=(Waveform)99;
        if(invalid==2)((PsuConfigureOutputStep)step).CurrentLimit=-1;
        Assert.Equal(Verdict.Error,plan.Execute().Verdict);Assert.Empty(factory.Calls);
    }
    [Fact]
    public void FiniteOverloadIsMachineReadableAndFailsTheTypedQuantityStep()
    {
        var factory = EmptyDevice(); factory.Override = _ => new CatalogReply.Numeric(new(1234.5, CatalogUnit.Ohm, MeasurementStatus.Overload));
        var (plan, _, _) = Plan(nameof(DmmReadQuantityStep), factory); var tables = new Tables();
        Assert.Equal(Verdict.Fail, plan.Execute([tables]).Verdict);
        var table = Assert.Single(tables.Values); Assert.Equal(TypedResults.QuantityTable, table.Name);
        Assert.Equal("Overload", table.Columns.Single(c => c.Name == "Status").Data.GetValue(0));
        Assert.Equal("Ohm", table.Columns.Single(c => c.Name == "Unit").Data.GetValue(0));
    }
    [Fact]
    public void MalformedNonfiniteOversizedOrWrongUnitRepliesPublishNoPartialTables()
    {
        var replies = new (string Step, CatalogReply Reply)[]
        {
            (nameof(OscilloscopeCaptureWaveformStep), new CatalogReply.Waveform(new([0, 1], [1, double.NaN], WaveformRepresentation.Samples))),
            (nameof(OscilloscopeCaptureWaveformStep), new CatalogReply.Waveform(new([1, 0], [1, 2], WaveformRepresentation.Samples))),
            (nameof(OscilloscopeCaptureWaveformStep), new CatalogReply.Waveform(new(new TooLarge(), new TooLarge(), WaveformRepresentation.Samples))),
            (nameof(OscilloscopeCaptureWaveformStep), new CatalogReply.Waveform(new([0], [2, 1], WaveformRepresentation.MinMaxEnvelope, 1))),
            (nameof(SpectrumAnalyzerFetchSpectrumStep), new CatalogReply.Spectrum(new([100, 200], [-10], 100, 200, 10, null, null, 0, 5))),
            (nameof(SpectrumAnalyzerFetchSpectrumStep), new CatalogReply.Spectrum(new([100, 200], [-10, -20], 100, 200, -1, null, null, 0, 5))),
            (nameof(FunctionGeneratorReadFrequencyStep), new CatalogReply.Numeric(new(1, CatalogUnit.Volt))),
            (nameof(FunctionGeneratorReadFrequencyStep), new CatalogReply.Numeric(new(double.PositiveInfinity, CatalogUnit.Hertz))),
        };
        foreach (var (name, reply) in replies)
        {
            var factory = EmptyDevice(); factory.Override = _ => reply;
            var (plan, _, _) = Plan(name, factory); var tables = new Tables();
            Assert.Equal(Verdict.Error, plan.Execute([tables]).Verdict); Assert.Empty(tables.Values); Assert.Single(factory.Calls);
        }
    }
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void FullSizeSampleEnvelopeAndSpectrumPublishOneCompleteVersionedTable(int shape)
    {
        var factory = EmptyDevice(); string step;
        if (shape == 0)
        {
            step = nameof(OscilloscopeCaptureWaveformStep);
            factory.Override = _ => new CatalogReply.Waveform(new(Enumerable.Range(0, 2500).Select(i => i * 1e-6).ToArray(), Enumerable.Range(0, 2500).Select(i => i / 100.0).ToArray(), WaveformRepresentation.Samples));
        }
        else if (shape == 1)
        {
            step = nameof(OscilloscopeCaptureWaveformStep);
            factory.Override = _ => new CatalogReply.Waveform(new(Enumerable.Range(0, 1250).Select(i => i * 2e-6).ToArray(), Enumerable.Range(0, 1250).SelectMany(i => new[] { -i / 100.0, i / 100.0 }).ToArray(), WaveformRepresentation.MinMaxEnvelope, 2e-6));
        }
        else
        {
            step = nameof(SpectrumAnalyzerFetchSpectrumStep);
            factory.Override = _ => new CatalogReply.Spectrum(new(Enumerable.Range(0, 1001).Select(i => 100.0 + i).ToArray(), Enumerable.Range(0, 1001).Select(i => -100.0 + i / 10.0).ToArray(), 100, 1100, 10, 30, null, -10, 5, SpectrumRepresentation.PeakBins, 1, 75, 50));
        }
        var (plan, _, resource) = Plan(step, factory); resource.AttachPresentation(new(hostClaims: new Dictionary<string, string> { ["ProbeFactor.CH1"] = "10", ["AcquisitionModeIntent"] = "Average" }));
        var tables = new Tables(); Assert.Equal(Verdict.Pass, plan.Execute([tables]).Verdict); var table = Assert.Single(tables.Values);
        Assert.All(table.Columns, column => Assert.Equal(shape == 0 ? 2500 : shape == 1 ? 1250 : 1001, column.Data.Length));
        var metadata = table.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Contains("ProbeFactor.CH1", metadata["HostDeclaredCommissioning"].ToString());
        if (shape < 2) { Assert.Equal("Unreported", metadata["ProbeFactor"]); Assert.Equal("Unreported", metadata["AcquisitionMode"]); }
        if (shape == 1)
        {
            Assert.Equal(TypedResults.EnvelopeTable, table.Name);
            Assert.Equal(new[] { "IntervalStartSeconds", "DurationSeconds", "MinVoltageVolts", "MaxVoltageVolts" }, table.Columns.Select(c => c.Name));
            Assert.All((double[])table.Columns.Single(c => c.Name == "DurationSeconds").Data, d => Assert.Equal(2e-6, d));
        }
        if (shape == 0)
        {
            Assert.Equal(Enumerable.Range(0,2500).Select(i=>i*1e-6), (double[])table.Columns.Single(c=>c.Name=="TimeSeconds").Data);
            Assert.Equal(Enumerable.Range(0,2500).Select(i=>i/100.0), (double[])table.Columns.Single(c=>c.Name=="VoltageVolts").Data);
        }
        if (shape == 1)
        {
            Assert.Equal(Enumerable.Range(0,1250).Select(i=>i*2e-6), (double[])table.Columns.Single(c=>c.Name=="IntervalStartSeconds").Data);
            Assert.Equal(Enumerable.Range(0,1250).Select(i=>-i/100.0), (double[])table.Columns.Single(c=>c.Name=="MinVoltageVolts").Data);
            Assert.Equal(Enumerable.Range(0,1250).Select(i=>i/100.0), (double[])table.Columns.Single(c=>c.Name=="MaxVoltageVolts").Data);
        }
        if (shape == 2)
        {
            Assert.Equal(Enumerable.Range(0,1001).Select(i=>100.0+i), (double[])table.Columns.Single(c=>c.Name=="NominalFrequencyHz").Data);
            Assert.Equal(Enumerable.Range(0,1001).Select(i=>-100.0+i/10.0), (double[])table.Columns.Single(c=>c.Name=="AmplitudeDbm").Data);
        }
        if (shape == 2) { Assert.Equal("PeakBins", metadata["Representation"]); Assert.Equal(1.0, metadata["BinWidthHz"]); Assert.Equal(75.0, metadata["InputImpedanceOhms"]); Assert.Equal(50.0, metadata["DbmCalibrationImpedanceOhms"]); }
    }
    [Theory]
    [InlineData("")] [InlineData("0")] [InlineData("1,,2")] [InlineData("s911")]
    [InlineData("1,1")] [InlineData("3-1")] [InlineData("1-1025")]
    [InlineData("1-4294967295")] [InlineData("4294967296")]
    [InlineData("1;*RST")] [InlineData("1-2-3")]
    public void BadSelectionIsBoundedAndRefusedBeforeIo(string text)
    {
        Assert.False(ChannelSelections.IsValid(text));
        Assert.Equal(DriverErrorKind.InvalidArgument, Assert.Throws<DriverException>(() => ChannelSelections.Parse(text)).Kind);
        var factory = EmptyDevice(); var (plan, step, _) = Plan(nameof(SwitchCloseChannelsStep), factory);
        ((SwitchCloseChannelsStep)step).Channels = text;
        Assert.Equal(Verdict.Error, plan.Execute().Verdict); Assert.Empty(factory.Calls);
    }
    [Fact]
    public void LogicalRangesAndHostPreviewRemainPassiveFrozenAndDistinctFromWireAddresses()
    {
        Assert.Equal(new uint[] { 911, 2001, 2002, 2003, 5007, uint.MaxValue }, ChannelSelections.Parse("911,2001:2003,5007,4294967295").Channels);
        var routes = new[] { new OpenTapRoutePresentation(911, "slot1 backplane s911") };
        var claims = new Dictionary<string, string> { ["ScopeModule"] = "CM" };
        var presentation = new OpenTapDevicePresentation(routes, claims);
        routes[0] = new(1, "mutated"); claims["ScopeModule"] = "mutated";
        var step = new SwitchCloseChannelsStep { Channels = "911,5007", Instrument = new SwitchInstrument() };
        step.Instrument.AttachPresentation(presentation);
        Assert.Contains("s911 (host declared)", step.RoutePreview); Assert.Contains("5007: physical route unreported", step.RoutePreview);
        Assert.Equal("CM", presentation.HostClaims["ScopeModule"]);
        Assert.False(step.Instrument.CapabilitiesKnown); Assert.Empty(step.Instrument.GetSupportedOperations());
        Assert.Equal("Unbound", step.Instrument.ExecutionMode);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task AbortedNativeCallAndCloseRetainOwnershipUntilRealBackendDrain(bool owns)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = EmptyDevice();
        factory.NativeOverride = async (_, token) =>
        {
            using var registration = token.Register(() => canceled.TrySetResult()); entered.TrySetResult();
            await release.Task; return new CatalogReply.Numeric(new(1.25, CatalogUnit.Ohm));
        };
        var handle = await new DriverRegistry([factory]).OpenNativeAsync(new(new("opaque", "fixture"), new("Example", "Device")));
        var resource = new DmmInstrument(); resource.AttachNativeDevice(handle, owns);
        var plan = new TestPlan(); plan.ChildTestSteps.Add(new DmmReadQuantityStep { Instrument = resource }); var tables = new Tables();
        var thread = TapThread.Start(() => { try { plan.Execute([tables]); } finally { finished.TrySetResult(); } }, "Native drain test");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); thread.Abort();
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var close = Task.Run(() => { closeEntered.TrySetResult(); resource.Close(); });
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(SpinWait.SpinUntil(() => !resource.CapabilitiesKnown, TimeSpan.FromSeconds(5)));
            Assert.False(close.IsCompleted); Assert.False(finished.Task.IsCompleted); Assert.Equal(0, factory.Closes);
            release.TrySetResult(); await close.WaitAsync(TimeSpan.FromSeconds(5)); await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(tables.Values); Assert.Single(factory.Calls); Assert.Equal(owns ? 1 : 0, factory.Closes);
            if (!owns) { Assert.True(handle.RecoveryRequired); await handle.CloseAsync(); Assert.Equal(1, factory.Closes); }
        }
        finally { release.TrySetResult(); await handle.CloseAsync(); }
    }
    [Fact]
    public async Task SynchronousAbortWithholdsTheResultAndWaitsForTheUnpreemptibleCall()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = EmptyDevice();
        factory.Override = _ => { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(5))); return new CatalogReply.Numeric(new(1.25, CatalogUnit.Ohm)); };
        var (plan, _, resource) = Plan(nameof(DmmReadQuantityStep), factory); var tables = new Tables();
        var thread = TapThread.Start(() => { try { plan.Execute([tables]); } finally { done.TrySetResult(); } }, "Synchronous native drain");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); thread.Abort();
            var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var close = Task.Run(() => { closeEntered.TrySetResult(); resource.Close(); }); await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(SpinWait.SpinUntil(() => !resource.CapabilitiesKnown, TimeSpan.FromSeconds(5)));
            Assert.False(close.IsCompleted); Assert.False(done.Task.IsCompleted); Assert.Equal(0, factory.Closes);
            release.Set(); await close.WaitAsync(TimeSpan.FromSeconds(5)); await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, factory.Closes); Assert.Single(factory.Calls); Assert.Empty(tables.Values);
        }
        finally { release.Set(); await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    [Fact]
    public async Task NativePlanCancellationWhileQueuedOnTheHandleDispatchesNoSecondRequest()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = EmptyDevice(); factory.NativeOverride = async (_, _) => { entered.TrySetResult(); await release.Task; return new CatalogReply.Numeric(new(1.25, CatalogUnit.Ohm)); };
        var handle = await new DriverRegistry([factory]).OpenNativeAsync(new(new("opaque", "fixture"), new("Example", "Device")));
        var first = handle.InvokeAsync(new DmmReadRequest()); await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var resource = new DmmInstrument(); resource.AttachNativeDevice(handle); var plan = new TestPlan(); plan.ChildTestSteps.Add(new DmmReadQuantityStep { Instrument = resource });
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var tables = new Tables();
        var thread = TapThread.Start(() => { try { plan.Execute([tables]); } finally { done.TrySetResult(); } }, "Queued native test");
        try
        {
            Assert.True(SpinWait.SpinUntil(() => handle.PendingOperations == 1, TimeSpan.FromSeconds(5)));
            thread.Abort(); await done.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Single(factory.Calls); Assert.Empty(tables.Values); Assert.Equal(0, factory.Closes);
            release.TrySetResult(); await first.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { release.TrySetResult(); await first; await handle.CloseAsync(); }
    }
    private static readonly OscilloscopeConfigurePulseWidthTriggerRequest Pulse =
        new(PulseTriggerSource.Channel2, PulsePolarity.Negative, PulseWidthCondition.ShorterThan, 0.5, -0.25, 0.125);

    private static TestPlan PulsePlan(Quantity readback, CatalogRequest? request)
    {
        var plan = new TestPlan();
        plan.ChildTestSteps.Add(new Publisher(r => TypedResults.PublishQuantity(r,
            nameof(CatalogOperation.OscilloscopeConfigurePulseWidthTrigger), readback, request: request)));
        return plan;
    }

    [Theory]
    [InlineData(-1, MeasurementStatus.Valid)]
    [InlineData(0, MeasurementStatus.Valid)]
    [InlineData(0.5, MeasurementStatus.Valid)]
    [InlineData(0.5, MeasurementStatus.Overload)]
    public void PulseWidthPublicationRequiresRequest(double seconds, MeasurementStatus status)
    {
        var tables = new Tables();
        var plan = PulsePlan(new(seconds, CatalogUnit.Second, status), null);
        Assert.Equal(Verdict.Error, plan.Execute([tables]).Verdict);
        Assert.Empty(tables.Values);
    }

    [Fact]
    public void PulseWidthPublicationValidatesBothRequestAndReadback()
    {
        var loose = Pulse with { MaximumErrorSeconds = 2 };
        var invalid = new (Quantity Readback, CatalogRequest Request)[] {
            (new(-1, CatalogUnit.Second), loose),
            (new(0, CatalogUnit.Second), loose),
            (new(0.5, CatalogUnit.Second, MeasurementStatus.Overload), Pulse),
            (new(0.626, CatalogUnit.Second), Pulse),
            (new(0.5, CatalogUnit.Second), Pulse with { WidthSeconds = 0 }),
            (new(0.5, CatalogUnit.Second), new DmmReadRequest()),
        };
        foreach (var (readback, request) in invalid)
        {
            var tables = new Tables();
            Assert.Equal(Verdict.Error, PulsePlan(readback, request).Execute([tables]).Verdict);
            Assert.Empty(tables.Values);
        }
    }

    [Theory]
    [InlineData(0.5, 0)]
    [InlineData(0.625, 0.125)]
    [InlineData(0.375, 0.125)]
    public void PulseWidthPublicationIncludesEveryArgument(double seconds, double tolerance)
    {
        var tables = new Tables();
        var plan = PulsePlan(new(seconds, CatalogUnit.Second), Pulse with { MaximumErrorSeconds = tolerance });
        Assert.NotEqual(Verdict.Error, plan.Execute([tables]).Verdict);
        var table = Assert.Single(tables.Values);
        Assert.Equal(TypedResults.QuantityTable, table.Name);
        var metadata = table.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(Pulse.Operation.ToString(), metadata["Operation"]);
        using var document = JsonDocument.Parse(metadata["RequestedArguments"].ToString()!);
        var args = document.RootElement;
        Assert.Equal(6, args.EnumerateObject().Count());
        Assert.Equal("Channel2", args.GetProperty("source").GetString());
        Assert.Equal("Negative", args.GetProperty("polarity").GetString());
        Assert.Equal("ShorterThan", args.GetProperty("condition").GetString());
        Assert.Equal(0.5, args.GetProperty("width_seconds").GetDouble());
        Assert.Equal(-0.25, args.GetProperty("level_volts").GetDouble());
        Assert.Equal(tolerance, args.GetProperty("maximum_error_seconds").GetDouble());
    }

    [Fact]
    public void PublicTypedPublishersRejectInvalidValuesAndConflictingRequestContext()
    {
        var actions = new Action<ResultSource>[] {
            r => TypedResults.PublishQuantity(r,"DmmRead",new(double.NaN,CatalogUnit.Volt,MeasurementStatus.Overload)),
            r => TypedResults.PublishQuantity(r,"OscilloscopeReadChannelPosition",new(1,CatalogUnit.Hertz),request:new OscilloscopeReadChannelPositionRequest(1)),
            r => TypedResults.PublishAmplitude(r,"FunctionGeneratorReadAmplitude",new(-1,AmplitudeUnit.Vpp)),
            r => TypedResults.PublishAmplitude(r,"FunctionGeneratorProgramAmplitude",new(20,AmplitudeUnit.Vrms),requestedValue:1,maximumError:0.1,request:new FunctionGeneratorProgramAmplitudeRequest(1,AmplitudeUnit.Vrms,0.1)),
            r => TypedResults.PublishAmplitude(r,"FunctionGeneratorProgramAmplitude",new(1,AmplitudeUnit.Vrms),requestedValue:1,maximumError:0.2,request:new FunctionGeneratorProgramAmplitudeRequest(1,AmplitudeUnit.Vrms,0.1)),
            r => TypedResults.PublishWaveform(r,new([0,1],[1,2],WaveformRepresentation.Samples),1,request:new OscilloscopeCaptureWaveformRequest(2)),
            r => TypedResults.PublishCount(r,"CounterMeasureFrequency",1),
        };
        foreach(var action in actions) { var plan=new TestPlan();plan.ChildTestSteps.Add(new Publisher(action));var tables=new Tables();Assert.Equal(Verdict.Error,plan.Execute([tables]).Verdict);Assert.Empty(tables.Values); }
    }
    [Fact]
    public void StagedCounterQuantityWorksWithoutChannelShortcutCapabilities()
    {
        foreach(var name in new[]{nameof(CounterMeasureFrequencyQuantityStep),nameof(CounterMeasurePeriodQuantityStep)})
        {
            var row=Cases().Single(c=>c.GetProperty("stepTypeName").GetString()==name);var factory=new ExpectedDevice(row.GetProperty("result"));
            factory.Supported=new HashSet<Operation>{CatalogOperation.CounterMeasureFrequency.Runtime(),CatalogOperation.CounterMeasurePeriod.Runtime(),CatalogOperation.CounterSetGateTime.Runtime(),CatalogOperation.CounterSelectChannel.Runtime(),CatalogOperation.CounterConfigureInput.Runtime(),CatalogOperation.CounterMeasureTimeInterval.Runtime()};
            var (plan,_,_)=Plan(name,factory);var tables=new Tables();Assert.Equal(Verdict.Pass,plan.Execute([tables]).Verdict);Assert.Equal(TypedResults.QuantityTable,Assert.Single(tables.Values).Name);
        }
    }
    private sealed class Publisher(Action<ResultSource> publish) : TestStep { public override void Run()=>publish(Results); }
    private static ExpectedDevice EmptyDevice()
    {
        using var document = JsonDocument.Parse("{\"kind\":\"unit\"}"); return new(document.RootElement.Clone());
    }
    private static (TestPlan Plan, TestStep Step, DeviceInstrument Resource) Plan(string name, ExpectedDevice factory)
    {
        var type = typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + name)!;
        var step = (TestStep)Activator.CreateInstance(type)!; var property = type.GetProperty("Instrument")!;
        var resource = (DeviceInstrument)Activator.CreateInstance(property.PropertyType == typeof(DeviceInstrument) ? typeof(GenericDeviceInstrument) : property.PropertyType)!;
        resource.AttachDevice(new DriverRegistry([factory]).Open(new(new("opaque", "fixture"), new("Example", "Device"))), true);
        property.SetValue(step, resource); var plan = new TestPlan(); plan.ChildTestSteps.Add(step); return (plan, step, resource);
    }
    private sealed class TooLarge : IReadOnlyList<double>
    {
        public int Count => 1000001;
        public double this[int index] => throw new InvalidOperationException("Must refuse before reading oversized payload");
        public IEnumerator<double> GetEnumerator() => throw new InvalidOperationException("Must refuse before enumeration");
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
