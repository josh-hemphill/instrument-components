// This consumer references the reinstalled assemblies and three external NuGet DLLs.
using System.Reflection;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.OpenTap;
using InstrumentComponents.Runtime;
using InstrumentComponents.TestKit;
using OpenTap;
using Vendor = InstrumentComponents.Drivers.Keithley.Drivers;

static void Require(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}

Require(Environment.Version.Major == 8 && RuntimeInformation.ProcessArchitecture == Architecture.X64,
    "Expected .NET 8 x64");
Require(typeof(TestPlan).Assembly.GetName().Version == new Version(9, 32, 2, 0), "OpenTAP version");
Require(Path.GetFullPath(typeof(TestPlan).Assembly.Location) == Path.Combine(AppContext.BaseDirectory, "OpenTap.dll"), "Host path");
var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(args.Single()))!;
foreach (var (name, path) in expected)
{
    var assembly = Assembly.Load(new AssemblyName(name));
    Require(File.ReadAllBytes(assembly.Location).SequenceEqual(File.ReadAllBytes(path)), name);
    var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly.Location)));
    Console.WriteLine($"Verified {name} {digest} from {assembly.Location}");
}
var steps = typeof(DmmInstrument).Assembly.GetExportedTypes()
    .Where(t => !t.IsAbstract && typeof(TestStep).IsAssignableFrom(t)).ToArray();
Require(steps.Length == 199 && steps.Contains(typeof(OscilloscopePollSingleStep))
    && steps.Contains(typeof(OscilloscopeAbortAcquisitionStep))
    && steps.Contains(typeof(OscilloscopeConfigurePulseWidthTriggerStep)), "Step discovery");

InstrumentSettings.Current.Clear();
var meter = new DmmInstrument { Name = "ExternalDmm", VisaAddress = "scpi://fixture" };
InstrumentSettings.Current.Add(meter);
var plan = new TestPlan();
plan.ChildTestSteps.Add(new DmmMeasureScalarStep { Instrument = meter, LimitLow = 3, LimitHigh = 4 });
plan.Save("meter.TapPlan");
var settings = new TapSerializer().SerializeToString(InstrumentSettings.Current);
InstrumentSettings.Current.Clear();
using (var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(settings)))
    ComponentSettings.SetCurrent(stream);
var loaded = TestPlan.Load("meter.TapPlan");
var step = (DmmMeasureScalarStep)loaded.ChildTestSteps.Single();
var resource = (DmmInstrument)InstrumentSettings.Current.Single();
Require(ReferenceEquals(step.Instrument, resource) && resource.Name == "ExternalDmm" &&
    resource.VisaAddress == "scpi://fixture", "Saved binding");

var script = new Script([ScriptStep.Query(":MEAS:VOLT:DC?", "3.3"), ScriptStep.Close()]);
var registry = new DriverRegistry(Vendor.Factories(script));
var candidate = new DeviceCandidate(new("scpi", "fixture"), new("Keithley Instruments", "2000"));
Require(registry.Select(candidate).DriverId == "keithley.2000" && script.Opens == 0 &&
    script.Events.Count == 0, "Passive selection");
using var handle = registry.Open(candidate);
resource.AttachDevice(handle, ownsHandle: true);
var listener = new Scalars();
var run = loaded.Execute([listener]);
Require(run.Verdict == Verdict.Pass && !resource.IsConnected, "Plan verdict or disconnect");
Require(script.Opens == 1 && script.Closes == 1, "Session lifetime");
static void Traffic(IEnumerable<string> events) =>
    Require(events.SequenceEqual(new[] { "query::MEAS:VOLT:DC?", "close:" }), "Traffic");
Traffic(script.Events);
script.AssertComplete();
var result = listener.Tables.Single();
Require(result.Name == "Scalar" && result.Columns.Select(c => c.Name)
    .SequenceEqual(new[] { "Name", "Value", "Unit", "LimitLow", "LimitHigh" }), "Result schema");
static void Measurement(object[] values)
{
    Require(values.Length == 5 && values[0] is "VDC" && values[3] is 3d && values[4] is 4d, "Limits");
    Require(values[1] is 3.3d, "Value");
    Require(values[2] is "V", "Unit");
}
var row = result.Columns.Select(c => c.Data.Cast<object>().Single()).ToArray();
Measurement(row);

static void Reject(string reason, Action probe)
{
    try { probe(); }
    catch (InvalidDataException e) when (e.Message == reason)
    {
        Console.WriteLine($"REJECT {reason}");
        return;
    }
    throw new InvalidDataException($"Missing rejection for {reason}");
}

Reject("Traffic", () => Traffic(script.Events.Select(e => e.StartsWith("query:") ? "query:READ?" : e)));
Reject("Value", () => Measurement([row[0], 3.4d, row[2], row[3], row[4]]));
Reject("Unit", () => Measurement([row[0], row[1], "Unknown", row[3], row[4]]));
Console.WriteLine($"Runtime {Environment.Version} {RuntimeInformation.ProcessArchitecture} OpenTAP {typeof(TestPlan).Assembly.GetName().Version}");
Console.WriteLine("PASS installed plugin + keithley.2000 synthetic 3.3 V, one open/query/close");

sealed class Scalars : ResultListener
{
    public List<ResultTable> Tables { get; } = [];
    public override void OnResultPublished(Guid id, ResultTable table) => Tables.Add(table);
}
