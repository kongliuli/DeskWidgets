using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using DeskWidgets.Infrastructure;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace DeskWidgets;

internal static class EgressIpChecks
{
    private const string FixtureToken = "fixture-radar-token";
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(150);

    internal static async Task Run()
    {
        var endpoint = new TestEndpoint();
        using var manager = CreateManager(endpoint, FixtureToken, "egress-test", out var service);
        var (window, core) = await OpenCard(manager);
        const string firstCard = """
            t('public-ip') === '192.0.2.17' && t('network').includes('Example Transit') &&
            t('risk-score') === '73' && t('ipquery-type').includes('机房') && t('ipquery-signals').startsWith('命中 VPN') &&
            t('proxycheck-score') === '4' && t('proxycheck-type').includes('住宅') && t('proxycheck-signals').startsWith('未命中 VPN') &&
            t('radar-asn') === 'AS64496' && t('radar-category').includes('托管')
            """;
        await WaitFor(core, firstCard, "Both providers and Radar must identify the first exit independently");
        await WaitFor(core, "t('cf-ip') === t('public-ip') && !t('cf-route') && t('cf-connection').includes('HKG')", "Trace sees the same route");
        await endpoint.ThirdProbe.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Require(endpoint.FirstDetails == 1 && endpoint.FirstProxyChecks == 1 && endpoint.FirstRadarChecks == 1,
            "Unchanged exit must reuse IPQuery, proxycheck.io and Radar results");

        endpoint.SplitCloudflare = true;
        await WaitFor(core, "t('public-ip') === '192.0.2.17' && t('cf-ip') === '198.51.100.8' && t('cf-route').includes('不同')",
            "Trace must detect an independent route change under an unchanged IPQuery exit");
        Require(endpoint.FirstDetails == 1 && endpoint.FirstProxyChecks == 1, "A Trace route change must not reclassify the primary IP");

        endpoint.UseSecondIp = true;
        await WaitFor(core, """
            t('public-ip') === '2001:db8:1234:abcd::42' && t('network') === '—' && t('risk-score') === '暂无评分' &&
            !t('ipquery-type').includes('机房') && t('proxycheck-type').includes('托管') && t('proxycheck-score') === '31' &&
            t('radar-asn') !== 'AS64496' && t('radar-category') !== '托管、云或内容网络' &&
            t('ipquery-status').includes('重试')
            """, "When IPQuery fails, its old score and ASN must clear while the other source updates");
        endpoint.Recover = true;
        await WaitFor(core, """
            t('public-ip') === '2001:db8:1234:abcd::42' && t('network').includes('Example Fiber') && t('risk-score') === '0' &&
            t('ipquery-type').includes('移动') && !t('ipquery-type').includes('机房') && !t('ipquery-type').includes('住宅') &&
            t('ipquery-signals').includes('代理') && !t('ipquery-signals').includes('VPN') && !t('ipquery-signals').includes('Tor') &&
            t('proxycheck-score') === '31' && t('radar-asn') === 'AS64497' && t('radar-category').includes('运营商')
            """, "Recovered IPv6 metadata must distinguish explicit false, absent flags and a genuine zero score");
        Require(endpoint.SecondProxyChecks == 1, "Retrying IPQuery must not re-query the successful comparison source");

        using (var image = File.Create(Path.Combine(AppContext.BaseDirectory, "egress-ip.png")))
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);
        await CheckSourceLayout(core, false);
        window.Width = 350;
        window.Height = 210;
        await WaitFor(core, "window.innerWidth <= 352 && window.innerHeight <= 212", "Old saved widget dimensions take effect");
        await CheckSourceLayout(core, true);
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await WaitFor(core, "window.innerWidth <= 272 && window.innerHeight <= 172", "Minimum widget dimensions take effect");
        await CheckSourceLayout(core, true);

        manager.SetSleeping(true);
        await manager.WaitForSleepAsync();
        Require(service.SubscriberCount == 0, "Sleeping releases the subscription");
        endpoint.UseSecondIp = false;
        manager.SetSleeping(false);
        await manager.WaitForSleepAsync();
        await WaitFor(core, firstCard, "Waking must recover the active exit and its sources");
        window.Close();
        Require(service.SubscriberCount == 0, "Closing the last card releases the subscription");
        int closedCount = endpoint.RequestCount;
        await Task.Delay(Interval * 4);
        Require(endpoint.RequestCount == closedCount, "No source may poll after the last card closes");

