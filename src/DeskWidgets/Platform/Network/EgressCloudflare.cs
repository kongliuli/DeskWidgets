using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeskWidgets;

internal sealed record EgressTrace(string? Ip, string? Country, string? Colo, string? Warp, string? Status = null);
internal sealed record EgressRadar(string? Asn, string? Category, string? Status = null);

internal static class EgressCloudflare
{
    private sealed record RadarEnvelope(bool Success, RadarResult? Result);
    private sealed record RadarResult(RadarNetwork? Asn);
    private sealed record RadarNetwork(uint Asn, JsonElement Category);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<EgressTrace> TraceAsync(HttpClient client, CancellationToken cancellationToken)
    {
        string body = await client.GetStringAsync("https://www.cloudflare.com/cdn-cgi/trace", cancellationToken);
        using var reader = new StringReader(body);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            int separator = line.IndexOf('=');
            if (separator > 0) fields[line[..separator]] = line[(separator + 1)..].Trim();
        }

        string? ip = fields.GetValueOrDefault("ip");
        if (!IPAddress.TryParse(ip, out var address) || ip.Contains('%') || ip.StartsWith('[')
            || (address.AddressFamily == AddressFamily.InterNetwork && ip != address.ToString()))
            throw new JsonException("Cloudflare Trace returned an invalid IP address");

        string? country = LetterCode(fields.GetValueOrDefault("loc"), 2);
        string? colo = LetterCode(fields.GetValueOrDefault("colo"), 3);
        string? warp = fields.GetValueOrDefault("warp");
        return new(address.ToString(), country, colo, warp is "on" or "off" or "plus" ? warp : null);
    }

    private static string? LetterCode(string? value, int length) =>
        value?.Length == length && value.All(char.IsAsciiLetter) ? value.ToUpperInvariant() : null;

    internal static async Task<EgressRadar> RadarAsync(HttpClient client, string asn, string token, CancellationToken cancellationToken)
    {
        var number = asn.AsSpan();
        if (number.StartsWith("AS", StringComparison.OrdinalIgnoreCase)) number = number[2..];
        if (number.ContainsAnyExceptInRange('0', '9')
            || !uint.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out uint expected) || expected == 0)
            throw new JsonException("Invalid ASN for Cloudflare Radar");
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace) || token.Any(char.IsControl))
            throw new JsonException("Invalid Cloudflare Radar token format");

        string digits = expected.ToString(CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.cloudflare.com/client/v4/radar/entities/asns/{digits}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var envelope = JsonSerializer.Deserialize<RadarEnvelope>(body, Json);
        var network = envelope?.Result?.Asn;
        if (envelope?.Success != true || network?.Asn != expected)
            throw new JsonException("Cloudflare Radar did not return the requested ASN");
        string? category = network.Category.ValueKind switch
        {
            JsonValueKind.String => network.Category.GetString(),
            JsonValueKind.Null => null,
            _ => throw new JsonException("Cloudflare Radar returned an invalid AS category")
        };
        return new("AS" + digits, category switch
        {
            "ACCESS_ISP" => "接入或中转运营商",
            "HOSTING_CLOUD_CONTENT" => "托管、云或内容网络",
            "ORGANIZATION" => "组织网络",
            null => "未分类",
            _ => category
        });
    }
}
