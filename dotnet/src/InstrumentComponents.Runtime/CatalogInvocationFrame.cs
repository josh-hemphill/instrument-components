using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Runtime;

/// <summary>
/// An optional host extension entered by the worker before catalog provider dispatch.
/// Entry is synchronous bookkeeping. Register each acquired obligation before
/// returning or performing further fallible work.
/// </summary>
public interface ICatalogInvocationAttachment
{
    void Enter(CatalogInvocationFrame frame, CatalogInvocationRegistrar registrar);
}

/// <summary>A one-way host admission witness. Revocation never permits a later commit.</summary>
public sealed class CatalogInvocationFence
{
    private int _revoked;
    public bool IsRevoked => Volatile.Read(ref _revoked) != 0;
    public void Revoke() => Volatile.Write(ref _revoked, 1);
}

/// <summary>A single invocation's immutable request and runtime session identity.</summary>
public sealed class CatalogInvocationFrame
{
    private static readonly AsyncLocal<CatalogInvocationFrame?> Ambient = new();
    [ThreadStatic] private static int _synchronousShadows;
    private readonly Thread _worker = Thread.CurrentThread;
    private CatalogRequest? _actualRequest;
    private int _state;

    internal CatalogInvocationFrame(Guid session, CatalogRequest request)
    {
        Session = session;
        SubmittedRequest = request;
    }

    public Guid Session { get; }
    public CatalogRequest SubmittedRequest { get; }
    /// <summary>Exact provider request. It is absent until dispatch has committed.</summary>
    public CatalogRequest? ActualRequest => Volatile.Read(ref _state) == 0 ? null : _actualRequest;
    /// <summary>Whether the exact provider call is still active.</summary>
    public bool IsActive => Volatile.Read(ref _state) == 1;
    /// <summary>The attached active frame on the owning Worker's provider thread, if present.</summary>
    public static CatalogInvocationFrame? Current
        => _synchronousShadows == 0 && Ambient.Value is { IsActive: true } frame
            && ReferenceEquals(frame._worker, Thread.CurrentThread) ? frame : null;

    internal static AmbientScope Shadow() => new(null);
    // Only synchronous callback intervals use this guard. A captured execution
    // context can restore Ambient but cannot bypass the current thread's guard.
    internal static SynchronousShadow ShadowSynchronous()
    {
        ++_synchronousShadows;
        return new(new AmbientScope(null));
    }
    internal readonly struct SynchronousShadow(AmbientScope flow) : IDisposable
    {
        public void Dispose()
        {
            flow.Dispose();
            --_synchronousShadows;
        }
    }
    internal AmbientScope EnterProvider() => new(this);
    internal void Commit(CatalogRequest request)
    {
        _actualRequest = request;
        Volatile.Write(ref _state, 1);
    }
    internal void Revoke() => Volatile.Write(ref _state, 2);

    internal readonly struct AmbientScope : IDisposable
    {
        private readonly CatalogInvocationFrame? _previous, _active;
        internal AmbientScope(CatalogInvocationFrame? active)
        {
            _previous = Ambient.Value;
            _active = active;
            Ambient.Value = active;
        }
        public void Dispose()
        {
            _active?.Revoke();
            Ambient.Value = _previous;
        }
    }
}

/// <summary>
/// Holds entry obligations through actual provider completion or rollback.
/// Registration is allowed only from the runtime's synchronous entry callback.
/// A registered obligation must perform synchronous bookkeeping and must not
/// dispatch instrument operations or detach unfinished cleanup.
/// </summary>
public sealed class CatalogInvocationRegistrar
{
    private readonly int _ownerThread = Environment.CurrentManagedThreadId;
    private readonly List<IDisposable> _obligations = [];
    private bool _sealed;
    internal CatalogInvocationFence? Fence { get; private set; }
    internal CatalogInvocationRegistrar() { }

    public void Register(IDisposable obligation)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        CheckEntry();
        _obligations.Add(obligation);
    }

    /// <summary>Bind a host fence for the worker's final commit check.</summary>
    public void RequireLive(CatalogInvocationFence fence)
    {
        ArgumentNullException.ThrowIfNull(fence);
        CheckEntry();
        if (Fence is not null) throw new InvalidOperationException("An attachment may bind its admission fence only once.");
        Fence = fence;
    }

    private void CheckEntry()
    {
        if (_ownerThread != Environment.CurrentManagedThreadId || _sealed)
            throw new InvalidOperationException("Only the active attachment entry may register its requirements.");
    }

    internal void Seal() => _sealed = true;

    internal Exception? Retire()
    {
        List<Exception>? failures = null;
        for (var index = _obligations.Count - 1; index >= 0; --index)
        {
            try { _obligations[index].Dispose(); }
            catch (Exception failure) { (failures ??= []).Add(failure); }
        }
        _obligations.Clear();
        return failures is null ? null : new AggregateException("Invocation attachment retirement failed.", failures);
    }
}
