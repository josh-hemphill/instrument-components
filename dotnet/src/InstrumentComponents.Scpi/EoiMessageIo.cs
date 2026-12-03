using System.Diagnostics;
using System.Text;
using InstrumentComponents.Drivers;
namespace InstrumentComponents.Scpi;
/// <summary>END is native EOI, independent of count or termination-character completion.
/// The provider writes only into caller-owned storage and honors remaining deadlines.</summary>
public enum TextTermination {LineFeed,EndOfMessage}
public interface IEoiPort:IDisposable {
    void WriteComplete(ReadOnlySpan<byte> bytes,TimeSpan remaining);
    int Read(Span<byte> buffer,TimeSpan remaining,out bool endReceived);
    byte ReadStatusByte(TimeSpan remaining);
    void DeviceClear(TimeSpan remaining);
}
/// <summary>Synchronous bounded message framing. Use worker execution for blocking providers.</summary>
public sealed class EoiMessageIo: IMessageIo
{
    private readonly IEoiPort _port;private readonly TimeSpan _timeout;private readonly int _max;private readonly byte[] _terminator;private bool _closed;private readonly TextTermination _textTermination;
    public EoiMessageIo(IEoiPort port,TimeSpan timeout,int maxBodyBytes=65536,string terminator="\n",TextTermination textTermination=TextTermination.LineFeed) {
        ArgumentNullException.ThrowIfNull(port);if(timeout<=TimeSpan.Zero||timeout>TimeSpan.FromSeconds(3600)||maxBodyBytes is <=0 or >1000000||terminator is not("" or "\n" or "\r\n")||!Enum.IsDefined(textTermination))throw Error(DriverErrorKind.InvalidArgument,"Invalid complete-message host policy");_port=port;_timeout=timeout;_max=maxBodyBytes;_terminator=Encoding.ASCII.GetBytes(terminator);_textTermination=textTermination;
    }
    private static DriverException Error(DriverErrorKind kind,string message)=>new(kind,message);
    public MessageCapabilities Capabilities=>new(_max,EndOfMessage:true,RawMessages:true,StatusByte:true,AddressedClear:true,BoundedQueries:true);
    private TimeSpan Remaining(long start){var left=_timeout-Stopwatch.GetElapsedTime(start);if(left<=TimeSpan.Zero)throw Error(DriverErrorKind.Timeout,"Complete-message deadline exceeded");return left;}
    private void Send(string message,long start) {
        if(_closed)throw Error(DriverErrorKind.SessionClosed,"Message resource closed");if(message is null||message.Length is 0 or >65536||message.Any(c=>!char.IsAscii(c)||char.IsControl(c)))throw Error(DriverErrorKind.InvalidArgument,"Invalid message body");
        var bytes=new byte[message.Length+_terminator.Length];Encoding.ASCII.GetBytes(message,bytes);_terminator.CopyTo(bytes,message.Length);_port.WriteComplete(bytes,Remaining(start));Remaining(start);
    }
    private byte[] Receive(int max,long start) {
        var bytes=new byte[max+1];var total=0;while(true){var count=Math.Min(4096,bytes.Length-total);var n=_port.Read(bytes.AsSpan(total,count),Remaining(start),out var end);Remaining(start);if(n<=0||n>count)throw Error(DriverErrorKind.Transport,"Invalid native read progress");total+=n;if(total>max)throw Error(DriverErrorKind.Parse,"Complete message exceeds allocation bound");if(end)return bytes.AsSpan(0,total).ToArray();if(total==bytes.Length)throw Error(DriverErrorKind.Parse,"Missing native END");}
    }
    public void Write(string message)=>Send(message,Stopwatch.GetTimestamp());
    public string Query(string message)=>QueryBounded(message,Math.Min(256,_max));
    public string QueryBounded(string message,int maxBytes) {
        if(maxBytes<=0||maxBytes>_max)throw Error(DriverErrorKind.InvalidArgument,"Query bound exceeds host policy");var start=Stopwatch.GetTimestamp();Send(message,start);var bytes=Receive(maxBytes+2,start);var n=bytes.Length;if(_textTermination==TextTermination.LineFeed&&(n==0||bytes[n-1]!=10))throw Error(DriverErrorKind.Parse,"Text response requires LF and native END");if(n>0&&bytes[n-1]==10){n--;if(n>0&&bytes[n-1]==13)n--;}if(n==0||n>maxBytes||bytes.Take(n).Any(b=>b>127||char.IsControl((char)b)))throw Error(DriverErrorKind.Parse,"Invalid single ASCII response body");return Encoding.ASCII.GetString(bytes,0,n);
    }
    public byte[] QueryBytes(string message,int maxBytes) {if(maxBytes<=0||maxBytes>_max)throw Error(DriverErrorKind.InvalidArgument,"Raw bound exceeds host policy");var start=Stopwatch.GetTimestamp();Send(message,start);return Receive(maxBytes,start);}
    public byte ReadStatusByte(TimeSpan remaining) {if(_closed)throw Error(DriverErrorKind.SessionClosed,"Message resource closed");if(remaining<=TimeSpan.Zero)throw Error(DriverErrorKind.Timeout,"Status deadline exceeded");var start=Stopwatch.GetTimestamp();var budget=remaining<_timeout?remaining:_timeout;var result=_port.ReadStatusByte(budget);if(Stopwatch.GetElapsedTime(start)>=budget)throw Error(DriverErrorKind.Timeout,"Late status byte");return result;}
    public void DeviceClear(){if(_closed)throw Error(DriverErrorKind.SessionClosed,"Message resource closed");var start=Stopwatch.GetTimestamp();_port.DeviceClear(Remaining(start));Remaining(start);}
    public void Dispose(){if(_closed)return;_port.Dispose();_closed=true;}
}
