namespace InstrumentComponents.IO;

/// <summary>Checked single-reply ASCII exchange. Failed attempted exchanges quarantine the session.</summary>
public sealed class LineSession : IDisposable
{
    private readonly IBoundedBytePort _port;
    private readonly LineOptions _options;
    private readonly PortOwnership _ownership;
    private readonly TimeProvider _clock;
    private readonly LineLifetime _lifetime = new();
    public bool Quarantined => _lifetime.Quarantined;
    public bool Closed => _lifetime.Closed;
    public Exception? CancellationCallbackFailure => _lifetime.CallbackFailure;
    public LineSession(IBoundedBytePort port, LineOptions options,
        PortOwnership ownership = PortOwnership.Owned, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(port);
        LineValidation.Options(options, ownership);
        _port = port;
        _options = options;
        _ownership = ownership;
        _clock = clock ?? TimeProvider.System;
    }
    public string Exchange(string command, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = new LineDeadline(_clock, timeout);
        LineValidation.Request(command, _options, timeout);
        var operation = _lifetime.Enter(cancellationToken, signalProvider: false);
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
                var request = LineValidation.Encode(command); // allocate only after admission
                var sent = 0;
                while (sent != request.Length)
                {
                    var remaining = deadline.Remaining(operation);
                    _lifetime.Permit(operation, wire: true);
                    int count;
                    try { using (_lifetime.ProviderCall()) count = _port.Write(request.AsSpan(sent), remaining); }
                    catch (Exception error) { throw new BytePortFailure(error); }
                    LineValidation.Progress(count, request.Length - sent);
                    deadline.Remaining(operation);
                    sent += count;
                }
                var frame = new LineFrame(_options.MaximumReplyBytes);
                Span<byte> one = stackalloc byte[1];
                while (true)
                {
                    var remaining = deadline.Remaining(operation);
                    _lifetime.Permit(operation, wire: true);
                    int count;
                    try { using (_lifetime.ProviderCall()) count = _port.Read(one, remaining); }
                    catch (Exception error) { throw new BytePortFailure(error); }
                    LineValidation.Progress(count, 1);
                    deadline.Remaining(operation);
                    if (!frame.Accept(one[0])) continue;
                    CheckBuffered(operation);
                    body = frame.Body; // decoding belongs to the acceptance deadline
                    break;
                }
            }
            catch (Exception error) { failure = LineValidation.Failure(error, operation); }
            try
            {
                signalFailure = _lifetime.Drain(operation).GetAwaiter().GetResult();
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
                try { emergencySignal = _lifetime.Drain(operation).GetAwaiter().GetResult(); }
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
    /// <summary>Joins real exchange and resource close. OS close may not be interruptible.</summary>
    public void JoinClose() => _lifetime.JoinCloseSync(() =>
    {
        if (_ownership == PortOwnership.Owned) _port.Dispose();
    });

    public void Dispose() => JoinClose();
}

