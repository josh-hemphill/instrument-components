namespace InstrumentComponents.Drivers;
/// <summary>Cooperative control; actual bounded transfers retain ownership until drain.</summary>
public static class InvocationCancellation {
    private static readonly AsyncLocal<CancellationToken> Current = new();
    public static CancellationToken Token => Current.Value;
    public static IDisposable Enter(CancellationToken token) { var old=Current.Value;Current.Value=token;return new Scope(old); }
    private sealed class Scope(CancellationToken old):IDisposable { public void Dispose()=>Current.Value=old; }
    public static void Check(bool dispatched) {if(Token.IsCancellationRequested)throw new DriverException(dispatched?DriverErrorKind.Cancelled:DriverErrorKind.CancelledBeforeDispatch,"Invocation cancelled; bounded I/O must drain");}
}
