using System.Text.Json;
using System.Xml.Linq;
using InstrumentComponents.OpenTap;
using OpenTap;

#if LEGACY
const string Stage = "legacy";
const int Count = 74;
#else
const string Stage = "preview";
const int Count = 196;
#endif
var engine = typeof(TestPlan).Assembly.GetName().Version!;
Require(Environment.Version.Major == 8 && (engine.Major, engine.Minor, engine.Build) == (9, 32, 2), "runtime");
var plugin = typeof(DmmInstrument).Assembly;
Require(File.ReadAllBytes(plugin.Location).SequenceEqual(File.ReadAllBytes(args.Single())), "loaded plugin bytes");
var types = plugin.GetExportedTypes().Where(t => !t.IsAbstract).ToArray();
var steps = types.Where(t => typeof(TestStep).IsAssignableFrom(t)).ToDictionary(t => t.Name);
var bindings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText("bindings.json"))!;
Require(types.Count(t => typeof(Instrument).IsAssignableFrom(t)) == (Stage == "legacy" ? 8 : 13) && steps.Count == Count && bindings.Keys.All(steps.ContainsKey), "step inventory");
Console.WriteLine($"{Stage} .NET {Environment.Version} OpenTAP {engine} steps={steps.Count}");

static void Require(bool ok, string reason)
{
    if (!ok) throw new InvalidDataException(reason);
}

static void Reject(Action probe, string reason)
{
    try { probe(); }
    catch (InvalidDataException e) when (e.Message == reason)
    {
        Console.WriteLine($"REJECT {reason}");
        return;
    }
    throw new InvalidDataException($"Missing rejection for {reason}");
}

var analyzer = new Dictionary<string, double>
{
    ["SpectrumAnalyzerSetCenterFrequencyStep"] = 1e9,
    ["SpectrumAnalyzerSetSpanStep"] = 1e6,
    ["SpectrumAnalyzerSetRbwStep"] = 1e3,
    ["SpectrumAnalyzerSetVbwStep"] = 1e3
};
string[] cases = ["pass", "fail", "temperature"];
InstrumentSettings.Current.Clear();
#if LEGACY
Directory.CreateDirectory("input");
foreach (var type in types.Where(t => typeof(Instrument).IsAssignableFrom(t)))
{
    var resource = (InstrumentComponents.OpenTap.ScpiInstrument)Activator.CreateInstance(type)!;
    resource.Name = type.Name;
    resource.VisaAddress = "mock://" + type.Name;
    resource.IoTimeoutMilliseconds = 1234;
    InstrumentSettings.Current.Add(resource);
}
File.WriteAllText("input/settings.xml", new TapSerializer().SerializeToString(InstrumentSettings.Current));
var inventory = new TestPlan();
foreach (var (name, resource) in bindings)
{
    var type = steps[name];
    var step = (TestStep)Activator.CreateInstance(type)!;
    type.GetProperty("Instrument")!.SetValue(step, InstrumentSettings.Current.Single(i => i.Name == resource));
    if (analyzer.ContainsKey(name)) type.GetProperty("Hertz")!.SetValue(step, 4321d);
    inventory.ChildTestSteps.Add(step);
}
inventory.Save("input/all.TapPlan");
var omitted = XDocument.Load("input/all.TapPlan");
var fields = omitted.Descendants("Hertz").Where(e => analyzer.ContainsKey(
    ((string)e.Parent!.Attribute("type")!).Split('.').Last())).ToArray();
Require(fields.Length == 4, "analyzer inventory");
fields.Remove();
omitted.Save("input/omitted.TapPlan");
foreach (var name in cases)
{
    var meter = InstrumentSettings.Current.OfType<DmmInstrument>().Single();
    var plan = new TestPlan();
    if (name == "temperature")
        plan.ChildTestSteps.Add(new DmmMeasureTemperatureStep { Instrument = meter, LimitLow = 1, LimitHigh = 2 });
    else
        plan.ChildTestSteps.Add(new DmmMeasureScalarStep { Instrument = meter, MetricName = "Pilot",
            LimitLow = 1, LimitHigh = name == "pass" ? 2 : 1.1 });
    plan.Save($"input/{name}.TapPlan");
}
#endif

