using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace DeskWidgets;

public sealed class TrayService : IDisposable
{
    private readonly Forms.NotifyIcon icon;
    private readonly Icon trayIcon;
    private readonly Forms.ContextMenuStrip menu;
    private readonly Font menuFont;
    private readonly Font titleFont;
    private readonly WidgetManager manager;
    private ComponentCenter? center;

    private static readonly Color BgColor = Color.FromArgb(17, 27, 43);
    private static readonly Color BorderColor = Color.FromArgb(44, 65, 92);
    private static readonly Color HoverBg = Color.FromArgb(34, 54, 78);
    private static readonly Color HoverBorder = Color.FromArgb(72, 108, 146);
    private static readonly Color TextPrimary = Color.FromArgb(234, 243, 252);
    private static readonly Color TextMuted = Color.FromArgb(128, 152, 178);
    private static readonly Color AccentBlue = Color.FromArgb(125, 211, 252);
    private static readonly Color AccentMint = Color.FromArgb(94, 234, 212);
    private static readonly Color DangerRed = Color.FromArgb(252, 165, 165);
    private static readonly Color SeparatorColor = Color.FromArgb(35, 53, 74);

    private readonly System.Collections.Generic.Dictionary<string, DateTimeOffset> notifyCooldown = new(StringComparer.OrdinalIgnoreCase);

    internal void ShowNotification(string title, string message, bool warning = false)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        string key = $"{title}|{message}";
        var now = DateTimeOffset.UtcNow;
        if (notifyCooldown.TryGetValue(key, out var last) && (now - last) < TimeSpan.FromMinutes(10))
            return;
        notifyCooldown[key] = now;
        try
        {
            icon.ShowBalloonTip(4000, title, message, warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
        }
        catch { }
    }

