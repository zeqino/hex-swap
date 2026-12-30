using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HexSwap
{
    internal sealed class FloatingWindow : Window
    {
        readonly App app;
        FloatingOptions Settings { get { return app.options.Floating; } }
        readonly Border frame;
        readonly StackPanel roster, state;
        readonly ScrollViewer viewport;
        readonly Grid grip;
        readonly Dictionary<int, Tile> tiles = new Dictionary<int, Tile>();
        readonly DispatcherTimer dismiss = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        readonly TextBlock message;
        readonly Popup notice;
        internal Popup Notice { get { return notice; } }
        BenchLayout layout;
        bool stopping, dragging, moved;
        int snapX, snapY, dragScreen;
        Point start;
        PixelRect origin;
        MonitorBounds[] monitors;
        Button pressed;

        T Part<T>(string name) where T : class { return (T)frame.FindName(name); }
        Brush Tone(string key) { return (Brush)Resources[key]; }

        internal FloatingWindow(App app)
        {
            this.app = app;
            Title = "海克斯秒换 · 悬浮候补席";
            ShowActivated = ShowInTaskbar = false;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            UseLayoutRounding = SnapsToDevicePixels = true;
            FontFamily = app.window.FontFamily;
            FontSize = 12;
            Resources.MergedDictionaries.Add(app.window.Resources);
            frame = App.LoadView<Border>("Floating.xaml");
            Content = frame;
            FocusCue.Attach(this);
            grip = Part<Grid>("Grip");
            roster = Part<StackPanel>("Roster");
            viewport = Part<ScrollViewer>("Viewport");
            state = Part<StackPanel>("State");
            Part<Button>("Direction").Click += delegate { Turn(); };
            Part<Button>("Expand").Click += delegate { app.RestoreMain(); };
            PreviewMouseLeftButtonDown += BeginDrag;
            PreviewMouseMove += MoveDrag;
            PreviewMouseLeftButtonUp += EndDrag;
            LostMouseCapture += delegate { if (dragging && !IsMouseCaptured) FinishDrag(); };
            PreviewMouseWheel += Wheel;
            PreviewKeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Key == Key.Escape) app.engine.CancelReservation();
                else if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control) app.OpenWishlistWindow();
                else return;
                e.Handled = true;
            };
            ContextMenu = new ContextMenu { Background = Tone("OverlayBg"), Foreground = Tone("Ink"),
                Template = (ControlTemplate)frame.Resources["FloatingMenu"],
                BorderBrush = Tone("OuterEdge"), MinWidth = 184, FontFamily = FontFamily, FontSize = 12 };
            ContextMenuOpening += delegate { BuildMenu(); };
            ContextMenu.Opened += delegate { Fade(); };
            ContextMenu.Closed += delegate { Fade(); };
            MouseEnter += delegate { Fade(); };
            MouseLeave += delegate { Fade(); };
            DpiChanged += delegate { Dispatcher.BeginInvoke(new Action(delegate { if (IsVisible && !dragging) Reflow(); })); };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (!stopping)
                {
                    e.Cancel = true;
                    Dispatcher.BeginInvoke(new Action(delegate { if (!stopping && IsVisible) app.HideToTray(); }));
                }
            };
            message = new TextBlock { MaxWidth = 310, TextWrapping = TextWrapping.Wrap, FontSize = 12, FontFamily = FontFamily };
            notice = new Popup { PlacementTarget = frame, AllowsTransparency = true, IsHitTestVisible = false,
                Focusable = false, StaysOpen = true, PopupAnimation = PopupAnimation.Fade,
                Child = new Border { Background = Tone("OverlayBg"), BorderBrush = Tone("OuterEdge"), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(4), Child = message } };
            dismiss.Tick += delegate { CloseNotice(); };
        }

        void Fade()
        {
            double next = Settings.HoverOpaque && (IsMouseOver || ContextMenu.IsOpen) ? 1 : Settings.Opacity / 100.0;
            double from = Opacity;
            Opacity = next;
            if (SystemParameters.ClientAreaAnimation && IsVisible && next != from)
                BeginAnimation(OpacityProperty, new DoubleAnimation(from, next, TimeSpan.FromMilliseconds(110)) { FillBehavior = FillBehavior.Stop });
        }

        internal void Notify(string text, bool error)
        {
            if (!Settings.Notices || !IsVisible || (notice.IsOpen && message.Text == text)) return;
            dismiss.Stop();
            message.Text = text;
            message.Foreground = Tone(error ? "Danger" : "Mint");
            notice.Placement = Settings.Vertical ? PlacementMode.Right : PlacementMode.Bottom;
            notice.IsOpen = true;
            dismiss.Start();
        }

        void CloseNotice() { dismiss.Stop(); notice.IsOpen = false; }

        internal void Dismiss()
        {
            CloseNotice();
            ContextMenu.IsOpen = false;
            CancelPress();
            if (dragging) ReleaseMouseCapture();
            Hide();
        }

        internal void Shutdown()
        {
            stopping = true;
            Dismiss();
            Close();
        }

        void Turn()
        {
            CancelPress();
            app.ChangeFloating(delegate { Settings.Vertical = !Settings.Vertical; });
        }

        void Wheel(object sender, MouseWheelEventArgs e)
        {
            e.Handled = true;
            int step = Math.Sign(e.Delta);
            CancelPress();
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            {
                var sizes = FloatingOptions.Sizes;
                int index = Array.IndexOf(sizes, Settings.Size) + step;
                if (index >= 0 && index < sizes.Length) app.ChangeFloating(delegate { Settings.Size = sizes[index]; });
                return;
            }
            double delta = step * (layout.Portrait + 6);
            if (Settings.Vertical) viewport.ScrollToVerticalOffset(viewport.VerticalOffset - delta);
            else viewport.ScrollToHorizontalOffset(viewport.HorizontalOffset - delta);
        }

        void BeginDrag(object sender, MouseButtonEventArgs e)
        {
            start = PointToScreen(e.GetPosition(this));
            var hit = e.OriginalSource as DependencyObject;
            while (hit != null && hit != this && !(hit is Button)) hit = VisualTreeHelper.GetParent(hit);
            pressed = hit as Button;
            if (pressed != null) return;
            e.Handled = true;
            if (grip.IsMouseOver && e.ClickCount == 2) { Turn(); return; }
            if (Settings.Locked) return;
            origin = layout.Rect;
            snapX = snapY = 0;
            dragScreen = -1;
            moved = false;
            dragging = CaptureMouse();
        }

        void CancelPress()
        {
            var target = pressed;
            pressed = null;
            if (target != null && target.IsMouseCaptured) target.ReleaseMouseCapture();
        }

        bool OutsideThreshold(Point p)
        {
            Vector distance = PresentationSource.FromVisual(this).CompositionTarget.TransformFromDevice.Transform(p - start);
            return Math.Abs(distance.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                   Math.Abs(distance.Y) >= SystemParameters.MinimumVerticalDragDistance;
        }

        void MoveDrag(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || (!dragging && pressed == null)) return;
            var point = PointToScreen(e.GetPosition(this));
            if (!moved && !OutsideThreshold(point)) return;
            if (!dragging) { CancelPress(); return; }
            if (monitors == null || origin.Width == 0 || origin.Height == 0) return;
            int index = WindowPlacement.FindNearestMonitorIndex(point.X, point.Y, monitors);
            if (index < 0) return;
            if (dragScreen != index) { snapX = snapY = 0; dragScreen = index; }
            if (!moved) CloseNotice();
            moved = true;
            var screen = monitors[index];
            var area = screen.WorkArea;
            var next = BenchLayout.Measure(screen, Settings, roster.Children.Count);
            int x = (int)Math.Round(point.X - (start.X - origin.Left) * next.Rect.Width / origin.Width);
            int y = (int)Math.Round(point.Y - (start.Y - origin.Top) * next.Rect.Height / origin.Height);
            if (Settings.Snap)
            {
                x = BenchLayout.SnapAxis(x, area.Left, area.Right - next.Rect.Width, screen.DpiX, ref snapX);
                y = BenchLayout.SnapAxis(y, area.Top, area.Bottom - next.Rect.Height, screen.DpiY, ref snapY);
            }
            next.Place(screen, x, y);
            Settings.Anchor = next.Capture(screen);
            Apply(screen, next);
        }

        void EndDrag(object sender, MouseButtonEventArgs e)
        {
            if (pressed != null && OutsideThreshold(PointToScreen(e.GetPosition(this)))) CancelPress();
            pressed = null;
            if (dragging) { e.Handled = true; ReleaseMouseCapture(); FinishDrag(); }
        }

        void FinishDrag()
        {
            if (!dragging) return;
            dragging = false;
            if (moved) app.Save();
            moved = false;
        }

        internal void Reflow()
        {
            monitors = app.GetMonitors();
            var point = Settings.Anchor;
            var seed = layout.Rect.Width > 0 ? layout.Rect : app.GetWindowPixelRect() ?? new PixelRect();
            int index = WindowPlacement.FindNearestMonitorIndex(point == null ? seed.Left : point.X,
                point == null ? seed.Top : point.Y, monitors);
            if (index < 0) return;
            var screen = monitors[index];
            var next = BenchLayout.Measure(screen, Settings, roster.Children.Count);
            if (point != null) next.Restore(screen, point);
            else
            {
                next.Place(screen, seed.Left, seed.Top);
                Settings.Anchor = next.Capture(screen);
            }
            Apply(screen, next);
        }

        void Apply(MonitorBounds screen, BenchLayout next)
        {
            bool v = Settings.Vertical;
            var axis = v ? Orientation.Vertical : Orientation.Horizontal;
            Part<StackPanel>("Axis").Orientation = roster.Orientation = axis;
            Part<StackPanel>("Actions").Orientation = v ? Orientation.Horizontal : Orientation.Vertical;
            var middle = Part<Grid>("Middle");
            middle.Margin = v ? new Thickness(0,6,0,6) : new Thickness(6,0,6,0);
            middle.Width = v ? Double.NaN : next.Viewport;
            middle.Height = v ? next.Viewport : Double.NaN;
            grip.Width = v ? 48 : 16;
            grip.Height = v ? 16 : 48;
            var dots = Part<UniformGrid>("Dots");
            dots.Columns = v ? 3 : 2;
            dots.Rows = v ? 2 : 3;
            dots.Width = dots.Columns * 6;
            dots.Height = dots.Rows * 6;
            viewport.HorizontalScrollBarVisibility = v ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Hidden;
            viewport.VerticalScrollBarVisibility = v ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled;
            for (int i = 0; i < roster.Children.Count; i++)
            {
                var b = (Button)roster.Children[i];
                b.Width = b.Height = next.Portrait;
                b.Margin = i == 0 ? new Thickness() : v ? new Thickness(0,6,0,0) : new Thickness(6,0,0,0);
            }
            layout = next;
            Width = next.Rect.Width * 96.0 / screen.DpiX;
            Height = next.Rect.Height * 96.0 / screen.DpiY;
            if (!IsVisible) new WindowInteropHelper(this).EnsureHandle();
            App.PlaceWindow(this, next.Rect);
        }

        internal void Sync(bool connectedBefore)
        {
            var e = app.engine;
            bool v = Settings.Vertical;
            Topmost = Settings.Topmost;
            if (!Settings.Notices) CloseNotice();
            Fade();
            bool paused = app.options.AutoWishlist && e.WishlistPausedForMatch;
            grip.Cursor = Settings.Locked ? Cursors.Arrow : Cursors.SizeAll;
            grip.ToolTip = (Settings.Locked ? "位置已锁定" : "拖动移动") + " · 双击切换方向 · 右键设置";
            var turn = Part<Button>("Direction");
            turn.Foreground = Tone(paused ? "Gold" : "Dim");
            turn.ToolTip = (v ? "切换横排" : "切换竖排") + (paused ? " · 本局自动预约已暂停（右键恢复）" : "");
            AutomationProperties.SetName(turn, (string)turn.ToolTip);
            Part<Path>("DirectionIcon").Data = Geometry.Parse(v ? "M0 7H14 M4 3L0 7 4 11 M10 3L14 7 10 11" : "M7 0V14 M3 4L7 0 11 4 M3 10L7 14 11 10");
            var pause = Part<Path>("Paused");
            pause.HorizontalAlignment = v ? HorizontalAlignment.Right : HorizontalAlignment.Center;
            pause.VerticalAlignment = v ? VerticalAlignment.Center : VerticalAlignment.Bottom;
            pause.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
            int[] ids = e.Error == 0 && e.Phase == "ChampSelect" && e.Supported ? e.Bench : new int[0];
            bool changed = roster.Orientation != (v ? Orientation.Vertical : Orientation.Horizontal) ||
                !ids.SequenceEqual(roster.Children.Cast<Button>().Select(b => (int)b.Tag));
            if (changed)
            {
                CancelPress();
                if (roster.Orientation != (v ? Orientation.Vertical : Orientation.Horizontal)) CloseNotice();
                for (int i = roster.Children.Count - 1; i >= 0; --i)
                {
                    int id = (int)((Button)roster.Children[i]).Tag;
                    if (i < ids.Length && ids[i] == id) continue;
                    tiles.Remove(id);
                    roster.Children.RemoveAt(i);
                }
                for (int i = 0; i < ids.Length; i++)
                {
                    int id = ids[i];
                    if (tiles.ContainsKey(id)) continue;
                    var tile = new Tile(this, id);
                    tiles.Add(id, tile);
                    roster.Children.Insert(i, tile.Button);
                }
            }
            state.Visibility = ids.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            viewport.Visibility = ids.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (ids.Length == 0) RenderState(connectedBefore);
            if (!IsVisible || changed || lastSize != Settings.Size || Settings.Anchor == null)
            {
                lastSize = Settings.Size;
                Reflow();
            }
            if (!IsVisible) Show();
        }
        int lastSize;

        void RenderState(bool connectedBefore)
        {
            var e = app.engine;
            bool fault = e.Error != 0 && e.Error != -1 && e.Error != -5 && e.Error != -6;
            bool reconnect = e.Error != 0 && connectedBefore;
            bool selecting = e.Phase == "ChampSelect" && e.Supported;
            string label = fault ? "连接异常" : reconnect ? "正在重连" : e.Error != 0 ? "等待客户端" : selecting ? "暂无候补" : "等待选人";
            var symbol = Part<Path>("Symbol");
            symbol.Data = Geometry.Parse(fault ? "M7 0L14 13H0Z M7 5V8 M7 10V11" :
                reconnect ? "M13 6A6 6 0 1 0 12 10 M9 6H13V2" :
                e.Error != 0 ? "M1 1H15V11H1Z M8 11V14 M4 14H12" :
                selecting ? "M1 1H6V6H1Z M9 1H14V6H9Z M1 9H6V14H1Z M9 9H14V14H9Z" :
                "M7 1A6 6 0 1 0 7 13A6 6 0 1 0 7 1 M7 4V7L10 9");
            symbol.Stroke = Tone(fault ? "Danger" : e.Error != 0 ? "Gold" : "Mint");
            var caption = Part<TextBlock>("Caption");
            caption.Text = label;
            caption.Foreground = Tone("Ink");
            caption.Visibility = Settings.Vertical ? Visibility.Collapsed : Visibility.Visible;
            state.ToolTip = label + " · " + ((TextBlock)app.window.FindName("Reason")).Text;
            AutomationProperties.SetName(state, (string)state.ToolTip);
        }

        sealed class Tile
        {
            public readonly Button Button;
            public readonly Border Image, Shade, Rank, Reserved;
            public readonly TextBlock Number, Seconds;
            public Tile(FloatingWindow window, int id)
            {
                Image = new Border { CornerRadius = new CornerRadius(7) };
                Seconds = new TextBlock { FontSize = 12, Foreground = Brushes.White, FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                Typography.SetNumeralAlignment(Seconds, FontNumeralAlignment.Tabular);
                Shade = new Border { Background = new SolidColorBrush(Color.FromArgb(146, 9, 16, 22)),
                    CornerRadius = Image.CornerRadius, Child = Seconds };
                Number = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, Foreground = window.Tone("Field") };
                Rank = new Border { Background = window.Tone("Gold"), CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Right,
                    Padding = new Thickness(2,0,2,0), Child = Number };
                Reserved = new Border { Background = window.Tone("Mint"), Height = 4, Margin = new Thickness(4,0,4,1),
                    CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Bottom };
                var layers = new Grid { Margin = new Thickness(-1), IsHitTestVisible = false };
                layers.Children.Add(Image);
                layers.Children.Add(Shade);
                layers.Children.Add(Rank);
                layers.Children.Add(Reserved);
                Button = new Button { Tag = id, Content = layers, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    VerticalContentAlignment = VerticalAlignment.Stretch, Style = (Style)window.frame.Resources["TileStyle"] };
                ToolTipService.SetInitialShowDelay(Button, 300);
                ToolTipService.SetShowOnDisabled(Button, true);
                Button.Click += async delegate {
                    if (window.IsVisible && Button.IsEnabled && window.roster.Children.Contains(Button))
                        await window.app.engine.Swap(id);
                };
            }
        }

        internal void UpdateHero(int id, Brush image, bool enabled, int remaining, int rank, bool reserved, string hint)
        {
            Tile tile;
            if (!tiles.TryGetValue(id, out tile)) return;
            tile.Button.IsEnabled = enabled;
            tile.Image.Background = image;
            tile.Image.BorderBrush = rank > 0 ? Tone("Gold") : Brushes.Transparent;
            tile.Image.BorderThickness = new Thickness(rank > 0 ? 1.5 : 0);
            tile.Rank.Visibility = rank > 0 ? Visibility.Visible : Visibility.Collapsed;
            tile.Number.Text = "#" + rank;
            tile.Shade.Visibility = remaining > 0 ? Visibility.Visible : Visibility.Collapsed;
            tile.Seconds.Margin = new Thickness(0, rank > 0 ? 7 : 0, 0, 0);
            tile.Seconds.Text = remaining + "s";
            tile.Reserved.Visibility = reserved ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled) hint = app.heroes.Name(id) + (rank > 0 ? " · 心愿 #" + rank : "") +
                (remaining > 0 ? " · 冷却剩余 " + remaining + " 秒" : "") +
                " · 暂不可换 · " + (app.engine.Pending != 0 ? "等待客户端确认" : "请等待换人就绪");
            if (reserved && rank > 0 && !app.engine.ReservedByWishlist) hint = "心愿 #" + rank + " · " + hint;
            tile.Button.ToolTip = hint;
            AutomationProperties.SetName(tile.Button, hint);
        }

        MenuItem Item(ItemsControl parent, string title, Action run, bool? check = null)
        {
            var item = new MenuItem { Header = title, IsCheckable = check.HasValue, IsChecked = check == true,
                Style = (Style)frame.Resources["MenuEntry"] };
            if (run != null) item.Click += delegate { run(); };
            parent.Items.Add(item);
            return item;
        }

        internal void BuildMenu()
        {
            var s = Settings;
            var menu = ContextMenu;
            int index = WindowPlacement.FindNearestMonitorIndex(layout.Rect.Left, layout.Rect.Top, monitors);
            if (index >= 0) menu.MaxHeight = Math.Max(120, monitors[index].WorkArea.Height * 96.0 / monitors[index].DpiY - 12);
            menu.Items.Clear();
            Item(menu, "恢复主窗口", app.RestoreMain);
            Item(menu, s.Vertical ? "切换横排" : "切换竖排", Turn);
            Item(menu, "窗口置顶", () => app.ChangeFloating(() => s.Topmost = !s.Topmost), s.Topmost);
            Item(menu, "边缘吸附", () => app.ChangeFloating(() => s.Snap = !s.Snap), s.Snap);
            Item(menu, "锁定位置", () => app.ChangeFloating(() => s.Locked = !s.Locked), s.Locked);
            var size = Item(menu, "头像大小 · " + s.Size, null);
            foreach (int n in FloatingOptions.Sizes) Item(size, n + " DIP", () => app.ChangeFloating(() => s.Size = n), s.Size == n);
            var opacity = Item(menu, "不透明度 · " + s.Opacity + "%", null);
            foreach (int n in FloatingOptions.Opacities) Item(opacity, n + "%", () => app.ChangeFloating(() => s.Opacity = n), s.Opacity == n);
            Item(opacity, "悬停时完全不透明", () => app.ChangeFloating(() => s.HoverOpaque = !s.HoverOpaque), s.HoverOpaque);
            menu.Items.Add(new Separator { Style = (Style)frame.Resources["DividerStyle"] });
            Item(menu, "管理心愿单", () => app.OpenWishlistWindow());
            Item(menu, "心愿单自动预约", app.ToggleAutoWishlist, app.options.AutoWishlist);
            var engine = app.engine;
            Item(menu, engine.WishlistPausedForMatch ? "恢复本局自动预约" : "暂停本局自动预约", delegate {
                if (engine.WishlistPausedForMatch) engine.ResumeWishlistForMatch();
                else engine.PauseWishlistForMatch();
            }).IsEnabled = app.options.AutoWishlist && engine.Supported && engine.Phase == "ChampSelect";
            Item(menu, "延迟换人设置", app.OpenFloatingDelay);
            menu.Items.Add(new Separator { Style = (Style)frame.Resources["DividerStyle"] });
            Item(menu, "操作提示", () => app.ChangeFloating(() => s.Notices = !s.Notices), s.Notices);
            Item(menu, "仅选人时显示", () => app.ChangeFloating(() => s.SelectOnly = !s.SelectOnly), s.SelectOnly);
            Item(menu, "重置悬浮窗", () => app.ChangeFloating(delegate {
                layout = new BenchLayout();
                app.options.Floating = new FloatingOptions { Enabled = true };
            }));
            Item(menu, "隐藏到托盘", app.HideToTray);
        }
    }
}