void Restore()
{
    InstrumentSettings.Current.Clear();
    using var file = File.OpenRead("input/settings.xml");
    ComponentSettings.SetCurrent(file);
    Require(InstrumentSettings.Current.Count == 8, "resource count");
    foreach (var resource in InstrumentSettings.Current)
    {
        var type = resource.GetType();
        Require(type.Name == resource.Name &&
            (string?)type.GetProperty("VisaAddress")!.GetValue(resource) == "mock://" + type.Name &&
            (int)type.GetProperty("IoTimeoutMilliseconds")!.GetValue(resource)! == 1234, "resource settings");
    }
}

static void Binding(ITestStep step, object resource) =>
    Require(ReferenceEquals(step.GetType().GetProperty("Instrument")!.GetValue(step), resource), "resource binding");

foreach (var variant in new[] { "all", "omitted" })
{
    var original = $"input/{variant}.TapPlan";
    var xml = XDocument.Load(original);
    foreach (var name in analyzer.Keys)
    {
        var element = xml.Descendants("TestStep").Single(e =>
            (string?)e.Attribute("type") == "InstrumentComponents.OpenTap." + name);
        Require(variant == "all" ? (double?)element.Element("Hertz") == 4321 :
            !element.Elements("Hertz").Any(), "explicit or omitted Hertz");
    }
    var ids = xml.Descendants("TestStep").Select(x => Guid.Parse((string)x.Attribute("Id")!)).ToArray();
    Require(ids.Distinct().Count() == 74, "step ids");
    foreach (var path in new[] { original, "resaved.TapPlan" })
    {
        Restore();
        var plan = TestPlan.Load(path);
        Require(plan.ChildTestSteps.Count == 74, "step count");
        int index = 0;
        foreach (var (name, resource) in bindings)
        {
            var step = plan.ChildTestSteps[index];
            Require(step.GetType() == steps[name] && step.Id == ids[index++], "step order or id");
            Binding(step, InstrumentSettings.Current.Single(i => i.Name == resource));
            if (analyzer.TryGetValue(name, out var hz))
            {
                var expected = variant == "all" ? 4321d : Stage == "legacy" ? 0 : hz;
                Require((double)steps[name].GetProperty("Hertz")!.GetValue(step)! == expected, name);
            }
        }
        if (path == original)
        {
            plan.Save("resaved.TapPlan");
            if (variant == "all")
                Require(File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes("resaved.TapPlan")), "plan XML");
        }
    }
    Console.WriteLine($"PASS {variant} 74 steps, 8 resources, two loads");
}

static void Validate(Row row, Verdict actual, string name, string unit)
{
    Require(row.Table == "Scalar", "table");
    Require(row.Columns.SequenceEqual(new[] { "Name", "Value", "Unit", "LimitLow", "LimitHigh" }), "columns");
    Require(row.Name == (name == "temperature" ? "Temperature" : "Pilot"), "metric");
    Require(row.Value == 1.25 && row.Low == 1 && row.High == (name == "fail" ? 1.1 : 2), "reading or limits");
    Require(row.Unit == unit, $"expected {unit}, observed {row.Unit}");
    Require(actual == (name == "fail" ? Verdict.Fail : Verdict.Pass), "verdict");
}

