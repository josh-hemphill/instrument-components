using Ivi.Visa;
using InstrumentComponents.Drivers;
using InstrumentComponents.Scpi;
using InstrumentComponents.Visa;
using System.Text;
ProviderProof.Run();
internal static class ProviderProof {
    private static readonly BusKey Key=new("static-ivi-proof",2);
    private static readonly BusDeviceAddress Address=new(7,4);
    private static readonly DeviceCandidate Candidate=new(new("scpi","alias"),new());
    private static readonly TimeSpan Limit=TimeSpan.FromSeconds(1);
    internal static void Require(bool b){if(!b)throw new InvalidOperationException("Provider proof assertion failed");}
    private static void Error(DriverErrorKind kind,Action action){try{action();throw new InvalidOperationException("Expected "+kind);}catch(DriverException e){Require(e.Kind==kind);}}
    private static GpibMessageConnector Connector(FakeGpib f,BusCoordinator c,TextTermination text=TextTermination.LineFeed)=>new(_=>f,c,[new(Candidate.Endpoint,Key,Address)],Limit,8192,textTermination:text);
    private static IMessageIo Open(GpibMessageConnector source)=>source.Open(new(Candidate,ConnectionOwnership.Owned));
    private static BusCoordinator Board(IInterfaceClear? clear=null){var c=new BusCoordinator();c.RegisterBus(Key,clear);return c;}
    internal static void Run(){
        {
            var f=new FakeGpib();var c=Board();
            Error(DriverErrorKind.InvalidArgument,()=>new GpibMessageConnector(_=>throw new InvalidOperationException("Opener must not run"),c,[new(Candidate.Endpoint,Key,Address)],Limit,textTermination:(TextTermination)99));
            foreach(var bindings in new BusBinding[][] {
                [new(new("gpib","alias"),Key,Address),new(new(" GPIB ","alias"),Key,Address)],
                [null!], [new(null!,Key,Address)], [new(Candidate.Endpoint,null!,Address)] }) {
                Error(DriverErrorKind.InvalidArgument,()=>new GpibMessageConnector(_=>f,c,bindings,Limit));
                Require(f.Writes.Count==0&&f.Closes==0);
            }
        }
        {
            var f=new FakeGpib{Class="INTFC"};var clear=new GpibVisaInterfaceClear(f,Key);
            foreach(var wrong in new[]{new BusKey(Key.Provider,3),new BusKey("other-provider",2)}) {
                var rejected=new BusCoordinator();Error(DriverErrorKind.InvalidArgument,()=>rejected.RegisterBus(wrong,clear));Require(f.Ifcs==0);
            }
        }
        foreach(var invalidate in new Action<FakeGpib>[] { f=>f.Board=3,f=>f.Primary=8,f=>f.Secondary=-1,f=>f.Class="INTFC",f=>f.Interface=HardwareInterfaceType.Usb }){
            var f=new FakeGpib();invalidate(f);var c=Board();var source=Connector(f,c);Error(DriverErrorKind.DriverContractViolation,()=>Open(source));Require(f.Closes==1&&f.Writes.Count==0);f.Board=2;f.Primary=7;f.Secondary=4;f.Class="INSTR";f.Interface=HardwareInterfaceType.Gpib;Open(source).Dispose();Require(f.Closes==2);
        }
        foreach(var text in new[]{TextTermination.LineFeed,TextTermination.EndOfMessage}){
            var f=new FakeGpib();var c=Board();using var io=Open(Connector(f,c,text));Require(!f.Termination&&f.SendEnd&&f.Writes.Count==0);
            using var lease=io.BeginTransaction();using var scope=lease!.Enter();
            f.Frames.Enqueue((Encoding.ASCII.GetBytes(text==TextTermination.LineFeed?"42\n":"42"),ReadStatus.EndReceived));Require(io.Query("TEXT?")=="42");
            var first=Enumerable.Range(0,4096).Select(i=>(byte)(i%256)).ToArray();f.Frames.Enqueue((first,ReadStatus.MaximumCountReached));f.Frames.Enqueue((new byte[]{13,10},ReadStatus.EndReceived));var bytes=io.QueryBytes("RAW?",8192);Require(bytes.SequenceEqual(first.Concat(new byte[]{13,10})));
            f.Status=13;Require(io.ReadStatusByte(Limit)==13);io.DeviceClear();Require(f.Clears==1);lease.Complete();Require(f.Timeout>0&&f.Timeout<=1000);
        }
        foreach(var frame in new[]{(new byte[]{1},ReadStatus.MaximumCountReached),(new byte[]{1},ReadStatus.Unknown)}){
            var f=new FakeGpib();var c=Board();using var io=Open(Connector(f,c));var lease=io.BeginTransaction();using(lease!.Enter()){f.Frames.Enqueue(frame);Error(DriverErrorKind.Parse,()=>io.QueryBytes("BAD?",8192));}lease.Dispose();Require(c.NeedsRecovery(Key,Address));
        }
        {
            var f=new FakeGpib{Status=256};var c=Board();using var io=Open(Connector(f,c));using var lease=io.BeginTransaction();using var scope=lease!.Enter();Error(DriverErrorKind.Parse,()=>io.ReadStatusByte(Limit));
        }
        {
            var f=new FakeGpib{FailClose=true};var c=Board();var source=Connector(f,c);var io=Open(source);Error(DriverErrorKind.Transport,io.Dispose);io.Dispose();Require(f.Closes==1);using var reopened=Open(source);Error(DriverErrorKind.SessionNeedsRecovery,()=>reopened.BeginTransaction());using(var lease=reopened.BeginTransaction(true)){using var scope=lease!.Enter();reopened.DeviceClear();lease.Complete();}Require(!c.NeedsRecovery(Key,Address));
        }
        foreach(var bad in new[]{0,1,2}){var f=new FakeGpib{Class="INTFC"};if(bad==0)f.Class="INSTR";if(bad==1)f.Board=3;if(bad==2)f.SystemController=false;Error(DriverErrorKind.InvalidArgument,()=>new GpibVisaInterfaceClear(f,Key));Require(f.Ifcs==0);}
        {
            var f=new FakeGpib{Class="INTFC",FailIfc=true};var clear=new GpibVisaInterfaceClear(f,Key);var c=Board(clear);Error(DriverErrorKind.Transport,()=>c.AbortBus(Key,Limit));Require(c.Snapshot(Key).Failed&&f.Ifcs==1);f.FailIfc=false;c.AbortBus(Key,Limit);Require(!c.Snapshot(Key).Failed&&f.Ifcs==2&&f.Closes==0);
        }
        Console.WriteLine("PASS static IVI GPIB provider: passive identity admission, END/count framing, status, SDC, close retirement and explicit IFC retry; no vendor installation or hardware");
    }
}
internal sealed unsafe partial class FakeGpib {
    internal short Board=2,Primary=7,Secondary=4;internal string Class="INSTR";internal HardwareInterfaceType Interface=HardwareInterfaceType.Gpib;
    internal bool SystemController=true,Termination=true,SendEnd,FailClose,FailIfc;internal int Closes,Clears,Ifcs,Timeout,Status;
    internal readonly Queue<(byte[] Bytes,ReadStatus Status)> Frames=new();internal readonly List<byte[]> Writes=new();
}
