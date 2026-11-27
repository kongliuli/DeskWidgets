using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeskWidgets;

internal sealed record EgressClassification(string? NetworkType, string? Signals, int? RiskScore, string? Status = null);
internal sealed record EgressNetwork(string? Network, string? Asn, EgressClassification Classification);

internal static class EgressIpSources
{
    internal static async Task<EgressNetwork> IpQueryAsync(HttpClient client, IPAddress address, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync($"/{address}?format=json", token));
        var root = document.RootElement;
        if (!IPAddress.TryParse(Text(root, "ip"), out var reported) || !address.Equals(reported))
            throw new JsonException("IPQuery returned a different exit address");

        var isp = Field(root, "isp");
        var location = Field(root, "location");
        var risk = Field(root, "risk");
        string? asn = Text(isp, "asn");
        var labels = new[] { Text(isp, "org") ?? Text(isp, "isp"), asn, Text(location, "country"), Text(location, "city") };
        string network = string.Join(" · ", labels.OfType<string>().Distinct());
        var classification = new EgressClassification(
            DescribeFlags(("机房 / 托管", Flag(risk, "is_datacenter")), ("移动网络", Flag(risk, "is_mobile"))),
            DescribeFlags(("VPN", Flag(risk, "is_vpn")), ("代理", Flag(risk, "is_proxy")), ("Tor", Flag(risk, "is_tor"))),
            Score(risk, "risk_score"));
        return new(network.Length == 0 ? null : network, asn, classification);
    }

    internal static async Task<EgressClassification> ProxyCheckAsync(HttpClient client, IPAddress address, CancellationToken token)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync($"https://proxycheck.io/v3/{address}", token));
        var root = document.RootElement;
        if (Text(root, "status") is not ("ok" or "warning"))
            throw new JsonException("proxycheck.io did not return a successful lookup");

        // The result key can spell the same IPv6 address in expanded or compressed form.
        foreach (var entry in root.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object || !IPAddress.TryParse(entry.Name, out var reported) || !address.Equals(reported))
                continue;

            string? type = Text(Field(entry.Value, "network"), "type") switch
            {
                "Residential" => "住宅宽带（Residential）",
                "Business" => "企业网络（Business）",
                "Wireless" => "无线网络（Wireless）",
                "Hosting" => "机房 / 托管（Hosting）",
                var other => other
            };
            var flags = Field(entry.Value, "detections");
            string? signals = DescribeFlags(("VPN", Flag(flags, "vpn")), ("代理", Flag(flags, "proxy")), ("Tor", Flag(flags, "tor")),
                ("托管", Positive(flags, "hosting")), ("匿名出口", Positive(flags, "anonymous")),
                ("受控主机", Positive(flags, "compromised")), ("爬虫", Positive(flags, "scraper")));
            return new(type, signals, Score(flags, "risk"));
        }
        throw new JsonException("proxycheck.io returned no result for this exit address");
    }

    private static JsonElement Field(JsonElement record, string key) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement record, string key) =>
        Field(record, key) is { ValueKind: JsonValueKind.String } field && field.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    private static int? Score(JsonElement record, string key) =>
        Field(record, key) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out int value) && value is >= 0 and <= 100 ? value : null;

    private static bool? Flag(JsonElement record, string key) => Field(record, key).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };

    private static bool? Positive(JsonElement record, string key) => Flag(record, key) == true ? true : null;

    private static string? DescribeFlags(params (string Name, bool? Match)[] flags)
    {
        var matched = flags.Where(flag => flag.Match == true).Select(flag => flag.Name);
        var unmatched = flags.Where(flag => flag.Match == false).Select(flag => flag.Name);
        var parts = new List<string>(2);
        string hits = string.Join("、", matched);
        string misses = string.Join("、", unmatched);
        if (hits.Length > 0) parts.Add("命中 " + hits);
        if (misses.Length > 0) parts.Add("未命中 " + misses);
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }
}
