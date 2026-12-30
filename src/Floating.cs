using System;
using System.Collections.Generic;

namespace HexSwap
{
    // Coordinates are physical pixels, measured at the edge that stays fixed as the roster grows.
    public sealed class BenchAnchor
    {
        public int X { get; set; }
        public int Y { get; set; }
        public bool Right { get; set; }
        public bool Bottom { get; set; }
    }

    public sealed class FloatingOptions
    {
        internal static readonly int[] Sizes = { 32, 38, 44, 50, 56 };
        internal static readonly int[] Opacities = { 100, 95, 90, 80, 70, 60 };
        public bool Enabled { get; set; }
        public bool Vertical { get; set; }
        public bool Topmost { get; set; }
        public bool Snap { get; set; }
        public bool Locked { get; set; }
        public bool HoverOpaque { get; set; }
        public bool Notices { get; set; }
        public bool SelectOnly { get; set; }
        public int Size { get; set; }
        public int Opacity { get; set; }
        public BenchAnchor Row { get; set; }
        public BenchAnchor Column { get; set; }
        internal BenchAnchor Anchor
        {
            get { return Vertical ? Column : Row; }
            set { if (Vertical) Column = value; else Row = value; }
        }

        public FloatingOptions()
        {
            Topmost = Snap = HoverOpaque = Notices = true;
            Size = 44;
            Opacity = 95;
        }

        internal void Normalize()
        {
            if (Array.IndexOf(Sizes, Size) < 0) Size = 44;
            if (Array.IndexOf(Opacities, Opacity) < 0) Opacity = 95;
        }

        // Invalid new fields must not discard unrelated automation preferences on upgrade.
        internal static FloatingOptions Read(object raw)
        {
            var result = new FloatingOptions();
            var values = raw as IDictionary<string, object>;
            if (values == null) return result;
            foreach (var field in typeof(FloatingOptions).GetProperties())
            {
                object value;
                if (!values.TryGetValue(field.Name, out value)) continue;
                if (field.PropertyType == typeof(BenchAnchor))
                {
                    var point = value as IDictionary<string, object>;
                    object x, y, right, bottom;
                    if (point == null || !point.TryGetValue("X", out x) || !(x is int) ||
                        !point.TryGetValue("Y", out y) || !(y is int) ||
                        WindowPlacement.IsMinimizedCoordinate((int)x, (int)y)) continue;
                    value = new BenchAnchor { X = (int)x, Y = (int)y,
                        Right = point.TryGetValue("Right", out right) && Equals(right, true),
                        Bottom = point.TryGetValue("Bottom", out bottom) && Equals(bottom, true) };
                }
                if (field.PropertyType.IsInstanceOfType(value)) field.SetValue(result, value, null);
            }
            result.Normalize();
            return result;
        }
    }

    internal sealed class FloatingVisibility
    {
        public bool Hidden { get; set; }
        public bool Selecting { get; private set; }
        public bool InGame { get; private set; }
        public bool ConnectedBefore { get; private set; }

        public void Observe(Engine engine)
        {
            // Transport errors clear Phase in Engine. Wait for a real flow before changing visibility.
            if (engine.Error != 0 || String.IsNullOrEmpty(engine.Phase)) return;
            ConnectedBefore = true;
            Selecting = engine.Phase == "ChampSelect" && engine.Supported;
            InGame = Engine.IsInGamePhase(engine.Phase);
        }

        public bool ShouldShow(FloatingOptions options)
        {
            return options.Enabled && !Hidden && !InGame && (!options.SelectOnly || Selecting);
        }
    }

    internal struct BenchLayout
    {
        // 8 inset + 16 grip + 6 gap + viewport + 6 gap + 24 actions + 8 inset.
        public const int Chrome = 68;
        public int Portrait, Viewport;
        public PixelRect Rect;

        static int Pixels(double dips, uint dpi) { return (int)Math.Round(dips * dpi / 96); }

        public static BenchLayout Measure(MonitorBounds screen, FloatingOptions options, int count)
        {
            bool v = options.Vertical;
            int available = (int)Math.Floor(v ? screen.WorkArea.Height * 96.0 / screen.DpiY
                : screen.WorkArea.Width * 96.0 / screen.DpiX) - 16 - Chrome;
            int size = options.Size;
            if (count > 0)
                size = Math.Min(size, Math.Max(Math.Max(32, size - 12), (available + 6) / count - 6));
            int desired = count > 0 ? (size + 6) * count - 6 : v ? 32 : 92;
            int viewport = Math.Max(1, Math.Min(desired, available));
            int length = Chrome + viewport, breadth = 16 + Math.Max(size, 48);
            int w = Math.Min(screen.WorkArea.Width, Pixels(v ? breadth : length, screen.DpiX));
            int h = Math.Min(screen.WorkArea.Height, Pixels(v ? length : breadth, screen.DpiY));
            return new BenchLayout { Portrait = size, Viewport = viewport, Rect = new PixelRect(0, 0, w, h) };
        }

        public BenchAnchor Capture(MonitorBounds screen)
        {
            var area = screen.WorkArea;
            bool right = area.Right - Rect.Right < Rect.Left - area.Left;
            bool bottom = area.Bottom - Rect.Bottom < Rect.Top - area.Top;
            return new BenchAnchor { X = right ? Rect.Right - 1 : Rect.Left, Right = right,
                Y = bottom ? Rect.Bottom - 1 : Rect.Top, Bottom = bottom };
        }

        public void Restore(MonitorBounds screen, BenchAnchor point)
        {
            Place(screen, point.X - (point.Right ? Rect.Width - 1.0 : 0),
                point.Y - (point.Bottom ? Rect.Height - 1.0 : 0));
        }

        public void Place(MonitorBounds screen, double x, double y)
        {
            var area = screen.WorkArea;
            int left = (int)Math.Max(area.Left, Math.Min(x, area.Right - Rect.Width));
            int top = (int)Math.Max(area.Top, Math.Min(y, area.Bottom - Rect.Height));
            Rect = new PixelRect(left, top, left + Rect.Width, top + Rect.Height);
        }

        // Distances use the unsnapped cursor trajectory, not the last snapped window origin.
        internal static int SnapAxis(int origin, int min, int max, uint dpi, ref int edge)
        {
            if (edge < 0 && origin - min > Pixels(20, dpi)) edge = 0;
            if (edge > 0 && max - origin > Pixels(20, dpi)) edge = 0;
            if (edge == 0)
            {
                if (origin - min <= Pixels(12, dpi)) edge = -1;
                else if (max - origin <= Pixels(12, dpi)) edge = 1;
            }
            return edge < 0 ? min + Pixels(8, dpi) : edge > 0 ? max - Pixels(8, dpi) : origin;
        }
    }
}
