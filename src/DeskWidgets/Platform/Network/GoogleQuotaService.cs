using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed partial class GoogleQuotaService : IDisposable
{
    private const string DefaultFeedId = "google-pro-1";
    private const int MaxWebhookBodyBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Dispatcher dispatcher;
    private readonly string quotaDir;
    private readonly string refreshTriggerPath;
    private readonly string loginTriggerPath;
    private readonly Dictionary<WidgetWindow, string> subscribers = [];
    private readonly Dictionary<string, JsonElement> latestSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> dirtyFeeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer debounceTimer;
    private FileSystemWatcher? watcher;
    private HttpListener? webhookListener;
    private CancellationTokenSource? webhookCts;
    private byte[]? webhookTokenBytes;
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
        debounceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        debounceTimer.Tick += (_, _) =>
        {
            debounceTimer.Stop();
            FlushDirtyFeeds();
        };
        TryStartWebhook();
    }

    internal static string NormalizeFeedId(string? raw)
    {
        string candidate = string.IsNullOrWhiteSpace(raw) ? DefaultFeedId : raw.Trim().ToLowerInvariant();
        return FeedIdPattern().IsMatch(candidate) ? candidate : DefaultFeedId;
    }

    internal void Subscribe(WidgetWindow window, string? rawFeedId = null)
    {
        if (disposed) return;
        string feedId = NormalizeFeedId(rawFeedId);
        bool wasEmpty = subscribers.Count == 0;
        subscribers[window] = feedId;
        if (wasEmpty) StartWatching();

        if (latestSnapshots.TryGetValue(feedId, out var cached))
            Push(window, feedId, cached);
        else
            LoadAndBroadcast(feedId);
    }

    internal void Remove(WidgetWindow window)
    {
        subscribers.Remove(window);
        if (subscribers.Count == 0) StopWatching();
    }

    internal void RequestRefresh(string? rawFeedId = null)
    {
        string feedId = NormalizeFeedId(rawFeedId);
        string payload = JsonSerializer.Serialize(new
        {
            feedId,
            requestedAt = DateTimeOffset.Now
        });
        WriteSignal(refreshTriggerPath, payload);
    }

    internal void RequestLogin(string? rawFeedId, string? itemId, string? loginUrl)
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
            BroadcastError(targets, feedId, $"尚未找到 {feedId}.json 快照，请确认采集器或 Webhook 已写入。");
            return;
        }
        try
        {
            string raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            JsonElement cloned = doc.RootElement.Clone();
            latestSnapshots[feedId] = cloned;
            foreach (var window in targets) Push(window, feedId, cloned);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            BroadcastError(targets, feedId, $"读取 {feedId}.json 失败：{error.Message}");
        }
    }

    private static void Push(WidgetWindow window, string feedId, JsonElement snapshot) =>
        window.PostTelemetry(new { type = "googleQuotaState", feedId, snapshot });

    private static void BroadcastError(IEnumerable<WidgetWindow> targets, string feedId, string message)
    {
        foreach (var window in targets)
            window.PostTelemetry(new { type = "googleQuotaError", feedId, message });
    }

    private void TryStartWebhook()
    {
        if (App.IsSelfTest || !HttpListener.IsSupported) return;
        string? token = Environment.GetEnvironmentVariable("DESKWIDGETS_QUOTA_TOKEN");
        if (string.IsNullOrWhiteSpace(token)) return;

        string prefix = Environment.GetEnvironmentVariable("DESKWIDGETS_QUOTA_WEBHOOK_PREFIX")
            ?? "http://127.0.0.1:19876/webhook/quota/";
        if (!prefix.EndsWith('/')) prefix += "/";

        try
        {
            var listener = new HttpListener();
            listener.Prefixes.Add(prefix);
            listener.Start();
            webhookTokenBytes = Utf8NoBom.GetBytes(token.Trim());
            webhookListener = listener;
            webhookCts = new CancellationTokenSource();
            _ = Task.Run(() => RunWebhookLoopAsync(listener, webhookCts.Token));
        }
        catch (Exception error) when (error is HttpListenerException or InvalidOperationException or PlatformNotSupportedException)
        {
            System.Diagnostics.Trace.WriteLine($"Quota webhook listener skipped: {error.Message}");
        }
    }

    private async Task RunWebhookLoopAsync(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                break;
            }
            _ = Task.Run(() => HandleWebhookRequestAsync(context), ct);
        }
    }

    private async Task HandleWebhookRequestAsync(HttpListenerContext context)
    {
        try
        {
            var req = context.Request;
            if (!HttpMethodsEqual(req.HttpMethod, "POST"))
            {
                await WriteJsonResponseAsync(context.Response, 405, new { ok = false, error = "method_not_allowed" }).ConfigureAwait(false);
                return;
            }
            if (!IsAuthorized(req.Headers["Authorization"]))
            {
                await WriteJsonResponseAsync(context.Response, 401, new { ok = false, error = "unauthorized" }).ConfigureAwait(false);
                return;
            }

            string path = req.Url?.AbsolutePath ?? "";
            string? feedId = ExtractFeedId(path);
            if (feedId == null)
            {
                await WriteJsonResponseAsync(context.Response, 400, new { ok = false, error = "invalid_feed_id" }).ConfigureAwait(false);
                return;
            }

            string? body = await ReadBoundedBodyAsync(req.InputStream, MaxWebhookBodyBytes).ConfigureAwait(false);
            if (body == null)
            {
                await WriteJsonResponseAsync(context.Response, 413, new { ok = false, error = "payload_too_large" }).ConfigureAwait(false);
                return;
            }

            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("items", out var itemsProp) ||
                    itemsProp.ValueKind != JsonValueKind.Array)
                {
                    await WriteJsonResponseAsync(context.Response, 400, new { ok = false, error = "missing_items_array" }).ConfigureAwait(false);
                    return;
                }
            }

            WriteSnapshotAtomically(feedId, body);
            await WriteJsonResponseAsync(context.Response, 200, new { ok = true, feedId, writtenAt = DateTimeOffset.Now }).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await WriteJsonResponseAsync(context.Response, 400, new { ok = false, error = "invalid_json" }).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or HttpListenerException)
        {
            try { await WriteJsonResponseAsync(context.Response, 500, new { ok = false, error = "write_failed" }).ConfigureAwait(false); }
            catch { }
        }
    }

    private static bool HttpMethodsEqual(string? actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private bool IsAuthorized(string? header)
    {
        if (webhookTokenBytes == null || string.IsNullOrWhiteSpace(header)) return false;
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        byte[] provided = Utf8NoBom.GetBytes(header[prefix.Length..].Trim());
        return provided.Length == webhookTokenBytes.Length &&
               CryptographicOperations.FixedTimeEquals(provided, webhookTokenBytes);
    }

    private static string? ExtractFeedId(string absolutePath)
    {
        string[] segments = absolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return null;
        string candidate = segments[^1].Trim().ToLowerInvariant();
        return FeedIdPattern().IsMatch(candidate) ? candidate : null;
    }

    private static async Task<string?> ReadBoundedBodyAsync(Stream stream, int maxBytes)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];
        int total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > maxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return Utf8NoBom.GetString(buffer.ToArray());
    }

    private void WriteSnapshotAtomically(string feedId, string jsonBody)
    {
        Directory.CreateDirectory(quotaDir);
        string targetPath = Path.Combine(quotaDir, $"{feedId}.json");
        string tempPath = Path.Combine(quotaDir, $"{feedId}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, jsonBody, Utf8NoBom);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(tempPath, targetPath, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 4)
                {
                    Thread.Sleep(40 * (attempt + 1));
                }
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch (IOException) { }
            }
        }
    }

    private static async Task WriteJsonResponseAsync(HttpListenerResponse response, int statusCode, object payload)
    {
        byte[] data = Utf8NoBom.GetBytes(JsonSerializer.Serialize(payload));
        response.StatusCode = statusCode;
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength64 = data.Length;
        await response.OutputStream.WriteAsync(data).ConfigureAwait(false);
        response.OutputStream.Close();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopWatching();
        subscribers.Clear();
        latestSnapshots.Clear();
        webhookCts?.Cancel();
        webhookCts?.Dispose();
        webhookCts = null;
        try { webhookListener?.Stop(); webhookListener?.Close(); } catch { }
        webhookListener = null;
    }
}
