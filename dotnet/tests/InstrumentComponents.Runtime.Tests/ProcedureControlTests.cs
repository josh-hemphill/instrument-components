using System.Collections.Concurrent;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Scpi;
using InstrumentComponents.Scpi.Procedural;
namespace InstrumentComponents.Runtime.Tests;
public sealed class ProcedureControlTests {
    private static readonly TimeSpan Bound=TimeSpan.FromSeconds(5);
    private sealed class Host:IMessageIo,IAsyncMessageIo,IScpiConnector,IAsyncScpiConnector {
        internal readonly ManualResetEventSlim Entered=new(),Release=new();
        internal readonly TaskCompletionSource NativeEntered=new(TaskCreationOptions.RunContinuationsAsynchronously),NativeRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<string> Events=[];
        internal int CompletionDelay,StatusDelay,Settles,Admissions,Completions;internal bool Failed,Malformed,HoldCompletion;
        internal readonly ManualResetEventSlim CompletionEntered=new(),CompletionRelease=new();
        private sealed class Lease(Host host):ITransactionLease {
            public void Complete(){host.Completions++;if(host.HoldCompletion){host.CompletionEntered.Set();if(!host.CompletionRelease.Wait(Bound))throw new TimeoutException("Bounded lease completion");}if(host.CompletionDelay>0)Thread.Sleep(host.CompletionDelay);}
            public void Fail()=>host.Failed=true;
            public void Settle(TimeSpan duration){host.Settles++;Thread.Sleep(duration);}
            public ValueTask SettleAsync(TimeSpan duration,CancellationToken ct=default){host.Settles++;return new(Task.Delay(duration,ct));}
            public void Dispose(){}
        }
        public ITransactionLease BeginTransaction(bool recovery=false){Admissions++;return new Lease(this);}
        public ValueTask<ITransactionLease?> BeginTransactionAsync(bool recovery=false,CancellationToken ct=default){Admissions++;return ValueTask.FromResult<ITransactionLease?>(new Lease(this));}
        public byte ReadStatusByte(TimeSpan remaining){Thread.Sleep(StatusDelay);return 0;}
        public async ValueTask<byte> ReadStatusByteAsync(TimeSpan remaining,CancellationToken ct=default){await Task.Delay(StatusDelay,ct);return 0;}
        public IMessageIo Open(DriverOpenContext context)=>this;
        public ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken ct=default)=>ValueTask.FromResult<IAsyncMessageIo>(this);
        public MessageCapabilities Capabilities=>new(256,EndOfMessage:true,RawMessages:true,BoundedQueries:true,ExclusiveSession:true,StatusByte:true,AddressedClear:true);
        public void Write(string message)=>Events.Enqueue(message);
        public string Query(string message){Events.Enqueue(message);Entered.Set();if(!Release.Wait(Bound))throw new TimeoutException("Test bounded transfer");return "1";}
        public ValueTask WriteAsync(string message,CancellationToken cancellationToken=default){Events.Enqueue(message);return ValueTask.CompletedTask;}
        public async ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){Events.Enqueue(message);NativeEntered.TrySetResult();await NativeRelease.Task.WaitAsync(Bound);return "1";}
        public byte[] QueryBytes(string message,int maxBytes){Events.Enqueue(message);Entered.Set();if(!Release.Wait(Bound))throw new TimeoutException("Bounded raw test transfer");return Malformed?[255]:[1];}
        public async ValueTask<byte[]> QueryBytesAsync(string message,int maxBytes,CancellationToken cancellationToken=default){Events.Enqueue(message);NativeEntered.TrySetResult();await NativeRelease.Task.WaitAsync(Bound);return Malformed?[255]:[1];}
        public void Dispose(){Release.Set();NativeRelease.TrySetResult();}
    }
    private sealed class Engine(string plan,TimeSpan? budget):IMessageEngine {
        internal bool Invalidated,LocalRefused;
        internal readonly ManualResetEventSlim CallbackEntered=new(),CallbackRelease=new();
        private void Callback(){CallbackEntered.Set();if(!CallbackRelease.Wait(Bound))throw new TimeoutException("Bounded test decoder/predicate");}
        public void Begin(CatalogRequest request){if(plan=="begin")Callback();}
        public void FirstMutation(CatalogRequest request){if(plan=="mutation")Callback();}
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll};
        public TimeSpan? OperationBudget(CatalogRequest request)=>plan=="invalid-budget"?throw new DriverException(DriverErrorKind.InvalidArgument,"Invalid policy before admission"):budget;
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>plan switch {
            "slow-guard"=>[new("guard?",_=>{Callback();throw new DriverException(DriverErrorKind.InvalidArgument,"Known live refusal after decoder");}),new("forbidden")],
            "begin"=>[],
            "local-refusal"=>[new("forbidden",When:()=>{if(!LocalRefused){LocalRefused=true;throw new DriverException(DriverErrorKind.InvalidArgument,"Local refusal");}return false;})],
            "local-predicate"=>[new("forbidden",When:()=>{Callback();return false;})],
            "predicate"=>[new("forbidden",When:()=>{Callback();return true;})],
            "mutation"=>[new("forbidden")],
            "late-eoi"=>[new("data?",_=>null,MaxBytes:8,EndOfMessage:true),new("forbidden")],
            "guard"=>[new("guard?",_=>throw new DriverException(DriverErrorKind.InvalidArgument,"Known live refusal")),new("forbidden")],
            "raw"=>[new("data?",MaxBytes:8,DecodeBytes:_=>null,EndOfMessage:true),new("forbidden")],
            "commit" or "lease"=>[new("act")],
            "status"=>[new("",Action:MessageAction.PollStatus,Duration:TimeSpan.FromSeconds(5),ReadyMask:8,ErrorMask:1)],
            _=>[new("",Action:MessageAction.Settle,Duration:TimeSpan.FromSeconds(60)),new("forbidden")]
        };
        public void Commit(CatalogRequest request){if(plan=="commit")Thread.Sleep(30);}
        public void Invalidate()=>Invalidated=true;
    }
    [Fact]public async Task SyncCancelledGuardDrainsAndCannotReturnHealthyRefusal(){
        using var host=new Host();using var cts=new CancellationTokenSource();
        using var device=new MessageDevice(new Engine("guard",null),host,ConnectionOwnership.Borrowed);
        var task=Task.Run(()=>{using var scope=InvocationCancellation.Enter(cts.Token);return Assert.Throws<DriverException>(()=>device.Invoke(new SwitchOpenAllRequest()));});
        Assert.True(host.Entered.Wait(Bound));cts.Cancel();Assert.False(task.IsCompleted);host.Release.Set();Assert.Equal(DriverErrorKind.Cancelled,(await task.WaitAsync(Bound)).Kind);
        Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>device.Invoke(new SwitchOpenAllRequest())).Kind);Assert.Equal(new[]{"guard?"},host.Events);InvocationCancellation.Check(false);
    }
    [Theory][InlineData("commit",false)][InlineData("commit",true)][InlineData("settle",false)][InlineData("settle",true)]
    public async Task DeadlineIncludesCommitAndSettling(string plan,bool native){
        using var host=new Host();var engine=new Engine(plan,TimeSpan.FromMilliseconds(5));
        DriverException error;
        if(native){using var device=new AsyncMessageDevice(engine,host,ConnectionOwnership.Borrowed);error=await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask());}
        else{using var device=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);error=Assert.Throws<DriverException>(()=>device.Invoke(new SwitchOpenAllRequest()));}
        Assert.Equal(DriverErrorKind.Timeout,error.Kind);Assert.DoesNotContain("forbidden",host.Events);if(plan=="commit")Assert.True(engine.Invalidated);
    }
    [Theory][InlineData(false,false)][InlineData(true,false)][InlineData(false,true)][InlineData(true,true)]
    public async Task DeadlineIsCheckedAfterLeaseCompletionAndBeforeStatusSettle(bool native,bool status){
        using var host=new Host{CompletionDelay=status?0:50,StatusDelay=status?50:0};var engine=new Engine(status?"status":"lease",TimeSpan.FromMilliseconds(10));
        DriverException error;
        if(native){using var device=new AsyncMessageDevice(engine,host,ConnectionOwnership.Borrowed);error=await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask());}
        else{using var device=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);error=Assert.Throws<DriverException>(()=>device.Invoke(new SwitchOpenAllRequest()));}
        Assert.Equal(DriverErrorKind.Timeout,error.Kind);Assert.Equal(0,host.Settles);if(!status){Assert.True(host.Failed);Assert.True(engine.Invalidated);}
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task InvalidOperationBudgetRefusesBeforeTransactionAdmission(bool native){
        using var host=new Host();var engine=new Engine("invalid-budget",null);DriverException error;
        if(native){using var device=new AsyncMessageDevice(engine,host,ConnectionOwnership.Borrowed);error=await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask());}
        else{using var device=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);error=Assert.Throws<DriverException>(()=>device.Invoke(new SwitchOpenAllRequest()));}
        Assert.Equal(DriverErrorKind.InvalidArgument,error.Kind);Assert.Equal(0,host.Admissions);Assert.Empty(host.Events);Assert.False(engine.Invalidated);
    }
    [Fact]public async Task NativeRawRetainsActualTransferUntilDrainThenRejectsLateReply(){
        using var host=new Host();using var caller=new CancellationTokenSource();using var device=new AsyncMessageDevice(new Engine("raw",TimeSpan.FromMilliseconds(10)),host,ConnectionOwnership.Borrowed);
        var task=device.InvokeAsync(new SwitchOpenAllRequest(),caller.Token).AsTask();await host.NativeEntered.Task.WaitAsync(Bound);await Task.Delay(30);Assert.False(caller.IsCancellationRequested);Assert.False(task.IsCompleted);host.NativeRelease.TrySetResult();
        Assert.Equal(DriverErrorKind.Timeout,(await Assert.ThrowsAsync<DriverException>(()=>task)).Kind);Assert.Equal(new[]{"data?"},host.Events);Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>device.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);
    }

    private sealed class Factory(IScpiConnector sync,IAsyncScpiConnector native):IDriverFactory {
        public DriverDescriptor Descriptor=>new("test.control",DriverContract.Major,[new ExactIdentityRule("scpi","Example","Control")],new HashSet<Operation>{Operation.CatalogSwitchOpenAll});
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.Sync,ExecutionMode.WorkerAsync,ExecutionMode.NativeAsync};
        public IDeviceBackend Open(DriverOpenContext context)=>new MessageDevice(new Engine("guard",null),sync.Open(context),context.Ownership);
        public async ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken ct=default)=>new AsyncMessageDevice(new Engine("guard",null),await native.OpenAsync(context,ct),context.Ownership);
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task CancelledSdkBoardAdmissionDoesNotPoisonNativeOrWorkerHandle(bool worker){
        using var host=new Host();var board=new BusCoordinator();var key=new BusKey("procedure-control",0);board.RegisterBus(key);
        var alpha=new Endpoint("scpi","alpha");var beta=new Endpoint("scpi","beta");BusBinding[] routes=[new(alpha,key,new(1)),new(beta,key,new(2))];
        var registry=new DriverRegistry([new Factory(new CoordinatedConnector(host,board,routes),new CoordinatedAsyncConnector(host,board,routes))]);var selection=new DriverSelection(DriverId:"test.control");
        var first=registry.Open(new(alpha,new()),selection);var queuedWorker=worker?await registry.OpenWorkerAsync(new(beta,new()),selection):null;var queuedNative=worker?null:await registry.OpenNativeAsync(new(beta,new()),selection);
        var blocker=Task.Run(()=>Assert.Throws<DriverException>(()=>first.Invoke(new SwitchOpenAllRequest())));Assert.True(host.Entered.Wait(Bound));
        using var ct=new CancellationTokenSource();var pending=worker?queuedWorker!.InvokeAsync(new SwitchOpenAllRequest(),ct.Token):queuedNative!.InvokeAsync(new SwitchOpenAllRequest(),ct.Token);
        try{
            Assert.True(SpinWait.SpinUntil(()=>board.Snapshot(key).Pending==1,Bound));ct.Cancel();
            if(worker)await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>pending);else Assert.Equal(DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>pending)).Kind);
            Assert.True(SpinWait.SpinUntil(()=>board.Snapshot(key).Pending==0&&!(queuedWorker?.Draining??false),Bound));Assert.False(worker?queuedWorker!.RecoveryRequired:queuedNative!.RecoveryRequired);Assert.Single(host.Events);Assert.True(board.Snapshot(key).Active);
            host.Release.Set();Assert.Equal(DriverErrorKind.InvalidArgument,(await blocker.WaitAsync(Bound)).Kind);host.NativeRelease.TrySetResult();
            var result=worker?queuedWorker!.InvokeAsync(new SwitchOpenAllRequest()):queuedNative!.InvokeAsync(new SwitchOpenAllRequest());Assert.Equal(DriverErrorKind.InvalidArgument,(await Assert.ThrowsAsync<DriverException>(()=>result)).Kind);Assert.False(worker?queuedWorker!.RecoveryRequired:queuedNative!.RecoveryRequired);
        }finally{host.Release.Set();host.NativeRelease.TrySetResult();await blocker;first.Close();if(queuedWorker is not null)await queuedWorker.CloseAsync();if(queuedNative is not null)await queuedNative.CloseAsync();}
    }

    [Fact]public void NominalTimeTraceOwnsArraysAndRejectsIrregularGeometryAndFrequencySubstitution(){
        double[] times=[0,1,2],amplitudes=[-40,-41,-42];var value=new SpectrumTimeTrace(times,amplitudes,10000,SpectrumTimeBasis.NominalSweepPositions,10,20,true,-10,5,SpectrumAmplitudeUnit.Dbv,BinDurationS:1,ReportedSweepTimeSeconds:2);
        var reply=new CatalogReply.TimeTrace(value).OwnedCopy();reply.Validate(new SpectrumAnalyzerCaptureTimeTraceRequest(null));times[1]=42;amplitudes[0]=100;
        Assert.Equal(1,reply.IntoSpectrumTimeTrace().NominalTimeS[1]);Assert.Equal(-40,reply.IntoSpectrumTimeTrace().Amplitudes[0]);
        Assert.Throws<DriverException>(()=>reply.Validate(new SpectrumAnalyzerFetchSpectrumRequest()));
        Assert.False(value.IsValid());Assert.False((reply.IntoSpectrumTimeTrace() with{BinDurationS=7}).IsValid());Assert.False((reply.IntoSpectrumTimeTrace() with{NominalTimeS=new[]{0.0,.25,2}}).IsValid());Assert.False((reply.IntoSpectrumTimeTrace() with{DbmCalibrationImpedanceOhms=50}).IsValid());
    }
    [Theory][InlineData(false,"slow-guard")][InlineData(true,"slow-guard")][InlineData(false,"predicate")][InlineData(true,"predicate")][InlineData(false,"mutation")][InlineData(true,"mutation")][InlineData(false,"late-eoi")][InlineData(true,"late-eoi")]
    public async Task CallbackAndMalformedEoiCannotBypassDeadline(bool native,string plan){
        using var host=new Host{Malformed=true};var engine=new Engine(plan,TimeSpan.FromMilliseconds(20));if(plan!="late-eoi"){host.Release.Set();host.NativeRelease.TrySetResult();}
        var task=Task.Run(async()=>{DriverException e;if(native){using var d=new AsyncMessageDevice(engine,host,ConnectionOwnership.Borrowed);e=await Assert.ThrowsAsync<DriverException>(()=>d.InvokeAsync(new SwitchOpenAllRequest()).AsTask());if(plan!="predicate")Assert.Equal(DriverErrorKind.SessionNeedsRecovery,(await Assert.ThrowsAsync<DriverException>(()=>d.InvokeAsync(new SwitchOpenAllRequest()).AsTask())).Kind);}else{using var d=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);e=Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest()));if(plan!="predicate")Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);}return e;});
        try{if(plan=="late-eoi"){if(native)await host.NativeEntered.Task.WaitAsync(Bound);else Assert.True(host.Entered.Wait(Bound));}else Assert.True(engine.CallbackEntered.Wait(Bound));await Task.Delay(50);Assert.False(task.IsCompleted);host.Release.Set();host.NativeRelease.TrySetResult();engine.CallbackRelease.Set();Assert.Equal(DriverErrorKind.Timeout,(await task.WaitAsync(Bound)).Kind);Assert.DoesNotContain("forbidden",host.Events);}
        finally{host.Release.Set();host.NativeRelease.TrySetResult();engine.CallbackRelease.Set();await task.WaitAsync(Bound);}
    }
    [Fact]public async Task CancellationInsideDecoderCannotBecomeHealthyRefusal(){
        using var host=new Host();host.Release.Set();var engine=new Engine("slow-guard",null);using var ct=new CancellationTokenSource();using var d=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);
        var task=Task.Run(()=>{using var scope=InvocationCancellation.Enter(ct.Token);return Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest()));});
        try{Assert.True(engine.CallbackEntered.Wait(Bound));ct.Cancel();Assert.False(task.IsCompleted);engine.CallbackRelease.Set();Assert.Equal(DriverErrorKind.Cancelled,(await task.WaitAsync(Bound)).Kind);Assert.Equal(DriverErrorKind.SessionNeedsRecovery,Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest())).Kind);Assert.DoesNotContain("forbidden",host.Events);}finally{engine.CallbackRelease.Set();await task.WaitAsync(Bound);}
    }
    [Theory][InlineData(false)][InlineData(true)]
    public async Task BenignGuardLeaseCompletionStillHonorsDeadline(bool native){
        using var host=new Host{CompletionDelay=50};host.Release.Set();host.NativeRelease.TrySetResult();var engine=new Engine("guard",TimeSpan.FromMilliseconds(20));DriverException error;
        if(native){using var d=new AsyncMessageDevice(engine,host,ConnectionOwnership.Borrowed);error=await Assert.ThrowsAsync<DriverException>(()=>d.InvokeAsync(new SwitchOpenAllRequest()).AsTask());}
        else{using var d=new MessageDevice(engine,host,ConnectionOwnership.Borrowed);error=Assert.Throws<DriverException>(()=>d.Invoke(new SwitchOpenAllRequest()));}
        Assert.Equal(DriverErrorKind.Timeout,error.Kind);Assert.True(host.Failed);Assert.True(engine.Invalidated);Assert.DoesNotContain("forbidden",host.Events);
    }

    private sealed class LocalFactory(IAsyncScpiConnector native,IMessageEngine engine):IDriverFactory {
        public DriverDescriptor Descriptor=>new("test.local",DriverContract.Major,[new ExactIdentityRule("scpi","Example","Local")],engine.Operations);
        public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.NativeAsync};
        public IDeviceBackend Open(DriverOpenContext context)=>throw new NotSupportedException();
        public async ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken ct=default)=>new AsyncMessageDevice(engine,await native.OpenAsync(context,ct),context.Ownership);
    }
    [Theory][InlineData("begin")][InlineData("local-predicate")]
    public async Task CancelAfterBoardAdmissionBeforeLocalCommitPreservesHandle(string plan){
        using var host=new Host();var engine=new Engine(plan,null);var board=new BusCoordinator();var key=new BusKey("local-control",0);board.RegisterBus(key);
        var endpoint=new Endpoint("scpi","local");var connector=new CoordinatedAsyncConnector(host,board,[new(endpoint,key,new(1))]);
        var registry=new DriverRegistry([new LocalFactory(connector,engine)]);var handle=await registry.OpenNativeAsync(new(endpoint,new()),new(DriverId:"test.local"));
        using var ct=new CancellationTokenSource();var task=Task.Run(()=>handle.InvokeAsync(new SwitchOpenAllRequest(),ct.Token));
        try{
            Assert.True(engine.CallbackEntered.Wait(Bound));Assert.True(board.Snapshot(key).Active);Assert.Empty(host.Events);
            ct.Cancel();Assert.False(task.IsCompleted);engine.CallbackRelease.Set();
            Assert.Equal(DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>task.WaitAsync(Bound))).Kind);
            Assert.False(handle.RecoveryRequired);Assert.False(board.Snapshot(key).Active);Assert.Empty(host.Events);Assert.False(engine.Invalidated);
            Assert.IsType<CatalogReply.Empty>(await handle.InvokeAsync(new SwitchOpenAllRequest()));Assert.False(handle.RecoveryRequired);Assert.Empty(host.Events);
        }finally{engine.CallbackRelease.Set();try{await task.WaitAsync(Bound);}catch(DriverException){}await handle.CloseAsync();}
    }

    private sealed class RecoveryAdmissionEngine:IMessageEngine {
        internal readonly ManualResetEventSlim Entered=new(),Release=new();
        public IReadOnlySet<Operation> Operations=>new HashSet<Operation>{Operation.CatalogSwitchOpenAll,Operation.CatalogDeviceClear};
        public void Begin(CatalogRequest request){if(request is DeviceClearRequest){Entered.Set();if(!Release.Wait(Bound))throw new TimeoutException("Bounded recovery admission");}}
        public IReadOnlyList<MessageStep> Prepare(CatalogRequest request)=>request is DeviceClearRequest?[new("",Action:MessageAction.DeviceClear)]:[];
    }
    [Fact]public async Task CancelUntouchedRecoveryAdmissionDoesNotInventClearProofOrPoisonHealthyHandle(){
        using var host=new Host();var engine=new RecoveryAdmissionEngine();var board=new BusCoordinator();var key=new BusKey("recovery-control",0);board.RegisterBus(key);
        var endpoint=new Endpoint("scpi","healthy");var connector=new CoordinatedAsyncConnector(host,board,[new(endpoint,key,new(1))]);
        var registry=new DriverRegistry([new LocalFactory(connector,engine)]);var handle=await registry.OpenNativeAsync(new(endpoint,new()),new(DriverId:"test.local"));using var ct=new CancellationTokenSource();
        var task=Task.Run(()=>handle.InvokeAsync(new DeviceClearRequest(),ct.Token));
        try{
            Assert.True(engine.Entered.Wait(Bound));Assert.True(board.Snapshot(key).Active);Assert.Empty(host.Events);
            ct.Cancel();Assert.False(task.IsCompleted);engine.Release.Set();
            Assert.Equal(DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>task.WaitAsync(Bound))).Kind);
            Assert.False(handle.RecoveryRequired);Assert.False(board.Snapshot(key).Active);Assert.Empty(host.Events);
            Assert.IsType<CatalogReply.Empty>(await handle.InvokeAsync(new SwitchOpenAllRequest()));Assert.False(handle.RecoveryRequired);Assert.Empty(host.Events);
        }finally{engine.Release.Set();try{await task.WaitAsync(Bound);}catch(DriverException){}await handle.CloseAsync();}
    }

    [Fact]public async Task CancelDuringLocalRefusalLeaseCompletionPreservesUntouchedEngineAndHandle(){
        using var host=new Host{HoldCompletion=true};var engine=new Engine("local-refusal",null);var registry=new DriverRegistry([new LocalFactory(host,engine)]);
        var handle=await registry.OpenNativeAsync(new(new Endpoint("scpi","local"),new()),new(DriverId:"test.local"));using var ct=new CancellationTokenSource();
        var task=Task.Run(()=>handle.InvokeAsync(new SwitchOpenAllRequest(),ct.Token));
        try{
            Assert.True(host.CompletionEntered.Wait(Bound));ct.Cancel();Assert.False(task.IsCompleted);host.CompletionRelease.Set();
            Assert.Equal(DriverErrorKind.CancelledBeforeDispatch,(await Assert.ThrowsAsync<DriverException>(()=>task.WaitAsync(Bound))).Kind);
            Assert.False(handle.RecoveryRequired);Assert.False(engine.Invalidated);Assert.False(host.Failed);Assert.Empty(host.Events);Assert.Equal(1,host.Completions);
            Assert.IsType<CatalogReply.Empty>(await handle.InvokeAsync(new SwitchOpenAllRequest()));Assert.False(handle.RecoveryRequired);Assert.Equal(2,host.Completions);Assert.Empty(host.Events);
        }finally{host.CompletionRelease.Set();try{await task.WaitAsync(Bound);}catch(DriverException){}await handle.CloseAsync();}
    }

}
