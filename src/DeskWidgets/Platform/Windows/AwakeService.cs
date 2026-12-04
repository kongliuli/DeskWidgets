using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class AwakeService : IWidgetService
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private readonly HashSet<WidgetWindow> subscribers = [];
    private readonly DispatcherTimer tickTimer;
    private bool active;
    private bool keepScreenOn = true;
    private DateTimeOffset? expiresAt;
    private bool disposed;

    internal AwakeService(Dispatcher dispatcher)
    {
        tickTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        tickTimer.Tick += (_, _) => OnTick();
    }

    public bool TryHandleMessage(WidgetWindow window, string type, JsonElement message)
    {
        if (window.State.WidgetName != "awake-toggle") return false;
        switch (type)
        {
            case "subscribeAwake":
                bool enabled = message.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (enabled) { subscribers.Add(window); Push(window); }
                else Remove(window);
                return true;
            case "setAwake" when !window.State.Locked:
                int minutes = message.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var mv) ? mv : 0;
                bool screen = !message.TryGetProperty("keepScreenOn", out var ks) || ks.ValueKind == JsonValueKind.True;
                ApplyState(minutes, screen);
                return true;
            default:
                return false;
        }
    }

    public void Remove(WidgetWindow window)
    {
        subscribers.Remove(window);
    }

    private void ApplyState(int minutes, bool screenOn)
    {
        keepScreenOn = screenOn;
        if (minutes == 0)
        {
            active = false;
            expiresAt = null;
            tickTimer.Stop();
            ApplyExecutionState();
        }
        else
        {
            active = true;
            expiresAt = minutes < 0 ? null : DateTimeOffset.UtcNow.AddMinutes(minutes);
            ApplyExecutionState();
            if (expiresAt.HasValue) tickTimer.Start(); else tickTimer.Stop();
        }
        Broadcast();
    }

    private void OnTick()
    {
        if (!active || !expiresAt.HasValue)
        {
            tickTimer.Stop();
            return;
        }
        if (DateTimeOffset.UtcNow >= expiresAt.Value)
        {
            active = false;
            expiresAt = null;
            tickTimer.Stop();
            ApplyExecutionState();
            App.NotifyBalloon("防休眠已结束", "已恢复系统默认睡眠与息屏策略", warning: false);
        }
        Broadcast();
    }

    private void ApplyExecutionState()
    {
        if (App.IsSelfTest) return;
        uint flags = EsContinuous;
        if (active)
        {
            flags |= EsSystemRequired;
            if (keepScreenOn) flags |= EsDisplayRequired;
        }
        SetThreadExecutionState(flags);
    }

    private void Broadcast()
    {
        foreach (var win in subscribers.ToArray()) Push(win);
    }

    private void Push(WidgetWindow window)
    {
        int remainingSec = active && expiresAt.HasValue
            ? Math.Max(0, (int)Math.Ceiling((expiresAt.Value - DateTimeOffset.UtcNow).TotalSeconds))
            : -1;
        window.PostTelemetry(new
        {
            type = "awakeState",
            active,
            keepScreenOn,
            indefinite = active && !expiresAt.HasValue,
            remainingSeconds = remainingSec
        });
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        tickTimer.Stop();
        active = false;
        expiresAt = null;
        ApplyExecutionState();
        subscribers.Clear();
    }
}
