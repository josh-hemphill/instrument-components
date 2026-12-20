using System.Collections.Frozen;
using System.Runtime.ExceptionServices;
using InstrumentComponents.Drivers;
using static InstrumentComponents.Runtime.DriverRegistry;

namespace InstrumentComponents.Runtime;

/// <summary>Shared synchronous connection and whole-operation serialization boundary.</summary>
public sealed class DeviceHandle : IDisposable, Drivers.Catalog.ICatalogExecutor
{
    // One logical reservation covers invocation and release. Waiting acquires
    // the permit before provider or host code runs, without retaining a monitor.
    private readonly SemaphoreSlim _reservation = new(1, 1);
    private IDeviceBackend? _backend;
    private bool _needsRecovery;
    private readonly ResourceReleaseEvidence _release = new();
    public ResourceReleaseSnapshot ResourceReleaseSnapshot => _release.Snapshot;
    public bool RecoveryRequired => Volatile.Read(ref _needsRecovery);
    private bool _closeRequiresShutdown;
    private ExceptionDispatchInfo? _closeFailure;
    private int _operationThread;
    private int _waiting;
    private int _lifecycle; // 0 open, 1 resource-close requested, 3 shutdown-close requested, 2 closed.
    /// <summary>Validate a join context without requesting close, invoking I/O, or waiting.</summary>
    public void ValidateCloseJoin() => CheckReentrancy();
    /// <summary>Track this caller's pending join independently of a shared cleanup task. No I/O or close is requested.</summary>
    public IDisposable BeginCloseJoin()
    {
        CheckReentrancy();
        return ProviderInvocationContext.BeginWait(this);
    }
    public IReadOnlySet<Operation> Operations { get; }
    public int PendingOperations => Volatile.Read(ref _waiting);
    public bool ClosingRequested => Volatile.Read(ref _lifecycle) != 0;
    public MatchEvidence Evidence { get; }

    internal DeviceHandle(IDeviceBackend backend, FrozenSet<Operation> operations, MatchEvidence evidence)
    { _backend = backend; Operations = operations; Evidence = evidence; }

    private void CheckReentrancy()
    {
        ProviderInvocationContext.Reject(this);
        if (Volatile.Read(ref _operationThread) == Environment.CurrentManagedThreadId)
            throw Error(DriverErrorKind.DriverContractViolation, "Backend must not reenter its device handle.");
    }
    private void CheckLifecycle()
    {
        CheckReentrancy();
        var state = Volatile.Read(ref _lifecycle);
        if (state == 2) throw Error(DriverErrorKind.SessionClosed, "Session closed.");
        if (state != 0) throw Error(DriverErrorKind.SessionClosing, "Close requested.");
    }

    private void ReserveOperation()
    {
        Interlocked.Increment(ref _waiting);
        try
        {
            while (!_reservation.Wait(2)) InvocationCancellation.Check(false);
        }
        finally { Interlocked.Decrement(ref _waiting); }
    }

    internal T Run<T>(Operation operation, Func<IDeviceBackend, T> action, bool boundedScope = false)
    {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        CheckLifecycle();
        using var wait = ProviderInvocationContext.BeginWait(this);
        ReserveOperation();
        try
        {
            InvocationCancellation.Check(false);
            CheckLifecycle();
            if (_needsRecovery && !ExplicitRecovery(operation)) throw Error(DriverErrorKind.SessionNeedsRecovery, "Provider recovery required.");
            if (!Operations.Contains(operation)) throw Error(DriverErrorKind.UnsupportedOperation, operation.ToString());
            Volatile.Write(ref _operationThread, Environment.CurrentManagedThreadId);
            using var providerContext = ProviderInvocationContext.Enter(this);
            try
            {
                var result = action(_backend!);
                // Preserve a proven refusal even when cancellation races expiry.
                if (boundedScope && result is ScopeDispatch { Reply: null }) return result;
                InvocationCancellation.Check(true);
                if (ExplicitRecovery(operation)) _needsRecovery = false;
                return result;
            }
            catch (Exception ex)
            {
                try { if(ex is not DriverException { Kind: DriverErrorKind.CancelledBeforeDispatch }) InvocationCancellation.Check(true); }
                catch { _needsRecovery=true;throw; }
                if (ex is not DriverException { Kind: DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation or DriverErrorKind.CancelledBeforeDispatch }) _needsRecovery = true;
                throw;
            }
            finally { Volatile.Write(ref _operationThread, 0); }
        }
        finally { _reservation.Release(); }
    }

