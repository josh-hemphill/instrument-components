using System.Collections.Concurrent;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
namespace InstrumentComponents.Runtime.Tests;
public sealed class ExplicitRecoveryTests
{
    private static readonly Endpoint Endpoint=new("scpi","simulated");
    private sealed class Host:IScpiConnector,IAsyncScpiConnector
    {
        internal readonly ConcurrentQueue<string> Events=new();internal int FailRead=1,FailClear;internal bool ClearCapability=true,HostRecover=false;
        internal readonly ManualResetEventSlim ClearEntered=new(),ClearRelease=new(true);
        public IMessageIo Open(DriverOpenContext context)=>new Io(this);
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();return ValueTask.FromResult<IAsyncMessageIo>(new Io(this));}
        private sealed class Io(Host host):IMessageIo,IAsyncMessageIo
        {
            public MessageCapabilities Capabilities=>new(AddressedClear:host.ClearCapability);
            public void Write(string message)=>host.Events.Enqueue(message);
            public string Query(string message){host.Events.Enqueue(message);if(Interlocked.Exchange(ref host.FailRead,0)!=0)throw new DriverException(DriverErrorKind.Transport,"Injected incomplete response");return "1";}
            public void DeviceClear(){host.Events.Enqueue("SDC-start");host.ClearEntered.Set();if(!host.ClearRelease.Wait(TimeSpan.FromSeconds(5)))throw new DriverException(DriverErrorKind.Timeout,"Test clear deadline");if(Interlocked.Exchange(ref host.FailClear,0)!=0)throw new DriverException(DriverErrorKind.Transport,"Injected clear failure");host.Events.Enqueue("SDC-complete");}
            public void Recover(){host.Events.Enqueue("host-recover");if(!host.HostRecover)throw new DriverException(DriverErrorKind.SessionNeedsRecovery,"No configured clean-boundary strategy");}
            public ValueTask WriteAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();Write(message);return ValueTask.CompletedTask;}
            public ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();return ValueTask.FromResult(Query(message));}
            public ValueTask DeviceClearAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();DeviceClear();return ValueTask.CompletedTask;}
            public ValueTask RecoverAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();Recover();return ValueTask.CompletedTask;}
            public void Dispose()=>host.Events.Enqueue("close");
        }
    }
    private sealed class Engine:IMessageEngine
    {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll,Operation.CatalogDeviceClear,Operation.CatalogAbortAndReset};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>request switch {
            SwitchOpenAllRequest=>[new("read",b=>b=="1"?null:throw new DriverException(DriverErrorKind.Parse,"Bad synthetic reply"))],
            DeviceClearRequest=>[new("",Action:MessageAction.DeviceClear)],
            AbortAndResetRequest=>[new("",Action:MessageAction.DeviceClear),new("reset")],
            _=>throw new DriverException(DriverErrorKind.UnsupportedOperation,"Unsupported synthetic operation"),
        };
    }
    private sealed class Factory(IScpiConnector source,IAsyncScpiConnector native):IDriverFactory
    {
        public DriverDescriptor Descriptor=>new("test.recovery",DriverContract.Major,[new ExactIdentityRule("scpi","Example","GENERIC")],new Engine().Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.Sync,ExecutionMode.NativeAsync,ExecutionMode.WorkerAsync};
        public IDeviceBackend Open(DriverOpenContext context)=>new MessageDevice(new Engine(),source.Open(context),context.Ownership);
        public async ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken cancellationToken=default)=>new AsyncMessageDevice(new Engine(),await native.OpenAsync(context,cancellationToken),context.Ownership);
    }
    private static (DriverRegistry Registry,BusCoordinator Coordinator,BusKey Key) Setup(Host host)
    {
        var key=new BusKey("runtime-simulator",0);var coordinator=new BusCoordinator();coordinator.RegisterBus(key);BusBinding[] bindings=[new(Endpoint,key,new(1))];
        return(new([new Factory(new CoordinatedConnector(host,coordinator,bindings),new CoordinatedAsyncConnector(host,coordinator,bindings))]),coordinator,key);
    }
    private static DeviceCandidate Candidate=>new(Endpoint,new());
    private static readonly DriverSelection Select=new(DriverId:"test.recovery");
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public async Task ExplicitClearAndAbortResetRecoverThroughRegisteredFrontends(int mode)
    {
        var host=new Host();var(registry,coordinator,key)=Setup(host);
        DeviceHandle? sync=mode==0?registry.Open(Candidate,Select):null;
        NativeDeviceHandle? native=mode==1?await registry.OpenNativeAsync(Candidate,Select):null;
        WorkerDeviceHandle? worker=mode==2?await registry.OpenWorkerAsync(Candidate,Select):null;
        Task<CatalogReply> Invoke(CatalogRequest request)=>mode switch{0=>Task.FromResult(sync!.Invoke(request)),1=>native!.InvokeAsync(request),_=>worker!.InvokeAsync(request)};
        try {
            Assert.Equal(DriverErrorKind.Transport,(await Assert.ThrowsAsync<DriverException>(()=>Invoke(new SwitchOpenAllRequest()))).Kind);
            Assert.True(coordinator.NeedsRecovery(key,new(1)));
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>Invoke(new SwitchOpenAllRequest()))).Kind);
            var failure=await Record.ExceptionAsync(async()=>{if(mode==0)sync!.Recover();else if(mode==1)await native!.RecoverAsync();else await worker!.RecoverAsync();});
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.IsType<DriverException>(failure).Kind);Assert.DoesNotContain("SDC-start",host.Events);
            await Invoke(new DeviceClearRequest());Assert.False(coordinator.NeedsRecovery(key,new(1)));await Invoke(new SwitchOpenAllRequest());
            host.FailRead=1;await Assert.ThrowsAsync<DriverException>(()=>Invoke(new SwitchOpenAllRequest()));host.FailClear=1;
            Assert.Equal(DriverErrorKind.Transport,(await Assert.ThrowsAsync<DriverException>(()=>Invoke(new AbortAndResetRequest()))).Kind);Assert.DoesNotContain("reset",host.Events);Assert.True(coordinator.NeedsRecovery(key,new(1)));
            await Invoke(new AbortAndResetRequest());Assert.Equal(1,host.Events.Count(e=>e=="reset"));Assert.False(coordinator.NeedsRecovery(key,new(1)));await Invoke(new SwitchOpenAllRequest());
        }
        finally{if(sync is not null)sync.Close();else if(native is not null)await native.CloseAsync();else await worker!.CloseAsync();}
        Assert.Equal(1,host.Events.Count(e=>e=="close"));
    }
    [Fact]
    public async Task AbandonedWorkerRecoveryCannotClearTheRuntimeRecoveryRequirement()
    {
        var host=new Host();var(registry,_,_)=Setup(host);var worker=await registry.OpenWorkerAsync(Candidate,Select);
        try {
            await Assert.ThrowsAsync<DriverException>(()=>worker.InvokeAsync(new SwitchOpenAllRequest()));host.ClearRelease.Reset();using var cancellation=new CancellationTokenSource();
            var recovery=worker.InvokeAsync(new AbortAndResetRequest(),cancellation.Token);Assert.True(host.ClearEntered.Wait(TimeSpan.FromSeconds(5)));cancellation.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>recovery);
            Assert.True(worker.Draining);host.ClearRelease.Set();Assert.True(SpinWait.SpinUntil(()=>!worker.Draining,TimeSpan.FromSeconds(5)));Assert.True(worker.RecoveryRequired);
            await Assert.ThrowsAsync<DriverException>(()=>worker.InvokeAsync(new SwitchOpenAllRequest()));await worker.InvokeAsync(new DeviceClearRequest());Assert.False(worker.RecoveryRequired);
        }
        finally{host.ClearRelease.Set();await worker.CloseAsync();}
    }
    [Fact]
    public async Task MissingClearCapabilityRejectsRecoveryBeforeAnyClearOrResetTraffic()
    {
        var host=new Host{ClearCapability=false};var(registry,_,_)=Setup(host);using var handle=registry.Open(Candidate,Select);
        await Assert.ThrowsAsync<DriverException>(()=>Task.FromResult(handle.Invoke(new SwitchOpenAllRequest())));
        Assert.Equal(DriverErrorKind.UnsupportedOperation,Assert.Throws<DriverException>(()=>handle.Invoke(new AbortAndResetRequest())).Kind);Assert.DoesNotContain(host.Events,e=>e.StartsWith("SDC")||e=="reset");
    }
}
