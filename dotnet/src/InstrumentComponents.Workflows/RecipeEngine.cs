using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

internal abstract class RecipeSession : IDisposable
{
    private (Exception Failure, DispatchReceipt Receipt)? _failedAttempt;
    internal DispatchReceipt? FailedAttempt(Exception failure) => _failedAttempt is { } attempt && ReferenceEquals(attempt.Failure, failure) ? attempt.Receipt : null;
    protected async ValueTask<CatalogReply> TrackAttempt(Func<ValueTask<CatalogReply>> invoke)
    {
        var before = DispatchCount;
        try { return await invoke().ConfigureAwait(false); }
        catch (Exception error)
        {
            // Only evidence produced by this exact failing call belongs to this failure.
            // A local budget/clock failure must never inherit another call's receipt.
            if (DispatchSince(before) is { ValueValidated: false } receipt)
                _failedAttempt = (error, receipt);
            throw;
        }
    }
    internal abstract ClientSnapshot Snapshot { get; }
    internal abstract IReadOnlyList<DispatchReceipt> Dispatches { get; }
    internal abstract int DispatchCount { get; }
    internal abstract DispatchReceipt? DispatchSince(int count);
    internal abstract Budget Budget { get; }
    internal abstract WorkflowOptions Options { get; }
    internal abstract ValueTask<CatalogReply> Invoke(CatalogRequest request);
    internal abstract ValueTask Delay(TimeSpan delay);
    internal abstract ValueTask<CatalogReply> Readiness();
    internal abstract ValueTask<InvocationResult> Cleanup(CatalogRequest request, CancellationToken token, Budget budget);
    internal abstract ClientSnapshot CompleteAndSnapshot();
    internal abstract ClientSnapshot DisposeAndSnapshot();
    internal abstract void Quarantine();
    public abstract void Dispose();
}
internal sealed class SyncRecipeSession(DeviceReservation reservation) : RecipeSession
{
    internal override ClientSnapshot Snapshot => reservation.Snapshot;
    internal override IReadOnlyList<DispatchReceipt> Dispatches => reservation.Dispatches;
    internal override int DispatchCount => reservation.DispatchCount;
    internal override DispatchReceipt? DispatchSince(int count) => reservation.DispatchSince(count);
    internal override Budget Budget => reservation.Budget;
    internal override WorkflowOptions Options => reservation.Options;
    internal override ValueTask<CatalogReply> Invoke(CatalogRequest request) => TrackAttempt(() => new(reservation.Invoke(request)));
    internal override ValueTask Delay(TimeSpan delay) { reservation.Delay(delay); return ValueTask.CompletedTask; }
    internal override ValueTask<CatalogReply> Readiness() => TrackAttempt(() => new(reservation.Readiness()));
    internal override ValueTask<InvocationResult> Cleanup(CatalogRequest request, CancellationToken token, Budget budget) => new(reservation.Cleanup(request, token, budget: budget));
    internal override ClientSnapshot CompleteAndSnapshot() => reservation.CompleteAndSnapshot();
    internal override ClientSnapshot DisposeAndSnapshot() => reservation.DisposeAndSnapshot();
    internal override void Quarantine() => reservation.Quarantine();
    public override void Dispose() => reservation.Dispose();
}
internal sealed class AsyncRecipeSession(AsyncDeviceReservation reservation) : RecipeSession
{
    internal override ClientSnapshot Snapshot => reservation.Snapshot;
    internal override IReadOnlyList<DispatchReceipt> Dispatches => reservation.Dispatches;
    internal override int DispatchCount => reservation.DispatchCount;
    internal override DispatchReceipt? DispatchSince(int count) => reservation.DispatchSince(count);
    internal override Budget Budget => reservation.Budget;
    internal override WorkflowOptions Options => reservation.Options;
    internal override ValueTask<CatalogReply> Invoke(CatalogRequest request) => TrackAttempt(() => new(reservation.InvokeAsync(request)));
    internal override ValueTask Delay(TimeSpan delay) => reservation.DelayAsync(delay);
    internal override ValueTask<CatalogReply> Readiness() => TrackAttempt(reservation.ReadinessAsync);
    internal override ValueTask<InvocationResult> Cleanup(CatalogRequest request, CancellationToken token, Budget budget) => new(reservation.CleanupAsync(request, token, budget: budget));
    internal override ClientSnapshot CompleteAndSnapshot() => reservation.CompleteAndSnapshot();
    internal override ClientSnapshot DisposeAndSnapshot() => reservation.DisposeAndSnapshot();
    internal override void Quarantine() => reservation.Quarantine();
    public override void Dispose() => reservation.Dispose();
}
internal static class RecipeEngine
{
    internal static readonly CatalogOperation[] PollRequirements = [CatalogOperation.DmmBeginVoltageDcPolling, CatalogOperation.DmmPollVoltageDc, CatalogOperation.DmmEndVoltageDcPolling];
    internal static readonly CatalogOperation[] ScopeRequirements = [CatalogOperation.OscilloscopeSingle, CatalogOperation.OscilloscopeWaitSingle, CatalogOperation.OscilloscopeCaptureWaveform];
    internal static readonly CatalogOperation[] SweepRequirements = [CatalogOperation.SpectrumAnalyzerSetReferenceLevel, CatalogOperation.SpectrumAnalyzerSetInputImpedance, CatalogOperation.SpectrumAnalyzerSetCenterFrequency,
        CatalogOperation.SpectrumAnalyzerSetSpan, CatalogOperation.SpectrumAnalyzerSetSweepTime, CatalogOperation.SpectrumAnalyzerSingleSweep, CatalogOperation.SpectrumAnalyzerReadSweepComplete, CatalogOperation.SpectrumAnalyzerFetchCompletedTimeTrace];
    private static WorkflowTermination Termination(Exception? failure, bool callerStopped) => failure switch
    {
        null => WorkflowTermination.Complete,
        WorkflowException { Code: WorkflowErrorCode.Deadline } => WorkflowTermination.Deadline,
        OperationCanceledException when callerStopped => WorkflowTermination.Cancelled,
        DriverException { Kind: DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch } when callerStopped => WorkflowTermination.Cancelled,
        _ => WorkflowTermination.Failed,
    };
    private static bool StopAtFailure(Exception failure, RecipeSession session, CancellationToken token, DispatchReceipt? exactDispatch = null)
    {
        if ((failure is OperationCanceledException or DriverException { Kind: DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch })
            && (exactDispatch ?? session.FailedAttempt(failure)) is { ValueValidated: false } dispatch) return dispatch.CallerCancellation;
        return token.IsCancellationRequested;
    }
    private static WorkflowReport<T> Finish<T>(Guid recipeId, RecipeSession session, T? data, Exception? failure, IReadOnlyList<CleanupOutcome> cleanup, CancellationToken token, bool allowPartialData = true, T? rejectedData = default, bool? primaryCallerStopped = null)
    {
        if (failure is not null) primaryCallerStopped ??= StopAtFailure(failure, session, token);
        if (failure is null)
        {
            try { session.Budget.Check(token); }
            catch (Exception stopped) { failure = stopped; primaryCallerStopped = StopAtFailure(stopped, session, token); }
        }
        ClientSnapshot? final = null;
        var snapshot = session.Snapshot;
        if ((snapshot.Backend is BackendOwnership.None or BackendOwnership.SweepConsumed
                || failure is null && snapshot.Backend == BackendOwnership.ScopeComplete)
            && snapshot.Health is not (ClientHealth.Quarantined or ClientHealth.Closing or ClientHealth.Closed))
        {
            try { final = session.CompleteAndSnapshot(); }
            catch (Exception completion) { failure ??= completion; session.Quarantine(); }
        }
        else if (failure is null)
            failure = new WorkflowException(WorkflowErrorCode.Incomplete, "Recipe could not complete ownership; retained state and skipped cleanup are not a complete result.");
        final ??= session.DisposeAndSnapshot();
        return new(recipeId, Termination(failure, primaryCallerStopped ?? token.IsCancellationRequested), data, failure, cleanup, final, allowPartialData, rejectedData, session.Dispatches, primaryCallerStopped);
    }
    internal static async Task<WorkflowReport<ObservationSeries>> Series(RecipeSession session, CatalogRequest request,
        Unit unit, int count, TimeSpan delay, bool polling, CancellationToken token)
    {
        var recipeId = Guid.NewGuid(); var accepted = new List<Observation>();
        var cleanup = new List<CleanupOutcome>(); Exception? failure = null; bool? primaryCallerStopped = null;
        try
        {
            if (polling) (await session.Invoke(new DmmBeginVoltageDcPollingRequest(true, true)).ConfigureAwait(false)).IntoUnit();
            for (int i = 0; i < count; i++)
            {
                session.Budget.Check(token);
                var start = session.Budget.Elapsed;
                var value = (await session.Invoke(request).ConfigureAwait(false)).IntoQuantity();
                var end = session.Budget.Elapsed;
                session.Budget.Check(token);
                if (value.Unit != unit) throw new WorkflowException(WorkflowErrorCode.MetadataMismatch, "Returned scalar unit differs from explicit series unit.");
                accepted.Add(new(value, start, end, session.Snapshot.LastDispatch ?? throw new DriverException(DriverErrorKind.DriverContractViolation, "Missing scalar dispatch receipt.")));
                if (i + 1 < count) await session.Delay(delay).ConfigureAwait(false);
            }
        }
        catch (Exception error) { failure = error; primaryCallerStopped = StopAtFailure(error, session, token); }
        if (polling)
        {
            var state = session.Snapshot;
            if (state.Backend == BackendOwnership.PollingActive && state.Health is not (ClientHealth.Quarantined or ClientHealth.Closing or ClientHealth.Closed))
            {
                Exception? endFailure = null; DispatchReceipt? endDispatch = null;
                bool endAttempted = false;
                using var stop = new CancellationTokenSource(session.Options.CleanupTimeout);
                try
                {
                    var budget = new Budget(session.Options, cleanup: true);
                    budget.Check(stop.Token);
                    using var ended = await session.Cleanup(new DmmEndVoltageDcPollingRequest(), stop.Token, budget).ConfigureAwait(false);
                    endDispatch = ended.Receipt;
                    endAttempted = true; // runtime/API admission, not proof of a wire transfer
                    ended.RequireValue().IntoUnit();
                    budget.Check(stop.Token);
                }
                catch (Exception error) {
                    endFailure = stop.IsCancellationRequested && (error is OperationCanceledException or DriverException { Kind: DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch })
                        ? new WorkflowException(WorkflowErrorCode.Deadline, "Polling End exceeded its independent cleanup deadline.", error) : error;
                    if (failure is null) { failure = endFailure; primaryCallerStopped = StopAtFailure(endFailure, session, token, endDispatch); } session.Quarantine();
                }
                cleanup.Add(new("EndVoltageDcPolling", endAttempted, endFailure is null, null, endFailure,
                    session.Snapshot.Backend == BackendOwnership.Unknown ? CleanupDisposition.Unknown : null, endDispatch, session.Snapshot.Binding));
            }
            else if (state.Backend != BackendOwnership.None)
                cleanup.Add(new("EndVoltageDcPolling", false, false, "Backend ownership or host authority is unresolved; no End/replay attempted.", null));
        }
        var series = new ObservationSeries(unit, Array.AsReadOnly(accepted.ToArray()));
        return Finish(recipeId, session, series, failure, cleanup, token, primaryCallerStopped: primaryCallerStopped);
    }
    private static async Task FetchChannels(RecipeSession session, ScopeCapturePlan plan, List<ChannelCapture> captures, CancellationToken token)
    {
        int total = 0;
        foreach (var channel in plan.Channels)
        {
            var waveform = (await session.Invoke(new OscilloscopeCaptureWaveformRequest(channel)).ConfigureAwait(false)).IntoCalibratedWaveform();
            if (plan.HostDeclaredRepresentation is { } representation && waveform.Representation != representation)
                throw new WorkflowException(WorkflowErrorCode.MetadataMismatch, "Captured representation differs from host preconfiguration declaration.");
            total = checked(total + waveform.Volts.Count);
            if (total > plan.MaxTotalVoltageValues) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Capture exceeds accepted voltage-value bound.");
            session.Budget.Check(token);
            captures.Add(new(channel, waveform));
        }
        session.Budget.Check(token);
    }
    internal static async Task<WorkflowReport<ScopeCaptureGroup>> Capture(RecipeSession session, ScopeCapturePlan plan, CancellationToken token)
    {
        var recipeId = Guid.NewGuid(); var captures = new List<ChannelCapture>(); Exception? failure = null; bool? primaryCallerStopped = null;
        try
        {
            (await session.Invoke(new OscilloscopeSingleRequest()).ConfigureAwait(false)).IntoUnit();
            (await session.Invoke(new OscilloscopeWaitSingleRequest()).ConfigureAwait(false)).IntoUnit();
            await FetchChannels(session, plan, captures, token).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; primaryCallerStopped = StopAtFailure(error, session, token); }
        return Finish(recipeId, session, new ScopeCaptureGroup(Array.AsReadOnly(captures.ToArray())), failure, [], token, primaryCallerStopped: primaryCallerStopped);
    }
    private static async ValueTask WaitScope(RecipeSession session, TimeSpan start, TimeSpan delay)
    {
        await session.Delay(delay).ConfigureAwait(false);
        if (session.Budget.Elapsed < start + delay)
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Scope delay ended before the next poll was allowed.");
    }
    internal static async Task<WorkflowReport<ScopeAcquisition>> CaptureBounded(
        RecipeSession session, BoundedScopeCapturePlan plan, CancellationToken token)
    {
        var recipeId = Guid.NewGuid();
        ScopeAcquisition? outcome = null;
        Exception? failure = null;
        try
        {
            (await session.Invoke(new OscilloscopeSingleRequest()).ConfigureAwait(false)).IntoUnit();
            var deadline = session.Budget.BeginScopeWindow(plan.PollWindow);
            var pending = false;
            while (true)
            {
                bool ready;
                try { ready = (await session.Invoke(new OscilloscopePollSingleRequest()).ConfigureAwait(false)).IntoBoolean(); }
                catch (WorkflowException error) when (pending && error.Code == WorkflowErrorCode.Deadline &&
                    session.FailedAttempt(error) is { Operation: CatalogOperation.OscilloscopePollSingle,
                        Disposition: DispatchDisposition.NeverDispatched, DeadlineBeforeDispatch: true,
                        BackendStarted: false, ValueValidated: false, ProviderTerminal: true, RuntimeRecoveryRequired: false })
                {
                    break;
                }
                var elapsed = session.Budget.SampledElapsed;
                if (ready)
                {
                    var captures = new List<ChannelCapture>();
                    await FetchChannels(session, plan.Capture, captures, token).ConfigureAwait(false);
                    outcome = new ScopeAcquisition.Captured(new(Array.AsReadOnly(captures.ToArray())));
                    break;
                }

                pending = true;
                session.Budget.RequirePollInterval(deadline, plan.PollInterval);
                var remaining = deadline - elapsed;
                var delay = remaining < plan.PollInterval ? remaining : plan.PollInterval;
                if (delay > TimeSpan.Zero)
                    await WaitScope(session, elapsed, delay).ConfigureAwait(false);
                if (deadline - session.Budget.SampledElapsed < plan.PollInterval) break;
            }
            if (outcome is null)
            {
                // A pending observation with no later dispatch. Finish any short
                // tail off the bus, then use the outer workflow budget for stop.
                session.Budget.Check(token);
                var now = session.Budget.SampledElapsed;
                if (now < deadline) await WaitScope(session, now, deadline - now).ConfigureAwait(false);
                (await session.Invoke(new OscilloscopeAbortAcquisitionRequest()).ConfigureAwait(false)).IntoUnit();
                outcome = new ScopeAcquisition.PendingAborted();
            }
        }
        catch (Exception error) { failure = error; }
        return Finish(recipeId, session, outcome, failure, [], token, allowPartialData: false);
    }

