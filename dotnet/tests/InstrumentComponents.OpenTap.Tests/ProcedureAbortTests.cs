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
        var plan=new TestPlan();plan.ChildTestSteps.Add(new SpectrumAnalyzerWaitOpcWithTimeoutStep{Instrument=resource,Seconds=30});var tables=new ExtendedOperationOracleTests.Tables();var done=new TaskCompletionSource<TestPlanRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=TapThread.Start(()=>{try{done.TrySetResult(plan.Execute([tables]));}catch(Exception error){done.TrySetException(error);}},"SDK procedure abort");
        try{await host.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));if(settle){await Task.Delay(100);Assert.False(done.Task.IsCompleted);}thread.Abort();var run=await done.Task.WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal(Verdict.Aborted,run.Verdict);Assert.DoesNotContain("forbidden",host.Events);Assert.Empty(tables.Values);if(native&&!settle)Assert.True(host.NativeToken.IsCancellationRequested);}
        finally{resource.Close();if(sync is not null)sync.Close();if(async is not null)await async.CloseAsync();}
    }
    [Theory]
    [InlineData(false,false,DriverErrorKind.Cancelled)]
    [InlineData(false,false,DriverErrorKind.CancelledBeforeDispatch)]
    [InlineData(false,false,DriverErrorKind.Device)]
    [InlineData(false,false,DriverErrorKind.Transport)]
    [InlineData(false,false,DriverErrorKind.Timeout)]
    [InlineData(false,true,DriverErrorKind.Cancelled)]
    [InlineData(false,true,DriverErrorKind.CancelledBeforeDispatch)]
    [InlineData(false,true,DriverErrorKind.Device)]
    [InlineData(false,true,DriverErrorKind.Transport)]
    [InlineData(false,true,DriverErrorKind.Timeout)]
    [InlineData(true,false,DriverErrorKind.Cancelled)]
    [InlineData(true,false,DriverErrorKind.CancelledBeforeDispatch)]
    [InlineData(true,false,DriverErrorKind.Device)]
    [InlineData(true,false,DriverErrorKind.Transport)]
    [InlineData(true,false,DriverErrorKind.Timeout)]
    [InlineData(true,true,DriverErrorKind.Cancelled)]
    [InlineData(true,true,DriverErrorKind.CancelledBeforeDispatch)]
    [InlineData(true,true,DriverErrorKind.Device)]
    [InlineData(true,true,DriverErrorKind.Transport)]
    [InlineData(true,true,DriverErrorKind.Timeout)]
    public async Task OpenTapClassifiesTheSdkReportedOutcomeUsingThePlanAbortToken(bool native,bool abort,DriverErrorKind kind)
    {
        using var document=System.Text.Json.JsonDocument.Parse("{\"kind\":\"unit\"}");
        var factory=new ExtendedOperationOracleTests.ExpectedDevice(document.RootElement);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Override=_=>{entered.TrySetResult();release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();throw new DriverException(kind,"Original driver failure");};
        factory.NativeOverride=async(_,_)=>{entered.TrySetResult();await release.Task.WaitAsync(TimeSpan.FromSeconds(5));throw new DriverException(kind,"Original driver failure");};
        var registry=new DriverRegistry([factory]);var candidate=new DeviceCandidate(new("opaque","fixture"),new("Example","Device"));
        var resource=new SpectrumAnalyzerInstrument();
        if(native)resource.AttachNativeDevice(await registry.OpenNativeAsync(candidate),true);else resource.AttachDevice(registry.Open(candidate),true);
        var plan=new TestPlan();plan.ChildTestSteps.Add(new SpectrumAnalyzerWaitOpcWithTimeoutStep{Instrument=resource,Seconds=30});
        var tables=new ExtendedOperationOracleTests.Tables();var done=new TaskCompletionSource<TestPlanRun>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=TapThread.Start(()=>{try{done.TrySetResult(plan.Execute([tables]));}catch(Exception error){done.TrySetException(error);}},"Typed failure versus plan abort");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));if(abort)thread.Abort();release.TrySetResult();
            var run=await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var cancelled=kind is DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch;
            // The sync SDK fences a late provider failure with cancellation.
            // Native SDK faults retain their kind at this binding.
            Assert.Equal(abort&&(!native||cancelled)?Verdict.Aborted:Verdict.Error,run.Verdict);
            Assert.Empty(tables.Values);Assert.Single(factory.Calls);Assert.Equal(1,factory.Closes);
        }
        finally{release.TrySetResult();resource.Close();}
    }
    [Theory]
    [InlineData(false,DriverErrorKind.Cancelled)]
    [InlineData(false,DriverErrorKind.CancelledBeforeDispatch)]
    [InlineData(true,DriverErrorKind.Cancelled)]
    [InlineData(true,DriverErrorKind.CancelledBeforeDispatch)]
    public async Task AbortedBindingRetainsTheActualTokenAndSdkCancellationCause(bool native,DriverErrorKind kind)
    {
        using var document=System.Text.Json.JsonDocument.Parse("{\"kind\":\"unit\"}");
        var factory=new ExtendedOperationOracleTests.ExpectedDevice(document.RootElement);
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.Override=_=>{entered.TrySetResult();release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();throw new DriverException(kind,"SDK reported cancellation");};
        factory.NativeOverride=async(_,_)=>{entered.TrySetResult();await release.Task.WaitAsync(TimeSpan.FromSeconds(5));throw new DriverException(kind,"SDK reported cancellation");};
        var registry=new DriverRegistry([factory]);var candidate=new DeviceCandidate(new("opaque","fixture"),new("Example","Device"));
        var resource=new SpectrumAnalyzerInstrument();
        if(native)resource.AttachNativeDevice(await registry.OpenNativeAsync(candidate),true);else resource.AttachDevice(registry.Open(candidate),true);
        resource.Open();var failure=new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);CancellationToken actual=default;
        var thread=TapThread.Start(()=>{actual=TapThread.Current.AbortToken;try{resource.ExecuteForResult(new SpectrumAnalyzerWaitOpcWithTimeoutRequest(30));failure.TrySetException(new InvalidOperationException("Expected cancellation"));}catch(Exception error){failure.TrySetResult(error);}},"Aborted binding cause");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));thread.Abort();release.TrySetResult();
            var error=Assert.IsType<OperationCanceledException>(await failure.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(actual,error.CancellationToken);Assert.True(error.CancellationToken.IsCancellationRequested);
            Assert.Equal(kind,Assert.IsType<DriverException>(error.InnerException).Kind);Assert.Single(factory.Calls);
        }
        finally{release.TrySetResult();resource.Close();}
        Assert.Equal(1,factory.Closes);
    }
}
