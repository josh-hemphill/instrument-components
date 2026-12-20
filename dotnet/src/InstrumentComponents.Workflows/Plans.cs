using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

public sealed record Observation(Quantity Value, TimeSpan HostStart, TimeSpan HostEnd, DispatchReceipt Dispatch);
public sealed record ObservationSeries(Unit Unit, IReadOnlyList<Observation> Observations);
public enum CaptureRelationship { ExclusiveRecipeOnly }
public enum AcquisitionEpochEvidence { Unknown }
public sealed record ChannelCapture(uint Channel, CalibratedWaveform Waveform);
public sealed record ScopeCaptureGroup(IReadOnlyList<ChannelCapture> Channels,
    CaptureRelationship Relationship = CaptureRelationship.ExclusiveRecipeOnly,
    AcquisitionEpochEvidence BackendEpoch = AcquisitionEpochEvidence.Unknown);
public enum MetadataProvenance { Unknown, HostDeclared, BackendReported, DriverTracked, InstrumentReported, IndependentMeasurement }
public sealed record ZeroSpanCapture(ZeroSpanPlan Requested, SpectrumTimeTrace BackendReported,
    MetadataProvenance InputImpedanceProvenance = MetadataProvenance.BackendReported);

/// <summary>Only Complete exposes CompletedValue; failed recipes retain a separately labeled bounded prefix.</summary>
public sealed class WorkflowReport<T>
{
    public Guid RecipeId { get; }
    public WorkflowTermination Termination { get; }
    public T? CompletedValue { get; }
    public T? PartialPrefix { get; }
    /// <summary>Rejected payload retained only for mismatch diagnostics, never an accepted measurement.</summary>
    public T? RejectedData { get; }
    public Exception? PrimaryFailure { get; }
    public bool? CallerCancellationAtPrimaryFailure { get; }
    public IReadOnlyList<CleanupOutcome> Cleanup { get; }
    public ClientSnapshot FinalState { get; }
    public IReadOnlyList<DispatchReceipt> Dispatches { get; }
    internal WorkflowReport(Guid recipeId, WorkflowTermination termination, T? data, Exception? failure,
        IEnumerable<CleanupOutcome> cleanup, ClientSnapshot state, bool allowPartialData = true, T? rejectedData = default, IReadOnlyList<DispatchReceipt>? dispatches = null, bool? callerCancellationAtPrimaryFailure = null)
    {
        RecipeId = recipeId; Termination = termination; PrimaryFailure = failure; CallerCancellationAtPrimaryFailure = callerCancellationAtPrimaryFailure;
        CompletedValue = termination == WorkflowTermination.Complete ? data : default;
        PartialPrefix = termination != WorkflowTermination.Complete && allowPartialData ? data : default;
        RejectedData = rejectedData;
        Cleanup = Array.AsReadOnly(cleanup.ToArray()); FinalState = state; Dispatches = dispatches ?? Array.Empty<DispatchReceipt>();
    }
    public T RequireComplete() => Termination == WorkflowTermination.Complete && CompletedValue is { } value
        ? value : throw new WorkflowException(WorkflowErrorCode.Incomplete, $"Recipe ended {Termination}; partial data is not a complete result.", PrimaryFailure);
}
public sealed record ScalarSeriesPlan
{
    public CatalogRequest Request { get; }
    public Unit Unit { get; }
    public int Count { get; }
    public TimeSpan DelayAfterCompletion { get; }
    public WorkflowOptions Options { get; }
    public ScalarSeriesPlan(CatalogRequest request, Unit unit, int count, TimeSpan delayAfterCompletion, WorkflowOptions options)
    {
        ArgumentNullException.ThrowIfNull(request); ArgumentNullException.ThrowIfNull(options);
        PlanValidation.Series(count, delayAfterCompletion);
        request.Validate();
        if (!Enum.IsDefined(unit) || unit is Unit.Unknown or Unit.ConfiguredDmm or Unit.ConfiguredPower or Unit.SpectrumLogAmplitude or Unit.Temperature
            || request.Result.Kind != ReplyKind.Quantity || CatalogLifecycles.Role(request.Operation) != CatalogLifecycleRole.Atomic)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Scalar series requires an atomic finite quantity request and explicit physical unit.");
        if (!ContractValidation.PhysicalUnitMatches(request.Result.Unit, unit))
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Expected unit does not match the quantity request.");
        Request = request; Unit = unit; Count = count; DelayAfterCompletion = delayAfterCompletion; Options = options;
    }
}
public sealed record DcPollingPlan
{
    public int Count { get; }
    public TimeSpan DelayAfterCompletion { get; }
    public WorkflowOptions Options { get; }
    public DcPollingPlan(int count, TimeSpan delayAfterCompletion, bool exclusiveControl, bool zeroTriggerDelay, WorkflowOptions options)
    {
        ArgumentNullException.ThrowIfNull(options); PlanValidation.Series(count, delayAfterCompletion);
        if (!exclusiveControl || !zeroTriggerDelay) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "DC polling requires exclusive control and explicit zero-trigger-delay authority; qualified Begin verifies fixed range/NPLC, math and autozero off.");
        Count = count; DelayAfterCompletion = delayAfterCompletion; Options = options;
    }
}
public sealed record ScopeCapturePlan
{
    public IReadOnlyList<uint> Channels { get; }
    public IReadOnlyList<uint> HostDeclaredAvailableChannels { get; }
    public WaveformRepresentation? HostDeclaredRepresentation { get; }
    public WaveformRepresentation? RequiredRepresentation { get; }
    public int MaxTotalVoltageValues { get; }
    public WorkflowOptions Options { get; }
    public ScopeCapturePlan(IEnumerable<uint> channels, IEnumerable<uint> hostDeclaredAvailableChannels,
        WorkflowOptions options, int maxTotalVoltageValues = 1000000,
        WaveformRepresentation? requiredRepresentation = null, WaveformRepresentation? hostDeclaredRepresentation = null)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(channels); ArgumentNullException.ThrowIfNull(hostDeclaredAvailableChannels);
        var selected = channels.Take(17).ToArray(); var available = hostDeclaredAvailableChannels.Take(17).ToArray();
        if (selected.Length is < 1 or > 16 || selected.Any(c => c == 0) || selected.Distinct().Count() != selected.Length
            || available.Length is < 1 or > 16 || available.Any(c => c == 0) || available.Distinct().Count() != available.Length
            || selected.Except(available).Any() || maxTotalVoltageValues is < 1 or > 1000000
            || requiredRepresentation is { } r && !Enum.IsDefined(r) || hostDeclaredRepresentation is { } h && !Enum.IsDefined(h)
            || requiredRepresentation is not null && requiredRepresentation != hostDeclaredRepresentation)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Capture needs 1..16 unique available channels, bounded voltage values, and matching host representation declaration for strict representation requirements.");
        Channels = Array.AsReadOnly(selected); HostDeclaredAvailableChannels = Array.AsReadOnly(available); Options = options;
        MaxTotalVoltageValues = maxTotalVoltageValues; RequiredRepresentation = requiredRepresentation; HostDeclaredRepresentation = hostDeclaredRepresentation;
    }
}
/// <summary>Start polling after Single. The workflow timeout also covers verified abort or fetch.</summary>
public sealed record BoundedScopeCapturePlan
{
    public static IReadOnlyList<CatalogOperation> RequiredOperations { get; } = Array.AsReadOnly(new[]
    {
        CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopePollSingle,
        CatalogOperation.OscilloscopeAbortAcquisition, CatalogOperation.OscilloscopeCaptureWaveform,
    });
    public ScopeCapturePlan Capture { get; }
    public TimeSpan PollWindow { get; }
    public TimeSpan PollInterval { get; }
    public BoundedScopeCapturePlan(ScopeCapturePlan capture, TimeSpan pollWindow, TimeSpan pollInterval)
    {
        ArgumentNullException.ThrowIfNull(capture);
        if (pollWindow <= TimeSpan.Zero || pollWindow >= capture.Options.Timeout
            || pollInterval < TimeSpan.FromMilliseconds(1) || pollInterval > pollWindow
            || (pollWindow.Ticks - 1) / pollInterval.Ticks >= 1_000_000)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan,
                "Require 1 ms <= interval <= poll window < workflow timeout and at most 1M polls.");
        Capture = capture;
        PollWindow = pollWindow;
        PollInterval = pollInterval;
    }
    public WorkflowRequirements Requirements(Drivers.ExecutionMode mode) => new(mode, RequiredOperations, Capture.Channels);
}

