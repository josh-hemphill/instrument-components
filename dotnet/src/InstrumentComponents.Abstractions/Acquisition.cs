namespace InstrumentComponents.Drivers.Catalog;

/// <summary>A bounded owned selection; ranges expand before physical address mapping.</summary>
public sealed class ChannelSelection:IEquatable<ChannelSelection>
{
    public const int MaxChannels = 1024;
    public IReadOnlyList<uint> Channels { get; }
    public ChannelSelection(IEnumerable<uint> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var copy = channels.Take(MaxChannels + 1).ToArray();
        if (copy.Length is 0 or > MaxChannels || copy.Contains(0u) || copy.Distinct().Count() != copy.Length)
            throw ContractValidation.Invalid("1..1024 unique positive channels required");
        Channels = Array.AsReadOnly(copy);
    }
    public bool Equals(ChannelSelection? other)=>other is not null&&Channels.SequenceEqual(other.Channels);
    public override bool Equals(object? other)=>other is ChannelSelection selection&&Equals(selection);
    public override int GetHashCode(){var hash=new HashCode();foreach(var channel in Channels)hash.Add(channel);return hash.ToHashCode();}
    public static ChannelSelection Range(uint first, uint last)
    {
        if (first == 0 || last < first || (ulong)last - first >= MaxChannels)
            throw ContractValidation.Invalid("Invalid or oversized channel range");
        return new(Enumerable.Range(0, checked((int)((ulong)last - first + 1))).Select(i => first + (uint)i));
    }
}
public enum WaveformRepresentation { Samples, MinMaxEnvelope }
/// <summary>Envelope times identify bin starts; each bin retains ordered min/max volts.</summary>
public sealed record CalibratedWaveform(IReadOnlyList<double> TimeS, IReadOnlyList<double> Volts,
    WaveformRepresentation Representation, double? EnvelopeBinDurationS = null)
{
    public bool IsValid()
    {
        if (TimeS is null || Volts is null || Volts.Count is 0 or > 1000000 || TimeS.Count is 0 or > 1000000 || !Enum.IsDefined(Representation)) return false;
        if (Representation==WaveformRepresentation.Samples ? TimeS.Count!=Volts.Count : Volts.Count%2!=0 || TimeS.Count!=Volts.Count/2) return false;
        if (!TimeS.All(double.IsFinite) || !Volts.All(double.IsFinite)) return false;
        if (!TimeS.Zip(TimeS.Skip(1), (a,b) => b > a).All(v => v)) return false;
        return Representation switch {
            WaveformRepresentation.Samples => TimeS.Count == Volts.Count && EnvelopeBinDurationS is null,
            WaveformRepresentation.MinMaxEnvelope => Volts.Count % 2 == 0 && TimeS.Count == Volts.Count / 2
                && EnvelopeBinDurationS is {} d && double.IsFinite(d) && d > 0
                && Enumerable.Range(0, Volts.Count / 2).All(i => Volts[2*i] <= Volts[2*i+1]),
            _ => false,
        };
    }
    public CalibratedWaveform OwnedCopy() {
        if(TimeS is null||Volts is null||Volts.Count is <=0 or >1000000||TimeS.Count is <=0 or >1000000||!Enum.IsDefined(Representation)
            ||(Representation==WaveformRepresentation.Samples?TimeS.Count!=Volts.Count:Volts.Count%2!=0||TimeS.Count!=Volts.Count/2))throw BoundedSnapshot.Contract();
        var copy=this with {TimeS=BoundedSnapshot.Copy(TimeS),Volts=BoundedSnapshot.Copy(Volts)};if(!copy.IsValid())throw BoundedSnapshot.Contract();return copy;
    }
}
public enum SpectrumRepresentation {PointSamples,PeakBins}
public sealed record SpectrumTrace(IReadOnlyList<double> FrequencyHz, IReadOnlyList<double> AmplitudeDbm,
    double StartHz, double StopHz, double ResolutionBandwidthHz, double? VideoBandwidthHz,
    bool? VideoFilterEnabled, double ReferenceLevelDbm, double DbPerDivision,
    SpectrumRepresentation Representation=SpectrumRepresentation.PointSamples,double? BinWidthHz=null,
    double? InputImpedanceOhms=null,double? DbmCalibrationImpedanceOhms=null)
{
    public bool IsValid() => Enum.IsDefined(Representation)
        &&(BinWidthHz is {} width?double.IsFinite(width)&&width>0:Representation==SpectrumRepresentation.PointSamples)
        &&(InputImpedanceOhms is null||double.IsFinite(InputImpedanceOhms.Value)&&InputImpedanceOhms>0)
        &&(DbmCalibrationImpedanceOhms is null||double.IsFinite(DbmCalibrationImpedanceOhms.Value)&&DbmCalibrationImpedanceOhms>0)
        && FrequencyHz is not null && AmplitudeDbm is not null
        && AmplitudeDbm.Count is >= 2 and <= 1000000 && FrequencyHz.Count == AmplitudeDbm.Count
        && FrequencyHz.All(v => double.IsFinite(v) && v >= 0) && AmplitudeDbm.All(double.IsFinite)
        && FrequencyHz.Zip(FrequencyHz.Skip(1), (a,b) => b > a).All(v => v)
        && double.IsFinite(StartHz) && StartHz >= 0 && double.IsFinite(StopHz) && StopHz > StartHz
        && FrequencyHz[0] == StartHz && FrequencyHz[^1] == StopHz
        && double.IsFinite(ResolutionBandwidthHz) && ResolutionBandwidthHz > 0
        && (VideoBandwidthHz is null || double.IsFinite(VideoBandwidthHz.Value) && VideoBandwidthHz > 0)
        && double.IsFinite(ReferenceLevelDbm) && double.IsFinite(DbPerDivision) && DbPerDivision > 0;
    public SpectrumTrace OwnedCopy() {
        if(FrequencyHz is null||AmplitudeDbm is null||AmplitudeDbm.Count is <2 or >1000000||FrequencyHz.Count!=AmplitudeDbm.Count)throw BoundedSnapshot.Contract();
        var copy=this with {FrequencyHz=BoundedSnapshot.Copy(FrequencyHz),AmplitudeDbm=BoundedSnapshot.Copy(AmplitudeDbm)};if(!copy.IsValid())throw BoundedSnapshot.Contract();return copy;
    }
}

