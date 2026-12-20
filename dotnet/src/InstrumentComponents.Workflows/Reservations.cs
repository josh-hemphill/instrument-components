using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Workflows;

/// <summary>Logical reservation only; disposal never resets, ends polling, or powers off.</summary>
public sealed partial class DeviceReservation : ICatalogExecutor, IDisposable
{
    private readonly ClientCore _core;
    private readonly ClientState.Owner _owner;
    private readonly CancellationToken _cancellation;
    private readonly CancellationToken _ambient;
    internal WorkflowOptions Options { get; }
    internal Budget Budget { get; }
    internal DeviceReservation(ClientCore core, ClientState.Owner owner, WorkflowOptions options, Budget budget, CancellationToken cancellation)
    { _core = core; _owner = owner; Options = options; Budget = budget; _cancellation = cancellation; _ambient = InvocationCancellation.Token; }
    internal IReadOnlySet<CatalogOperation> DeclaredOperations => _owner.Required;
    public ClientSnapshot Snapshot => _core.State.Snapshot;
    public IReadOnlyList<DispatchReceipt> Dispatches => _core.State.ReadDispatches(_owner);
    internal int DispatchCount => _core.State.ReadDispatchCount(_owner);
    internal DispatchReceipt? DispatchSince(int count) => _core.State.ReadDispatchSince(_owner, count);
    // A synchronous call may run under a different ambient scope than Reserve.
    // Keep both scopes active for measurement work. Cleanup has its own token.
    private CancellationTokenSource LinkMeasurementCancellation(CancellationToken caller = default)
        => CancellationTokenSource.CreateLinkedTokenSource(_cancellation, _ambient, caller, InvocationCancellation.Token);
    public CatalogReply Invoke(CatalogRequest request) => Invoke(request, default);
    public CatalogReply Invoke(CatalogRequest request, CancellationToken cancellationToken)
    {
        using var linked = LinkMeasurementCancellation(cancellationToken);
        using var result = _core.Invoke(request, _owner, linked.Token, budget: Budget);
        var value = result.RequireValue();
        Budget.Check(linked.Token);
        if (request.Operation == CatalogOperation.OscilloscopePollSingle) Budget.CheckScopeReply();
        _core.State.Accept(_owner, request.Operation);
        return value;
    }
    internal CatalogReply Readiness()
    {
        using var linked = LinkMeasurementCancellation();
        using var result = _core.InvokeReadiness(_owner, Budget, linked.Token);
        var value = result.RequireValue(); Budget.Check(linked.Token);
        _core.State.Accept(_owner, CatalogOperation.SpectrumAnalyzerReadSweepComplete);
        return value;
    }
    internal InvocationResult Cleanup(CatalogRequest request, CancellationToken token, object? subOwner = null, IReadOnlyList<ClientState.CleanupAuthority>? dependencies = null, Budget? budget = null) => _core.Invoke(request, _owner, token, subOwner: subOwner, dependencies: dependencies, budget: budget);
    public void Delay(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero || delay > TimeSpan.FromDays(1)) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Delay must be in [0,24h].");
        using var linked = LinkMeasurementCancellation(cancellationToken);
        using var active = _core.State.EnterDelay(_owner);
        Budget.Delay(delay, linked.Token);
        _core.State.ValidateOwner(_owner);
    }
    public void RetireOwnedState(bool addressedDeviceClearAuthorized, CancellationToken cancellationToken = default)
    {
        if (!addressedDeviceClearAuthorized) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "Addressed clear requires explicit authorization.");
        ClientCore.Publish(_core.Invoke(new DeviceClearRequest(), _owner, cancellationToken, retirement: true), cancellationToken);
    }
    public void Complete() => _core.State.Complete(_owner);
    internal void Quarantine() => _core.State.Quarantine(_owner);
    internal ClientSnapshot CompleteAndSnapshot() => _core.State.Complete(_owner);
    internal ClientSnapshot DisposeAndSnapshot() => _core.State.Dispose(_owner);
    internal ClientState.CleanupAuthority ClaimCleanup(object marker) => _core.State.ClaimCleanup(_owner, marker);
    internal void AcceptCleanup(CatalogOperation operation, object marker) => _core.State.Accept(_owner, operation, marker);
    public void Dispose() => _core.State.Dispose(_owner);
}
public sealed partial class AsyncDeviceReservation : IAsyncCatalogExecutor, IDisposable
{
    private readonly ClientCore _core;
    private readonly ClientState.Owner _owner;
    private readonly CancellationToken _cancellation;
    internal WorkflowOptions Options { get; }
    internal Budget Budget { get; }
    internal AsyncDeviceReservation(ClientCore core, ClientState.Owner owner, WorkflowOptions options, Budget budget, CancellationToken cancellation)
    { _core = core; _owner = owner; Options = options; Budget = budget; _cancellation = cancellation; }
    internal IReadOnlySet<CatalogOperation> DeclaredOperations => _owner.Required;
    public ClientSnapshot Snapshot => _core.State.Snapshot;
    public IReadOnlyList<DispatchReceipt> Dispatches => _core.State.ReadDispatches(_owner);
    internal int DispatchCount => _core.State.ReadDispatchCount(_owner);
    internal DispatchReceipt? DispatchSince(int count) => _core.State.ReadDispatchSince(_owner, count);
    public async Task<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellation, cancellationToken);
        using var result = await _core.InvokeAsync(request, _owner, linked.Token, budget: Budget).ConfigureAwait(false);
        var value = result.RequireValue();
        Budget.Check(linked.Token);
        if (request.Operation == CatalogOperation.OscilloscopePollSingle) Budget.CheckScopeReply();
        _core.State.Accept(_owner, request.Operation);
        return value;
    }
    internal async ValueTask<CatalogReply> ReadinessAsync()
    {
        using var result = await _core.InvokeReadinessAsync(_owner, Budget, _cancellation).ConfigureAwait(false);
        var value = result.RequireValue(); Budget.Check(_cancellation);
        _core.State.Accept(_owner, CatalogOperation.SpectrumAnalyzerReadSweepComplete);
        return value;
    }
    internal Task<InvocationResult> CleanupAsync(CatalogRequest request, CancellationToken token, object? subOwner = null, IReadOnlyList<ClientState.CleanupAuthority>? dependencies = null, Budget? budget = null) => _core.InvokeAsync(request, _owner, token, subOwner: subOwner, dependencies: dependencies, budget: budget);
    public async ValueTask DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (delay < TimeSpan.Zero || delay > TimeSpan.FromDays(1)) throw new WorkflowException(WorkflowErrorCode.InvalidPlan, "Delay must be in [0,24h].");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_cancellation, cancellationToken);
        using var active = _core.State.EnterDelay(_owner);
        await Budget.DelayAsync(delay, linked.Token).ConfigureAwait(false);
        _core.State.ValidateOwner(_owner);
    }
    public async Task RetireOwnedStateAsync(bool addressedDeviceClearAuthorized, CancellationToken cancellationToken = default)
    {
        if (!addressedDeviceClearAuthorized) throw new WorkflowException(WorkflowErrorCode.PermissionRequired, "Addressed clear requires explicit authorization.");
        ClientCore.Publish(await _core.InvokeAsync(new DeviceClearRequest(), _owner, cancellationToken, retirement: true).ConfigureAwait(false), cancellationToken);
    }
    public void Complete() => _core.State.Complete(_owner);
    internal void Quarantine() => _core.State.Quarantine(_owner);
    internal ClientSnapshot CompleteAndSnapshot() => _core.State.Complete(_owner);
    internal ClientSnapshot DisposeAndSnapshot() => _core.State.Dispose(_owner);
    internal ClientState.CleanupAuthority ClaimCleanup(object marker) => _core.State.ClaimCleanup(_owner, marker);
    internal void AcceptCleanup(CatalogOperation operation, object marker) => _core.State.Accept(_owner, operation, marker);
    public void Dispose() => _core.State.Dispose(_owner);
}
