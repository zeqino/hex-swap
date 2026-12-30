using System;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace HexSwap
{
    public static class FocusCue
    {
        public static readonly DependencyProperty ShowFocusVisualProperty =
            DependencyProperty.RegisterAttached(
                "ShowFocusVisual",
                typeof(bool),
                typeof(FocusCue),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

        static readonly DependencyProperty IsAttachedProperty =
            DependencyProperty.RegisterAttached(
                "IsAttached",
                typeof(bool),
                typeof(FocusCue),
                new PropertyMetadata(false));

        public static bool GetShowFocusVisual(DependencyObject element)
        {
            return element != null && (bool)element.GetValue(ShowFocusVisualProperty);
        }

        public static void SetShowFocusVisual(DependencyObject element, bool value)
        {
            if (element != null) element.SetValue(ShowFocusVisualProperty, value);
        }

        public static void Attach(Window window)
        {
            if (window == null || (bool)window.GetValue(IsAttachedProperty)) return;
            window.SetValue(IsAttachedProperty, true);
            SetShowFocusVisual(window, false);

            window.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnWindowPreviewKeyDown), true);
            window.AddHandler(UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler(OnWindowPreviewMouseDown), true);
            window.AddHandler(UIElement.PreviewTouchDownEvent, new EventHandler<TouchEventArgs>(OnWindowPreviewTouchDown), true);
            window.AddHandler(UIElement.PreviewStylusDownEvent, new StylusDownEventHandler(OnWindowPreviewStylusDown), true);

            window.Deactivated += OnWindowDeactivated;
            window.StateChanged += OnWindowStateChanged;
        }

        public static void ClearControlFocus(Window window)
        {
            if (window == null) return;
            SetShowFocusVisual(window, false);
            var focused = FocusManager.GetFocusedElement(window) as DependencyObject;
            if (focused != null && !IsInsideTextBox(focused))
            {
                FocusManager.SetFocusedElement(window, null);
                if (Keyboard.FocusedElement == focused)
                    Keyboard.ClearFocus();
            }
        }

        internal static bool IsKeyboardNavigationKey(Key key, ModifierKeys modifiers, bool inTextBox)
        {
            switch (key)
            {
                case Key.None:
                case Key.LeftShift:
                case Key.RightShift:
                case Key.LeftCtrl:
                case Key.RightCtrl:
                case Key.LeftAlt:
                case Key.RightAlt:
                case Key.LWin:
                case Key.RWin:
                case Key.Escape:
                case Key.CapsLock:
                case Key.NumLock:
                case Key.Scroll:
                case Key.PrintScreen:
                case Key.Pause:
                case Key.ImeProcessed:
                case Key.DeadCharProcessed:
                    return false;

                case Key.Tab:
                case Key.F1:
                case Key.F6:
                case Key.F10:
                    return true;

                case Key.Left:
                case Key.Right:
                case Key.Up:
                case Key.Down:
                case Key.Home:
                case Key.End:
                case Key.PageUp:
                case Key.PageDown:
                case Key.Space:
                case Key.Enter:
                    return !inTextBox;
            }

            if ((modifiers & ModifierKeys.Alt) != 0) return true;
            if (key == Key.W && (modifiers & ModifierKeys.Control) != 0) return true;
            return false;
        }

        static bool IsInsideTextBox(DependencyObject element)
        {
            var current = element;
            while (current != null)
            {
                if (current is TextBoxBase) return true;
                current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        static void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            var window = sender as Window;
            if (window == null || e == null) return;
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            bool inTextBox = IsInsideTextBox(e.OriginalSource as DependencyObject) ||
                IsInsideTextBox(Keyboard.FocusedElement as DependencyObject);
            if (IsKeyboardNavigationKey(key, Keyboard.Modifiers, inTextBox))
                SetShowFocusVisual(window, true);
        }

        static void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            var window = sender as Window;
            if (window != null) SetShowFocusVisual(window, false);
        }

        static void OnWindowPreviewTouchDown(object sender, TouchEventArgs e)
        {
            var window = sender as Window;
            if (window != null) SetShowFocusVisual(window, false);
        }

        static void OnWindowPreviewStylusDown(object sender, StylusDownEventArgs e)
        {
            var window = sender as Window;
            if (window != null) SetShowFocusVisual(window, false);
        }

        static void OnWindowDeactivated(object sender, EventArgs e)
        {
            var window = sender as Window;
            if (window != null) SetShowFocusVisual(window, false);
        }

        static void OnWindowStateChanged(object sender, EventArgs e)
        {
            var window = sender as Window;
            if (window == null) return;
            if (window.WindowState == WindowState.Minimized)
            {
                SetShowFocusVisual(window, false);
            }
            else if (window.WindowState == WindowState.Normal && !GetShowFocusVisual(window))
            {
                ClearControlFocus(window);
            }
        }
    }
}