/// <summary>A verified stop means the last accepted status was pending. It is not a DUT verdict.</summary>
public abstract record ScopeAcquisition
{
    private ScopeAcquisition() { }
    public sealed record Captured(ScopeCaptureGroup Group) : ScopeAcquisition;
    public sealed record PendingAborted : ScopeAcquisition;
}

public sealed record ZeroSpanPlan
{
    internal IReadOnlyList<CatalogRequest> Setup { get; }
    public double CarrierHz { get; }
    public double InputOhms { get; }
    public SpectrumAmplitudeUnit Unit { get; }
    public double ReferenceLevel { get; }
    public double SweepSeconds { get; }
    public TimeSpan PollInterval { get; }
    public int MaxReadinessQueries { get; }
    public WorkflowOptions Options { get; }
    public double SweepTimeToleranceSeconds { get; }
    public bool UngatedNormalModeConfirmed { get; }
    public double? DeclaredDbmCalibrationImpedanceOhms { get; }
    public ZeroSpanPlan(double carrierHz, double inputOhms, SpectrumAmplitudeUnit unit, double referenceLevel,
        double sweepSeconds, TimeSpan pollInterval, bool ungatedNormalModeConfirmed, WorkflowOptions options,
        double? declaredDbmCalibrationImpedanceOhms = null, bool requireActualImpedanceReadback = false, double sweepTimeToleranceSeconds = 0, int maxReadinessQueries = 1000000)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!double.IsFinite(carrierHz) || carrierHz <= 0 || carrierHz != Math.Truncate(carrierHz) || !double.IsFinite(inputOhms) || inputOhms <= 0
            || !Enum.IsDefined(unit) || !double.IsFinite(referenceLevel) || !double.IsFinite(sweepSeconds) || sweepSeconds <= 0
            || maxReadinessQueries is < 1 or > 1000000
            || !double.IsFinite(sweepTimeToleranceSeconds) || sweepTimeToleranceSeconds < 0
            || pollInterval <= TimeSpan.Zero || pollInterval > TimeSpan.FromDays(1)
            || inputOhms == 1000000 && unit != SpectrumAmplitudeUnit.Dbv
            || declaredDbmCalibrationImpedanceOhms is { } z && (!double.IsFinite(z) || z <= 0)
            || unit == SpectrumAmplitudeUnit.Dbm && (inputOhms is not (50 or 75) || declaredDbmCalibrationImpedanceOhms != inputOhms)
            || unit == SpectrumAmplitudeUnit.Dbv && declaredDbmCalibrationImpedanceOhms is not null)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Invalid zero-span settings or missing unit/calibration authority; 1Mohm requires dBV.");
        if (!ungatedNormalModeConfirmed) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "This nominal sweep-time recipe requires an explicit ungated normal-mode declaration.");
        if (requireActualImpedanceReadback) throw new WorkflowException(WorkflowErrorCode.UnsupportedLifecycle, "The generic metadata seam cannot establish actual input impedance readback; backend-reported settings are not a physical measurement.");
        CatalogRequest[] setup = [new SpectrumAnalyzerSetReferenceLevelRequest(referenceLevel, unit), new SpectrumAnalyzerSetInputImpedanceRequest(inputOhms),
            new SpectrumAnalyzerSetCenterFrequencyRequest(carrierHz), new SpectrumAnalyzerSetSpanRequest(0), new SpectrumAnalyzerSetSweepTimeRequest(sweepSeconds), new SpectrumAnalyzerSingleSweepRequest()];
        foreach (var request in setup) request.Validate();
        Setup = Array.AsReadOnly(setup);
        CarrierHz = carrierHz; InputOhms = inputOhms; Unit = unit; ReferenceLevel = referenceLevel; SweepSeconds = sweepSeconds;
        PollInterval = pollInterval; MaxReadinessQueries = maxReadinessQueries; SweepTimeToleranceSeconds = sweepTimeToleranceSeconds; UngatedNormalModeConfirmed = true; Options = options; DeclaredDbmCalibrationImpedanceOhms = declaredDbmCalibrationImpedanceOhms;
    }
}
internal static class PlanValidation
{
    internal static void Series(int count, TimeSpan delay)
    {
        if (count is < 1 or > 1000000 || delay < TimeSpan.Zero || delay > TimeSpan.FromDays(1))
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Series requires 1..1000000 observations and fixed delay in [0,24h].");
    }
    internal static CatalogOperation[] Requirements(IEnumerable<CatalogOperation> source)
    {
        var operations = source.Take(CatalogLifecycles.KnownOperations.Count + 1).ToArray();
        if (operations.Length > CatalogLifecycles.KnownOperations.Count) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Too many declared operations.");
        return operations;
    }
}
