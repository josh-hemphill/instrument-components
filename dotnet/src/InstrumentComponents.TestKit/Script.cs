using System.Text;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
namespace InstrumentComponents.TestKit;

public sealed record ScriptStep(string Kind, string Message = "", string Response = "", DriverErrorKind? Failure = null,byte[]? Bytes=null,int? MaxBytes=null)
{
    public ScriptCheckpoint? Checkpoint { get; init; }
    public static ScriptStep Write(string message) => new("write", message);
    public static ScriptStep Query(string message, string response) => new("query", message, response);
    public static ScriptStep Raw(string message,int maxBytes,byte[] bytes)=>new("raw",message,Bytes:bytes,MaxBytes:maxBytes);
    public static ScriptStep Status(byte value)=>new("status",Response:value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    public static ScriptStep Clear()=>new("clear");
    public static ScriptStep Recover() => new("recover");
    public static ScriptStep Close() => new("close");
}
public sealed class Script(IEnumerable<ScriptStep> steps,MessageCapabilities? capabilities=null) : IScpiConnector, IAsyncScpiConnector
{
    private readonly MessageCapabilities _capabilities=capabilities??new();
    private readonly object _gate = new(); private readonly Queue<ScriptStep> _remaining = new(Capture(steps)); private readonly List<string> _events = []; private readonly List<int> _threads = []; private int _violations, _active;
    public int Opens { get; private set; } public int Closes { get; private set; }
    public IReadOnlyList<string> Events { get { lock (_gate) return _events.ToArray(); } }
    public void AssertComplete() { lock (_gate) if (_remaining.Count != 0 || _violations != 0 || _active != 0) throw new InvalidOperationException("Unconsumed script steps"); }
    public void AssertThreadAffinity() { lock (_gate) if (_threads.Count == 0 || _threads.Any(t => t != _threads[0])) throw new InvalidOperationException("SDK thread affinity violated"); }
    private void Opened() { lock (_gate) { Opens++; _threads.Add(Environment.CurrentManagedThreadId); } }
    private static IEnumerable<ScriptStep> Capture(IEnumerable<ScriptStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps); var captured = new List<ScriptStep>(); long payload = 0;
        foreach (var step in steps.Take(1000001))
        {
            if (step is null || step.Kind is null || step.Message is null || step.Response is null || captured.Count >= 1000000) throw new ArgumentException("Script must contain at most one million nonnull steps.");
            payload += (step.Message?.Length ?? 0) * 2L + (step.Response?.Length ?? 0) * 2L + (step.Bytes?.Length ?? 0);
            if (payload > 32000000) throw new ArgumentException("Script fixture payload exceeds 32 MB.");
            captured.Add(step with { Bytes = step.Bytes?.ToArray() });
        }
        return captured;
    }
    private ScriptStep Take(string kind, string message, int? maxBytes = null, bool countActive = true)
    {
        lock (_gate)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            _events.Add(kind + ":" + message + (maxBytes is { } bound ? ":" + bound : ""));
            if (kind == "close") Closes++;
            if (!_remaining.TryDequeue(out var next) || next.Kind != kind || next.Message != message || maxBytes.HasValue && next.MaxBytes != maxBytes)
            { _violations++; throw new DriverException(DriverErrorKind.DriverContractViolation, $"Unexpected {kind}: {message}"); }
            if (countActive) _active++; return next;
        }
    }
    private DriverException CheckpointTimeout(Exception failure)
    {
        lock (_gate) _violations++;
        return new(DriverErrorKind.DriverContractViolation, "Test checkpoint expired without Release; this is a fixture failure, not an instrument timeout.", failure);
    }
    private ScriptStep Attempt(string kind, string message = "", int? maxBytes = null)
    {
        var next = Take(kind, message, maxBytes);
        try
        {
            try { next.Checkpoint?.Wait(InvocationCancellation.Token); }
            catch (TimeoutException failure) { throw CheckpointTimeout(failure); }
            if (next.Failure is { } error) throw new DriverException(error, "Injected script failure");
            return next;
        }
        finally { lock (_gate) _active--; }
    }
    private Task<T> AsyncCall<T>(string kind, string message, CancellationToken token, Func<ScriptStep, T> project, int? maxBytes = null)
    {
        var terminal = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _active++;
        _ = Execute();
        return terminal.Task;
        async Task Execute()
        {
            T value = default!; Exception? failure = null;
            try
            {
                await Task.Yield(); // The public attempt is already active during this native prefix.
                token.ThrowIfCancellationRequested();
                var next = Take(kind, message, maxBytes, countActive: false);
                if (next.Checkpoint is { } checkpoint)
                { try { await checkpoint.WaitAsync(token).ConfigureAwait(false); } catch (TimeoutException error) { throw CheckpointTimeout(error); } }
                if (next.Failure is { } injected) throw new DriverException(injected, "Injected script failure");
                value = project(next); token.ThrowIfCancellationRequested();
            }
            catch (Exception error) { failure = error; }
            // RunContinuationsAsynchronously prohibits foreign continuations under
            // this metadata mutex. The public task is terminal before active drops.
            lock (_gate)
            {
                if (failure is OperationCanceledException stopped) terminal.TrySetCanceled(stopped.CancellationToken);
                else if (failure is not null) terminal.TrySetException(failure);
                else terminal.TrySetResult(value);
                _active--;
            }
        }
    }
    private string Call(string kind, string message = "") => Attempt(kind, message).Response;
    private byte[] Raw(string message, int maxBytes) => RawReply(Attempt("raw", message, maxBytes), maxBytes);
    private static byte[] RawReply(ScriptStep next, int maxBytes)
    {
        var bytes = next.Bytes ?? throw new DriverException(DriverErrorKind.DriverContractViolation, "Missing raw fixture");
        if (bytes.Length > maxBytes) throw new DriverException(DriverErrorKind.Parse, "Raw response oversized");
        return bytes.ToArray();
    }
    public IMessageIo Open(DriverOpenContext context) { Opened(); return new Io(this); }
    public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context, CancellationToken cancellationToken = default) { cancellationToken.ThrowIfCancellationRequested(); Opened(); return ValueTask.FromResult<IAsyncMessageIo>(new Io(this)); }
    private sealed class Io(Script script) : IMessageIo, IAsyncMessageIo
    {
        public MessageCapabilities Capabilities=>script._capabilities;
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        private void ValidateBound(int maxBytes)
        {
            if (maxBytes <= 0 || maxBytes > Capabilities.MaxBodyBytes)
                throw new DriverException(DriverErrorKind.InvalidArgument, "Script query bound");
        }

        private static string BoundedReply(string body, int maxBytes)
        {
            try
            {
                if (StrictUtf8.GetByteCount(body) > maxBytes)
                    throw new DriverException(DriverErrorKind.Parse, "Text response oversized");
                return body;
            }
            catch (EncoderFallbackException error)
            {
                throw new DriverException(DriverErrorKind.Parse, "Invalid Unicode in text response", error);
            }
        }

        public string QueryBounded(string message, int maxBytes)
        {
            ValidateBound(maxBytes);
            return BoundedReply(Query(message), maxBytes);
        }

        public byte[] QueryBytes(string message,int maxBytes)=>script.Raw(message,maxBytes);
        public byte ReadStatusByte(TimeSpan remaining){if(remaining<=TimeSpan.Zero)throw new DriverException(DriverErrorKind.Timeout,"Zero poll deadline");return byte.Parse(script.Call("status"),System.Globalization.CultureInfo.InvariantCulture);}
        public void DeviceClear()=>script.Call("clear");
        public ValueTask<string> QueryBoundedAsync(string message, int maxBytes, CancellationToken cancellationToken = default)
        {
            ValidateBound(maxBytes);
            return new(script.AsyncCall("query", message, cancellationToken,
                next => BoundedReply(next.Response, maxBytes)));
        }
        public ValueTask<byte[]> QueryBytesAsync(string message, int maxBytes, CancellationToken cancellationToken = default)
            => new(script.AsyncCall("raw", message, cancellationToken, next => RawReply(next, maxBytes), maxBytes));
        public ValueTask<byte> ReadStatusByteAsync(TimeSpan remaining, CancellationToken cancellationToken = default)
        {
            if (remaining <= TimeSpan.Zero) throw new DriverException(DriverErrorKind.Timeout, "Zero poll deadline");
            return new(script.AsyncCall("status", "", cancellationToken, next => byte.Parse(next.Response, System.Globalization.CultureInfo.InvariantCulture)));
        }
        public ValueTask DeviceClearAsync(CancellationToken cancellationToken = default)
            => new(script.AsyncCall("clear", "", cancellationToken, _ => true));
        public void Write(string message) => script.Call("write", message);
        public string Query(string message) => script.Call("query", message);
        public void Recover() => script.Call("recover");
        public void Dispose() => script.Call("close");
        public ValueTask WriteAsync(string message, CancellationToken cancellationToken = default)
            => new(script.AsyncCall("write", message, cancellationToken, _ => true));
        public ValueTask<string> QueryAsync(string message, CancellationToken cancellationToken = default)
            => new(script.AsyncCall("query", message, cancellationToken, next => next.Response));
        public ValueTask RecoverAsync(CancellationToken cancellationToken = default)
            => new(script.AsyncCall("recover", "", cancellationToken, _ => true));
    }
}

public sealed record CatalogCase(string Id,
    IReadOnlyList<InstrumentComponents.Drivers.Catalog.CatalogRequest> Calls,
    IReadOnlyList<ScriptStep> Script,
    InstrumentComponents.Drivers.Catalog.CatalogReply? Expected,
    DriverErrorKind? ExpectedError = null);
