using System.Collections.Frozen;
using System.Diagnostics;
using InstrumentComponents.Drivers;
namespace InstrumentComponents.Scpi;

public sealed record BusKey(string Provider,uint Board);
public readonly record struct BusDeviceAddress(byte Primary,byte? Secondary=null);
public sealed record BusBinding(Endpoint Endpoint,BusKey Bus,BusDeviceAddress Device);
public sealed record BusSnapshot(bool Active,int Pending,ulong Generation,bool Fenced,bool Failed);
/// <summary>Host-supplied IFC. An unbound callback is trusted to address exactly
/// the registered controller; standard providers expose a checked BoundBus.</summary>
public interface IInterfaceClear { BusKey? BoundBus=>null; void ClearInterface(TimeSpan remaining); }
/// <summary>Explicit shared controller identity. Cancellation is cooperative;
/// interface clear waits for host I/O quiescence and never substitutes for SDC.</summary>
public sealed class BusCoordinator
{
    internal sealed class BoardState(IInterfaceClear? clear)
    {
        internal readonly object Gate=new();
        internal readonly IInterfaceClear? Clear=clear;
        internal bool Active,Fenced,Failed;internal ulong? ActiveOwner;internal readonly HashSet<BusDeviceAddress> Sessions=[];
        internal ulong Generation,NextTicket;
        internal readonly LinkedList<ulong> Queue=[];
        internal readonly Dictionary<BusDeviceAddress,bool> Poison=[];
        internal TaskCompletionSource Changed=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Notify() {TaskCompletionSource prior;lock(Gate){prior=Changed;Changed=new(TaskCreationOptions.RunContinuationsAsynchronously);Monitor.PulseAll(Gate);}prior.TrySetResult();}
    }
    private static readonly AsyncLocal<BoardState?> CallbackBoard=new();
    private sealed record ContextNode(Transaction Transaction,ContextNode? Previous);
    private static readonly AsyncLocal<ContextNode?> Current=new();
    private readonly object _gate=new();
    private readonly Dictionary<BusKey,BoardState> _boards=[];
    internal static DriverException Error(DriverErrorKind kind,string text)=>new(kind,text);
    internal static DriverException Poisoned()=>Error(DriverErrorKind.SessionNeedsRecovery,"Physical device or bus requires explicit recovery");
    internal static DriverException Cancelled(bool dispatched=true)=>Error(dispatched?DriverErrorKind.Cancelled:DriverErrorKind.CancelledBeforeDispatch,"Message bus generation cancelled");
    public void RegisterBus(BusKey key,IInterfaceClear? clear=null)
    {
        if(key is null||string.IsNullOrEmpty(key.Provider)||key.Provider.Length>128||key.Provider.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('_' or '-' or '.')))throw Error(DriverErrorKind.InvalidArgument,"Invalid provider namespace");
        if(clear?.BoundBus is {} bound&&bound!=key)throw Error(DriverErrorKind.InvalidArgument,"Interface-clear identity differs from registered bus");
        lock(_gate)if(!_boards.TryAdd(key,new(clear)))throw Error(DriverErrorKind.InvalidArgument,"Bus already registered");
    }
    internal BoardState Board(BusKey key){if(key is null)throw Error(DriverErrorKind.InvalidArgument,"Bus key is required");lock(_gate)return _boards.TryGetValue(key,out var b)?b:throw Error(DriverErrorKind.InvalidArgument,"Bus not registered");}
    public BusSnapshot Snapshot(BusKey key){var b=Board(key);lock(b.Gate)return new(b.Active,b.Queue.Count,b.Generation,b.Fenced,b.Failed);}
    public bool NeedsRecovery(BusKey key,BusDeviceAddress device){var b=Board(key);lock(b.Gate)return b.Failed||b.Poison.GetValueOrDefault(device);}
    public void CancelBus(BusKey key){var b=Board(key);lock(b.Gate){b.Generation=checked(b.Generation+1);b.Queue.Clear();}b.Notify();}
    public void AbortBus(BusKey key,TimeSpan timeout)
    {
        if(timeout<=TimeSpan.Zero||timeout>TimeSpan.FromSeconds(600))throw Error(DriverErrorKind.InvalidArgument,"Invalid abort deadline");
        var b=Board(key);var clear=b.Clear??throw Error(DriverErrorKind.UnsupportedOperation,"Host lacks interface clear");
        var start=Stopwatch.GetTimestamp();
        lock(b.Gate){if(OwnsActiveBoard(b))throw Error(DriverErrorKind.DriverContractViolation,"Cannot abort the board held by this operation");if(b.Fenced)throw Error(DriverErrorKind.SessionClosing,"Another abort owns bus admission");b.Generation=checked(b.Generation+1);b.Queue.Clear();b.Fenced=true;}
        b.Notify();bool success=false;
        try {
            lock(b.Gate)while(b.Active){var left=timeout-Stopwatch.GetElapsedTime(start);if(left<=TimeSpan.Zero)throw Error(DriverErrorKind.Timeout,"Native I/O did not drain before abort deadline");Monitor.Wait(b.Gate,left);}
            var remaining=timeout-Stopwatch.GetElapsedTime(start);if(remaining<=TimeSpan.Zero)throw Error(DriverErrorKind.Timeout,"Bus abort deadline exceeded");
            var prior=CallbackBoard.Value;CallbackBoard.Value=b;
            try {clear.ClearInterface(remaining);}finally{CallbackBoard.Value=prior;}
            if(Stopwatch.GetElapsedTime(start)>timeout)throw Error(DriverErrorKind.Timeout,"Interface-clear host exceeded deadline");success=true;
        }
        finally{lock(b.Gate){b.Failed=!success;b.Fenced=false;}b.Notify();}
    }
    /// <summary>Worker bridge: cancellation waits for callback quiescence; no native-async claim.</summary>
    public Task AbortBusAsync(BusKey key,TimeSpan timeout,CancellationToken cancellationToken=default)
    {cancellationToken.ThrowIfCancellationRequested();return Task.Run(()=>{cancellationToken.ThrowIfCancellationRequested();AbortBus(key,timeout);},cancellationToken);}
    private sealed class Scope:IDisposable {
        private readonly ContextNode? _prior;private readonly ContextNode _node;private int _disposed;
        internal Scope(Transaction t){_prior=Current.Value;_node=new(t,_prior);Current.Value=_node;}
        public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)!=0)return;if(Current.Value==_node)Current.Value=_prior;}
    }
    internal sealed class Transaction(BoardState board,BusDeviceAddress device,ulong generation,bool recovery,ulong id) {
        internal readonly object Gate=new();internal readonly BoardState Board=board;internal readonly BusDeviceAddress Device=device;
        internal readonly ulong Generation=generation,Id=id;internal readonly bool Recovery=recovery;
        internal bool Started,Recovered,Completed,Failed,ReleaseRequested,Released;internal int InFlight;internal SessionSlot? Slot;
        private void CheckBoard(bool dispatched=true){if(Board.Generation!=Generation)throw Cancelled(dispatched);if(Board.Failed||Board.ActiveOwner!=Id)throw Poisoned();}
        internal Call Start(bool recoveryIo=false) {
            if(Current.Value?.Transaction!=this)throw Error(DriverErrorKind.DriverContractViolation,"Message I/O outside operation context");
            lock(Gate){if(ReleaseRequested||Released||Completed||InFlight!=0)throw Error(DriverErrorKind.DriverContractViolation,"Lease terminal or already transferring");if(Failed)throw Poisoned();if(Recovery&&!Recovered&&!recoveryIo)throw Error(DriverErrorKind.SessionNeedsRecovery,"Only clean-boundary recovery is allowed before confirmation");lock(Board.Gate)CheckBoard();Started=true;InFlight=1;}return new(this);
        }
        internal void Complete(){lock(Gate){if(Completed||ReleaseRequested||Released||InFlight!=0||Failed)throw Error(DriverErrorKind.DriverContractViolation,"Cannot complete terminal, failed or transferring lease");lock(Board.Gate){CheckBoard();if(Recovery){if(!Recovered)throw Error(DriverErrorKind.DriverContractViolation,"No clean-boundary recovery proof");Board.Poison[Device]=false;}Completed=true;}}}
        internal IDisposable Enter(){lock(Gate){if(ReleaseRequested||Released||Completed)throw Error(DriverErrorKind.DriverContractViolation,"Cannot activate terminal lease");}return new Scope(this);}
        internal void WaitCheck(){lock(Gate){if(ReleaseRequested||Released||Completed||Failed)throw Error(DriverErrorKind.SessionClosing,"Lease no longer active");lock(Board.Gate)CheckBoard(Started);}}
        internal void RequestRelease(){SessionSlot? slot;bool poison;lock(Gate){ReleaseRequested=true;if(Released||InFlight!=0)return;Released=true;slot=Slot;Slot=null;poison=Started&&(!Completed||Failed);}FinalizeRelease(slot,poison);}
        private void FinalizeRelease(SessionSlot? slot,bool poison){if(slot is not null)lock(slot.Gate)if(ReferenceEquals(slot.Active,this))slot.Active=null;lock(Board.Gate){if(poison)Board.Poison[Device]=true;if(Board.ActiveOwner==Id){Board.Active=false;Board.ActiveOwner=null;}}Board.Notify();}
        internal sealed class Call(Transaction transaction):IDisposable {
            private bool _finished;private int _disposed;
            internal void Success(bool recovered=false){lock(transaction.Gate){if(_finished)throw Error(DriverErrorKind.DriverContractViolation,"Transfer already completed");if(transaction.ReleaseRequested||transaction.Released||transaction.Completed){transaction.Failed=true;throw Error(DriverErrorKind.SessionClosing,"Lease released during host transfer");}lock(transaction.Board.Gate)transaction.CheckBoard();if(recovered)transaction.Recovered=true;_finished=true;}}
            public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)!=0)return;SessionSlot? slot;bool poison;lock(transaction.Gate){if(!_finished)transaction.Failed=true;transaction.InFlight--;if(!transaction.ReleaseRequested||transaction.InFlight!=0||transaction.Released)return;transaction.Released=true;slot=transaction.Slot;transaction.Slot=null;poison=transaction.Started&&(!transaction.Completed||transaction.Failed);}transaction.FinalizeRelease(slot,poison);}
        }
    }
    internal sealed class SessionSlot {
        internal readonly object Gate=new();internal Transaction? Active;internal bool Closed;
        internal Transaction Current(){lock(Gate)return Active??throw Error(DriverErrorKind.DriverContractViolation,"Bus I/O requires whole-operation lease");}
    }
    internal sealed class Lease(Transaction transaction):ITransactionLease {
        internal readonly Transaction Transaction=transaction;private int _disposed;
        public IDisposable Enter(){if(Volatile.Read(ref _disposed)!=0)throw Error(DriverErrorKind.DriverContractViolation,"Lease disposed");return Transaction.Enter();}
        public void Settle(TimeSpan duration){
            var start=Stopwatch.GetTimestamp();
            while(true){
                lock(Transaction.Gate)InvocationCancellation.Check(Transaction.Started);
                Transaction.WaitCheck();
                lock(Transaction.Board.Gate){
                    if(Transaction.Board.Generation==Transaction.Generation){
                        if(Transaction.Board.Failed||Transaction.Board.ActiveOwner!=Transaction.Id)throw Poisoned();
                        var remaining=duration-Stopwatch.GetElapsedTime(start);if(remaining<=TimeSpan.Zero)return;
                        Monitor.Wait(Transaction.Board.Gate,remaining<TimeSpan.FromMilliseconds(2)?remaining:TimeSpan.FromMilliseconds(2));continue;
                    }
                }
                // Re-read Started in transaction->board order if generation
                // changed, including a direct transfer that raced this wait.
                Transaction.WaitCheck();
            }
        }
        public async ValueTask SettleAsync(TimeSpan duration,CancellationToken cancellationToken=default){using var timerCts=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);var delay=Task.Delay(duration,timerCts.Token);try{while(true){cancellationToken.ThrowIfCancellationRequested();Transaction.WaitCheck();Task changed;lock(Transaction.Board.Gate){changed=Transaction.Board.Changed.Task;}Transaction.WaitCheck();if(delay.IsCompleted){await delay.ConfigureAwait(false);return;}await Task.WhenAny(delay,changed).WaitAsync(cancellationToken).ConfigureAwait(false);}}finally{timerCts.Cancel();}}
        public void Fail(){lock(Transaction.Gate){Transaction.Failed=true;Transaction.Completed=false;}}
        public void Complete(){if(Volatile.Read(ref _disposed)!=0)throw Error(DriverErrorKind.DriverContractViolation,"Lease disposed");Transaction.Complete();}
        public void Dispose(){if(Interlocked.Exchange(ref _disposed,1)==0)Transaction.RequestRelease();}
    }
    internal sealed class Reservation:IDisposable {
        private readonly BoardState _board;private readonly BusDeviceAddress _device;private int _released;
        internal Reservation(BoardState board,BusDeviceAddress device){_board=board;_device=device;lock(board.Gate)if(!board.Sessions.Add(device))throw Error(DriverErrorKind.InvalidArgument,"Physical device already has opened coordinated session");}
        public void Dispose(){if(Interlocked.Exchange(ref _released,1)==0)lock(_board.Gate)_board.Sessions.Remove(_device);}
    }
    private static bool OwnsActiveBoard(BoardState board){for(var context=Current.Value;context is not null;context=context.Previous)if(context.Transaction.Board==board&&board.ActiveOwner==context.Transaction.Id)return true;return false;}
    private static Lease? Attempt(BoardState b,BusDeviceAddress device,bool recovery,ulong generation,ulong ticket)
    {
        if(CallbackBoard.Value==b||OwnsActiveBoard(b))throw Error(DriverErrorKind.DriverContractViolation,"Interface-clear callback reentered bus");
        if(generation!=b.Generation)throw Error(DriverErrorKind.CancelledBeforeDispatch,"Bus request cancelled before native dispatch");
        if(b.Failed||!recovery&&b.Poison.GetValueOrDefault(device))throw Poisoned();
        if(b.Active||b.Fenced||b.Queue.First?.Value!=ticket)return null;
        b.Queue.RemoveFirst();b.Active=true;b.ActiveOwner=ticket;return new(new(b,device,generation,recovery,ticket));
    }
    internal static Lease Acquire(BoardState b,BusDeviceAddress device,bool recovery)
    {
        ulong ticket,generation;lock(b.Gate){ticket=b.NextTicket;b.NextTicket=checked(b.NextTicket+1);generation=b.Generation;b.Queue.AddLast(ticket);}
        try{lock(b.Gate)while(true){InvocationCancellation.Check(false);if(Attempt(b,device,recovery,generation,ticket)is{} lease)return lease;Monitor.Wait(b.Gate,2);}}
        finally{lock(b.Gate)b.Queue.Remove(ticket);b.Notify();}
    }
    internal static async ValueTask<Lease> AcquireAsync(BoardState b,BusDeviceAddress device,bool recovery,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();ulong ticket,generation;lock(b.Gate){ticket=b.NextTicket;b.NextTicket=checked(b.NextTicket+1);generation=b.Generation;b.Queue.AddLast(ticket);}
        try{while(true){ct.ThrowIfCancellationRequested();Task changed;lock(b.Gate){if(Attempt(b,device,recovery,generation,ticket)is{} lease)return lease;changed=b.Changed.Task;}await changed.WaitAsync(ct).ConfigureAwait(false);}}
        finally{lock(b.Gate)b.Queue.Remove(ticket);b.Notify();}
    }
    internal static ITransactionLease Attach(Lease lease,SessionSlot slot)
    {
        lock(slot.Gate){if(slot.Active is not null){lease.Dispose();throw Error(DriverErrorKind.DriverContractViolation,"Nested transaction on message session");}if(slot.Closed){lease.Dispose();throw Error(DriverErrorKind.SessionClosed,"Message session closed");}slot.Active=lease.Transaction;lease.Transaction.Slot=slot;}return lease;
    }
    internal static void CheckOpen(SessionSlot slot){lock(slot.Gate){if(slot.Closed)throw Error(DriverErrorKind.SessionClosed,"Message session closed");if(slot.Active is not null)throw Error(DriverErrorKind.DriverContractViolation,"Nested transaction on message session");}}
    internal static FrozenDictionary<(string,string),BusBinding> Routes(IEnumerable<BusBinding> bindings,BusCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(bindings);var copy=bindings.Take(4097).ToArray();
        if(copy.Length is 0 or >4096)throw Error(DriverErrorKind.InvalidArgument,"1..4096 resolved bindings required");
        var result=new Dictionary<(string,string),BusBinding>();
        foreach(var item in copy){if(item is null||item.Endpoint is null||string.IsNullOrWhiteSpace(item.Endpoint.Scheme)||!item.Endpoint.Scheme.All(char.IsAscii)||string.IsNullOrEmpty(item.Endpoint.Address)||item.Device.Primary>30||item.Device.Secondary>30)throw Error(DriverErrorKind.InvalidArgument,"Invalid resolved binding");coordinator.Board(item.Bus);if(!result.TryAdd(Key(item.Endpoint),item))throw Error(DriverErrorKind.InvalidArgument,"Duplicate endpoint binding");}return result.ToFrozenDictionary();
    }
    internal static (string,string) Key(Endpoint endpoint)=>(endpoint.Scheme.Trim().ToLowerInvariant(),endpoint.Address);
}
public sealed class CoordinatedConnector:IScpiConnector
{
    private readonly IScpiConnector _source;private readonly BusCoordinator _coordinator;private readonly FrozenDictionary<(string,string),BusBinding> _routes;
    public CoordinatedConnector(IScpiConnector source,BusCoordinator coordinator,IEnumerable<BusBinding> bindings){ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(coordinator);_source=source;_coordinator=coordinator;_routes=BusCoordinator.Routes(bindings,coordinator);}
    public IMessageIo Open(DriverOpenContext context){if(!_routes.TryGetValue(BusCoordinator.Key(context.Candidate.Endpoint),out var b))throw BusCoordinator.Error(DriverErrorKind.InvalidArgument,"Unresolved bus endpoint");var board=_coordinator.Board(b.Bus);var reservation=new BusCoordinator.Reservation(board,b.Device);try{return new Io(_source.Open(context),board,b.Device,reservation);}catch{reservation.Dispose();throw;}}
    private sealed class Io(IMessageIo inner,BusCoordinator.BoardState board,BusDeviceAddress device,BusCoordinator.Reservation reservation):IMessageIo
    {
        private readonly BusCoordinator.SessionSlot _slot=new();
        public MessageCapabilities Capabilities=>inner.Capabilities with{ExclusiveSession=true};
        public ITransactionLease BeginTransaction(bool recovery=false){BusCoordinator.CheckOpen(_slot);return BusCoordinator.Attach(BusCoordinator.Acquire(board,device,recovery),_slot);}
        public void Write(string message){using var call=_slot.Current().Start();inner.Write(message);call.Success();}
        public string Query(string message){using var call=_slot.Current().Start();var body=inner.Query(message);call.Success();return body;}
        public string QueryBounded(string message,int maxBytes){using var call=_slot.Current().Start();var body=inner.QueryBounded(message,maxBytes);call.Success();return body;}
        public byte[] QueryBytes(string message,int maxBytes){using var call=_slot.Current().Start();var body=inner.QueryBytes(message,maxBytes);call.Success();return body;}
        public byte ReadStatusByte(TimeSpan remaining){using var call=_slot.Current().Start();var value=inner.ReadStatusByte(remaining);call.Success();return value;}
        public void DeviceClear(){using var call=_slot.Current().Start(true);inner.DeviceClear();call.Success(true);}
        public void Recover(){using var call=_slot.Current().Start(true);inner.Recover();call.Success(true);}
        public void Dispose()=>Release(true);
        public void Release(bool closeResource){lock(_slot.Gate){if(_slot.Closed)return;if(_slot.Active is not null)throw BusCoordinator.Error(DriverErrorKind.SessionClosing,"Native message operation still active");try{inner.Release(closeResource);}catch{lock(board.Gate)board.Poison[device]=true;throw;}finally{_slot.Closed=true;reservation.Dispose();}}}

    }
}
public sealed class CoordinatedAsyncConnector:IAsyncScpiConnector
{
    private readonly IAsyncScpiConnector _source;private readonly BusCoordinator _coordinator;private readonly FrozenDictionary<(string,string),BusBinding> _routes;
    public CoordinatedAsyncConnector(IAsyncScpiConnector source,BusCoordinator coordinator,IEnumerable<BusBinding> bindings){ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(coordinator);_source=source;_coordinator=coordinator;_routes=BusCoordinator.Routes(bindings,coordinator);}
    public async ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context,CancellationToken cancellationToken=default){if(!_routes.TryGetValue(BusCoordinator.Key(context.Candidate.Endpoint),out var b))throw BusCoordinator.Error(DriverErrorKind.InvalidArgument,"Unresolved bus endpoint");var board=_coordinator.Board(b.Bus);var reservation=new BusCoordinator.Reservation(board,b.Device);try{return new Io(await _source.OpenAsync(context,cancellationToken).ConfigureAwait(false),board,b.Device,reservation);}catch{reservation.Dispose();throw;}}
    private sealed class Io(IAsyncMessageIo inner,BusCoordinator.BoardState board,BusDeviceAddress device,BusCoordinator.Reservation reservation):IAsyncMessageIo
    {
        private readonly BusCoordinator.SessionSlot _slot=new();public MessageCapabilities Capabilities=>inner.Capabilities with{ExclusiveSession=true};
        public async ValueTask<ITransactionLease?> BeginTransactionAsync(bool recovery=false,CancellationToken cancellationToken=default){BusCoordinator.CheckOpen(_slot);return BusCoordinator.Attach(await BusCoordinator.AcquireAsync(board,device,recovery,cancellationToken).ConfigureAwait(false),_slot);}
        public async ValueTask WriteAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start();await inner.WriteAsync(message,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success();}
        public async ValueTask<string> QueryAsync(string message,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start();var body=await inner.QueryAsync(message,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success();return body;}
        public async ValueTask<string> QueryBoundedAsync(string message,int maxBytes,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start();var body=await inner.QueryBoundedAsync(message,maxBytes,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success();return body;}
        public async ValueTask<byte[]> QueryBytesAsync(string message,int maxBytes,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start();var body=await inner.QueryBytesAsync(message,maxBytes,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success();return body;}
        public async ValueTask<byte> ReadStatusByteAsync(TimeSpan remaining,CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start();var value=await inner.ReadStatusByteAsync(remaining,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success();return value;}
        public async ValueTask DeviceClearAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start(true);await inner.DeviceClearAsync(cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success(true);}
        public async ValueTask RecoverAsync(CancellationToken cancellationToken=default){cancellationToken.ThrowIfCancellationRequested();using var call=_slot.Current().Start(true);await inner.RecoverAsync(cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();call.Success(true);}
        public void Dispose()=>Release(true);
        public void Release(bool closeResource){lock(_slot.Gate){if(_slot.Closed)return;if(_slot.Active is not null)throw BusCoordinator.Error(DriverErrorKind.SessionClosing,"Native message operation still active");try{inner.Release(closeResource);}catch{lock(board.Gate)board.Poison[device]=true;throw;}finally{_slot.Closed=true;reservation.Dispose();}}}
    }
}
