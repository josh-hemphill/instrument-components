using System.Globalization;
using InstrumentComponents.Drivers;
using InstrumentComponents.Drivers.Catalog;

namespace InstrumentComponents.OpenTap;

/// <summary>Bounded logical channel syntax: positive integers and inclusive a-b or a:b ranges.</summary>
public static class ChannelSelections
{
    public static ChannelSelection Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16384) throw Invalid();
        var channels = new List<uint>();
        foreach (var item in text.Split(','))
        {
            var token = item.Trim();
            var separator = token.IndexOfAny(['-', ':']);
            var first = Number(separator < 0 ? token : token[..separator].Trim());
            var last = separator < 0 ? first : Number(token[(separator + 1)..].Trim());
            if (last < first || (ulong)last - first + 1 > (ulong)(ChannelSelection.MaxChannels - channels.Count)) throw Invalid();
            for (ulong channel = first; channel <= last; channel++) channels.Add((uint)channel);
        }
        return new ChannelSelection(channels);
    }
    public static bool IsValid(string text) { try { Parse(text); return true; } catch (DriverException) { return false; } }
    public static string Preview(string text, OpenTapDevicePresentation? presentation = null, bool full = false)
    {
        try
        {
            var selection = Parse(text);
            var destinations = (presentation?.Routes ?? []).ToDictionary(r => r.LogicalChannel, r => r.Destination);
            var rows = selection.Channels.Take(full ? ChannelSelection.MaxChannels : 64).Select(c => destinations.TryGetValue(c, out var destination)
                ? $"{c}: {destination} (host declared)" : $"{c}: physical route unreported");
            return string.Join(Environment.NewLine, rows) + (!full && selection.Channels.Count > 64 ? Environment.NewLine + "… preview truncated" : "");
        }
        catch (DriverException) { return "Invalid logical channel selection"; }
    }
    private static uint Number(string token) => token.Length > 0 && token.All(char.IsAsciiDigit)
        && uint.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : throw Invalid();
    private static DriverException Invalid() => new(DriverErrorKind.InvalidArgument, "Use 1..1024 unique positive logical channels, for example 1,3-7. Physical s-prefixed addresses belong to host commissioning.");
}
