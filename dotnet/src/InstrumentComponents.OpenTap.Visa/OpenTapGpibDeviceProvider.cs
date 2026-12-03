using System.Collections.Frozen;
using InstrumentComponents.Drivers;
using InstrumentComponents.Runtime;
using InstrumentComponents.Scpi;
using InstrumentComponents.Visa;
using Ivi.Visa;

namespace InstrumentComponents.OpenTap.Visa;

/// <summary>Frozen host commissioning and framing for one physical endpoint.</summary>
public sealed record OpenTapGpibEndpoint(BusBinding Binding, DeviceIdentity Identity,
    int MaxBodyBytes = 65536, string Terminator = "\n", TextTermination TextTermination = TextTermination.LineFeed,
    OpenTapDevicePresentation? Presentation = null);

public enum OpenTapBusAction { CancelGeneration, AbortWithInterfaceClear }

/// <summary>Optional EOI/status/SDC-aware provider. Share the same coordinator across
/// provider instances and register its physical boards at the owning composition root.
/// The caller supplies external factories and uniquely owned IVI sessions; no probes,
/// interface clear, reset, driver packages or commercial provider are inferred.</summary>
public sealed class OpenTapGpibDeviceProvider : IOpenTapDeviceProvider, IOpenTapPresentationProvider
{
    private readonly Func<IScpiConnector, IEnumerable<IDriverFactory>> _factories;
    private readonly Func<string, TimeSpan, IGpibSession> _open;
    private readonly BusCoordinator _coordinator;
    private readonly FrozenDictionary<string, OpenTapGpibEndpoint> _endpoints;
    private readonly FrozenSet<BusKey> _buses;
    private readonly Func<BusKey, OpenTapBusAction, bool>? _authorize;
    /// <summary>Compatibility overload: the allocating delegate owns its acquisition timeout policy.</summary>
    public OpenTapGpibDeviceProvider(Func<IScpiConnector, IEnumerable<IDriverFactory>> factories,
        Func<string, IGpibSession> open, BusCoordinator coordinator, IEnumerable<OpenTapGpibEndpoint> endpoints,
        Func<BusKey, OpenTapBusAction, bool>? authorizeBoardAction = null)
        : this(factories, WithTimeout(open), coordinator, endpoints, authorizeBoardAction) { }
    /// <summary>The host receives the requested timeout for session acquisition as well as message policy.
    /// Blocking native allocation remains the host's responsibility; it cannot be forcibly preempted.</summary>
    public OpenTapGpibDeviceProvider(Func<IScpiConnector, IEnumerable<IDriverFactory>> factories,
        Func<string, TimeSpan, IGpibSession> open, BusCoordinator coordinator, IEnumerable<OpenTapGpibEndpoint> endpoints,
        Func<BusKey, OpenTapBusAction, bool>? authorizeBoardAction = null)
    {
        ArgumentNullException.ThrowIfNull(factories); ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(coordinator); ArgumentNullException.ThrowIfNull(endpoints);
        var copy = endpoints.Take(4097).ToArray();
        if (copy.Length is 0 or >4096 || copy.Any(e => e is null || e.Binding is null || e.Binding.Endpoint is null
            || e.Identity is null || string.IsNullOrWhiteSpace(e.Binding.Endpoint.Address))
            || copy.Select(e => e.Binding.Endpoint.Address).Distinct(StringComparer.Ordinal).Count() != copy.Length)
            throw Invalid("Supply 1..4096 distinct commissioned endpoint addresses.");
        // These constructors validate policy and physical routes without opening a session.
        foreach (var endpoint in copy)
            _ = new GpibMessageConnector(address => open(address, TimeSpan.FromSeconds(1)), coordinator, [endpoint.Binding], TimeSpan.FromSeconds(1),
                endpoint.MaxBodyBytes, endpoint.Terminator, endpoint.TextTermination);
        _factories = factories; _open = open; _coordinator = coordinator; _authorize = authorizeBoardAction;
        _endpoints = copy.ToFrozenDictionary(e => e.Binding.Endpoint.Address, StringComparer.Ordinal);
        _buses = copy.Select(e => e.Binding.Bus).ToFrozenSet();
    }
    public DeviceHandle Open(string address, TimeSpan timeout, DriverSelection selection)
    {
        var endpoint = Endpoint(address);
        var connector = new GpibMessageConnector(resource => _open(resource, timeout), _coordinator, [endpoint.Binding], timeout,
            endpoint.MaxBodyBytes, endpoint.Terminator, endpoint.TextTermination);
        var registry = new DriverRegistry(_factories(connector));
        // Selection and operation envelope admission precede connector/native acquisition.
        return registry.Open(new(endpoint.Binding.Endpoint, endpoint.Identity), selection);
    }
    /// <summary>Unknown or partially edited addresses have no commissioned metadata; Open still refuses them.</summary>
    public OpenTapDevicePresentation Describe(string address, DriverSelection selection) =>
        address is not null && _endpoints.TryGetValue(address, out var endpoint)
            ? endpoint.Presentation ?? new OpenTapDevicePresentation() : new OpenTapDevicePresentation();
    /// <summary>Only this provider's commissioned endpoints, not a complete inventory of a shared board.</summary>
    public IReadOnlyList<string> KnownEndpoints(BusKey bus)
    {
        RequireBus(bus);
        return Array.AsReadOnly(_endpoints.Values.Where(e => e.Binding.Bus == bus).Select(e => e.Binding.Endpoint.Address).Order(StringComparer.Ordinal).ToArray());
    }
    public BusSnapshot Snapshot(BusKey bus) { RequireBus(bus); return _coordinator.Snapshot(bus); }
    /// <summary>Explicit board-generation cancellation; does not fence new work or perform IFC/SDC.</summary>
    public void CancelBus(BusKey bus) { Authorize(bus, OpenTapBusAction.CancelGeneration); _coordinator.CancelBus(bus); }
    /// <summary>Explicit atomic fence/cancel/drain/IFC. Native IFC is not forcibly preemptible.</summary>
    public Task AbortBusAsync(BusKey bus, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Authorize(bus, OpenTapBusAction.AbortWithInterfaceClear);
        return _coordinator.AbortBusAsync(bus, timeout, cancellationToken);
    }
    private static Func<string, TimeSpan, IGpibSession> WithTimeout(Func<string, IGpibSession> open)
    { ArgumentNullException.ThrowIfNull(open); return (address, _) => open(address); }
    private void Authorize(BusKey bus, OpenTapBusAction action)
    {
        RequireBus(bus);
        if (_authorize?.Invoke(bus, action) != true)
            throw new DriverException(DriverErrorKind.UnsupportedOperation, "The host has not authorized this board-wide action.");
    }
    private void RequireBus(BusKey bus) { if (bus is null || !_buses.Contains(bus)) throw Invalid("Board is outside this provider's frozen commissioning."); }
    private OpenTapGpibEndpoint Endpoint(string address) => address is not null && _endpoints.TryGetValue(address, out var endpoint)
        ? endpoint : throw Invalid("Endpoint is not in the host's frozen GPIB commissioning.");
    private static DriverException Invalid(string message) => new(DriverErrorKind.InvalidArgument, message);
}
