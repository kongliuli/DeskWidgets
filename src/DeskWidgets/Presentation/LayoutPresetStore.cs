using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace DeskWidgets;

internal sealed record ScreenInfo(int Index, string Label, bool IsPrimary, Rect WorkAreaDips);

internal sealed record LayoutPresetItem(
    string WidgetName,
    double RelLeft,
    double RelTop,
    double Width,
    double Height,
    bool Topmost,
    bool Locked,
    int ScreenIndex,
    string? TimeZone = null,
    WidgetCity? City = null,
    string? FeedId = null);

internal sealed record LayoutPresetSlot(
    int Slot,
    string Name,
    DateTimeOffset? SavedAt,
    IReadOnlyList<LayoutPresetItem> Items);

internal sealed class LayoutPresetStore
{
    public const int SlotCount = 5;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string filePath;
    private readonly Dictionary<int, LayoutPresetSlot> slots = [];

    internal LayoutPresetStore(string? path = null)
    {
        filePath = path ?? Path.Combine(AppContext.BaseDirectory, "layout-presets.json");
        LoadFromDisk();
    }

    internal static ScreenInfo[] GetScreens()
    {
        var all = Forms.Screen.AllScreens;
        if (all.Length == 0)
            return [new ScreenInfo(0, "屏幕 1 (主)", true, SystemParameters.WorkArea)];

        // 获取系统主 DPI 缩放用于像素到 WPF DIP 换算
        double scaleX = 1.0, scaleY = 1.0;
        var sampleWindow = Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsLoaded);
        if (sampleWindow != null)
        {
            var dpi = VisualTreeHelper.GetDpi(sampleWindow);
            if (dpi.DpiScaleX > 0) scaleX = dpi.DpiScaleX;
            if (dpi.DpiScaleY > 0) scaleY = dpi.DpiScaleY;
        }

        // 主屏排第一，其余按左到右排序，编号稳定直观
        var ordered = all
            .OrderByDescending(s => s.Primary)
            .ThenBy(s => s.Bounds.Left)
            .ThenBy(s => s.Bounds.Top)
            .ToArray();

        var result = new ScreenInfo[ordered.Length];
        for (int i = 0; i < ordered.Length; i++)
        {
            var wa = ordered[i].WorkingArea;
            var rect = new Rect(wa.Left / scaleX, wa.Top / scaleY, wa.Width / scaleX, wa.Height / scaleY);
            string label = ordered[i].Primary ? $"屏幕 {i + 1} (主)" : $"屏幕 {i + 1}";
            result[i] = new ScreenInfo(i, label, ordered[i].Primary, rect);
        }
        return result;
    }

    internal static int FindScreenIndex(Window window, ScreenInfo[] screens)
    {
        if (screens.Length <= 1) return 0;
        double cx = window.Left + Math.Max(40, window.Width) / 2.0;
        double cy = window.Top + Math.Max(40, window.Height) / 2.0;
        for (int i = 0; i < screens.Length; i++)
        {
            if (screens[i].WorkAreaDips.Contains(cx, cy)) return i;
        }
        // 找不到精确包含时选中心距离最近的屏幕
        int best = 0;
        double bestDist = double.MaxValue;
        for (int i = 0; i < screens.Length; i++)
        {
            var r = screens[i].WorkAreaDips;
            double dx = cx - (r.Left + r.Width / 2.0);
            double dy = cy - (r.Top + r.Height / 2.0);
            double dist = dx * dx + dy * dy;
            if (dist < bestDist) { bestDist = dist; best = i; }
        }
        return best;
    }

    internal LayoutPresetSlot GetSlot(int slot)
    {
        slot = Math.Clamp(slot, 1, SlotCount);
        return slots.TryGetValue(slot, out var existing)
            ? existing
            : new LayoutPresetSlot(slot, $"方案 {slot:00}", null, []);
    }

    internal LayoutPresetSlot[] ListSlots()
    {
        var list = new LayoutPresetSlot[SlotCount];
        for (int i = 1; i <= SlotCount; i++) list[i - 1] = GetSlot(i);
        return list;
    }

    internal LayoutPresetSlot SaveSlot(int slot, IReadOnlyList<WidgetWindow> windows, int? sourceScreenIndex = null)
    {
        slot = Math.Clamp(slot, 1, SlotCount);
        var screens = GetScreens();
        var items = new List<LayoutPresetItem>();

        foreach (var win in windows)
        {
            int scrIdx = FindScreenIndex(win, screens);
            if (sourceScreenIndex.HasValue && scrIdx != sourceScreenIndex.Value) continue;
            var wa = screens[Math.Clamp(scrIdx, 0, screens.Length - 1)].WorkAreaDips;
            var s = win.State;
            items.Add(new LayoutPresetItem(
                WidgetName: s.WidgetName,
                RelLeft: Math.Round(win.Left - wa.Left, 1),
                RelTop: Math.Round(win.Top - wa.Top, 1),
                Width: Math.Round(win.Width, 1),
                Height: Math.Round(win.Height, 1),
                Topmost: s.Topmost,
                Locked: s.Locked,
                ScreenIndex: scrIdx,
                TimeZone: s.TimeZone,
                City: s.City,
                FeedId: s.FeedId));
        }

        var updated = new LayoutPresetSlot(slot, $"方案 {slot:00}", DateTimeOffset.Now, items);
        slots[slot] = updated;
        PersistToDisk();
        return updated;
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(filePath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<List<LayoutPresetSlot>>(File.ReadAllText(filePath), JsonOptions);
            if (loaded == null) return;
            foreach (var entry in loaded)
            {
                if (entry.Slot is >= 1 and <= SlotCount)
                    slots[entry.Slot] = entry;
            }
        }
        catch { }
    }

    private void PersistToDisk()
    {
        if (App.IsSelfTest) return;
        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(ListSlots(), JsonOptions), Utf8NoBom);
            File.Move(tmp, filePath, overwrite: true);
        }
        catch { }
    }
}
