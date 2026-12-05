using System.Collections.Concurrent;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
namespace InstrumentComponents.Runtime.Tests;
public sealed class BusCoordinationTests
{
    private static readonly TimeSpan Limit=TimeSpan.FromSeconds(5);
    private static BusKey Key(uint board=0)=>new("sim-controller",board);
    private sealed class Gate:IDisposable
    {
        private readonly ManualResetEventSlim _entered=new(),_released=new();
        internal void Block(){_entered.Set();if(!_released.Wait(Limit))throw new TimeoutException("Test host did not drain");}
        internal void Entered()=>Assert.True(_entered.Wait(Limit));
        internal void Release()=>_released.Set();
        public void Dispose(){Release();}
    }
    private sealed class AsyncGate:IDisposable {
        private readonly TaskCompletionSource _entered=new(TaskCreationOptions.RunContinuationsAsynchronously),_released=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task Block(CancellationToken ct){_entered.TrySetResult();await _released.Task.WaitAsync(ct);}
        internal Task Entered()=>_entered.Task.WaitAsync(Limit);
        internal void Release()=>_released.TrySetResult();
        public void Dispose()=>Release();
    }
    private sealed class Host:IScpiConnector,IAsyncScpiConnector
    {
        internal readonly ConcurrentQueue<string> Events=new();internal readonly Gate Blocked=new();internal readonly AsyncGate NativeBlocked=new();internal int Closes,FailNext,FailClose;
        public IMessageIo Open(DriverOpenContext context)=>new Io(this,context.Candidate.Endpoint.Address);
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();return ValueTask.FromResult<IAsyncMessageIo>(new AsyncIo(this,context.Candidate.Endpoint.Address));}
        private sealed class AsyncIo(Host host,string name):IAsyncMessageIo {
            public MessageCapabilities Capabilities=>new(AddressedClear:true);
            public ValueTask WriteAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();host.Events.Enqueue(name+":"+message);return ValueTask.CompletedTask;}
            public async ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();host.Events.Enqueue(name+":"+message);if(Interlocked.Exchange(ref host.FailNext,0)!=0)throw new DriverException(DriverErrorKind.Transport,"Injected transfer failure");if(name=="alpha")await host.NativeBlocked.Block(cancellationToken);return "1";}
            public ValueTask DeviceClearAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();host.Events.Enqueue(name+":SDC");return ValueTask.CompletedTask;}
            public void Dispose(){Interlocked.Increment(ref host.Closes);if(Interlocked.Exchange(ref host.FailClose,0)!=0)throw new DriverException(DriverErrorKind.Transport,"Injected native close failure");}
        }
        private sealed class Io(Host host,string name):IMessageIo
        {
            public MessageCapabilities Capabilities=>new(AddressedClear:true);
            public void Write(string message)=>host.Events.Enqueue(name+":"+message);
            public string Query(string message){Write(message);if(name=="alpha")host.Blocked.Block();return "1";}
            public void DeviceClear()=>Write("SDC");
            public void Dispose(){Interlocked.Increment(ref host.Closes);if(Interlocked.Exchange(ref host.FailClose,0)!=0)throw new DriverException(DriverErrorKind.Transport,"Injected native close failure");}
        }
    }
    private sealed class Plan:IMessageEngine
    {
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>[new("begin"),new("query",b=>b=="1"?null:throw new InvalidOperationException()),new("end")];
    }
    private static BusBinding Binding(string name,uint board,byte primary)=>new(new("scpi",name),Key(board),new(primary));
    private static CoordinatedConnector Source(BusCoordinator c,Host h)=>new(h,c,[Binding("alpha",0,1),Binding("beta",0,2),Binding("alias",0,1),Binding("gamma",1,1)]);
    private static CoordinatedAsyncConnector NativeSource(BusCoordinator c,Host h)=>new(h,c,[Binding("alpha",0,1),Binding("beta",0,2),Binding("alias",0,1),Binding("gamma",0,3)]);
    private static ValueTask<IAsyncMessageIo> Open(CoordinatedAsyncConnector source,string name)=>source.OpenAsync(new(new(new("scpi",name),new()),ConnectionOwnership.Owned));
    private static IMessageIo Open(CoordinatedConnector source,string name)=>source.Open(new(new(new("scpi",name),new()),ConnectionOwnership.Owned));
    private static void Run(IMessageIo io){using var d=new MessageDevice(new Plan(),io,ConnectionOwnership.Owned);d.Invoke(new SwitchOpenAllRequest());}
    private static BusCoordinator Coordinator(IInterfaceClear? clear=null){var c=new BusCoordinator();c.RegisterBus(Key(),clear);c.RegisterBus(Key(1));return c;}
    private static void Wait(Func<bool> test)=>Assert.True(SpinWait.SpinUntil(test,Limit));
    [Fact]
    public async Task WholeTransactionIsSerializedWhileIndependentBoardProgresses()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.Blocked;var source=Source(c,h);
        var a=Task.Run(()=>Run(Open(source,"alpha")));h.Blocked.Entered();var b=Task.Run(()=>Run(Open(source,"beta")));Wait(()=>c.Snapshot(Key()).Pending==1);
        Run(Open(source,"gamma"));Assert.DoesNotContain(h.Events,e=>e.StartsWith("beta:"));h.Blocked.Release();await Task.WhenAll(a,b);
        var events=h.Events.ToList();Assert.True(events.IndexOf("alpha:end")<events.IndexOf("beta:begin"));
    }
    [Fact]
    public async Task IndependentRegistriesAndMixedFrontendsShareOnePhysicalBoardGate()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.Blocked;
        var bindings=new[]{Binding("alpha",0,1),Binding("beta",0,2),Binding("delta",0,3),Binding("gamma",1,1)};
        var profile=new ScpiProfile("synthetic.shared-board",null,null,[new(CatalogOperation.SwitchOpenAll,[new("begin"),new("query?",ResponseRole.Completion),new("end")])]);
        DriverRegistry Registry(bool native=false)=>new([native?new AsyncScpiFactory(profile,"scpi",new CoordinatedAsyncConnector(h,c,bindings)):new ScpiFactory(profile,"scpi",new CoordinatedConnector(h,c,bindings))]);
        DeviceCandidate Candidate(string name)=>new(new("scpi",name),new());
        var select=new DriverSelection(AllowStandardScpi:true);
        using var alpha=Registry().Open(Candidate("alpha"),select);
        await using var beta=await Registry(true).OpenNativeAsync(Candidate("beta"),select);
        await using var delta=await Registry().OpenWorkerAsync(Candidate("delta"),select);
        using var gamma=Registry().Open(Candidate("gamma"),select);
        var first=Task.Run(()=>alpha.Invoke(new SwitchOpenAllRequest()));h.Blocked.Entered();
        var native=beta.InvokeAsync(new SwitchOpenAllRequest());Wait(()=>c.Snapshot(Key()).Pending==1);
        var worker=delta.InvokeAsync(new SwitchOpenAllRequest());Wait(()=>c.Snapshot(Key()).Pending==2);
        gamma.Invoke(new SwitchOpenAllRequest());Assert.DoesNotContain(h.Events,e=>e.StartsWith("beta:")||e.StartsWith("delta:"));
        h.Blocked.Release();await first;await native;await worker;
        var events=h.Events.ToList();Assert.True(events.IndexOf("alpha:end")<events.IndexOf("beta:begin"));Assert.True(events.IndexOf("beta:end")<events.IndexOf("delta:begin"));
    }
    [Fact]
    public async Task BusCancellationRejectsQueuedTrafficAndAliasesUntilConfirmedAddressedRecovery()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.Blocked;var source=Source(c,h);
        var a=Task.Run(()=>Run(Open(source,"alpha")));h.Blocked.Entered();var b=Task.Run(()=>Run(Open(source,"beta")));Wait(()=>c.Snapshot(Key()).Pending==1);c.CancelBus(Key());
        Assert.Equal(DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>b)).Kind);h.Blocked.Release();Assert.Equal(DriverErrorKind.Cancelled,(await Assert.ThrowsAsync<DriverException>(()=>a)).Kind);
        Assert.DoesNotContain(h.Events,e=>e=="alpha:end"||e.StartsWith("beta:"));
        using var alias=Open(source,"alias");Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>alias.BeginTransaction()).Kind);
        Run(Open(source,"beta"));using(var lease=alias.BeginTransaction(true)){using var scope=lease!.Enter();alias.DeviceClear();lease!.Complete();}
        Run(alias);Assert.False(c.NeedsRecovery(Key(),new(1)));
    }
    private sealed class Clear(Host host,bool fail=false):IInterfaceClear
    {
        internal readonly Gate Blocked=new();
        public void ClearInterface(TimeSpan remaining){Assert.True(remaining>TimeSpan.Zero);host.Events.Enqueue("IFC");Blocked.Block();if(fail)throw new DriverException(DriverErrorKind.Transport,"Injected IFC failure");}
    }
    [Fact]
    public async Task AbortFencesNewGenerationUntilDrainAndInterfaceClearFinish()
    {
        var h=new Host();using var cleanup=h.Blocked;var clear=new Clear(h);using var clearCleanup=clear.Blocked;var c=Coordinator(clear);var source=Source(c,h);
        var a=Task.Run(()=>Run(Open(source,"alpha")));h.Blocked.Entered();var abort=Task.Run(()=>c.AbortBus(Key(),Limit));Wait(()=>c.Snapshot(Key()).Fenced);
        var b=Task.Run(()=>Run(Open(source,"beta")));Wait(()=>c.Snapshot(Key()).Pending==1);h.Blocked.Release();Assert.Equal(DriverErrorKind.Cancelled,(await Assert.ThrowsAsync<DriverException>(()=>a)).Kind);
        clear.Blocked.Entered();Assert.DoesNotContain(h.Events,e=>e.StartsWith("beta:"));clear.Blocked.Release();await abort;await b;
        var events=h.Events.ToList();Assert.True(events.IndexOf("IFC")<events.IndexOf("beta:begin"));Assert.True(c.NeedsRecovery(Key(),new(1)));
    }
    [Fact]
    public void UnsupportedAbortHasNoSideEffectAndInterfaceFailureBlocksReentry()
    {
        var c=Coordinator();Assert.Equal(DriverErrorKind.UnsupportedOperation,Assert.Throws<DriverException>(()=>c.AbortBus(Key(),Limit)).Kind);Assert.Equal(0ul,c.Snapshot(Key()).Generation);
        var h=new Host();var clear=new Clear(h,true);clear.Blocked.Release();c=Coordinator(clear);Assert.Equal(DriverErrorKind.Transport,Assert.Throws<DriverException>(()=>c.AbortBus(Key(),Limit)).Kind);Assert.True(c.Snapshot(Key()).Failed);var source=Source(c,h);Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>Run(Open(source,"beta"))).Kind);
    }
    [Fact]
    public async Task AbortTimeoutRetainsNativeOwnershipUntilDrain()
    {
        var h=new Host();using var cleanup=h.Blocked;var clear=new Clear(h);var c=Coordinator(clear);var source=Source(c,h);var a=Task.Run(()=>Run(Open(source,"alpha")));h.Blocked.Entered();
        Assert.Equal(DriverErrorKind.Timeout,Assert.Throws<DriverException>(()=>c.AbortBus(Key(),TimeSpan.FromMilliseconds(2))).Kind);Assert.True(c.Snapshot(Key()).Active);Assert.True(c.Snapshot(Key()).Failed);Assert.DoesNotContain("IFC",h.Events);
        h.Blocked.Release();Assert.Equal(DriverErrorKind.Cancelled,(await Assert.ThrowsAsync<DriverException>(()=>a)).Kind);Assert.False(c.Snapshot(Key()).Active);
    }
    [Fact]
    public void RawIoRequiresLeaseAndNestedAcquisitionDoesNotDeadlock()
    {
        var h=new Host();var source=Source(Coordinator(),h);using var io=Open(source,"beta");Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(()=>io.Write("forbidden")).Kind);
        using var lease=io.BeginTransaction();Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(()=>io.BeginTransaction()).Kind);lease!.Complete();Assert.Empty(h.Events);
    }
    [Fact]
    public async Task ReleasingNativeLeaseDefersBoardHandoffUntilActualTransferExit()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.NativeBlocked;var source=NativeSource(c,h);
        using var alpha=await Open(source,"alpha");using var beta=await Open(source,"beta");var startBeta=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next=Task.Run(async()=>{await startBeta.Task;using var lease=await beta.BeginTransactionAsync();using var scope=lease!.Enter();await beta.WriteAsync("next");lease.Complete();});
        var first=await alpha.BeginTransactionAsync();using(var scope=first!.Enter()) {
            var pending=alpha.QueryAsync("blocked").AsTask();await h.NativeBlocked.Entered();first.Dispose();Assert.True(c.Snapshot(Key()).Active);startBeta.SetResult();Wait(()=>c.Snapshot(Key()).Pending==1);Assert.DoesNotContain("beta:next",h.Events);
            h.NativeBlocked.Release();Assert.Equal(DriverErrorKind.SessionClosing,(await Assert.ThrowsAsync<DriverException>(()=>pending)).Kind);
        }
        await next;Assert.True(c.NeedsRecovery(Key(),new(1)));
    }
    [Fact]
    public async Task CompleteIsTerminalAndStaleRecoveryCannotEraseLaterQuarantine()
    {
        var c=Coordinator();var h=new Host();var source=NativeSource(c,h);using var beta=await Open(source,"beta");
        var old=await beta.BeginTransactionAsync(true);using(var scope=old!.Enter()){Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>beta.WriteAsync("forbidden").AsTask())).Kind);await beta.DeviceClearAsync();old.Complete();Assert.Equal(DriverErrorKind.DriverContractViolation,(await Assert.ThrowsAsync<DriverException>(()=>beta.WriteAsync("after-complete").AsTask())).Kind);}old.Dispose();
        h.FailNext=1;using(var second=await beta.BeginTransactionAsync()){using var scope=second!.Enter();Assert.Equal(DriverErrorKind.Transport,(await Assert.ThrowsAsync<DriverException>(()=>beta.QueryAsync("fails").AsTask())).Kind);}
        Assert.True(c.NeedsRecovery(Key(),new(2)));Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(()=>old.Complete()).Kind);Assert.True(c.NeedsRecovery(Key(),new(2)));Assert.DoesNotContain(h.Events,e=>e.EndsWith("forbidden")||e.EndsWith("after-complete"));
    }
    [Fact]
    public async Task ConcurrentTransfersUnderOneLeaseFailBeforeSecondPayload()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.NativeBlocked;var source=NativeSource(c,h);using var alpha=await Open(source,"alpha");using var lease=await alpha.BeginTransactionAsync();using var scope=lease!.Enter();
        var pending=alpha.QueryAsync("blocked").AsTask();await h.NativeBlocked.Entered();Assert.Equal(DriverErrorKind.DriverContractViolation,(await Assert.ThrowsAsync<DriverException>(()=>alpha.WriteAsync("overlap").AsTask())).Kind);h.NativeBlocked.Release();Assert.Equal("1",await pending);lease.Complete();Assert.DoesNotContain("alpha:overlap",h.Events);
    }
    [Fact]
    public async Task DirectProceduralDisposeRemainsRetriableWhenNativeOperationIsActive()
    {
        var c=Coordinator();var h=new Host();using var cleanup=h.NativeBlocked;var source=NativeSource(c,h);var io=await Open(source,"alpha");var device=new AsyncMessageDevice(new Plan(),io,ConnectionOwnership.Owned);
        var pending=device.InvokeAsync(new SwitchOpenAllRequest()).AsTask();await h.NativeBlocked.Entered();Assert.Equal(DriverErrorKind.SessionClosing,Assert.Throws<DriverException>(()=>device.Dispose()).Kind);Assert.Equal(0,h.Closes);
        h.NativeBlocked.Release();await pending;device.Dispose();device.Dispose();Assert.Equal(1,h.Closes);
    }
    [Fact]
    public void PhysicalAliasesCannotCreateConflictingStatefulSessions()
    {
        var c=Coordinator();var h=new Host();var source=Source(c,h);using var alpha=Open(source,"alpha");Assert.Equal(DriverErrorKind.InvalidArgument,Assert.Throws<DriverException>(()=>Open(source,"alias")).Kind);
    }
    [Fact]
    public async Task BusCancellationWakesLocalSettlingWithoutAHostJob()
    {
        foreach(var started in new[]{false,true}){
            var c=Coordinator();var h=new Host();var source=NativeSource(c,h);using var io=await Open(source,"beta");var lease=await io.BeginTransactionAsync();using var context=lease!.Enter();if(started)await io.WriteAsync("started");
            var settle=lease.SettleAsync(TimeSpan.FromSeconds(60)).AsTask();c.CancelBus(Key());Assert.Equal(started?DriverErrorKind.Cancelled:DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>settle.WaitAsync(Limit))).Kind);
            lease.Dispose();Assert.Equal(started,c.NeedsRecovery(Key(),new(2)));Assert.False(c.Snapshot(Key()).Active);
        }
    }


    [Fact]public void BorrowedCloseReleasesOnlyWrapperReservation(){var c=Coordinator();var h=new Host();var source=Source(c,h);var borrowed=source.Open(new(new(new("scpi","alpha"),new()),ConnectionOwnership.Borrowed));new MessageDevice(new Plan(),borrowed,ConnectionOwnership.Borrowed).Dispose();Assert.Equal(0,h.Closes);Open(source,"alias").Dispose();Assert.Equal(1,h.Closes);}
    [Fact]public async Task NativeBorrowedCloseAllowsAliasReopen(){var c=Coordinator();var h=new Host();var source=NativeSource(c,h);var borrowed=await source.OpenAsync(new(new(new("scpi","alpha"),new()),ConnectionOwnership.Borrowed));new AsyncMessageDevice(new Plan(),borrowed,ConnectionOwnership.Borrowed).Dispose();Assert.Equal(0,h.Closes);(await Open(source,"alias")).Dispose();Assert.Equal(1,h.Closes);}
    [Fact]public void SelfAbortRejectsBeforeChangingGeneration(){var h=new Host();var clear=new Clear(h);var c=Coordinator(clear);using var io=Open(Source(c,h),"beta");using var lease=io.BeginTransaction();using var context=lease!.Enter();var before=c.Snapshot(Key());Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(()=>c.AbortBus(Key(),Limit)).Kind);Assert.Equal(before,c.Snapshot(Key()));Assert.DoesNotContain("IFC",h.Events);lease.Complete();}
    private sealed class GuardPlan:IMessageEngine {
        internal bool Reject=true,Mutate;
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request){List<MessageStep> steps=[];if(Mutate)steps.Add(new("set"));steps.Add(new("guard",b=>Reject?throw new DriverException(DriverErrorKind.InvalidArgument,"Known completed guard refusal"):null));return steps;}
    }
    [Fact]public void CompletedReadOnlyGuardRefusalKeepsResourceHealthy(){var c=Coordinator();var h=new Host();var plan=new GuardPlan();using var d=new MessageDevice(plan,Open(Source(c,h),"beta"),ConnectionOwnership.Owned);Assert.Equal(DriverErrorKind.InvalidArgument,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);Assert.False(c.NeedsRecovery(Key(),new(2)));plan.Reject=false;d.Invoke(new SwitchOpenAllRequest());}
    [Fact]public void GuardFailureAfterMutationRequiresRecovery(){var c=Coordinator();var h=new Host();using var d=new MessageDevice(new GuardPlan{Mutate=true},Open(Source(c,h),"beta"),ConnectionOwnership.Owned);Assert.Equal(DriverErrorKind.Device,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);Assert.True(c.NeedsRecovery(Key(),new(2)));Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);}
    [Theory][InlineData(false)][InlineData(true)]public async Task QuiescentCloseFailureReleasesAliasReservationButPoisonsDevice(bool native){var c=Coordinator();var h=new Host{FailClose=1};if(native){var source=NativeSource(c,h);var first=await Open(source,"alias");Assert.Equal(DriverErrorKind.Transport,Assert.Throws<DriverException>(()=>first.Dispose()).Kind);first.Dispose();var second=await Open(source,"alias");Assert.True(c.NeedsRecovery(Key(),new(1)));using var lease=await second.BeginTransactionAsync(true);using(var scope=lease!.Enter()){await second.DeviceClearAsync();lease.Complete();}lease.Dispose();second.Dispose();}else{var source=Source(c,h);var first=Open(source,"alias");Assert.Equal(DriverErrorKind.Transport,Assert.Throws<DriverException>(()=>first.Dispose()).Kind);first.Dispose();var second=Open(source,"alias");Assert.True(c.NeedsRecovery(Key(),new(1)));using var lease=second.BeginTransaction(true);using(var scope=lease!.Enter()){second.DeviceClear();lease.Complete();}lease.Dispose();second.Dispose();}Assert.Equal(2,h.Closes);}

    [Theory][InlineData(false)][InlineData(true)]
    public async Task CancellationAfterResponseBeforeCommitQuarantinesWithoutSuccess(bool native)
    {
        var c=Coordinator();var h=new Host();
        if(native){
            var source=NativeSource(c,h);using var io=await Open(source,"beta");var lease=(await io.BeginTransactionAsync())!;
            using(lease.Enter()){Assert.Equal("1",await io.QueryAsync("query"));}
            c.CancelBus(Key());Assert.Equal(DriverErrorKind.Cancelled,Assert.Throws<DriverException>(lease.Complete).Kind);lease.Dispose();
            Assert.True(c.NeedsRecovery(Key(),new(2)));
            using var other=await Open(source,"gamma");using(var next=await other.BeginTransactionAsync()){using var scope=next!.Enter();await other.WriteAsync("unaffected");next.Complete();}
            await Assert.ThrowsAsync<DriverException>(async()=>await io.BeginTransactionAsync());
            using(var recovery=await io.BeginTransactionAsync(true)){using var scope=recovery!.Enter();await io.DeviceClearAsync();recovery.Complete();}
        }else{
            var source=Source(c,h);using var io=Open(source,"beta");var lease=io.BeginTransaction()!;
            using(lease.Enter()){Assert.Equal("1",io.Query("query"));}
            c.CancelBus(Key());Assert.Equal(DriverErrorKind.Cancelled,Assert.Throws<DriverException>(lease.Complete).Kind);lease.Dispose();
            Assert.True(c.NeedsRecovery(Key(),new(2)));h.Blocked.Release();Run(Open(source,"alpha"));
            Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>io.BeginTransaction()).Kind);
            using(var recovery=io.BeginTransaction(true)){using var scope=recovery!.Enter();io.DeviceClear();recovery.Complete();}
        }
        Assert.False(c.NeedsRecovery(Key(),new(2)));
    }
    private sealed class RetryClear:IInterfaceClear { private int calls;public void ClearInterface(TimeSpan remaining){Assert.True(remaining>TimeSpan.Zero);if(Interlocked.Increment(ref calls)==1)throw new DriverException(DriverErrorKind.Transport,"First IFC fails");} }
    [Fact] public void SuccessfulIfcRetryRestoresBoardWithoutClearingDeviceQuarantine(){
        var c=Coordinator(new RetryClear());var h=new Host();var source=Source(c,h);using var io=Open(source,"beta");
        using(var lease=io.BeginTransaction()){using var scope=lease!.Enter();io.Write("started");}
        Assert.Equal(DriverErrorKind.Transport,Assert.Throws<DriverException>(()=>c.AbortBus(Key(),Limit)).Kind);Assert.True(c.Snapshot(Key()).Failed);
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>io.BeginTransaction(true)).Kind);
        c.AbortBus(Key(),Limit);Assert.False(c.Snapshot(Key()).Failed);Assert.True(c.NeedsRecovery(Key(),new(2)));
        using(var recovery=io.BeginTransaction(true)){using var scope=recovery!.Enter();io.DeviceClear();recovery.Complete();}
        Assert.False(c.NeedsRecovery(Key(),new(2)));
    }
}
