namespace InstrumentComponents.IO;

internal sealed class LineLifetime
{
    private sealed class Frame(LineLifetime owner, Frame? previous, PortCancellation? activation = null)
    {
        internal readonly LineLifetime Owner = owner;
        internal readonly Frame? Previous = previous;
        internal bool Active = true;
        internal readonly PortCancellation? Activation = activation;
    }
    private static readonly AsyncLocal<Frame?> Current = new();
    [ThreadStatic] private static Frame? _threadCurrent;
    private readonly object _gate = new();
    private bool _busy, _closing, _closed, _poisoned;
    private LineOperation? _active;
    private TaskCompletionSource _operation = Completed();
    private TaskCompletionSource? _close;
    private Exception? _signalFailure;
    internal bool Quarantined { get { lock (_gate) return _poisoned; } }
    internal bool Closed { get { lock (_gate) return _closed; } }
    internal bool Closing { get { lock (_gate) return _closing; } }
    internal Exception? CallbackFailure { get { lock (_gate) return _signalFailure; } }
    private static TaskCompletionSource Completed()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
    }
    internal LineOperation Enter(CancellationToken token, bool signalProvider)
    {
        if (token.IsCancellationRequested)
            throw Error(LineErrorCode.CancelledBeforeDispatch, "Canceled before line admission.",
                new OperationCanceledException(token));
        lock (_gate)
        {
            if (_closing) throw Error(LineErrorCode.SessionClosed, "Line session is closing.");
            if (_poisoned) throw Error(LineErrorCode.SessionQuarantined, "Explicit peer-boundary recovery is required.");
            if (_busy) throw Error(LineErrorCode.Busy, "Another exchange owns this line session.");
            var operation = new LineOperation(this, token, signalProvider);
            _operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _busy = true;
            return _active = operation;
        }
    }
    // This permit is the dispatch-vs-close linearization point. Once granted,
    // the one bounded call is in flight, even if its thread has not run it yet.
    internal void Permit(LineOperation operation, bool wire)
    {
        lock (_gate)
        {
            operation.CallerToken.ThrowIfCancellationRequested();
            if (_closing) throw new OperationCanceledException("Close requested.");
            if (!ReferenceEquals(_active, operation))
                throw Error(LineErrorCode.ProviderContractViolation, "Operation is no longer admitted.");
            if (wire) operation.MarkAttempted();
        }
    }
    internal void Commit(LineOperation operation)
    {
        lock (_gate)
        {
            operation.CallerToken.ThrowIfCancellationRequested();
            if (_closing) throw new OperationCanceledException("Close won before result acceptance.");
        }
    }
    internal void Poison() { lock (_gate) _poisoned = true; }
    internal Task<Exception?> Drain(LineOperation operation)
    {
        lock (_gate) { if (ReferenceEquals(_active, operation)) _active = null; }
        return operation.DrainAsync();
    }
    internal void Leave(Exception? signalFailure)
    {
        lock (_gate)
        {
            _signalFailure ??= signalFailure;
            _busy = false;
            _operation.TrySetResult();
        }
    }
    internal void RequestClose()
    {
        LineOperation? operation;
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            operation = _active;
        }
        operation?.RequestSignal(); // only queues; provider callbacks never run here
    }
    internal IDisposable Scope(PortCancellation? activation = null)
    {
        var frame = new Frame(this, Current.Value, activation);
        Current.Value = frame;
        return new ExitFrame(frame);
    }
    private sealed class ExitFrame(Frame frame) : IDisposable
    {
        public void Dispose()
        {
            if (frame.Activation is null) Volatile.Write(ref frame.Active, false);
            Current.Value = frame.Previous;
        }
    }
    internal IDisposable ProviderCall()
    {
        var frame = new Frame(this, _threadCurrent);
        _threadCurrent = frame;
        return new ExitThreadFrame(frame);
    }
    private sealed class ExitThreadFrame(Frame frame) : IDisposable
    {
        public void Dispose() => _threadCurrent = frame.Previous;
    }
    internal void RejectReentry()
    {
        for (var frame = _threadCurrent; frame is not null; frame = frame.Previous)
            if (ReferenceEquals(frame.Owner, this))
                throw Error(LineErrorCode.Busy, "Provider must not join its own synchronous callback.");
        for (var frame = Current.Value; frame is not null; frame = frame.Previous)
            if (Volatile.Read(ref frame.Active) && (frame.Activation?.Active ?? true) && ReferenceEquals(frame.Owner, this))
                throw Error(LineErrorCode.Busy, "Provider must not join its own exchange or close.");
    }
    internal void JoinCloseSync(Action release)
    {
        RejectReentry();
        RequestClose();
        Task prior;
        TaskCompletionSource completion;
        bool first;
        lock (_gate)
        {
            first = _close is null;
            completion = _close ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            prior = _operation.Task;
        }
        if (first)
        {
            try
            {
                prior.GetAwaiter().GetResult();
                using (Scope()) using (ProviderCall()) release();
                lock (_gate) _closed = true;
                completion.TrySetResult();
            }
            catch (Exception error) { Poison(); completion.TrySetException(error); }
        }
        completion.Task.GetAwaiter().GetResult();
    }
    internal Task JoinCloseAsync(Func<ValueTask> release)
    {
        RejectReentry();
        RequestClose();
        Task prior;
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_close is not null) return _close.Task;
            _close = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            prior = _operation.Task;
        }
        if (!ThreadPool.UnsafeQueueUserWorkItem(
                static (CloseWork work) => { _ = work.Owner.CloseCore(work.Prior, work.Release, work.Completion); },
                new CloseWork(this, prior, release, completion), preferLocal: false))
            completion.TrySetException(Error(LineErrorCode.Transport, "Cannot schedule owned close."));
        return completion.Task;
    }
    private sealed record CloseWork(LineLifetime Owner, Task Prior,
        Func<ValueTask> Release, TaskCompletionSource Completion);
    private async Task CloseCore(Task prior, Func<ValueTask> release, TaskCompletionSource completion)
    {
        try
        {
            await prior.ConfigureAwait(false);
            using (Scope())
            {
                ValueTask released;
                using (ProviderCall()) released = release();
                await released.ConfigureAwait(false);
            }
            lock (_gate) _closed = true;
            completion.TrySetResult(); // earlier exchange errors are not new resource-close failures
        }
        catch (Exception error)
        {
            Poison();
            completion.TrySetException(error);
        }
    }
    internal static LineExchangeException Error(LineErrorCode code, string message, Exception? inner = null)
        => new(code, message, inner);
}

