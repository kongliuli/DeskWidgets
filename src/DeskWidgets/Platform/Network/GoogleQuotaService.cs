using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class GoogleQuotaService : IDisposable
{
    private readonly Dispatcher dispatcher;
    private readonly string snapshotDir;
    private readonly string snapshotPath;
    private readonly string refreshTriggerPath;
    private readonly HashSet<WidgetWindow> subscribers = [];
    private readonly DispatcherTimer debounceTimer;
    private FileSystemWatcher? watcher;
    private JsonElement? latestSnapshot;
    private bool disposed;

    internal GoogleQuotaService(Dispatcher dispatcher, string? baseDir = null)
    {
        this.dispatcher = dispatcher;
        snapshotDir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskWidgets", "google-quota");
        snapshotPath = Path.Combine(snapshotDir, "quota-snapshot.json");
        refreshTriggerPath = Path.Combine(snapshotDir, "refresh.request");
        debounceTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        debounceTimer.Tick += (_, _) => { debounceTimer.Stop(); LoadAndBroadcast(); };
    }

    internal void Subscribe(WidgetWindow window)
    {
        if (disposed) return;
        bool wasEmpty = subscribers.Count == 0;
        subscribers.Add(window);
        if (wasEmpty) StartWatching();
        if (latestSnapshot is { } cached) Push(window, cached);
        else LoadAndBroadcast();
    }

    internal void Remove(WidgetWindow window)
    {
        subscribers.Remove(window);
        if (subscribers.Count == 0) StopWatching();
    }

    internal void RequestRefresh()
    {
        try
        {
            Directory.CreateDirectory(snapshotDir);
            File.WriteAllText(refreshTriggerPath, DateTimeOffset.Now.ToString("O"));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal void OpenLogin(string? loginUrl)
    {
        if (string.IsNullOrWhiteSpace(loginUrl) || !Uri.TryCreate(loginUrl, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
        if (!App.IsSelfTest) Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    private void StartWatching()
    {
        Directory.CreateDirectory(snapshotDir);
        watcher = new FileSystemWatcher(snapshotDir, "quota-snapshot.json")
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
        };
        FileSystemEventHandler onChanged = (_, _) => dispatcher.BeginInvoke(() =>
        {
            if (disposed) return;
            debounceTimer.Stop();
            debounceTimer.Start();
        });
        watcher.Changed += onChanged;
        watcher.Created += onChanged;
        watcher.Renamed += (s, e) => onChanged(s, e);
        watcher.EnableRaisingEvents = true;
    }

    private void StopWatching()
    {
        debounceTimer.Stop();
        watcher?.Dispose();
        watcher = null;
    }

    private void LoadAndBroadcast()
    {
        if (disposed || subscribers.Count == 0) return;
        if (!File.Exists(snapshotPath))
        {
            BroadcastError("尚未找到用量快照文件，请确认采集器已运行。");
            return;
        }
        try
        {
            string raw = File.ReadAllText(snapshotPath);
            using var doc = JsonDocument.Parse(raw);
            latestSnapshot = doc.RootElement.Clone();
            foreach (var window in subscribers) Push(window, latestSnapshot.Value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            BroadcastError("读取用量快照失败：" + error.Message);
        }
    }

    private static void Push(WidgetWindow window, JsonElement snapshot) =>
        window.PostTelemetry(new { type = "googleQuotaState", snapshot });

    private void BroadcastError(string message)
    {
        foreach (var window in subscribers)
            window.PostTelemetry(new { type = "googleQuotaError", message });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopWatching();
        subscribers.Clear();
    }
}
