using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using Ivi.Visa;
namespace InstrumentComponents.Visa;
/// <summary>EOI-aware VISA GPIB message provider. Resolved board/address attributes must
/// match the application's bindings. Share one coordinator across the provider's boards.
/// Allocating open is passive; no identity query, clear, reset, or recovery is inferred.
/// Blocking VISA operations support sync and worker execution.</summary>
public sealed class GpibMessageConnector:IScpiConnector
{
    private readonly CoordinatedConnector _connector;
    public GpibMessageConnector(Func<string,IGpibSession> open,BusCoordinator coordinator,IEnumerable<BusBinding> bindings,TimeSpan timeout,int maxBodyBytes=65536,string terminator="\n",TextTermination textTermination=TextTermination.LineFeed) {
        ArgumentNullException.ThrowIfNull(open);ArgumentNullException.ThrowIfNull(coordinator);ArgumentNullException.ThrowIfNull(bindings);var copy=bindings.Take(4097).ToArray();if(!Enum.IsDefined(textTermination)||copy.Length is 0 or >4096||timeout<=TimeSpan.Zero||timeout>TimeSpan.FromSeconds(3600)||maxBodyBytes is <=0 or >1000000||terminator is not("" or "\n" or "\r\n"))throw Error(DriverErrorKind.InvalidArgument,"Invalid GPIB message provider policy");_connector=new(new Source(open,copy,timeout,maxBodyBytes,terminator,textTermination),coordinator,copy);
    }
    public IMessageIo Open(DriverOpenContext context)=>_connector.Open(context);
    private static DriverException Error(DriverErrorKind kind,string message)=>new(kind,message);
    private static (string,string) Key(Endpoint endpoint)=>(endpoint.Scheme.Trim().ToLowerInvariant(),endpoint.Address);
    private sealed class Source:IScpiConnector {
        private readonly Func<string,IGpibSession> _open;private readonly BusBinding[] _bindings;private readonly TimeSpan _timeout;private readonly int _max;private readonly string _terminator;private readonly TextTermination _textTermination;
        internal Source(Func<string,IGpibSession> open,IEnumerable<BusBinding> bindings,TimeSpan timeout,int max,string terminator,TextTermination textTermination){_open=open;_bindings=bindings.ToArray();_timeout=timeout;_max=max;_terminator=terminator;_textTermination=textTermination;}
        public IMessageIo Open(DriverOpenContext c) {
            if(c.Ownership!=ConnectionOwnership.Owned)throw Error(DriverErrorKind.InvalidArgument,"Allocating VISA provider requires Owned");var binding=Array.Find(_bindings,b=>Key(b.Endpoint)==Key(c.Candidate.Endpoint))!;var session=Port.Call(()=>_open(c.Candidate.Endpoint.Address))??throw Error(DriverErrorKind.DriverContractViolation,"VISA provider returned null session");
            try {if(session.ResourceClass!="INSTR"||session.HardwareInterfaceType!=HardwareInterfaceType.Gpib||session.HardwareInterfaceNumber!=binding.Bus.Board||session.PrimaryAddress!=binding.Device.Primary||(binding.Device.Secondary is {} secondary?session.SecondaryAddress!=secondary:session.SecondaryAddress!= -1))throw Error(DriverErrorKind.DriverContractViolation,"Resolved VISA attributes differ from bound physical identity");session.TerminationCharacterEnabled=false;session.SendEndEnabled=true;return new EoiMessageIo(new Port(session),_timeout,_max,_terminator,_textTermination);}catch(Exception original){try{session.Dispose();}catch(Exception cleanup){throw new DriverException(DriverErrorKind.Transport,"VISA open failed and cleanup also failed",new AggregateException(original,cleanup));}if(original is DriverException)throw;throw new DriverException(DriverErrorKind.Transport,"VISA open configuration failed",original);}
        }
    }
    private sealed class Port(IGpibSession session):IEoiPort {
        private static int Milliseconds(TimeSpan value)=>checked((int)Math.Clamp(Math.Ceiling(value.TotalMilliseconds),1,3600000));
        internal static T Call<T>(Func<T> action){try{return action();}catch(IOTimeoutException e){throw new DriverException(DriverErrorKind.Timeout,"VISA operation timed out",e);}catch(DriverException){throw;}catch(Exception e){throw new DriverException(DriverErrorKind.Transport,"VISA operation failed",e);}}
        public void WriteComplete(ReadOnlySpan<byte> bytes,TimeSpan remaining){var copy=bytes.ToArray();Call(()=>{session.TimeoutMilliseconds=Milliseconds(remaining);session.RawIO.Write(copy);return true;});}
        public int Read(Span<byte> buffer,TimeSpan remaining,out bool endReceived){var capacity=buffer.Length;ReadStatus status=ReadStatus.Unknown;var bytes=Call(()=>{session.TimeoutMilliseconds=Milliseconds(remaining);return session.RawIO.Read(capacity,out status);});if(bytes.Length>buffer.Length||status is not(ReadStatus.EndReceived or ReadStatus.MaximumCountReached)||status==ReadStatus.MaximumCountReached&&bytes.Length!=capacity)throw Error(DriverErrorKind.Parse,"VISA read did not establish native END/count framing");bytes.CopyTo(buffer);endReceived=status==ReadStatus.EndReceived;return bytes.Length;}
        public byte ReadStatusByte(TimeSpan remaining){var status=Call(()=>{session.TimeoutMilliseconds=Milliseconds(remaining);return (long)session.ReadStatusByte();});if(status is <0 or >255)throw Error(DriverErrorKind.Parse,"VISA status byte exceeds8bits");return(byte)status;}
        public void DeviceClear(TimeSpan remaining)=>Call(()=>{session.TimeoutMilliseconds=Milliseconds(remaining);session.Clear();return true;});
        public void Dispose()=>Call(()=>{session.Dispose();return true;});
    }
}
/// <summary>Explicit identity-bound interface clear; the host owns the session.
/// Native IFC may block beyond VISA I/O timeout. The coordinator fences admission
/// until the call returns and judges the deadline after return; no preemption promise.</summary>
public sealed class GpibVisaInterfaceClear: IInterfaceClear {
    private readonly IGpibInterfaceSession _session;
    public BusKey BoundBus {get;}
    public GpibVisaInterfaceClear(IGpibInterfaceSession session,BusKey expectedBus){ArgumentNullException.ThrowIfNull(session);ArgumentNullException.ThrowIfNull(expectedBus);try{if(session.ResourceClass!="INTFC"||session.HardwareInterfaceType!=HardwareInterfaceType.Gpib||session.HardwareInterfaceNumber!=expectedBus.Board||!session.IsSystemController)throw new DriverException(DriverErrorKind.InvalidArgument,"Matching system-controller interface session required");}catch(DriverException){throw;}catch(IOTimeoutException e){throw new DriverException(DriverErrorKind.Timeout,"VISA interface admission timed out",e);}catch(Exception e){throw new DriverException(DriverErrorKind.Transport,"VISA interface admission failed",e);}_session=session;BoundBus=expectedBus;}
    public void ClearInterface(TimeSpan remaining){if(remaining<=TimeSpan.Zero)throw new DriverException(DriverErrorKind.Timeout,"Interface-clear deadline expired");try{_session.TimeoutMilliseconds=checked((int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds),1,3600000));_session.SendInterfaceClear();}catch(IOTimeoutException e){throw new DriverException(DriverErrorKind.Timeout,"VISA interface clear timed out",e);}catch(Exception e){throw new DriverException(DriverErrorKind.Transport,"VISA interface clear failed",e);}}
}
