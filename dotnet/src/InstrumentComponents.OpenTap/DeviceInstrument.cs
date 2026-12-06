using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using OpenTap;
using CatalogIdentity=InstrumentComponents.Drivers.Catalog.DeviceIdentity;
namespace InstrumentComponents.OpenTap;

/// <summary>Protocol-neutral OpenTAP resource. The host composes factories and frozen bindings.</summary>
public abstract class DeviceInstrument : Instrument
{
    public const int DefaultIoTimeoutMilliseconds=5000,MinIoTimeoutMilliseconds=100,MaxIoTimeoutMilliseconds=120000;
    private readonly object _lifecycleGate = new();
    private bool _changingLifecycle;
    private sealed record AttachedSettings(OpenTapHandleBinding Binding, string Address, string Driver);
    private AttachedSettings? _attachedSettings;
    private bool AttachedSettingsChanged(OpenTapHandleBinding binding, string address, string driver) => _attachedSettings is {} attached && ReferenceEquals(attached.Binding, binding) && (attached.Address != address || attached.Driver != driver);
    private void RequireAttachedSettings(string address, string driver) { if (_binding is {} binding && AttachedSettingsChanged(binding,address,driver)) throw new InvalidOperationException("Attached handle settings changed; replace the handle before commissioning or opening."); }
    private OpenTapHandleBinding? _binding; private bool _ownsHandle;
    private sealed record BoundPresentation(string Address, string Driver, OpenTapDevicePresentation Value);
    private BoundPresentation? _presentation;
    private void SetPresentation(OpenTapDevicePresentation value, string address, string driver) => Volatile.Write(ref _presentation, new(address, driver, value));
    [System.ComponentModel.Browsable(false)] public OpenTapDevicePresentation? Presentation
    {
        get {
            var binding = Volatile.Read(ref _binding);
            var address = VisaAddress; var driver = DriverId;
            if (binding is not null) return !IsConnected && AttachedSettingsChanged(binding,address,driver) ? null : binding.Presentation;
            var current = Volatile.Read(ref _presentation);
            if (current is not null && current.Address == address && current.Driver == driver) return current.Value;
            if (!string.IsNullOrWhiteSpace(address) && OpenTapDevices.Provider is IOpenTapPresentationProvider provider)
                return provider.Describe(address, new DriverSelection(DriverId: string.IsNullOrWhiteSpace(driver) ? null : driver));
            return null;
        }
    }
    [System.ComponentModel.Browsable(false)] public bool CapabilitiesKnown { get { var binding = Volatile.Read(ref _binding); return binding is not null && !binding.ClosingRequested; } }
    [System.ComponentModel.Browsable(false)] public string ExecutionMode => Volatile.Read(ref _binding)?.Mode ?? "Unbound";
    [System.ComponentModel.Browsable(false)] public string SelectedDriverId => Volatile.Read(ref _binding)?.DriverId ?? string.Empty;
    public bool SupportsOperation(CatalogOperation operation)
    {
        var binding = Volatile.Read(ref _binding);
        return Enum.IsDefined(operation) && binding is not null && !binding.ClosingRequested && binding.Operations.Contains(operation.Runtime());
    }
    public IReadOnlyList<CatalogOperation> GetSupportedOperations()
    {
        var binding = Volatile.Read(ref _binding);
        return binding is not null && !binding.ClosingRequested
            ? Array.AsReadOnly(Enum.GetValues<CatalogOperation>().Where(o => binding.Operations.Contains(o.Runtime())).ToArray())
            : Array.Empty<CatalogOperation>();
    }
    public void AttachPresentation(OpenTapDevicePresentation presentation)
    {
        ArgumentNullException.ThrowIfNull(presentation);
        ChangeLifecycle(() => { if (IsConnected) throw new InvalidOperationException("Attach commissioning presentation before Open."); var address=VisaAddress;var driver=DriverId;RequireAttachedSettings(address,driver); SetPresentation(presentation,address,driver); if (_binding is {} binding) binding.Presentation = presentation; });
    }
    public void RequireOperations(IEnumerable<CatalogOperation> operations)
    {
        var binding = Volatile.Read(ref _binding);
        foreach(var operation in operations)
            if(!Enum.IsDefined(operation) || binding is null || binding.ClosingRequested || !binding.Operations.Contains(operation.Runtime()))
                throw new DriverException(DriverErrorKind.UnsupportedOperation,"Selected device does not support "+operation);
    }
    // Active callbacks must refuse before waiting for a closer that is draining that call.
    private void ChangeLifecycle(Action change)
    {
        Volatile.Read(ref _binding)?.RejectActiveLifecycleChange();
        lock (_lifecycleGate)
        {
            if (_changingLifecycle) throw new DriverException(DriverErrorKind.DriverContractViolation, "Reentrant resource lifecycle change is not supported.");
            _changingLifecycle = true;
            try { change(); } finally { _changingLifecycle = false; }
        }
    }
    protected abstract string PrimaryKind { get; }
    [VisaAddress]
    [Display("Resource Address",Group:"Communication",Order:1)]
    public string VisaAddress { get; set; }=string.Empty;
    [Display("IO Timeout (ms)",Group:"Communication",Order:2,Description:"Applied by the host provider before opening.")]
    public int IoTimeoutMilliseconds { get; set; }=DefaultIoTimeoutMilliseconds;
    [Display("Driver ID",Group:"Communication",Order:3,Description:"Optional explicit driver selection; the host supplies the registered packages.")]
    public string DriverId { get; set; }=string.Empty;
    [EmbedProperties][Display("Identity",Order:10)]
    public DeviceIdentityFields IdentityFields { get; set; }=new();

