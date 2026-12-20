using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
namespace InstrumentComponents.Workflows;

internal abstract class ClientTransport
{
    internal abstract IReadOnlySet<Operation> Operations { get; }
    internal abstract MatchEvidence Evidence { get; }
    internal abstract ResourceReleaseSnapshot ReleaseSnapshot { get; }
    internal abstract bool RecoveryRequired { get; }
    internal abstract ExecutionMode Mode { get; }
    internal virtual InvocationResult Invoke(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
        => throw new DriverException(DriverErrorKind.UnsupportedExecutionMode, "Blocking calls are unavailable on this client.");
    internal virtual Task<InvocationResult> InvokeAsync(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
        => throw new DriverException(DriverErrorKind.UnsupportedExecutionMode, "Async calls are unavailable on this client.");
    internal abstract void ValidateCloseJoin();
    internal abstract IDisposable BeginCloseJoin();
    internal abstract void RequestClose(bool shutdown);
    internal virtual void Close(bool shutdown) => throw new DriverException(DriverErrorKind.UnsupportedExecutionMode, "Blocking close unavailable.");
    internal virtual Task CloseAsync(bool shutdown) => throw new DriverException(DriverErrorKind.UnsupportedExecutionMode, "Async close unavailable.");
    protected static InvocationResult Success(CatalogRequest request, CatalogReply reply, CancellationToken token)
        => new(reply, null, new(request.Operation, DispatchDisposition.Completed, true, true, false, token.IsCancellationRequested,
            RuntimeAdmissionAttempted: true, BackendStarted: true, DriverReportedCancelledBeforeDispatch: false, ActualRequest: request));
    protected static InvocationResult ScopeResult(CatalogRequest request, ScopeDispatch dispatch, CancellationToken token)
        => dispatch.Reply is { } reply ? Success(request, reply, token)
            : ScopeRefused(request, token, runtimeAttempted: true, dispatch.Cancellation);
    internal static InvocationResult ScopeRefused(CatalogRequest request, CancellationToken token, bool runtimeAttempted, DriverException? cancellation = null)
        => new(null, (Exception?)cancellation ?? new WorkflowException(WorkflowErrorCode.Deadline, "Scope operation expired at provider admission."),
            new(request.Operation, DispatchDisposition.NeverDispatched, false, true, false, token.IsCancellationRequested,
                RuntimeAdmissionAttempted: runtimeAttempted, BackendStarted: false, DriverReportedCancelledBeforeDispatch: false, DeadlineBeforeDispatch: cancellation is null));
    protected static InvocationResult Failure(CatalogRequest request, Exception error, CancellationToken token, bool recoveryRequired)
    {
        bool untouched = error is DriverException { Kind: DriverErrorKind.CancelledBeforeDispatch };
        return new(null, error, new(request.Operation, untouched ? DispatchDisposition.NeverDispatched : DispatchDisposition.UncertainAfterDispatch, false, true, recoveryRequired, token.IsCancellationRequested));
    }
    protected static InvocationResult Terminal(CatalogRequest request, WorkerInvocationReceipt<CatalogReply> receipt)
        => new(receipt.Value, receipt.DeadlineBeforeDispatch && receipt.Error is { } expired
            ? new WorkflowException(WorkflowErrorCode.Deadline, "Workflow expired at worker backend admission; no provider call occurred.", expired) : receipt.Error, new(request.Operation,
            receipt.ValueValidated && receipt.Error is null ? DispatchDisposition.Completed
                : !receipt.BackendStarted || receipt.DriverReportedCancelledBeforeDispatch ? DispatchDisposition.NeverDispatched : DispatchDisposition.UncertainAfterDispatch,
            receipt.ValueValidated, receipt.ProviderTerminal, receipt.RecoveryRequired, receipt.CallerCancellation, receipt.Generation, receipt.JobId,
            receipt.RuntimeAdmissionAttempted, receipt.BackendStarted, receipt.DriverReportedCancelledBeforeDispatch, receipt.DeadlineBeforeDispatch, receipt.ActualRequest));
}
internal sealed class SyncTransport(DeviceHandle handle) : ClientTransport
{
    internal override IReadOnlySet<Operation> Operations => handle.Operations;
    internal override MatchEvidence Evidence => handle.Evidence;
    internal override ResourceReleaseSnapshot ReleaseSnapshot => handle.ResourceReleaseSnapshot;
    internal override bool RecoveryRequired => handle.RecoveryRequired;
    internal override ExecutionMode Mode => ExecutionMode.Sync;
    internal override InvocationResult Invoke(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
    {
        try
        {
            if (deadline is not null)
                return ScopeResult(request, handle.TryScopeBefore(request, deadline, token), token);
            return Success(request, handle.Invoke(request, token), token);
        }
        catch (Exception e) { return Failure(request, e, token, handle.RecoveryRequired); }
    }
    internal override void ValidateCloseJoin() => handle.ValidateCloseJoin();
    internal override IDisposable BeginCloseJoin() => handle.BeginCloseJoin();
    internal override void RequestClose(bool shutdown) => handle.RequestClose(shutdown);
    internal override void Close(bool shutdown) => handle.Close(shutdown);
}
internal sealed class NativeTransport(NativeDeviceHandle handle) : ClientTransport
{
    internal override IReadOnlySet<Operation> Operations => handle.Operations;
    internal override MatchEvidence Evidence => handle.Evidence;
    internal override ResourceReleaseSnapshot ReleaseSnapshot => handle.ResourceReleaseSnapshot;
    internal override bool RecoveryRequired => handle.RecoveryRequired;
    internal override ExecutionMode Mode => ExecutionMode.NativeAsync;
    internal override async Task<InvocationResult> InvokeAsync(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
    {
        try
        {
            if (deadline is not null)
                return ScopeResult(request, await handle.TryScopeBeforeAsync(request, deadline, token).ConfigureAwait(false), token);
            return Success(request, await handle.InvokeAsync(request, token).ConfigureAwait(false), token);
        }
        catch (Exception e) { return Failure(request, e, token, handle.RecoveryRequired); }
    }
    internal override void ValidateCloseJoin() => handle.ValidateCloseJoin();
    internal override IDisposable BeginCloseJoin() => handle.BeginCloseJoin();
    internal override void RequestClose(bool shutdown) => handle.RequestClose(shutdown);
    internal override Task CloseAsync(bool shutdown) => handle.CloseAsync(shutdown);
}
internal sealed class WorkerTransport(WorkerDeviceHandle handle) : ClientTransport
{
    internal override IReadOnlySet<Operation> Operations => handle.Operations;
    internal override MatchEvidence Evidence => handle.Evidence;
    internal override ResourceReleaseSnapshot ReleaseSnapshot => handle.ResourceReleaseSnapshot;
    internal override bool RecoveryRequired => handle.RecoveryRequired;
    internal override ExecutionMode Mode => ExecutionMode.WorkerAsync;
    internal override InvocationResult Invoke(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
    { try { return Terminal(request, handle.InvokeAndDrainAsync(request, token, deadline).GetAwaiter().GetResult()); } catch (Exception e) { return Failure(request, e, token, handle.RecoveryRequired); } }
    internal override async Task<InvocationResult> InvokeAsync(CatalogRequest request, CancellationToken token, InvocationDeadline? deadline = null)
    { try { return Terminal(request, await handle.InvokeAndDrainAsync(request, token, deadline).ConfigureAwait(false)); } catch (Exception e) { return Failure(request, e, token, handle.RecoveryRequired); } }
    internal override void ValidateCloseJoin() => handle.ValidateCloseJoin();
    internal override IDisposable BeginCloseJoin() => handle.BeginCloseJoin();
    internal override void RequestClose(bool shutdown) => handle.RequestClose(shutdown);
    internal override void Close(bool shutdown) => handle.Close(shutdown);
    internal override Task CloseAsync(bool shutdown) => handle.CloseAsync(shutdown);
}
internal sealed class ClientCore
{
    internal ClientTransport Transport { get; }
    internal ClientState State { get; }
    internal DriverRegistrationSnapshot Registration { get; }
    internal static DriverSelection FreezeSelection(DriverSelection? selection)
        => selection is null ? new() : selection with { Preferences = selection.Preferences?.ToFrozenDictionary(StringComparer.Ordinal) };
    internal static IReadOnlyList<Operation> FreezeRequired(IEnumerable<Operation>? required)
    {
        var max = Enum.GetValues<Operation>().Length;
        var copy = (required ?? []).Take(max + 1).ToArray();
        if (copy.Length > max || copy.Any(operation => !Enum.IsDefined(operation)))
            throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Required operations must be a bounded known operation list.");
        return Array.AsReadOnly(copy);
    }
    internal ClientCore(ClientTransport transport, DeviceCandidate candidate, ConnectionOwnership ownership, DriverRegistrationSnapshot registration)
    {
        Transport = transport;
        Registration = registration;
        State = new(new(Guid.NewGuid(), transport.Evidence.DriverId,
            new(candidate.Endpoint.Scheme, candidate.Endpoint.Address), transport.Mode, ownership), transport.Operations);
    }
    internal InvocationResult Invoke(CatalogRequest request, ClientState.Owner? owner, CancellationToken token, bool retirement = false, object? subOwner = null, Budget? budget = null, IReadOnlyList<ClientState.CleanupAuthority>? dependencies = null)
    {
        token.ThrowIfCancellationRequested();
        var permit = State.Admit(request, owner, retirement, subOwner);
        InvocationResult result; bool started = false;
        try
        {
            if (PrepareDispatch(ref request, permit, budget, dependencies, token, out var deadline) is { } refusal)
                result = refusal;
            else
            {
                started = true;
                result = Transport.Invoke(request, token, deadline);
            }
        }
        catch (Exception failure) { result = started ? Unexpected(request, failure, token) : Local(request.Operation, failure, token); }
        State.Finish(permit, result, retirement);
        return result.AttachFrontend(permit);
    }
    internal async Task<InvocationResult> InvokeAsync(CatalogRequest request, ClientState.Owner? owner, CancellationToken token, bool retirement = false, object? subOwner = null, Budget? budget = null, IReadOnlyList<ClientState.CleanupAuthority>? dependencies = null)
    {
        token.ThrowIfCancellationRequested();
        var permit = State.Admit(request, owner, retirement, subOwner);
        InvocationResult result; bool started = false;
        try
        {
            if (PrepareDispatch(ref request, permit, budget, dependencies, token, out var deadline) is { } refusal)
                result = refusal;
            else
            {
                started = true;
                result = await Transport.InvokeAsync(request, token, deadline).ConfigureAwait(false);
            }
        }
        catch (Exception failure) { result = started ? Unexpected(request, failure, token) : Local(request.Operation, failure, token); }
        State.Finish(permit, result, retirement);
        return result.AttachFrontend(permit);
    }
    private InvocationResult? PrepareDispatch(ref CatalogRequest request, ClientState.Permit permit, Budget? budget,
        IReadOnlyList<ClientState.CleanupAuthority>? dependencies, CancellationToken token, out InvocationDeadline? deadline)
    {
        deadline = null;
        budget?.Check(token);
        if (budget?.PollExpired(request) == true)
            return ClientTransport.ScopeRefused(request, token, runtimeAttempted: false);
        if (Transport.Mode != ExecutionMode.WorkerAsync && budget is not null) request = budget.PrepareReadiness(request);
        State.ProviderStarting(permit, dependencies);
        deadline = budget?.DispatchDeadline(request,
            Transport.Mode == ExecutionMode.WorkerAsync ? new ActorAdmission(State, permit, dependencies) : null);
        return null;
    }
    private sealed class ActorAdmission(ClientState state, ClientState.Permit permit, IReadOnlyList<ClientState.CleanupAuthority>? dependencies) : IInvocationAdmission
    { public void Validate() => state.ProviderStarting(permit, dependencies, actorPending: true); }
    private InvocationResult Local(CatalogOperation operation, Exception failure, CancellationToken token)
        => new(null, failure, new(operation, DispatchDisposition.NeverDispatched, false, true, Transport.RecoveryRequired, token.IsCancellationRequested,
            RuntimeAdmissionAttempted: false, BackendStarted: false, DriverReportedCancelledBeforeDispatch: false,
            DeadlineBeforeDispatch: failure is WorkflowException { Code: WorkflowErrorCode.Deadline }));
    private (CatalogRequest Request, ClientState.Permit Permit) BeginReadiness(ClientState.Owner owner, Budget budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var operation = CatalogOperation.SpectrumAnalyzerReadSweepComplete;
        var permit = State.Admit(new SpectrumAnalyzerReadSweepCompleteRequest(null), owner);
        try
        {
            budget.Check(token);
            CatalogRequest request = new SpectrumAnalyzerReadSweepCompleteRequest(null);
            if (Transport.Mode != ExecutionMode.WorkerAsync) request = budget.PrepareReadiness(request);
            token.ThrowIfCancellationRequested();
            request.Validate();
            return (request, permit); // no clock callback/queue between final bound sample and runtime call
        }
        catch (Exception failure)
        {
            State.Finish(permit, Local(operation, failure, token));
            permit.Dispose();
            throw;
        }
    }
    internal InvocationResult InvokeReadiness(ClientState.Owner owner, Budget budget, CancellationToken token)
    {
        var (request, permit) = BeginReadiness(owner, budget, token);
        InvocationResult result; bool started = false;
        try { State.ProviderStarting(permit); started = true; result = Transport.Invoke(request, token, Transport.Mode == ExecutionMode.WorkerAsync ? budget.Deadline() : null); }
        catch (Exception failure) { result = started ? Unexpected(request, failure, token) : Local(request.Operation, failure, token); }
        State.Finish(permit, result);
        return result.AttachFrontend(permit);
    }
    internal async Task<InvocationResult> InvokeReadinessAsync(ClientState.Owner owner, Budget budget, CancellationToken token)
    {
        var (request, permit) = BeginReadiness(owner, budget, token);
        InvocationResult result; bool started = false;
        try { State.ProviderStarting(permit); started = true; result = await Transport.InvokeAsync(request, token, Transport.Mode == ExecutionMode.WorkerAsync ? budget.Deadline() : null).ConfigureAwait(false); }
        catch (Exception failure) { result = started ? Unexpected(request, failure, token) : Local(request.Operation, failure, token); }
        State.Finish(permit, result);
        return result.AttachFrontend(permit);
    }
    private static InvocationResult Unexpected(CatalogRequest request, Exception failure, CancellationToken token)
        => new(null, failure, new(request.Operation, DispatchDisposition.UncertainAfterDispatch, false, true, true, token.IsCancellationRequested));
    private Exception? _closeFailure;
    private readonly object _closeGate = new();
    private TaskCompletionSource? _closeObservation;
    private int _observationScheduled;
    private Exception? _observationFailure;
    internal ClientCloseReceipt CloseReceipt
    {
        get
        {
            while (true)
            {
                var state = State.CloseState;
                var release = Transport.ReleaseSnapshot;
                var failure = Volatile.Read(ref _closeFailure);
                var observationFailure = Volatile.Read(ref _observationFailure);
                if (state.Version != State.CloseState.Version) continue;
                return new(State.Binding, state.Requested, state.Completed, state.Policy, release, failure, observationFailure);
            }
        }
    }
    internal void RequestClose(bool shutdown)
    {
        var policy = State.RequestClose(shutdown); Transport.RequestClose(policy);
        if (Transport.Mode != ExecutionMode.Sync) ObserveRequestedClose(policy);
    }
    private void ObserveRequestedClose(bool policy)
    {
        if (Interlocked.CompareExchange(ref _observationScheduled, 1, 0) != 0) return;
        // RequestClose is permitted in a provider callback; its independent
        // observer must not join inline in that callback's logical scope.
        if (!ThreadPool.UnsafeQueueUserWorkItem(static (CloseObservation work) => { _ = work.Core.ObserveCloseOnce(work.Policy); },
            new CloseObservation(this, policy), preferLocal: false))
        {
            Interlocked.Exchange(ref _observationScheduled, 0);
            Interlocked.CompareExchange(ref _observationFailure, new DriverException(DriverErrorKind.SessionClosing, "Close observation could not be scheduled; join remains available."), null);
        }
    }
    private sealed record CloseObservation(ClientCore Core, bool Policy);
    internal void Close(bool shutdown)
    {
        using var join = Transport.BeginCloseJoin();
        var policy = State.RequestClose(shutdown); Transport.RequestClose(policy);
        try { Transport.Close(policy); }
        catch (Exception failure) { Interlocked.CompareExchange(ref _closeFailure, failure, null); throw; }
        finally { ObserveRelease(); }
        if (shutdown && !policy) throw new DriverException(DriverErrorKind.Shutdown, "The first close request did not authorize protocol shutdown.");
    }
    internal Task CloseAsync(bool shutdown, CancellationToken token = default)
    {
        var join = Transport.BeginCloseJoin(); // every waiter, including later joins
        try
        {
            var policy = State.RequestClose(shutdown); Transport.RequestClose(policy);
            return Join(join, ObserveCloseOnce(policy), shutdown && !policy, token);
        }
        catch { join.Dispose(); throw; }
    }
    private Task ObserveCloseOnce(bool policy)
    {
        TaskCompletionSource observation; bool start = false;
        lock (_closeGate)
        {
            if (_closeObservation is null) { _closeObservation = new(TaskCreationOptions.RunContinuationsAsynchronously); start = true; }
            observation = _closeObservation;
        }
        if (start)
        {
            _ = observation.Task.ContinueWith(static task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (!ThreadPool.UnsafeQueueUserWorkItem(static (ObserverStart work) => { _ = work.Core.ObserveCloseInto(work.Completion, work.Policy); },
                new ObserverStart(this, observation, policy), preferLocal: false))
            {
                var failure = new DriverException(DriverErrorKind.SessionClosing, "Close observer could not be scheduled.");
                Interlocked.CompareExchange(ref _observationFailure, failure, null);
                observation.TrySetException(failure);
            }
        }
        return observation.Task;
    }
    private sealed record ObserverStart(ClientCore Core, TaskCompletionSource Completion, bool Policy);
    private async Task ObserveCloseInto(TaskCompletionSource observation, bool policy)
    {
        Exception? error = null;
        try { await Transport.CloseAsync(policy).ConfigureAwait(false); }
        catch (Exception failure) { error = failure; Interlocked.CompareExchange(ref _closeFailure, failure, null); }
        finally { ObserveRelease(); }
        if (error is null) observation.TrySetResult(); else observation.TrySetException(error);
    }
    private void ObserveRelease()
    {
        var release = Transport.ReleaseSnapshot;
        if (release.ResourceTerminal) State.Closed(release.ResourceReleased);
    }
    private static async Task Join(IDisposable join, Task terminal, bool policyMismatch, CancellationToken token)
    {
        using (join) await terminal.WaitAsync(token).ConfigureAwait(false); // cancel only this waiter; observation still owns actual drain
        if (policyMismatch) throw new DriverException(DriverErrorKind.Shutdown, "The first close request did not authorize protocol shutdown.");
    }
    internal static CatalogReply Publish(InvocationResult result, CancellationToken token)
    { using (result) { var value = result.RequireValue(); token.ThrowIfCancellationRequested(); return value; } }
}
/// <summary>
/// Owns a freshly registry-opened private handle. Exclusion covers this client and
/// its generated views, not other handles, processes, or front-panel changes.
/// No runtime/backend handle is exposed. Admission is nonwaiting.
/// </summary>
public sealed partial class SyncDeviceClient : ICatalogExecutor, IDisposable
{
    private readonly ClientCore _core;
    private SyncDeviceClient(ClientCore core) { _core = core; }
    public BindingContext Binding => _core.State.Binding;
    public IReadOnlySet<Operation> Operations => _core.State.Operations;
    internal DriverRegistrationSnapshot Registration => _core.Registration;
    public ClientSnapshot Snapshot => _core.State.Snapshot;
    public ClientCloseReceipt CloseReceipt => _core.CloseReceipt;
    public static SyncDeviceClient Open(DriverRegistry registry, DeviceCandidate candidate, DriverSelection? selection = null,
        IEnumerable<Operation>? required = null, ConnectionOwnership ownership = ConnectionOwnership.Owned)
    {
        selection = ClientCore.FreezeSelection(selection); required = ClientCore.FreezeRequired(required);
        var registration = registry.Inspect(candidate, selection);
        InvocationCancellation.Check(false);
        var handle = registry.Open(candidate, selection, required, ExecutionMode.Sync, ownership);
        try { InvocationCancellation.Check(true); return new(new(new SyncTransport(handle), candidate, ownership, registration)); }
        catch (Exception primary)
        {
            try { handle.Close(); }
            catch (Exception cleanup) { throw new DriverException(DriverErrorKind.DriverContractViolation, "Client open or cleanup failed.", new AggregateException(primary, cleanup)); }
            throw;
        }
    }
    public CatalogReply Invoke(CatalogRequest request) => Invoke(request, default);
    public CatalogReply Invoke(CatalogRequest request, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        return ClientCore.Publish(_core.Invoke(request, null, linked.Token), linked.Token);
    }
    public DeviceReservation Reserve(IEnumerable<CatalogOperation> required, WorkflowOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(required);
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new Budget(options); budget.Check(cancellationToken);
        var owner = _core.State.Reserve(PlanValidation.Requirements(required).ToFrozenSet());
        return new(_core, owner, options, budget, cancellationToken);
    }
    public void RetireOwnedState(bool addressedDeviceClearAuthorized, CancellationToken cancellationToken = default)
    {
        if (!addressedDeviceClearAuthorized) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "Addressed device clear requires explicit host authorization; resource-only close is available.");
        ClientCore.Publish(_core.Invoke(new DeviceClearRequest(), null, cancellationToken, retirement: true), cancellationToken);
    }
    public void RequestClose(bool requireShutdown = false) => _core.RequestClose(requireShutdown);
    public void JoinClose(bool requireShutdown = false) => _core.Close(requireShutdown);
    public void Dispose() => JoinClose();
}
/// <summary>Genuine native or drain-aware worker execution; no sync-over-native bridge.</summary>
public sealed partial class AsyncDeviceClient : IAsyncCatalogExecutor, IAsyncDisposable
{
    private readonly ClientCore _core;
    private AsyncDeviceClient(ClientCore core) { _core = core; }
    public BindingContext Binding => _core.State.Binding;
    public IReadOnlySet<Operation> Operations => _core.State.Operations;
    internal DriverRegistrationSnapshot Registration => _core.Registration;
    public ClientSnapshot Snapshot => _core.State.Snapshot;
    public ClientCloseReceipt CloseReceipt => _core.CloseReceipt;
    public static async Task<AsyncDeviceClient> OpenNativeAsync(DriverRegistry registry, DeviceCandidate candidate, DriverSelection? selection = null,
        IEnumerable<Operation>? required = null, ConnectionOwnership ownership = ConnectionOwnership.Owned, CancellationToken cancellationToken = default)
    {
        selection = ClientCore.FreezeSelection(selection); required = ClientCore.FreezeRequired(required);
        var registration = registry.Inspect(candidate, selection);
        return new(new(new NativeTransport(await registry.OpenNativeAsync(candidate, selection, required, ownership, cancellationToken).ConfigureAwait(false)), candidate, ownership, registration));
    }
    public static async Task<AsyncDeviceClient> OpenWorkerAsync(DriverRegistry registry, DeviceCandidate candidate, DriverSelection? selection = null,
        IEnumerable<Operation>? required = null, ConnectionOwnership ownership = ConnectionOwnership.Owned, CancellationToken cancellationToken = default)
    {
        selection = ClientCore.FreezeSelection(selection); required = ClientCore.FreezeRequired(required);
        var registration = registry.Inspect(candidate, selection);
        return new(new(new WorkerTransport(await registry.OpenWorkerAsync(candidate, selection, required, ownership, cancellationToken).ConfigureAwait(false)), candidate, ownership, registration));
    }
    public async Task<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
        => ClientCore.Publish(await _core.InvokeAsync(request, null, cancellationToken).ConfigureAwait(false), cancellationToken);
    /// <summary>Available only on worker clients; native clients refuse before admission.</summary>
    public CatalogReply InvokeBlocking(CatalogRequest request, CancellationToken cancellationToken = default)
    {
        if (Binding.Mode != ExecutionMode.WorkerAsync) throw new DriverException(DriverErrorKind.UnsupportedExecutionMode, "Blocking calls require worker execution.");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(InvocationCancellation.Token, cancellationToken);
        return ClientCore.Publish(_core.Invoke(request, null, linked.Token), linked.Token);
    }
    public AsyncDeviceReservation Reserve(IEnumerable<CatalogOperation> required, WorkflowOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options); ArgumentNullException.ThrowIfNull(required);
        cancellationToken.ThrowIfCancellationRequested();
        var budget = new Budget(options); budget.Check(cancellationToken);
        var owner = _core.State.Reserve(PlanValidation.Requirements(required).ToFrozenSet());
        return new(_core, owner, options, budget, cancellationToken);
    }
    public async Task RetireOwnedStateAsync(bool addressedDeviceClearAuthorized, CancellationToken cancellationToken = default)
    {
        if (!addressedDeviceClearAuthorized) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "Addressed device clear requires explicit host authorization; resource-only close is available.");
        ClientCore.Publish(await _core.InvokeAsync(new DeviceClearRequest(), null, cancellationToken, retirement: true).ConfigureAwait(false), cancellationToken);
    }
    public void RequestClose(bool requireShutdown = false) => _core.RequestClose(requireShutdown);
    public Task JoinCloseAsync(bool requireShutdown = false, CancellationToken cancellationToken = default) => _core.CloseAsync(requireShutdown, cancellationToken);
    public ValueTask DisposeAsync() => new(JoinCloseAsync());
}
