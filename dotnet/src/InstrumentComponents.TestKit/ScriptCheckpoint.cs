namespace InstrumentComponents.TestKit;

/// <summary>A finite, explicitly released provider checkpoint for deterministic conformance tests.
/// Entered is passive observation; stopping its waiter never releases or cancels the provider.</summary>
public sealed class ScriptCheckpoint
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TimeSpan _timeout;
    public ScriptCheckpoint(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(5);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromSeconds(10))
            throw new ArgumentOutOfRangeException(nameof(timeout), "A test checkpoint requires a finite bound in (0,10s].");
    }
    /// <summary>Set false to model a bounded provider that must drain despite stop. Release or the finite fixture timeout still ends the attempt.</summary>
    public bool ObserveCancellation { get; init; } = true;
    public Task Entered => _entered.Task;
    public void Release() => _released.TrySetResult();
    internal void Wait(CancellationToken token)
    { _entered.TrySetResult(); _released.Task.WaitAsync(_timeout, ObserveCancellation ? token : CancellationToken.None).GetAwaiter().GetResult(); }
    internal async ValueTask WaitAsync(CancellationToken token)
    { _entered.TrySetResult(); await _released.Task.WaitAsync(_timeout, ObserveCancellation ? token : CancellationToken.None).ConfigureAwait(false); }
}
