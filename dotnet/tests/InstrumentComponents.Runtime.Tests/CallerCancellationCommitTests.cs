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
        internal int Queries,Recoveries;
        public MessageCapabilities Capabilities=>new();
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken cancellationToken=default)=>ValueTask.FromResult<IAsyncMessageIo>(this);
        public ValueTask WriteAsync(string message,CancellationToken cancellationToken=default)=>ValueTask.CompletedTask;
        public ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){Queries++;CancelOnReturn?.Cancel();return ValueTask.FromResult("1");}
        public ValueTask RecoverAsync(CancellationToken cancellationToken=default){Recoveries++;CancelOnReturn?.Cancel();return ValueTask.CompletedTask;}
        public void Dispose(){}
    }
    private sealed class Engine(bool refuse):IMessageEngine
    {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>[new("READ?",_=>refuse?throw new DriverException(DriverErrorKind.InvalidArgument,"Known live state refusal"):null)];
    }
    [Theory][InlineData(false,false)][InlineData(false,true)][InlineData(true,false)][InlineData(true,true)]
    public async Task CallerCancellationAfterConsumedReplyCannotCompleteOrMakeRefusalHealthy(bool coordinated,bool refuse)
    {
        var host=new Host();var bus=new BusCoordinator();bus.RegisterBus(Key);
        IAsyncScpiConnector source=coordinated?new CoordinatedAsyncConnector(host,bus,[new(Endpoint,Key,new(1))]):host;
        using var io=await source.OpenAsync(new(new(Endpoint,new()),ConnectionOwnership.Owned));
        using var device=new AsyncMessageDevice(new Engine(refuse),io,ConnectionOwnership.Borrowed);
        using var cancellation=new CancellationTokenSource();host.CancelOnReturn=cancellation;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>device.InvokeAsync(new SwitchOpenAllRequest(),cancellation.Token).AsTask());
        Assert.Equal(1,host.Queries);
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);
        Assert.Equal(1,host.Queries);if(coordinated)Assert.True(bus.NeedsRecovery(Key,new(1)));
        host.CancelOnReturn=null;await device.RecoverAsync();if(coordinated)Assert.False(bus.NeedsRecovery(Key,new(1)));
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
}
