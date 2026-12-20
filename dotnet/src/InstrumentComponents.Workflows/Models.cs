using System.Diagnostics;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;

namespace InstrumentComponents.Workflows;

public enum WorkflowErrorCode { Busy, Reserved, Closing, Quarantined, InvalidOwner, UnsupportedLifecycle, InvalidPlan, Deadline, Incomplete, PermissionRequired, MetadataMismatch, PrerequisiteRevoked }
public sealed class WorkflowException(WorkflowErrorCode code, string message, Exception? inner = null) : Exception(message, inner)
{
    public WorkflowErrorCode Code { get; } = code;
}
public enum BackendOwnership { None, PollingActive, ScopePending, ScopeComplete, SweepPending, SweepComplete, SweepConsumed, Unknown, Closed }
public enum ClientHealth { Idle, Reserved, Active, Quarantined, Closing, Closed }
public enum DispatchDisposition { NeverDispatched, Completed, UncertainAfterDispatch }
public enum WorkflowTermination { Complete, Cancelled, Deadline, Failed }
public sealed record BindingContext(Guid ClientId, string DriverId, Endpoint Endpoint, ExecutionMode Mode, ConnectionOwnership Ownership);
public sealed record DispatchReceipt(CatalogOperation Operation, DispatchDisposition Disposition,
    bool ValueValidated, bool ProviderTerminal, bool RuntimeRecoveryRequired,
    bool CallerCancellation, Guid? RuntimeGeneration = null, long? JobId = null,
    bool? RuntimeAdmissionAttempted = null, bool? BackendStarted = null, bool? DriverReportedCancelledBeforeDispatch = null, bool DeadlineBeforeDispatch = false, CatalogRequest? ActualRequest = null);
public sealed record ClientCloseReceipt(BindingContext Binding, bool Requested, bool CloseCompleted,
    bool? RequireShutdown, ResourceReleaseSnapshot Resource, Exception? CloseFailure, Exception? ObservationFailure = null)
{
    public bool Draining => Requested && !Resource.ResourceTerminal;
}
public sealed record ClientSnapshot(BindingContext Binding, ClientHealth Health, BackendOwnership Backend,
    bool CallActive, DispatchReceipt? LastDispatch);
public enum CleanupDisposition { Succeeded, Failed, SkippedUnsafe, Unknown }
public sealed record CleanupOutcome(string Step, bool Attempted, bool Succeeded, string? SkipReason, Exception? Failure, CleanupDisposition? ExplicitDisposition = null, DispatchReceipt? Dispatch = null, BindingContext? TargetBinding = null)
{
    public CleanupDisposition Disposition => ExplicitDisposition ?? (Succeeded ? CleanupDisposition.Succeeded : Attempted ? CleanupDisposition.Failed : CleanupDisposition.SkippedUnsafe);
}

/// <summary>Host monotonic time and delay only. Delay never owns a provider transaction.</summary>
public interface IWorkflowClock
{
    TimeSpan Now { get; }
    void Delay(TimeSpan delay, CancellationToken cancellationToken);
    ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}