    /// <summary>Attach before Open. A borrowed handle remains owned by the application.</summary>
    public void AttachDevice(DeviceHandle handle,bool ownsHandle=false)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ChangeLifecycle(() => {
            if(IsConnected)throw new InvalidOperationException("Close the resource before replacing its device handle.");
            Release();var presentation = Volatile.Read(ref _presentation);var address=VisaAddress;var driver=DriverId;
            _binding=OpenTapHandleBinding.From(handle);_ownsHandle=ownsHandle;_attachedSettings=new(_binding,address,driver);
            if(presentation is not null && presentation.Address == address && presentation.Driver == driver) _binding.Presentation=presentation.Value;
        });
    }
    /// <summary>Attach a genuine native async handle. Its real cancellation token is used; borrowed ownership is retained.</summary>
    public void AttachNativeDevice(NativeDeviceHandle handle,bool ownsHandle=false)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ChangeLifecycle(() => {
            if(IsConnected)throw new InvalidOperationException("Close the resource before replacing its device handle.");
            Release();var presentation = Volatile.Read(ref _presentation);var address=VisaAddress;var driver=DriverId;
            _binding=OpenTapHandleBinding.From(handle);_ownsHandle=ownsHandle;_attachedSettings=new(_binding,address,driver);
            if(presentation is not null && presentation.Address == address && presentation.Driver == driver) _binding.Presentation=presentation.Value;
        });
    }
    public override void Open() => ChangeLifecycle(OpenCore);
    private void OpenCore()
    {
        if(IsConnected)return;
        RequireAttachedSettings(VisaAddress,DriverId);
        try {
            if(_binding is null) {
                var address = VisaAddress; var driver = DriverId; var timeout = IoTimeoutMilliseconds;
                var provider=OpenTapDevices.Provider ?? throw new InvalidOperationException("Attach a device or register OpenTapDevices.Provider before Open.");
                if(string.IsNullOrWhiteSpace(address))throw new InvalidOperationException("Set Resource Address before using the host provider.");
                var selection=new DriverSelection(DriverId:string.IsNullOrWhiteSpace(driver)?null:driver);
                var declared=Volatile.Read(ref _presentation);
                var presentation=provider is IOpenTapPresentationProvider presentationProvider ? presentationProvider.Describe(address,selection)
                    : declared is not null && declared.Address==address && declared.Driver==driver ? declared.Value : null;
                _binding=OpenTapHandleBinding.From(provider.Open(address,TimeSpan.FromMilliseconds(Math.Clamp(timeout,MinIoTimeoutMilliseconds,MaxIoTimeoutMilliseconds)),selection));
                _binding.Presentation=presentation;
                _ownsHandle=true;
            }
            RequireKind(PrimaryKind,opening:true);base.Open();
        }
        catch(Exception failure) {
            try{Release();}catch(Exception cleanup){throw new AggregateException("Device open failed and cleanup also failed",failure,cleanup);}
            finally{_presentation=null;ClearIdentity();if(IsConnected)base.Close();}
            throw;
        }
    }
    public override void Close() => ChangeLifecycle(() =>
    {
        try { Release(); } finally { _presentation = null; ClearIdentity(); if(IsConnected)base.Close(); }
    });
    private void Release()
    {
        var binding = _binding;
        try { binding?.Release(_ownsHandle); }
        finally
        {
            // A failed disposal still retires this binding exactly once. A rejected
            // active-operation release has not started and must leave it attached.
            if (binding is not null && binding.ReleaseStarted && ReferenceEquals(_binding, binding))
            { _binding = null; _ownsHandle = false; _presentation = null; _attachedSettings = null; }
        }
    }
    private void ClearIdentity()=>IdentityFields=new();
    /// <summary>Existing synchronous extension seam; native bindings use RequireCatalogExecutor.</summary>
    protected DeviceHandle RequireHandle() => RequireBinding().SynchronousHandle ?? throw new DriverException(DriverErrorKind.UnsupportedExecutionMode,"This resource uses a native handle; use the catalog executor seam.");
    protected ICatalogExecutor RequireCatalogExecutor() => RequireBinding();
    private OpenTapHandleBinding RequireBinding()
    {
        var binding = Volatile.Read(ref _binding);
        return IsConnected && binding is not null ? binding : throw new InvalidOperationException("Instrument resource is not open.");
    }
    private ICatalogExecutor RequireKind(string kind,bool opening=false)
    {
        var handle=opening ? _binding ?? throw new InvalidOperationException("No device attached") : RequireBinding();
        if(handle.ClosingRequested)throw new DriverException(DriverErrorKind.SessionClosed,"Attached handle is closing or closed");
        if(!Enum.GetValues<CatalogOperation>().Any(o=>o.Describe().Kind==kind && handle.Operations.Contains(o.Runtime())))throw new DriverException(DriverErrorKind.UnsupportedOperation,"Device has no "+kind+" capabilities");
        return handle;
    }
    public Dmm AsDmm()=>new(RequireKind("Dmm"));
    public DcPowerSupply AsDcPowerSupply()=>new(RequireKind("DcPowerSupply"));
    public FunctionGenerator AsFunctionGenerator()=>new(RequireKind("FunctionGenerator"));
    public Oscilloscope AsOscilloscope()=>new(RequireKind("Oscilloscope"));
    public Drivers.Catalog.Switch AsSwitch()=>new(RequireKind("Switch"));
    public Counter AsCounter()=>new(RequireKind("Counter"));
    public PowerMeter AsPowerMeter()=>new(RequireKind("PowerMeter"));
    public SpectrumAnalyzer AsSpectrumAnalyzer()=>new(RequireKind("SpectrumAnalyzer"));
    public DataAcquisition AsDataAcquisition()=>new(RequireKind("DataAcquisition"));
    public RfSignalGenerator AsRfSignalGenerator()=>new(RequireKind("RfSignalGenerator"));
    public RfReceiver AsRfReceiver()=>new(RequireKind("RfReceiver"));
    public DigitalIo AsDigitalIo()=>new(RequireKind("DigitalIo"));
    /// <summary>Pin one target and preflight all capabilities for a multi-call step.
    /// Calls remain separate SDK operations; close makes later calls fail, never target a replacement.</summary>
    public ICatalogExecutor CaptureExecutor(IEnumerable<CatalogOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        Volatile.Read(ref _binding)?.RejectActiveLifecycleChange();
        OpenTapHandleBinding binding;
        lock (_lifecycleGate) binding=RequireBinding();
        // Arbitrary host iterators must never run while the lifecycle gate is held.
        foreach(var operation in operations)
            if(!Enum.IsDefined(operation)||binding.ClosingRequested||!binding.Operations.Contains(operation.Runtime()))
                throw new DriverException(DriverErrorKind.UnsupportedOperation,"Selected device does not support "+operation);
        return binding;
    }
    /// <summary>Capture immutable provenance from the same binding used for this request.</summary>
    public OpenTapExecutionResult ExecuteForResult(CatalogRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        OpenTapHandleBinding binding; OpenTapResultContext context;
        Volatile.Read(ref _binding)?.RejectActiveLifecycleChange();
        lock (_lifecycleGate) { binding = RequireBinding(); context = new(binding.DriverId, binding.Presentation, request, binding.Mode); }
        return new(binding.Invoke(request), context);
    }
    public CatalogReply Execute(CatalogRequest request) { ArgumentNullException.ThrowIfNull(request); return RequireBinding().Invoke(request); }
    public CatalogIdentity QueryIdentity()
    {
        OpenTapHandleBinding binding; DeviceIdentityFields fields;
        Volatile.Read(ref _binding)?.RejectActiveLifecycleChange();
        lock (_lifecycleGate) { binding=RequireBinding();fields=IdentityFields; }
        var identity=binding.Invoke(new QueryIdentityRequest()).IntoIdentity();
        // Close installs a new fields object. Never write the old device into it.
        fields.CopyFrom(identity);return identity;
    }
    public void Reset()=>RequireBinding().Invoke(new ResetRequest()).IntoUnit();
    public void Shutdown()=>RequireBinding().Invoke(new ShutdownRequest()).IntoUnit();
    public void ClearStatus()=>RequireBinding().Invoke(new ClearStatusRequest()).IntoUnit();
    public void DeviceClear()=>RequireBinding().Invoke(new DeviceClearRequest()).IntoUnit();
    public void Abort()=>RequireBinding().Invoke(new AbortRequest()).IntoUnit();
    public void AbortAndReset()=>RequireBinding().Invoke(new AbortAndResetRequest()).IntoUnit();
}
public sealed class DeviceIdentityFields
{
    [Display("Manufacturer",Order:1)]public string Manufacturer{get;set;}=string.Empty;
    [Display("Model",Order:2)]public string Model{get;set;}=string.Empty;
    [Display("Serial",Order:3)]public string Serial{get;set;}=string.Empty;
    [Display("Firmware",Order:4)]public string Firmware{get;set;}=string.Empty;
    public void CopyFrom(CatalogIdentity identity){Manufacturer=identity.Manufacturer;Model=identity.Model;Serial=identity.Serial;Firmware=identity.Revision;}
}

/// <summary>Immutable provenance from an actual dispatch or a completed owning workflow, never a hardware observation.</summary>
public sealed class OpenTapResultContext
{
    public string DriverId { get; }
    public OpenTapDevicePresentation? Presentation { get; }
    public CatalogRequest? Request { get; }
    public string ExecutionMode { get; }
    public InstrumentComponents.Workflows.BindingContext? Binding { get; }
    public Guid DispatchId { get; } = Guid.NewGuid();
    public Guid? WorkflowRecipeId { get; }
    internal OpenTapResultContext(string driverId, OpenTapDevicePresentation? presentation, CatalogRequest? request = null, string executionMode = "Unreported", InstrumentComponents.Workflows.BindingContext? binding = null, Guid? workflowRecipeId = null)
    { WorkflowRecipeId = workflowRecipeId; DriverId = driverId; Presentation = presentation; Request = request; ExecutionMode = executionMode; Binding = binding; }
}
public sealed record OpenTapExecutionResult(CatalogReply Reply, OpenTapResultContext Context);
