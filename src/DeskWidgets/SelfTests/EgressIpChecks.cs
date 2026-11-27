using System;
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
    internal static async Task Run()
    {
        var endpoint = new TestEndpoint();
        using var client = new HttpClient(endpoint) { BaseAddress = new Uri("https://api.ipquery.io/") };
        var interval = TimeSpan.FromMilliseconds(150);
        var service = new EgressIpService(client, interval);
        string root = AppContext.BaseDirectory;
        string widgets = Path.Combine(root, "widgets");
        using var manager = new WidgetManager(widgets, new FileWidgetCatalog(widgets),
            new JsonWidgetLayoutRepository(Path.Combine(root, "egress-test-layout.json")),
            new JsonNoteHistoryRepository(Path.Combine(root, "egress-test-notes.json")), service);

        manager.OpenFromCatalog(manager.Catalog().Single(item => item.Directory == "egress-ip"));
        var window = manager.OpenWindows.Single();
        await Application.Current.Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
        await window.Initialization;
        var core = ((WebView2CompositionControl)window.FindName("Browser")).CoreWebView2;

        await WaitForCard(core, TestEndpoint.FirstIp, "Example Transit", "73");
        await endpoint.ThirdProbe.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (endpoint.FirstDetails != 1)
            throw new InvalidOperationException($"Repeated probes of a stable IP made {endpoint.FirstDetails} detail requests");

        endpoint.UseSecondIp = true;
        await endpoint.FailedSecondLookup.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await WaitForCard(core, TestEndpoint.SecondIp, null, "暂无评分");
        endpoint.Recover = true;
        await WaitForCard(core, TestEndpoint.SecondIp, "Example Fiber", "0");
        using (var image = File.Create(Path.Combine(root, "egress-ip.png")))
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, image);

        manager.SetSleeping(true);
        await manager.WaitForSleepAsync();
        if (service.SubscriberCount != 0)
            throw new InvalidOperationException("A sleeping egress card must release its subscription");
        endpoint.UseSecondIp = false;
        manager.SetSleeping(false);
        await manager.WaitForSleepAsync();
        await WaitForCard(core, TestEndpoint.FirstIp, "Example Transit", "73");

        window.Close();
        if (service.SubscriberCount != 0)
            throw new InvalidOperationException("Closing the last egress card must unsubscribe it");
        int closedCount = endpoint.Probes;
        await Task.Delay(interval * 4);
        if (endpoint.Probes != closedCount)
            throw new InvalidOperationException("The egress probe continued polling after the card closed");
    }

    private static async Task WaitForCard(CoreWebView2 core, string ip, string? network, string score)
    {
        const string readCard = """
            (() => {
                const text = id => document.getElementById(id)?.textContent.trim() ?? '';
                return [text('public-ip'), text('network'), text('risk-score'), text('status')];
            })()
            """;
        string result = "";
        for (int i = 0; i < 150; i++)
        {
            result = await core.ExecuteScriptAsync(readCard);
            if (JsonSerializer.Deserialize<string[]>(result) is [var shownIp, var shownNetwork, var shownScore, var status]
                && shownIp == ip && shownScore == score
                && (network == null ? shownNetwork == "—" && status.Contains("重试") : shownNetwork.Contains(network)))
                return;
            await Task.Delay(50);
        }
        throw new InvalidOperationException($"Expected egress card {ip}, {network}, {score}. Last rendered state: {result}");
    }

    private sealed class TestEndpoint : HttpMessageHandler
    {
        internal const string FirstIp = "192.0.2.17";
        internal const string SecondIp = "2001:db8:1234:abcd::42";
        internal volatile bool UseSecondIp;
        internal volatile bool Recover;
        internal int Probes;
        internal int FirstDetails;
        internal readonly TaskCompletionSource ThirdProbe = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FailedSecondLookup = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/")
            {
                if (Interlocked.Increment(ref Probes) == 3) ThirdProbe.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent(UseSecondIp ? SecondIp : FirstIp) });
            }
            if (path == "/" + FirstIp) Interlocked.Increment(ref FirstDetails);
            else if (path != "/" + SecondIp)
                throw new InvalidOperationException("Unexpected IPQuery request " + path);
            else if (!Recover)
            {
                FailedSecondLookup.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }
            bool first = path == "/" + FirstIp;
            string json = JsonSerializer.Serialize(new
            {
                ip = first ? FirstIp : SecondIp,
                isp = new { isp = first ? "Example Transit" : "Example Fiber", asn = first ? "AS64496" : "AS64497" },
                location = new { country = "Example" },
                risk = new { risk_score = first ? 73 : 0 }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
