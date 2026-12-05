using System.Globalization;
using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using OpenTap;
using CatalogUnit = InstrumentComponents.Drivers.Catalog.Unit;

namespace InstrumentComponents.OpenTap.Tests;

public sealed class ExtendedOperationOracleTests
{
    internal static JsonElement[] Cases()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(), "validation/neutral/extended-opentap-oracle.json")));
        using var procedure=JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(),"validation/neutral/procedure-opentap-oracle.json")));
        return document.RootElement.GetProperty("cases").EnumerateArray().Concat(procedure.RootElement.GetProperty("cases").EnumerateArray()).Select(r=>r.Clone()).ToArray();
    }
    [Fact]
    public void IndependentCasesJoinEveryAddedStepAndEverySdkOperationIsCovered()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(), "spec/opentap-operations.json")));
        var added = manifest.RootElement.GetProperty("operations").EnumerateArray().Where(o => o.GetProperty("id").GetString()!.StartsWith("extended_")||o.GetProperty("id").GetString()!.StartsWith("procedure_"));
        Assert.Equal(added.Select(o => o.GetProperty("stepTypeName").GetString()).Order(), Cases().Select(o => o.GetProperty("stepTypeName").GetString()).Order());
        var covered = OpenTapCatalog.StepTypes().SelectMany(GeneratedOperationCatalog.RequiredFor).ToHashSet();
        Assert.Equal(Enum.GetValues<CatalogOperation>().Order(), covered.Order());
        Assert.Equal(186, covered.Count);
        using var coverage=JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoPaths.Root(),"spec/opentap-guidance-coverage.json")));
        var rows=coverage.RootElement.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(Enum.GetValues<CatalogOperation>().Select(o=>o.ToString()).Order(),rows.Select(r=>r.GetProperty("operation").GetString()).Order());
        foreach(var row in rows)foreach(var mapped in row.GetProperty("steps").EnumerateArray()) {
            var type=typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap."+mapped.GetProperty("stepTypeName").GetString())!;
            Assert.NotNull(type);Assert.Contains(Enum.Parse<CatalogOperation>(row.GetProperty("operation").GetString()!),GeneratedOperationCatalog.RequiredFor(type));
            Assert.True(File.Exists(Path.Combine(RepoPaths.Root(),mapped.GetProperty("source").GetString()!)));
        }

    }
    [Theory]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public void NondefaultRequestsAndTypedResultsExecuteDirectlyAndSavedReloaded(bool roundTrip, bool native)
    {
        foreach (var row in Cases()) InstrumentSettingsScope.Run(() => Execute(row, roundTrip, native));
    }
    private static void Execute(JsonElement row, bool roundTrip, bool native)
    {
        var type = typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + row.GetProperty("stepTypeName").GetString())!;
        var step = (TestStep)Activator.CreateInstance(type)!;
        var property = type.GetProperty("Instrument")!;
        var resource = (DeviceInstrument)Activator.CreateInstance(property.PropertyType == typeof(DeviceInstrument) ? typeof(GenericDeviceInstrument) : property.PropertyType)!;
        resource.Name = type.Name; resource.VisaAddress = "opaque://extended"; resource.DriverId = "synthetic.extended";
        if(row.TryGetProperty("resource",out var expectedResource))Assert.Equal(expectedResource.GetString(),resource.GetType().Name);
        property.SetValue(step, resource);
        foreach (var setting in row.GetProperty("properties").EnumerateObject())
        {
            var member = type.GetProperty(setting.Name)!;
            Assert.NotNull(member);
            member.SetValue(step, ConvertProperty(setting.Value, member.PropertyType));
        }
        InstrumentSettings.Current.Add(resource);
        var plan = new TestPlan(); plan.ChildTestSteps.Add(step);
        var directory = Path.Combine(Path.GetTempPath(), "ic-extended-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (roundTrip)
            {
                Directory.CreateDirectory(directory); var path = Path.Combine(directory, "Case.TapPlan"); plan.Save(path);
                var settings = new TapSerializer().SerializeToString(InstrumentSettings.Current); InstrumentSettings.Current.Clear();
                using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(settings))) ComponentSettings.SetCurrent(stream);
                plan = TestPlan.Load(path); step = (TestStep)Assert.Single(plan.ChildTestSteps);
                var loaded = Assert.IsAssignableFrom<DeviceInstrument>(property.GetValue(step)); Assert.NotSame(resource, loaded); resource = loaded;
            }
            if(row.TryGetProperty("resource",out var loadedResource))Assert.Equal(loadedResource.GetString(),resource.GetType().Name);
            foreach (var setting in row.GetProperty("properties").EnumerateObject())
            {
                var member = type.GetProperty(setting.Name)!;
                Assert.Equal(ConvertProperty(setting.Value, member.PropertyType), member.GetValue(step));
            }
            var factory = new ExpectedDevice(row.GetProperty("result"));
            var registry = new DriverRegistry([factory]); var candidate = new DeviceCandidate(new("opaque", "fixture"), new("Example", "Device"));
            if (native) resource.AttachNativeDevice(registry.OpenNativeAsync(candidate).GetAwaiter().GetResult(), true);
            else resource.AttachDevice(registry.Open(candidate), true);
            var listener = new Tables(); var result = plan.Execute([listener]);
            Assert.True(result.Verdict == Verdict.Pass, type.Name + ": " + result.Verdict + " " + step.Error);
            var call = Assert.Single(factory.Calls);
            Assert.Equal(row.GetProperty("operation").GetString(), call.Operation.ToString());
            CompareArguments(row.GetProperty("arguments"), call);
            CheckResult(row.GetProperty("result"), listener.Values, call.Operation.ToString());
            if(listener.Values.Count>0){var metadata=listener.Values.Single().Parameters.ToDictionary(p=>p.Name,p=>p.Value);using var observedArguments=JsonDocument.Parse(metadata["RequestedArguments"].ToString()!);CompareArguments(observedArguments.RootElement, call);}
            Assert.Equal(1, factory.Opens); Assert.Equal(1, factory.Closes); Assert.False(resource.IsConnected);
            Console.WriteLine($"PASS extended-opentap:{type.Name}:{(roundTrip ? "loaded" : "direct")}:{(native ? "native" : "sync")}");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
    internal static object? ConvertProperty(JsonElement value, Type type)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsEnum) return Enum.Parse(type, value.GetString()!);
        if (type == typeof(string)) return value.GetString();
        if (type == typeof(bool)) return value.GetBoolean();
        return Convert.ChangeType(value.GetDouble(), type, CultureInfo.InvariantCulture);
    }
    private static void CompareArguments(JsonElement expected, CatalogRequest actual)
    {
        Assert.Equal(expected.EnumerateObject().Select(p => p.Name).Order(), actual.Arguments.Keys.Order());
        foreach (var pair in expected.EnumerateObject())
        {
            var argument = actual.Arguments[pair.Name]; var value = pair.Value;
            switch (value.ValueKind)
            {
                case JsonValueKind.Null: Assert.Equal(ArgumentKind.OptionalNumber, argument.Kind); Assert.Null(argument.Number); break;
                case JsonValueKind.True: case JsonValueKind.False: Assert.Equal(ArgumentKind.Boolean, argument.Kind); Assert.Equal(value.GetBoolean(), argument.Bool); break;
                case JsonValueKind.String: Assert.Equal(ArgumentKind.Symbol, argument.Kind); Assert.Equal(value.GetString(), argument.Token); break;
                case JsonValueKind.Array: Assert.Equal(ArgumentKind.ChannelSelection, argument.Kind); Assert.Equal(value.EnumerateArray().Select(v => v.GetUInt32()), argument.SelectionValue!.Channels); break;
                case JsonValueKind.Number:
                    if (argument.Kind == ArgumentKind.Channel) Assert.Equal(value.GetUInt32(), argument.ChannelValue);
                    else if (argument.Kind == ArgumentKind.Count) Assert.Equal(value.GetUInt32(), argument.CountValue);
                    else { Assert.True(argument.Kind is ArgumentKind.Number or ArgumentKind.OptionalNumber); Assert.Equal(value.GetDouble(), argument.Number); }
                    break;
                default: throw new InvalidOperationException("Unhandled independent oracle argument");
            }
        }
    }
    private static void CheckResult(JsonElement expected, List<ResultTable> tables, string operation)
    {
        var kind = expected.GetProperty("kind").GetString();
        if (kind == "unit") { Assert.Empty(tables); return; }
        var table = Assert.Single(tables); var columns = table.Columns.ToDictionary(c => c.Name, c => c.Data);
        var metadata = table.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Assert.Equal(kind=="spectrum_capture"?2:1, Convert.ToInt32(metadata["SchemaVersion"])); Assert.Equal(operation, metadata["Operation"]);
        Assert.True(Guid.TryParse(metadata["PublicationId"].ToString(), out _));
        Assert.Equal("synthetic.extended", metadata["SelectedDriverId"]);
        switch (kind)
        {
            case "quantity":
                Assert.Equal(TypedResults.QuantityTable, table.Name); Assert.Equal(expected.GetProperty("value").GetDouble(), columns["Value"].GetValue(0));
                Assert.Equal(expected.GetProperty("unit").GetString(), columns["Unit"].GetValue(0)); Assert.Equal("Valid", columns["Status"].GetValue(0)); break;
            case "count": Assert.Equal(TypedResults.CountTable, table.Name); Assert.IsType<uint[]>(columns["Count"]); Assert.Equal(expected.GetProperty("value").GetUInt32(), columns["Count"].GetValue(0)); break;
            case "boolean": Assert.Equal(TypedResults.BooleanTable, table.Name); Assert.Equal(expected.GetProperty("value").GetBoolean(), columns["Value"].GetValue(0)); break;
            case "amplitude":
                Assert.Equal(TypedResults.AmplitudeTable, table.Name); Assert.Equal(expected.GetProperty("value").GetDouble(), columns["ObservedValue"].GetValue(0)); Assert.Equal(expected.GetProperty("unit").GetString(), columns["AmplitudeUnit"].GetValue(0));
                Assert.Equal(false, metadata["MeasuredElectricalAccuracyClaim"]);
                if (operation == "FunctionGeneratorProgramAmplitude") { Assert.Equal(-13.75, metadata["RequestedValue"]); Assert.Equal(0.25, metadata["MaximumProgrammingError"]); }
                else { Assert.Equal("Unreported", metadata["RequestedValue"]); Assert.Equal("Unreported", metadata["MaximumProgrammingError"]); }
                break;
            case "waveform":
                Assert.Equal(TypedResults.WaveformTable, table.Name); Assert.Equal(new[] { 0.125, 0.25, 0.375 }, (double[])columns["TimeSeconds"]); Assert.Equal(new[] { 1.25, -2.5, 3.75 }, (double[])columns["VoltageVolts"]);
                Assert.Equal(2u, metadata["RequestedChannel"]); Assert.Equal("Samples", metadata["Representation"]); Assert.Equal("Unreported", metadata["AcquisitionMode"]); Assert.Equal("Unreported", metadata["ProbeFactor"]); Assert.Equal("Unreported", metadata["ProviderAcquisitionId"]); break;
            case "spectrum_time_trace":
                Assert.Equal(TypedResults.SpectrumTimeTable,table.Name);Assert.Equal(Numbers(expected,"times"),(double[])columns["NominalTimeSeconds"]);Assert.Equal(Numbers(expected,"amplitudes"),(double[])columns["Amplitude"]);
                Assert.False(columns.ContainsKey("NominalFrequencyHz"));Assert.Equal(expected.GetProperty("timeBasis").GetString(),metadata["TimeBasis"]);Assert.Equal(expected.GetProperty("carrier").GetDouble(),metadata["CarrierFrequencyHz"]);Assert.Equal(expected.GetProperty("reportedSweepTime").GetDouble(),metadata["ReportedSweepTimeSeconds"]);Assert.Equal(expected.GetProperty("binDuration").GetDouble(),metadata["BinDurationSeconds"]);Assert.Equal(expected.GetProperty("amplitudeUnit").GetString()=="Dbm"?"dBm":"dBV",metadata["AmplitudeUnit"]);Assert.Equal(OptionalMetadata(expected,"inputImpedance"),metadata["InputImpedanceOhms"]);Assert.Equal(OptionalMetadata(expected,"calibrationImpedance"),metadata["DbmCalibrationImpedanceOhms"]);Assert.Equal(expected.GetProperty("rbw").GetDouble(),metadata["ResolutionBandwidthHz"]);Assert.Equal(OptionalMetadata(expected,"vbw"),metadata["VideoBandwidthHz"]);Assert.Equal(expected.GetProperty("filterEnabled").ValueKind==JsonValueKind.Null?"Unreported":(object)expected.GetProperty("filterEnabled").GetBoolean(),metadata["VideoFilterEnabled"]);Assert.Equal(expected.GetProperty("reference").GetDouble(),metadata["ReferenceLevel"]);Assert.Equal(expected.GetProperty("dbPerDivision").GetDouble(),metadata["DbPerDivision"]);Assert.Equal(false,metadata["SampleAccurateTimingClaim"]);break;
            case "spectrum_capture":
                Assert.Equal(TypedResults.SpectrumCaptureTable, table.Name);
                Assert.Equal(new[]{100.0,200.0},(double[])columns["NominalFrequencyHz"]);
                Assert.Equal(new[]{-42.75,-37.25},(double[])columns["Amplitude"]);
                Assert.Equal("dBV",metadata["AmplitudeUnit"]);Assert.Equal(-10.0,metadata["ReferenceLevel"]);
                Assert.Equal(1002.0,metadata["ReportedSweepTimeSeconds"]);Assert.Equal("Unreported",metadata["DbmCalibrationImpedanceOhms"]);
                Assert.DoesNotContain("AmplitudeDbm",columns.Keys);Assert.DoesNotContain("ReferenceLevelDbm",metadata.Keys);break;
            case "spectrum":
                Assert.Equal(TypedResults.SpectrumTable, table.Name); Assert.Equal(new[] { 100.0, 200.0 }, (double[])columns["NominalFrequencyHz"]); Assert.Equal(new[] { -42.75, -37.25 }, (double[])columns["AmplitudeDbm"]);
                Assert.Equal("PointSamples", metadata["Representation"]); Assert.Equal(100.0, metadata["StartFrequencyHz"]); Assert.Equal(200.0, metadata["StopFrequencyHz"]); Assert.Equal(10.0, metadata["ResolutionBandwidthHz"]); Assert.Equal(20.0, metadata["VideoBandwidthHz"]); Assert.Equal(-10.0, metadata["ReferenceLevelDbm"]); Assert.Equal(5.0, metadata["DbPerDivision"]); Assert.Equal(50.0, metadata["InputImpedanceOhms"]); Assert.Equal(50.0, metadata["DbmCalibrationImpedanceOhms"]); Assert.Equal("Unreported", metadata["BinWidthHz"]); break;
            default: throw new InvalidOperationException("Unhandled expected result");
        }
    }
    private static double[] Numbers(JsonElement value,string name)=>value.GetProperty(name).EnumerateArray().Select(v=>v.GetDouble()).ToArray();
    private static double? OptionalNumber(JsonElement value,string name)=>value.GetProperty(name).ValueKind==JsonValueKind.Null?null:value.GetProperty(name).GetDouble();
    private static object OptionalMetadata(JsonElement value,string name)=>OptionalNumber(value,name)is {} n?n:"Unreported";
    private static SpectrumTimeTrace TimeTrace(JsonElement value)=>new(Numbers(value,"times"),Numbers(value,"amplitudes"),value.GetProperty("carrier").GetDouble(),Enum.Parse<SpectrumTimeBasis>(value.GetProperty("timeBasis").GetString()!),value.GetProperty("rbw").GetDouble(),OptionalNumber(value,"vbw"),value.GetProperty("filterEnabled").ValueKind==JsonValueKind.Null?null:value.GetProperty("filterEnabled").GetBoolean(),value.GetProperty("reference").GetDouble(),value.GetProperty("dbPerDivision").GetDouble(),Enum.Parse<SpectrumAmplitudeUnit>(value.GetProperty("amplitudeUnit").GetString()!),SpectrumRepresentation.PeakBins,value.GetProperty("binDuration").GetDouble(),OptionalNumber(value,"inputImpedance"),OptionalNumber(value,"calibrationImpedance"),value.GetProperty("reportedSweepTime").GetDouble());
    internal sealed class Tables : ResultListener
    {
        internal readonly List<ResultTable> Values = [];
        public override void OnResultPublished(Guid stepRunId, ResultTable result) => Values.Add(result);
    }
    internal sealed class ExpectedDevice(JsonElement expected) : IDriverFactory
    {
        internal readonly List<CatalogRequest> Calls = [];
        internal int Opens, Closes;
        internal IReadOnlySet<Operation> Supported = Enum.GetValues<CatalogOperation>().Select(o => o.Runtime()).ToHashSet();
        internal Func<CatalogRequest, CatalogReply>? Override;
        internal Func<CatalogRequest, CancellationToken, ValueTask<CatalogReply>>? NativeOverride;
        public IReadOnlySet<ExecutionMode> ExecutionModes => new HashSet<ExecutionMode> { ExecutionMode.Sync, ExecutionMode.NativeAsync };
        public DriverDescriptor Descriptor => new("synthetic.extended", 1, [new ExactIdentityRule("opaque", "Example", "Device")], Supported);
        public IDeviceBackend Open(DriverOpenContext context) { Opens++; return new Backend(this); }
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context, CancellationToken token = default) { token.ThrowIfCancellationRequested(); Opens++; return ValueTask.FromResult<IAsyncDeviceBackend>(new Backend(this)); }
        internal CatalogReply Reply(CatalogRequest request) => Override?.Invoke(request) ?? expected.GetProperty("kind").GetString() switch
        {
            "unit" => new CatalogReply.Empty(),
            "quantity" => new CatalogReply.Numeric(new(expected.GetProperty("value").GetDouble(), Enum.Parse<CatalogUnit>(expected.GetProperty("unit").GetString()!))),
            "count" => new CatalogReply.Count(expected.GetProperty("value").GetUInt32()),
            "boolean" => new CatalogReply.State(expected.GetProperty("value").GetBoolean()),
            "amplitude" => new CatalogReply.Amplitude(new(expected.GetProperty("value").GetDouble(), Enum.Parse<AmplitudeUnit>(expected.GetProperty("unit").GetString()!))),
            "waveform" => new CatalogReply.Waveform(new([0.125, 0.25, 0.375], [1.25, -2.5, 3.75], WaveformRepresentation.Samples)),
            "spectrum_time_trace" => new CatalogReply.TimeTrace(TimeTrace(expected)),
            "spectrum_capture" => new CatalogReply.Capture(new([100,200],[-42.75,-37.25],100,200,10,20,null,-10,5,InputImpedanceOhms:50,AmplitudeUnit:SpectrumAmplitudeUnit.Dbv,ReportedSweepTimeSeconds:1002)),
            "spectrum" => new CatalogReply.Spectrum(new([100, 200], [-42.75, -37.25], 100, 200, 10, 20, null, -10, 5, InputImpedanceOhms: 50, DbmCalibrationImpedanceOhms: 50)),
            _ => throw new InvalidOperationException("Independent reply is missing"),
        };
        private sealed class Backend(ExpectedDevice owner) : IDeviceBackend, ICatalogBackend, IAsyncDeviceBackend, IAsyncCatalogBackend
        {
            public IReadOnlySet<Operation> Operations => owner.Supported;
            public ICatalogBackend Catalog => this;
            IAsyncCatalogBackend IAsyncDeviceBackend.Catalog => this;
            public CatalogReply Invoke(CatalogRequest request) { owner.Calls.Add(request); return owner.Reply(request); }
            public async ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken token = default)
            {
                owner.Calls.Add(request);
                return owner.NativeOverride is {} action ? await action(request, token) : owner.Reply(request);
            }
            public void Dispose() => owner.Closes++;
        }
    }
}
