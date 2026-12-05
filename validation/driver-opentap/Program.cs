using System.Globalization;
using System.Reflection;
using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.TestKit;
using OpenTap;

// Package-only composition proof. Factories and manufacturer-derived tapes are
// supplied by the external repository. This host never synthesizes a reply.
internal static class Program
{
    static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    sealed class Tables : ResultListener
    {
        internal readonly List<ResultTable> Values = [];
        public override void OnResultPublished(Guid id, ResultTable value) => Values.Add(value);
    }
    sealed class Provider(DriverRegistry registry, DeviceCandidate candidate) : IOpenTapDeviceProvider
    {
        internal int Opens;
        public DeviceHandle Open(string address, TimeSpan timeout, DriverSelection selection)
        {
            Require(address == "fixture://external" && timeout == TimeSpan.FromMilliseconds(3700), "Saved host settings changed");
            Opens++;
            return registry.Open(candidate, selection);
        }
    }
    static object? Property(Argument value, Type type)
    {
        if (value.Kind == ArgumentKind.ChannelSelection) return string.Join(",", value.SelectionValue!.Channels);
        if (value.Kind == ArgumentKind.Symbol) return Enum.Parse(type, value.Token!);
        if (value.Kind == ArgumentKind.Boolean) return value.Bool;
        if (value.Kind == ArgumentKind.Count) return value.CountValue;
        if (value.Kind == ArgumentKind.Channel) return value.ChannelValue;
        return value.Number is {} n ? Convert.ChangeType(n, Nullable.GetUnderlyingType(type) ?? type, CultureInfo.InvariantCulture) : null;
    }
    static object Optional(double? value) => value is {} n ? n : "Unreported";
    static void CheckResult(CatalogReply expected, ResultTable? table, string id)
    {
        if (expected is CatalogReply.Empty) { Require(table is null, id + " unexpected result"); return; }
        Require(table is not null, id + " missing result");
        var columns = table!.Columns.ToDictionary(c => c.Name, c => c.Data);
        var metadata = table.Parameters.ToDictionary(p => p.Name, p => p.Value);
        Require(Convert.ToInt32(metadata["SchemaVersion"], CultureInfo.InvariantCulture)==1 && Guid.TryParse(metadata["PublicationId"].ToString(),out _), "Invalid publication/schema identity");
        Require(metadata["SelectedDriverId"].ToString() == id.Split('|')[0], "Actual factory identity lost");
        switch (expected)
        {
            case CatalogReply.Numeric value:
                Require(table.Name==TypedResults.QuantityTable && columns["Status"].GetValue(0)!.ToString()==value.Value.Status.ToString(), id+" quantity schema/status");
                Require((double)columns["Value"].GetValue(0)! == value.Value.Value && columns["Unit"].GetValue(0)!.ToString() == value.Value.Unit.ToString(), id + " quantity");
                break;
            case CatalogReply.State value:
                Require(table.Name==TypedResults.BooleanTable, id+" Boolean schema");
                Require((bool)columns["Value"].GetValue(0)! == value.Value, id + " Boolean (including false)");
                break;
            case CatalogReply.Count value:
                Require(table.Name==TypedResults.CountTable, id+" count schema");
                Require((uint)columns["Count"].GetValue(0)! == value.Value, id + " count");
                break;
            case CatalogReply.TimeTrace value:
                Require(table.Name == "InstrumentComponents.SpectrumTime.v1" && !columns.ContainsKey("NominalFrequencyHz"), id + " time-axis schema");
                Require(((double[])columns["NominalTimeSeconds"]).SequenceEqual(value.Value.NominalTimeS) && ((double[])columns["Amplitude"]).SequenceEqual(value.Value.Amplitudes), id + " all nominal bins");
                Require(metadata["AmplitudeUnit"].ToString() == (value.Value.AmplitudeUnit == SpectrumAmplitudeUnit.Dbv ? "dBV" : "dBm") && metadata["TimeBasis"].ToString() == value.Value.TimeBasis.ToString(), id + " units/basis");
                Require(metadata["InputImpedanceOhms"].ToString() == (value.Value.InputImpedanceOhms?.ToString(CultureInfo.InvariantCulture) ?? "Unreported") && metadata["DbmCalibrationImpedanceOhms"].ToString() == (value.Value.DbmCalibrationImpedanceOhms?.ToString(CultureInfo.InvariantCulture) ?? "Unreported"), id + " absent impedance metadata");
                Require(Equals(metadata["CarrierFrequencyHz"], value.Value.CarrierHz) && Equals(metadata["ReportedSweepTimeSeconds"], value.Value.ReportedSweepTimeSeconds) && Equals(metadata["BinDurationSeconds"], value.Value.BinDurationS), id + " observed sweep metadata");
                Require(Equals(metadata["ResolutionBandwidthHz"], value.Value.ResolutionBandwidthHz) && Equals(metadata["VideoBandwidthHz"], Optional(value.Value.VideoBandwidthHz)) && Equals(metadata["VideoFilterEnabled"], value.Value.VideoFilterEnabled is {} filter ? filter : "Unreported"), id + " filter metadata");
                Require(Equals(metadata["ReferenceLevel"], value.Value.ReferenceLevel) && Equals(metadata["DbPerDivision"], value.Value.DbPerDivision), id + " vertical metadata");
                Require(Equals(metadata["SampleAccurateTimingClaim"], false), id + " fabricated timing claim");
                break;
            case CatalogReply.Waveform value:
                var samples = value.Value.Representation == WaveformRepresentation.Samples;
                Require(table.Name == (samples ? TypedResults.WaveformTable : TypedResults.EnvelopeTable), id + " waveform schema");
                var time = (double[])columns[samples ? "TimeSeconds" : "IntervalStartSeconds"];
                var volts = samples ? (double[])columns["VoltageVolts"] : ((double[])columns["MinVoltageVolts"]).Zip((double[])columns["MaxVoltageVolts"]).SelectMany(p => new[] {p.First, p.Second}).ToArray();
                Require(time.Zip(value.Value.TimeS).All(p => Math.Abs(p.First-p.Second) <= 1e-18) && time.Length == value.Value.TimeS.Count, id + " all calibrated times");
                Require(volts.Zip(value.Value.Volts).All(p => Math.Abs(p.First-p.Second) <= 1e-12) && volts.Length == value.Value.Volts.Count, id + " all calibrated volts");
                if (!samples) Require(((double[])columns["DurationSeconds"]).Length == time.Length && ((double[])columns["DurationSeconds"]).All(d => d == value.Value.EnvelopeBinDurationS), id + " envelope durations");
                Require(metadata["Representation"].ToString() == value.Value.Representation.ToString(), id + " waveform representation");
                Require(Equals(metadata["AcquisitionMode"], "Unreported") && Equals(metadata["ProbeFactor"], "Unreported") && Equals(metadata["ProviderAcquisitionId"], "Unreported"), id + " unreported metadata became a claim");
                break;
            default: throw new InvalidOperationException("Unqualified host result kind: " + expected);
        }
    }
    static void DeniedCapability(IReadOnlyDictionary<string, JsonElement> operations)
    {
        using var input = JsonDocument.Parse(File.ReadAllText("denied-capability.json"));
        var row = input.RootElement; var id = row.GetProperty("caseId").GetString()!;
        var operation = Enum.Parse<CatalogOperation>(row.GetProperty("operation").GetString()!);
        foreach (var native in new[] {false,true})
        {
            var endpoint = new Endpoint("scpi", "procedure-fixture");
            // No exclusive ownership, raw-message framing, status or clear claims.
            var script = new Script([ScriptStep.Close()], new(65536, BoundedQueries:true));
            var registry = new DriverRegistry([ProcedureProof.Factory(id, endpoint, script)]);
            var selected = new DriverSelection(DriverId:id.Split('|')[0]); var candidate = new DeviceCandidate(endpoint, new());
            var model = operations[operation.ToString()];
            var resource = (DeviceInstrument)Activator.CreateInstance(typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + model.GetProperty("instrumentType").GetString())!)!;
            resource.Name="Denied actual host"; resource.DriverId=selected.DriverId!; resource.VisaAddress="fixture://denied";
            var type = typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + model.GetProperty("stepTypeName").GetString())!;
            var step = (TestStep)Activator.CreateInstance(type)!; type.GetProperty("Instrument")!.SetValue(step, resource);
            foreach(var setting in row.GetProperty("settings").EnumerateObject())
            {
                var property=type.GetProperty(setting.Name)!;
                property.SetValue(step, property.PropertyType==typeof(bool) ? setting.Value.GetBoolean() : Convert.ChangeType(setting.Value.GetDouble(), property.PropertyType, CultureInfo.InvariantCulture));
            }
            var directory=Path.Combine(Path.GetTempPath(),"ic-denied-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
            try
            {
                InstrumentSettings.Current.Clear(); InstrumentSettings.Current.Add(resource);
                var plan=new TestPlan(); plan.ChildTestSteps.Add(step); var path=Path.Combine(directory,"Denied.TapPlan"); plan.Save(path);
                var settings=new TapSerializer().SerializeToString(InstrumentSettings.Current); InstrumentSettings.Current.Clear();
                using(var stream=new MemoryStream(System.Text.Encoding.UTF8.GetBytes(settings))) ComponentSettings.SetCurrent(stream);
                plan=TestPlan.Load(path); resource=(DeviceInstrument)type.GetProperty("Instrument")!.GetValue(plan.ChildTestSteps[0])!;
                if(native) resource.AttachNativeDevice(registry.OpenNativeAsync(candidate,selected).GetAwaiter().GetResult(),true);
                else resource.AttachDevice(registry.Open(candidate,selected),true);
                Require(resource.CapabilitiesKnown && resource.SelectedDriverId==selected.DriverId && !resource.SupportsOperation(operation),"Actual host did not establish the expected denied capability");
                var tables=new Tables(); var run=plan.Execute([tables]);
                Require(run.Verdict==Verdict.Error && tables.Values.Count==0, "Denied loaded plan ran or published");
            }
            finally {resource.Close(); InstrumentSettings.Current.Clear(); Directory.Delete(directory,true);}
            script.AssertComplete();
            Require(script.Events.Count==1 && script.Events[0].StartsWith("close",StringComparison.Ordinal), "Denied plan transferred I/O");
            Console.WriteLine($"PASS adoption-denied:loaded:{operation}:{(native?"native":"sync")}:no-io:no-result");
        }
    }
    static void Main()
    {
        Require(Environment.Version.Major == int.Parse(Environment.GetEnvironmentVariable("ADOPTION_EXPECT_RUNTIME_MAJOR")!, CultureInfo.InvariantCulture), "Unexpected managed runtime");
        using var manifest = JsonDocument.Parse(File.ReadAllText("opentap-operations.json"));
        using var intermediate = JsonDocument.Parse(File.ReadAllText("intermediate-results.json"));
        var operations = manifest.RootElement.GetProperty("operations").EnumerateArray().Where(o => o.TryGetProperty("invoke", out var i) && i.TryGetProperty("operationId", out _)).GroupBy(o => o.GetProperty("invoke").GetProperty("operationId").GetString()!).ToDictionary(g => g.Key, g => (g.Key=="DmmRead" ? g.Single(o=>o.GetProperty("stepTypeName").GetString()=="DmmReadQuantityStep") : g.Last()).Clone());
        var selected = JsonSerializer.Deserialize<string[]>(File.ReadAllText("selected-cases.json"))!;
        var cases = ProcedureDrivers.GeneratedCases.Create().Where(c => selected.Contains(c.Id)).ToArray();
        Require(cases.Length == selected.Length && selected.Distinct().Count() == selected.Length, "Missing/duplicate selected procedure");
        var count = 0;
        foreach (var loaded in new[] { false, true }) foreach (var native in new[] { false, true }) foreach (var test in cases)
        {
            Require(test.ExpectedError is null && test.Expected is not null, "Adoption selection needs a successful final result");
            InstrumentSettings.Current.Clear();
            var directory = Path.Combine(Path.GetTempPath(), "ic-adoption-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            var id = test.Id.Split('|')[0];
            var endpoint = new Endpoint(id.Contains("hp5334", StringComparison.Ordinal) || id.Contains("hp3585", StringComparison.Ordinal) ? "hpib" : "scpi", "procedure-fixture");
            var script = new Script(test.Script, new(65536, EndOfMessage:true, RawMessages:true, StatusByte:true, AddressedClear:true, BoundedQueries:true, ExclusiveSession:true));
            var board = new BusCoordinator(); var key = new BusKey("adoption", 0); board.RegisterBus(key);
            BusBinding[] routes = [new(endpoint, key, new(1))];
            var registry = new DriverRegistry([ProcedureProof.Factory(test.Id, endpoint, script, new CoordinatedConnector(script, board, routes), new CoordinatedAsyncConnector(script, board, routes))]);
            var candidate = new DeviceCandidate(endpoint, new());
            var provider = new Provider(registry, candidate);
            var plan = new TestPlan(); DeviceInstrument? resource = null;
            NativeDeviceHandle? handle = null;
            try
            {
                // Choose the most specific resource before adding Common steps.
                var kind = test.Calls.Select(c => operations[c.Operation.ToString()].GetProperty("instrumentType").GetString()!).First(t => t != nameof(DeviceInstrument));
                resource = (DeviceInstrument)Activator.CreateInstance(typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + kind)!)!;
                resource.Name = "External packaged driver"; resource.DriverId = id; resource.VisaAddress = "fixture://external"; resource.IoTimeoutMilliseconds = 3700;
                InstrumentSettings.Current.Add(resource);
                foreach (var call in test.Calls)
                {
                    var operation = operations[call.Operation.ToString()];
                    var type = typeof(DeviceInstrument).Assembly.GetType("InstrumentComponents.OpenTap." + operation.GetProperty("stepTypeName").GetString())!;
                    var step = (TestStep)Activator.CreateInstance(type)!;
                    type.GetProperty("Instrument")!.SetValue(step, resource);
                    foreach (var argument in call.Arguments)
                    {
                        var property = type.GetProperty(argument.Key.Replace("_", "", StringComparison.Ordinal), BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!;
                        Require(property is not null, call.Operation + " missing setting " + argument.Key);
                        property!.SetValue(step, Property(argument.Value, property.PropertyType));
                    }
                    plan.ChildTestSteps.Add(step);
                }
                if (loaded)
                {
                    var path = Path.Combine(directory, "Procedure.TapPlan"); plan.Save(path);
                    var settings = new TapSerializer().SerializeToString(InstrumentSettings.Current); InstrumentSettings.Current.Clear();
                    using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(settings))) ComponentSettings.SetCurrent(stream);
                    plan = TestPlan.Load(path);
                    var restored = (DeviceInstrument)plan.ChildTestSteps[0].GetType().GetProperty("Instrument")!.GetValue(plan.ChildTestSteps[0])!;
                    Require(!ReferenceEquals(resource, restored), "Plan reused unserialized resource"); resource = restored;
                    Require(resource.DriverId == id && resource.IoTimeoutMilliseconds == 3700, "Resource settings did not survive reload");
                }
                Require(plan.ChildTestSteps.Count == test.Calls.Count, "Saved plan child count changed");
                foreach (var (step, call) in plan.ChildTestSteps.Zip(test.Calls))
                {
                    Require(ReferenceEquals(resource, step.GetType().GetProperty("Instrument")!.GetValue(step)), "Saved shared resource binding split");
                    foreach (var argument in call.Arguments)
                    {
                        var property = step.GetType().GetProperty(argument.Key.Replace("_", "", StringComparison.Ordinal), BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase)!;
                        Require(Equals(property.GetValue(step), Property(argument.Value, property.PropertyType)), test.Id + " saved request setting " + argument.Key);
                    }
                }
                if (native) { handle = registry.OpenNativeAsync(candidate, new(DriverId:id)).GetAwaiter().GetResult(); resource.AttachNativeDevice(handle, ownsHandle:true); }
                else OpenTapDevices.Provider = provider;
                var tables = new Tables(); var run = plan.Execute([tables]);
                Require(run.Verdict == Verdict.Pass, test.Id + " plan verdict " + run.Verdict + " " + string.Join(";", plan.ChildTestSteps.Select(s => s.Error)));
                var publications = test.Calls.Select((call, index) => (call, index)).Where(p => operations[p.call.Operation.ToString()].GetProperty("publish").GetProperty("mode").GetString() != "none").ToArray();
                Require(tables.Values.Count == publications.Length, test.Id + " missing/extra result table");
                foreach (var (publication, table) in publications.Zip(tables.Values))
                {
                    var (call, index) = publication;
                    var metadata = table.Parameters.ToDictionary(p => p.Name, p => p.Value);
                    Require(metadata["Operation"].ToString() == call.Operation.ToString(), test.Id + " result order/operation");
                    using var arguments=JsonDocument.Parse(metadata["RequestedArguments"].ToString()!);
                    Require(arguments.RootElement.EnumerateObject().Count()==call.Arguments.Count,"Requested argument count changed");
                    foreach(var pair in call.Arguments)
                    {
                        var actual=arguments.RootElement.GetProperty(pair.Key); var declared=pair.Value;
                        var valid=declared.Kind switch {
                            ArgumentKind.Number or ArgumentKind.OptionalNumber=>declared.Number is {} n ? actual.GetDouble()==n : actual.ValueKind==JsonValueKind.Null,
                            ArgumentKind.Boolean=>actual.GetBoolean()==declared.Bool,
                            ArgumentKind.Symbol=>actual.GetString()==declared.Token,
                            ArgumentKind.Channel=>actual.GetUInt32()==declared.ChannelValue,
                            ArgumentKind.Count=>actual.GetUInt32()==declared.CountValue,
                            ArgumentKind.ChannelSelection=>actual.EnumerateArray().Select(v=>v.GetUInt32()).SequenceEqual(declared.SelectionValue!.Channels),
                            _=>false
                        };
                        Require(valid,test.Id+" published requested argument "+pair.Key);
                    }
                    CatalogReply expected = test.Expected!;
                    if (index != test.Calls.Count - 1)
                    {
                        var row = intermediate.RootElement.GetProperty(test.Id).GetProperty(index.ToString(CultureInfo.InvariantCulture));
                        expected = row.GetProperty("kind").GetString() switch {
                            "quantity" => new CatalogReply.Numeric(new(row.GetProperty("value").GetDouble(), Enum.Parse<InstrumentComponents.Drivers.Catalog.Unit>(row.GetProperty("unit").GetString()!))),
                            "count" => new CatalogReply.Count(row.GetProperty("value").GetUInt32()),
                            _ => throw new InvalidOperationException("Missing independent intermediate result")
                        };
                    }
                    CheckResult(expected, table, test.Id);
                }
                Require(!resource.IsConnected && (native || provider.Opens == 1), "Resource lifecycle/host provider bypass");
                Require(!board.Snapshot(key).Active && board.Snapshot(key).Pending == 0, "Board admission leaked");
                script.AssertComplete();
                Console.WriteLine($"PASS adoption:{test.Id}:{(loaded ? "loaded" : "direct")}:{(native ? "native" : "sync-provider")}"); count++;
            }
            finally { resource?.Close(); if(handle is not null) handle.CloseAsync().GetAwaiter().GetResult(); OpenTapDevices.Provider = null; Directory.Delete(directory, true); }
        }
        DeniedCapability(operations);
        typeof(Program).Assembly.GetType("AdoptionExtensions")?.GetMethod("Run", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
        var receipt = Environment.GetEnvironmentVariable("ADOPTION_RECEIPT");
        if (receipt is not null) File.WriteAllText(receipt, JsonSerializer.Serialize(new {
            runtime = Environment.Version.ToString(), openTap = typeof(TestPlan).Assembly.GetName().Version!.ToString(),
            architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(), scenarios=count,
            loadedAssemblies=AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic && File.Exists(a.Location)).OrderBy(a => a.FullName).Select(a => new { identity=a.FullName,sha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a.Location))).ToLowerInvariant() }).ToArray()
        }));
        Console.WriteLine("PASS package-only real-factory OpenTAP adoption scenarios: " + count);
    }
}
