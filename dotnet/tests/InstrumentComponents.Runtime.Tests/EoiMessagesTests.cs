using System.Text;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
namespace InstrumentComponents.Runtime.Tests;
public sealed class EoiMessagesTests
{
    private sealed class Port(IEnumerable<(byte[] Bytes,bool End)> frames):IEoiPort {
        private readonly Queue<(byte[],bool)> _frames=new(frames);private byte[]? _tail;private bool _end;
        internal readonly List<int> Buffers=[];internal readonly List<byte[]> Writes=[];
        public void WriteComplete(ReadOnlySpan<byte> bytes,TimeSpan remaining){Assert.True(remaining>TimeSpan.Zero);Writes.Add(bytes.ToArray());}
        public int Read(Span<byte> buffer,TimeSpan remaining,out bool endReceived){Buffers.Add(buffer.Length);Assert.True(remaining>TimeSpan.Zero);if(_tail is null){if(!_frames.TryDequeue(out var next))throw new DriverException(DriverErrorKind.Timeout,"Missing END");(_tail,_end)=next;}var n=Math.Min(buffer.Length,_tail.Length);_tail.AsSpan(0,n).CopyTo(buffer);_tail=_tail[n..];endReceived=_tail.Length==0&&_end;if(_tail.Length==0)_tail=null;return n;}
        public byte ReadStatusByte(TimeSpan remaining)=>8;
        public void DeviceClear(TimeSpan remaining){}
        public void Dispose(){}
    }
    [Fact]public void RawRetainsMultilineAndCrStatusPayload(){foreach(var b in new byte[]{0,10,13}){var p=new Port([(new byte[]{0x22,b},true)]);using var io=new EoiMessageIo(p,TimeSpan.FromSeconds(1));Assert.Equal(new byte[]{0x22,b},io.QueryBytes("D6,T4",2));Assert.Equal(Encoding.ASCII.GetBytes("D6,T4\n"),p.Writes.Single());}}
    [Fact]public void LargeTransferUsesBoundedChunksAndNativeEnd(){var bytes=Encoding.ASCII.GetBytes("a\r\nb\n"+new string('x',12000));var p=new Port([(bytes,true)]);using var io=new EoiMessageIo(p,TimeSpan.FromSeconds(1));Assert.Equal(bytes,io.QueryBytes("D7,T4",bytes.Length));Assert.All(p.Buffers,n=>Assert.InRange(n,1,4096));}
    [Theory][InlineData("1")][InlineData("1\n2\n")][InlineData("1\r")][InlineData("1\t\n")]
    public void TextRejectsIncompleteOrAdditionalRecords(string text){using var io=new EoiMessageIo(new Port([(Encoding.ASCII.GetBytes(text),true)]),TimeSpan.FromSeconds(1));Assert.Equal(DriverErrorKind.Parse,Assert.Throws<DriverException>(()=>io.QueryBounded("Q?",256)).Kind);}
    [Fact]public void LfWithoutNativeEndDoesNotComplete(){using var io=new EoiMessageIo(new Port([(Encoding.ASCII.GetBytes("1\n"),false)]),TimeSpan.FromSeconds(1));Assert.Equal(DriverErrorKind.Timeout,Assert.Throws<DriverException>(()=>io.QueryBounded("Q?",256)).Kind);}
    [Fact]public void RawBudgetLimitsNativeAllocation(){var p=new Port([(new byte[257],true)]);using var io=new EoiMessageIo(p,TimeSpan.FromSeconds(1));Assert.Equal(DriverErrorKind.Parse,Assert.Throws<DriverException>(()=>io.QueryBytes("Q?",256)).Kind);Assert.Equal(257,p.Buffers.Single());}
    [Fact]public void TextPreservesPayloadWhitespace(){using var io=new EoiMessageIo(new Port([(Encoding.ASCII.GetBytes(" 1 \r\n"),true)]),TimeSpan.FromSeconds(1));Assert.Equal(" 1 ",io.QueryBounded("Q?",4));}
    [Fact]public void EoiOnlyTextIsAnExplicitHostPolicy(){using var io=new EoiMessageIo(new Port([(Encoding.ASCII.GetBytes("1"),true)]),TimeSpan.FromSeconds(1),textTermination:TextTermination.EndOfMessage);Assert.Equal("1",io.QueryBounded("Q?",256));}
}