public sealed class MonotonicWorkflowClock : IWorkflowClock
{
    public static MonotonicWorkflowClock Instance { get; } = new();
    private MonotonicWorkflowClock() { }
    public TimeSpan Now => Stopwatch.GetElapsedTime(0);
    public void Delay(TimeSpan delay, CancellationToken cancellationToken)
    {
        var start = Now;
        cancellationToken.ThrowIfCancellationRequested();
        for (var remaining = delay; remaining > TimeSpan.Zero; remaining = delay - (Now - start))
        {
            cancellationToken.WaitHandle.WaitOne(WaitMilliseconds(remaining));
            cancellationToken.ThrowIfCancellationRequested();
        }
    }
    public async ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        var start = Now;
        cancellationToken.ThrowIfCancellationRequested();
        for (var remaining = delay; remaining > TimeSpan.Zero; remaining = delay - (Now - start))
            await Task.Delay(WaitMilliseconds(remaining), cancellationToken).ConfigureAwait(false);
    }
    // WaitOne and Task.Delay truncate TimeSpan to milliseconds. Round up and
    // recheck elapsed time so a scheduler wakeup cannot shorten a fractional tail.
    private static int WaitMilliseconds(TimeSpan remaining)
        => checked((int)(1 + (remaining.Ticks - 1) / TimeSpan.TicksPerMillisecond));
}
public sealed record WorkflowOptions
{
    public TimeSpan Timeout { get; }
    public TimeSpan CleanupTimeout { get; }
    public IWorkflowClock Clock { get; }
    /// <summary>Optional start coordinate in this same monotonic clock. Forward budgets
    /// share it; cleanup always starts a fresh independent window.</summary>
    public TimeSpan? ForwardOrigin { get; }
    public WorkflowOptions WithForwardOrigin(TimeSpan origin) => new(Timeout, CleanupTimeout, Clock, origin);
    public WorkflowOptions(TimeSpan timeout, TimeSpan? cleanupTimeout = null, IWorkflowClock? clock = null)
        : this(timeout, cleanupTimeout, clock, null) { }
    private WorkflowOptions(TimeSpan timeout, TimeSpan? cleanupTimeout, IWorkflowClock? clock, TimeSpan? forwardOrigin)
    {
        Timeout = timeout; CleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(5);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromDays(1)
            || CleanupTimeout <= TimeSpan.Zero || CleanupTimeout > TimeSpan.FromSeconds(600))
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Workflow timeout must be in (0,24h], cleanup timeout in (0,600s].");
        if (forwardOrigin < TimeSpan.Zero) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Forward origin must be nonnegative.");
        Clock = clock ?? MonotonicWorkflowClock.Instance; ForwardOrigin = forwardOrigin;
    }
}
internal sealed class Budget
{
    private readonly WorkflowOptions _options;
    private readonly TimeSpan _limit;
    private readonly TimeSpan _origin;
    private TimeSpan _last;
    private TimeSpan? _scopeDeadline, _scopeAdmission;
    internal Budget(WorkflowOptions options, bool cleanup = false)
    {
        _options = options; _limit = cleanup ? options.CleanupTimeout : options.Timeout;
        _last = options.Clock.Now;
        _origin = cleanup ? _last : options.ForwardOrigin ?? _last;
        if (_last < TimeSpan.Zero || _origin < TimeSpan.Zero || _origin > _last)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Clock must be nonnegative and forward origin must not be in the future.");
    }
    private sealed class AdmissionClock(Budget budget) : IInvocationClock
    { public TimeSpan Now => budget.Elapsed + budget._origin; }
    internal InvocationDeadline Deadline(IInvocationAdmission? admission = null) => new(new AdmissionClock(this), _origin, _limit, _last, admission);
    internal bool PollExpired(CatalogRequest request)
        => request is OscilloscopePollSingleRequest && _scopeAdmission is { } end && SampledElapsed >= end;
    internal InvocationDeadline? DispatchDeadline(CatalogRequest request, IInvocationAdmission? workerGate)
    {
        if (request is OscilloscopePollSingleRequest && _scopeAdmission is { } end)
            return new(new AdmissionClock(this), _origin, end < _limit ? end : _limit, _last, workerGate);
        // Manual polls and every verified abort use the original workflow budget.
        return workerGate is not null || request is OscilloscopePollSingleRequest or OscilloscopeAbortAcquisitionRequest
            ? Deadline(workerGate) : null;
    }
    internal TimeSpan Elapsed
    {
        get
        {
            var now = _options.Clock.Now;
            if (now < _last) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Workflow clock regressed.");
            _last = now;
            return now - _origin;
        }
    }
    // Only the bounded recipe owns this reservation budget. One window per recipe.
    internal TimeSpan BeginScopeWindow(TimeSpan window)
    {
        if (_scopeDeadline is not null)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Scope window already started.");
        // Apply the interval margin to the earlier deadline even if Single
        // consumed most of the workflow budget.
        var elapsed = Elapsed;
        var deadline = _limit - elapsed < window ? _limit : elapsed + window;
        _scopeDeadline = _scopeAdmission = deadline;
        return deadline;
    }
    // Subsequent polls need a full interval left. Admission is exclusive,
    // so include the last valid instant when exactly one interval remains.
    internal void RequirePollInterval(TimeSpan deadline, TimeSpan interval)
        => _scopeAdmission = deadline - interval + TimeSpan.FromTicks(1);
    internal TimeSpan SampledElapsed => _last - _origin;
    internal void CheckScopeReply()
    {
        if (_scopeDeadline is { } deadline && SampledElapsed > deadline)
            throw new WorkflowException(WorkflowErrorCode.Deadline, "Scope status arrived after the poll window.");
    }
    internal TimeSpan Remaining
    {
        get
        {
            var elapsed = Elapsed;
            if (elapsed >= _limit) throw new WorkflowException(WorkflowErrorCode.Deadline, "Workflow deadline expired; an in-flight bounded provider call may overrun it.");
            return _limit - elapsed;
        }
    }
    internal CatalogRequest PrepareReadiness(CatalogRequest request)
    {
        double? seconds = request switch { SpectrumAnalyzerReadSweepCompleteRequest ready => ready.TimeoutSeconds ?? 600, SpectrumAnalyzerWaitOpcWithTimeoutRequest wait => wait.Seconds, _ => null };
        if (seconds is null) return request;
        var milliseconds = Math.Min(InvocationDeadline.WholeReadinessMilliseconds(seconds.Value), Math.Min(600000, Remaining.Ticks / TimeSpan.TicksPerMillisecond));
        if (milliseconds < 1) throw new WorkflowException(WorkflowErrorCode.Deadline, "Less than one whole millisecond remains; no readiness query admitted.");
        return request is SpectrumAnalyzerReadSweepCompleteRequest ? new SpectrumAnalyzerReadSweepCompleteRequest(milliseconds / 1000d) : new SpectrumAnalyzerWaitOpcWithTimeoutRequest(milliseconds / 1000d);
    }
    internal void Check(CancellationToken token) { token.ThrowIfCancellationRequested(); _ = Remaining; token.ThrowIfCancellationRequested(); }
    internal void Delay(TimeSpan delay, CancellationToken token)
    {
        var remaining = Remaining;
        token.ThrowIfCancellationRequested();
        _options.Clock.Delay(delay < remaining ? delay : remaining, token);
        Check(token);
    }
    internal async ValueTask DelayAsync(TimeSpan delay, CancellationToken token)
    {
        var remaining = Remaining;
        token.ThrowIfCancellationRequested();
        await _options.Clock.DelayAsync(delay < remaining ? delay : remaining, token).ConfigureAwait(false);
        Check(token);
    }
}
internal sealed record InvocationResult(CatalogReply? Value, Exception? Failure, DispatchReceipt Receipt) : IDisposable
{
    private IDisposable? _frontend;
    internal IDisposable? Frontend => _frontend;
    internal InvocationResult AttachFrontend(IDisposable frontend) { _frontend = frontend; return this; }
    public void Dispose() => Interlocked.Exchange(ref _frontend, null)?.Dispose();
    internal CatalogReply RequireValue()
    {
        if (Failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(Failure).Throw();
        return Value ?? throw new DriverException(DriverErrorKind.DriverContractViolation, "Missing validated result.");
    }
}
