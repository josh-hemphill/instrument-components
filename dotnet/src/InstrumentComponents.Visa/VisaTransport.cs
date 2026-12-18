using InstrumentComponents.Connect;
using InstrumentComponents.Errors;
using InstrumentComponents.Transport;
using Ivi.Visa;

namespace InstrumentComponents.Visa;

/// <summary>VISA instrument session transport (sync).</summary>
public sealed class VisaTransport : TransportBase, IDisposable
{
    private IMessageBasedSession? _session;
    private readonly TransportIdentity _identity;

    /// <summary>Configures GPIB instrument framing before first use. Ownership
    /// transfers on success. On failure the caller must close its session.</summary>
    public VisaTransport(IMessageBasedSession session, TransportIdentity? identity = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        // Use the resolved provider attributes so aliases receive the same policy.
        if (session.HardwareInterfaceType == HardwareInterfaceType.Gpib && session.ResourceClass == "INSTR")
        {
            session.TerminationCharacterEnabled = false;
            session.SendEndEnabled = true;
            if (session.TerminationCharacterEnabled || !session.SendEndEnabled)
                throw new TransportException("The VISA provider did not apply GPIB framing. Check termination and send END support.");
        }
        _session = session;
        _identity = identity ?? new TransportIdentity();
    }

    public IMessageBasedSession Session =>
        _session ?? throw new TransportClosedException();

    internal static bool IsTimeout(Exception error) =>
        error is IOTimeoutException or NativeVisaException { ErrorCode: -1073807339 }; // VI_ERROR_TMO

    public override void Write(ReadOnlySpan<byte> data)
    {
        try
        {
            Session.RawIO.Write(data.ToArray());
        }
        catch (Exception ex) when (IsTimeout(ex))
        {
            throw new InstrumentTimeoutException();
        }
        catch (Exception ex)
        {
            throw new TransportException(ex.Message, ex);
        }
    }

    public override int Read(Span<byte> buffer)
    {
        try
        {
            var data = Session.RawIO.Read(buffer.Length);
            if (data.Length == 0)
                throw new TransportClosedException();
            data.CopyTo(buffer);
            return data.Length;
        }
        catch (Exception ex) when (IsTimeout(ex))
        {
            throw new InstrumentTimeoutException();
        }
        catch (TransportClosedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new TransportException(ex.Message, ex);
        }
    }

    public override void Clear()
    {
        try
        {
            Session.Clear();
        }
        catch (Exception ex) when (IsTimeout(ex))
        {
            throw new InstrumentTimeoutException();
        }
        catch (Exception ex)
        {
            throw new TransportException(ex.Message, ex);
        }
    }

    public override void SetReadTimeout(TimeSpan timeout)
    {
        try
        {
            Session.TimeoutMilliseconds = (int)Math.Min(timeout.TotalMilliseconds, int.MaxValue);
        }
        catch (Exception ex)
        {
            throw new TransportException(ex.Message, ex);
        }
    }

    public override void Reconnect() =>
        throw new InstrumentUnsupportedException("reconnect");

    public override TransportIdentity Identity => _identity;

    public override void Configure(ConnectOptions opts) => SetReadTimeout(opts.IoTimeout());

    public void Dispose()
    {
        _session?.Dispose();
        _session = null;
        GC.SuppressFinalize(this);
    }
}
