using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DeskWidgets;

internal sealed class GoogleQuotaCollectorHost : IDisposable
{
    private readonly string quotaDir;
    private readonly Dictionary<string, GoogleQuotaCollectorWindow> windows = new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;

    internal GoogleQuotaCollectorHost(string quotaDir)
    {
        this.quotaDir = quotaDir;
    }

    internal void OpenLogin(string feedId, string? targetUrl, Action<string, bool>? onStatus = null)
    {
        if (disposed || App.IsSelfTest) return;
        var win = GetOrCreateWindow(feedId);
        win.ShowAndActivate();
        string url = string.IsNullOrWhiteSpace(targetUrl) ? "https://one.google.com/storage" : targetUrl;
        _ = win.NavigateToAsync(url, onStatus);
    }

    internal void TriggerCollect(string feedId, bool showWindowIfNeeded, Action<string, bool>? onStatus = null)
    {
        if (disposed || App.IsSelfTest) return;
        if (feedId.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
        {
            _ = GoogleQuotaCollectorWindow.CollectAntigravityStandaloneAsync(quotaDir, onStatus);
            return;
        }
        var win = GetOrCreateWindow(feedId);
        if (showWindowIfNeeded)
            win.ShowAndActivate();
        _ = win.CollectAllAsync(showWindowOnLoginRequired: true, onStatus: onStatus);
    }

    private GoogleQuotaCollectorWindow GetOrCreateWindow(string feedId)
    {
        if (windows.TryGetValue(feedId, out var existing) && !existing.IsClosed)
            return existing;

        var created = new GoogleQuotaCollectorWindow(feedId, quotaDir);
        created.Closed += (_, _) => windows.Remove(feedId);
        windows[feedId] = created;
        return created;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var win in windows.Values.ToArray())
        {
            try { win.ForceClose(); } catch { }
        }
        windows.Clear();
    }
}

internal sealed class GoogleQuotaCollectorWindow : Window
{
    private sealed record ProbeTarget(string Id, string Name, string[] Urls, string LoginUrl, bool Compact = false);
    private sealed record ProbeMetric(string Label, double Used, double Limit, string? Unit);
    private sealed record ProbeResult(string Id, string Name, string Status, string Summary, IReadOnlyList<ProbeMetric>? Metrics, string? LoginUrl, string? AccountEmail, bool Compact = false, string? Plan = null);

    private static readonly ProbeTarget[] Targets =
    [
        new("gemini_web", "Gemini Web", ["https://gemini.google.com/usage"], "https://gemini.google.com/usage", Compact: false),
        new("storage", "存储", ["https://one.google.com/storage"], "https://one.google.com/storage", Compact: true),
        new("ai_credits", "AI点数", ["https://one.google.com/ai/activity"], "https://one.google.com/ai/activity", Compact: true),
        new("ai_studio", "AI Studio", ["https://aistudio.google.com/usage"], "https://aistudio.google.com/usage", Compact: true)
    ];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string feedId;
    private readonly string quotaDir;
    private readonly WebView2 webView = new();
    private readonly TextBlock statusText = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button collectBtn;
    private readonly SemaphoreSlim collectGate = new(1, 1);
    private readonly System.Windows.Threading.DispatcherTimer idleSuspendTimer;
    private Task? initTask;
    private bool allowClose;

    internal bool IsClosed { get; private set; }

