using System.Collections.Frozen;
using InstrumentComponents.Drivers;

namespace InstrumentComponents.OpenTap;

/// <summary>A host-declared logical route description, never a command or observed inventory.</summary>
public sealed record OpenTapRoutePresentation(uint LogicalChannel, string Destination);

/// <summary>Immutable passive commissioning descriptions. No discovery or device query is performed.</summary>
public sealed class OpenTapDevicePresentation
{
    public IReadOnlyList<OpenTapRoutePresentation> Routes { get; }
    public IReadOnlyDictionary<string, string> HostClaims { get; }
    public OpenTapDevicePresentation(IEnumerable<OpenTapRoutePresentation>? routes = null,
        IEnumerable<KeyValuePair<string, string>>? hostClaims = null)
    {
        var copy = (routes ?? []).Take(4097).ToArray();
        var claims = (hostClaims ?? []).Take(65).ToArray();
        if (copy.Length > 4096 || copy.Any(r => r is null || r.LogicalChannel == 0 || string.IsNullOrWhiteSpace(r.Destination) || r.Destination.Length > 1024)
            || copy.Select(r => r.LogicalChannel).Distinct().Count() != copy.Length || claims.Length > 64
            || claims.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Key.Length > 128 || p.Value is null || p.Value.Length > 4096)
            || claims.Select(p => p.Key).Distinct(StringComparer.Ordinal).Count() != claims.Length)
            throw new DriverException(DriverErrorKind.InvalidArgument, "Invalid bounded host presentation data.");
        Routes = Array.AsReadOnly(copy);
        HostClaims = claims.ToFrozenDictionary(StringComparer.Ordinal);
    }
}

/// <summary>Optional host-only metadata; implementations must not open or query hardware.</summary>
public interface IOpenTapPresentationProvider
{
    OpenTapDevicePresentation Describe(string address, InstrumentComponents.Runtime.DriverSelection selection);
}