/// <summary>Unit-explicit logarithmic spectrum. Reported sweep time may be display-quantized.</summary>
public sealed record SpectrumCapture(IReadOnlyList<double> FrequencyHz, IReadOnlyList<double> Amplitudes,
    double StartHz, double StopHz, double ResolutionBandwidthHz, double? VideoBandwidthHz,
    bool? VideoFilterEnabled, double ReferenceLevel, double DbPerDivision, SpectrumAmplitudeUnit AmplitudeUnit,
    SpectrumRepresentation Representation=SpectrumRepresentation.PointSamples,double? BinWidthHz=null,
    double? InputImpedanceOhms=null,double? DbmCalibrationImpedanceOhms=null,
    double? ReportedSweepTimeSeconds=null)
{
    public bool IsValid() => Enum.IsDefined(AmplitudeUnit) && (AmplitudeUnit != SpectrumAmplitudeUnit.Dbv || DbmCalibrationImpedanceOhms is null)
        && (ReportedSweepTimeSeconds is null || double.IsFinite(ReportedSweepTimeSeconds.Value) && ReportedSweepTimeSeconds > 0)
        && Enum.IsDefined(Representation)
        &&(BinWidthHz is {} width?double.IsFinite(width)&&width>0:Representation==SpectrumRepresentation.PointSamples)
        &&(InputImpedanceOhms is null||double.IsFinite(InputImpedanceOhms.Value)&&InputImpedanceOhms>0)
        &&(DbmCalibrationImpedanceOhms is null||double.IsFinite(DbmCalibrationImpedanceOhms.Value)&&DbmCalibrationImpedanceOhms>0)
        && FrequencyHz is not null && Amplitudes is not null
        && Amplitudes.Count is >= 2 and <= 1000000 && FrequencyHz.Count == Amplitudes.Count
        && FrequencyHz.All(v => double.IsFinite(v) && v >= 0) && Amplitudes.All(double.IsFinite)
        && FrequencyHz.Zip(FrequencyHz.Skip(1), (a,b) => b > a).All(v => v)
        && double.IsFinite(StartHz) && StartHz >= 0 && double.IsFinite(StopHz) && StopHz > StartHz
        && FrequencyHz[0] == StartHz && FrequencyHz[^1] == StopHz
        && double.IsFinite(ResolutionBandwidthHz) && ResolutionBandwidthHz > 0
        && (VideoBandwidthHz is null || double.IsFinite(VideoBandwidthHz.Value) && VideoBandwidthHz > 0)
        && double.IsFinite(ReferenceLevel) && double.IsFinite(DbPerDivision) && DbPerDivision > 0;
    public SpectrumCapture OwnedCopy() {
        if(FrequencyHz is null||Amplitudes is null||Amplitudes.Count is <2 or >1000000||FrequencyHz.Count!=Amplitudes.Count)throw BoundedSnapshot.Contract();
        var copy=this with {FrequencyHz=BoundedSnapshot.Copy(FrequencyHz),Amplitudes=BoundedSnapshot.Copy(Amplitudes)};if(!copy.IsValid())throw BoundedSnapshot.Contract();return copy;
    }
}

