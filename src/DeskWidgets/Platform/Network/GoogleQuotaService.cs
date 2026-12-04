using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed partial class GoogleQuotaService : IWidgetService
{
    private const string DefaultFeedId = "google-pro-1";
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Dispatcher dispatcher;
    private readonly string quotaDir;
    private readonly string refreshTriggerPath;
    private readonly string loginTriggerPath;
    private readonly string webhookConfigPath;
    private readonly HttpClient httpClient;
    private readonly GoogleQuotaCollectorHost collectorHost;
    private readonly CancellationTokenSource disposeCts = new();
    private readonly Dictionary<WidgetWindow, string> subscribers = [];
    private readonly Dictionary<string, int> feedAutoRefreshMinutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> nextAutoRefreshAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> circuitTrippedFeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> lastItemMinRemaining = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonElement> latestSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dirtyFeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer debounceTimer;
    private readonly DispatcherTimer autoPollTimer;
    private FileSystemWatcher? watcher;
    private bool disposed;

    [GeneratedRegex("^[a-z0-9_-]{1,48}$", RegexOptions.CultureInvariant)]
    private static partial Regex FeedIdPattern();

    internal GoogleQuotaService(Dispatcher dispatcher, string? baseDir = null)
    {
        this.dispatcher = dispatcher;
        quotaDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskWidgets", "quotas");
        refreshTriggerPath = Path.Combine(quotaDir, "refresh.request");
        loginTriggerPath = Path.Combine(quotaDir, "login.request");
        webhookConfigPath = Path.Combine(quotaDir, "webhook.config.json");
        httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        collectorHost = new GoogleQuotaCollectorHost(quotaDir);
        debounceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        debounceTimer.Tick += (_, _) =>
        {
            debounceTimer.Stop();
            FlushDirtyFeeds();
        };
        autoPollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(60)
        };
        autoPollTimer.Tick += (_, _) => OnAutoPollTick();
    }

    internal static string NormalizeFeedId(string? raw)
    {
        string candidate = string.IsNullOrWhiteSpace(raw) ? DefaultFeedId : raw.Trim().ToLowerInvariant();
        return FeedIdPattern().IsMatch(candidate) ? candidate : DefaultFeedId;
    }

    internal static string? ValidateWebhookUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return null;
        return uri.Scheme is "http" or "https" ? uri.AbsoluteUri : null;
    }

    internal void Subscribe(WidgetWindow window, string? rawFeedId = null, int autoRefreshMinutes = -1)
    {
        if (disposed) return;
        string feedId = NormalizeFeedId(rawFeedId);
        bool wasEmpty = subscribers.Count == 0;
        subscribers[window] = feedId;
        if (wasEmpty)
        {
            StartWatching();
            if (!App.IsSelfTest) autoPollTimer.Start();
        }

        if (feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            feedAutoRefreshMinutes[feedId] = 10;
            if (!nextAutoRefreshAt.ContainsKey(feedId))
                nextAutoRefreshAt[feedId] = DateTimeOffset.UtcNow.AddMinutes(10);
        }
        else if (autoRefreshMinutes >= 0)
        {
            // Google 网页端风控约束：允许关闭(0)或 >=60 分钟低频
            int clamped = autoRefreshMinutes == 0 ? 0 : Math.Max(60, autoRefreshMinutes);
            feedAutoRefreshMinutes[feedId] = clamped;
            if (clamped > 0)
                nextAutoRefreshAt[feedId] = DateTimeOffset.UtcNow.AddMinutes(clamped).AddSeconds(Random.Shared.Next(-90, 91));
            else
                nextAutoRefreshAt.Remove(feedId);
        }

        if (latestSnapshots.TryGetValue(feedId, out var cached))
            Push(window, feedId, cached);
        else
        {
            LoadAndBroadcast(feedId);
            if (feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase) &&
                !File.Exists(Path.Combine(quotaDir, $"{feedId}.json")) &&
                !App.IsSelfTest)
            {
                RequestRefresh(window, feedId);
            }
        }
    }

    private void OnAutoPollTick()
    {
        if (disposed || App.IsSelfTest || subscribers.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in feedAutoRefreshMinutes.ToArray())
        {
            string feedId = kv.Key;
            int mins = kv.Value;
            if (mins <= 0 || circuitTrippedFeeds.Contains(feedId)) continue;
            if (!nextAutoRefreshAt.TryGetValue(feedId, out var due) || now < due) continue;

            var activeWin = subscribers.FirstOrDefault(s => s.Value.Equals(feedId, StringComparison.OrdinalIgnoreCase) && !s.Key.IsSleeping).Key;
            if (activeWin == null) continue;

            int jitter = mins <= 15 ? Random.Shared.Next(-45, 46) : Random.Shared.Next(-120, 121);
            nextAutoRefreshAt[feedId] = now.AddMinutes(mins).AddSeconds(jitter);

            bool isAntigravity = feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase);
            if (!isAntigravity && !File.Exists(Path.Combine(quotaDir, $"{feedId}.json"))) continue;

            collectorHost.TriggerCollect(feedId, showWindowIfNeeded: false, onStatus: (msg, ok) =>
            {
                if (!ok && !isAntigravity) circuitTrippedFeeds.Add(feedId);
                PostStatus(activeWin, feedId, msg, ok);
            });
        }
    }

    public void Remove(WidgetWindow window)
    {
        subscribers.Remove(window);
        if (subscribers.Count == 0) StopWatching();
    }

    public bool TryHandleMessage(WidgetWindow window, string type, JsonElement message)
    {
        if (window.State.WidgetName != "google-quota") return false;
        switch (type)
        {
            case "subscribeGoogleQuota":
                if (message.TryGetProperty("enabled", out var quotaFlag) && quotaFlag.ValueKind == JsonValueKind.True)
                {
                    string? subFeedId = message.TryGetProperty("feedId", out var subFeedProp) && subFeedProp.ValueKind == JsonValueKind.String
                        ? subFeedProp.GetString()
                        : null;
                    int autoMins = message.TryGetProperty("autoRefreshMinutes", out var arm) && arm.TryGetInt32(out var m) ? m : -1;
                    Subscribe(window, subFeedId, autoMins);
                }
                else
                {
                    Remove(window);
                }
                return true;
            case "refreshGoogleQuota" when !window.State.Locked:
                string? refreshFeedId = message.TryGetProperty("feedId", out var refreshFeedProp) && refreshFeedProp.ValueKind == JsonValueKind.String
                    ? refreshFeedProp.GetString()
                    : null;
                string? webhookUrl = message.TryGetProperty("webhookUrl", out var webhookProp) && webhookProp.ValueKind == JsonValueKind.String
                    ? webhookProp.GetString()
                    : null;
                string? webhookToken = message.TryGetProperty("webhookToken", out var tokenProp) && tokenProp.ValueKind == JsonValueKind.String
                    ? tokenProp.GetString()
                    : null;
                RequestRefresh(window, refreshFeedId, webhookUrl, webhookToken);
                return true;
            case "openGoogleQuotaLogin" when !window.State.Locked:
                string? loginFeedId = message.TryGetProperty("feedId", out var loginFeedProp) && loginFeedProp.ValueKind == JsonValueKind.String
                    ? loginFeedProp.GetString()
                    : null;
                string? loginId = message.TryGetProperty("id", out var loginIdProp) && loginIdProp.ValueKind == JsonValueKind.String
                    ? loginIdProp.GetString()
                    : null;
                string? loginUrl = message.TryGetProperty("url", out var loginUrlProp) && loginUrlProp.ValueKind == JsonValueKind.String
                    ? loginUrlProp.GetString()
                    : null;
                RequestLogin(window, loginFeedId, loginId, loginUrl);
                return true;
            default:
                return false;
        }
    }

    internal static bool IsBuiltInGoogleFeed(string feedId) =>
        feedId.StartsWith("google", StringComparison.OrdinalIgnoreCase)
        || feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase);

    internal void RequestRefresh(WidgetWindow? sourceWindow = null, string? rawFeedId = null, string? rawWebhookUrl = null, string? rawWebhookToken = null)
    {
        string feedId = NormalizeFeedId(rawFeedId);
        string payload = JsonSerializer.Serialize(new
        {
            feedId,
            @event = "refresh",
            requestedAt = DateTimeOffset.Now
        });
        WriteSignal(refreshTriggerPath, payload);

        var (fallbackUrl, fallbackToken) = ReadWebhookFallback(feedId);
        string? safeUrl = ValidateWebhookUrl(rawWebhookUrl) ?? ValidateWebhookUrl(fallbackUrl);
        string? token = NormalizeBearerToken(rawWebhookToken) ?? NormalizeBearerToken(fallbackToken);
        if (safeUrl != null && !App.IsSelfTest && !disposed)
        {
            _ = TriggerWebhookAsync(sourceWindow, feedId, safeUrl, token, payload, disposeCts.Token);
            return;
        }

        if (IsBuiltInGoogleFeed(feedId) && !App.IsSelfTest && !disposed)
        {
            circuitTrippedFeeds.Remove(feedId);
            bool isAntigravity = feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase);
            bool hasSnapshot = File.Exists(Path.Combine(quotaDir, $"{feedId}.json"));
            PostStatus(sourceWindow, feedId, isAntigravity ? "正在读取 Antigravity 实时配额…" : hasSnapshot ? $"正在后台采集 {feedId}…" : $"正在唤起 {feedId} 登录与采集窗口…", ok: true);
            dispatcher.BeginInvoke(() =>
            {
                if (disposed) return;
                collectorHost.TriggerCollect(feedId, showWindowIfNeeded: !isAntigravity && !hasSnapshot, onStatus: (msg, ok) =>
                {
                    if (!ok && !isAntigravity) circuitTrippedFeeds.Add(feedId);
                    PostStatus(sourceWindow, feedId, msg, ok);
                });
            });
        }
    }

    private static string? NormalizeBearerToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[7..].Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    private (string? Url, string? Token) ReadWebhookFallback(string feedId)
    {
        if (App.IsSelfTest || !File.Exists(webhookConfigPath)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(webhookConfigPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            string? url = IsBuiltInGoogleFeed(feedId)
                ? null
                : root.TryGetProperty("webhookUrl", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            string? token = IsBuiltInGoogleFeed(feedId)
                ? null
                : root.TryGetProperty("webhookToken", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (root.TryGetProperty("feeds", out var feeds) && feeds.ValueKind == JsonValueKind.Object &&
                feeds.TryGetProperty(feedId, out var feedEntry) && feedEntry.ValueKind == JsonValueKind.Object)
            {
                if (feedEntry.TryGetProperty("webhookUrl", out var fu) && fu.ValueKind == JsonValueKind.String) url = fu.GetString();
                if (feedEntry.TryGetProperty("webhookToken", out var ft) && ft.ValueKind == JsonValueKind.String) token = ft.GetString();
            }
            return (url, token);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    internal void RequestLogin(string? rawFeedId, string? itemId, string? loginUrl) =>
        RequestLogin(null, rawFeedId, itemId, loginUrl);

    internal void RequestLogin(WidgetWindow? sourceWindow, string? rawFeedId, string? itemId, string? loginUrl)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        string feedId = NormalizeFeedId(rawFeedId);
        string? safeUrl = Uri.TryCreate(loginUrl, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            ? uri.AbsoluteUri
            : null;
        string payload = JsonSerializer.Serialize(new
        {
            feedId,
            id = itemId.Trim(),
            url = safeUrl,
            requestedAt = DateTimeOffset.Now
        });
        WriteSignal(loginTriggerPath, payload);

        if (IsBuiltInGoogleFeed(feedId) && !App.IsSelfTest && !disposed)
        {
            dispatcher.BeginInvoke(() =>
            {
                if (disposed) return;
                collectorHost.OpenLogin(feedId, safeUrl, onStatus: (msg, ok) => PostStatus(sourceWindow, feedId, msg, ok));
            });
        }
    }

    private async Task TriggerWebhookAsync(WidgetWindow? sourceWindow, string feedId, string webhookUrl, string? bearerToken, string payload, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl)
            {
                Content = new StringContent(payload, Utf8NoBom, "application/json")
            };
            if (!string.IsNullOrEmpty(bearerToken))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            using var response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
            string message = response.IsSuccessStatusCode
                ? $"已触发 Webhook ({(int)response.StatusCode})，等待快照写入…"
                : $"Webhook 返回状态 {(int)response.StatusCode}";
            PostStatus(sourceWindow, feedId, message, response.IsSuccessStatusCode);
        }
        catch (OperationCanceledException) when (disposed)
        {
            // 宿主退出时忽略取消
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        {
            PostStatus(sourceWindow, feedId, $"Webhook 触发失败：{error.Message}", ok: false);
        }
    }

    private void PostStatus(WidgetWindow? sourceWindow, string feedId, string message, bool ok)
    {
        if (disposed || sourceWindow == null) return;
        dispatcher.BeginInvoke(() =>
        {
            if (disposed || !subscribers.TryGetValue(sourceWindow, out var currentFeed) || currentFeed != feedId) return;
            sourceWindow.PostTelemetry(new { type = "googleQuotaStatus", feedId, ok, message });
        });
    }

    private void WriteSignal(string targetPath, string content)
    {
        if (App.IsSelfTest) return;
        try
        {
            Directory.CreateDirectory(quotaDir);
            File.WriteAllText(targetPath, content, Utf8NoBom);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void StartWatching()
    {
        Directory.CreateDirectory(quotaDir);
        watcher = new FileSystemWatcher(quotaDir, "*.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        FileSystemEventHandler onChanged = (_, e) => QueueFeedReload(e.Name);
        watcher.Changed += onChanged;
        watcher.Created += onChanged;
        watcher.Renamed += (_, e) => QueueFeedReload(e.Name);
        watcher.EnableRaisingEvents = true;
    }

    private void StopWatching()
    {
        debounceTimer.Stop();
        autoPollTimer.Stop();
        dirtyFeeds.Clear();
        watcher?.Dispose();
        watcher = null;
    }

    private void QueueFeedReload(string? fileName)
    {
        if (disposed || string.IsNullOrWhiteSpace(fileName)) return;
        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return;
        string stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        if (!FeedIdPattern().IsMatch(stem)) return;

        dispatcher.BeginInvoke(() =>
        {
            if (disposed || subscribers.Count == 0) return;
            dirtyFeeds.Add(stem);
            debounceTimer.Stop();
            debounceTimer.Start();
        });
    }

    private void FlushDirtyFeeds()
    {
        if (disposed || subscribers.Count == 0 || dirtyFeeds.Count == 0) return;
        string[] feeds = [.. dirtyFeeds];
        dirtyFeeds.Clear();
        foreach (string feedId in feeds) LoadAndBroadcast(feedId);
    }

    private void LoadAndBroadcast(string feedId)
    {
        if (disposed || subscribers.Count == 0) return;
        var targets = subscribers.Where(kv => kv.Value == feedId).Select(kv => kv.Key).ToArray();
        if (targets.Length == 0) return;

        string path = Path.Combine(quotaDir, $"{feedId}.json");
        if (!File.Exists(path))
        {
            latestSnapshots.Remove(feedId);
            BroadcastError(targets, feedId, $"尚未找到 {feedId}.json 快照，请确认采集器已写入。");
            return;
        }
        try
        {
            string raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            JsonElement cloned = doc.RootElement.Clone();
            latestSnapshots[feedId] = cloned;
            CheckQuotaTransitions(feedId, cloned);
            foreach (var window in targets) Push(window, feedId, cloned);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            latestSnapshots.Remove(feedId);
            BroadcastError(targets, feedId, $"读取 {feedId}.json 失败：{error.Message}");
        }
    }

    private void CheckQuotaTransitions(string feedId, JsonElement snapshot)
    {
        if (App.IsSelfTest || !snapshot.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return;
        string cardTitle = snapshot.TryGetProperty("title", out var tp) && tp.ValueKind == JsonValueKind.String ? tp.GetString() ?? feedId : feedId;
        foreach (var item in items.EnumerateArray())
        {
            string id = item.TryGetProperty("id", out var idp) && idp.ValueKind == JsonValueKind.String ? idp.GetString() ?? "" : "";
            string name = item.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() ?? id : id;
            if (string.IsNullOrWhiteSpace(id)) continue;
            string status = item.TryGetProperty("status", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() ?? "ok" : "ok";

            double minRem = status == "rate_limited" ? 0 : 100;
            bool hasMetric = status == "rate_limited";
            if (item.TryGetProperty("metrics", out var mp) && mp.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mp.EnumerateArray())
                {
                    double used = m.TryGetProperty("used", out var u) && u.TryGetDouble(out var uv) ? uv : 0;
                    double limit = m.TryGetProperty("limit", out var l) && l.TryGetDouble(out var lv) ? lv : 0;
                    if (limit > 0)
                    {
                        hasMetric = true;
                        double rem = Math.Clamp((1.0 - used / limit) * 100.0, 0, 100);
                        if (rem < minRem) minRem = rem;
                    }
                }
            }
            if (!hasMetric) continue;

            string key = $"{feedId}:{id}";
            bool hadPrev = lastItemMinRemaining.TryGetValue(key, out double prevRem);
            lastItemMinRemaining[key] = minRem;
            if (!hadPrev) continue;

            if (prevRem > 15 && minRem <= 15)
                App.NotifyBalloon($"{cardTitle} 额度提醒", $"{name} 剩余额度仅剩 {Math.Round(minRem)}%", warning: true);
            else if (prevRem <= 15 && minRem >= 80)
                App.NotifyBalloon($"{cardTitle} 额度已恢复", $"{name} 已重置至 {Math.Round(minRem)}%", warning: false);
        }
    }

    private static void Push(WidgetWindow window, string feedId, JsonElement snapshot) =>
        window.PostTelemetry(new { type = "googleQuotaState", feedId, snapshot });

    private static void BroadcastError(IEnumerable<WidgetWindow> targets, string feedId, string message)
    {
        foreach (var window in targets)
            window.PostTelemetry(new { type = "googleQuotaError", feedId, message });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopWatching();
        subscribers.Clear();
        latestSnapshots.Clear();
        disposeCts.Cancel();
        disposeCts.Dispose();
        httpClient.Dispose();
        collectorHost.Dispose();
    }
}
