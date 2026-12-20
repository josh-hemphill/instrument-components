using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using static InstrumentComponents.Runtime.DriverRegistry;

namespace InstrumentComponents.Runtime;

public sealed partial class DriverRegistry
{
    public async Task<NativeDeviceHandle> OpenNativeAsync(DeviceCandidate candidate, DriverSelection? selection = null,
        IEnumerable<Operation>? required = null, ConnectionOwnership ownership = ConnectionOwnership.Owned, CancellationToken cancellationToken = default)
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        ValidateOwnership(ownership);
        cancellationToken.ThrowIfCancellationRequested();
        var evidence = Select(candidate, selection); var registration = _registrations[evidence.DriverId];
        if (!registration.Modes.Contains(ExecutionMode.NativeAsync)) throw Error(DriverErrorKind.UnsupportedExecutionMode, "Native async unavailable.");
        FrozenSet<Operation> requested;
        using (CatalogInvocationFrame.ShadowSynchronous())
        {
            requested = (required ?? []).ToFrozenSet();
            if (!requested.IsSubsetOf(registration.Descriptor.Operations)) throw Error(DriverErrorKind.UnsupportedOperation, "Required operation outside envelope.");
        }
        ValueTask<IAsyncDeviceBackend> opening;
        using (CatalogInvocationFrame.ShadowSynchronous())
            opening = registration.Factory.OpenNativeAsync(new(candidate, ownership, requested), cancellationToken);
        var backend = await ProviderAwait.Observe(opening);
        try
        {
            using var inspection = CatalogInvocationFrame.ShadowSynchronous();
            cancellationToken.ThrowIfCancellationRequested();
            var ops = backend.Operations.ToFrozenSet();
            var invalid = !ops.IsSubsetOf(registration.Descriptor.Operations)
                || (ops.Any(o => o > Operation.Shutdown) && backend.Catalog is null)
                || (ops.Contains(Operation.MeasureVoltageDc) && backend.Dmm is null)
                || (ops.Overlaps([Operation.SetVoltage, Operation.ReadVoltage, Operation.OutputEnable]) && backend.Psu is null)
                || (ops.Contains(Operation.RemoteSense) && backend.RemoteSense is null)
                || (ops.Contains(Operation.Reset) && backend.Reset is null)
                || (ops.Contains(Operation.Shutdown) && backend.Shutdown is null);
            if (invalid) throw Error(DriverErrorKind.DriverContractViolation, "Invalid async capabilities.");
            if (!requested.IsSubsetOf(ops)) throw Error(DriverErrorKind.UnsupportedOperation, "Missing required capabilities.");
            return new(backend, ops, evidence);
        }
        catch (Exception failure)
        {
            using var cleanupShadow = CatalogInvocationFrame.ShadowSynchronous();
            try { backend.Dispose(); }
            catch (Exception cleanup) { throw new DriverException(failure is DriverException d ? d.Kind : DriverErrorKind.DriverContractViolation, "Open validation/cleanup failed.", new AggregateException(failure, cleanup)); }
            throw;
        }
    }
}

