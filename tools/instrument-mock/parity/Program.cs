// Test-only adapter for the checked-in corpus. The CLI owns external input validation.
using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.TestKit;

static ScriptStep Adapt(JsonElement item)
{
    if (item.TryGetProperty("query", out var query))
        return ScriptStep.Query(query.GetString()!, item.GetProperty("reply").GetString()!);
    if (item.TryGetProperty("write", out var write))
    {
        var step = ScriptStep.Write(write.GetString()!);
        return item.TryGetProperty("error", out var error) && error.GetString() == "transport"
            ? step with { Failure = DriverErrorKind.Transport } : step;
    }
    if (item.TryGetProperty("raw", out var raw))
        return ScriptStep.Raw(raw.GetString()!, item.GetProperty("max").GetInt32(),
            Convert.FromHexString(item.GetProperty("hex").GetString()!));
    if (item.TryGetProperty("status", out var status)) return ScriptStep.Status(status.GetByte());
    if (item.TryGetProperty("clear", out _)) return ScriptStep.Clear();
    if (item.TryGetProperty("recover", out _)) return ScriptStep.Recover();
    if (item.GetProperty("close").GetBoolean()) return ScriptStep.Close();
    throw new InvalidDataException();
}

static void Require(bool condition)
{
    if (!condition) throw new InvalidDataException("Unexpected TestKit replay");
}

static void Check(string name, Action<InstrumentComponents.Scpi.IMessageIo> run, params string[] events)
{
    using var fixture = JsonDocument.Parse(File.ReadAllBytes($"fixtures/{name}.json"));
    Require(fixture.RootElement.GetProperty("version").GetInt32() == 1);
    var steps = fixture.RootElement.GetProperty("steps");
    if (name == "mixed") Require(steps[1].GetProperty("max").GetInt32() == 2);
    var script = new Script(steps.EnumerateArray().Select(Adapt));
    using (var io = script.Open(null!)) run(io);
    script.AssertComplete();
    Require(script.Opens == 1 && script.Closes == 1);
    Require(script.Events.Select(e => e == "status:" ? "status" : e).SequenceEqual(events));
    Console.WriteLine($"PASS {name}");
}

Check("demo", io => Require(io.Query("READ?") == "1.25"), "query:READ?", "close:");
Check("keithley", io => Require(io.Query(":MEAS:VOLT:DC?") == "3.3"), "query::MEAS:VOLT:DC?", "close:");
Check("mixed", io =>
{
    io.Write("*CLS");
    Require(io.QueryBounded("TEXT?", 2) == "Ω");
    Require(Convert.ToHexString(io.QueryBytes("DATA?", 4)) == "00FF0A0D");
    Require(io.ReadStatusByte(TimeSpan.FromSeconds(1)) == 64);
    io.DeviceClear();
    io.Recover();
}, "write:*CLS", "query:TEXT?", "raw:DATA?:4", "status", "clear:", "recover:", "close:");
Check("failure", io =>
{
    try { io.Write("INIT"); throw new InvalidDataException("Missing injected error"); }
    catch (DriverException e) when (e.Kind == DriverErrorKind.Transport) { }
}, "write:INIT", "close:");

var boundary = new Script([ScriptStep.Query("Q?", "é"), ScriptStep.Query("Q?", "é"), ScriptStep.Close()]);
using (var io = boundary.Open(null!))
{
    Require(io.QueryBounded("Q?", 2) == "é");
    try { io.QueryBounded("Q?", 1); throw new InvalidDataException("Missing parse error"); }
    catch (DriverException e) when (e.Kind == DriverErrorKind.Parse) { }
}
boundary.AssertComplete();
Require(boundary.Opens == 1 && boundary.Closes == 1);
Console.WriteLine("PASS byte boundary");