    internal static bool ExplicitRecovery(Operation operation)=>operation is Operation.CatalogDeviceClear or Operation.CatalogAbortAndReset;
    public Drivers.Catalog.CatalogReply Invoke(Drivers.Catalog.CatalogRequest request) {
        request.Validate(); return Run(Drivers.Catalog.CatalogOperations.Runtime(request.Operation), b => {
            return CatalogInvocation.Invoke(b, request);
        });
    }
    public Drivers.Catalog.CatalogReply Invoke(Drivers.Catalog.CatalogRequest request, CancellationToken cancellationToken) {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        using var scope=InvocationCancellation.Enter(cancellationToken);InvocationCancellation.Check(false);return Invoke(request);
    }
    /// <summary>One bounded PollSingle. Null proves expiry before the catalog call.
    /// Expiry at admission takes precedence over concurrent cancellation.
    /// This synchronous call observes both the ambient invocation token and the supplied token.
    /// Earlier cancellation throws a DriverException with kind CancelledBeforeDispatch.
    /// Admission includes waiting and capability lookup. The caller must check reply time.</summary>
    public Drivers.Catalog.CatalogReply? TryPollSingleBefore(InvocationDeadline deadline, CancellationToken cancellationToken = default)
        => TryScopeBefore(new Drivers.Catalog.OscilloscopePollSingleRequest(), deadline, cancellationToken).PollResult();

    /// <summary>Admit only PollSingle or AbortAcquisition. Expiry wins over cancellation at final admission.
    /// Earlier cancellation throws a DriverException with kind CancelledBeforeDispatch. The caller owns
    /// the acquisition and must still check reply time. Both ambient and supplied tokens apply.</summary>
    public ScopeDispatch TryScopeBefore(Drivers.Catalog.CatalogRequest request, InvocationDeadline deadline, CancellationToken cancellationToken = default)
    {
        ScopeDispatch.CheckRequest(request);
        ArgumentNullException.ThrowIfNull(deadline);
        var ambient = InvocationCancellation.Token;
        using var linked = ambient.CanBeCanceled && cancellationToken.CanBeCanceled && ambient != cancellationToken
            ? CancellationTokenSource.CreateLinkedTokenSource(ambient, cancellationToken) : null;
        using var scope = InvocationCancellation.Enter(linked?.Token ?? (ambient.CanBeCanceled ? ambient : cancellationToken));
        InvocationCancellation.Check(false);
        return Run<ScopeDispatch>(Drivers.Catalog.CatalogOperations.Runtime(request.Operation), backend =>
        {
            var catalog = CatalogInvocation.Resolve(backend);
            return deadline.ScopeRefusal(request, InvocationCancellation.Token)
                ?? new ScopeDispatch(CatalogInvocation.Invoke(catalog, request));
        }, boundedScope: true);
    }
    public DmmView Dmm => new(this);
    public PowerSupplyView Psu => new(this);
    internal static T Capability<T>(T? capability) where T : class => capability
        ?? throw Error(DriverErrorKind.DriverContractViolation, "Provider removed an advertised capability.");
    public void Reset() => Run(Operation.Reset, b => { Capability(b.Reset).Reset(); return true; });
    public void SetSenseMode(uint channel, SenseMode mode)
    {
        Channel(channel);
        if (!Enum.IsDefined(mode)) throw Error(DriverErrorKind.InvalidArgument, "Invalid sense mode.");
        Run(Operation.RemoteSense, b => { Capability(b.RemoteSense).SetMode(channel, mode); return true; });
    }
    public void Recover()
    {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        CheckLifecycle();
        using var wait = ProviderInvocationContext.BeginWait(this);
        ReserveOperation();
        try
        {
            CheckLifecycle();
            if (!_needsRecovery) return;
            Volatile.Write(ref _operationThread, Environment.CurrentManagedThreadId);
            using var providerContext = ProviderInvocationContext.Enter(this);
            try { _backend!.Recover(); _needsRecovery = false; }
            finally { Volatile.Write(ref _operationThread, 0); }
        }
        finally { _reservation.Release(); }
    }

    /// <summary>Nonwaiting close fence; Join is performed by Close/Dispose.</summary>
    public void RequestClose(bool requireShutdown = false)
        => Interlocked.CompareExchange(ref _lifecycle, requireShutdown ? 3 : 1, 0);

    /// <summary>Reject queued work, wait for active work, optionally shut down, always release owned resources.</summary>
    public void Close(bool requireShutdown = false)
        => CloseCore(requireShutdown, replayOutcome: true);

