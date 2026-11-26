using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuotaMonitor.Core;

namespace QuotaMonitor.Desktop;

internal sealed class TaskbarWidget(Action openPanel) : IDisposable
{
    internal enum Placement { Unavailable, Visible, Shifted, Occupied }
    internal readonly record struct PoolColumn(QuotaPoolLabel? Name, QuotaPeriods Periods);
    private const int ChildAndClipSiblings = 0x44000000, LayeredNoActivate = 0x08080000;
    private const uint PositionAndShow = 0x0050;
    private const int OffsetLimit = 4096;
    private IntPtr surface;
    private WindowProc? callback;
    private IntPtr parent;
    private BitmapImage? icon;
    private Layout? lastLayout;
    private PoolColumn[]? lastColumns;
    private bool lastLight;

    private record struct Layout(int X, int Y, int Width, int Height, bool Vertical, bool Shifted, int Shown, int Overflow);

    public static int ClampOffset(int value) => Math.Clamp(value, -OffsetLimit, OffsetLimit);

    public Placement Update(bool leftEdge, int dx, int dy, PoolColumn[] pools, bool light)
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        if (taskbar == IntPtr.Zero || !IsWindowVisible(taskbar))
        {
            Dispose();
            return Placement.Unavailable;
        }

        // Use Explorer's DPI context for child creation; use physical pixels for placement.
        var previous = SetThreadDpiAwarenessContext(GetWindowDpiAwarenessContext(taskbar));
        try
        {
            if (surface == IntPtr.Zero || !IsWindow(surface) || parent != taskbar || GetParent(surface) != taskbar)
            {
                Dispose();
                CreateSurface(taskbar);
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Dispose();
            return Placement.Unavailable;
        }
        finally
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
        }

        previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        try
        {
            if (Place(taskbar, surface, leftEdge, dx, dy, pools, out var blocked) is not { } layout)
            {
                ShowWindow(surface, 0);
                lastLayout = null;
                return blocked ? Placement.Occupied : Placement.Unavailable;
            }
            if (lastLayout?.Width != layout.Width || lastLayout?.Height != layout.Height ||
                lastLayout?.Vertical != layout.Vertical || lastLayout?.Overflow != layout.Overflow ||
                lastLight != light || lastColumns is null || !lastColumns.AsSpan().SequenceEqual(pools.AsSpan(0, layout.Shown)))
            {
                if (!Render(layout, pools, light))
                {
                    ShowWindow(surface, 0);
                    return Placement.Unavailable;
                }
                lastColumns = pools.AsSpan(0, layout.Shown).ToArray();
                lastLight = light;
            }
            if (lastLayout != layout || !IsWindowVisible(surface))
            {
                if (!SetWindowPos(surface, IntPtr.Zero, layout.X, layout.Y, layout.Width, layout.Height, PositionAndShow))
                    return Placement.Unavailable;
                lastLayout = layout;
            }
        }
        finally
        {
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
        }
        return lastLayout!.Value.Shifted ? Placement.Shifted : Placement.Visible;
    }

    private void CreateSurface(IntPtr taskbar)
    {
        const string name = "QuotaMonitor.Taskbar.Layered";
        var instance = GetModuleHandle(null);
        callback = (hwnd, message, wparam, lparam) =>
        {
            if (message == 0x0021) return new IntPtr(3); // MA_NOACTIVATE (deliver the click)
            if (message == 0x0202)
            {
                Application.Current.Dispatcher.BeginInvoke(openPanel);
                return IntPtr.Zero;
            }
            return DefWindowProc(hwnd, message, wparam, lparam);
        };
        var cls = new WindowClass { Proc = callback, Instance = instance, Name = name };
        if (RegisterClass(ref cls) == 0) throw new System.ComponentModel.Win32Exception();
        surface = CreateWindowEx(LayeredNoActivate, name, "QuotaMonitor.Taskbar", ChildAndClipSiblings, 0, 0, 1, 1,
            taskbar, IntPtr.Zero, instance, IntPtr.Zero);
        if (surface == IntPtr.Zero) throw new System.ComponentModel.Win32Exception();
        parent = taskbar;
        icon ??= new BitmapImage(new Uri("pack://application:,,,/AGQuotaMonitor;component/Assets/QuotaMonitor.ico"));
    }

    private static readonly Typeface CaptionFont = new(new FontFamily("Segoe UI"),
        FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private static FormattedText Label(string caption, double size, Brush brush) =>
        new(caption, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, CaptionFont, size, brush, 1);

    private static Brush QuotaBrush(double? fraction, bool light) => fraction switch
    {
        <= .05 => new SolidColorBrush(light ? Color.FromRgb(157, 35, 29) : Color.FromRgb(255, 150, 142)),
        <= .20 => new SolidColorBrush(light ? Color.FromRgb(129, 77, 0) : Color.FromRgb(255, 201, 117)),
        null => light ? Brushes.DimGray : Brushes.LightGray,
        _ => light ? Brushes.Black : Brushes.White
    };

    private static string Percent(double? fraction) => fraction is double value
        ? (value * 100).ToString("0", CultureInfo.CurrentCulture) + "%" : "—";

    private static double PeriodWidth(int height, Brush brush) => Math.Max(
        Label("5h 100%", height * .36, brush).Width, Label("1w 100%", height * .36, brush).Width);

    private static FormattedText NameLine(string line, int height, Brush brush)
    {
        var fontSize = height * .29;
        var text = Label(line, fontSize, brush);
        text.MaxTextWidth = QuotaPoolLabel.LineLimit * fontSize;
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        return text;
    }

    private static double NameWidth(PoolColumn pool, int height, bool vertical, Brush brush)
    {
        if (vertical || pool.Name is not { } name) return 0;
        var first = NameLine(name.First, height, brush).Width;
        var second = name.Second is null ? 0 : NameLine(name.Second, height, brush).Width;
        return Math.Max(first, second) + height * .22;
    }

    private bool Render(Layout layout, PoolColumn[] pools, bool light)
    {
        var foreground = light ? Brushes.Black : Brushes.White;
        var secondary = light ? Brushes.DimGray : Brushes.LightGray;
        var background = new SolidColorBrush(light ? Color.FromRgb(245, 246, 247) : Color.FromRgb(32, 36, 42));
        var visual = new DrawingVisual();
        var height = layout.Height;
        var width = layout.Width;
        var periodWidth = PeriodWidth(height, foreground);
        var contentWidth = Measure(pools, layout.Shown, layout.Overflow, height, layout.Vertical);
        var x = (width - contentWidth) / 2;
        using (var drawing = visual.RenderOpen())
        {
            void DrawCentered(FormattedText text, double at, double center) =>
                drawing.DrawText(text, new System.Windows.Point(at, center - text.Height / 2));

            drawing.DrawRoundedRectangle(background, null, new System.Windows.Rect(0, 0, width, height), 5, 5);
            if (!layout.Vertical)
            {
                drawing.DrawImage(icon!, new System.Windows.Rect(x, height * .24, height * .52, height * .52));
                x += height * .68;
            }
            for (var i = 0; i < layout.Shown; i++)
            {
                if (i > 0)
                {
                    var separator = new Pen(new SolidColorBrush(light ? Color.FromRgb(215, 219, 224) :
                        Color.FromRgb(71, 78, 87)), 1);
                    drawing.DrawLine(separator, new System.Windows.Point(x + height * .16, height * .19),
                        new System.Windows.Point(x + height * .16, height * .81));
                    x += height * .32;
                }
                var pool = pools[i];
                if (!layout.Vertical && pool.Name is { } name)
                {
                    DrawCentered(NameLine(name.First, height, secondary), x, height * (name.Second is null ? .5 : .26));
                    if (name.Second is not null)
                        DrawCentered(NameLine(name.Second, height, secondary), x, height * .74);
                    x += NameWidth(pool, height, false, secondary);
                }
                DrawCentered(Label("5h " + Percent(pool.Periods.FiveHour), height * .36,
                    QuotaBrush(pool.Periods.FiveHour, light)), x, height * .26);
                DrawCentered(Label("1w " + Percent(pool.Periods.Weekly), height * .36,
                    QuotaBrush(pool.Periods.Weekly, light)), x, height * .74);
                x += periodWidth;
            }
            if (layout.Overflow > 0)
            {
                if (layout.Shown > 0) x += height * .24;
                DrawCentered(Label($"+{layout.Overflow}", height * .29, secondary), x, height * .5);
            }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        // Send premultiplied pixels to Explorer's layered child, independent of WPF HWND composition.
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
        var dib = CreateDIBSection(dc, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) { DeleteDC(dc); return false; }
        var old = SelectObject(dc, dib);
        try
        {
            Marshal.Copy(pixels, 0, bits, pixels.Length);
            var size = new BitmapSize { Width = width, Height = height };
            var origin = new Point();
            var blend = new Blend { Alpha = 255, Format = 1 };
            return UpdateLayeredWindow(surface, IntPtr.Zero, IntPtr.Zero, ref size, dc, ref origin, 0, ref blend, 2);
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }

    private static double Measure(PoolColumn[] pools, int shown, int overflow, int height, bool vertical)
    {
        var width = vertical ? 0 : height * .68;
        if (shown > 0)
        {
            width += shown * PeriodWidth(height, Brushes.Black) + (shown - 1) * height * .32;
            for (var i = 0; i < shown; i++) width += NameWidth(pools[i], height, vertical, Brushes.Black);
        }
        if (overflow > 0) width += Label($"+{overflow}", height * .29, Brushes.Black).Width +
            (shown > 0 ? height * .24 : 0);
        return width;
    }

    private static Layout? Place(IntPtr taskbar, IntPtr widget, bool leftEdge, int dx, int dy,
        PoolColumn[] pools, out bool blocked)
    {
        blocked = false;
        if (!GetClientRect(taskbar, out var bar)) return null;
        var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero || !GetWindowRect(tray, out var notify)) return null;
        var anchor = new Point { X = notify.Left, Y = notify.Top };
        if (!ScreenToClient(taskbar, ref anchor)) return null;
        var dpi = GetDpiForWindow(taskbar);
        int Scale(int dip) => (int)Math.Round(dip * (dpi == 0 ? 96 : dpi) / 96.0);
        var pad = Math.Max(1, Scale(2));
        var vertical = bar.Bottom > bar.Right;
        var maxWidth = Math.Min(Scale(520), (vertical ? bar.Right : Math.Min(anchor.X, bar.Right)) - 2 * pad);
        var verticalWidth = Math.Min(Scale(96), maxWidth);
        var height = Math.Min(Scale(34), bar.Bottom - 2 * pad);
        if (maxWidth < Scale(vertical ? 39 : 64) || height < Scale(24)) return null;
        var maxY = (vertical ? Math.Min(anchor.Y, bar.Bottom) : bar.Bottom) - height - pad;
        if (maxY < pad) return null;
        var verticalX = Math.Clamp((bar.Right - verticalWidth) / 2 + ClampOffset(dx), pad, bar.Right - verticalWidth - pad);
        var y = Math.Clamp((vertical ? leftEdge ? pad : maxY : (bar.Bottom - height) / 2) + ClampOffset(dy), pad, maxY);

        // Other taskbar widgets are sibling HWNDs. Keep their rectangles clear
        // rather than raising ours over them; ignore Explorer's own containers.
        GetWindowThreadProcessId(taskbar, out var shellPid);
        var spans = new List<(int Start, int End)>();
        for (var other = FindWindowEx(taskbar, IntPtr.Zero, null, null); other != IntPtr.Zero;
            other = FindWindowEx(taskbar, other, null, null))
        {
            if (other == widget || !IsWindowVisible(other) ||
                GetWindowThreadProcessId(other, out var pid) == 0 || pid == shellPid ||
                !GetWindowRect(other, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top) continue;
            var start = new Point { X = rect.Left, Y = rect.Top };
            var end = new Point { X = rect.Right, Y = rect.Bottom };
            if (!ScreenToClient(taskbar, ref start) || !ScreenToClient(taskbar, ref end)) continue;
            if (vertical ? start.X < verticalX + verticalWidth && verticalX < end.X : start.Y < y + height && y < end.Y)
                spans.Add(vertical ? (start.Y, end.Y) : (start.X, end.X));
        }
        // Fit complete pool labels when possible. A bounded prefix and overflow
        // count keep the native window compact on crowded taskbars.
        var firstCount = Math.Min(vertical ? 1 : 8, pools.Length);
        for (var count = firstCount; count >= 0; count--)
        {
            var overflow = pools.Length - count;
            var measured = (int)Math.Ceiling(Measure(pools, count, overflow, height, vertical) + 2 * Scale(5));
            var width = vertical ? verticalWidth : Math.Min(maxWidth, Math.Max(Scale(64), measured));
            if (width > maxWidth || measured > width) continue;
            var maxX = Math.Min(anchor.X, bar.Right) - width - pad;
            var requested = vertical ? y : Math.Clamp((leftEdge ? pad : maxX) + ClampOffset(dx), pad, maxX);
            var free = FindSlot(requested, pad, vertical ? maxY : maxX, vertical ? height : width, pad, spans);
            if (free is null) continue;
            return new Layout(vertical ? verticalX : free.Value, vertical ? free.Value : y, width, height,
                vertical, free.Value != requested, count, overflow);
        }
        blocked = true;
        return null;
    }

    private static int? FindSlot(int requested, int min, int max, int length, int gap, List<(int Start, int End)> spans)
    {
        int? best = null;
        void Consider(int position)
        {
            if (position < min || position > max ||
                best is int current && Math.Abs(position - requested) >= Math.Abs(current - requested)) return;
            foreach (var (start, end) in spans)
                if (position < end + gap && start - gap < position + length) return;
            best = position;
        }

        Consider(requested);
        Consider(min);
        Consider(max);
        foreach (var (start, end) in spans)
        {
            Consider(start - length - gap);
            Consider(end + gap);
        }
        return best;
    }

    public void Dispose()
    {
        if (surface != IntPtr.Zero && IsWindow(surface)) DestroyWindow(surface);
        surface = IntPtr.Zero;
        if (callback is not null)
        {
            UnregisterClass("QuotaMonitor.Taskbar.Layered", GetModuleHandle(null));
            GC.KeepAlive(callback);
            callback = null;
        }
        icon = null;
        lastLayout = null;
        lastColumns = null;
        parent = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapSize { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Operation, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize;
        public int XPels, YPels;
        public uint Colors, Important;
    }
    private delegate IntPtr WindowProc(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        public uint Style;
        public WindowProc Proc;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Menu;
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
    }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClass(ref WindowClass cls);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr instance);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateWindowEx(
        int exStyle, string cls, string title, int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32")] private static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr target, IntPtr destination,
        ref BitmapSize size, IntPtr source, ref Point origin, uint key, ref Blend blend, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr source);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage,
        out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string? className, string? name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr window, ref Point point);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
}
