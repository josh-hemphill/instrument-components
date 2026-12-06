namespace InstrumentComponents.IO;

/// <summary>Genuine async exchange. Provider accesses and cancellation callbacks drain before result acceptance.</summary>
public sealed class AsyncLineSession : IAsyncDisposable
{
    private readonly IAsyncBoundedBytePort _port;
    private readonly LineOptions _options;
    private readonly PortOwnership _ownership;
    private readonly TimeProvider _clock;
    private readonly LineLifetime _lifetime = new();
    public bool Quarantined => _lifetime.Quarantined;
    public bool Closed => _lifetime.Closed;
    public Exception? CancellationCallbackFailure => _lifetime.CallbackFailure;
    public AsyncLineSession(IAsyncBoundedBytePort port, LineOptions options,
        PortOwnership ownership = PortOwnership.Owned, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(port);
        LineValidation.Options(options, ownership);
        _port = port;
        _options = options;
        _ownership = ownership;
        _clock = clock ?? TimeProvider.System;
    }
    public async ValueTask<string> ExchangeAsync(string command, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadline = new LineDeadline(_clock, timeout);
        LineValidation.Request(command, _options, timeout);
        var operation = _lifetime.Enter(cancellationToken, signalProvider: true);
        var released = false;
        try
        {
            using var scope = _lifetime.Scope();
            LineExchangeException? failure = null;
            Exception? signalFailure = null;
            string? body = null;
            try
            {
                deadline.Remaining(operation);
                CheckBuffered(operation);
                var request = LineValidation.Encode(command);
                var sent = 0;
                while (sent != request.Length)
                {
                    var remaining = deadline.Remaining(operation);
                    _lifetime.Permit(operation, wire: true);
                    int count;
                    try
                    {
                        ValueTask<int> transfer;
                        using (_lifetime.ProviderCall()) transfer = _port.WriteAsync(request.AsMemory(sent), remaining, operation.ProviderCancellation);
                        count = await transfer.ConfigureAwait(false);
                    }
                    catch (Exception error) { throw new BytePortFailure(error); }
                    LineValidation.Progress(count, request.Length - sent);
                    deadline.Remaining(operation);
                    sent += count;
                }
                var frame = new LineFrame(_options.MaximumReplyBytes);
                var one = new byte[1];
                while (true)
                {
                    var remaining = deadline.Remaining(operation);
                    _lifetime.Permit(operation, wire: true);
                    int count;
                    try
                    {
                        ValueTask<int> transfer;
                        using (_lifetime.ProviderCall()) transfer = _port.ReadAsync(one, remaining, operation.ProviderCancellation);
                        count = await transfer.ConfigureAwait(false);
                    }
                    catch (Exception error) { throw new BytePortFailure(error); }
                    LineValidation.Progress(count, 1);
                    deadline.Remaining(operation);
                    if (!frame.Accept(one[0])) continue;
                    CheckBuffered(operation);
                    body = frame.Body;
                    break;
                }
            }
            catch (Exception error) { failure = LineValidation.Failure(error, operation); }
            try
            {
                signalFailure = await _lifetime.Drain(operation).ConfigureAwait(false);
                failure = LineValidation.SignalFailure(failure, signalFailure, operation);
                if (failure is null)
                {
                    deadline.Remaining(operation);
                    _lifetime.Commit(operation);
                    return body!;
                }
            }
            catch (Exception error)
            {
                failure = failure is null ? LineValidation.Failure(error, operation)
                    : LineValidation.SignalFailure(failure, error, operation);
            }
            finally
            {
                if (LineValidation.RequiresQuarantine(failure, operation) || signalFailure is not null) _lifetime.Poison();
                _lifetime.Leave(signalFailure);
                released = true;
            }
            throw failure!;
        }
        finally
        {
            if (!released)
            {
                _lifetime.Poison();
                Exception? emergencySignal = null;
                try { emergencySignal = await _lifetime.Drain(operation).ConfigureAwait(false); }
                finally { _lifetime.Leave(emergencySignal); }
            }
        }
    }
    private void CheckBuffered(LineOperation operation)
    {
        _lifetime.Permit(operation, wire: false);
        int? count;
        try { using (_lifetime.ProviderCall()) count = _port.BufferedByteCount; }
        catch (Exception error) { throw new BytePortFailure(error); }
        LineValidation.Buffered(count);
    }
    public void RequestClose() => _lifetime.RequestClose();
    /// <summary>Wait cancellation detaches this waiter, not the independently owned resource close.</summary>
    public Task JoinCloseAsync(CancellationToken cancellationToken = default)
        => _lifetime.JoinCloseAsync(() => _ownership == PortOwnership.Owned ? _port.DisposeAsync() : ValueTask.CompletedTask).WaitAsync(cancellationToken);
    public ValueTask DisposeAsync() => new(JoinCloseAsync());
}