        var anonymous = new TestEndpoint();
        using var anonymousManager = CreateManager(anonymous, "", "egress-no-radar", out _);
        var (anonymousWindow, anonymousCore) = await OpenCard(anonymousManager);
        await WaitFor(anonymousCore, "t('radar-status').includes('令牌') && t('risk-score') === '73' && t('proxycheck-score') === '4'",
            "Without a Radar token the two public reputation sources must still work");
        Require(await anonymousCore.ExecuteScriptAsync("""
            (() => {
                const button = document.getElementById('radar-open');
                if (!button || button.hidden || button.disabled) return false;
                window.chrome.webview.addEventListener('message', ({ data }) => {
                    if (data.type === 'workspaceResult') window.egressRadarPreview = data.message;
                });
                button.click();
                return true;
            })()
            """) == "true", "A known ASN without a token must offer its official Radar page");
        await WaitFor(anonymousCore, "window.egressRadarPreview === '已验证入口（测试未打开）'",
            "The Radar link must reach the validated host launcher in preview mode");
        Require(anonymous.FirstRadarChecks == 0, "Anonymous lookup and opening the official page must not call the Radar API");
        anonymousWindow.Close();

        using var badRadar = new HttpClient(new TestEndpoint { WrongRadarAsn = true });
        bool rejected = false;
        try
        {
            await EgressCloudflare.RadarAsync(badRadar, "AS64496", FixtureToken, CancellationToken.None);
        }
        catch (JsonException error) when (error.Message.Contains("ASN", StringComparison.Ordinal))
        {
            rejected = true;
        }
        Require(rejected, "Radar must reject a well-formed category belonging to an unrelated ASN");
    }

    private static WidgetManager CreateManager(TestEndpoint endpoint, string radarToken, string prefix, out EgressIpService service)
    {
        var client = new HttpClient(endpoint) { BaseAddress = new Uri("https://api.ipquery.io/") };
        service = new EgressIpService(client, Interval, radarToken);
        string root = AppContext.BaseDirectory;
        string widgets = Path.Combine(root, "widgets");
        return new WidgetManager(widgets, new FileWidgetCatalog(widgets),
            new JsonWidgetLayoutRepository(Path.Combine(root, prefix + "-layout.json")),
            new JsonNoteHistoryRepository(Path.Combine(root, prefix + "-notes.json")), service);
    }

    private static async Task<(WidgetWindow, CoreWebView2)> OpenCard(WidgetManager manager)
    {
        manager.OpenFromCatalog(manager.Catalog().Single(item => item.Directory == "egress-ip"));
        var window = manager.OpenWindows.Single();
        await Application.Current.Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        await window.Initialization;
        return (window, ((WebView2CompositionControl)window.FindName("Browser")).CoreWebView2);
    }

    private static void Require(bool value, string reason)
    {
        if (!value) throw new InvalidOperationException(reason);
    }

    private static async Task WaitFor(CoreWebView2 core, string expression, string reason)
    {
        string script = "(() => { const t = id => document.getElementById(id)?.textContent.trim() ?? ''; return (" + expression + "); })()";
        for (int i = 0; i < 150; i++)
        {
            if (await core.ExecuteScriptAsync(script) == "true") return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException(reason + ". Last card: " + await core.ExecuteScriptAsync("document.body?.innerText"));
    }

    private static async Task CheckSourceLayout(CoreWebView2 core, bool scrollingRequired)
    {
        string result = await core.ExecuteScriptAsync("""
            (() => {
                const box = document.getElementById('card-content');
                const bounds = box.getBoundingClientRect();
                const anchors = ['ipquery-type','proxycheck-type','cf-ip','radar-category'];
                const reachable = anchors.every(id => {
                    const element = document.getElementById(id);
                    element.scrollIntoView({ block: 'center', behavior: 'instant' });
                    const rect = element.getBoundingClientRect();
                    return rect.height > 0 && rect.bottom <= bounds.bottom + 1 && rect.top >= bounds.top - 1;
                });
                const scrolled = box.scrollTop > 0;
                box.scrollTop = 0;
                return [reachable, scrolled, box.scrollWidth <= box.clientWidth + 1];
            })()
            """);
        Require(JsonSerializer.Deserialize<bool[]>(result) is [true, var scrolled, true] && (!scrollingRequired || scrolled),
            "All four sources must be reachable within the card at this size: " + result);
    }

    private sealed class TestEndpoint : HttpMessageHandler
    {
        private const string FirstIp = "192.0.2.17";
        private const string SecondIp = "2001:db8:1234:abcd::42";
        internal volatile bool UseSecondIp, SplitCloudflare, Recover;
        internal bool WrongRadarAsn;
        internal int RequestCount, FirstDetails, FirstProxyChecks, SecondProxyChecks, FirstRadarChecks;
        internal readonly TaskCompletionSource ThirdProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int probes;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref RequestCount);
            var uri = request.RequestUri!;
            string? auth = request.Headers.Authorization?.ToString();
            Require(auth == (uri.Host == "api.cloudflare.com" ? "Bearer " + FixtureToken : null)
                && !uri.AbsoluteUri.Contains(FixtureToken, StringComparison.Ordinal), "Unexpected Radar token placement on " + uri.Host);
            var body = uri.Host switch
            {
                "api.ipquery.io" => IpQuery(uri.AbsolutePath),
                "proxycheck.io" => ProxyCheck(uri.AbsolutePath),
                "www.cloudflare.com" when uri.AbsolutePath == "/cdn-cgi/trace" => new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("ip=" + (SplitCloudflare ? "198.51.100.8" : FirstIp) + "\nloc=HK\ncolo=HKG\nwarp=off\n") },
                "api.cloudflare.com" => Radar(uri.AbsolutePath),
                _ => throw new InvalidOperationException("Unexpected request: " + uri)
            };
            return Task.FromResult(body);
        }

        private HttpResponseMessage IpQuery(string path)
        {
            if (path == "/")
            {
                if (Interlocked.Increment(ref probes) == 3) ThirdProbe.TrySetResult();
                return new(HttpStatusCode.OK) { Content = new StringContent(UseSecondIp ? SecondIp : FirstIp) };
            }
            bool first = path == "/" + FirstIp;
            Require(first || path == "/" + SecondIp, "Unexpected IPQuery address " + path);
            if (first) Interlocked.Increment(ref FirstDetails);
            else if (!Recover) return new(HttpStatusCode.ServiceUnavailable);
            object risk = first ? new { is_datacenter = true, is_mobile = false, is_vpn = true, is_proxy = false, is_tor = false, risk_score = 73 }
                : new { is_mobile = false, is_proxy = false, risk_score = 0 };
            return Json(new
            {
                ip = first ? FirstIp : SecondIp, risk,
                isp = new { isp = first ? "Example Transit" : "Example Fiber", asn = first ? "AS64496" : "AS64497" },
                location = new { country = "Example" }
            });
        }

        private HttpResponseMessage ProxyCheck(string path)
        {
            bool first = path == "/v3/" + FirstIp;
            Require(first || path == "/v3/" + SecondIp, "Unexpected proxycheck.io address " + path);
            if (first) Interlocked.Increment(ref FirstProxyChecks);
            else Interlocked.Increment(ref SecondProxyChecks);
            return Json(new Dictionary<string, object>
            {
                ["status"] = first ? "ok" : "warning",
                [first ? FirstIp : "2001:0db8:1234:abcd:0000:0000:0000:0042"] = new
                {
                    network = new { type = first ? "Residential" : "Hosting" },
                    detections = new { vpn = false, proxy = false, tor = false, hosting = !first, risk = first ? 4 : 31 }
                }
            });
        }

        private HttpResponseMessage Radar(string path)
        {
            bool first = path == "/client/v4/radar/entities/asns/64496";
            Require(first || path == "/client/v4/radar/entities/asns/64497", "Unexpected Radar ASN " + path);
            if (first) Interlocked.Increment(ref FirstRadarChecks);
            return Json(new { success = true, result = new { asn = new { asn = WrongRadarAsn ? 64500 : first ? 64496 : 64497,
                category = first ? "HOSTING_CLOUD_CONTENT" : "ACCESS_ISP" } } });
        }

        private static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK)
            { Content = new StringContent(JsonSerializer.Serialize(data), Encoding.UTF8, "application/json") };
    }
}