    private void CloseCore(bool requireShutdown, bool replayOutcome)
    {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        CheckReentrancy();
        using var closeCancellation = InvocationCancellation.Enter(CancellationToken.None);
        using var wait = ProviderInvocationContext.BeginWait(this);
        var firstRequest = Interlocked.CompareExchange(ref _lifecycle, requireShutdown ? 3 : 1, 0) == 0;
        var reportOutcome = replayOutcome || firstRequest;
        ReserveOperation();
        try
        {
            if (_backend is not { } backend)
            {
                if (reportOutcome)
                {
                    _closeFailure?.Throw();
                    if (requireShutdown && !_closeRequiresShutdown)
                        throw Error(DriverErrorKind.Shutdown, "Cannot strengthen the first close request.");
                }
                return;
            }
            reportOutcome = true; // first actual release reports failure even after an earlier fence
            _closeRequiresShutdown = Volatile.Read(ref _lifecycle) == 3;
            _backend = null;
            Volatile.Write(ref _operationThread, Environment.CurrentManagedThreadId);
            using var providerContext = ProviderInvocationContext.Enter(this);
            var failures = new List<Exception>();
            try
            {
                if (_closeRequiresShutdown && !(Operations.Contains(Operation.Shutdown) || Operations.Contains(Operation.CatalogShutdown)))
                    failures.Add(Error(DriverErrorKind.UnsupportedOperation, "Safe shutdown is not enabled for this session."));
                else if (_closeRequiresShutdown)
                {
                    var safeToShutdown = true;
                    if (_needsRecovery)
                    {
                        try { backend.Recover(); }
                        catch (Exception ex) { failures.Add(ex); safeToShutdown = false; }
                    }
                    if (safeToShutdown)
                    {
                        try { if (Operations.Contains(Operation.Shutdown)) (backend.Shutdown ?? throw Error(DriverErrorKind.UnsupportedOperation, "Safe shutdown unsupported.")).Shutdown(); else Capability(backend.Catalog).Invoke(new Drivers.Catalog.ShutdownRequest()).IntoUnit(); }
                        catch (Exception ex) { failures.Add(ex); }
                    }
                }
            }
            finally
            {
                Exception? releaseFailure = null;
                _release.Begin();
                try { backend.Dispose(); } catch (Exception ex) { releaseFailure = ex; failures.Add(ex); }
                finally { _release.Finish(releaseFailure); }
                if (failures.Count > 0)
                    _closeFailure = ExceptionDispatchInfo.Capture(new DriverException(DriverErrorKind.Shutdown, "Shutdown/resource release failed.", new AggregateException(failures)));
                Volatile.Write(ref _lifecycle, 2);
                Volatile.Write(ref _operationThread, 0);
            }
            if (reportOutcome)
            {
                _closeFailure?.Throw();
                if (requireShutdown && !_closeRequiresShutdown)
                    throw Error(DriverErrorKind.Shutdown, "Cannot strengthen the first close request.");
            }
        }
        finally { _reservation.Release(); }
    }
    /// <summary>Resource release only: no implicit reset or output commands.</summary>
    public void Dispose() => CloseCore(false, replayOutcome: false);
    internal static Measurement Validate(Measurement value)
    {
        if (!Enum.IsDefined(value.Status) || (value.Status == MeasurementStatus.Valid && !double.IsFinite(value.Value)))
            throw Error(DriverErrorKind.DriverContractViolation, "Valid measurement must be finite with a defined status.");
        return value;
    }
    internal static void Channel(uint channel)
    { if (channel == 0) throw Error(DriverErrorKind.InvalidArgument, "Channel must be positive."); }
}

public sealed class DmmView
{
    private readonly DeviceHandle _handle;
    internal DmmView(DeviceHandle handle) => _handle = handle;
    public Measurement MeasureVoltageDc(double? range = null)
    {
        if (range.HasValue && (!double.IsFinite(range.Value) || range.Value <= 0))
            throw Error(DriverErrorKind.InvalidArgument, "Range must be finite and positive.");
        return _handle.Run(Operation.MeasureVoltageDc, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Dmm).MeasureVoltageDc(range)));
    }
}

public sealed class PowerSupplyView
{
    private readonly DeviceHandle _handle;
    internal PowerSupplyView(DeviceHandle handle) => _handle = handle;
    public void SetVoltage(uint channel, double volts)
    {
        DeviceHandle.Channel(channel);
        if (!double.IsFinite(volts)) throw Error(DriverErrorKind.InvalidArgument, "Voltage must be finite.");
        _handle.Run(Operation.SetVoltage, b => { DeviceHandle.Capability(b.Psu).SetVoltage(channel, volts); return true; });
    }
    public Measurement ReadVoltage(uint channel)
    {
        DeviceHandle.Channel(channel);
        return _handle.Run(Operation.ReadVoltage, b => DeviceHandle.Validate(DeviceHandle.Capability(b.Psu).ReadVoltage(channel)));
    }
    public void OutputEnable(uint channel, bool enabled)
    {
        DeviceHandle.Channel(channel);
        _handle.Run(Operation.OutputEnable, b => { DeviceHandle.Capability(b.Psu).OutputEnable(channel, enabled); return true; });
    }
}
