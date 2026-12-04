using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class EgressIpService : IWidgetService
{
    private sealed record Sample(string? Ip, string? Network, int? RiskScore, string Status,
        EgressClassification? IpQuery = null, EgressClassification? ProxyCheck = null,
        EgressTrace? Cloudflare = null, EgressRadar? Radar = null);

    // Keep independent results when a node is revisited or one provider is temporarily down.
    private sealed class SourceCache<T>(Func<T, TimeSpan> lifetime, TimeSpan retry)
    {
        private readonly Dictionary<string, (T Value, DateTimeOffset Expires)> entries = [];

        public async Task<T> GetAsync(string key, Func<Task<T>> read, Func<Exception, T> failed, CancellationToken token)
        {
            if (entries.TryGetValue(key, out var entry) && entry.Expires > DateTimeOffset.UtcNow) return entry.Value;
            T result;
            TimeSpan duration;
            try
            {
                result = await read();
                duration = lifetime(result);
            }
            catch (Exception error) when (IsSourceError(error))
            {
                result = failed(error);
                duration = error is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests }
                    ? TimeSpan.FromHours(1) : retry;
            }
            token.ThrowIfCancellationRequested();
            if (entries.Count >= 128 && !entries.ContainsKey(key))
                entries.Remove(entries.MinBy(pair => pair.Value.Expires).Key);
            entries[key] = (result, DateTimeOffset.UtcNow + duration);
            return result;
        }
    }

    private static readonly Sample Waiting = new(null, null, null, "正在检测出口…");
    private readonly SourceCache<EgressNetwork> networks = new(
        data => data.Network != null && data.Classification.RiskScore.HasValue ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(5), TimeSpan.Zero);
    private readonly SourceCache<EgressClassification> proxyChecks = new(_ => TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(5));
    private readonly SourceCache<EgressRadar> radarTypes = new(_ => TimeSpan.FromHours(6), TimeSpan.FromMinutes(5));
    private readonly string? radarToken;
    private readonly HttpClient client;
    private readonly TimeSpan interval;
    private readonly HashSet<WidgetWindow> subscribers = [];
    private readonly DispatcherTimer timer = new();
    private CancellationTokenSource? request;
    private bool pending;
    private bool disposed;
    private Sample sample = Waiting;

    internal int SubscriberCount => subscribers.Count;

    internal void OpenRadar(WidgetWindow window)
    {
        if (!subscribers.Contains(window) || sample.Radar?.Asn is not { } asn ||
            !asn.StartsWith("AS", StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(asn.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out uint number) || number == 0) return;
        WorkspaceLauncher.Open(window, $"https://radar.cloudflare.com/traffic/as{number.ToString(CultureInfo.InvariantCulture)}");
    }

    internal EgressIpService() : this(new HttpClient(new SocketsHttpHandler
    {
        // A node can change behind the same local proxy. A pooled tunnel could still use the old exit.
        PooledConnectionLifetime = TimeSpan.Zero,
        UseCookies = false,
        AllowAutoRedirect = false
    })
    {
        BaseAddress = new Uri("https://api.ipquery.io/"),
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 64 * 1024
    }, TimeSpan.FromSeconds(30), Environment.GetEnvironmentVariable("DESKWIDGETS_RADAR_TOKEN")) { }

    internal EgressIpService(HttpClient client, TimeSpan interval, string? radarToken = null)
    {
        this.client = client;
        this.interval = interval;
        this.radarToken = radarToken?.Trim();
        client.DefaultRequestHeaders.CacheControl = new() { NoCache = true, NoStore = true };
        timer.Tick += (_, _) => Check();
    }

    internal void Subscribe(WidgetWindow window)
    {
        if (disposed) return;
        bool added = subscribers.Add(window);
        // A reloaded WebView needs the current sample even if its window was already subscribed.
        window.PostTelemetry(new { type = "egressIp", sample });
        if (!added || subscribers.Count != 1) return;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        Check();
    }

    public void Remove(WidgetWindow window)
    {
        if (subscribers.Remove(window) && subscribers.Count == 0) Stop();
    }

    public bool TryHandleMessage(WidgetWindow window, string type, JsonElement message)
    {
        if (window.State.WidgetName != "egress-ip") return false;
        switch (type)
        {
            case "openEgressRadar" when !window.State.Locked:
                OpenRadar(window);
                return true;
            case "subscribeEgressIp":
                if (message.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True)
                    Subscribe(window);
                else
                    Remove(window);
                return true;
            default:
                return false;
        }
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
        try
        {
            var trace = ReadTraceAsync(token);
            var address = await ReadExitAsync(token);
            token.ThrowIfCancellationRequested();
            var currentTrace = trace.IsCompletedSuccessfully ? trace.Result : null;
            if (address == null)
                Publish(Waiting with { Status = "主出口检测失败，稍后重试", Cloudflare = currentTrace });
            else if (sample.Ip != address.ToString())
                Publish(new(address.ToString(), null, null, "正在查询各来源", Cloudflare: currentTrace));

            await Task.WhenAll(UpdateTraceAsync(trace, token),
                address == null ? Task.CompletedTask : UpdateNetworkAsync(address, token),
                address == null ? Task.CompletedTask : UpdateProxyCheckAsync(address, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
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

    private static bool IsSourceError(Exception error) => error is HttpRequestException or JsonException or OperationCanceledException;

    private static string Failure(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "来源限流，稍后重试",
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "来源拒绝查询",
        _ => "查询失败，稍后重试"
    };

    private async Task<EgressTrace> ReadTraceAsync(CancellationToken token)
    {
        try { return await EgressCloudflare.TraceAsync(client, token); }
        catch (Exception error) when (IsSourceError(error)) { return new(null, null, null, null, Failure(error)); }
    }

    private async Task UpdateTraceAsync(Task<EgressTrace> observation, CancellationToken token)
    {
        var trace = await observation;
        token.ThrowIfCancellationRequested();
        Publish(sample with { Cloudflare = trace });
    }

    private async Task<IPAddress?> ReadExitAsync(CancellationToken token)
    {
        try
        {
            string text = (await client.GetStringAsync("?format=text", token)).Trim();
            return IPAddress.TryParse(text, out var parsed) && (text.Contains('.') || text.Contains(':')) ? parsed : null;
        }
        catch (Exception error) when (IsSourceError(error)) { return null; }
    }

    private async Task UpdateNetworkAsync(IPAddress address, CancellationToken token)
    {
        var network = await networks.GetAsync(address.ToString(), () => EgressIpSources.IpQueryAsync(client, address, token),
            error => new(null, null, new(null, null, null, Failure(error))), token);
        token.ThrowIfCancellationRequested();
        var classification = network.Classification;
        string status = classification.Status ?? (network.Network != null && classification.RiskScore.HasValue
            ? "自动检测中" : "IPQuery 仅返回部分信息");
        Publish(sample with { Network = network.Network, IpQuery = classification, RiskScore = classification.RiskScore, Status = status });

        var asn = network.Asn;
        EgressRadar radar;
        if (string.IsNullOrWhiteSpace(asn)) radar = new(null, null, "主出口 ASN 暂不可用");
        else if (string.IsNullOrWhiteSpace(radarToken)) radar = new(asn, null, "需配置 Radar 只读令牌");
        else radar = await radarTypes.GetAsync(asn, () => EgressCloudflare.RadarAsync(client, asn, radarToken, token),
            error => new(asn, null, Failure(error)), token);
        token.ThrowIfCancellationRequested();
        Publish(sample with { Radar = radar });
    }

    private async Task UpdateProxyCheckAsync(IPAddress address, CancellationToken token)
    {
        var result = await proxyChecks.GetAsync(address.ToString(), () => EgressIpSources.ProxyCheckAsync(client, address, token),
            error => new(null, null, null, Failure(error)), token);
        token.ThrowIfCancellationRequested();
        Publish(sample with { ProxyCheck = result });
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
        sample = Waiting;
    }

    public void Dispose()
    {
        disposed = true;
        subscribers.Clear();
        Stop();
        client.Dispose();
    }
}
