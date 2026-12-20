using InstrumentComponents.Drivers;
namespace InstrumentComponents.Drivers.Catalog;

public enum Unit { Volt, Ampere, Ohm, Celsius, Kelvin, Temperature, Hertz, Second, Watt, Dbm, Count, Unknown, ConfiguredDmm, ConfiguredPower, Percent, PowerLineCycle, Division, Dbv, SpectrumLogAmplitude }
public enum ReplyKind { Unit, Quantity, Boolean, Count, Samples, Trace, Identity, CalibratedWaveform, SpectrumTrace, Amplitude, SpectrumCapture, SpectrumTimeTrace }
public readonly record struct Quantity(double Value, Unit Unit, MeasurementStatus Status = MeasurementStatus.Valid);
public sealed record Samples(IReadOnlyList<double> Values, Unit Unit, double? SampleIntervalS = null);
public sealed record DeviceIdentity(string Manufacturer, string Model, string Serial, string Revision);
public enum ArgumentKind { Number, OptionalNumber, Channel, Count, Boolean, Symbol, ChannelSelection }
public readonly record struct Argument(ArgumentKind Kind, double? Number = null, uint ChannelValue = 0, bool Bool = false, string? Token = null, uint CountValue = 0, ChannelSelection? SelectionValue = null)
{
    public Argument(ArgumentKind kind,double? number,uint channelValue,bool boolean,string? token,uint countValue):this(kind,number,channelValue,boolean,token,countValue,null) { }
    public void Deconstruct(out ArgumentKind kind,out double? number,out uint channelValue,out bool boolean,out string? token,out uint countValue){kind=Kind;number=Number;channelValue=ChannelValue;boolean=Bool;token=Token;countValue=CountValue;}
    public static Argument Numeric(double v) => new(ArgumentKind.Number, v);
    public static Argument Optional(double? v) => new(ArgumentKind.OptionalNumber, v);
    public static Argument Channel(uint v) => new(ArgumentKind.Channel, ChannelValue: v);
    public static Argument Count(uint v) => new(ArgumentKind.Count, CountValue: v);
    public static Argument Boolean(bool v) => new(ArgumentKind.Boolean, Bool: v);
    public static Argument Selection(ChannelSelection v) => new(ArgumentKind.ChannelSelection, SelectionValue: v);
    public static Argument Symbol(string v) => new(ArgumentKind.Symbol, Token: v);
}
public static class ContractValidation
{
    public static DriverException Invalid(string message) => new(DriverErrorKind.InvalidArgument, message);
    public static bool PhysicalUnitMatches(Unit expected, Unit actual) => expected switch {
        Unit.Temperature => actual is Unit.Celsius or Unit.Kelvin or Unit.Unknown,
        Unit.ConfiguredDmm => actual is Unit.Volt or Unit.Ampere or Unit.Ohm or Unit.Celsius or Unit.Kelvin or Unit.Unknown,
        Unit.ConfiguredPower => actual is Unit.Watt or Unit.Dbm,
        Unit.SpectrumLogAmplitude => actual is Unit.Dbm or Unit.Dbv,
        _ => actual == expected,
    };
    public static void Number(double? value, string constraint)
    { if (value is { } v && (!double.IsFinite(v) || (constraint == "positive" && v <= 0) || (constraint == "nonnegative" && v < 0) || (constraint == "percent" && (v < 0 || v > 100)))) throw Invalid("Invalid numeric argument"); }
    public static void Symbol(string value)
    { if (string.IsNullOrEmpty(value) || value.Length > 128 || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')) throw Invalid("Invalid semantic token"); }
}
public abstract record CatalogReply
{
    public sealed record Empty : CatalogReply;
    public sealed record Numeric(Quantity Value) : CatalogReply;
    public sealed record State(bool Value) : CatalogReply;
    public sealed record Count(uint Value) : CatalogReply;
    public sealed record Trace(Samples Value) : CatalogReply;
    public sealed record Amplitude(AmplitudeReading Value) : CatalogReply;
    public sealed record Waveform(CalibratedWaveform Value) : CatalogReply;
    public sealed record Spectrum(SpectrumTrace Value) : CatalogReply;
    public sealed record TimeTrace(SpectrumTimeTrace Value) : CatalogReply;
    public sealed record Capture(SpectrumCapture Value) : CatalogReply;
    public sealed record Identity(DeviceIdentity Value) : CatalogReply;
    private static DriverException Contract() => new(DriverErrorKind.DriverContractViolation, "Provider reply violates operation kind/unit/value contract");
    public CatalogReply OwnedCopy() {try{return this switch { Trace t => new Trace(t.Value is {} samples ? samples with { Values = BoundedSnapshot.Copy(samples.Values) } : throw Contract()), Waveform w => new Waveform(w.Value?.OwnedCopy()??throw Contract()), Spectrum s => new Spectrum(s.Value?.OwnedCopy()??throw Contract()), TimeTrace t => new TimeTrace(t.Value?.OwnedCopy()??throw Contract()), Capture c => new Capture(c.Value?.OwnedCopy()??throw Contract()), _ => this };}catch(DriverException){throw;}catch(Exception e){throw new DriverException(DriverErrorKind.DriverContractViolation,"Provider reply snapshot failed",e);} }
    public void Validate(CatalogRequest request)
    {
        var (kind, expected) = request.Result;
        bool UnitOk(Unit u) => ContractValidation.PhysicalUnitMatches(expected,u);
        var valid = (this, kind) switch
        {
            (Empty, ReplyKind.Unit) or (State, ReplyKind.Boolean) or (Count, ReplyKind.Count) => true,
            (Numeric q, ReplyKind.Quantity) => double.IsFinite(q.Value.Value) && Enum.IsDefined(q.Value.Status) && UnitOk(q.Value.Unit)
                && (request switch
                {
                    OscilloscopeConfigurePulseWidthTriggerRequest pulse => q.Value.Status == MeasurementStatus.Valid
                        && q.Value.Value > 0 && Math.Abs(q.Value.Value - pulse.WidthSeconds) <= pulse.MaximumErrorSeconds,
                    DigitalIoProgramClockFrequencyRequest clock => q.Value.Value > 0
                        && Math.Abs(q.Value.Value - clock.Hz) <= clock.MaximumError,
                    _ => true,
                }),
            (Trace s, ReplyKind.Samples or ReplyKind.Trace) => s.Value.Values.Count is > 0 and <= 1000000 && s.Value.Values.All(double.IsFinite) && UnitOk(s.Value.Unit) && (s.Value.SampleIntervalS is null || double.IsFinite(s.Value.SampleIntervalS.Value) && s.Value.SampleIntervalS > 0),
            (Amplitude a, ReplyKind.Amplitude) => double.IsFinite(a.Value.Value) && Enum.IsDefined(a.Value.Unit) && (a.Value.Unit==AmplitudeUnit.Dbm||a.Value.Value>0) && (request is not FunctionGeneratorProgramAmplitudeRequest p || a.Value.Unit==p.AmplitudeUnit&&Math.Abs(a.Value.Value-p.Value)<=p.MaximumError),
            (Waveform w, ReplyKind.CalibratedWaveform) => w.Value is not null && w.Value.IsValid(),
            (Spectrum s, ReplyKind.SpectrumTrace) => s.Value is not null && s.Value.IsValid(),
            (TimeTrace t, ReplyKind.SpectrumTimeTrace) => t.Value is not null && t.Value.IsValid(),
            (Capture c, ReplyKind.SpectrumCapture) => c.Value is not null && c.Value.IsValid(),
            (Identity i, ReplyKind.Identity) => !string.IsNullOrWhiteSpace(i.Value.Manufacturer) && !string.IsNullOrWhiteSpace(i.Value.Model),
            _ => false,
        };
        if (!valid) throw Contract();
    }
    public void IntoUnit() { if (this is not Empty) throw Contract(); }
    public Quantity IntoQuantity() => this is Numeric q ? q.Value : throw Contract();
    public bool IntoBoolean() => this is State v ? v.Value : throw Contract();
    public uint IntoCount() => this is Count v ? v.Value : throw Contract();
    public Samples IntoSamples() => this is Trace v ? v.Value : throw Contract();
    public Samples IntoTrace() => IntoSamples();
    public AmplitudeReading IntoAmplitude() => this is Amplitude a ? a.Value : throw Contract();
    public CalibratedWaveform IntoCalibratedWaveform() => this is Waveform w ? w.Value : throw Contract();
    public SpectrumCapture IntoSpectrumCapture() => this is Capture c ? c.Value : throw Contract();
    public SpectrumTimeTrace IntoSpectrumTimeTrace() => this is TimeTrace t ? t.Value : throw Contract();
    public SpectrumTrace IntoSpectrumTrace() => this is Spectrum s ? s.Value : throw Contract();
    public DeviceIdentity IntoIdentity() => this is Identity v ? v.Value : throw Contract();
}
public interface ICatalogBackend { CatalogReply Invoke(CatalogRequest request); }
public interface IAsyncCatalogBackend { ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default); }
public interface ICatalogExecutor { CatalogReply Invoke(CatalogRequest request); }
public interface IAsyncCatalogExecutor { Task<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default); }

public enum ParameterKind { Number, OptionalNumber, Channel, Count, Boolean, Symbol, Waveform, PowerUnit, SenseMode, ChannelSelection, AmplitudeUnit, SignalCoupling, EdgeSlope, AcquisitionMode, TriggerCoupling, PulseHoldMode, TriggerMode, SpectrumAmplitudeUnit, AutoZeroMode, HorizontalView, PulseTriggerSource, PulsePolarity, PulseWidthCondition }
public sealed record ParameterSpec(string Name, ParameterKind Kind, string Constraint);
public sealed record OperationMetadata(string Kind, IReadOnlyList<ParameterSpec> Parameters, ReplyKind Result, Unit Unit);