public readonly record struct AmplitudeReading(double Value, AmplitudeUnit Unit);

internal static class BoundedSnapshot {
    internal static DriverException Contract()=>new(DriverErrorKind.DriverContractViolation,"Provider collection violates bounded ownership contract");
    internal static IReadOnlyList<double> Copy(IReadOnlyList<double>? source) {
        if(source is null)throw Contract();
        try {
            var count=source.Count;if(count is <=0 or >1000000)throw Contract();var copy=new double[count];
            using var items=source.GetEnumerator();for(var i=0;i<count;i++){if(!items.MoveNext())throw Contract();copy[i]=items.Current;}if(items.MoveNext())throw Contract();return Array.AsReadOnly(copy);
        } catch(DriverException){throw;}catch(Exception e){throw new DriverException(DriverErrorKind.DriverContractViolation,"Provider collection snapshot failed",e);}
    }
}

public enum SpectrumTimeBasis { NominalSweepPositions }
/// <summary>Unit-explicit logarithmic spectrum. Reported sweep time may be display-quantized.</summary>
public sealed record SpectrumTimeTrace(IReadOnlyList<double> NominalTimeS, IReadOnlyList<double> Amplitudes,
    double CarrierHz, SpectrumTimeBasis TimeBasis, double ResolutionBandwidthHz, double? VideoBandwidthHz,
    bool? VideoFilterEnabled, double ReferenceLevel, double DbPerDivision, SpectrumAmplitudeUnit AmplitudeUnit,
    SpectrumRepresentation Representation=SpectrumRepresentation.PeakBins,double BinDurationS=1,
    double? InputImpedanceOhms=null,double? DbmCalibrationImpedanceOhms=null,
    double ReportedSweepTimeSeconds=1)
{
    public bool IsValid() => Enum.IsDefined(AmplitudeUnit) && (AmplitudeUnit != SpectrumAmplitudeUnit.Dbv || DbmCalibrationImpedanceOhms is null)
        && (double.IsFinite(ReportedSweepTimeSeconds) && ReportedSweepTimeSeconds > 0)
        && Enum.IsDefined(TimeBasis)
        && Enum.IsDefined(Representation)
        &&(double.IsFinite(BinDurationS)&&BinDurationS>0&&Representation==SpectrumRepresentation.PeakBins)
        &&(InputImpedanceOhms is null||double.IsFinite(InputImpedanceOhms.Value)&&InputImpedanceOhms>0)
        &&(DbmCalibrationImpedanceOhms is null||double.IsFinite(DbmCalibrationImpedanceOhms.Value)&&DbmCalibrationImpedanceOhms>0)
        && NominalTimeS is not null && Amplitudes is not null
        && Amplitudes.Count is >= 2 and <= 1000000 && NominalTimeS.Count == Amplitudes.Count
        && NominalTimeS.All(v => double.IsFinite(v) && v >= 0) && Amplitudes.All(double.IsFinite)
        && NominalTimeS.Zip(NominalTimeS.Skip(1), (a,b) => b > a).All(v => v)
        && double.IsFinite(CarrierHz) && CarrierHz >= 0
        && NominalTimeS[0] == 0 && NominalTimeS[^1] == ReportedSweepTimeSeconds
        && BinDurationS==ReportedSweepTimeSeconds/(NominalTimeS.Count-1)
        && NominalTimeS.Take(NominalTimeS.Count-1).Select((t,i)=>t==i*BinDurationS).All(v=>v)
        && double.IsFinite(ResolutionBandwidthHz) && ResolutionBandwidthHz > 0
        && (VideoBandwidthHz is null || double.IsFinite(VideoBandwidthHz.Value) && VideoBandwidthHz > 0)
        && double.IsFinite(ReferenceLevel) && double.IsFinite(DbPerDivision) && DbPerDivision > 0;
    public SpectrumTimeTrace OwnedCopy() {
        if(NominalTimeS is null||Amplitudes is null||Amplitudes.Count is <2 or >1000000||NominalTimeS.Count!=Amplitudes.Count)throw BoundedSnapshot.Contract();
        var copy=this with {NominalTimeS=BoundedSnapshot.Copy(NominalTimeS),Amplitudes=BoundedSnapshot.Copy(Amplitudes)};if(!copy.IsValid())throw BoundedSnapshot.Contract();return copy;
    }
}

