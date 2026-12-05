using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
namespace InstrumentComponents.Runtime.Tests;

public sealed class CallerCancellationCommitTests
{
    private static readonly BusKey Key=new("late-caller",0);
    private static readonly Endpoint Endpoint=new("scpi","native");
    private sealed class Host:IAsyncScpiConnector,IAsyncMessageIo
    {
        internal CancellationTokenSource? CancelOnReturn;
        internal int Queries,Recoveries;internal bool Malformed;
        public MessageCapabilities Capabilities=>new();
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken cancellationToken=default)=>ValueTask.FromResult<IAsyncMessageIo>(this);
        public ValueTask WriteAsync(string message,CancellationToken cancellationToken=default)=>ValueTask.CompletedTask;
        public ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){Queries++;CancelOnReturn?.Cancel();return ValueTask.FromResult(Malformed?"bad":"1");}
        public ValueTask RecoverAsync(CancellationToken cancellationToken=default){Recoveries++;CancelOnReturn?.Cancel();return ValueTask.CompletedTask;}
        public void Dispose(){}
    }
    private sealed class Engine(bool refuse):IMessageEngine
    {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>[new("READ?",b=>b=="bad"?throw new DriverException(DriverErrorKind.Parse,"Malformed native body"):refuse?throw new DriverException(DriverErrorKind.InvalidArgument,"Known live state refusal"):null)];
    }
    [Theory][InlineData(false,false,false)][InlineData(false,true,false)][InlineData(true,false,false)][InlineData(true,true,false)][InlineData(false,false,true)][InlineData(true,false,true)]
    public async Task CallerCancellationAfterConsumedReplyCannotCompleteOrMakeRefusalHealthy(bool coordinated,bool refuse,bool malformed)
    {
        var host=new Host{Malformed=malformed};var bus=new BusCoordinator();bus.RegisterBus(Key);
        IAsyncScpiConnector source=coordinated?new CoordinatedAsyncConnector(host,bus,[new(Endpoint,Key,new(1))]):host;
        using var io=await source.OpenAsync(new(new(Endpoint,new()),ConnectionOwnership.Owned));
        using var device=new AsyncMessageDevice(new Engine(refuse),io,ConnectionOwnership.Borrowed);
        using var cancellation=new CancellationTokenSource();host.CancelOnReturn=cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>device.InvokeAsync(new SwitchOpenAllRequest(),cancellation.Token).AsTask());
        Assert.Equal(1,host.Queries);
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);
        Assert.Equal(1,host.Queries);if(coordinated)Assert.True(bus.NeedsRecovery(Key,new(1)));
        host.CancelOnReturn=null;host.Malformed=false;await device.RecoverAsync();if(coordinated)Assert.False(bus.NeedsRecovery(Key,new(1)));
        if(refuse)Assert.Equal(DriverErrorKind.InvalidArgument,(await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);
        else await device.InvokeAsync(new SwitchOpenAllRequest());
        Assert.Equal(2,host.Queries);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task CallerCancellationAfterRecoveryReturnCannotClearQuarantine(bool coordinated)
    {
        var host=new Host();var bus=new BusCoordinator();bus.RegisterBus(Key);
        IAsyncScpiConnector source=coordinated?new CoordinatedAsyncConnector(host,bus,[new(Endpoint,Key,new(1))]):host;
        using var io=await source.OpenAsync(new(new(Endpoint,new()),ConnectionOwnership.Owned));
        using var device=new AsyncMessageDevice(new Engine(false),io,ConnectionOwnership.Borrowed);
        using(var first=new CancellationTokenSource()){host.CancelOnReturn=first;await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>device.InvokeAsync(new SwitchOpenAllRequest(),first.Token).AsTask());}
        using var cancellation=new CancellationTokenSource();host.CancelOnReturn=cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>device.RecoverAsync(cancellation.Token).AsTask());
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);
        Assert.Equal(1,host.Recoveries);if(coordinated)Assert.True(bus.NeedsRecovery(Key,new(1)));
        host.CancelOnReturn=null;await device.RecoverAsync();await device.InvokeAsync(new SwitchOpenAllRequest());
        Assert.Equal(2,host.Recoveries);if(coordinated)Assert.False(bus.NeedsRecovery(Key,new(1)));
    }

    private sealed class DirectBackend:IAsyncDeviceBackend,IAsyncCatalogBackend
    {
        internal CancellationTokenSource? CancelRecovery;internal int Calls,Recoveries,Closes;
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IAsyncCatalogBackend Catalog=>this;
        public ValueTask<CatalogReply> InvokeAsync(CatalogRequest request,CancellationToken cancellationToken=default){if(++Calls==1)throw new DriverException(DriverErrorKind.Transport,"Force runtime quarantine");return ValueTask.FromResult<CatalogReply>(new CatalogReply.Empty());}
        public ValueTask RecoverAsync(CancellationToken cancellationToken=default){Recoveries++;CancelRecovery?.Cancel();return ValueTask.CompletedTask;}
        public void Dispose()=>Closes++;
    }
    private sealed class DirectFactory(DirectBackend backend):IDriverFactory
    {
        public DriverDescriptor Descriptor=>new("test.direct-late",DriverContract.Major,[new ExactIdentityRule("scpi","Example","LATE")],backend.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.NativeAsync};
        public ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken cancellationToken=default)=>ValueTask.FromResult<IAsyncDeviceBackend>(backend);
    }
    [Fact]
    public async Task RegistryRecoveryRejectsLateCancellationFromAnIndependentNativeBackend()
    {
        var backend=new DirectBackend();var registry=new DriverRegistry([new DirectFactory(backend)]);
        var handle=await registry.OpenNativeAsync(new(Endpoint,new()),new(DriverId:"test.direct-late"));
        try {
            await Assert.ThrowsAsync<DriverException>(()=>handle.InvokeAsync(new SwitchOpenAllRequest()));Assert.True(handle.RecoveryRequired);
            using var cancellation=new CancellationTokenSource();backend.CancelRecovery=cancellation;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>handle.RecoverAsync(cancellation.Token));Assert.True(handle.RecoveryRequired);
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>handle.InvokeAsync(new SwitchOpenAllRequest()))).Kind);Assert.Equal(1,backend.Calls);
            backend.CancelRecovery=null;await handle.RecoverAsync();Assert.False(handle.RecoveryRequired);await handle.InvokeAsync(new SwitchOpenAllRequest());Assert.Equal(2,backend.Calls);Assert.Equal(2,backend.Recoveries);
        } finally {await handle.CloseAsync();}
        Assert.Equal(1,backend.Closes);
    }
    private sealed class OpaqueSync:IDeviceBackend,ICatalogBackend {
        internal readonly ManualResetEventSlim Entered=new(),Release=new();internal int Calls;
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};public ICatalogBackend Catalog=>this;
        public CatalogReply Invoke(CatalogRequest request){Interlocked.Increment(ref Calls);Entered.Set();if(!Release.Wait(TimeSpan.FromSeconds(5)))throw new TimeoutException("Bounded opaque test provider");return new CatalogReply.Empty();}
        public void Dispose(){}
    }
    private sealed class OpaqueFactory(OpaqueSync backend):IDriverFactory {
        public DriverDescriptor Descriptor=>new("test.opaque",DriverContract.Major,[new ExactIdentityRule("opaque","Example","Block")],backend.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.Sync};public IDeviceBackend Open(DriverOpenContext context)=>backend;
    }
    [Fact]public async Task CancelledOpaqueSyncBackendDrainsThenQuarantinesQueuedWork(){
        var backend=new OpaqueSync();var registry=new DriverRegistry([new OpaqueFactory(backend)]);var h=registry.Open(new(new("opaque","fixture"),new()),new(DriverId:"test.opaque"));using var caller=new CancellationTokenSource();
        var first=Task.Run(()=>Assert.Throws<DriverException>(()=>h.Invoke(new SwitchOpenAllRequest(),caller.Token)));Task<DriverException>? second=null;
        try{Assert.True(backend.Entered.Wait(TimeSpan.FromSeconds(5)));caller.Cancel();Assert.False(first.IsCompleted);second=Task.Run(()=>Assert.Throws<DriverException>(()=>h.Invoke(new SwitchOpenAllRequest())));Assert.True(SpinWait.SpinUntil(()=>h.PendingOperations>0,TimeSpan.FromSeconds(5)));Assert.Equal(1,backend.Calls);backend.Release.Set();Assert.Equal(DriverErrorKind.Cancelled,(await first.WaitAsync(TimeSpan.FromSeconds(5))).Kind);Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await second.WaitAsync(TimeSpan.FromSeconds(5))).Kind);Assert.Equal(1,backend.Calls);}
        finally{backend.Release.Set();await first;if(second is not null)await second;h.Close();}
    }

}