/// <summary>Async-only native connection. Close owns its task independently of its waiters.</summary>
public sealed class NativeDeviceHandle : IAsyncDisposable, Drivers.Catalog.IAsyncCatalogExecutor
{
    private sealed class Owner(NativeDeviceHandle handle, Owner? previous)
    { internal NativeDeviceHandle? Handle = handle; internal readonly Owner? Previous = previous; internal bool Active = true;
        internal void Expire() { Volatile.Write(ref Active, false); Volatile.Write(ref Handle, null); }
    }
    private static readonly AsyncLocal<Owner?> Context = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AsyncControl _state = new();
    private IAsyncDeviceBackend? _backend;
    private readonly ResourceReleaseEvidence _release = new();
    public ResourceReleaseSnapshot ResourceReleaseSnapshot => _release.Snapshot;
    /// <summary>Validate a join context without requesting close, invoking I/O, or waiting.</summary>
    public void ValidateCloseJoin() => Reentry();
    /// <summary>Track this caller's pending join independently of a shared cleanup task. No I/O or close is requested.</summary>
    public IDisposable BeginCloseJoin()
    {
        Reentry();
        return ProviderInvocationContext.BeginWait(this);
    }
    public IReadOnlySet<Operation> Operations { get; }
    public MatchEvidence Evidence { get; }
    public bool RecoveryRequired => Volatile.Read(ref _state.Recovery) != 0;
    public bool ClosingRequested => Volatile.Read(ref _state.Lifecycle) != 0;
    public int PendingOperations => Volatile.Read(ref _state.Waiting);
    internal NativeDeviceHandle(IAsyncDeviceBackend backend, FrozenSet<Operation> operations, MatchEvidence evidence)
    { _backend = backend; Operations = operations; Evidence = evidence; }
    ~NativeDeviceHandle() { try { RequestClose(); } catch { /* resource-only fallback; no protocol shutdown claim */ } }
    private void Reentry()
    {
        ProviderInvocationContext.Reject(this);
        for (var owner = Context.Value; owner is not null; owner = owner.Previous)
            if (Volatile.Read(ref owner.Active) && ReferenceEquals(owner.Handle, this)) throw Error(DriverErrorKind.DriverContractViolation, "Async backend reentry.");
    }
    private async Task Enter(CancellationToken ct)
    {
        Interlocked.Increment(ref _state.Waiting);
        try { await _gate.WaitAsync(ct).ConfigureAwait(false); }
        finally { Interlocked.Decrement(ref _state.Waiting); }
    }
    private async ValueTask<T> Run<T>(Operation operation, Func<IAsyncDeviceBackend, CancellationToken, ValueTask<T>> action,
        CancellationToken ct, bool boundedScope = false)
    {
        void CheckBeforeDispatch()
        {
            if (!boundedScope) ct.ThrowIfCancellationRequested();
            else if (ct.IsCancellationRequested) throw CatalogInvocation.ScopeCancelled();
        }

        using var shadow = CatalogInvocationFrame.Shadow();
        Reentry(); _state.Check(); CheckBeforeDispatch();
        using var wait = ProviderInvocationContext.BeginWait(this);
        try { await Enter(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (boundedScope) { throw CatalogInvocation.ScopeCancelled(); }
        Owner? owner = null;
        using var providerContext = ProviderInvocationContext.Enter(this);
        try
        {
            _state.Check(); CheckBeforeDispatch();
            if (RecoveryRequired && !DeviceHandle.ExplicitRecovery(operation)) throw Error(DriverErrorKind.SessionNeedsRecovery, "Recovery required.");
            if (!Operations.Contains(operation)) throw Error(DriverErrorKind.UnsupportedOperation, "Operation unavailable.");
            owner = new(this, Context.Value); Context.Value = owner; Volatile.Write(ref _state.Active, 1);
            try
            {
                ValueTask<T> operationTask;
                using (CatalogInvocationFrame.ShadowSynchronous()) operationTask = action(_backend!, ct);
                var result = await ProviderAwait.Observe(operationTask);
                // Preserve a proven refusal even when cancellation races expiry.
                if (boundedScope && result is ScopeDispatch { Reply: null }) return result;
                ct.ThrowIfCancellationRequested();
                if (DeviceHandle.ExplicitRecovery(operation)) Volatile.Write(ref _state.Recovery, 0);
                return result;
            }
            catch (Exception e) { if (AsyncControl.Uncertain(e)) Volatile.Write(ref _state.Recovery, 1); throw; }
        }
        finally { if (owner is not null) { owner.Expire(); Context.Value = owner.Previous; } Volatile.Write(ref _state.Active, 0); _gate.Release(); }
    }
    public async Task<Drivers.Catalog.CatalogReply> InvokeAsync(Drivers.Catalog.CatalogRequest request, CancellationToken cancellationToken = default) {
        request.Validate(); return await Run(Drivers.Catalog.CatalogOperations.Runtime(request.Operation), async (b, ct) => {
            return (await ProviderAwait.Observe(CatalogInvocation.InvokeAsync(b, request, ct))).Reply!;
        }, cancellationToken).ConfigureAwait(false);
    }
    /// <summary>One bounded PollSingle. Null proves expiry before the catalog call.
    /// Expiry at admission takes precedence over concurrent cancellation.
    /// Earlier cancellation throws a DriverException with kind CancelledBeforeDispatch.
    /// Admission includes waiting and capability lookup. The caller must check reply time.</summary>
    public ValueTask<Drivers.Catalog.CatalogReply?> TryPollSingleBeforeAsync(InvocationDeadline deadline, CancellationToken cancellationToken = default)
    {
        return Poll(TryScopeBeforeAsync(new Drivers.Catalog.OscilloscopePollSingleRequest(), deadline, cancellationToken));
        static async ValueTask<Drivers.Catalog.CatalogReply?> Poll(ValueTask<ScopeDispatch> pending)
            => (await pending.ConfigureAwait(false)).PollResult();
    }

    /// <summary>Native counterpart of <see cref="DeviceHandle.TryScopeBefore"/>. Only the supplied token applies.</summary>
    public ValueTask<ScopeDispatch> TryScopeBeforeAsync(Drivers.Catalog.CatalogRequest request, InvocationDeadline deadline, CancellationToken cancellationToken = default)
    {
        ScopeDispatch.CheckRequest(request);
        ArgumentNullException.ThrowIfNull(deadline);
        return Run<ScopeDispatch>(Drivers.Catalog.CatalogOperations.Runtime(request.Operation),
            (backend, ct) => CatalogInvocation.InvokeAsync(backend, request, ct, deadline), cancellationToken, boundedScope: true);
    }
    public ValueTask<Measurement> MeasureVoltageDcAsync(double? range = null, CancellationToken cancellationToken = default)
    {
        AsyncControl.ValidateRange(range);
        return Run(Operation.MeasureVoltageDc, async (b, ct) => DeviceHandle.Validate(await ProviderAwait.Observe(DeviceHandle.Capability(b.Dmm).MeasureVoltageDcAsync(range, ct))), cancellationToken);
    }
    public async ValueTask SetVoltageAsync(uint channel, double volts, CancellationToken cancellationToken = default)
    { AsyncControl.ValidateVoltage(channel, volts); await Run(Operation.SetVoltage, async (b, ct) => { await ProviderAwait.Observe(DeviceHandle.Capability(b.Psu).SetVoltageAsync(channel, volts, ct)); return true; }, cancellationToken).ConfigureAwait(false); }
    public ValueTask<Measurement> ReadVoltageAsync(uint channel, CancellationToken cancellationToken = default)
    { DeviceHandle.Channel(channel); return Run(Operation.ReadVoltage, async (b, ct) => DeviceHandle.Validate(await ProviderAwait.Observe(DeviceHandle.Capability(b.Psu).ReadVoltageAsync(channel, ct))), cancellationToken); }
    public async ValueTask OutputEnableAsync(uint channel, bool enabled, CancellationToken cancellationToken = default)
    { DeviceHandle.Channel(channel); await Run(Operation.OutputEnable, async (b, ct) => { await ProviderAwait.Observe(DeviceHandle.Capability(b.Psu).OutputEnableAsync(channel, enabled, ct)); return true; }, cancellationToken).ConfigureAwait(false); }
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default)
    { await Run(Operation.Reset, async (b, ct) => { await ProviderAwait.Observe(DeviceHandle.Capability(b.Reset).ResetAsync(ct)); return true; }, cancellationToken).ConfigureAwait(false); }
    public async ValueTask SetSenseModeAsync(uint channel, SenseMode mode, CancellationToken cancellationToken = default)
    {
        DeviceHandle.Channel(channel); if (!Enum.IsDefined(mode)) throw Error(DriverErrorKind.InvalidArgument, "Invalid sense mode.");
        await Run(Operation.RemoteSense, async (b, ct) => { await ProviderAwait.Observe(DeviceHandle.Capability(b.RemoteSense).SetModeAsync(channel, mode, ct)); return true; }, cancellationToken).ConfigureAwait(false);
    }
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        Reentry(); _state.Check(); cancellationToken.ThrowIfCancellationRequested(); using var wait = ProviderInvocationContext.BeginWait(this);
        await Enter(cancellationToken).ConfigureAwait(false);
        Owner? owner = null;
        using var providerContext = ProviderInvocationContext.Enter(this);
        try
        {
            _state.Check(); cancellationToken.ThrowIfCancellationRequested(); if (!RecoveryRequired) return;
            owner = new(this, Context.Value); Context.Value = owner;
            ValueTask recovery;
            using (CatalogInvocationFrame.ShadowSynchronous()) recovery = _backend!.RecoverAsync(cancellationToken);
            await ProviderAwait.Observe(recovery); cancellationToken.ThrowIfCancellationRequested(); Volatile.Write(ref _state.Recovery, 0);
        }
        finally { if (owner is not null) { owner.Expire(); Context.Value = owner.Previous; } _gate.Release(); }
    }
    public Task CloseAsync(bool requireShutdown = false, CancellationToken cancellationToken = default)
    {
        Reentry(); cancellationToken.ThrowIfCancellationRequested();
        var wait = ProviderInvocationContext.BeginWait(this);
        try { RequestClose(requireShutdown); return ProviderInvocationContext.Await(wait, _state.WaitClose(requireShutdown, cancellationToken)); }
        catch { wait.Dispose(); throw; }
    }
    /// <summary>Nonwaiting independently owned close fence. Joining remains reentry-checked.</summary>
    public void RequestClose(bool requireShutdown = false)
    {
        if (!_state.BeginClose(requireShutdown)) return;
        if (!ThreadPool.UnsafeQueueUserWorkItem(static (NativeClose work) =>
            { using var ancestry = ProviderInvocationContext.Restore(work.Ancestry); _ = work.Owner.CloseCore(work.Shutdown); }, new NativeClose(this, requireShutdown, default), preferLocal: false))
            _state.FinishClose(Error(DriverErrorKind.SessionClosed, "Cannot schedule resource close; release unverified."));
    }
    private sealed record NativeClose(NativeDeviceHandle Owner, bool Shutdown, ProviderInvocationContext.Snapshot Ancestry);
    private async Task CloseCore(bool shutdown)
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        using var closeCancellation = InvocationCancellation.Enter(CancellationToken.None);
        using var providerContext = ProviderInvocationContext.Enter(this);
        Exception? failure = null;
        try
        {
            await Enter(CancellationToken.None).ConfigureAwait(false);
            var owner = new Owner(this, Context.Value); Context.Value = owner;
            try
            {
                var backend = Interlocked.Exchange(ref _backend, null);
                var errors = new List<Exception>();
                if (backend is not null)
                {
                    try
                    {
                        if (shutdown && !(Operations.Contains(Operation.Shutdown) || Operations.Contains(Operation.CatalogShutdown))) errors.Add(Error(DriverErrorKind.UnsupportedOperation, "Shutdown disabled."));
                        else if (shutdown)
                        {
                            var recovered = true;
                            if (RecoveryRequired)
                            {
                                try
                                {
                                    ValueTask recovery;
                                    using (CatalogInvocationFrame.ShadowSynchronous()) recovery = backend.RecoverAsync();
                                    await ProviderAwait.Observe(recovery);
                                }
                                catch (Exception e) { errors.Add(e); recovered = false; }
                            }
                            if (recovered)
                            {
                                try { await ShutdownProvider(backend).ConfigureAwait(false); }
                                catch (Exception e) { errors.Add(e); }
                            }
                        }
                    }
                    finally {
                        Exception? releaseFailure = null; _release.Begin();
                        try
                        {
                            using var cleanup = CatalogInvocationFrame.ShadowSynchronous();
                            backend.Dispose();
                        }
                        catch (Exception e) { releaseFailure = e; errors.Add(e); }
                        finally { _release.Finish(releaseFailure); }
                    }
                }
                if (errors.Count > 0) failure = new DriverException(DriverErrorKind.Shutdown, "Shutdown/resource release failed.", new AggregateException(errors));
            }
            finally { owner.Expire(); Context.Value = owner.Previous; _gate.Release(); }
        }
        catch (Exception e) { failure = e; }
        _state.FinishClose(failure); GC.SuppressFinalize(this);
    }
    private async Task ShutdownProvider(IAsyncDeviceBackend backend)
    {
        if (Operations.Contains(Operation.Shutdown))
        {
            ValueTask shutdown;
            using (CatalogInvocationFrame.ShadowSynchronous())
                shutdown = DeviceHandle.Capability(backend.Shutdown).ShutdownAsync();
            await ProviderAwait.Observe(shutdown);
        }
        else
        {
            ValueTask<Drivers.Catalog.CatalogReply> shutdown;
            using (CatalogInvocationFrame.ShadowSynchronous())
                shutdown = DeviceHandle.Capability(backend.Catalog).InvokeAsync(new Drivers.Catalog.ShutdownRequest());
            (await ProviderAwait.Observe(shutdown)).IntoUnit();
        }
    }
    public ValueTask DisposeAsync() => new(CloseAsync());
}
