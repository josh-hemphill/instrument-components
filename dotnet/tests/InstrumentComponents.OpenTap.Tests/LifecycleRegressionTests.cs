using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;
using InstrumentComponents.Runtime;
using OpenTap;

namespace InstrumentComponents.OpenTap.Tests;

public sealed class LifecycleRegressionTests
{
    [Fact]
    public void FailedDisposalRetiresOnceAndPermitsExplicitFreshAttachment()
    {
        var failed = new OpaqueDevice { FailClose = true }; var resource = new DmmInstrument();
        resource.AttachDevice(failed.OpenHandle(), true); resource.Open();
        Assert.ThrowsAny<Exception>(() => resource.Close()); Assert.False(resource.IsConnected);
        Assert.False(resource.CapabilitiesKnown); resource.Close(); Assert.Equal(1, failed.Closes);
        var fresh = new OpaqueDevice(); resource.AttachDevice(fresh.OpenHandle(), true); resource.Open();
        Assert.Equal(1.25, resource.Dmm.Read().Value); resource.Close(); Assert.Equal(1, fresh.Closes);
    }
    [Fact]
    public async Task ConcurrentOpenAndCloseDuringProviderAcquisitionOwnExactlyOneHandle()
    {
        var prior = OpenTapDevices.Provider; using var provider = new BlockingProvider(); OpenTapDevices.Provider = provider;
        var resource = new DmmInstrument { VisaAddress = "opaque://A" };
        try
        {
            var first = Task.Run(resource.Open); await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = Task.Run(resource.Open); provider.Release.Set();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, provider.Opens); Assert.True(resource.IsConnected); resource.Close(); Assert.Equal(1, provider.Device.Closes);
            provider.Release.Reset(); provider.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            first = Task.Run(resource.Open); await provider.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var close = Task.Run(resource.Close); provider.Release.Set();
            await Task.WhenAll(first, close).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, provider.Opens); Assert.Equal(2, provider.Device.Closes); Assert.False(resource.IsConnected);
        }
        finally { provider.Release.Set(); resource.Close(); OpenTapDevices.Provider = prior; }
    }
    [Fact]
    public async Task PassiveQueriesRemainSafeDuringRepeatedCloseAndRebind()
    {
        var resource = new DmmInstrument(); var stop = new CancellationTokenSource();
        var reads = Task.Run(() => { while (!stop.IsCancellationRequested) { _ = resource.CapabilitiesKnown; _ = resource.SupportsOperation(CatalogOperation.DmmRead); _ = resource.GetSupportedOperations(); } });
        try { for (var i=0;i<200;i++) { resource.AttachDevice(new OpaqueDevice().OpenHandle(),true); resource.Open(); resource.Close(); } }
        finally { stop.Cancel(); await reads.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    [Fact]
    public void PresentationIsPassiveAddressScopedAndRetiredOnCloseAndReplacement()
    {
        var prior = OpenTapDevices.Provider; var provider = new PresentingProvider(); OpenTapDevices.Provider = provider;
        var resource = new DmmInstrument { VisaAddress = "A" };
        try
        {
            Assert.Equal("A", resource.Presentation!.HostClaims["endpoint"]); Assert.Equal(0,provider.Device.Opens);
            resource.VisaAddress="B"; Assert.Equal("B",resource.Presentation!.HostClaims["endpoint"]);
            resource.Open(); var result=resource.ExecuteForResult(new DmmReadRequest()); resource.Close();
            OpenTapDevices.Provider = null;
            resource.AttachDevice(new OpaqueDevice().OpenHandle(),true); resource.Open();
            Assert.Null(resource.Presentation); Assert.Equal("B",result.Context.Presentation!.HostClaims["endpoint"]); resource.Close();
            resource.AttachDevice(new OpaqueDevice().OpenHandle(),true);
            resource.AttachPresentation(new(hostClaims:new Dictionary<string,string>{{"endpoint","old"}}));
            resource.AttachDevice(new OpaqueDevice().OpenHandle(),true); Assert.Null(resource.Presentation); resource.Close();
        }
        finally { resource.Close();OpenTapDevices.Provider=prior; }
    }
    [Fact]
    public void FullRouteExpansionRetainsAllBoundedChannels()
    {
        Assert.Equal(1024,ChannelSelections.Preview("1-1024",full:true).Split(Environment.NewLine).Length);
        Assert.Contains("1024: physical route unreported",ChannelSelections.Preview("1-1024",full:true));
    }
    [Fact]
    public async Task ActiveBackendReentrantCloseRefusesBeforeWaitingForConcurrentDrain()
    {
        using var entered=new ManualResetEventSlim();using var finish=new ManualResetEventSlim();
        var factory=new ExtendedOperationOracleTests.ExpectedDevice(ExtendedOperationOracleTests.Cases().First().GetProperty("result"));
        var resource=new DmmInstrument();
        factory.Override=_=>{entered.Set();Assert.True(finish.Wait(TimeSpan.FromSeconds(5)));Assert.Equal(DriverErrorKind.DriverContractViolation,Assert.Throws<DriverException>(resource.Close).Kind);return new CatalogReply.Numeric(new(1,Unit.Volt));};
        var handle=new DriverRegistry([factory]).Open(new(new("opaque","fixture"),new("Example","Device")));
        resource.AttachDevice(handle,true);resource.Open();var call=Task.Run(()=>resource.Dmm.Read());Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        var close=Task.Run(resource.Close);
        try {Assert.True(SpinWait.SpinUntil(()=>!resource.CapabilitiesKnown,TimeSpan.FromSeconds(5)));finish.Set();await Task.WhenAll(call,close).WaitAsync(TimeSpan.FromSeconds(5));Assert.Equal(1,factory.Closes);Assert.False(resource.IsConnected);}
        finally {finish.Set();await call;await close;}
    }
    [Fact]
    public void ProviderCallbacksCannotMixAdmissionAndPresentationFromDifferentSettings()
    {
        var prior=OpenTapDevices.Provider;var resource=new DmmInstrument{VisaAddress="A",DriverId="original",IoTimeoutMilliseconds=1234};
        var provider=new EditingProvider(()=>{resource.VisaAddress="B";resource.DriverId="changed";resource.IoTimeoutMilliseconds=9999;});OpenTapDevices.Provider=provider;
        try {resource.Open();var result=resource.ExecuteForResult(new DmmReadRequest());Assert.Equal("A",provider.OpenedAddress);Assert.Equal("original",provider.Selection!.DriverId);Assert.Equal(TimeSpan.FromMilliseconds(1234),provider.Timeout);Assert.Equal("A",result.Context.Presentation!.HostClaims["endpoint"]);Assert.Equal("A",resource.Presentation!.HostClaims["endpoint"]);}
        finally{resource.Close();OpenTapDevices.Provider=prior;}
    }
    private sealed class EditingProvider(Action edit):IOpenTapDeviceProvider,IOpenTapPresentationProvider
    {
        internal string? OpenedAddress;internal DriverSelection? Selection;internal TimeSpan Timeout;
        public OpenTapDevicePresentation Describe(string address,DriverSelection selection){edit();return new(hostClaims:new Dictionary<string,string>{{"endpoint",address}});}
        public DeviceHandle Open(string address,TimeSpan timeout,DriverSelection selection){OpenedAddress=address;Selection=selection;Timeout=timeout;return new OpaqueDevice().OpenHandle();}
    }
    [Fact]
    public void DirectAttachmentSettingsCannotBeRecommissionedAsAnotherEndpoint()
    {
        var device=new OpaqueDevice();var resource=new DmmInstrument{VisaAddress="A",DriverId="driver-A"};
        resource.AttachDevice(device.OpenHandle(),true);resource.AttachPresentation(new(hostClaims:new Dictionary<string,string>{{"endpoint","A"}}));
        resource.VisaAddress="B";resource.DriverId="driver-B";Assert.Null(resource.Presentation);
        Assert.Throws<InvalidOperationException>(()=>resource.AttachPresentation(new(hostClaims:new Dictionary<string,string>{{"endpoint","B"}})));
        Assert.Throws<InvalidOperationException>(resource.Open);Assert.Empty(device.Calls);Assert.False(resource.IsConnected);
        resource.AttachDevice(new OpaqueDevice().OpenHandle(),true);resource.AttachPresentation(new(hostClaims:new Dictionary<string,string>{{"endpoint","B"}}));resource.Open();Assert.Equal("B",resource.ExecuteForResult(new DmmReadRequest()).Context.Presentation!.HostClaims["endpoint"]);resource.Close();Assert.Equal(1,device.Closes);
    }
    [Fact]
    public void IdentityCompletionUsesItsCapturedFieldsRatherThanAReplacement()
    {
        var resource=new DmmInstrument();var replacement=new DeviceIdentityFields();
        var factory=new ExtendedOperationOracleTests.ExpectedDevice(ExtendedOperationOracleTests.Cases().First().GetProperty("result"));
        factory.Override=_=>{resource.IdentityFields=replacement;return new CatalogReply.Identity(new("A","ModelA","SerialA","revA"));};
        var handle=new DriverRegistry([factory]).Open(new(new("opaque","fixture"),new("Example","Device")));resource.AttachDevice(handle,true);resource.Open();
        var original=resource.IdentityFields;var identity=resource.QueryIdentity();Assert.Equal("A",identity.Manufacturer);Assert.Same(replacement,resource.IdentityFields);Assert.Equal("",replacement.Manufacturer);Assert.Equal("A",original.Manufacturer);resource.Close();
    }
    [Fact]
    public void CapturedCompositeExecutorCannotResetAReplacementBinding()
    {
        var a=new OpaqueDevice();var b=new OpaqueDevice();var resource=new DmmInstrument();resource.AttachDevice(a.OpenHandle(),true);resource.Open();
        var executor=resource.CaptureExecutor([CatalogOperation.Shutdown,CatalogOperation.Reset]);executor.Invoke(new ShutdownRequest()).IntoUnit();resource.Close();
        resource.AttachDevice(b.OpenHandle(),true);resource.Open();Assert.Throws<DriverException>(()=>executor.Invoke(new ResetRequest()));Assert.Empty(b.Calls);Assert.IsType<ShutdownRequest>(Assert.Single(a.Calls));resource.Close();
        var limited=new OpaqueDevice();limited.Supported.Remove(Operation.CatalogReset);resource.AttachDevice(limited.OpenHandle(),true);resource.Open();Assert.Throws<DriverException>(()=>resource.CaptureExecutor([CatalogOperation.Shutdown,CatalogOperation.Reset]));Assert.Empty(limited.Calls);resource.Close();
    }
    [Fact]
    public void DeferredPreflightEnumerationCanCloseWithoutAResourceLockDeadlock()
    {
        var device=new OpaqueDevice();var resource=new DmmInstrument();resource.AttachDevice(device.OpenHandle(),true);resource.Open();
        IEnumerable<CatalogOperation> Deferred() { var close=Task.Run(resource.Close);Assert.True(close.Wait(TimeSpan.FromSeconds(5)));yield return CatalogOperation.Reset; }
        Assert.Throws<DriverException>(()=>resource.CaptureExecutor(Deferred()));Assert.False(resource.IsConnected);Assert.Equal(1,device.Closes);Assert.Empty(device.Calls);
    }
    private sealed class PresentingProvider : IOpenTapDeviceProvider, IOpenTapPresentationProvider
    {
        internal OpaqueDevice Device = new();
        public DeviceHandle Open(string address,TimeSpan timeout,DriverSelection selection)=>Device.OpenHandle();
        public OpenTapDevicePresentation Describe(string address,DriverSelection selection)=>new(hostClaims:new Dictionary<string,string>{{"endpoint",address}});
    }
    private sealed class BlockingProvider : IOpenTapDeviceProvider, IDisposable
    {
        internal readonly OpaqueDevice Device = new(); internal int Opens;
        internal TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ManualResetEventSlim Release = new();
        public DeviceHandle Open(string address,TimeSpan timeout,DriverSelection selection)
        { Interlocked.Increment(ref Opens);Entered.TrySetResult();Assert.True(Release.Wait(TimeSpan.FromSeconds(5)));return Device.OpenHandle(); }
        public void Dispose()=>Release.Dispose();
    }
}