    internal static async Task<WorkflowReport<ZeroSpanCapture>> ZeroSpan(RecipeSession session, ZeroSpanPlan plan, CancellationToken token)
    {
        var recipeId = Guid.NewGuid(); ZeroSpanCapture? capture = null, rejected = null; Exception? failure = null; bool? primaryCallerStopped = null;
        try
        {
            // Unit FIRST: selecting high impedance before dBV can be refused by a qualified backend.
            foreach (var request in plan.Setup)
                (await session.Invoke(request).ConfigureAwait(false)).IntoUnit();
            int queries = 0;
            while (true)
            {
                if (queries++ >= plan.MaxReadinessQueries) throw new WorkflowException(WorkflowErrorCode.Deadline, "Readiness query count budget exhausted; retained sweep remains fenced.");
                if ((await session.Readiness().ConfigureAwait(false)).IntoBoolean()) break;
                if (queries >= plan.MaxReadinessQueries) throw new WorkflowException(WorkflowErrorCode.Deadline, "Readiness query count budget exhausted; retained sweep remains fenced.");
                await session.Delay(plan.PollInterval).ConfigureAwait(false);
            }
            var trace = (await session.Invoke(new SpectrumAnalyzerFetchCompletedTimeTraceRequest()).ConfigureAwait(false)).IntoSpectrumTimeTrace();
            if (trace.CarrierHz != plan.CarrierHz || trace.AmplitudeUnit != plan.Unit || trace.InputImpedanceOhms != plan.InputOhms
                || trace.DbmCalibrationImpedanceOhms != plan.DeclaredDbmCalibrationImpedanceOhms || trace.ReferenceLevel != plan.ReferenceLevel || Math.Abs(trace.ReportedSweepTimeSeconds - plan.SweepSeconds) > plan.SweepTimeToleranceSeconds)
            {
                rejected = new(plan, trace);
                throw new WorkflowException(WorkflowErrorCode.MetadataMismatch, "Requested and backend-reported zero-span settings differ; no measured impedance claim is made.");
            }
            // Explicit tolerance permits declared display quantization; preserve both values.
            session.Budget.Check(token);
            capture = new(plan, trace);
        }
        catch (Exception error) { failure = error; primaryCallerStopped = StopAtFailure(error, session, token); if (session.Snapshot.Backend != BackendOwnership.None) session.Quarantine(); }
        return Finish(recipeId, session, capture, failure, [], token, allowPartialData: false, rejectedData: rejected, primaryCallerStopped: primaryCallerStopped);
    }
    internal static T Blocking<T>(Task<T> completed)
    {
        if (!completed.IsCompleted) throw new InvalidOperationException("Blocking recipe unexpectedly selected an async execution seam.");
        return completed.GetAwaiter().GetResult();
    }
}
