using System.Linq;
namespace DeskWidgets;
internal static class WidgetKinds
{
    internal static string Family(string directory) => directory switch { "clock-beijing" or "clock-new-york" or "clock-los-angeles" => "world-clock", "weather" => "weather-card", _ => directory };
    internal static string ContentDirectory(string directory) => Family(directory) == "world-clock" ? "world-clock" : directory;
    internal static string DefaultZone(string directory) => directory switch { "clock-beijing" => "Asia/Shanghai", "clock-new-york" => "America/New_York", "clock-los-angeles" => "America/Los_Angeles", _ => "UTC" };
    internal static string Context(WidgetState state)
    {
        if (Family(state.WidgetName) == "world-clock") { string zone = state.TimeZone ?? DefaultZone(state.WidgetName); return WidgetZones.Entries.FirstOrDefault(item => item.Zone == zone).Name ?? zone; }
        if (Family(state.WidgetName) == "weather-card") return state.City?.Name ?? "南京";
        if (Family(state.WidgetName) == "google-quota") return QuotaFeedLabel(state.FeedId);
        return "";
    }
    internal static string QuotaFeedLabel(string? feedId) => (feedId ?? "google-pro-1").Trim().ToLowerInvariant() switch
    {
        "antigravity" => "Antigravity",
        "google-pro-1" => "Google Pro #1",
        "google-pro-2" => "Google Pro #2",
        "codex-pool" => "Codex · Grok 汇报",
        var other when !string.IsNullOrWhiteSpace(other) => other,
        _ => "Google Pro #1"
    };
}
