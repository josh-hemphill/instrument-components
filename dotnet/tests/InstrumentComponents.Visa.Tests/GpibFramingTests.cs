using System.Reflection;
using InstrumentComponents.Address;
using InstrumentComponents.Connect;
using InstrumentComponents.Errors;
using Ivi.Visa;

namespace InstrumentComponents.Visa.Tests;

public class GpibFramingTests
{
    private static ResourceAddress Address => ResourceAddress.Parse("GPIB0::7::INSTR");
    private static readonly byte[] Frame = [0x01, 0x0a, 0x02, 0x00, 0xff];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenUsesResolvedInterfaceAndPreservesBytesAfterEmbeddedLf(bool asynchronous)
    {
        var session = NewSession(out var state);
        var opener = new VisaSessionOpener((_, _, _) => session);
        var bytes = new byte[Frame.Length];
        if (asynchronous)
        {
            using var transport = (VisaAsyncTransport)await opener.OpenAsync(Address, new ConnectOptions());
            await transport.ConfigureAsync(new ConnectOptions());
            Assert.Equal(Frame.Length, await transport.ReadAsync(bytes));
            await transport.WriteAsync(Frame);
        }
        else
        {
            using var transport = (VisaTransport)opener.Open(Address, new ConnectOptions());
            transport.Configure(new ConnectOptions());
            Assert.Equal(Frame.Length, transport.Read(bytes));
            transport.Write(Frame);
        }
        Assert.Equal(Frame, bytes);
        Assert.Equal(Frame, state.SentWithEnd);
        Assert.Equal(1, state.Disposals);
    }

    [Fact]
    public void WrappingAnOpenGpibSessionAlsoConfiguresBeforeFirstTransfer()
    {
        using var transport = new VisaTransport(NewSession(out var state));
        Assert.False(state.Termination);
        Assert.True(state.SendEnd);
    }

    [Theory]
    [InlineData(HardwareInterfaceType.Tcp, "INSTR")]
    [InlineData(HardwareInterfaceType.Serial, "INSTR")]
    [InlineData(HardwareInterfaceType.Gpib, "INTFC")]
    public void OtherMessageSessionsRetainTheirSettings(HardwareInterfaceType type, string resourceClass)
    {
        var session = NewSession(out var state);
        state.Interface = type;
        state.ResourceClass = resourceClass;
        using var transport = new VisaTransport(session);
        transport.Configure(new ConnectOptions());
        Assert.Equal(0, state.FramingWrites);
    }

