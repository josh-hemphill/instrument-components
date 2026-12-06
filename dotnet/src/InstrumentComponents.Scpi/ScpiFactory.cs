using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using SenseMode = InstrumentComponents.Drivers.SenseMode;
namespace InstrumentComponents.Scpi;

/// <summary>Complete message bodies without terminators. Host owns framing and response bounds
/// before allocation. Failed/partial queries require explicit clean-boundary recovery.
/// Native cancellation must end all host access before returning. Dispose is resource-only.</summary>
public sealed record MessageCapabilities(int MaxBodyBytes=256,bool EndOfMessage=false,bool RawMessages=false,bool StatusByte=false,bool AddressedClear=false,bool BoundedQueries=false,bool ExclusiveSession=false) {
    public bool Supports(MessageCapabilities required) => MaxBodyBytes>=required.MaxBodyBytes && (required.MaxBodyBytes==0||MaxBodyBytes==required.MaxBodyBytes||BoundedQueries||required.RawMessages) && (!required.ExclusiveSession||ExclusiveSession) && (!required.BoundedQueries||BoundedQueries) && (!required.EndOfMessage||EndOfMessage) && (!required.RawMessages||RawMessages) && (!required.StatusByte||StatusByte) && (!required.AddressedClear||AddressedClear);
}
/// <summary>Dispose releases untouched admission safely. Complete proves a successful transaction; Fail rejects a dispatched result.</summary>
public interface ITransactionLease : IDisposable { void Complete(); void Fail() { } IDisposable? Enter() => null;
    void Settle(TimeSpan duration) => Thread.Sleep(duration);
    ValueTask SettleAsync(TimeSpan duration,CancellationToken cancellationToken=default) => new(Task.Delay(duration,cancellationToken));
}
public interface IMessageIo : IDisposable
{
    void Release(bool closeResource) {if(closeResource)Dispose();}
    MessageCapabilities Capabilities => new();
    ITransactionLease? BeginTransaction(bool recovery=false) => null;
    string QueryBounded(string message,int maxBytes) {
        if(maxBytes<=0||Capabilities.MaxBodyBytes>maxBytes)throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host must implement per-query allocation bounds");
        var body=Query(message);if(body.Length>maxBytes)throw new DriverException(DriverErrorKind.Parse,"Response exceeds operation bound");return body;
    }
    byte[] QueryBytes(string message,int maxBytes) => throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks raw complete-message capability");
    byte ReadStatusByte(TimeSpan remaining) => throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks status-byte capability");
    void DeviceClear() => throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks addressed device clear");
    void Write(string message);
    string Query(string message);
    void Recover() => throw new DriverException(DriverErrorKind.SessionNeedsRecovery, "Host must resynchronize message boundary");
}
public interface IAsyncMessageIo : IDisposable
{
    void Release(bool closeResource) {if(closeResource)Dispose();}
    MessageCapabilities Capabilities => new();
    ValueTask<ITransactionLease?> BeginTransactionAsync(bool recovery=false,CancellationToken cancellationToken=default) { cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult<ITransactionLease?>(null); }
    async ValueTask<string> QueryBoundedAsync(string message,int maxBytes,CancellationToken cancellationToken=default) {
        if(maxBytes<=0||Capabilities.MaxBodyBytes>maxBytes)throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host must implement per-query allocation bounds");
        var body=await QueryAsync(message,cancellationToken).ConfigureAwait(false);if(body.Length>maxBytes)throw new DriverException(DriverErrorKind.Parse,"Response exceeds operation bound");return body;
    }
    ValueTask<byte[]> QueryBytesAsync(string message,int maxBytes,CancellationToken cancellationToken=default) => ValueTask.FromException<byte[]>(new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks raw complete-message capability"));
    ValueTask<byte> ReadStatusByteAsync(TimeSpan remaining,CancellationToken cancellationToken=default) => ValueTask.FromException<byte>(new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks status-byte capability"));
    ValueTask DeviceClearAsync(CancellationToken cancellationToken=default) => ValueTask.FromException(new DriverException(DriverErrorKind.UnsupportedOperation,"Host lacks addressed device clear"));
    ValueTask WriteAsync(string message, CancellationToken cancellationToken = default);
    ValueTask<string> QueryAsync(string message, CancellationToken cancellationToken = default);
    ValueTask RecoverAsync(CancellationToken cancellationToken = default) => ValueTask.FromException(new DriverException(DriverErrorKind.SessionNeedsRecovery, "Host must resynchronize message boundary"));
}
public interface IScpiConnector { IMessageIo Open(DriverOpenContext context); }
public interface IAsyncScpiConnector { ValueTask<IAsyncMessageIo> OpenAsync(DriverOpenContext context, CancellationToken cancellationToken = default); }
/// <summary>IEEE Std 488.2 common commands. Nothing sends these implicitly.</summary>
public static class Ieee4882 { public const string Identity = "*IDN?", Reset = "*RST", Completion = "*OPC?", Trigger = "*TRG"; }
internal sealed class EndpointProfiles
{
    private readonly ScpiProfile _default;
    private readonly FrozenDictionary<(string Scheme,string Address),ScpiProfile> _routes;
    public IReadOnlySet<Operation> Operations {get;}
    private static (string,string) Key(Endpoint e)=>(string.Concat(e.Scheme.Trim().Select(c=>c is >= 'A' and <= 'Z'?(char)(c+32):c)),e.Address);
    public EndpointProfiles(ScpiProfile profile,IEnumerable<KeyValuePair<Endpoint,ScpiProfile>>? endpoints)
    {
        _default=profile;var routes=new Dictionary<(string,string),ScpiProfile>();
        foreach(var (endpoint,value) in endpoints ?? []){
            if(routes.Count>=4096 || string.IsNullOrWhiteSpace(endpoint.Scheme) || string.IsNullOrEmpty(endpoint.Address) || value.Id!=profile.Id || !routes.TryAdd(Key(endpoint),value))throw new DriverException(DriverErrorKind.DriverContractViolation,"Invalid, duplicate or noncanonical endpoint profile");
        }
        _routes=routes.ToFrozenDictionary();Operations=routes.Values.SelectMany(p=>p.Operations).Concat(profile.Operations).ToFrozenSet();
    }
    public ScpiProfile Select(DriverOpenContext context)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(context.Candidate); ArgumentNullException.ThrowIfNull(context.Candidate.Endpoint);
        if(string.IsNullOrWhiteSpace(context.Candidate.Endpoint.Scheme)||context.Candidate.Endpoint.Scheme.Any(c=>!char.IsAscii(c))||string.IsNullOrWhiteSpace(context.Candidate.Endpoint.Address))throw new DriverException(DriverErrorKind.InvalidArgument,"Nonempty ASCII scheme and resource address required.");
        if(!Enum.IsDefined(context.Ownership))throw new DriverException(DriverErrorKind.InvalidArgument,"Unknown connection ownership.");
        var profile=_routes.GetValueOrDefault(Key(context.Candidate.Endpoint),_default);
        if(context.RequiredOperations is {} required && !required.IsSubsetOf(profile.Operations))throw new DriverException(DriverErrorKind.UnsupportedOperation,"Required capability unavailable for this endpoint");
        return profile;
    }
}
public sealed class ScpiFactory : IDriverFactory, IScpiFactoryInspection
{
    private readonly EndpointProfiles _profiles;private readonly IScpiConnector _connector;private readonly IAsyncScpiConnector? _native;
    public DriverDescriptor Descriptor {get;}
    public IReadOnlySet<ExecutionMode> ExecutionModes {get;}
    public ScpiFactory(ScpiProfile profile,string scheme,IScpiConnector connector,IEnumerable<MatchRule>? rules=null,IAsyncScpiConnector? nativeConnector=null,IEnumerable<KeyValuePair<Endpoint,ScpiProfile>>? endpointProfiles=null)
    {
        _profiles=new(profile,endpointProfiles);_connector=connector;_native=nativeConnector;
        ExecutionModes=(nativeConnector is null?new[]{ExecutionMode.Sync,ExecutionMode.WorkerAsync}:new[]{ExecutionMode.Sync,ExecutionMode.WorkerAsync,ExecutionMode.NativeAsync}).ToFrozenSet();
        Descriptor=new(profile.Id,DriverContract.Major,rules ?? [new StandardScpiRule(scheme)],_profiles.Operations);
    }
    public async ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken cancellationToken=default)
    {
        if(_native is null)throw new DriverException(DriverErrorKind.UnsupportedExecutionMode,"Native connector not configured");
        var profile=_profiles.Select(context);cancellationToken.ThrowIfCancellationRequested();var io=await _native.OpenAsync(context,cancellationToken).ConfigureAwait(false);
        try{cancellationToken.ThrowIfCancellationRequested();return new AsyncScpiDevice(profile,io,context.Ownership);}catch{io.Release(context.Ownership==ConnectionOwnership.Owned);throw;}
    }
    public IReadOnlySet<Operation> InspectOperations(DriverOpenContext context, MessageCapabilities declared)
    {
        ArgumentNullException.ThrowIfNull(declared); ArgumentNullException.ThrowIfNull(context);
        if (!Enum.IsDefined(context.Ownership)) throw new DriverException(DriverErrorKind.InvalidArgument, "Unknown ownership.");
        var profile = _profiles.Select(context);
        if (declared.MaxBodyBytes is <= 0 or > 1000000)
            throw new DriverException(DriverErrorKind.UnsupportedOperation, "Host response bound outside static engine limit.");
        // Generic profiles have no per-operation transport predicate. Request-specific
        // validation remains at invocation; this is selected profile membership only.
        return MessageOperationInspection.Require(profile.Operations, context.RequiredOperations);
    }
    public IDeviceBackend Open(DriverOpenContext context){var profile=_profiles.Select(context);return new ScpiDevice(profile,_connector.Open(context),context.Ownership);}
    public NumericChannelInventory? InspectNumericChannels(DriverOpenContext context, MessageCapabilities declared)
    {
        _ = InspectOperations(context, declared);
        return _profiles.Select(context).ChannelIds is { } channels ? new(channels) : null;
    }
}
public sealed class AsyncScpiFactory : IDriverFactory, IScpiFactoryInspection
{
    public NumericChannelInventory? InspectNumericChannels(DriverOpenContext context, MessageCapabilities declared)
    {
        _ = InspectOperations(context, declared);
        return _profiles.Select(context).ChannelIds is { } channels ? new(channels) : null;
    }
    private readonly EndpointProfiles _profiles;private readonly IAsyncScpiConnector _connector;
    public DriverDescriptor Descriptor{get;}
    public IReadOnlySet<ExecutionMode> ExecutionModes=>new HashSet<ExecutionMode>{ExecutionMode.NativeAsync}.ToFrozenSet();
    public AsyncScpiFactory(ScpiProfile profile,string scheme,IAsyncScpiConnector connector,IEnumerable<MatchRule>? rules=null,IEnumerable<KeyValuePair<Endpoint,ScpiProfile>>? endpointProfiles=null)
    {_profiles=new(profile,endpointProfiles);_connector=connector;Descriptor=new(profile.Id,DriverContract.Major,rules ?? [new StandardScpiRule(scheme)],_profiles.Operations);}
    public IReadOnlySet<Operation> InspectOperations(DriverOpenContext context, MessageCapabilities declared)
    {
        ArgumentNullException.ThrowIfNull(declared); ArgumentNullException.ThrowIfNull(context);
        if (!Enum.IsDefined(context.Ownership)) throw new DriverException(DriverErrorKind.InvalidArgument, "Unknown ownership.");
        var profile = _profiles.Select(context);
        if (declared.MaxBodyBytes is <= 0 or > 1000000)
            throw new DriverException(DriverErrorKind.UnsupportedOperation, "Host response bound outside static engine limit.");
        // Generic profiles have no per-operation transport predicate. Request-specific
        // validation remains at invocation; this is selected profile membership only.
        return MessageOperationInspection.Require(profile.Operations, context.RequiredOperations);
    }
    public async ValueTask<IAsyncDeviceBackend> OpenNativeAsync(DriverOpenContext context,CancellationToken cancellationToken=default)
    {
        var profile=_profiles.Select(context);cancellationToken.ThrowIfCancellationRequested();var io=await _connector.OpenAsync(context,cancellationToken).ConfigureAwait(false);
        try{cancellationToken.ThrowIfCancellationRequested();return new AsyncScpiDevice(profile,io,context.Ownership);}catch{io.Release(context.Ownership==ConnectionOwnership.Owned);throw;}
    }
}
internal sealed class ScpiDevice(ScpiProfile profile, IMessageIo io, ConnectionOwnership ownership)
    : IDeviceBackend, ICatalogBackend, IDmmMeasurement, IPsuOutput, IRemoteSense, IDeviceReset, ISafeShutdown
{
    private readonly Engine _engine = new(profile);private readonly object _disposeGate=new(); private bool _closed;
    public IReadOnlySet<Operation> Operations => profile.Operations;
    ICatalogBackend IDeviceBackend.Catalog => this;
    IDmmMeasurement IDeviceBackend.Dmm => this;
    IPsuOutput IDeviceBackend.Psu => this;
    IRemoteSense IDeviceBackend.RemoteSense => this;
    IDeviceReset IDeviceBackend.Reset => this;
    ISafeShutdown IDeviceBackend.Shutdown => this;
    public CatalogReply Invoke(CatalogRequest request)
    {
        if (_closed) throw new DriverException(DriverErrorKind.SessionClosed, "SCPI resource closed");
        InvocationCancellation.Check(false);
        var dispatched=false;
        void CancelCheck(){try{InvocationCancellation.Check(dispatched);}catch{if(dispatched)_engine.Invalidate();throw;}}
        var prepared = _engine.Prepare(request);var bodyBound=io.Capabilities.MaxBodyBytes;if(bodyBound is <=0 or >1000000)throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host response bound outside static engine limit"); using var transaction = io.BeginTransaction(); using var invocation=transaction?.Enter(); string? value = null, preamble = null; var errors = new List<Exception>();
        foreach (var step in prepared.Steps)
        {
            CancelCheck();dispatched=true;
            try
            {
                if (step.Response == ResponseRole.Write) io.Write(step.Command);
                else { var body=io.QueryBounded(step.Command,bodyBound);CancelCheck();var response = ScpiNumbers.Checked(body); switch (step.Response) { case ResponseRole.Value: value = response; break; case ResponseRole.Preamble: preamble = response; break; case ResponseRole.Completion: ScpiNumbers.Completion(response); break; } }
            }
            catch (Exception failure) { _engine.Invalidate(); if (request.Operation != CatalogOperation.Shutdown || failure is DriverException {Kind:DriverErrorKind.Cancelled or DriverErrorKind.CancelledBeforeDispatch}) throw; errors.Add(failure); }
        }
        CancelCheck();
        if (errors.Count != 0) throw new DriverException(DriverErrorKind.Shutdown, "Output shutdown incomplete", new AggregateException(errors));
        try { var reply = _engine.Finish(request, prepared, value, preamble).OwnedCopy();reply.Validate(request);CancelCheck();transaction?.Complete();try{CancelCheck();}catch{transaction?.Fail();throw;}return reply; } catch { _engine.Invalidate(); throw; }
    }
    private static Measurement Measure(CatalogReply r) { var q = r.IntoQuantity(); return new(q.Value, q.Status); }
    public Measurement MeasureVoltageDc(double? range = null) => Measure(Invoke(new DmmMeasureVoltageDcRequest(range)));
    public void SetVoltage(uint channel, double volts) => Invoke(new DcPowerSupplySetVoltageRequest(channel, volts)).IntoUnit();
    public Measurement ReadVoltage(uint channel) => Measure(Invoke(new DcPowerSupplyReadVoltageRequest(channel)));
    public void OutputEnable(uint channel, bool enabled) => Invoke(new DcPowerSupplyOutputEnableRequest(channel, enabled)).IntoUnit();
    public void SetMode(uint channel, SenseMode mode) => Invoke(new DcPowerSupplySetSenseModeRequest(channel, mode switch { SenseMode.Internal => Drivers.Catalog.SenseMode.Internal, SenseMode.External => Drivers.Catalog.SenseMode.External, _ => throw ContractValidation.Invalid("Invalid sense mode") })).IntoUnit();
    public void Reset() => Invoke(new ResetRequest()).IntoUnit();
    public void Shutdown() => Invoke(new ShutdownRequest()).IntoUnit();
    public void Recover() { using var lease=io.BeginTransaction(true);using var invocation=lease?.Enter();_engine.Invalidate();io.Recover();InvocationCancellation.Check(true);lease?.Complete(); }
    public void Dispose() {lock(_disposeGate){if (_closed) return;io.Release(ownership == ConnectionOwnership.Owned);_closed=true;}}
}
internal sealed class AsyncScpiDevice(ScpiProfile profile, IAsyncMessageIo io, ConnectionOwnership ownership)
    : IAsyncDeviceBackend, IAsyncCatalogBackend, IAsyncDmmMeasurement, IAsyncPsuOutput, IAsyncRemoteSense, IAsyncReset, IAsyncSafeShutdown
{
    private readonly Engine _engine = new(profile);private readonly object _disposeGate=new(); private bool _closed;
    public IReadOnlySet<Operation> Operations => profile.Operations;
    IAsyncCatalogBackend IAsyncDeviceBackend.Catalog => this;
    IAsyncDmmMeasurement IAsyncDeviceBackend.Dmm => this;
    IAsyncPsuOutput IAsyncDeviceBackend.Psu => this;
    IAsyncRemoteSense IAsyncDeviceBackend.RemoteSense => this;
    IAsyncReset IAsyncDeviceBackend.Reset => this;
    IAsyncSafeShutdown IAsyncDeviceBackend.Shutdown => this;
    public async ValueTask<CatalogReply> InvokeAsync(CatalogRequest request, CancellationToken cancellationToken = default)
    {
        if (_closed) throw new DriverException(DriverErrorKind.SessionClosed, "SCPI resource closed");
        if(cancellationToken.IsCancellationRequested)throw new DriverException(DriverErrorKind.CancelledBeforeDispatch,"Cancelled before transaction admission");
        var prepared = _engine.Prepare(request);var bodyBound=io.Capabilities.MaxBodyBytes;if(bodyBound is <=0 or >1000000)throw new DriverException(DriverErrorKind.UnsupportedOperation,"Host response bound outside static engine limit"); ITransactionLease? admitted;try{admitted=await io.BeginTransactionAsync(false,cancellationToken).ConfigureAwait(false);}catch(OperationCanceledException) when(cancellationToken.IsCancellationRequested){throw new DriverException(DriverErrorKind.CancelledBeforeDispatch,"Cancelled while waiting for transaction admission");}using var transaction=admitted; using var invocation=transaction?.Enter(); string? value = null, preamble = null; var errors = new List<Exception>();
        var dispatched=false;
        foreach (var step in prepared.Steps)
        {
            if(!dispatched&&cancellationToken.IsCancellationRequested)throw new DriverException(DriverErrorKind.CancelledBeforeDispatch,"Cancelled before transaction I/O");
            cancellationToken.ThrowIfCancellationRequested();dispatched=true;
            try
            {
                if (step.Response == ResponseRole.Write) await io.WriteAsync(step.Command, cancellationToken).ConfigureAwait(false);
                else { var body=await io.QueryBoundedAsync(step.Command,bodyBound,cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();var response=ScpiNumbers.Checked(body); switch (step.Response) { case ResponseRole.Value: value = response; break; case ResponseRole.Preamble: preamble = response; break; case ResponseRole.Completion: ScpiNumbers.Completion(response); break; } }
            }
            catch (Exception failure) { _engine.Invalidate(); if (request.Operation != CatalogOperation.Shutdown || cancellationToken.IsCancellationRequested) throw; errors.Add(failure); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (errors.Count != 0) throw new DriverException(DriverErrorKind.Shutdown, "Output shutdown incomplete", new AggregateException(errors));
        try { var reply = _engine.Finish(request, prepared, value, preamble).OwnedCopy();reply.Validate(request);cancellationToken.ThrowIfCancellationRequested();transaction?.Complete();try{cancellationToken.ThrowIfCancellationRequested();}catch{transaction?.Fail();throw;}return reply; } catch { _engine.Invalidate(); throw; }
    }
    private static Measurement Measure(CatalogReply r) { var q = r.IntoQuantity(); return new(q.Value, q.Status); }
    public async ValueTask<Measurement> MeasureVoltageDcAsync(double? range = null, CancellationToken cancellationToken = default) => Measure(await InvokeAsync(new DmmMeasureVoltageDcRequest(range), cancellationToken).ConfigureAwait(false));
    public async ValueTask SetVoltageAsync(uint channel, double volts, CancellationToken cancellationToken = default) => (await InvokeAsync(new DcPowerSupplySetVoltageRequest(channel, volts), cancellationToken).ConfigureAwait(false)).IntoUnit();
    public async ValueTask<Measurement> ReadVoltageAsync(uint channel, CancellationToken cancellationToken = default) => Measure(await InvokeAsync(new DcPowerSupplyReadVoltageRequest(channel), cancellationToken).ConfigureAwait(false));
    public async ValueTask OutputEnableAsync(uint channel, bool enabled, CancellationToken cancellationToken = default) => (await InvokeAsync(new DcPowerSupplyOutputEnableRequest(channel, enabled), cancellationToken).ConfigureAwait(false)).IntoUnit();
    public async ValueTask SetModeAsync(uint channel, SenseMode mode, CancellationToken cancellationToken = default) => (await InvokeAsync(new DcPowerSupplySetSenseModeRequest(channel, mode switch { SenseMode.Internal => Drivers.Catalog.SenseMode.Internal, SenseMode.External => Drivers.Catalog.SenseMode.External, _ => throw ContractValidation.Invalid("Invalid sense mode") }), cancellationToken).ConfigureAwait(false)).IntoUnit();
    public async ValueTask ResetAsync(CancellationToken cancellationToken = default) => (await InvokeAsync(new ResetRequest(), cancellationToken).ConfigureAwait(false)).IntoUnit();
    public async ValueTask ShutdownAsync(CancellationToken cancellationToken = default) => (await InvokeAsync(new ShutdownRequest(), cancellationToken).ConfigureAwait(false)).IntoUnit();
    public async ValueTask RecoverAsync(CancellationToken cancellationToken = default) { using var lease=await io.BeginTransactionAsync(true,cancellationToken).ConfigureAwait(false);using var invocation=lease?.Enter();_engine.Invalidate();await io.RecoverAsync(cancellationToken).ConfigureAwait(false);cancellationToken.ThrowIfCancellationRequested();lease?.Complete(); }
    public void Dispose() {lock(_disposeGate){if (_closed) return;io.Release(ownership == ConnectionOwnership.Owned);_closed=true;}}
}
