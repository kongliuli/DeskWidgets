using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;

namespace GoogleQuotaCollector;

public sealed record QuotaMetricSnapshot(
    string Label,
    double Used,
    double Limit,
    string? Unit = null,
    DateTimeOffset? ResetAt = null);

public sealed record QuotaItemSnapshot(
    string Id,
    string Name,
    string Status,
    string Summary,
    IReadOnlyList<QuotaMetricSnapshot>? Metrics = null,
    string? LoginUrl = null);

public sealed record QuotaSnapshotV2(
    int SchemaVersion,
    string FeedId,
    string Title,
    string Provider,
    DateTimeOffset UpdatedAt,
    string CollectorStatus,
    IReadOnlyList<QuotaItemSnapshot> Items);

public sealed record QuotaRefreshRequest(
    string FeedId,
    DateTimeOffset RequestedAt);

public sealed record QuotaLoginRequest(
    string FeedId,
    string Id,
    string? Url,
    DateTimeOffset RequestedAt);

public sealed partial class GoogleQuotaSnapshotBridge : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string quotaDir;
    private readonly string refreshTriggerPath;
    private readonly string loginTriggerPath;
    private readonly Lock syncLock = new();
    private readonly Dictionary<string, FeedState> feeds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Timer refreshDebounce;
    private readonly Timer loginDebounce;
    private FileSystemWatcher? watcher;
    private bool disposed;

    [GeneratedRegex("^[a-z0-9_-]{1,48}$", RegexOptions.CultureInvariant)]
    private static partial Regex FeedIdPattern();

    public event Action<QuotaRefreshRequest>? RefreshRequested;
    public event Action<QuotaLoginRequest>? LoginRequested;

    public GoogleQuotaSnapshotBridge(string? baseDir = null)
    {
        quotaDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskWidgets", "quotas");
        refreshTriggerPath = Path.Combine(quotaDir, "refresh.request");
        loginTriggerPath = Path.Combine(quotaDir, "login.request");
        refreshDebounce = new Timer(_ => OnRefreshDebounced(), null, Timeout.Infinite, Timeout.Infinite);
        loginDebounce = new Timer(_ => OnLoginDebounced(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void StartListening()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (watcher != null) return;

        Directory.CreateDirectory(quotaDir);
        watcher = new FileSystemWatcher(quotaDir, "*.request")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        FileSystemEventHandler handler = (_, e) => RouteSignal(e.Name);
        watcher.Changed += handler;
        watcher.Created += handler;
        watcher.Renamed += (_, e) => RouteSignal(e.Name);
        watcher.EnableRaisingEvents = true;
    }

    public void UpsertAndPublish(string feedId, string title, string provider, QuotaItemSnapshot item)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string normalizedFeed = ValidateFeedId(feedId);
        QuotaSnapshotV2 snapshot;
        lock (syncLock)
        {
            if (!feeds.TryGetValue(normalizedFeed, out var state))
            {
                state = new FeedState(title, provider);
                feeds[normalizedFeed] = state;
            }
            else
            {
                state.Title = title;
                state.Provider = provider;
            }

            if (!state.Items.ContainsKey(item.Id)) state.Order.Add(item.Id);
            state.Items[item.Id] = item;
            snapshot = BuildSnapshotLocked(normalizedFeed, state);
        }
        WriteAtomically(normalizedFeed, snapshot);
    }

    public void PublishAll(string feedId, string title, string provider, IEnumerable<QuotaItemSnapshot> allItems)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        string normalizedFeed = ValidateFeedId(feedId);
        QuotaSnapshotV2 snapshot;
        lock (syncLock)
        {
            var state = new FeedState(title, provider);
            foreach (var item in allItems)
            {
                if (!state.Items.ContainsKey(item.Id)) state.Order.Add(item.Id);
                state.Items[item.Id] = item;
            }
            feeds[normalizedFeed] = state;
            snapshot = BuildSnapshotLocked(normalizedFeed, state);
        }
        WriteAtomically(normalizedFeed, snapshot);
    }

    private static string ValidateFeedId(string feedId)
    {
        string normalized = (feedId ?? "").Trim().ToLowerInvariant();
        if (!FeedIdPattern().IsMatch(normalized))
            throw new ArgumentException($"Invalid feedId: {feedId}", nameof(feedId));
        return normalized;
    }

    private static QuotaSnapshotV2 BuildSnapshotLocked(string feedId, FeedState state)
    {
        var ordered = state.Order.Select(id => state.Items[id]).ToArray();
        string collectorStatus = ordered.Length == 0
            ? "error"
            : ordered.All(x => x.Status == "ok")
                ? "ok"
                : ordered.Any(x => x.Status == "ok") ? "partial" : "error";

        return new QuotaSnapshotV2(2, feedId, state.Title, state.Provider, DateTimeOffset.Now, collectorStatus, ordered);
    }

    private void WriteAtomically(string feedId, QuotaSnapshotV2 snapshot)
    {
        Directory.CreateDirectory(quotaDir);
        string targetPath = Path.Combine(quotaDir, $"{feedId}.json");
        string tempPath = Path.Combine(quotaDir, $"{feedId}.{Guid.NewGuid():N}.tmp");
        string payload = JsonSerializer.Serialize(snapshot, JsonOptions);

        try
        {
            File.WriteAllText(tempPath, payload, Utf8NoBom);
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

    private void RouteSignal(string? fileName)
    {
        if (disposed || string.IsNullOrEmpty(fileName)) return;
        if (fileName.Equals("refresh.request", StringComparison.OrdinalIgnoreCase))
            refreshDebounce.Change(300, Timeout.Infinite);
        else if (fileName.Equals("login.request", StringComparison.OrdinalIgnoreCase))
            loginDebounce.Change(300, Timeout.Infinite);
    }

    private void OnRefreshDebounced()
    {
        if (disposed || !File.Exists(refreshTriggerPath)) return;
        QuotaRefreshRequest? req = null;
        try
        {
            string raw = File.ReadAllText(refreshTriggerPath);
            req = JsonSerializer.Deserialize<QuotaRefreshRequest>(raw, JsonOptions);
            File.Delete(refreshTriggerPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return;
        }
        if (req != null && !string.IsNullOrWhiteSpace(req.FeedId))
            RefreshRequested?.Invoke(req);
    }

    private void OnLoginDebounced()
    {
        if (disposed || !File.Exists(loginTriggerPath)) return;
        QuotaLoginRequest? req = null;
        try
        {
            string raw = File.ReadAllText(loginTriggerPath);
            req = JsonSerializer.Deserialize<QuotaLoginRequest>(raw, JsonOptions);
            File.Delete(loginTriggerPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return;
        }
        if (req != null && !string.IsNullOrWhiteSpace(req.FeedId) && !string.IsNullOrWhiteSpace(req.Id))
            LoginRequested?.Invoke(req);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        refreshDebounce.Dispose();
        loginDebounce.Dispose();
        watcher?.Dispose();
        watcher = null;
    }

    private sealed class FeedState(string title, string provider)
    {
        public string Title { get; set; } = title;
        public string Provider { get; set; } = provider;
        public Dictionary<string, QuotaItemSnapshot> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Order { get; } = [];
    }
}
