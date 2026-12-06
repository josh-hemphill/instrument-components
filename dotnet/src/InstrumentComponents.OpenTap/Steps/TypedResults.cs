using System.Text.Json;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using OpenTap;

namespace InstrumentComponents.OpenTap;

/// <summary>Additive versioned result contracts. PhaseIResults remains unchanged.</summary>
public static class TypedResults
{
    /// <summary>Publish one finite typed contract with context captured by its actual dispatch. Legacy identity/sample projection remains the host responsibility.</summary>
    public static CatalogPublicationResult Publish(CatalogRequest request, CatalogReply reply, OpenTapResultContext context, ResultSource results, CatalogPublicationPolicy policy = CatalogPublicationPolicy.TypedV1)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(reply); ArgumentNullException.ThrowIfNull(context);
        if (context.Request is null || !context.Request.Equals(request)) throw Invalid();
        return CatalogResultPublisher.Publish(results, new(reply, context), policy);
    }
    public const int SchemaVersion = 1;
    public const string WaveformTable = "InstrumentComponents.Waveform.v1";
    public const string EnvelopeTable = "InstrumentComponents.Envelope.v1";
    public const string SpectrumTimeTable = "InstrumentComponents.SpectrumTime.v1";
    public const string SpectrumCaptureTable = "InstrumentComponents.Spectrum.v2";
    public const string SpectrumTable = "InstrumentComponents.Spectrum.v1";
    public const string QuantityTable = "InstrumentComponents.Quantity.v1";
    public const string CountTable = "InstrumentComponents.Count.v1";
    public const string BooleanTable = "InstrumentComponents.Boolean.v1";
    public const string AmplitudeTable = "InstrumentComponents.Amplitude.v1";

    private static void ValidateReply(string operation, CatalogReply reply, CatalogRequest? request)
    {
        if (!Enum.TryParse<CatalogOperation>(operation, out var id) || !Enum.IsDefined(id)) throw Invalid();
        var spec = id.Describe();
        var valid = reply switch {
            CatalogReply.Numeric q => spec.Result == ReplyKind.Quantity && double.IsFinite(q.Value.Value)
                && Enum.IsDefined(q.Value.Unit) && Enum.IsDefined(q.Value.Status) && ContractValidation.PhysicalUnitMatches(spec.Unit, q.Value.Unit),
            CatalogReply.Count => spec.Result == ReplyKind.Count,
            CatalogReply.State => spec.Result == ReplyKind.Boolean,
            CatalogReply.Amplitude a => spec.Result == ReplyKind.Amplitude && double.IsFinite(a.Value.Value)
                && Enum.IsDefined(a.Value.Unit) && (a.Value.Unit == AmplitudeUnit.Dbm || a.Value.Value > 0),
            CatalogReply.Waveform w => spec.Result == ReplyKind.CalibratedWaveform && w.Value.IsValid(),
            CatalogReply.TimeTrace t => spec.Result == ReplyKind.SpectrumTimeTrace && t.Value.IsValid(),
            CatalogReply.Capture c => spec.Result == ReplyKind.SpectrumCapture && c.Value.IsValid(),
            CatalogReply.Spectrum t => spec.Result == ReplyKind.SpectrumTrace && t.Value.IsValid(),
            _ => false,
        };
        if (!valid) throw Invalid();
        if (request is not null) { request.Validate(); if(request.Operation != id) throw Invalid(); reply.Validate(request); }
    }
    private static List<IParameter> Metadata(DeviceInstrument? instrument, string operation, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        if(request is not null) { request.Validate(); if(request.Operation.ToString()!=operation)throw Invalid(); }
        if(context?.Request is { } dispatched && (request is null || !dispatched.Equals(request))) throw Invalid();
        return
    [
        new ResultParameter("SchemaVersion", SchemaVersion),
        new ResultParameter("PublicationId", Guid.NewGuid().ToString("D")),
        new ResultParameter("Operation", operation),
        new ResultParameter("RequestedArguments", RequestedArguments(request)),
        new ResultParameter("PublicationOrigin", context?.WorkflowRecipeId is null ? "CatalogInvocation" : "CompletedWorkflow"),
        new ResultParameter("WorkflowRecipeId", context?.WorkflowRecipeId?.ToString("D") ?? "Unreported"),
        new ResultParameter("DispatchId", context?.DispatchId.ToString("D") ?? "Unreported"),
        new ResultParameter("ExecutionMode", context?.ExecutionMode ?? "Unreported"),
        new ResultParameter("ClientGeneration", context?.Binding?.ClientId.ToString("D") ?? "Unreported"),
        new ResultParameter("EndpointScheme", context?.Binding?.Endpoint.Scheme ?? "Unreported"),
        new ResultParameter("EndpointAddress", context?.Binding?.Endpoint.Address ?? "Unreported"),
        new ResultParameter("SelectedDriverId", context?.DriverId ?? instrument?.SelectedDriverId ?? ""),
        new ResultParameter("HostDeclaredCommissioning", JsonSerializer.Serialize((context is not null ? context.Presentation : instrument?.Presentation)?.HostClaims)),
    ];
    }
    private static string RequestedArguments(CatalogRequest? request) => request is null ? "Unreported" : JsonSerializer.Serialize(request.Arguments.ToDictionary(p=>p.Key,p=>(object?)(p.Value.Kind switch {
        ArgumentKind.Number or ArgumentKind.OptionalNumber => p.Value.Number,
        ArgumentKind.Channel => p.Value.ChannelValue,
        ArgumentKind.Count => p.Value.CountValue,
        ArgumentKind.Boolean => p.Value.Bool,
        ArgumentKind.Symbol => p.Value.Token,
        ArgumentKind.ChannelSelection => p.Value.SelectionValue!.Channels.ToArray(),
        _ => throw Invalid(),
    })));
    private static void Publish(ResultSource results, string name, ResultColumn[] columns, List<IParameter> metadata)
    {
        TapThread.ThrowIfAborted();
        results.PublishTable(new ResultTable(name, columns, metadata.ToArray()));
    }
    public static void PublishWaveform(ResultSource results, CalibratedWaveform waveform, uint requestedChannel,
        DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        if (requestedChannel == 0) throw Invalid();
        if (request is OscilloscopeCaptureWaveformRequest capture && capture.Channel != requestedChannel) throw Invalid();
        var owned = waveform.OwnedCopy(); // Snapshot and validate every element before publishing.
        ValidateReply("OscilloscopeCaptureWaveform", new CatalogReply.Waveform(owned), request);
        var metadata = Metadata(instrument, "OscilloscopeCaptureWaveform", request, context);
        metadata.Add(new ResultParameter("RequestedChannel", requestedChannel));
        metadata.Add(new ResultParameter("Representation", owned.Representation.ToString()));
        metadata.Add(new ResultParameter("AcquisitionMode", "Unreported")); // SDK does not distinguish Sample/Average.
        metadata.Add(new ResultParameter("ProbeFactor", "Unreported"));
        metadata.Add(new ResultParameter("ProviderAcquisitionId", "Unreported"));
        if (owned.Representation == WaveformRepresentation.Samples)
            Publish(results, WaveformTable, [new("TimeSeconds", owned.TimeS.ToArray()), new("VoltageVolts", owned.Volts.ToArray())], metadata);
        else
        {
            var count = owned.TimeS.Count;
            Publish(results, EnvelopeTable,
                [new("IntervalStartSeconds", owned.TimeS.ToArray()), new("DurationSeconds", Enumerable.Repeat(owned.EnvelopeBinDurationS!.Value, count).ToArray()),
                 new("MinVoltageVolts", Enumerable.Range(0, count).Select(i => owned.Volts[2 * i]).ToArray()),
                 new("MaxVoltageVolts", Enumerable.Range(0, count).Select(i => owned.Volts[2 * i + 1]).ToArray())], metadata);
        }
    }
    public static void PublishSpectrum(ResultSource results, SpectrumTrace trace, DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        var owned = trace.OwnedCopy();
        ValidateReply("SpectrumAnalyzerFetchTrace", new CatalogReply.Spectrum(owned), request);
        var metadata = Metadata(instrument, "SpectrumAnalyzerFetchTrace", request, context);
        metadata.AddRange(new IParameter[]
        {
            new ResultParameter("Representation", owned.Representation.ToString()),
            new ResultParameter("StartFrequencyHz", owned.StartHz), new ResultParameter("StopFrequencyHz", owned.StopHz),
            new ResultParameter("ResolutionBandwidthHz", owned.ResolutionBandwidthHz),
            new ResultParameter("VideoBandwidthHz", Value(owned.VideoBandwidthHz)),
            new ResultParameter("VideoFilterEnabled", owned.VideoFilterEnabled is {} filter ? filter : "Unreported"),
            new ResultParameter("ReferenceLevelDbm", owned.ReferenceLevelDbm), new ResultParameter("DbPerDivision", owned.DbPerDivision),
            new ResultParameter("BinWidthHz", Value(owned.BinWidthHz)),
            new ResultParameter("InputImpedanceOhms", Value(owned.InputImpedanceOhms)),
            new ResultParameter("DbmCalibrationImpedanceOhms", Value(owned.DbmCalibrationImpedanceOhms)),
        });
        Publish(results, SpectrumTable, [new("NominalFrequencyHz", owned.FrequencyHz.ToArray()), new("AmplitudeDbm", owned.AmplitudeDbm.ToArray())], metadata);
    }
    public static void PublishSpectrumTimeTrace(ResultSource results,SpectrumTimeTrace trace,DeviceInstrument? instrument=null,CatalogRequest? request=null,OpenTapResultContext? context=null) {
        var owned=trace.OwnedCopy();var operation=request?.Operation.ToString()??"SpectrumAnalyzerCaptureTimeTrace";
        ValidateReply(operation,new CatalogReply.TimeTrace(owned),request);var metadata=Metadata(instrument,operation,request,context);
        metadata.AddRange(new IParameter[]{new ResultParameter("Representation",owned.Representation.ToString()),new ResultParameter("TimeBasis",owned.TimeBasis.ToString()),new ResultParameter("CarrierFrequencyHz",owned.CarrierHz),new ResultParameter("ReportedSweepTimeSeconds",owned.ReportedSweepTimeSeconds),new ResultParameter("BinDurationSeconds",owned.BinDurationS),new ResultParameter("AmplitudeUnit",owned.AmplitudeUnit==SpectrumAmplitudeUnit.Dbm?"dBm":"dBV"),new ResultParameter("ReferenceLevel",owned.ReferenceLevel),new ResultParameter("DbPerDivision",owned.DbPerDivision),new ResultParameter("ResolutionBandwidthHz",owned.ResolutionBandwidthHz),new ResultParameter("VideoBandwidthHz",Value(owned.VideoBandwidthHz)),new ResultParameter("VideoFilterEnabled",owned.VideoFilterEnabled is {} f?f:"Unreported"),new ResultParameter("InputImpedanceOhms",Value(owned.InputImpedanceOhms)),new ResultParameter("DbmCalibrationImpedanceOhms",Value(owned.DbmCalibrationImpedanceOhms)),new ResultParameter("SampleAccurateTimingClaim",false)});
        Publish(results,SpectrumTimeTable,[new("NominalTimeSeconds",owned.NominalTimeS.ToArray()),new("Amplitude",owned.Amplitudes.ToArray())],metadata);
    }
    public static void PublishSpectrumCapture(ResultSource results, SpectrumCapture trace, DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        var owned = trace.OwnedCopy();
        ValidateReply("SpectrumAnalyzerFetchSpectrum", new CatalogReply.Capture(owned), request);
        var metadata = Metadata(instrument, "SpectrumAnalyzerFetchSpectrum", request, context);
        metadata.RemoveAll(p => p.Name == "SchemaVersion");
        metadata.Add(new ResultParameter("SchemaVersion", 2));
        metadata.Add(new ResultParameter("AmplitudeUnit", owned.AmplitudeUnit == SpectrumAmplitudeUnit.Dbm ? "dBm" : "dBV"));
        metadata.Add(new ResultParameter("ReportedSweepTimeSeconds", Value(owned.ReportedSweepTimeSeconds)));
        metadata.AddRange(new IParameter[]
        {
            new ResultParameter("Representation", owned.Representation.ToString()),
            new ResultParameter("StartFrequencyHz", owned.StartHz), new ResultParameter("StopFrequencyHz", owned.StopHz),
            new ResultParameter("ResolutionBandwidthHz", owned.ResolutionBandwidthHz),
            new ResultParameter("VideoBandwidthHz", Value(owned.VideoBandwidthHz)),
            new ResultParameter("VideoFilterEnabled", owned.VideoFilterEnabled is {} filter ? filter : "Unreported"),
            new ResultParameter("ReferenceLevel", owned.ReferenceLevel), new ResultParameter("DbPerDivision", owned.DbPerDivision),
            new ResultParameter("BinWidthHz", Value(owned.BinWidthHz)),
            new ResultParameter("InputImpedanceOhms", Value(owned.InputImpedanceOhms)),
            new ResultParameter("DbmCalibrationImpedanceOhms", Value(owned.DbmCalibrationImpedanceOhms)),
        });
        Publish(results, SpectrumCaptureTable, [new("NominalFrequencyHz", owned.FrequencyHz.ToArray()), new("Amplitude", owned.Amplitudes.ToArray())], metadata);
    }
    public static void PublishQuantity(ResultSource results, string operation, Quantity value, DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        ValidateReply(operation, new CatalogReply.Numeric(value), request);
        Publish(results, QuantityTable, [new("Value", new[] { value.Value }), new("Unit", new[] { value.Unit.ToString() }),
            new("UnitSymbol", new[] { UnitSymbol(value.Unit) }), new("Status", new[] { value.Status.ToString() })], Metadata(instrument, operation, request, context));
    }
    public static void PublishCount(ResultSource results, string operation, uint value, DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        ValidateReply(operation, new CatalogReply.Count(value), request);
        Publish(results, CountTable, [new("Count", new[] { value })], Metadata(instrument, operation, request, context));
    }
    public static void PublishBoolean(ResultSource results, string operation, bool value, DeviceInstrument? instrument = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        ValidateReply(operation, new CatalogReply.State(value), request);
        Publish(results, BooleanTable, [new("Value", new[] { value })], Metadata(instrument, operation, request, context));
    }
    public static void PublishAmplitude(ResultSource results, string operation, AmplitudeReading value,
        DeviceInstrument? instrument = null, double? requestedValue = null, double? maximumError = null, CatalogRequest? request = null, OpenTapResultContext? context = null)
    {
        if (!double.IsFinite(value.Value) || !Enum.IsDefined(value.Unit) || requestedValue is {} requested && !double.IsFinite(requested)
            || maximumError is {} error && (!double.IsFinite(error) || error < 0) || requestedValue.HasValue != maximumError.HasValue) throw Invalid();
        ValidateReply(operation, new CatalogReply.Amplitude(value), request);
        if (requestedValue is {} target && (value.Unit != AmplitudeUnit.Dbm && target <= 0 || Math.Abs(value.Value - target) > maximumError!.Value)) throw Invalid();
        if (request is FunctionGeneratorProgramAmplitudeRequest programming && (requestedValue != programming.Value || maximumError != programming.MaximumError)) throw Invalid();
        var metadata = Metadata(instrument, operation, request, context);
        metadata.Add(new ResultParameter("RequestedValue", Value(requestedValue)));
        metadata.Add(new ResultParameter("MaximumProgrammingError", Value(maximumError)));
        metadata.Add(new ResultParameter("MeasuredElectricalAccuracyClaim", false));
        Publish(results, AmplitudeTable, [new("ObservedValue", new[] { value.Value }), new("AmplitudeUnit", new[] { value.Unit.ToString() })], metadata);
    }
    public static string UnitSymbol(InstrumentComponents.Drivers.Catalog.Unit unit) => unit switch
    {
        InstrumentComponents.Drivers.Catalog.Unit.Percent => "%",
        InstrumentComponents.Drivers.Catalog.Unit.PowerLineCycle => "NPLC",
        InstrumentComponents.Drivers.Catalog.Unit.Division => "div",
        _ => PhaseIResults.UnitSymbol(unit),
    };
    private static IConvertible Value(double? value) => value is {} number ? number : "Unreported";
    private static DriverException Invalid() => new(DriverErrorKind.DriverContractViolation, "Invalid typed OpenTAP result.");
}