    private static SolidColorBrush Brush(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    internal GoogleQuotaCollectorWindow(string feedId, string quotaDir)
    {
        this.feedId = feedId;
        this.quotaDir = quotaDir;

        Title = $"Google 账号登录与配额采集 · {DisplayTitle(feedId)} ({feedId})";
        Width = 1080;
        Height = 760;
        MinWidth = 780;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI");
        Background = Brush("#0D1624");
        Foreground = Brush("#EEF5FC");
        Icon = BitmapFrame.Create(new Uri("pack://application:,,,/assets/deskwidgets.ico"));

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.EnableDarkTitleBar(hwnd, (36 << 16) | (22 << 8) | 13);
        };

        Closing += (_, e) =>
        {
            if (!allowClose && !App.IsExiting)
            {
                e.Cancel = true;
                Hide();
                ScheduleIdleSuspend();
                return;
            }
            IsClosed = true;
        };

        idleSuspendTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        idleSuspendTimer.Tick += async (_, _) =>
        {
            idleSuspendTimer.Stop();
            if (IsVisible || IsClosed || collectGate.CurrentCount == 0) return;
            try
            {
                if (webView.CoreWebView2 != null)
                {
                    webView.CoreWebView2.Navigate("about:blank");
                    await webView.CoreWebView2.TrySuspendAsync();
                }
            }
            catch { }
        };

        var root = new DockPanel();
        Content = root;

        var topBar = new Border
        {
            Background = Brush("#132033"),
            BorderBrush = Brush("#24374F"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(14, 10, 14, 10)
        };
        DockPanel.SetDock(topBar, Dock.Top);
        root.Children.Add(topBar);

        var topDock = new DockPanel();
        topBar.Child = topDock;

        var rightActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(rightActions, Dock.Right);

        collectBtn = MakeButton("立即采集全部配额", "#10B981", "#06281E", () => _ = CollectAllAsync(showWindowOnLoginRequired: true, onStatus: null));
        collectBtn.FontWeight = FontWeights.SemiBold;
        rightActions.Children.Add(collectBtn);

        var hideBtn = MakeButton("隐藏到后台", "#22344A", "#DCEAF8", Hide);
        hideBtn.Margin = new Thickness(8, 0, 0, 0);
        rightActions.Children.Add(hideBtn);
        topDock.Children.Add(rightActions);

        var navTabs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        navTabs.Children.Add(MakeButton("Google One 存储", "#1B2C42", "#93C5FD", () => _ = NavigateToAsync("https://one.google.com/storage", null)));
        var aiBtn = MakeButton("AI 点数余额", "#1B2C42", "#93C5FD", () => _ = NavigateToAsync("https://one.google.com/ai/activity", null));
        aiBtn.Margin = new Thickness(6, 0, 0, 0);
        navTabs.Children.Add(aiBtn);
        var geminiBtn = MakeButton("Gemini 用量", "#1B2C42", "#93C5FD", () => _ = NavigateToAsync("https://gemini.google.com/usage", null));
        geminiBtn.Margin = new Thickness(6, 0, 0, 0);
        navTabs.Children.Add(geminiBtn);
        var studioBtn = MakeButton("AI Studio 用量", "#1B2C42", "#93C5FD", () => _ = NavigateToAsync("https://aistudio.google.com/usage", null));
        studioBtn.Margin = new Thickness(6, 0, 0, 0);
        navTabs.Children.Add(studioBtn);
        var agyBtn = MakeButton("Antigravity", "#1B2C42", "#5EEAD4", () => _ = NavigateToAsync("https://antigravity.google/", null));
        agyBtn.Margin = new Thickness(6, 0, 0, 0);
        navTabs.Children.Add(agyBtn);
        var loginBtn = MakeButton("登录页", "#1B2C42", "#FCD34D", () => _ = NavigateToAsync("https://accounts.google.com/", null));
        loginBtn.Margin = new Thickness(6, 0, 0, 0);
        navTabs.Children.Add(loginBtn);
        topDock.Children.Add(navTabs);

        var bottomBar = new Border
        {
            Background = Brush("#101A29"),
            BorderBrush = Brush("#22344A"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(14, 8, 14, 8)
        };
        DockPanel.SetDock(bottomBar, Dock.Bottom);
        statusText.Foreground = Brush("#9BB4CC");
        statusText.Text = $"登录态已持久化保存在独立目录 ({feedId})，重启后无需重新登录。";
        bottomBar.Child = statusText;
        root.Children.Add(bottomBar);

        root.Children.Add(webView);
    }

    private static Button MakeButton(string text, string bg, string fg, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Background = Brush(bg),
            Foreground = Brush(fg),
            BorderBrush = Brush("#36506D"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private void ScheduleIdleSuspend()
    {
        if (IsClosed || IsVisible) return;
        idleSuspendTimer.Stop();
        idleSuspendTimer.Start();
    }

    internal void ShowAndActivate()
    {
        idleSuspendTimer.Stop();
        webView.CoreWebView2?.Resume();
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
    }

    internal void ForceClose()
    {
        idleSuspendTimer.Stop();
        allowClose = true;
        Close();
    }

    private Task EnsureWebViewAsync() => initTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        // WPF 中未 Show() 过的窗口没有 HWND，会导致 EnsureCoreWebView2Async 永远挂起；
        // 若当前是后台静默采集，先在屏幕外无激活短暂 Show 再 Hide 以完成 HWND 创建。
        if (!IsVisible)
        {
            var prevStartup = WindowStartupLocation;
            double prevOpacity = Opacity;
            bool prevShowActivated = ShowActivated;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = -32000;
            Top = -32000;
            Opacity = 0;
            ShowActivated = false;
            Show();
            Hide();
            ShowActivated = prevShowActivated;
            Opacity = prevOpacity;
            WindowStartupLocation = prevStartup;
            Left = (SystemParameters.WorkArea.Width - Width) / 2 + SystemParameters.WorkArea.Left;
            Top = (SystemParameters.WorkArea.Height - Height) / 2 + SystemParameters.WorkArea.Top;
        }

        string userDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskWidgets", "WebView2", "quota-collector", feedId);
        Directory.CreateDirectory(userDataDir);
        var env = await CoreWebView2Environment.CreateAsync(userDataFolder: userDataDir);
        await webView.EnsureCoreWebView2Async(env);
        webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
        webView.CoreWebView2.Settings.AreDevToolsEnabled = true;
    }

    internal async Task NavigateToAsync(string url, Action<string, bool>? onStatus)
    {
        try
        {
            await EnsureWebViewAsync();
            statusText.Text = $"正在打开 {url} …";
            onStatus?.Invoke($"已打开 {DisplayTitle(feedId)} 登录窗口（登录态持久保存）", true);
            webView.CoreWebView2.Navigate(url);
        }
        catch (Exception ex)
        {
            statusText.Text = $"打开页面失败：{ex.Message}";
            onStatus?.Invoke($"唤起登录窗口失败：{ex.Message}", false);
        }
    }

    internal async Task CollectAllAsync(bool showWindowOnLoginRequired, Action<string, bool>? onStatus)
    {
        if (!await collectGate.WaitAsync(0))
        {
            onStatus?.Invoke($"正在采集 {feedId}，请稍候…", true);
            return;
        }

        collectBtn.IsEnabled = false;
        idleSuspendTimer.Stop();
        try
        {
            onStatus?.Invoke($"正在初始化 {feedId} 采集引擎…", true);
            await EnsureWebViewAsync();
            webView.CoreWebView2?.Resume();
            var results = new List<ProbeResult>();
            var debugLogs = new List<string>();
            string? detectedEmail = null;
            int total = Targets.Length;

            for (int i = 0; i < total; i++)
            {
                var target = Targets[i];
                string msg = $"采集中 ({i + 1}/{total}) {target.Name}…";
                statusText.Text = msg;
                onStatus?.Invoke(msg, true);

                var probe = await ProbeTargetAsync(target, debugLogs);
                if (!string.IsNullOrWhiteSpace(probe.AccountEmail) && string.IsNullOrWhiteSpace(detectedEmail))
                    detectedEmail = probe.AccountEmail;
                results.Add(probe);
            }

            try
            {
                Directory.CreateDirectory(quotaDir);
                File.WriteAllText(Path.Combine(quotaDir, $"{feedId}.probe-debug.txt"), string.Join("\n\n", debugLogs), Utf8NoBom);
            }
            catch { }

            WriteSnapshot(results, detectedEmail);

            bool anyLoginRequired = results.Any(r => r.Status == "login_required");
            if (anyLoginRequired)
            {
                string firstLoginUrl = results.First(r => r.Status == "login_required").LoginUrl ?? "https://accounts.google.com/";
                statusText.Text = "检测到部分页面未登录或会话过期，请在上方浏览器登录后再点「立即采集全部配额」。";
                onStatus?.Invoke("需要登录 Google 账号，已打开登录窗口", false);
                if (showWindowOnLoginRequired)
                {
                    ShowAndActivate();
                    webView.CoreWebView2?.Navigate(firstLoginUrl);
                }
            }
            else
            {
                string doneMsg = $"已更新 {feedId} 快照（{DateTime.Now:HH:mm}）";
                statusText.Text = doneMsg + " — 登录态已持久保留，可隐藏到后台";
                onStatus?.Invoke(doneMsg, true);
            }
        }
        catch (Exception ex)
        {
            statusText.Text = $"采集异常：{ex.Message}";
            onStatus?.Invoke($"采集失败：{ex.Message}", false);
        }
        finally
        {
            collectBtn.IsEnabled = true;
            collectGate.Release();
            if (!IsVisible) ScheduleIdleSuspend();
        }
    }

    private async Task<ProbeResult> ProbeTargetAsync(ProbeTarget target, List<string> debugLogs)
    {
        if (target.Id == "antigravity")
        {
            var cliResult = await ProbeAntigravityCliAsync(debugLogs);
            if (cliResult != null) return cliResult;
        }

        var mergedMetrics = new List<ProbeMetric>();
        string? detectedEmail = null;
        string? detectedPlan = null;
        bool rateLimited = false;
        bool sawLoginRequired = false;
        bool sawLoggedIn = false;

        foreach (string url in target.Urls)
        {
            var single = await ProbeSingleUrlAsync(target, url, debugLogs);
            if (!string.IsNullOrWhiteSpace(single.AccountEmail) && string.IsNullOrWhiteSpace(detectedEmail))
                detectedEmail = single.AccountEmail;
            if (single.Status == "login_required")
            {
                sawLoginRequired = true;
                continue;
            }
            if (single.Status == "rate_limited") rateLimited = true;
            if (single.Status is "ok" or "rate_limited" or "warning") sawLoggedIn = true;
            if (single.Metrics != null)
            {
                foreach (var m in single.Metrics)
                {
                    if (!mergedMetrics.Any(x => x.Label.Equals(m.Label, StringComparison.OrdinalIgnoreCase)))
                        mergedMetrics.Add(m);
                }
            }
            if (string.IsNullOrWhiteSpace(detectedPlan) && !string.IsNullOrWhiteSpace(single.Summary) && single.Summary.StartsWith("已登录 · ", StringComparison.Ordinal))
                detectedPlan = single.Summary["已登录 · ".Length..];
        }

        if (!sawLoggedIn && sawLoginRequired)
        {
            return new ProbeResult(target.Id, target.Name, "login_required", "未登录或会话过期，点击重新登录", null, target.LoginUrl, detectedEmail, target.Compact);
        }

        string status = rateLimited ? "rate_limited" : "ok";
        string summary;
        string? planBadge = null;
        if (rateLimited)
        {
            summary = "检测到限流或额度上限提示";
        }
        else if (target.Id == "storage" && mergedMetrics.Count > 0)
        {
            var st = mergedMetrics[0];
            string limitText = st.Limit >= 1024 ? $"{st.Limit / 1024:0.#}TB" : $"{st.Limit:0.#}GB";
            summary = $"{st.Used:0.#}GB/{limitText}；Google One 存储已使用 {st.Used:0.#} GB，共 {limitText}";
        }
        else if (mergedMetrics.Count > 0)
        {
            summary = string.Join(" · ", mergedMetrics.Select(m => $"{m.Label} {m.Used:0.#}/{m.Limit:0.#}{m.Unit}"));
        }
        else if (!string.IsNullOrWhiteSpace(detectedPlan))
        {
            summary = target.Compact ? detectedPlan : $"已登录 · {detectedPlan}";
        }
        else
        {
            summary = target.Compact ? "正常" : "已登录 · 服务正常";
        }

        if (target.Id == "gemini_web")
            planBadge = detectedPlan?.Contains("Ultra", StringComparison.OrdinalIgnoreCase) == true ? "Ultra" : "Pro";

        return new ProbeResult(target.Id, target.Name, status, summary, mergedMetrics.Count > 0 ? mergedMetrics : null, target.LoginUrl, detectedEmail, target.Compact, planBadge);
    }

    private async Task<ProbeResult> ProbeSingleUrlAsync(ProbeTarget target, string url, List<string> debugLogs)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnNavCompleted(object? s, CoreWebView2NavigationCompletedEventArgs e) => tcs.TrySetResult(e.IsSuccess);

        webView.CoreWebView2.NavigationCompleted += OnNavCompleted;
        try
        {
            webView.CoreWebView2.Navigate(url);
            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(14)));
        }
        finally
        {
            webView.CoreWebView2.NavigationCompleted -= OnNavCompleted;
        }

        // 轮询等待 SPA 异步渲染额度/存储数字（最多 4.5 秒，拿到有效指标立即返回）
        string? unescaped = null;
        for (int attempt = 0; attempt < 9; attempt++)
        {
            await Task.Delay(attempt == 0 ? 1400 : 450);
            try
            {
                string raw = await webView.CoreWebView2.ExecuteScriptAsync(ProbeScript);
                unescaped = JsonSerializer.Deserialize<string>(raw);
                if (!string.IsNullOrWhiteSpace(unescaped))
                {
                    using var checkDoc = JsonDocument.Parse(unescaped);
                    var r = checkDoc.RootElement;
                    bool isLoginNow = r.TryGetProperty("isLogin", out var lp) && lp.ValueKind == JsonValueKind.True;
                    bool hasMetricsNow = r.TryGetProperty("metrics", out var mp) && mp.ValueKind == JsonValueKind.Array && mp.GetArrayLength() > 0;
                    if (isLoginNow || hasMetricsNow || attempt >= 4) break;
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(unescaped))
            return new ProbeResult(target.Id, target.Name, "error", "页面探针无返回", null, target.LoginUrl, null);

        try
        {
            using var doc = JsonDocument.Parse(unescaped);
            var root = doc.RootElement;
            bool isLogin = root.TryGetProperty("isLogin", out var lp) && lp.ValueKind == JsonValueKind.True;
            string? email = root.TryGetProperty("email", out var ep) && ep.ValueKind == JsonValueKind.String ? ep.GetString() : null;
            bool rateLimited = root.TryGetProperty("rateLimited", out var rp) && rp.ValueKind == JsonValueKind.True;
            string? plan = root.TryGetProperty("plan", out var pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString() : null;
            string? customSummary = root.TryGetProperty("customSummary", out var csp) && csp.ValueKind == JsonValueKind.String ? csp.GetString() : null;
            string? snippet = root.TryGetProperty("snippet", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
            string? href = root.TryGetProperty("href", out var hp) && hp.ValueKind == JsonValueKind.String ? hp.GetString() : url;
            debugLogs.Add($"[{target.Id}] {href}\n{snippet}");

            if (isLogin)
                return new ProbeResult(target.Id, target.Name, "login_required", "未登录或会话过期，点击重新登录", null, target.LoginUrl, email);

            var metrics = new List<ProbeMetric>();
            if (root.TryGetProperty("metrics", out var mp) && mp.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mp.EnumerateArray())
                {
                    string label = m.TryGetProperty("label", out var ml) && ml.ValueKind == JsonValueKind.String ? ml.GetString() ?? "" : "";
                    double used = m.TryGetProperty("used", out var mu) && mu.TryGetDouble(out var u) ? u : 0;
                    double limit = m.TryGetProperty("limit", out var mlim) && mlim.TryGetDouble(out var lim) ? lim : 0;
                    string? unit = m.TryGetProperty("unit", out var munit) && munit.ValueKind == JsonValueKind.String ? munit.GetString() : null;
                    if (limit > 0) metrics.Add(new ProbeMetric(label, used, limit, unit));
                }
            }

            string status = rateLimited ? "rate_limited" : "ok";
            string summary = !string.IsNullOrWhiteSpace(customSummary)
                ? $"已登录 · {customSummary}"
                : !string.IsNullOrWhiteSpace(plan)
                    ? $"已登录 · {plan}"
                    : "已登录 · 服务正常";
            return new ProbeResult(target.Id, target.Name, status, summary, metrics.Count > 0 ? metrics : null, target.LoginUrl, email);
        }
        catch (Exception ex)
        {
            return new ProbeResult(target.Id, target.Name, "error", $"检测异常：{ex.Message}", null, target.LoginUrl, null);
        }
    }

    private const string ProbeScript = """
        (() => {
          const href = String(location.href || '');
          const mainEl = document.querySelector('main, [role="main"]');
          const mainText = String(mainEl?.innerText || '').replace(/\s+/g, ' ').trim();
          const fullBody = String(document.body?.innerText || '').replace(/\s+/g, ' ').trim();
          const body = mainText.length >= 24 ? mainText : fullBody;
          const html = String(document.documentElement?.innerHTML || '');
          const isLoginUrl = /accounts\.google\.com|servicelogin|signin\/identifier/i.test(href);
          const hasEmailInDom = /[a-zA-Z0-9._%+-]+@(?:gmail|googlemail)\.com/i.test(html);
          const hasSignInCta = /\b(sign in|log in)\b|登录你的\s*google\s*账号|使用\s*google\s*账号登录/i.test(fullBody) && !hasEmailInDom;

          let email = '';
          const ariaNodes = document.querySelectorAll('[aria-label*="@"], [title*="@"], [data-email]');
          for (const el of ariaNodes) {
            const text = (el.getAttribute('data-email') || el.getAttribute('aria-label') || el.getAttribute('title') || '');
            const m = text.match(/[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}/);
            if (m) { email = m[0]; break; }
          }

          const metrics = [];
          let customSummary = '';
          const parseNum = (s) => Number(String(s).replace(/,/g, ''));

          // 0) Gemini Web 用量限额页 (https://gemini.google.com/usage)：当前用量 + 每周限额
          if (/gemini\.google\.com\/usage/i.test(href)) {
            const curMatch = fullBody.match(/(?:当前用量|Current usage)[\s\S]{0,80}?(?:已使用|used)?\s*(\d+(?:\.\d+)?)\s*%/i);
            if (curMatch) {
              const curPct = Number(curMatch[1]);
              if (Number.isFinite(curPct)) {
                metrics.push({ label: '当前用量', used: curPct, limit: 100, unit: '%' });
              }
            }
            const weekMatch = fullBody.match(/(?:每周限额|Weekly limit)[\s\S]{0,80}?(?:已使用|used)?\s*(\d+(?:\.\d+)?)\s*%/i);
            if (weekMatch) {
              const weekPct = Number(weekMatch[1]);
              if (Number.isFinite(weekPct)) {
                metrics.push({ label: '每周限额', used: weekPct, limit: 100, unit: '%' });
              }
            }
          }

          // 1) AI Credits / AI 点数 / 积分（兼容 one.google.com/ai/activity 中英文余额文案）
          const creditRatio = body.match(/(\d[\d,]*)\s*(?:\/|of)\s*(\d[\d,]*)\s*(?:monthly\s*)?(?:ai\s*)?(?:credits?|点数|积分|抵用金)/i)
            || body.match(/(?:ai\s*)?(?:credits?|点数|积分|抵用金)[^0-9]{0,24}(\d[\d,]*)\s*(?:\/|of)\s*(\d[\d,]*)/i);
          if (creditRatio) {
            const a = parseNum(creditRatio[1]);
            const b = parseNum(creditRatio[2]);
            if (Number.isFinite(a) && Number.isFinite(b) && b > 0) {
              metrics.push({ label: 'AI 点数', used: a, limit: b, unit: '' });
            }
          } else if (/one\.google\.com\/ai\/activity/i.test(href)) {
            const creditExact = fullBody.match(/AI\s*(?:点数|credits?)\s+(\d[\d,]*)\b/i)
              || fullBody.match(/(?:剩余|可用|余额|balance|remaining|left|available)[^0-9]{0,16}(\d[\d,]*)/i);
            if (creditExact) {
              const rem = parseNum(creditExact[1]);
              if (Number.isFinite(rem) && rem >= 0 && rem <= 100000) {
                customSummary = `AI 点数余额 ${rem}`;
              }
            }
          }

          // 2) AI Studio 用量与速率限制页 (aistudio.google.com/usage & /rate-limit)
          if (/aistudio\.google\.com\/(?:usage|rate-limit)/i.test(href)) {
            const tierMatch = fullBody.match(/(免费层级|付费层级|Free tier|Tier\s*[1-3])/i);
            const reqMatch = fullBody.match(/(?:总请求次数|Total requests)\s*([\d,]+)/i);
            const inTokMatch = fullBody.match(/(?:总输入\s*token\s*数|Total input tokens)\s*([\d,]+)/i);
            const outTokMatch = fullBody.match(/(?:总输出\s*token\s*数|Total output tokens)\s*([\d,]+)/i);
            const parts = [];
            if (tierMatch) parts.push(tierMatch[1]);
            if (reqMatch) parts.push(`28天请求 ${reqMatch[1]}`);
            if (inTokMatch || outTokMatch) {
              parts.push(`Token ${inTokMatch ? inTokMatch[1] : '0'}入/${outTokMatch ? outTokMatch[1] : '0'}出`);
            }
            if (parts.length > 0) customSummary = parts.join(' · ');
          }

          // 3) Google One 存储空间（兼容中英文多种写法）
          const storageEn = body.match(/(\d+(?:\.\d+)?)\s*(MB|GB|TB)\s*(?:of|\/)\s*(\d+(?:\.\d+)?)\s*(GB|TB)/i);
          const storageZh1 = body.match(/(?:已使用|已用)\s*(\d+(?:\.\d+)?)\s*(MB|GB|TB)[^0-9]{0,14}(?:共|\/)\s*(\d+(?:\.\d+)?)\s*(GB|TB)/i);
          const storageZh2 = body.match(/(\d+(?:\.\d+)?)\s*(GB|TB)\s*中的\s*(\d+(?:\.\d+)?)\s*(MB|GB|TB)/i);
          let st = storageEn || storageZh1;
          let usedVal, usedUnit, limitVal, limitUnit;
          if (st) {
            [, usedVal, usedUnit, limitVal, limitUnit] = st;
          } else if (storageZh2) {
            [, limitVal, limitUnit, usedVal, usedUnit] = storageZh2;
          }
          if (usedVal && limitVal) {
            const toGb = (val, unit) => {
              const n = Number(val);
              const u = unit.toUpperCase();
              return u === 'TB' ? n * 1024 : u === 'MB' ? n / 1024 : n;
            };
            const usedGb = toGb(usedVal, usedUnit);
            const limitGb = toGb(limitVal, limitUnit);
            if (Number.isFinite(usedGb) && Number.isFinite(limitGb) && limitGb > 0) {
              metrics.push({ label: '存储', used: Math.round(usedGb * 10) / 10, limit: Math.round(limitGb * 10) / 10, unit: 'GB' });
            }
          }

          const rateLimited = /(rate limit|quota exceeded|reached your limit|too many requests|已达上限|额度已耗尽|暂时受限)/i.test(body);
          const planMatch = body.match(/(Google AI Ultra|Google AI Pro|Gemini Advanced|Gemini 2\.5 Pro|Gemini Pro|2 TB|100 GB)/i);

          return JSON.stringify({
            href,
            isLogin: isLoginUrl || hasSignInCta,
            email,
            rateLimited,
            plan: planMatch ? planMatch[1] : '',
            customSummary,
            metrics,
            snippet: body.slice(0, 420)
          });
        })();
        """;

    private void WriteSnapshot(IReadOnlyList<ProbeResult> results, string? detectedEmail)
    {
        Directory.CreateDirectory(quotaDir);
        string title = string.IsNullOrWhiteSpace(detectedEmail)
            ? DisplayTitle(feedId)
            : $"{DisplayTitle(feedId)} ({detectedEmail.Split('@')[0]})";

        string collectorStatus = results.All(r => r.Status == "ok")
            ? "ok"
            : results.Any(r => r.Status == "ok") ? "partial" : "error";

        var snapshot = new
        {
            schemaVersion = 2,
            feedId,
            title,
            provider = "google-pro",
            updatedAt = DateTimeOffset.Now,
            collectorStatus,
            items = results.Select(r => new
            {
                id = r.Id,
                name = r.Name,
                plan = r.Plan,
                compact = r.Compact ? (bool?)true : null,
                status = r.Status,
                summary = r.Summary,
                metrics = r.Metrics?.Select(m => new { label = m.Label, used = m.Used, limit = m.Limit, unit = m.Unit }).ToArray(),
                loginUrl = r.LoginUrl
            }).ToArray()
        };

        string targetPath = Path.Combine(quotaDir, $"{feedId}.json");
        string tempPath = Path.Combine(quotaDir, $"{feedId}.{Guid.NewGuid():N}.tmp");
        string json = JsonSerializer.Serialize(snapshot, JsonOptions);

        try
        {
            File.WriteAllText(tempPath, json, Utf8NoBom);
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

    internal static async Task CollectAntigravityStandaloneAsync(string quotaDir, Action<string, bool>? onStatus)
    {
        string? agyPath = FindAgyExecutable();
        if (string.IsNullOrWhiteSpace(agyPath))
        {
            onStatus?.Invoke("未找到 agy CLI，请先安装 Antigravity CLI", false);
            return;
        }

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = agyPath,
                    Arguments = "usage --json",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            if (!proc.Start())
            {
                onStatus?.Invoke("启动 agy CLI 失败", false);
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                onStatus?.Invoke("agy usage 未返回配额数据，请先在终端登录 agy", false);
                return;
            }

            using var doc = JsonDocument.Parse(stdout);
            if (!doc.RootElement.TryGetProperty("command", out var cmd) ||
                !cmd.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                onStatus?.Invoke("agy usage 返回格式未识别", false);
                return;
            }

            var items = new List<object>();
            bool anyError = false;
            int idx = 0;
            foreach (var group in groups.EnumerateArray())
            {
                idx++;
                string groupName = group.TryGetProperty("name", out var gn) && gn.ValueKind == JsonValueKind.String ? gn.GetString() ?? $"Group {idx}" : $"Group {idx}";
                string displayName = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? "Gemini Models"
                    : groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase)
                        ? "Claude / GPT"
                        : groupName;

                var metrics = new List<object>();
                var resetHints = new List<string>();
                double minRem = 1.0;

                if (group.TryGetProperty("buckets", out var buckets) && buckets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bucket in buckets.EnumerateArray())
                    {
                        string window = bucket.TryGetProperty("window", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() ?? "" : "";
                        double rem = bucket.TryGetProperty("remaining_fraction", out var rf) && rf.TryGetDouble(out var v) ? Math.Clamp(v, 0, 1) : 1.0;
                        if (rem < minRem) minRem = rem;

                        string label = window.Equals("5h", StringComparison.OrdinalIgnoreCase) ? "5h 窗口"
                            : window.Equals("weekly", StringComparison.OrdinalIgnoreCase) ? "周限额"
                            : window;
                        double usedPct = Math.Round((1.0 - rem) * 100.0, 1);
                        string? resetIso = null;

                        if (bucket.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String &&
                            DateTimeOffset.TryParse(rt.GetString(), out var resetAt) && resetAt.Year > 2000)
                        {
                            resetIso = resetAt.ToString("O");
                            var local = resetAt.ToLocalTime();
                            string when = local.Date == DateTime.Today ? $"{local:HH:mm}" : $"{local:MM-dd HH:mm}";
                            resetHints.Add($"{label} {when} 重置");
                        }
                        metrics.Add(new { label, used = usedPct, limit = 100.0, unit = "%", resetAt = resetIso });
                    }
                }

                string status = minRem <= 0.001 ? "rate_limited" : minRem <= 0.15 ? "warning" : "ok";
                if (status != "ok") anyError = true;
                string summary = resetHints.Count > 0 ? string.Join("；", resetHints) : "额度充足";
                items.Add(new
                {
                    id = $"agy-group-{idx}",
                    name = displayName,
                    plan = displayName.StartsWith("Gemini", StringComparison.OrdinalIgnoreCase) ? "Pro" : (string?)null,
                    status,
                    summary,
                    metrics
                });
            }

            Directory.CreateDirectory(quotaDir);
            var snapshot = new
            {
                schemaVersion = 2,
                feedId = "antigravity",
                title = "Antigravity",
                provider = "antigravity",
                updatedAt = DateTimeOffset.Now,
                collectorStatus = anyError ? "partial" : "ok",
                items
            };
            string targetPath = Path.Combine(quotaDir, "antigravity.json");
            string tempPath = Path.Combine(quotaDir, $"antigravity.{Guid.NewGuid():N}.tmp");
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            try
            {
                File.WriteAllText(tempPath, json, Utf8NoBom);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath)) try { File.Delete(tempPath); } catch { }
            }
            onStatus?.Invoke($"已更新 Antigravity 实时配额（{DateTime.Now:HH:mm}）", true);
        }
        catch (Exception ex)
        {
            onStatus?.Invoke($"读取 Antigravity 配额失败：{ex.Message}", false);
        }
    }

    private static string? FindAgyExecutable()
    {
        string localBin = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy", "bin", "agy.exe");
        if (File.Exists(localBin)) return localBin;

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string candidate = Path.Combine(dir, "agy.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static async Task<ProbeResult?> ProbeAntigravityCliAsync(List<string> debugLogs)
    {
        string? agyPath = FindAgyExecutable();
        if (string.IsNullOrWhiteSpace(agyPath)) return null;

        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = agyPath,
                    Arguments = "usage --json",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };
            if (!proc.Start()) return null;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            debugLogs.Add($"[antigravity-cli] exit={proc.ExitCode}\n{(stdout.Length > 420 ? stdout[..420] : stdout)}");
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                if (!string.IsNullOrWhiteSpace(stderr))
                    debugLogs.Add($"[antigravity-cli-err] {stderr}");
                return null;
            }

            using var doc = JsonDocument.Parse(stdout);
            if (!doc.RootElement.TryGetProperty("command", out var cmd) ||
                !cmd.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) ||
                groups.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var metrics = new List<ProbeMetric>();
            var detailParts = new List<string>();
            double minRemaining = 1.0;

            foreach (var group in groups.EnumerateArray())
            {
                string groupName = group.TryGetProperty("name", out var gn) && gn.ValueKind == JsonValueKind.String ? gn.GetString() ?? "" : "";
                string shortGroup = groupName.Contains("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? "Gemini"
                    : groupName.Contains("Claude", StringComparison.OrdinalIgnoreCase) || groupName.Contains("GPT", StringComparison.OrdinalIgnoreCase)
                        ? "Claude/GPT"
                        : groupName;

                if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var bucket in buckets.EnumerateArray())
                {
                    string window = bucket.TryGetProperty("window", out var wp) && wp.ValueKind == JsonValueKind.String ? wp.GetString() ?? "" : "";
                    double rem = bucket.TryGetProperty("remaining_fraction", out var rf) && rf.TryGetDouble(out var v) ? Math.Clamp(v, 0, 1) : 1.0;
                    if (rem < minRemaining) minRemaining = rem;

                    string winLabel = window.Equals("weekly", StringComparison.OrdinalIgnoreCase) ? "周" : window.Equals("5h", StringComparison.OrdinalIgnoreCase) ? "5h" : window;
                    string label = $"{shortGroup} {winLabel}".Trim();
                    double usedPct = Math.Round((1.0 - rem) * 100.0, 1);
                    metrics.Add(new ProbeMetric(label, usedPct, 100, "%"));

                    string resetHint = "";
                    if (bucket.TryGetProperty("reset_time", out var rt) && rt.ValueKind == JsonValueKind.String &&
                        DateTimeOffset.TryParse(rt.GetString(), out var resetAt) && resetAt.Year > 2000)
                    {
                        var local = resetAt.ToLocalTime();
                        resetHint = local.Date == DateTime.Today ? $"（{local:HH:mm} 重置）" : $"（{local:MM-dd HH:mm} 重置）";
                    }
                    detailParts.Add($"{label} 剩 {Math.Round(rem * 100)}%{resetHint}");
                }
            }

            if (metrics.Count == 0) return null;

            string status = minRemaining <= 0.001 ? "rate_limited" : minRemaining <= 0.15 ? "warning" : "ok";
            string shortSummary = detailParts.Count > 2
                ? $"{string.Join(" · ", detailParts.Take(2))}；{string.Join(" · ", detailParts.Skip(2))}"
                : string.Join(" · ", detailParts);

            return new ProbeResult("antigravity", "Antigravity", status, shortSummary, metrics, "https://antigravity.google/", null);
        }
        catch (Exception ex)
        {
            debugLogs.Add($"[antigravity-cli-ex] {ex.Message}");
            return null;
        }
    }

    private static string DisplayTitle(string feedId) => feedId switch
    {
        "google-pro-1" => "Google Pro #1",
        "google-pro-2" => "Google Pro #2",
        _ => feedId
    };
}
