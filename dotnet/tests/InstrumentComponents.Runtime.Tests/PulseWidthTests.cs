using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
using InstrumentComponents.TestKit;
using PulseRequest = InstrumentComponents.Drivers.Catalog.OscilloscopeConfigurePulseWidthTriggerRequest;

namespace InstrumentComponents.Runtime.Tests;

public sealed class PulseWidthTests
{
    private static readonly PulseRequest Header = new(PulseTriggerSource.Channel1,
        PulsePolarity.Positive, PulseWidthCondition.LongerThan, 0.010, 0.5, 0);

    [Fact]
    public void PulseWidthReadbackIsPositiveValidSecondsWithInclusiveTolerance()
    {
        var exact = Header with { WidthSeconds = 1, LevelVolts = -0.5 };
        var bounded = exact with { MaximumErrorSeconds = 0.25 };
        var loose = exact with { MaximumErrorSeconds = 3 };
        static CatalogReply Seconds(double value) => new CatalogReply.Numeric(new(value, Unit.Second));
        var decimalEdge = Header with { MaximumErrorSeconds = 0.001 };
        Seconds(0.011).Validate(decimalEdge);
        Seconds(1).Validate(exact);
        Seconds(0.75).Validate(bounded);
        Seconds(1.25).Validate(bounded);
        foreach (var (request, reply) in new (PulseRequest, CatalogReply)[] {
            (decimalEdge, Seconds(0.009)), // Binary64 difference exceeds 0.001.
            (exact, Seconds(Math.BitIncrement(1))),
            (bounded, Seconds(Math.BitDecrement(0.75))),
            (bounded, Seconds(Math.BitIncrement(1.25))),
            (loose, Seconds(0)), (loose, Seconds(-1)), (loose, Seconds(double.NaN)),
            (loose, Seconds(double.PositiveInfinity)),
            (exact, new CatalogReply.Numeric(new(1, Unit.Volt))),
            (exact, new CatalogReply.Numeric(new(1, Unit.Second, MeasurementStatus.Overload))),
            (exact, new CatalogReply.Numeric(new(1, Unit.Second, (MeasurementStatus)99))),
            (exact, new CatalogReply.State(true))
        })
            Assert.Equal(DriverErrorKind.DriverContractViolation,
                Assert.Throws<DriverException>(() => reply.Validate(request)).Kind);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ValueQueryCannotReplacePulseWidthVerification(bool choice, bool mapped)
    {
        var steps = new Step[] { new("setting? {source},{polarity},{condition},{width_seconds},{level_volts},{maximum_error_seconds}", ResponseRole.Value) };
        var tokens = new Dictionary<string, IReadOnlyDictionary<string, string>> {
            ["source"] = new Dictionary<string,string> { ["Channel1"] = "Channel1" },
            ["polarity"] = new Dictionary<string,string> { ["Positive"] = "Positive" },
            ["condition"] = new Dictionary<string,string> { ["LongerThan"] = "LongerThan" },
        };
        var plan = choice
            ? new Plan(Header.Operation, [], Choices: [new PlanChoice(new Dictionary<string, bool>(), steps, mapped ? tokens : null)])
            : new Plan(Header.Operation, steps, mapped ? tokens : null);
        var error = Assert.Throws<DriverException>(() => new ScpiProfile("synthetic.static", null, null, [plan]));
        Assert.Equal(DriverErrorKind.DriverContractViolation, error.Kind);
        Assert.Contains("procedural backend", error.Message);
    }

    // Synthetic actions exercise the procedural boundary without any model-specific commands.
    private static readonly DriverOpenContext Context = new(new(new("scpi", "synthetic"), new()), ConnectionOwnership.Owned);
    private static readonly MessageCapabilities Exclusive = new(ExclusiveSession: true);

    private sealed class HeaderEngine(CancellationTokenSource stop) : IMessageEngine
    {
        public IReadOnlySet<Operation> Operations { get; } = new HashSet<Operation> { Operation.CatalogOscilloscopeConfigurePulseWidthTrigger };
        public MessageCapabilities Requirements(CatalogOperation operation) => Exclusive;
        public int Commits { get; private set; }
        public void Commit(CatalogRequest request) => Commits++;
        private static CatalogReply? Verify(string actual, string expected) => actual == expected
            ? null : throw new DriverException(DriverErrorKind.Device, "Verification failed");
        private static CatalogReply? Width(string body)
        {
            if (body == "missing") return null;
            if (!double.TryParse(body, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                throw new DriverException(DriverErrorKind.Parse, "Width");
            return new CatalogReply.Numeric(new(value, Unit.Second));
        }
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)
        {
            if (request != Header)
                throw new DriverException(DriverErrorKind.UnsupportedOperation, "Fixture only supports the header");
            return [
                new("input?", body => Verify(body, "ready")),
                new("select header"),
                new("settings?", body => Verify(body, "Pulse Normal Channel1 Positive LongerThan 0.5")),
                new("width?", Width),
                new("status?", body => {
                    if (body != "cancel") return Verify(body, "ok");
                    stop.Cancel();
                    return null;
                }),
            ];
        }
    }

    [Fact]
    public void PulseWidthInspectionAndLocalRefusalsSendNothing()
    {
        using var stop = new CancellationTokenSource();
        var engine = new HeaderEngine(stop);
        Assert.True(engine.Operations.SetEquals(MessageOperationInspection.Inspect(engine, Exclusive, engine.Operations)));
        Assert.Equal(DriverErrorKind.UnsupportedOperation, Assert.Throws<DriverException>(() =>
            MessageOperationInspection.Inspect(engine, new(), engine.Operations)).Kind);
        var script = new Script([ScriptStep.Close()], Exclusive);
        using (var device = new MessageDevice(engine, script.Open(Context), ConnectionOwnership.Owned))
        {
            foreach (var invalid in new[] {
                Header with { WidthSeconds = 0 }, Header with { WidthSeconds = -1 },
                Header with { WidthSeconds = double.PositiveInfinity }, Header with { LevelVolts = double.NaN },
                Header with { MaximumErrorSeconds = -1 }, Header with { MaximumErrorSeconds = double.PositiveInfinity },
                Header with { Source = (PulseTriggerSource)99 }, Header with { Polarity = (PulsePolarity)99 },
                Header with { Condition = (PulseWidthCondition)99 },
            })
                Assert.Equal(DriverErrorKind.InvalidArgument, Assert.Throws<DriverException>(() => device.Invoke(invalid)).Kind);
            Assert.Equal(DriverErrorKind.UnsupportedOperation, Assert.Throws<DriverException>(() =>
                device.Invoke(Header with { Condition = PulseWidthCondition.Equal })).Kind);
            Assert.Empty(script.Events);
        }
        script.AssertComplete();
    }

    public static IEnumerable<object[]> Transcripts()
    {
        foreach (var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "pulse-width.tsv")).Skip(1))
        foreach (var native in new[] { false, true })
        {
            var fields = line.Split('\t');
            yield return [native, fields[0], fields[1], fields[2], fields[3]];
        }
    }

