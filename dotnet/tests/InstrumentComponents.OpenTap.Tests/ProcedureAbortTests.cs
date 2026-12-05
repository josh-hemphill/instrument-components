using System.Collections.Concurrent;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
using OpenTap;
namespace InstrumentComponents.OpenTap.Tests;
public sealed class ProcedureAbortTests {
    private sealed class Host:IScpiConnector,IAsyncScpiConnector,IMessageIo,IAsyncMessageIo {
        internal readonly TaskCompletionSource Entered=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Events=[];internal CancellationToken NativeToken;
        public MessageCapabilities Capabilities=>new(256,StatusByte:true,ExclusiveSession:true);
        public IMessageIo Open(DriverOpenContext context)=>this;
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken ct=default)=>ValueTask.FromResult<IAsyncMessageIo>(this);
        public void Write(string message){Events.Enqueue(message);if(message=="settle-start")Entered.TrySetResult();}
        public string Query(string message)=>throw new InvalidOperationException("No text query expected");
        public byte ReadStatusByte(TimeSpan remaining){Events.Enqueue("status");Entered.TrySetResult();return 0;}
        public ValueTask WriteAsync(string message,CancellationToken ct=default){ct.ThrowIfCancellationRequested();Write(message);return ValueTask.CompletedTask;}
        public ValueTask<string> QueryAsync(string message,CancellationToken ct=default)=>throw new InvalidOperationException("No text query expected");
        public async ValueTask<byte> ReadStatusByteAsync(TimeSpan remaining,CancellationToken ct=default){NativeToken=ct;Entered.TrySetResult();Events.Enqueue("status");await Task.Yield();ct.ThrowIfCancellationRequested();return 0;}
        public void Dispose(){}
    }
    private sealed class Engine(bool settle=false): IMessageEngine {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSpectrumAnalyzerWaitOpcWithTimeout};
        public MessageCapabilities Requirements(CatalogOperation operation)=>new(0,StatusByte:true,ExclusiveSession:true);
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>settle?[new("settle-start"),new("",Action:MessageAction.Settle,Duration:TimeSpan.FromSeconds(30)),new("forbidden")]:[new("",Action:MessageAction.PollStatus,Duration:TimeSpan.FromSeconds(30),ReadyMask:8,ErrorMask:1),new("forbidden")];
    }
    private sealed class Factory(Host host,bool settle):IDriverFactory {
        public DriverDescriptor Descriptor=>new("test.abort",DriverContract.Major,[new ExactIdentityRule("scpi","Example","Abort")],new Engine().Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.Sync,ExecutionMode.NativeAsync};
        public IDeviceBackend Open(DriverOpenContext context)=>new MessageDevice(new Engine(settle),host,context.Ownership);
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken ct=default)=>ValueTask.FromResult<IAsyncDeviceBackend>(new AsyncMessageDevice(new Engine(settle),host,context.Ownership));
    }
    [Theory][InlineData(false,false)][InlineData(true,false)][InlineData(false,true)][InlineData(true,true)]
    public async Task TapAbortInterruptsActualSdkWaitWithoutFollowingCommandOrResult(bool native,bool settle){
        var host=new Host();var registry=new DriverRegistry([new Factory(host,settle)]);var candidate=new DeviceCandidate(new("scpi","fixture"),new());var selected=new DriverSelection(DriverId:"test.abort");
        var sync=native?null:registry.Open(candidate,selected);var async=native?await registry.OpenNativeAsync(candidate,selected):null;
        var resource=new SpectrumAnalyzerInstrument();if(native)resource.AttachNativeDevice(async!,true);else resource.AttachDevice(sync!,true);
        var plan=new TestPlan();plan.ChildTestSteps.Add(new SpectrumAnalyzerWaitOpcWithTimeoutStep{Instrument=resource,Seconds=30});var tables=new ExtendedOperationOracleTests.Tables();var done=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=TapThread.Start(()=>{try{plan.Execute([tables]);}finally{done.TrySetResult();}},"SDK procedure abort");
        try{await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));if(settle){await Task.Delay(100);Assert.False(done.Task.IsCompleted);}thread.Abort();await done.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.DoesNotContain("forbidden",host.Events);Assert.Empty(tables.Values);if(native&&!settle)Assert.True(host.NativeToken.IsCancellationRequested);}
        finally{resource.Close();if(sync is not null)sync.Close();if(async is not null)await async.CloseAsync();}
    }
}
