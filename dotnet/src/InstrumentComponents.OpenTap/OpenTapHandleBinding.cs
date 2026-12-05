using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using OpenTap;

namespace InstrumentComponents.OpenTap;

/// <summary>Drains calls made through this resource without taking borrowed ownership.</summary>
internal sealed class OpenTapHandleBinding : ICatalogExecutor
{
    private sealed class CallContext(OpenTapHandleBinding binding, CallContext? previous)
    {
        internal readonly OpenTapHandleBinding Binding = binding;
        internal readonly CallContext? Previous = previous;
        internal bool Active = true;
    }
    private static readonly AsyncLocal<CallContext?> Context = new();
    private readonly object _gate = new();
    private readonly Func<CatalogRequest, CancellationToken, CatalogReply> _invoke;
    private readonly Action _close;
    private readonly Func<bool> _closing;
    private int _active;
    private bool _released;
    private bool _releaseComplete;
    private System.Runtime.ExceptionServices.ExceptionDispatchInfo? _releaseFailure;
    private OpenTapDevicePresentation? _presentation;
    internal OpenTapDevicePresentation? Presentation { get => Volatile.Read(ref _presentation); set => Volatile.Write(ref _presentation, value); }
    internal IReadOnlySet<Operation> Operations { get; }
    internal string DriverId { get; }
    internal string Mode { get; }
    internal DeviceHandle? SynchronousHandle { get; private init; }
    internal bool ReleaseStarted => Volatile.Read(ref _released);
    internal bool ClosingRequested => Volatile.Read(ref _released) || _closing();

    private OpenTapHandleBinding(IReadOnlySet<Operation> operations, string driverId, string mode,
        Func<CatalogRequest, CancellationToken, CatalogReply> invoke, Action close, Func<bool> closing)
    { Operations = operations; DriverId = driverId; Mode = mode; _invoke = invoke; _close = close; _closing = closing; }

    internal static OpenTapHandleBinding From(DeviceHandle handle) => new(handle.Operations, handle.Evidence.DriverId,
        "Synchronous", (request, token) => handle.Invoke(request, token), () => handle.Close(), () => handle.ClosingRequested) { SynchronousHandle = handle };

    internal static OpenTapHandleBinding From(NativeDeviceHandle handle) => new(handle.Operations, handle.Evidence.DriverId,
        "NativeAsync", (request, token) => handle.InvokeAsync(request, token).GetAwaiter().GetResult(),
        () => handle.CloseAsync(cancellationToken: CancellationToken.None).GetAwaiter().GetResult(), () => handle.ClosingRequested);

    public CatalogReply Invoke(CatalogRequest request)
    {
        var token = TapThread.Current.AbortToken;
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (ClosingRequested) throw new DriverException(DriverErrorKind.SessionClosed, "OpenTAP resource binding is closing.");
            _active++;
        }
        var context = new CallContext(this, Context.Value);
        Context.Value = context;
        try
        {
            // Sync calls observe cancellation cooperatively; native providers receive the token.
            var result = _invoke(request, token);
            token.ThrowIfCancellationRequested();
            return result;
        }
        catch (DriverException error) when (token.IsCancellationRequested
            && (error.Kind is DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch))
        {
            // OpenTAP recognizes OperationCanceledException as an aborted plan.
            // Translate SDK-reported cancellation only while this plan is
            // aborted. Other reported kinds are untouched. SDK cancellation
            // with a live plan token remains an error; causal origin is unknown.
            throw new OperationCanceledException("OpenTAP plan aborted after driver cancellation.", error, token);
        }
        finally
        {
            context.Active = false;
            Context.Value = context.Previous;
            lock (_gate) { _active--; Monitor.PulseAll(_gate); }
        }
    }

    internal void RejectActiveLifecycleChange()
    {
        for (var current = Context.Value; current is not null; current = current.Previous)
            if (current.Active && ReferenceEquals(current.Binding, this))
                throw new DriverException(DriverErrorKind.DriverContractViolation, "Cannot change this resource lifecycle from its active operation.");
    }

    internal void Release(bool ownsHandle)
    {
        RejectActiveLifecycleChange();
        lock (_gate)
        {
            if (_released)
            {
                while (!_releaseComplete) Monitor.Wait(_gate);
                _releaseFailure?.Throw();
                return;
            }
            _released = true;
            // Cancellation of a plan or waiter is not evidence that native I/O drained.
            while (_active != 0) Monitor.Wait(_gate);
        }
        try { if (ownsHandle) _close(); }
        catch (Exception error) { _releaseFailure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error); throw; }
        finally { lock (_gate) { _releaseComplete = true; Monitor.PulseAll(_gate); } }
    }
}
