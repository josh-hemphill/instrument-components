using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Runtime;

// Only an exception from the actual provider Invoke boundary can report a
// driver admission result. Capability access and post-return ownership/validation
// are separate contract boundaries in every mode.
internal static class CatalogInvocation
{
    internal static CatalogReply Invoke(IDeviceBackend backend, CatalogRequest request)
    {
        using var shadow = CatalogInvocationFrame.ShadowSynchronous();
        return Invoke(Resolve(backend), request);
    }

    internal static ICatalogBackend Resolve(IDeviceBackend backend)
    {
        try { return DeviceHandle.Capability(backend.Catalog); }
        catch (Exception failure) { throw Contract("Catalog capability accessor failed.", failure); }
    }

    internal static CatalogReply Invoke(ICatalogBackend catalog, CatalogRequest request, CatalogInvocationFrame? frame = null)
    {
        CatalogReply reply;
        if (frame is null) reply = catalog.Invoke(request);
        else
        {
            using var provider = frame.EnterProvider();
            reply = catalog.Invoke(request);
        }
        return Copy(reply, request);
    }
    internal static DriverException ScopeCancelled()
        => new(DriverErrorKind.CancelledBeforeDispatch, "Scope operation cancelled before provider dispatch.");

    internal static async ValueTask<ScopeDispatch> InvokeAsync(IAsyncDeviceBackend backend,
        CatalogRequest request, CancellationToken cancellationToken, InvocationDeadline? scopeDeadline = null)
    {
        using var shadow = CatalogInvocationFrame.Shadow();
        ValueTask<CatalogReply> operation;
        using (CatalogInvocationFrame.ShadowSynchronous())
        {
            IAsyncCatalogBackend catalog;
            try { catalog = DeviceHandle.Capability(backend.Catalog); }
            catch (Exception failure) { throw Contract("Catalog capability accessor failed.", failure); }
            if (scopeDeadline?.ScopeRefusal(request, cancellationToken) is { } refusal) return refusal;
            operation = catalog.InvokeAsync(request, cancellationToken);
        }
        var reply = await ProviderAwait.Observe(operation);
        using var projection = CatalogInvocationFrame.ShadowSynchronous();
        return new ScopeDispatch(Copy(reply, request));
    }
    private static CatalogReply Copy(CatalogReply reply, CatalogRequest request)
    {
        try { var owned = reply.OwnedCopy(); owned.Validate(request); return owned; }
        catch (Exception failure) { throw Contract("Provider reply snapshot or validation failed.", failure); }
    }
    private static DriverException Contract(string message, Exception failure)
        => new(DriverErrorKind.DriverContractViolation, message, failure);
}