    internal void ShowCenter()
    {
        if (center == null)
        {
            center = new ComponentCenter(manager);
            center.Closed += (_, _) => center = null;
        }
        center.Show();
        center.WindowState = System.Windows.WindowState.Normal;
        center.Activate();
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public TrayService(WidgetManager manager)
    {
        this.manager = manager;
        menuFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
        titleFont = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
        menu = CreateStyledMenu();
        trayIcon = new Icon(System.IO.Path.Combine(AppContext.BaseDirectory, "assets", "deskwidgets.ico"), new Size(32, 32));
        icon = new Forms.NotifyIcon { Text = "DeskWidgets · 双击打开组件中心", Icon = trayIcon, ContextMenuStrip = menu, Visible = true };
        menu.Opening += (_, _) => Populate();
        icon.DoubleClick += (_, _) => ShowCenter();
    }

    private Forms.ContextMenuStrip CreateStyledMenu()
    {
        var strip = new Forms.ContextMenuStrip
        {
            ShowImageMargin = true,
            ShowCheckMargin = false,
            BackColor = BgColor,
            ForeColor = TextPrimary,
            Font = menuFont,
            Padding = new Forms.Padding(5, 6, 5, 6),
            Renderer = new DarkTrayRenderer()
        };
        strip.Opened += (_, _) => ApplyRoundedCorners(strip.Handle);
        return strip;
    }

    private void StyleDropDown(Forms.ToolStripDropDown dropDown)
    {
        dropDown.BackColor = BgColor;
        dropDown.ForeColor = TextPrimary;
        dropDown.Font = menuFont;
        dropDown.Padding = new Forms.Padding(5, 6, 5, 6);
        if (dropDown is Forms.ToolStripDropDownMenu ddm)
        {
            ddm.ShowImageMargin = true;
            ddm.ShowCheckMargin = false;
        }
        dropDown.Renderer = new DarkTrayRenderer();
        dropDown.Opened += (_, _) => ApplyRoundedCorners(dropDown.Handle);
    }

    private Forms.ToolStripMenuItem Item(string title, Action action, bool check = false, Color? foreColor = null, Font? font = null)
    {
        var item = new Forms.ToolStripMenuItem(title)
        {
            Checked = check,
            ForeColor = foreColor ?? TextPrimary,
            Font = font ?? menuFont,
            Padding = new Forms.Padding(2, 5, 10, 5)
        };
        item.Click += (_, _) => { try { action(); } catch (Exception error) { App.Report(error); } };
        return item;
    }

    private Forms.ToolStripMenuItem SubMenu(string title)
    {
        var item = new Forms.ToolStripMenuItem(title)
        {
            ForeColor = TextPrimary,
            Font = menuFont,
            Padding = new Forms.Padding(2, 5, 10, 5)
        };
        StyleDropDown(item.DropDown);
        return item;
    }

    private void Populate()
    {
        while (menu.Items.Count > 0) { var old = menu.Items[0]; menu.Items.RemoveAt(0); old.Dispose(); }

        menu.Items.Add(Item("组件中心 / 快速启动", ShowCenter, foreColor: AccentBlue, font: titleFont));
        menu.Items.Add(new Forms.ToolStripSeparator());

        var load = SubMenu("加载挂件");
        foreach (var definition in manager.Catalog())
        {
            var widget = SubMenu(definition.Name);
            widget.DropDownItems.Add(Item("打开新实例", () => manager.OpenFromCatalog(definition), foreColor: AccentBlue));
            widget.DropDownItems.Add(Item("唤醒已有实例", () => manager.Wake(definition)));
            load.DropDownItems.Add(widget);
        }
        if (load.DropDownItems.Count == 0)
        {
            load.DropDownItems.Add(new Forms.ToolStripMenuItem("未找到有效挂件") { Enabled = false, ForeColor = TextMuted });
        }
        menu.Items.Add(load);

        var presetsMenu = SubMenu("布局方案 (01–05)");
        var screens = LayoutPresetStore.GetScreens();
        var slots = manager.Presets.ListSlots();
        foreach (var scr in screens)
        {
            int scrIdx = scr.Index;
            var scrMenu = SubMenu($"{scr.Label} 切换方案");
            foreach (var slot in slots)
            {
                int slotNum = slot.Slot;
                string title = slot.Items.Count > 0 ? $"{slot.Name}  ({slot.Items.Count} 张)" : $"{slot.Name}  (空)";
                var applyItem = Item(title, () => manager.ApplyLayoutPreset(slotNum, scrIdx), foreColor: slot.Items.Count > 0 ? AccentMint : TextMuted);
                applyItem.Enabled = slot.Items.Count > 0;
                scrMenu.DropDownItems.Add(applyItem);
            }
            presetsMenu.DropDownItems.Add(scrMenu);
        }
        var allApplyMenu = SubMenu("全桌面切换方案");
        foreach (var slot in slots)
        {
            int slotNum = slot.Slot;
            string title = slot.Items.Count > 0 ? $"{slot.Name}  ({slot.Items.Count} 张)" : $"{slot.Name}  (空)";
            var applyItem = Item(title, () => manager.ApplyLayoutPreset(slotNum, null), foreColor: slot.Items.Count > 0 ? AccentBlue : TextMuted);
            applyItem.Enabled = slot.Items.Count > 0;
            allApplyMenu.DropDownItems.Add(applyItem);
        }
        presetsMenu.DropDownItems.Add(allApplyMenu);
        presetsMenu.DropDownItems.Add(new Forms.ToolStripSeparator());

        var saveMenu = SubMenu("保存 / 覆盖当前排版");
        foreach (var slot in slots)
        {
            int slotNum = slot.Slot;
            string suffix = slot.Items.Count > 0 ? $"覆盖 ({slot.Items.Count} 张)" : "新建存档";
            saveMenu.DropDownItems.Add(Item($"{slot.Name} · {suffix}", () => manager.SaveLayoutPreset(slotNum, null), foreColor: AccentBlue));
        }
        presetsMenu.DropDownItems.Add(saveMenu);
        menu.Items.Add(presetsMenu);
        menu.Items.Add(new Forms.ToolStripSeparator());

        menu.Items.Add(Item("锁定所有挂件位置", () => manager.LockAll(!manager.AllLocked), manager.AllLocked));
        menu.Items.Add(Item("所有挂件置顶 / 沉底", () => manager.PinAll(!manager.AllTopmost), manager.AllTopmost));
        menu.Items.Add(Item("从屏幕右侧排列", manager.ArrangeFromRight));
        menu.Items.Add(Item("全部缩到最小", manager.ShrinkAll));
        menu.Items.Add(Item("重载所有挂件", manager.ReloadAll));
        menu.Items.Add(new Forms.ToolStripSeparator());

        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        bool startup = key?.GetValue("DeskWidgets") is string;
        menu.Items.Add(Item("开机自启", () =>
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (startup) run.DeleteValue("DeskWidgets", false);
            else run.SetValue("DeskWidgets", $"\"{Environment.ProcessPath}\"");
        }, startup));

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(Item("退出 DeskWidgets", App.ExitGracefully, foreColor: DangerRed));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    private static void ApplyRoundedCorners(nint hwnd)
    {
        if (hwnd == 0) return;
        int pref = 2; // DWMWCP_ROUND (Win11)
        DwmSetWindowAttribute(hwnd, 33, ref pref, sizeof(int));
    }

    private sealed class DarkTrayRenderer() : Forms.ToolStripProfessionalRenderer(new DarkColorTable())
    {
        protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
        {
            using var bg = new SolidBrush(BgColor);
            e.Graphics.FillRectangle(bg, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
        {
            var rect = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
            using var pen = new Pen(BorderColor, 1f);
            e.Graphics.DrawRectangle(pen, rect);
        }

        protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e)
        {
            // 去掉默认浅灰左侧竖条，与深色底融为一体
        }

        protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Enabled || !e.Item.Selected) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            using var path = RoundedRect(rect, 7);
            using var fill = new SolidBrush(HoverBg);
            using var border = new Pen(HoverBorder, 1f);
            e.Graphics.FillPath(fill, path);
            e.Graphics.DrawPath(border, path);
        }

        protected override void OnRenderItemCheck(Forms.ToolStripItemImageRenderEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            int cx = r.Left + r.Width / 2;
            int cy = r.Top + r.Height / 2;
            using var pen = new Pen(AccentMint, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            e.Graphics.DrawLines(pen, [new Point(cx - 4, cy), new Point(cx - 1, cy + 3), new Point(cx + 5, cy - 3)]);
        }

        protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(SeparatorColor, 1f);
            e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
        }

        protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Selected == true ? AccentBlue : TextMuted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? TextMuted : e.Item.ForeColor;
            base.OnRenderItemText(e);
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    private sealed class DarkColorTable : Forms.ProfessionalColorTable
    {
        public override Color MenuBorder => BorderColor;
        public override Color ToolStripDropDownBackground => BgColor;
        public override Color ImageMarginGradientBegin => BgColor;
        public override Color ImageMarginGradientMiddle => BgColor;
        public override Color ImageMarginGradientEnd => BgColor;
    }

    public void Dispose()
    {
        center?.Close();
        icon.Visible = false;
        icon.Dispose();
        trayIcon.Dispose();
        menu.Dispose();
        menuFont.Dispose();
        titleFont.Dispose();
    }
}
