using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.Runtime;

// Only an exception from the actual provider Invoke boundary can report a
// driver admission result. Capability access and post-return ownership/validation
// are separate contract boundaries in every mode.
internal static class CatalogInvocation
{
    internal static CatalogReply Invoke(IDeviceBackend backend, CatalogRequest request)
        => Invoke(Resolve(backend), request);

    internal static ICatalogBackend Resolve(IDeviceBackend backend)
    {
        try { return DeviceHandle.Capability(backend.Catalog); }
        catch (Exception failure) { throw Contract("Catalog capability accessor failed.", failure); }
    }

    internal static CatalogReply Invoke(ICatalogBackend catalog, CatalogRequest request)
    {
        var reply = catalog.Invoke(request);
        return Copy(reply, request);
    }
    internal static async ValueTask<CatalogReply> InvokeAsync(IAsyncDeviceBackend backend,
        CatalogRequest request, CancellationToken cancellationToken)
    {
        IAsyncCatalogBackend catalog;
        try { catalog = DeviceHandle.Capability(backend.Catalog); }
        catch (Exception failure) { throw Contract("Catalog capability accessor failed.", failure); }
        var reply = await catalog.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        return Copy(reply, request);
    }
    private static CatalogReply Copy(CatalogReply reply, CatalogRequest request)
    {
        try { var owned = reply.OwnedCopy(); owned.Validate(request); return owned; }
        catch (Exception failure) { throw Contract("Provider reply snapshot or validation failed.", failure); }
    }
    private static DriverException Contract(string message, Exception failure)
        => new(DriverErrorKind.DriverContractViolation, message, failure);
}
