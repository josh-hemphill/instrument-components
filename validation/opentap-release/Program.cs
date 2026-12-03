using InstrumentComponents.OpenTap;
using InstrumentComponents.Validation;
using OpenTap;
var expectedRuntime=Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR");
if(expectedRuntime is not null&&Environment.Version.Major!=int.Parse(expectedRuntime,System.Globalization.CultureInfo.InvariantCulture))throw new InvalidOperationException("Unexpected managed runtime major");
Console.WriteLine("Managed runtime major="+Environment.Version.Major);
var actualTap=typeof(TestPlan).Assembly.GetName().Version!;
var expectedTap=Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_EXPECTED_OPENTAP_MAJOR_MINOR");
if(expectedTap is not null&&$"{actualTap.Major}.{actualTap.Minor}"!=expectedTap)throw new InvalidOperationException("Unexpected OpenTAP host version");
Console.WriteLine("Managed OpenTAP version="+actualTap);
// This managed fixture references DLLs installed from the TapPackage, never projects.
var resource=new DmmInstrument{Name="release-mock",VisaAddress="opaque://fixture"};
InstrumentSettings.Current.Add(resource);
try
{
    var plan=new TestPlan();plan.ChildTestSteps.Add(new DmmMeasureScalarStep{Instrument=resource,LimitLow=1.25,LimitHigh=1.25});
    plan.ChildTestSteps.Add(new DmmReadQuantityStep{Instrument=resource});
    plan.Save("Release.TapPlan");
    var settings=new TapSerializer().SerializeToString(InstrumentSettings.Current);
    InstrumentSettings.Current.Clear();
    using(var stream=new MemoryStream(System.Text.Encoding.UTF8.GetBytes(settings)))ComponentSettings.SetCurrent(stream);
    var loaded=TestPlan.Load("Release.TapPlan");
    var step=loaded.ChildTestSteps[0] as DmmMeasureScalarStep ?? throw new InvalidOperationException("Installed plugin discovery failed");
    var typed=loaded.ChildTestSteps[1] as DmmReadQuantityStep ?? throw new InvalidOperationException("New typed step discovery failed");
    if(!ReferenceEquals(step.Instrument,typed.Instrument))throw new InvalidOperationException("Shared saved resource binding lost");
    var backend=new OpaqueDevice();step.Instrument.AttachDevice(backend.OpenHandle(),true);
    var values=new Values();var run=loaded.Execute([values]);
    Console.WriteLine($"Managed mock: verdict={run.Verdict}, opens={backend.Opens}, closes={backend.Closes}, connected={step.Instrument.IsConnected}, scalar={values.Scalar}, error={step.Error}");
    if(run.Verdict!=Verdict.Pass||backend.Opens!=1||backend.Closes!=1||step.Instrument.IsConnected||values.Scalar!=(1.25,"V")||values.Typed!=(1.25,"Volt","Valid")||backend.Calls.Count!=2)
        throw new InvalidOperationException("Installed managed mock plan/lifecycle failed");
    Console.WriteLine("PASS installed managed OpenTAP plugin discovery, saved/loaded mock plan, 1.25 V, typed quantity schema/status, exact two operations and one owned open/close; no hardware or AOT claim");
}
finally{InstrumentSettings.Current.Clear();}

var receipt=Environment.GetEnvironmentVariable("INSTRUMENT_COMPONENTS_CONSUMER_RECEIPT");
if(receipt is not null)File.WriteAllText(receipt,System.Text.Json.JsonSerializer.Serialize(new {
 actualRuntime=Environment.Version.ToString(),os=System.Runtime.InteropServices.RuntimeInformation.OSDescription,
 architecture=System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),openTapAssembly=actualTap.ToString(),
 stepCount=typeof(DeviceInstrument).Assembly.GetTypes().Count(t=>typeof(TestStep).IsAssignableFrom(t)&&!t.IsAbstract),
 loadedAssemblies=AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic&&File.Exists(a.Location)).OrderBy(a=>a.FullName).Select(a=>new { identity=a.FullName,sha256=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a.Location))).ToLowerInvariant() }).ToArray()
}));

internal sealed class Values:ResultListener
{
    internal (double,string)? Scalar;
    internal (double,string,string)? Typed;
    public override void OnResultPublished(Guid id,ResultTable table)
    {
        var columns=table.Columns.ToDictionary(c=>c.Name);
        if(table.Name==PhaseIResults.ScalarTable)Scalar=(Convert.ToDouble(columns["Value"].Data.GetValue(0)),(string)columns["Unit"].Data.GetValue(0)!);
        if(table.Name==TypedResults.QuantityTable) {
            var metadata=table.Parameters.ToDictionary(p=>p.Name,p=>p.Value);
            if(Convert.ToInt32(metadata["SchemaVersion"])!=1||metadata["Operation"].ToString()!="DmmRead")throw new InvalidOperationException("Typed result metadata drift");
            Typed=(Convert.ToDouble(columns["Value"].Data.GetValue(0)),(string)columns["Unit"].Data.GetValue(0)!,(string)columns["Status"].Data.GetValue(0)!);
        }
    }
}