    [Theory]
    [InlineData(false, "timeout")]
    [InlineData(false, "native timeout")]
    [InlineData(false, "other")]
    [InlineData(true, "timeout")]
    [InlineData(true, "native timeout")]
    [InlineData(true, "other")]
    public async Task ClearSeparatesTimeoutFromOtherProviderErrors(bool asynchronous, string kind)
    {
        var session = NewSession(out var state);
        state.ClearError = kind switch
        {
            "timeout" => new IOTimeoutException(0, []),
            "native timeout" => new NativeVisaException(-1073807339),
            _ => new InvalidOperationException("lost session")
        };
        var opener = new VisaSessionOpener((_, _, _) => session);
        Exception? error;
        if (asynchronous)
        {
            using var transport = (VisaAsyncTransport)await opener.OpenAsync(Address, new ConnectOptions());
            error = await Record.ExceptionAsync(() => transport.ClearAsync().AsTask());
        }
        else
        {
            using var transport = (VisaTransport)opener.Open(Address, new ConnectOptions());
            error = Record.Exception(transport.Clear);
        }
        if (kind != "other") Assert.IsType<InstrumentTimeoutException>(error);
        else Assert.Same(state.ClearError, Assert.IsType<TransportException>(error).InnerException);
        Assert.Equal(1, state.Disposals);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailedFramingClosesOnceAndReportsBothCauses(bool asynchronous, bool cleanupFails)
    {
        var session = NewSession(out var state);
        state.SetupError = new InvalidOperationException("send end failed");
        if (cleanupFails) state.DisposeError = new InvalidOperationException("close failed");
        var opener = new VisaSessionOpener((_, _, _) => session);
        var error = asynchronous
            ? await Assert.ThrowsAsync<TransportException>(() => opener.OpenAsync(Address, new ConnectOptions()).AsTask())
            : Assert.Throws<TransportException>(() => opener.Open(Address, new ConnectOptions()));
        if (cleanupFails)
            Assert.Equal(new[] { state.SetupError, state.DisposeError }, Assert.IsType<AggregateException>(error.InnerException).InnerExceptions);
        else Assert.Same(state.SetupError, error.InnerException);
        Assert.Equal(1, state.Disposals);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ProviderIgnoringAnAttributeCannotAdmitATransfer(bool asynchronous, bool ignoreTermination)
    {
        var session = NewSession(out var state);
        state.Ignore = ignoreTermination ? "termination" : "send end";
        var opener = new VisaSessionOpener((_, _, _) => session);
        var error = asynchronous
            ? await Assert.ThrowsAsync<TransportException>(() => opener.OpenAsync(Address, new ConnectOptions()).AsTask())
            : Assert.Throws<TransportException>(() => opener.Open(Address, new ConnectOptions()));
        Assert.Contains("framing", error.Message);
        Assert.Equal(0, state.PortRequests);
        Assert.Equal(1, state.Disposals);
    }

    [Fact]
    public void FailedDirectWrapLeavesCallerResponsibleForItsSession()
    {
        var session = NewSession(out var state);
        state.SetupError = new InvalidOperationException("could not set send end");
        Assert.Same(state.SetupError, Assert.Throws<InvalidOperationException>(() => new VisaTransport(session)));
        Assert.Equal(0, state.Disposals);
        session.Dispose();
        Assert.Equal(1, state.Disposals);
    }

    private static IMessageBasedSession NewSession(out SessionProxy state)
    {
        var session = DispatchProxy.Create<IMessageBasedSession, SessionProxy>();
        state = (SessionProxy)session;
        return session;
    }

    public class SessionProxy : DispatchProxy
    {
        internal HardwareInterfaceType Interface = HardwareInterfaceType.Gpib;
        internal string ResourceClass = "INSTR";
        internal bool Termination = true, SendEnd;
        internal int FramingWrites, Disposals, PortRequests;
        internal string? Ignore;
        internal byte[]? SentWithEnd;
        internal Exception? SetupError, DisposeError, ClearError;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "get_HardwareInterfaceType": return Interface;
                case "get_ResourceClass": return ResourceClass;
                case "get_TerminationCharacterEnabled": return Termination;
                case "get_SendEndEnabled": return SendEnd;
                case "set_TerminationCharacterEnabled":
                    FramingWrites++;
                    if (Ignore != "termination") Termination = (bool)args![0]!;
                    break;
                case "set_SendEndEnabled":
                    if (SetupError != null) throw SetupError;
                    FramingWrites++;
                    if (Ignore != "send end") SendEnd = (bool)args![0]!;
                    break;
                case "set_TimeoutMilliseconds": break;
                case "get_RawIO":
                    PortRequests++;
                    var port = DispatchProxy.Create<IMessageBasedRawIO, RawProxy>();
                    ((RawProxy)port).State = this;
                    return port;
                case "Clear": throw ClearError ?? new InvalidOperationException("Unexpected clear");
                case "Dispose": Disposals++; if (DisposeError != null) throw DisposeError; break;
                default: throw new NotSupportedException(method?.Name);
            }
            return null;
        }
    }

    public class RawProxy : DispatchProxy
    {
        internal SessionProxy State = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name == "Read") return State.Termination ? Frame[..2] : Frame;
            if (method?.Name != "Write") throw new NotSupportedException(method?.Name);
            if (State.SendEnd) State.SentWithEnd = (byte[])args![0]!;
            return null;
        }
    }
}
