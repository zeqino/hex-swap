using System;
using System.Drawing;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace HexSwap
{
    internal sealed partial class App
    {
        readonly FloatingVisibility visibility = new FloatingVisibility();
        internal FloatingWindow Strip { get; private set; }
        Forms.NotifyIcon tray;
        Popup delayPopup;

        internal void StartFloating()
        {
            // Create the main HWND for placement and shutdown, without flashing or activating it.
            if (!window.IsLoaded && new WindowInteropHelper(window).Handle == IntPtr.Zero)
                new WindowInteropHelper(window).EnsureHandle();
            SetMoreMenuOpen(false);
            SetDelayPopoverOpen(false);
            if (wishlistWindow != null) wishlistWindow.Close();
            if (helpWindow != null) helpWindow.Close();
            if (Strip == null) Strip = new FloatingWindow(this);
            if (tray == null)
            {
                tray = new Forms.NotifyIcon { Text = "海克斯秒换 · 双击恢复主窗口",
                    Icon = Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location) ?? SystemIcons.Application };
                tray.DoubleClick += delegate { RestoreMain(); };
                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("恢复主窗口", null, delegate { RestoreMain(); });
                menu.Items.Add("退出", null, delegate { window.Close(); });
                tray.ContextMenuStrip = menu;
            }
            tray.Visible = true;
            visibility.Hidden = false;
            bool changed = !options.Floating.Enabled;
            options.Floating.Enabled = true;
            if (window.IsVisible)
            {
                positionSaveTimer.Stop();
                RecordWindowPosition(false);
                window.Hide();
            }
            SyncFloating();
            UpdateTimers(false);
            if (changed) Save();
        }

        internal void RestoreMain()
        {
            if (windowClosed) return;
            options.Floating.Enabled = false;
            SyncFloating();
            if (tray != null) tray.Visible = false;
            window.WindowState = WindowState.Normal;
            window.Show();
            EnsureWindowOnScreen();
            if (window.ShowActivated) window.Activate();
            Save();
        }

        internal void HideToTray()
        {
            visibility.Hidden = true;
            SyncFloating();
        }

        void SyncFloating()
        {
            visibility.Observe(engine);
            if (Strip == null || windowClosed) return;
            if (!visibility.ShouldShow(options.Floating))
            {
                if (Strip.IsVisible)
                {
                    if (delayPopup != null) delayPopup.IsOpen = false;
                    if (wishlistWindow != null && wishlistWindow.Owner == Strip) wishlistWindow.Close();
                    Strip.Dismiss();
                }
                return;
            }
            Strip.Sync(visibility.ConnectedBefore);
        }

        internal void ChangeFloating(Action change)
        {
            change();
            SyncFloating();
            UpdateTimers(false);
            Save();
        }

        internal void ToggleAutoWishlist()
        {
            options.AutoWishlist = !options.AutoWishlist;
            Log(options.AutoWishlist ? "已开启心愿单自动预约" : "已关闭心愿单自动预约", false);
            Save();
            engine.UpdateWishlist();
        }

        internal void OpenFloatingDelay()
        {
            if (delayPopup != null) return;
            if (!Strip.IsVisible) return;
            // Borrow the actual editor (including validation, presets and commit handlers).
            var layer = Find<Grid>("DelayPopoverLayer");
            var card = Find<Border>("DelayPopover");
            var oldMargin = card.Margin;
            layer.Children.Remove(card);
            card.Margin = new Thickness(0);
            TextBlock.SetFontFamily(card, window.FontFamily);
            var popup = new Popup { PlacementTarget = (UIElement)Strip.Content, Placement = PlacementMode.Bottom,
                AllowsTransparency = true, StaysOpen = false, Child = card };
            popup.Resources.MergedDictionaries.Add(window.Resources);
            delayPopup = popup;
            KeyEventHandler escape = delegate(object s, KeyEventArgs e) {
                if (e.Key != Key.Escape) return;
                if (HasUncommittedDelayEdit()) RevertDelayInputs();
                else popup.IsOpen = false;
                e.Handled = true;
            };
            card.PreviewKeyDown += escape;
            popup.Closed += delegate {
                card.PreviewKeyDown -= escape;
                CommitDelayRange();
                popup.Child = null;
                card.Margin = oldMargin;
                layer.Children.Add(card);
                delayPopup = null;
            };
            popup.IsOpen = true;
            Find<CheckBox>("DelaySwap").Focus();
        }

        void DisposeFloating()
        {
            if (delayPopup != null) delayPopup.IsOpen = false;
            if (Strip != null) Strip.Shutdown();
            if (tray == null) return;
            tray.Visible = false;
            tray.ContextMenuStrip.Dispose();
            tray.Icon.Dispose();
            tray.Dispose();
            tray = null;
        }
    }
}