// Each operation owns provider cancellation. Caller and close ingress only queue
// a signal. UnsafeRegister provider callbacks therefore run under our guard too.
internal sealed class LineOperation
{
    private readonly LineLifetime _owner;
    private readonly SignalRelay? _signal;
    private readonly CancellationTokenRegistration _registration;
    private readonly object _gate = new();
    private Task<Exception?>? _drain;
    private int _attempted;
    internal CancellationToken CallerToken { get; }
    internal PortCancellation ProviderCancellation => _signal!.Cancellation;
    internal bool Attempted => Volatile.Read(ref _attempted) != 0;
    internal bool StopRequested => CallerToken.IsCancellationRequested || _owner.Closing;
    internal LineOperation(LineLifetime owner, CancellationToken callerToken, bool signalProvider)
    {
        _owner = owner;
        CallerToken = callerToken;
        if (signalProvider)
        {
            _signal = new SignalRelay(owner, callerToken);
            _registration = callerToken.UnsafeRegister(static relay => ((SignalRelay)relay!).Request(), _signal);
        }
    }
    internal bool IsCallbackFailure(Exception? failure) => _signal?.Cancellation.IsCallbackFailure(failure) ?? false;
    internal void MarkAttempted() => Volatile.Write(ref _attempted, 1);
    internal void RequestSignal() => _signal?.Request();
    internal void CheckStop()
    {
        if (StopRequested) throw new OperationCanceledException("Line operation stopped.");
    }
    internal Task<Exception?> DrainAsync()
    {
        lock (_gate) return _drain ??= DrainCore();
    }
    private async Task<Exception?> DrainCore()
    {
        if (_signal is null) return null; // sync ports have no provider callback dispatch
        _registration.Dispose(); // callback only queues, never runs provider code
        var signal = _signal.Seal();
        await signal.ConfigureAwait(false);
        await _signal.Cancellation.SealAsync().ConfigureAwait(false);
        // The wrapper observes both CTS-dispatched and inline late callbacks.
        // Prefer it over CTS's wrapping AggregateException to avoid duplication.
        var failure = _signal.Cancellation.FailureEvidence(_signal.Failure);
        _signal.Dispose();
        return failure;
    }
    private sealed class SignalRelay : IDisposable
    {
        private readonly LineLifetime _owner;
        private readonly object _gate = new();
        private readonly CancellationTokenSource _provider = new();
        private TaskCompletionSource? _completion;
        private bool _sealed;
        private Exception? _failure;
        internal PortCancellation Cancellation { get; }
        internal SignalRelay(LineLifetime owner, CancellationToken caller)
        {
            _owner = owner;
            Cancellation = new(owner, _provider.Token, caller);
        }
        internal Exception? Failure { get { lock (_gate) return _failure; } }
        internal void Request()
        {
            lock (_gate)
            {
                if (_sealed || _completion is not null) return;
                _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!ThreadPool.UnsafeQueueUserWorkItem(static (SignalRelay relay) => relay.Signal(), this, preferLocal: false))
                {
                    _failure = LineLifetime.Error(LineErrorCode.Transport, "Cannot schedule provider cancellation.");
                    _completion.SetResult();
                }
            }
        }
        private void Signal()
        {
            try { using (_owner.Scope(Cancellation)) using (_owner.ProviderCall()) _provider.Cancel(); }
            catch (Exception failure) { lock (_gate) _failure = failure; }
            finally { _completion!.TrySetResult(); }
        }
        internal Task Seal()
        {
            lock (_gate) { _sealed = true; return _completion?.Task ?? Task.CompletedTask; }
        }
        public void Dispose() { Cancellation.Complete(); _provider.Dispose(); }
    }
}