    [Theory]
    [MemberData(nameof(Transcripts))]
    public async Task PulseWidthProceduralTranscripts(bool native, string settings, string width, string status, string outcome)
    {
        var steps = new List<ScriptStep> {
            ScriptStep.Query("input?", "ready"),
            ScriptStep.Write("select header"),
            ScriptStep.Query("settings?", settings),
        };
        if (width != "-")
            steps.Add(width == "timeout" ? new ScriptStep("query", "width?", Failure: DriverErrorKind.Timeout)
                : ScriptStep.Query("width?", width));
        if (status != "-") steps.Add(ScriptStep.Query("status?", status));
        steps.Add(ScriptStep.Close());
        using var stop = new CancellationTokenSource();
        var engine = new HeaderEngine(stop);
        var script = new Script(steps, Exclusive);
        using (var sync = native ? null : new MessageDevice(engine, script.Open(Context), ConnectionOwnership.Owned))
        using (var asyncDevice = native ? new AsyncMessageDevice(engine, await script.OpenAsync(Context), ConnectionOwnership.Owned) : null)
        {
            async Task<CatalogReply> Invoke() => sync is null ? await asyncDevice!.InvokeAsync(Header) : sync.Invoke(Header);
            if (outcome == "Valid")
            {
                Assert.Equal(new Quantity(0.010, Unit.Second, MeasurementStatus.Valid), (await Invoke()).IntoQuantity());
                Assert.Equal(1, engine.Commits);
            }
            else
            {
                using (InvocationCancellation.Enter(stop.Token))
                    Assert.Equal(outcome, (await Assert.ThrowsAsync<DriverException>(Invoke)).Kind.ToString());
                Assert.Equal(DriverErrorKind.SessionNeedsRecovery, (await Assert.ThrowsAsync<DriverException>(Invoke)).Kind);
                Assert.Equal(0, engine.Commits);
            }
        }
        script.AssertComplete();
    }
}
