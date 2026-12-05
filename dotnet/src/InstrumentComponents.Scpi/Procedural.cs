using System.Collections.Frozen;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
namespace InstrumentComponents.Scpi.Procedural;

public enum MessageAction { Message, DeviceClear, Settle, PollStatus, ReadStatus }
public sealed record MessageStep(string Message,Func<string,CatalogReply?>? Decode=null,
    int MaxBytes=256,bool Multiline=false,bool EndOfMessage=false,
    Func<byte[],CatalogReply?>? DecodeBytes=null,MessageAction Action=MessageAction.Message,
    TimeSpan Duration=default,byte ReadyMask=0,byte ErrorMask=0,Func<bool>? When=null,bool MutatesState=false);
/// <summary>External devices supply protocol plans; shared code enforces host policy. Prepare, Begin, predicates and decoders perform no hidden I/O; physical access is expressed by message steps. Begin and leading predicates may stage scratch state only; owned-state changes require FirstMutation or Commit.</summary>
public interface IMessageEngine
{
    IReadOnlySet<Operation> Operations {get;}
    IReadOnlyList<MessageStep> Prepare(CatalogRequest request);
    MessageCapabilities Requirements(CatalogOperation operation) => new(operation is CatalogOperation.DeviceClear or CatalogOperation.AbortAndReset?0:256,AddressedClear:operation is CatalogOperation.DeviceClear or CatalogOperation.AbortAndReset);
    bool CanRecover => true;
    bool IsRecovery(CatalogRequest request) => request is DeviceClearRequest or AbortAndResetRequest;
    TimeSpan? OperationBudget(CatalogRequest request) => null;
    void FirstMutation(CatalogRequest request) { }
    CatalogReply InitialReply(CatalogRequest request) => new CatalogReply.Empty();
    void Invalidate() { }
    void Begin(CatalogRequest request) { }
    void Commit(CatalogRequest request) { }
}
internal static class Policy
{
    internal static DriverException Error(DriverErrorKind kind,string text)=>new(kind,text);
    internal static IReadOnlySet<Operation> Available(IMessageEngine engine,MessageCapabilities caps) => engine.Operations
        .Where(op=>op==Operation.Reset?engine.Operations.Contains(Operation.CatalogReset)&&caps.Supports(engine.Requirements(CatalogOperation.Reset)):!op.TryCatalog(out var c)||caps.Supports(engine.Requirements(c))).ToFrozenSet();
    internal static void Preflight(IReadOnlyList<MessageStep> steps,MessageCapabilities caps)
    {
        if(steps.Count>4096)throw Error(DriverErrorKind.DriverContractViolation,"Excessive message plan");
        foreach(var step in steps) {
            if(step is null||!Enum.IsDefined(step.Action)||step.Decode is not null&&step.DecodeBytes is not null||step.Message is null)throw Error(DriverErrorKind.DriverContractViolation,"Invalid message plan shape");
            if(step.Action==MessageAction.Message&&(step.Message.Length is 0 or >65536||step.Message.Any(c=>!char.IsAscii(c)||char.IsControl(c))))throw Error(DriverErrorKind.DriverContractViolation,"Invalid message plan body");
            if(step.Action!=MessageAction.Message&&(step.Message.Length!=0||step.Decode is not null||step.Action!=MessageAction.ReadStatus&&step.DecodeBytes is not null))throw Error(DriverErrorKind.DriverContractViolation,"Non-message plan has payload");
            if(step.Action==MessageAction.ReadStatus&&step.DecodeBytes is null)throw Error(DriverErrorKind.DriverContractViolation,"Status read requires a decoder");
            if(step.Action==MessageAction.PollStatus&&(step.ReadyMask==0||(step.ReadyMask&step.ErrorMask)!=0))throw Error(DriverErrorKind.DriverContractViolation,"Invalid status masks");
            if(step.Action is MessageAction.Settle or MessageAction.PollStatus or MessageAction.ReadStatus) {
                if(step.Duration<=TimeSpan.Zero||step.Duration>TimeSpan.FromSeconds(step.Action==MessageAction.Settle?60:600))throw Error(DriverErrorKind.InvalidArgument,"Invalid settle/status interval");
            }
            if(step.Action==MessageAction.Settle)continue;
            var required=step.Action switch {
                MessageAction.DeviceClear=>new MessageCapabilities(0,AddressedClear:true),
                MessageAction.PollStatus or MessageAction.ReadStatus=>new MessageCapabilities(0,StatusByte:true),
                _=>new MessageCapabilities(step.Decode is null&&step.DecodeBytes is null?0:step.MaxBytes+(step.EndOfMessage&&step.DecodeBytes is null?2:0),step.EndOfMessage||step.DecodeBytes is not null,step.EndOfMessage||step.DecodeBytes is not null),
            };
            if(step.MaxBytes is <=0 or >1000000||!caps.Supports(required))throw Error(DriverErrorKind.UnsupportedOperation,"Host lacks operation framing/bounds/status/clear capability");
        }
    }
    internal static void CheckBody(string body,MessageStep step)
    {
        if(body.Length==0||body.Length>step.MaxBytes||body.Any(c=>!char.IsAscii(c)||char.IsControl(c)&&!(step.Multiline&&c is '\r' or '\n')))
            throw Error(DriverErrorKind.Parse,"Invalid bounded complete-message body");
    }
    internal static CatalogReply? Decode(MessageStep step,byte[] body)
    {
        if(body.Length==0||body.Length>step.MaxBytes)throw Error(DriverErrorKind.Parse,"Invalid raw complete-message length");
        return step.DecodeBytes!(body);
    }
    internal static CatalogReply? DecodeDispatched(Func<string,CatalogReply?> decode,string body) {try{return decode(body);}catch(DriverException e) when(e.Kind is DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation){throw new DriverException(DriverErrorKind.Device,"Device-dependent guard failed after dispatch; explicit recovery required",e);}}
    internal static string EoiText(byte[] bytes,int max) {
        var n=bytes.Length;if(n>=2&&bytes[n-2]==13&&bytes[n-1]==10)n-=2;else if(n>=1&&bytes[n-1]==10)n--;
        if(n>max||bytes.Take(n).Any(b=>b>127))throw Error(DriverErrorKind.Parse,"Invalid bounded EOI text");return System.Text.Encoding.ASCII.GetString(bytes,0,n);
    }
    internal static bool Ready(byte status,MessageStep step)
    {
        if((status&step.ErrorMask)!=0)throw Error(DriverErrorKind.Device,"Device status reports error");
        return(status&step.ReadyMask)!=0;
    }
}
public sealed class MessageDevice(IMessageEngine engine,IMessageIo io,ConnectionOwnership ownership):IDeviceBackend,ICatalogBackend,IDeviceReset
{
    private bool _closed,_healthy=true;
    public IReadOnlySet<Operation> Operations=>Policy.Available(engine,io.Capabilities);
    public ICatalogBackend Catalog=>this;
    public IDeviceReset? Reset=>Operations.Contains(Operation.Reset)?this:null;
    void IDeviceReset.Reset()=>Invoke(new ResetRequest()).IntoUnit();
    public CatalogReply Invoke(CatalogRequest request)
    {
        if(_closed)throw Policy.Error(DriverErrorKind.SessionClosed,"Resource closed");
        var recovery=engine.IsRecovery(request);
        if(!_healthy&&!recovery)throw Policy.Error(DriverErrorKind.SessionNeedsRecovery,"Explicit addressed recovery required");
        if(!_healthy&&recovery)engine.Invalidate();
        request.Validate();
        if(!Operations.Contains(request.Operation.Runtime()))throw Policy.Error(DriverErrorKind.UnsupportedOperation,"Operation unavailable on selected host/device");
        var plan=engine.Prepare(request)??throw Policy.Error(DriverErrorKind.DriverContractViolation,"Null message plan");var steps=plan.Take(4097).ToArray();if((recovery||request is DeviceClearRequest or AbortAndResetRequest)&&(steps.Length==0||steps[0] is not {Action:MessageAction.DeviceClear,When:null}))throw Policy.Error(DriverErrorKind.DriverContractViolation,"Recovery requires an unconditional first addressed clear");Policy.Preflight(steps,io.Capabilities);
        var budget=engine.OperationBudget(request);using var transaction=io.BeginTransaction(recovery);using var invocation=transaction?.Enter();
        var budgetStart=Stopwatch.GetTimestamp();
        void Deadline(){if(budget is {} b&&Stopwatch.GetElapsedTime(budgetStart)>=b)throw Policy.Error(DriverErrorKind.Timeout,"Operation deadline exceeded; bounded I/O drained");}
        TimeSpan Remaining(TimeSpan limit){if(limit<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Bounded wait expired");if(budget is not {} b)return limit;var left=b-Stopwatch.GetElapsedTime(budgetStart);if(left<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Operation deadline exceeded before bounded wait");return left<limit?left:limit;}
        var mutated=false;
        CatalogReply? Guard(Func<CatalogReply?> decode){
            Deadline();InvocationCancellation.Check(!_healthy);CatalogReply? result=null;Exception? failure=null;
            try{result=decode();}catch(Exception e){failure=e;}
            Deadline();InvocationCancellation.Check(!_healthy);
            if(failure is not null){
                if(!mutated&&failure is DriverException{Kind:DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation}){
                    if(!_healthy){try{transaction?.Complete();Deadline();InvocationCancellation.Check(true);}catch{transaction?.Fail();engine.Invalidate();throw;}_healthy=true;}
                    // A local refusal never dispatched: Dispose releases untouched admission.
                }
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
            return result;
        }
        try {
        engine.Begin(request);CatalogReply reply=engine.InitialReply(request);
        foreach(var step in steps) {
            Deadline();InvocationCancellation.Check(!_healthy);
            if(step.When is {} predicate){var run=true;Guard(()=>{run=predicate();return null;});if(!run)continue;}
            if(step.Action!=MessageAction.Settle)_healthy=false;CatalogReply? value=null;
            if(step.MutatesState||step.Action==MessageAction.DeviceClear||step.Action==MessageAction.Message&&step.Decode is null&&step.DecodeBytes is null){_healthy=false;if(!mutated)engine.FirstMutation(request);mutated=true;}
            Deadline();InvocationCancellation.Check(!_healthy);
            switch(step.Action) {
                case MessageAction.ReadStatus:var oneStart=Stopwatch.GetTimestamp();var one=io.ReadStatusByte(Remaining(step.Duration));if(Stopwatch.GetElapsedTime(oneStart)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Late status reply");value=Guard(()=>step.DecodeBytes!([one]));break;
                case MessageAction.DeviceClear:io.DeviceClear();break;
                case MessageAction.Settle:var settleStart=Stopwatch.GetTimestamp();while(Stopwatch.GetElapsedTime(settleStart)<step.Duration){Deadline();InvocationCancellation.Check(!_healthy);var ownLeft=step.Duration-Stopwatch.GetElapsedTime(settleStart);if(ownLeft<=TimeSpan.Zero)break;var left=Remaining(ownLeft);var slice=left<TimeSpan.FromMilliseconds(2)?left:TimeSpan.FromMilliseconds(2);if(transaction is not null)transaction.Settle(slice);else Thread.Sleep(slice);}break;
                case MessageAction.PollStatus:
                    var start=Stopwatch.GetTimestamp();
                    while(true) {
                        if(Stopwatch.GetElapsedTime(start)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Status completion deadline exceeded");
                        InvocationCancellation.Check(true);var remaining=Remaining(step.Duration-Stopwatch.GetElapsedTime(start));if(remaining<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Status completion deadline exceeded");var status=io.ReadStatusByte(remaining);Deadline();InvocationCancellation.Check(true);if(Stopwatch.GetElapsedTime(start)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Late status reply");if(Policy.Ready(status,step))break;var delay=Remaining(step.Duration-Stopwatch.GetElapsedTime(start));if(delay>TimeSpan.FromMilliseconds(2))delay=TimeSpan.FromMilliseconds(2);if(transaction is not null)transaction.Settle(delay);else Thread.Sleep(delay);
                    }
                    break;
                default:
                    if(step.DecodeBytes is not null){var bytes=io.QueryBytes(step.Message,step.MaxBytes);Deadline();InvocationCancellation.Check(true);value=Guard(()=>Policy.Decode(step,bytes));}
                    else if(step.Decode is null)io.Write(step.Message);
                    else {string body;if(step.EndOfMessage){var bytes=io.QueryBytes(step.Message,step.MaxBytes+2);Deadline();InvocationCancellation.Check(true);body=Policy.EoiText(bytes,step.MaxBytes);}else{body=io.QueryBounded(step.Message,step.MaxBytes);Deadline();InvocationCancellation.Check(true);}Policy.CheckBody(body,step);value=Guard(()=>step.Decode(body));}
                    break;
            }
            Deadline();InvocationCancellation.Check(!_healthy);
            if(value is not null)reply=value;
        }
        Deadline();InvocationCancellation.Check(!_healthy);
        reply=reply.OwnedCopy();reply.Validate(request);Deadline();InvocationCancellation.Check(!_healthy);_healthy=false;engine.Commit(request);try{Deadline();InvocationCancellation.Check(true);}catch{engine.Invalidate();throw;}try{transaction?.Complete();Deadline();InvocationCancellation.Check(true);}catch{transaction?.Fail();engine.Invalidate();throw;}_healthy=true;return reply;
        }catch(DriverException e) when(!_healthy&&e.Kind==DriverErrorKind.CancelledBeforeDispatch){throw new DriverException(DriverErrorKind.Cancelled,"Cancelled after a mutation or dispatch attempt; explicit recovery required",e);}
        catch(DriverException e) when(!_healthy&&(e.Kind is DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation)){throw new DriverException(DriverErrorKind.Device,"Dispatched host/decoder failure requires explicit recovery",e);}
    }
    public void Recover(){if(!engine.CanRecover)throw Policy.Error(DriverErrorKind.SessionNeedsRecovery,"External resynchronization and reopen required");if(_closed)throw Policy.Error(DriverErrorKind.SessionClosed,"Resource closed");_healthy=false;engine.Invalidate();using var lease=io.BeginTransaction(true);using var invocation=lease?.Enter();io.Recover();lease?.Complete();_healthy=true;}
    private readonly object _disposeGate=new();
    public void Dispose(){lock(_disposeGate){if(_closed)return;io.Release(ownership==ConnectionOwnership.Owned);_closed=true;}}
}
public sealed class AsyncMessageDevice(IMessageEngine engine,IAsyncMessageIo io,ConnectionOwnership ownership):IAsyncDeviceBackend,IAsyncCatalogBackend,IAsyncReset
{
    private bool _closed,_healthy=true;
    public IReadOnlySet<Operation> Operations=>Policy.Available(engine,io.Capabilities);
    public IAsyncCatalogBackend Catalog=>this;
    public IAsyncReset? Reset=>Operations.Contains(Operation.Reset)?this:null;
    async ValueTask IAsyncReset.ResetAsync(CancellationToken ct) => (await InvokeAsync(new ResetRequest(),ct).ConfigureAwait(false)).IntoUnit();
    public async ValueTask<CatalogReply> InvokeAsync(CatalogRequest request,CancellationToken cancellationToken=default)
    {
        if(cancellationToken.IsCancellationRequested)throw Policy.Error(DriverErrorKind.CancelledBeforeDispatch,"Cancelled before admission");
        if(_closed)throw Policy.Error(DriverErrorKind.SessionClosed,"Resource closed");
        var recovery=engine.IsRecovery(request);
        if(!_healthy&&!recovery)throw Policy.Error(DriverErrorKind.SessionNeedsRecovery,"Explicit addressed recovery required");
        if(!_healthy&&recovery)engine.Invalidate();
        request.Validate();
        if(!Operations.Contains(request.Operation.Runtime()))throw Policy.Error(DriverErrorKind.UnsupportedOperation,"Operation unavailable on selected host/device");
        var plan=engine.Prepare(request)??throw Policy.Error(DriverErrorKind.DriverContractViolation,"Null message plan");var steps=plan.Take(4097).ToArray();if((recovery||request is DeviceClearRequest or AbortAndResetRequest)&&(steps.Length==0||steps[0] is not {Action:MessageAction.DeviceClear,When:null}))throw Policy.Error(DriverErrorKind.DriverContractViolation,"Recovery requires an unconditional first addressed clear");Policy.Preflight(steps,io.Capabilities);
        var budget=engine.OperationBudget(request);
        ITransactionLease? admitted;
        try{admitted=await io.BeginTransactionAsync(recovery,cancellationToken).ConfigureAwait(false);}catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){throw Policy.Error(DriverErrorKind.CancelledBeforeDispatch,"Cancelled while waiting for transaction admission");}
        using var transaction=admitted;using var invocation=transaction?.Enter();
        var budgetStart=Stopwatch.GetTimestamp();
        void Deadline(){if(budget is {} b&&Stopwatch.GetElapsedTime(budgetStart)>=b)throw Policy.Error(DriverErrorKind.Timeout,"Operation deadline exceeded; bounded I/O drained");}
        TimeSpan Remaining(TimeSpan limit){if(limit<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Bounded wait expired");if(budget is not {} b)return limit;var left=b-Stopwatch.GetElapsedTime(budgetStart);if(left<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Operation deadline exceeded before bounded wait");return left<limit?left:limit;}
        var mutated=false;
        void Complete()=>transaction?.Complete();
        // Before a physical step, mutation callback or commit, Dispose releases
        // untouched admission without asserting success or recovery completion.
        void CheckCancellation(){
            if(!cancellationToken.IsCancellationRequested&&!InvocationCancellation.Token.IsCancellationRequested)return;
            if(_healthy)throw Policy.Error(DriverErrorKind.CancelledBeforeDispatch,"Cancelled before transaction dispatch");
            InvocationCancellation.Check(true);cancellationToken.ThrowIfCancellationRequested();
        }
        void Control(){Deadline();CheckCancellation();}
        CatalogReply? Guard(Func<CatalogReply?> decode){
            Control();CatalogReply? result=null;Exception? failure=null;
            try{result=decode();}catch(Exception e){failure=e;}
            Control();
            if(failure is not null){
                if(!mutated&&failure is DriverException{Kind:DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation}){
                    if(!_healthy){try{Complete();Control();}catch{transaction?.Fail();engine.Invalidate();throw;}_healthy=true;}
                }
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
            return result;
        }
        try {
        Control();engine.Begin(request);CatalogReply reply=engine.InitialReply(request);Control();
        foreach(var step in steps) {
            Control();
            if(step.When is {} predicate){var run=true;Guard(()=>{run=predicate();return null;});if(!run)continue;}
            CheckCancellation();if(step.Action!=MessageAction.Settle)_healthy=false;CatalogReply? value=null;
            if(step.MutatesState||step.Action==MessageAction.DeviceClear||step.Action==MessageAction.Message&&step.Decode is null&&step.DecodeBytes is null){_healthy=false;if(!mutated)engine.FirstMutation(request);mutated=true;}
            Control();
            switch(step.Action) {
                case MessageAction.ReadStatus:var oneStart=Stopwatch.GetTimestamp();var one=await io.ReadStatusByteAsync(Remaining(step.Duration),cancellationToken).ConfigureAwait(false);CheckCancellation();if(Stopwatch.GetElapsedTime(oneStart)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Late status reply");value=Guard(()=>step.DecodeBytes!([one]));break;
                case MessageAction.DeviceClear:await io.DeviceClearAsync(cancellationToken).ConfigureAwait(false);break;
                case MessageAction.Settle:var settleStart=Stopwatch.GetTimestamp();while(Stopwatch.GetElapsedTime(settleStart)<step.Duration){Control();var ownLeft=step.Duration-Stopwatch.GetElapsedTime(settleStart);if(ownLeft<=TimeSpan.Zero)break;var left=Remaining(ownLeft);var slice=left<TimeSpan.FromMilliseconds(2)?left:TimeSpan.FromMilliseconds(2);if(transaction is not null)await transaction.SettleAsync(slice,cancellationToken).ConfigureAwait(false);else await Task.Delay(slice,cancellationToken).ConfigureAwait(false);}break;
                case MessageAction.PollStatus:
                    var start=Stopwatch.GetTimestamp();
                    while(true) {
                        if(Stopwatch.GetElapsedTime(start)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Status completion deadline exceeded");
                        InvocationCancellation.Check(true);var remaining=Remaining(step.Duration-Stopwatch.GetElapsedTime(start));if(remaining<=TimeSpan.Zero)throw Policy.Error(DriverErrorKind.Timeout,"Status completion deadline exceeded");var status=await io.ReadStatusByteAsync(remaining,cancellationToken).ConfigureAwait(false);Control();if(Stopwatch.GetElapsedTime(start)>=step.Duration)throw Policy.Error(DriverErrorKind.Timeout,"Late status reply");if(Policy.Ready(status,step))break;
                        var delay=Remaining(step.Duration-Stopwatch.GetElapsedTime(start));if(delay>TimeSpan.FromMilliseconds(2))delay=TimeSpan.FromMilliseconds(2);if(transaction is not null)await transaction.SettleAsync(delay,cancellationToken).ConfigureAwait(false);else await Task.Delay(delay,cancellationToken).ConfigureAwait(false);
                    }
                    break;
                default:
                    if(step.DecodeBytes is not null){var bytes=await io.QueryBytesAsync(step.Message,step.MaxBytes,cancellationToken).ConfigureAwait(false);CheckCancellation();value=Guard(()=>Policy.Decode(step,bytes));}
                    else if(step.Decode is null)await io.WriteAsync(step.Message,cancellationToken).ConfigureAwait(false);
                    else {string body;if(step.EndOfMessage){var bytes=await io.QueryBytesAsync(step.Message,step.MaxBytes+2,cancellationToken).ConfigureAwait(false);Control();body=Policy.EoiText(bytes,step.MaxBytes);}else{body=await io.QueryBoundedAsync(step.Message,step.MaxBytes,cancellationToken).ConfigureAwait(false);Control();}Policy.CheckBody(body,step);value=Guard(()=>step.Decode(body));}
                    break;
            }
            Control();
            if(value is not null)reply=value;
        }
        Control();
        reply=reply.OwnedCopy();reply.Validate(request);Control();_healthy=false;try{engine.Commit(request);Control();Complete();Control();}catch{transaction?.Fail();engine.Invalidate();throw;}_healthy=true;return reply;
        }catch(OperationCanceledException) when(_healthy&&(cancellationToken.IsCancellationRequested||InvocationCancellation.Token.IsCancellationRequested)){CheckCancellation();throw;}
        catch(DriverException e) when(!_healthy&&e.Kind==DriverErrorKind.CancelledBeforeDispatch){throw new DriverException(DriverErrorKind.Cancelled,"Cancelled after a mutation or dispatch attempt; explicit recovery required",e);}
        catch(DriverException e) when(!_healthy&&(e.Kind is DriverErrorKind.InvalidArgument or DriverErrorKind.UnsupportedOperation)){throw new DriverException(DriverErrorKind.Device,"Dispatched host/decoder failure requires explicit recovery",e);}
    }
    public async ValueTask RecoverAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();if(!engine.CanRecover)throw Policy.Error(DriverErrorKind.SessionNeedsRecovery,"External resynchronization and reopen required");if(_closed)throw Policy.Error(DriverErrorKind.SessionClosed,"Resource closed");_healthy=false;engine.Invalidate();using var lease=await io.BeginTransactionAsync(true,cancellationToken).ConfigureAwait(false);using var invocation=lease?.Enter();await io.RecoverAsync(cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();lease?.Complete();_healthy=true;}
    private readonly object _disposeGate=new();
    public void Dispose(){lock(_disposeGate){if(_closed)return;io.Release(ownership==ConnectionOwnership.Owned);_closed=true;}}
}
