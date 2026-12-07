namespace InstrumentComponents.IO;

public enum LineErrorCode
{
    InvalidInput, Busy, CancelledBeforeDispatch, Cancelled, Timeout,
    SessionQuarantined, SessionClosed, Framing, ProviderContractViolation, Transport, UnsupportedPort,
}
public sealed class LineExchangeException(LineErrorCode code, string message, Exception? inner = null, bool dispatchAttempted = false, Exception? primaryFailure = null)
    : Exception(message, inner)
{
    public LineErrorCode Code { get; } = code;
    public bool DispatchAttempted { get; } = dispatchAttempted;
    /// <summary>Original primary cause, retaining aggregate grouping and diagnostic context.</summary>
    public Exception? PrimaryFailure { get; } = primaryFailure ?? inner;
}
public enum PortOwnership { Owned, Borrowed }
/// <summary>Uncorrelated protocols must guarantee one reply per request and no unsolicited frames.</summary>
public sealed record LineOptions(int MaximumRequestBytes, int MaximumReplyBytes,
    bool OneReplyPerRequest);

/// <summary>
/// Caller opens/configures the port. Transfers must return within the passed
/// remaining provider bound, return 1..buffer.Length on progress, and never
/// retain buffer access after return. BufferedByteCount is a passive local
/// count. Null is refused by the checked exchange; neither a zero count nor
/// any buffer observation establishes future peer silence.
/// </summary>
public interface IBoundedBytePort : IDisposable
{
    int? BufferedByteCount { get; }
    int Write(ReadOnlySpan<byte> buffer, TimeSpan remaining);
    int Read(Span<byte> buffer, TimeSpan remaining);
}
/// <summary>
/// Genuine async port: completion/fault/cancellation must stop ALL host/buffer
/// accesses before returning. The Rust equivalent also requires this on future
/// drop. Use an owned worker adapter for SDK calls that cannot honor this.
/// Each call must honor its supplied remaining-time bound, including when no
/// cancellation is requested. Use PortCancellation.Register for callbacks;
/// provider callbacks must not join/reenter their owning session from detached
/// code which deliberately discards the managed invocation context.
/// </summary>
public interface IAsyncBoundedBytePort : IAsyncDisposable
{
    int? BufferedByteCount { get; }
    ValueTask<int> WriteAsync(ReadOnlyMemory<byte> buffer, TimeSpan remaining, PortCancellation cancellation);
    ValueTask<int> ReadAsync(Memory<byte> buffer, TimeSpan remaining, PortCancellation cancellation);
}

/// <summary>
/// Provider-only cancellation capability. Guarded registration covers both
/// existing callbacks and late registration on an already-stopped operation.
/// Do not retain/use it after the provider call or its callbacks have ended.
/// For an SDK requiring CancellationToken, bridge a provider-local CTS through
/// Register(local.Cancel); never use that SDK token to reenter the line session.
/// </summary>
public sealed class PortCancellation
{
    private readonly LineLifetime _owner;
    private readonly CancellationToken _token;
    private readonly CancellationToken _caller;
    private int _active = 1;
    private readonly object _gate = new();
    private int _users;
    private bool _sealed;
    private readonly List<Exception> _failures = [];
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal PortCancellation(LineLifetime owner, CancellationToken token, CancellationToken caller)
    { _owner = owner; _token = token; _caller = caller; }
    internal bool Active => Volatile.Read(ref _active) != 0;
    internal void Complete() => Volatile.Write(ref _active, 0);
    internal bool IsCallbackFailure(Exception? failure)
    {
        if (failure is null) return false;
        lock (_gate)
        {
            var known = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
            var pending = new Stack<Exception>(_failures);
            while (pending.TryPop(out var current))
            {
                if (!known.Add(current)) continue;
                if (current is AggregateException aggregate)
                    foreach (var cause in aggregate.InnerExceptions) pending.Push(cause);
            }
            return ExceptionEvidence.Leaves([failure]).All(known.Contains);
        }
    }
    internal Exception? FailureEvidence(Exception? relayFailure)
    {
        lock (_gate) return ExceptionEvidence.Normalize(_failures.Append(relayFailure));
    }
    private void EnterAdmittedCallback()
    {
        // Called only by an admitted Register, or private CTS dispatch. The
        // former retains its outer count through inline invocation; the latter
        // is fully drained BEFORE SealAsync. Sealing cannot revoke either.
        lock (_gate) _users++;
    }
    private void Enter()
    {
        lock (_gate)
        {
            if (_sealed) throw LineLifetime.Error(LineErrorCode.SessionClosed, "Provider invocation ended.");
            _users++;
        }
    }
    private void Leave()
    {
        lock (_gate) { if (--_users == 0 && _sealed) _drained.TrySetResult(); }
    }
    internal Task SealAsync()
    {
        lock (_gate)
        {
            _sealed = true;
            if (_users == 0) _drained.TrySetResult();
            return _drained.Task;
        }
    }
    public bool IsCancellationRequested => _token.IsCancellationRequested || _caller.IsCancellationRequested || _owner.Closing;
    public void ThrowIfCancellationRequested()
    {
        if (IsCancellationRequested) throw new OperationCanceledException("Port operation stopped.");
    }
    public PortCancellationRegistration Register(Action callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        Enter(); // includes inline callback execution and registration-vs-seal race
        try
        {
            var guarded = new Callback(this, callback);
            if (IsCancellationRequested) { guarded.Invoke(); return new(default); }
            return new(_token.UnsafeRegister(static state => ((Callback)state!).Invoke(), guarded));
        }
        finally { Leave(); }
    }
    private sealed record Callback(PortCancellation Cancellation, Action Action)
    {
        internal void Invoke()
        {
            Cancellation.EnterAdmittedCallback();
            try
            {
                using (Cancellation._owner.Scope(Cancellation))
                using (Cancellation._owner.ProviderCall()) Action();
            }
            catch (Exception failure)
            {
                lock (Cancellation._gate)
                    Cancellation._failures.Add(failure);
                throw;
            }
            finally { Cancellation.Leave(); }
        }
    }
}

/// <summary>Opaque callback registration; it never exposes a raw cancellation token.</summary>
public sealed class PortCancellationRegistration : IDisposable, IAsyncDisposable
{
    private readonly CancellationTokenRegistration _registration;
    internal PortCancellationRegistration(CancellationTokenRegistration registration) => _registration = registration;
    public void Dispose() => _registration.Dispose();
    public ValueTask DisposeAsync() => _registration.DisposeAsync();
}

