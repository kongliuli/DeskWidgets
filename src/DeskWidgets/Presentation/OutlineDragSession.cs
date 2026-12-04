using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace DeskWidgets;

internal sealed class OutlineDragSession : IDisposable
{
    private static OutlineDragSession? current;
    internal static bool IsDragging => current != null;
    private readonly int resizeEdge, minimumWidth, minimumHeight;
    private readonly nint target;
    private readonly nint preview;
    private readonly Win32Interop.Rect original;
    private readonly Win32Interop.Point origin;
    private readonly Win32Interop.Rect[] snapTargets;
    private readonly Window outline;
    private readonly System.Windows.Controls.TextBlock? sizeBadge;
    private readonly double dpiScaleX, dpiScaleY;
    private readonly Action completed;
    private readonly DispatcherTimer timer = new(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly int leftButtonVk = System.Windows.Forms.SystemInformation.MouseButtonsSwapped ? 2 : 1;
    private readonly long startedAt = Environment.TickCount64;
    private bool sawButtonDown;
    private bool finished;
    internal Win32Interop.Rect PreviewBounds { get; private set; }

    internal OutlineDragSession(Window window, Win32Interop.Point origin, Action completed, int resizeEdge = 0)
    {
        target = new WindowInteropHelper(window).Handle;
        if (!Win32Interop.GetWindowRect(target, out original)) throw new InvalidOperationException("无法读取挂件位置。");
        current?.Dispose();
        this.resizeEdge = resizeEdge;
        var dpi = VisualTreeHelper.GetDpi(window);
        dpiScaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        dpiScaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
        minimumWidth = (int)Math.Ceiling(window.MinWidth * dpiScaleX); minimumHeight = (int)Math.Ceiling(window.MinHeight * dpiScaleY);
        this.origin = origin;
        this.completed = completed;
        PreviewBounds = original;
        snapTargets = resizeEdge == 0 ? CollectSnapTargets(target) : [];
        var visualRoot = new System.Windows.Controls.Grid();
        visualRoot.Children.Add(new Rectangle
        {
            Stroke = new SolidColorBrush(Color.FromRgb(125, 211, 252)),
            StrokeThickness = 2,
            StrokeDashArray = new DoubleCollection([5, 3]),
            RadiusX = 15,
            RadiusY = 15,
            Margin = new Thickness(2),
            Fill = new SolidColorBrush(Color.FromArgb(14, 125, 211, 252))
        });
        if (resizeEdge != 0)
        {
            sizeBadge = new System.Windows.Controls.TextBlock
            {
                Text = $"{Math.Round((original.Right - original.Left) / dpiScaleX)} × {Math.Round((original.Bottom - original.Top) / dpiScaleY)}",
                Foreground = new SolidColorBrush(Color.FromRgb(224, 242, 254)),
                FontFamily = new FontFamily("Segoe UI Variable, Microsoft YaHei UI"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            visualRoot.Children.Add(new System.Windows.Controls.Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(7, 3, 7, 3),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Color.FromArgb(215, 14, 24, 38)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(140, 125, 211, 252)),
                BorderThickness = new Thickness(1),
                Child = sizeBadge
            });
        }
        outline = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false,
            ResizeMode = ResizeMode.NoResize, Topmost = true, IsHitTestVisible = false,
            Left = window.Left, Top = window.Top, Width = window.ActualWidth, Height = window.ActualHeight,
            Content = visualRoot
        };
        outline.SourceInitialized += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(outline).Handle;
            Win32Interop.SetLong(hwnd, Win32Interop.ExStyle, Win32Interop.GetLong(hwnd, Win32Interop.ExStyle) | 0x080000A0);
        };
        outline.Show();
        preview = new WindowInteropHelper(outline).Handle;
        Win32Interop.SetWindowPos(preview, Win32Interop.Topmost, original.Left, original.Top, original.Right - original.Left, original.Bottom - original.Top, 0x10);
        sawButtonDown = !App.IsSelfTest && Win32Interop.GetAsyncKeyState(leftButtonVk) < 0;
        timer.Tick += (_, _) =>
        {
            if (!Win32Interop.GetCursorPos(out var cursor)) { Dispose(); return; }
            bool esc = Win32Interop.GetAsyncKeyState(0x1B) < 0;
            if (esc) { Update(cursor, false, cancel: true); return; }
            if (!App.IsSelfTest)
            {
                bool buttonDown = Win32Interop.GetAsyncKeyState(leftButtonVk) < 0;
                if (buttonDown) sawButtonDown = true;
                else if (sawButtonDown || Environment.TickCount64 - startedAt >= 120)
                {
                    Update(cursor, pressed: false);
                    return;
                }
            }
            Update(cursor, true, false);
        };
        current = this;
        timer.Start();
    }

    internal void Update(Win32Interop.Point cursor, bool pressed, bool cancel = false)
    {
        if (finished) return;
        if (cancel) { Dispose(); return; }
        int dx = cursor.X - origin.X, dy = cursor.Y - origin.Y;
        var bounds = original;
        if (resizeEdge == 0)
        {
            bounds.Left += dx; bounds.Right += dx; bounds.Top += dy; bounds.Bottom += dy;
            bounds = ApplyMagneticSnap(bounds);
        }
        else
        {
            if (resizeEdge is 10 or 13 or 16) bounds.Left = Math.Min(original.Right - minimumWidth, original.Left + dx);
            if (resizeEdge is 11 or 14 or 17) bounds.Right = Math.Max(original.Left + minimumWidth, original.Right + dx);
            if (resizeEdge is 12 or 13 or 14) bounds.Top = Math.Min(original.Bottom - minimumHeight, original.Top + dy);
            if (resizeEdge is 15 or 16 or 17) bounds.Bottom = Math.Max(original.Top + minimumHeight, original.Bottom + dy);
        }
        bool changed = bounds.Left != original.Left || bounds.Top != original.Top || bounds.Right != original.Right || bounds.Bottom != original.Bottom;
        int threshold = resizeEdge == 0 ? 4 : 2;
        if (changed && (Math.Abs(dx) >= threshold || Math.Abs(dy) >= threshold || !PreviewBounds.Equals(original)))
        {
            if (!bounds.Equals(PreviewBounds))
            {
                PreviewBounds = bounds;
                if (sizeBadge != null)
                    sizeBadge.Text = $"{Math.Round((bounds.Right - bounds.Left) / dpiScaleX)} × {Math.Round((bounds.Bottom - bounds.Top) / dpiScaleY)}";
                Win32Interop.SetWindowPos(preview, 0, bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, 0x14);
            }
        }
        else if (!changed && !PreviewBounds.Equals(original))
        {
            PreviewBounds = original;
            Win32Interop.SetWindowPos(preview, 0, original.Left, original.Top, original.Right - original.Left, original.Bottom - original.Top, 0x14);
        }
        if (!pressed)
        {
            if (!PreviewBounds.Equals(original))
                Win32Interop.SetWindowPos(target, 0, PreviewBounds.Left, PreviewBounds.Top, PreviewBounds.Right - PreviewBounds.Left, PreviewBounds.Bottom - PreviewBounds.Top, resizeEdge == 0 ? 0x15u : 0x14u);
            Dispose();
        }
    }

    private static Win32Interop.Rect[] CollectSnapTargets(nint selfHandle)
    {
        var list = new System.Collections.Generic.List<Win32Interop.Rect>();
        if (Application.Current == null) return [];
        foreach (Window win in Application.Current.Windows)
        {
            if (!win.IsVisible) continue;
            nint h = new WindowInteropHelper(win).Handle;
            if (h == 0 || h == selfHandle) continue;
            if (win is ComponentCenter or GoogleQuotaCollectorWindow) continue;
            if (Win32Interop.GetWindowRect(h, out var r) && r.Right - r.Left > 40 && r.Bottom - r.Top > 40)
                list.Add(r);
        }
        return [.. list];
    }

    private Win32Interop.Rect ApplyMagneticSnap(Win32Interop.Rect bounds)
    {
        if (App.IsSelfTest) return bounds;
        const int threshold = 10;
        const int gap = 10;
        int w = bounds.Right - bounds.Left;
        int h = bounds.Bottom - bounds.Top;
        int bestDx = int.MaxValue, bestDy = int.MaxValue;

        void TryX(int delta) { if (Math.Abs(delta) <= threshold && Math.Abs(delta) < Math.Abs(bestDx)) bestDx = delta; }
        void TryY(int delta) { if (Math.Abs(delta) <= threshold && Math.Abs(delta) < Math.Abs(bestDy)) bestDy = delta; }

        var wa = SystemParameters.WorkArea;
        int waLeft = (int)Math.Round(wa.Left * dpiScaleX);
        int waTop = (int)Math.Round(wa.Top * dpiScaleY);
        int waRight = (int)Math.Round(wa.Right * dpiScaleX);
        int waBottom = (int)Math.Round(wa.Bottom * dpiScaleY);
        TryX(waLeft + gap - bounds.Left);
        TryX(waRight - gap - bounds.Right);
        TryY(waTop + gap - bounds.Top);
        TryY(waBottom - gap - bounds.Bottom);

        foreach (var peer in snapTargets)
        {
            TryX(peer.Left - bounds.Left);
            TryX(peer.Right - bounds.Right);
            TryX(peer.Right + gap - bounds.Left);
            TryX(peer.Left - gap - bounds.Right);
            TryY(peer.Top - bounds.Top);
            TryY(peer.Bottom - bounds.Bottom);
            TryY(peer.Bottom + gap - bounds.Top);
            TryY(peer.Top - gap - bounds.Bottom);
        }

        if (bestDx != int.MaxValue) { bounds.Left += bestDx; bounds.Right = bounds.Left + w; }
        if (bestDy != int.MaxValue) { bounds.Top += bestDy; bounds.Bottom = bounds.Top + h; }
        return bounds;
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true; timer.Stop();
        if (ReferenceEquals(current, this)) current = null;
        outline.Close(); completed();
    }
}