#if LEGACY
bool[] ownership = [false];
#else
bool[] ownership = [false, true];
#endif
foreach (var name in cases)
foreach (var owned in ownership)
{
    var original = $"input/{name}.TapPlan";
    foreach (var path in new[] { original, "execute.TapPlan" })
    {
        Restore();
        var meter = InstrumentSettings.Current.OfType<DmmInstrument>().Single();
        var plan = TestPlan.Load(path);
        var step = plan.ChildTestSteps.Single();
        Require(step.GetType() == (name == "temperature" ? typeof(DmmMeasureTemperatureStep) :
            typeof(DmmMeasureScalarStep)), "DMM step type");
        Binding(step, meter);
        if (path == original)
        {
            plan.Save("execute.TapPlan");
            Require(File.ReadAllBytes(original).SequenceEqual(File.ReadAllBytes("execute.TapPlan")), "DMM XML");
        }
        var temperature = name == "temperature";
#if LEGACY
        var io = new Session();
        meter.AttachSession(io);
#else
        var device = new InstrumentComponents.Validation.OpaqueDevice();
        var handle = device.OpenHandle();
        meter.AttachDevice(handle, ownsHandle: owned);
#endif
        var listener = new Results();
        var run = plan.Execute([listener]);
        Require(!meter.IsConnected, "still connected");
#if LEGACY
        Require(io.Commands.SequenceEqual(new[] { "*IDN?", temperature ? ":MEAS:TEMP?" : ":MEAS:VOLT:DC?" }), "SCPI");
        Require(io.Disposals == 0, "borrowed session closed");
        io.Dispose();
        Require(io.Disposals == 1, "session leak");
#else
        Require(device.Opens == 1 && device.Closes == (owned ? 1 : 0), "handle ownership");
        if (!owned) handle.Dispose();
        Require(device.Closes == 1, "handle leak");
        Require(device.Calls.Single().Operation.ToString() ==
            (temperature ? "DmmMeasureTemperature" : "DmmMeasureVoltageDc"), "operation");
#endif
        var row = listener.Rows.Single();
        var unit = temperature ? (Stage == "legacy" ? "C" : "Unknown") : "V";
        Validate(row, run.Verdict, name, unit);
        Console.WriteLine($"PASS {name} {path} owned={owned} {row.Value} {row.Unit} verdict={run.Verdict}");
        if (name == "pass" && !owned && path == original)
        {
            Reject(() => Binding(step, new DmmInstrument()), "resource binding");
            Reject(() => Validate(row with { Columns = ["Wrong"] }, run.Verdict, name, unit), "columns");
            Reject(() => Validate(row with { Unit = "A" }, run.Verdict, name, unit), "expected V, observed A");
            Reject(() => Validate(row, Verdict.Fail, name, unit), "verdict");
        }
#if !LEGACY
        if (temperature)
            Reject(() => Validate(row, run.Verdict, name, "C"), "expected C, observed Unknown");
#endif
    }
}
InstrumentSettings.Current.Clear();
Console.WriteLine($"PASS {Stage} complete");

record Row(string Table, string[] Columns, string Name, double Value, string Unit, double Low, double High);

sealed class Results : ResultListener
{
    public List<Row> Rows { get; } = [];
    public override void OnResultPublished(Guid id, ResultTable table)
    {
        var columns = table.Columns.ToArray();
        var values = columns.Select(c => c.Data.Cast<object>().Single()).ToArray();
        Rows.Add(new Row(table.Name, columns.Select(c => c.Name).ToArray(),
            (string)values[0], (double)values[1], (string)values[2], (double)values[3], (double)values[4]));
    }
}

#if LEGACY
sealed class Session : InstrumentComponents.Scpi.IScpiIo
{
    public List<string> Commands { get; } = [];
    public int Disposals { get; private set; }
    public TimeSpan IoTimeout { get; set; }
    public string Query(string command)
    {
        Commands.Add(command);
        return command switch
        {
            "*IDN?" => "Keysight Technologies,34461A,SN,1.0",
            ":MEAS:VOLT:DC?" or ":MEAS:TEMP?" => "1.25",
            _ => throw new InvalidOperationException(command)
        };
    }
    public void Write(string command)
    {
        Commands.Add(command);
        throw new InvalidOperationException(command);
    }
    public void Dispose() => Disposals++;
}
#endif
