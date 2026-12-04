using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class DevPortsService : IWidgetService
{
    private sealed record PortEntry(int Port, int Pid, string Process, string Address);

    private static readonly HashSet<string> SystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "svchost", "lsass", "services", "wininit", "spoolsv", "smss", "csrss", "MsMpEng", "SearchHost"
    };

    private readonly Dispatcher dispatcher;
    private readonly HashSet<WidgetWindow> subscribers = [];
    private readonly DispatcherTimer timer;
    private bool disposed;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(nint tcpTable, ref int outBufLen, bool sort, int ipVersion, int tblClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public int OwningPid;
    }

    internal DevPortsService(Dispatcher dispatcher)
    {
        this.dispatcher = dispatcher;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => _ = RefreshAsync();
    }

    public bool TryHandleMessage(WidgetWindow window, string type, JsonElement message)
    {
        if (window.State.WidgetName != "dev-ports") return false;
        switch (type)
        {
            case "subscribeDevPorts":
                bool enabled = message.TryGetProperty("enabled", out var flag) && flag.ValueKind == JsonValueKind.True;
                if (enabled)
                {
                    if (subscribers.Add(window) && subscribers.Count == 1 && !App.IsSelfTest) timer.Start();
                    _ = RefreshAsync();
                }
                else
                {
                    Remove(window);
                }
                return true;
            case "refreshDevPorts" when !window.State.Locked:
                _ = RefreshAsync();
                return true;
            case "openDevPort" when !window.State.Locked:
                if (message.TryGetProperty("port", out var p) && p.TryGetInt32(out int port) && port is >= 1 and <= 65535 && !App.IsSelfTest)
                {
                    try { Process.Start(new ProcessStartInfo($"http://localhost:{port}") { UseShellExecute = true }); }
                    catch (Exception ex) { window.PostTelemetry(new { type = "devPortsStatus", message = $"打开失败：{ex.Message}" }); }
                }
                return true;
            case "killDevPort" when !window.State.Locked:
                if (message.TryGetProperty("pid", out var pidProp) && pidProp.TryGetInt32(out int pid) && pid > 4 && !App.IsSelfTest)
                {
                    TryKillProcess(window, pid);
                }
                return true;
            default:
                return false;
        }
    }

    public void Remove(WidgetWindow window)
    {
        subscribers.Remove(window);
        if (subscribers.Count == 0) timer.Stop();
    }

    private void TryKillProcess(WidgetWindow window, int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (SystemProcesses.Contains(proc.ProcessName) || pid == Environment.ProcessId)
            {
                window.PostTelemetry(new { type = "devPortsStatus", message = $"已保护系统/宿主进程：{proc.ProcessName}" });
                return;
            }
            string name = proc.ProcessName;
            proc.Kill(entireProcessTree: true);
            window.PostTelemetry(new { type = "devPortsStatus", message = $"已停止 {name} (PID {pid})" });
            _ = RefreshAsync();
        }
        catch (Exception ex)
        {
            window.PostTelemetry(new { type = "devPortsStatus", message = $"停止失败：{ex.Message}" });
        }
    }

    private async Task RefreshAsync()
    {
        if (disposed || subscribers.Count == 0) return;
        PortEntry[] ports = App.IsSelfTest ? [] : await Task.Run(ScanListeningPorts).ConfigureAwait(false);
        await dispatcher.InvokeAsync(() =>
        {
            if (disposed || subscribers.Count == 0) return;
            var payload = new
            {
                type = "devPortsState",
                updatedAt = DateTimeOffset.Now,
                ports = ports.Select(p => new { port = p.Port, pid = p.Pid, process = p.Process, address = p.Address }).ToArray()
            };
            foreach (var win in subscribers.ToArray())
            {
                if (!win.IsSleeping) win.PostTelemetry(payload);
            }
        });
    }

    private static PortEntry[] ScanListeningPorts()
    {
        int bufferSize = 0;
        const int afInet = 2;
        const int tcpTableOwnerPidListener = 3;
        _ = GetExtendedTcpTable(nint.Zero, ref bufferSize, true, afInet, tcpTableOwnerPidListener, 0);
        if (bufferSize <= 0) return [];

        nint buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            uint ret = GetExtendedTcpTable(buffer, ref bufferSize, true, afInet, tcpTableOwnerPidListener, 0);
            if (ret != 0) return [];

            int count = Marshal.ReadInt32(buffer);
            int rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            nint rowPtr = buffer + 4;
            var nameCache = new Dictionary<int, string>();
            var dedup = new Dictionary<int, PortEntry>();

            for (int i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(rowPtr + i * rowSize);
                int port = (ushort)IPAddress.NetworkToHostOrder((short)row.LocalPort);
                if (port < 1024 || port > 65535 || row.OwningPid <= 4) continue;

                if (!nameCache.TryGetValue(row.OwningPid, out var procName))
                {
                    try { using var p = Process.GetProcessById(row.OwningPid); procName = p.ProcessName; }
                    catch { procName = $"pid-{row.OwningPid}"; }
                    nameCache[row.OwningPid] = procName;
                }

                if (SystemProcesses.Contains(procName)) continue;
                if (!dedup.ContainsKey(port))
                {
                    string addr = new IPAddress(row.LocalAddr).ToString();
                    dedup[port] = new PortEntry(port, row.OwningPid, procName, addr == "0.0.0.0" ? "0.0.0.0" : addr);
                }
            }
            return dedup.Values.OrderBy(p => p.Port).Take(24).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Stop();
        subscribers.Clear();
    }
}
