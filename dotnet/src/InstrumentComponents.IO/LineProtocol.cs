using System.Text;

namespace InstrumentComponents.IO;

internal sealed class BytePortFailure(Exception original) : Exception("Byte provider failed.", original);
internal sealed class LineFrame
{
    private readonly byte[] _body;
    private int _count;
    private bool _carriageReturn;
    internal LineFrame(int maximumReply) => _body = new byte[maximumReply];
    internal bool Accept(byte next)
    {
        if (next == 10) return true;
        if (_carriageReturn) throw LineLifetime.Error(LineErrorCode.Framing, "CR must be followed immediately by LF.");
        if (next == 13) { _carriageReturn = true; return false; }
        if (next is < 32 or > 126 || _count == _body.Length)
            throw LineLifetime.Error(LineErrorCode.Framing, "Reply is non-ASCII, malformed or oversized.");
        _body[_count++] = next;
        return false;
    }
    internal string Body => Encoding.ASCII.GetString(_body, 0, _count);
}
internal sealed class LineDeadline(TimeProvider clock, TimeSpan timeout)
{
    private readonly long _start = clock.GetTimestamp();
    private TimeSpan _lastElapsed;
    internal TimeSpan Remaining(LineOperation operation)
    {
        operation.CheckStop();
        var elapsed = clock.GetElapsedTime(_start);
        if (elapsed < _lastElapsed) throw LineLifetime.Error(LineErrorCode.ProviderContractViolation, "Monotonic clock regressed.");
        _lastElapsed = elapsed;
        var remaining = timeout - elapsed;
        if (remaining <= TimeSpan.Zero) throw LineLifetime.Error(LineErrorCode.Timeout, "Line exchange deadline expired.");
        operation.CheckStop();
        return remaining;
    }
}
internal static class LineValidation
{
    internal static void Options(LineOptions options, PortOwnership ownership)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaximumRequestBytes is < 1 or > 1_000_000 || options.MaximumReplyBytes is < 1 or > 1_000_000
            || !options.OneReplyPerRequest || !Enum.IsDefined(ownership))
            throw LineLifetime.Error(LineErrorCode.InvalidInput, "Bounded single-reply options and defined ownership required.");
    }
    internal static void Request(string command, LineOptions options, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length is 0 || command.Length > options.MaximumRequestBytes
            || command.Any(character => character is < ' ' or > '~')
            || timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(10))
            throw LineLifetime.Error(LineErrorCode.InvalidInput, "Supply one bounded printable command and a positive deadline up to ten minutes.");
    }
    internal static byte[] Encode(string command)
    {
        var encoded = new byte[command.Length + 1];
        Encoding.ASCII.GetBytes(command.AsSpan(), encoded.AsSpan(0, command.Length));
        encoded[^1] = 10;
        return encoded;
    }
    internal static void Buffered(int? count)
    {
        if (count is null)
            throw LineLifetime.Error(LineErrorCode.UnsupportedPort, "A reliable passive buffered byte count is required.");
        if (count < 0) throw LineLifetime.Error(LineErrorCode.ProviderContractViolation, "Invalid buffered byte count.");
        if (count > 0) throw LineLifetime.Error(LineErrorCode.Framing, "Unexpected buffered bytes; no clean peer boundary.");
    }
    internal static void Progress(int count, int maximum)
    {
        if (count <= 0 || count > maximum)
            throw LineLifetime.Error(LineErrorCode.ProviderContractViolation, "Byte port returned invalid or zero progress.");
    }
    internal static LineExchangeException Failure(Exception error, LineOperation operation)
    {
        var provider = error is BytePortFailure;
        var original = provider ? error.InnerException! : error;
        var code = original switch
        {
            TimeoutException => LineErrorCode.Timeout,
            OperationCanceledException when operation.StopRequested => operation.Attempted
                ? LineErrorCode.Cancelled : LineErrorCode.CancelledBeforeDispatch,
            LineExchangeException local when !provider => local.Code,
            _ => LineErrorCode.Transport,
        };
        // No provider/local label can claim untouched once this exchange attempted wire.
        if (operation.Attempted && code is LineErrorCode.CancelledBeforeDispatch or LineErrorCode.InvalidInput or LineErrorCode.Busy)
            code = operation.StopRequested ? LineErrorCode.Cancelled : LineErrorCode.Transport;
        var message = !provider && original is LineExchangeException localError
            ? localError.Message : code switch
            {
                LineErrorCode.Timeout => "Byte provider or exchange deadline expired.",
                LineErrorCode.Cancelled or LineErrorCode.CancelledBeforeDispatch => "Line exchange stopped.",
                _ => "Byte provider failed.",
            };
        return new(code, message, original, operation.Attempted);
    }
    internal static LineExchangeException? SignalFailure(LineExchangeException? primary, Exception? signal, LineOperation operation)
    {
        if (signal is null) return primary;
        var callbackWasPrimary = operation.IsCallbackFailure(primary?.InnerException);
        var cause = ExceptionEvidence.Normalize([signal, primary?.InnerException]);
        if (operation.StopRequested && (primary is null || callbackWasPrimary))
            return new(operation.Attempted ? LineErrorCode.Cancelled : LineErrorCode.CancelledBeforeDispatch,
                "Line exchange stopped; provider cancellation callback failed.", cause, operation.Attempted, primary?.PrimaryFailure);
        return new(primary?.Code ?? LineErrorCode.Transport,
            primary?.Message ?? "Provider cancellation callback failed.", cause, operation.Attempted, primary?.PrimaryFailure);
    }
    internal static bool RequiresQuarantine(LineExchangeException? failure, LineOperation operation)
        => failure is not null && (operation.Attempted
            || failure.Code is LineErrorCode.Framing or LineErrorCode.ProviderContractViolation or LineErrorCode.Transport);
}

