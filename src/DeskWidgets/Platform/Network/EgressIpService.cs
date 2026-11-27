using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class EgressIpService : IDisposable
{
    private sealed record Sample(string? Ip, string? Network, int? RiskScore, string Status);
    private sealed record ProviderNetwork(string? Asn, string? Org, string? Isp);
    private sealed record ProviderLocation(string? Country, string? City);
    private sealed record ProviderRisk([property: JsonPropertyName("risk_score")] int? Score);
    private sealed record Details(string? Ip, ProviderNetwork? Isp, ProviderLocation? Location, ProviderRisk? Risk);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;
    private readonly TimeSpan interval;
    private readonly HashSet<WidgetWindow> subscribers = [];
    private readonly DispatcherTimer timer = new();
    private CancellationTokenSource? request;
    private bool pending;
    private bool disposed;
    private Sample? sample;
    private Sample? cachedDetails;
    private DateTimeOffset expires;

    internal int SubscriberCount => subscribers.Count;

    internal EgressIpService() : this(new HttpClient(new SocketsHttpHandler
    {
        // A node can change behind the same local proxy. A pooled tunnel could still use the old exit.
        PooledConnectionLifetime = TimeSpan.Zero,
        UseCookies = false
    })
    {
        BaseAddress = new Uri("https://api.ipquery.io/"),
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 64 * 1024
    }, TimeSpan.FromSeconds(30)) { }

    internal EgressIpService(HttpClient client, TimeSpan interval)
    {
        this.client = client;
        this.interval = interval;
        client.DefaultRequestHeaders.CacheControl = new() { NoCache = true, NoStore = true };
        timer.Tick += (_, _) => Check();
    }

    internal void Subscribe(WidgetWindow window)
    {
        if (disposed) return;
        bool added = subscribers.Add(window);
        // A reloaded WebView needs the current sample even if its window was already subscribed.
        window.PostTelemetry(new { type = "egressIp", sample = sample ?? new Sample(null, null, null, "正在检测出口…") });
        if (!added || subscribers.Count != 1) return;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        Check();
    }

    internal void Remove(WidgetWindow window)
    {
        if (subscribers.Remove(window) && subscribers.Count == 0) Stop();
    }

    private void OnNetworkChanged(object? sender, EventArgs args) =>
        timer.Dispatcher.BeginInvoke(() =>
        {
            if (subscribers.Count == 0) return;
            if (request != null) pending = true;
            else Schedule(TimeSpan.FromMilliseconds(500));
        });

    private void Schedule(TimeSpan delay)
    {
        timer.Stop();
        timer.Interval = delay;
        timer.Start();
    }

    private void Check()
    {
        timer.Stop();
        if (request != null || subscribers.Count == 0) return;
        request = new CancellationTokenSource();
        _ = RefreshAsync(request);
    }

    private async Task RefreshAsync(CancellationTokenSource current)
    {
        var token = current.Token;
        string? ip = null;
        try
        {
            string text = (await client.GetStringAsync("?format=text", token)).Trim();
            if (!IPAddress.TryParse(text, out var address) || (!text.Contains('.') && !text.Contains(':')))
                throw new JsonException("Invalid exit address");
            token.ThrowIfCancellationRequested();
            ip = address.ToString();
            if (cachedDetails?.Ip == ip && DateTimeOffset.UtcNow < expires)
            {
                Publish(cachedDetails);
                return;
            }
            if (sample?.Ip != ip || sample.Network == null)
                Publish(new(ip, null, null, "正在查询归属和评分"));

            var json = await client.GetStringAsync($"/{ip}?format=json", token);
            token.ThrowIfCancellationRequested();
            var details = JsonSerializer.Deserialize<Details>(json, Json);
            if (details == null || !IPAddress.TryParse(details.Ip, out var reported) || !address.Equals(reported))
                throw new JsonException("Details returned for a different exit address");
            var network = details.Isp;
            var labels = new[] { string.IsNullOrWhiteSpace(network?.Org) ? network?.Isp : network.Org,
                network?.Asn, details.Location?.Country, details.Location?.City };
            string description = string.Join(" · ", labels.Where(label => !string.IsNullOrWhiteSpace(label)).Distinct());
            int? score = details.Risk?.Score is >= 0 and <= 100 ? details.Risk.Score : null;
            bool complete = description.Length > 0 && score.HasValue;
            cachedDetails = new(ip, description.Length == 0 ? null : description, score,
                complete ? "自动检测中" : "数据源仅返回部分信息");
            expires = DateTimeOffset.UtcNow.AddMinutes(complete ? 360 : 5);
            Publish(cachedDetails);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                Publish(new(ip, null, null, ip == null ? "出口检测失败，稍后重试" : "归属和评分查询失败，稍后重试"));
        }
        finally
        {
            if (request == current)
            {
                request = null;
                Schedule(pending ? TimeSpan.FromMilliseconds(500) : interval);
                pending = false;
            }
            current.Dispose();
        }
    }

    private void Publish(Sample next)
    {
        if (sample == next) return;
        sample = next;
        foreach (var window in subscribers) window.PostTelemetry(new { type = "egressIp", sample });
    }

    private void Stop()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        timer.Stop();
        var current = request;
        request = null;
        current?.Cancel();
        pending = false;
        sample = null;
    }

    public void Dispose()
    {
        disposed = true;
        subscribers.Clear();
        Stop();
        client.Dispose();
    }
}
