using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace HexSwap
{
    internal sealed class WishlistWindow : Window
    {
        const int MaxSearchDisplay = 24;
        const double SearchRowHeight = 36.0;
        const double SearchRowGap = 4.0;
        internal const double PreferredWidthDip = 428.0;
        internal const double PreferredHeightDip = 460.0;
        internal const double MinWidthDip = 360.0;
        internal const double MinHeightDip = 340.0;

        static readonly FontFamily MonoFont = new FontFamily("Consolas");
        static readonly Brush SurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x23, 0x2F)));
        static readonly Brush DividerBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0x3B, 0x49)));
        static readonly Brush OuterEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x30, 0x42, 0x52)));
        static readonly Brush InkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xED, 0xF5, 0xFB)));
        static readonly Brush FallbackPortraitBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2F, 0x4F, 0x4F)));
        static readonly Brush FallbackMintBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x66, 0xEA, 0xD4)));
        static readonly Brush FallbackDimBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xA1, 0xB5, 0xC7)));
        static readonly Brush FallbackGoldBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC8, 0x8C)));
        static readonly Brush FallbackDangerBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0x8B, 0x82)));
        static readonly Brush FallbackDangerHoverBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x23, 0x29)));
        static readonly Brush FallbackFieldBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x21)));
        static readonly Brush FallbackControlEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x70, 0x89, 0x9E)));

        static Brush Freeze(SolidColorBrush brush)
        {
            brush.Freeze();
            return brush;
        }

        enum RowFocusKind { None, Top, Up, Down, Delete }

        sealed class RowButtons
        {
            public Button Reorder, Delete;
            public Border Row;
        }

        readonly Window ownerWindow;
        readonly Options options;
        readonly HeroCatalog heroes;
        readonly Engine engine;
        readonly Action onChanged;
        readonly Func<MonitorBounds[]> getMonitors;
        readonly Func<PixelRect?> getOwnerRect;
        readonly Func<Action<Window, PixelRect>> getApplyChildRect;
        readonly DispatcherTimer searchDebounceTimer = new DispatcherTimer();
        readonly DispatcherTimer clearConfirmTimer = new DispatcherTimer();
        readonly DispatcherTimer dragScrollTimer = new DispatcherTimer();
        readonly Dictionary<int, List<Border>> portraitBorders = new Dictionary<int, List<Border>>();
        readonly Dictionary<int, RowButtons> wishlistRowButtons = new Dictionary<int, RowButtons>();
        readonly Dictionary<int, Button> searchAddButtons = new Dictionary<int, Button>();

        internal int SearchDebounceMs = 80;
        internal int ClearConfirmTimeoutMs = 3000;
        internal int WishlistRebuildCount { get; private set; }
        internal int SearchRebuildCount { get; private set; }
        internal bool IsClearConfirming { get { return confirmingClear; } }

        internal readonly Border SearchFrame;
        internal readonly TextBox SearchBox;
        internal readonly Button ClearSearchButton;
        internal readonly Button BrowseButton;
        internal readonly TextBlock SearchPlaceholder;
        internal readonly ScrollViewer SearchScroll;
        internal readonly ScrollViewer WishlistScroll;
        internal readonly Border SearchDivider;
        internal readonly CheckBox AutoToggle;
        internal readonly StackPanel SearchResultsPanel;
        internal readonly StackPanel WishlistItemsPanel;
        internal readonly TextBlock CountLabel;
        internal readonly TextBlock EmptyLabel;
        internal readonly Button ClearAllButton;
        internal readonly Border PausedBanner;
        internal readonly Button ResumeButton;
        internal readonly Button CloseButton;

        readonly RowDefinition titleRow;
        readonly Grid titleBar;
        readonly Border toggleSection;
        readonly StackPanel searchSection;
        readonly Grid listSection;
        readonly RowDefinition listHeaderRow;

        readonly Brush mintBrush;
        readonly Brush dimBrush;
        readonly Brush goldBrush;
        readonly Brush dangerBrush;
        readonly Brush dangerHoverBrush;
        readonly Brush fieldBrush;
        readonly Brush controlEdgeBrush;

        bool updatingToggle;
        bool browseAll;
        bool confirmingClear;
        int[] lastRenderedWishlist;
        bool lastRenderedAuto;
        bool lastRenderedPaused;
        int dragHeroId, dragStartIndex, dragInsertIndex = -1;
        Point dragStartPoint, dragPoint;
        bool dragActive;
        Border dragCueRow;
        IInputElement dragCaptureTarget;

        Brush BrushOf(string key, Brush fallback)
        {
            var found = TryFindResource(key) as Brush;
            return found ?? fallback;
        }

        public WishlistWindow(Window owner, Options options, HeroCatalog heroes, Engine engine, Action onChanged,
            Func<MonitorBounds[]> getMonitors = null, Func<PixelRect?> getOwnerRect = null,
            Func<Action<Window, PixelRect>> getApplyChildRect = null)
        {
            ownerWindow = owner;
            this.options = options;
            this.heroes = heroes;
            this.engine = engine;
            this.onChanged = onChanged;
            this.getMonitors = getMonitors;
            this.getOwnerRect = getOwnerRect;
            this.getApplyChildRect = getApplyChildRect;

            foreach (DictionaryEntry entry in owner.Resources)
                Resources[entry.Key] = entry.Value;

            mintBrush = BrushOf("Mint", FallbackMintBrush);
            dimBrush = BrushOf("Dim", FallbackDimBrush);
            goldBrush = BrushOf("Gold", FallbackGoldBrush);
            dangerBrush = BrushOf("Danger", FallbackDangerBrush);
            dangerHoverBrush = BrushOf("DangerHover", FallbackDangerHoverBrush);
            fieldBrush = BrushOf("Field", FallbackFieldBrush);
            controlEdgeBrush = BrushOf("ControlEdge", FallbackControlEdgeBrush);

            Owner = owner;
            Title = "英雄心愿单";
            Width = PreferredWidthDip;
            Height = PreferredHeightDip;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = fieldBrush;
            Foreground = InkBrush;
            FontFamily = owner.FontFamily;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            FocusCue.Attach(this);

            searchDebounceTimer.Tick += delegate
            {
                searchDebounceTimer.Stop();
                RefreshSearch();
            };
            clearConfirmTimer.Tick += delegate
            {
                ResetClearConfirmation();
            };

            var root = new Grid();
            titleRow = new RowDefinition { Height = new GridLength(42) };
            root.RowDefinitions.Add(titleRow);
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Row 0: Title bar
            titleBar = new Grid { Name = "WishlistTitleBar", Background = Brushes.Transparent, Margin = new Thickness(16, 0, 8, 0) };
            var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = goldBrush, Margin = new Thickness(0, 0, 8, 0) });
            titleLeft.Children.Add(new TextBlock { Text = "英雄心愿单", FontWeight = FontWeights.Bold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            CountLabel = new TextBlock { Name = "WishlistCount", FontSize = 12, Foreground = goldBrush, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Typography.SetNumeralAlignment(CountLabel, FontNumeralAlignment.Tabular);
            titleLeft.Children.Add(CountLabel);
            titleBar.Children.Add(titleLeft);

            CloseButton = new Button
            {
                Name = "WishlistClose",
                Style = (Style)Resources["TitleBarCloseAction"],
                Width = 34,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "关闭（Esc）",
                Content = new System.Windows.Shapes.Path
                {
                    Style = (Style)Resources["HeaderIcon"],
                    Data = Geometry.Parse("M0 0L10 10M0 10L10 0")
                }
            };
            AutomationProperties.SetName(CloseButton, "关闭心愿单");
            CloseButton.Click += delegate { Close(); };
            titleBar.Children.Add(CloseButton);
            titleBar.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); }
                    catch (InvalidOperationException) { }
                    ClampToMonitor(false);
                }
            };
            Grid.SetRow(titleBar, 0);
            root.Children.Add(titleBar);

            // Row 1: Auto-wishlist switch & optional paused banner
            toggleSection = new Border
            {
                Background = SurfaceBrush,
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Padding = new Thickness(16, 8, 16, 10)
            };
            var toggleStack = new StackPanel();
            AutoToggle = new CheckBox
            {
                Name = "AutoWishlist",
                Content = "心愿单自动预约",
                FontWeight = FontWeights.Bold,
                ToolTip = "候补席出现优先级高于当前英雄的心愿英雄时自动预约/换人，默认关闭。"
            };
            AutomationProperties.SetName(AutoToggle, "心愿单自动预约");
            RoutedEventHandler onToggle = delegate
            {
                if (updatingToggle) return;
                options.AutoWishlist = AutoToggle.IsChecked == true;
                engine.Log(options.AutoWishlist ? "已开启心愿单自动预约" : "已关闭心愿单自动预约", false);
                CommitChange(false);
            };
            AutoToggle.Checked += onToggle;
            AutoToggle.Unchecked += onToggle;
            toggleStack.Children.Add(AutoToggle);
            toggleStack.Children.Add(new TextBlock
            {
                Text = "#1 顺位最高，支持向上升级；手动换人或取消后本局暂停，候补席高亮始终生效。",
                Foreground = dimBrush,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Margin = new Thickness(0, 3, 0, 0)
            });

            PausedBanner = new Border
            {
                Background = fieldBrush,
                BorderBrush = goldBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 5, 8, 5),
                Margin = new Thickness(0, 8, 0, 0),
                Visibility = Visibility.Collapsed
            };
            var pausedGrid = new Grid();
            pausedGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pausedGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            pausedGrid.Children.Add(new TextBlock
            {
                Text = "本局心愿自动预约已暂停",
                Foreground = goldBrush,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            ResumeButton = new Button
            {
                Name = "WishlistPanelResume",
                Content = "恢复本局",
                Style = (Style)Resources["PrimaryAction"],
                Height = 24,
                Padding = new Thickness(9, 0, 9, 0),
                FontSize = 12,
                FontWeight = FontWeights.Bold
            };
            AutomationProperties.SetName(ResumeButton, "恢复本局心愿自动预约");
            ResumeButton.Click += delegate
            {
                engine.ResumeWishlistForMatch();
                SyncExternalState();
            };
            Grid.SetColumn(ResumeButton, 1);
            pausedGrid.Children.Add(ResumeButton);
            PausedBanner.Child = pausedGrid;
            toggleStack.Children.Add(PausedBanner);

            toggleSection.Child = toggleStack;
            Grid.SetRow(toggleSection, 1);
            root.Children.Add(toggleSection);

            // Row 2: Search & add heroes
            searchSection = new StackPanel { Margin = new Thickness(16, 10, 16, 4) };
            var searchRow = new Grid();
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var frameStyle = new Style(typeof(Border));
            frameStyle.Setters.Add(new Setter(Border.BorderBrushProperty, controlEdgeBrush));
            var hoverTrigger = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, dimBrush));
            frameStyle.Triggers.Add(hoverTrigger);
            var focusTrigger = new Trigger { Property = UIElement.IsKeyboardFocusWithinProperty, Value = true };
            focusTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, mintBrush));
            frameStyle.Triggers.Add(focusTrigger);

            SearchFrame = new Border
            {
                Name = "WishlistSearchFrame",
                Background = SurfaceBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Height = 30,
                Style = frameStyle
            };
            var searchGrid = new Grid();
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            SearchPlaceholder = new TextBlock
            {
                Text = "搜索中文名、称号或 ID（如 伊泽瑞尔 / 81）",
                Foreground = dimBrush,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(9, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsHitTestVisible = false
            };
            searchGrid.Children.Add(SearchPlaceholder);

            SearchBox = new TextBox
            {
                Name = "WishlistSearch",
                Style = null,
                FocusVisualStyle = null,
                Background = Brushes.Transparent,
                Foreground = InkBrush,
                CaretBrush = mintBrush,
                BorderThickness = new Thickness(0),
                FontSize = 12,
                Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 0, 4, 0)
            };
            InputMethod.SetIsInputMethodEnabled(SearchBox, true);
            AutomationProperties.SetName(SearchBox, "搜索英雄");
            SearchBox.TextChanged += delegate { OnSearchTextChanged(); };
            SearchBox.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    FlushSearchNow();
                    AddFirstUnlistedMatch();
                    e.Handled = true;
                }
            };
            searchGrid.Children.Add(SearchBox);

            ClearSearchButton = new Button
            {
                Name = "ClearSearch",
                Content = "×",
                Width = 24,
                Height = 24,
                FontSize = 14,
                Margin = new Thickness(0, 0, 2, 0),
                Visibility = Visibility.Collapsed,
                ToolTip = "清空搜索"
            };
            AutomationProperties.SetName(ClearSearchButton, "清空搜索");
            ClearSearchButton.Click += delegate
            {
                browseAll = false;
                SearchBox.Text = "";
                FlushSearchNow();
                SearchBox.Focus();
            };
            Grid.SetColumn(ClearSearchButton, 1);
            searchGrid.Children.Add(ClearSearchButton);
            SearchFrame.Child = searchGrid;
            searchRow.Children.Add(SearchFrame);

            BrowseButton = new Button
            {
                Name = "BrowseHeroes",
                Content = "浏览",
                Style = (Style)Resources["SecondaryPill"],
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(6, 0, 0, 0),
                FontSize = 12,
                ToolTip = "展开或收起全部英雄列表"
            };
            AutomationProperties.SetName(BrowseButton, "浏览全部英雄");
            BrowseButton.Click += delegate
            {
                browseAll = !browseAll;
                FlushSearchNow();
            };
            Grid.SetColumn(BrowseButton, 1);
            searchRow.Children.Add(BrowseButton);
            searchSection.Children.Add(searchRow);

            SearchResultsPanel = new StackPanel { Name = "SearchResults" };
            // Exact multiple of (SearchRowHeight + SearchRowGap) = 3 * 40 = 120px to avoid half-row clipping.
            SearchScroll = new ScrollViewer
            {
                Name = "WishlistSearchScroll",
                MaxHeight = (SearchRowHeight + SearchRowGap) * 3,
                Margin = new Thickness(0, 8, 0, 0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed,
                Content = SearchResultsPanel
            };
            SearchScroll.Resources.Add(typeof(ScrollBar), (Style)Resources["VerticalScroll"]);
            searchSection.Children.Add(SearchScroll);

            SearchDivider = new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(0, 8, 0, 2),
                Visibility = Visibility.Collapsed
            };
            searchSection.Children.Add(SearchDivider);

            Grid.SetRow(searchSection, 2);
            root.Children.Add(searchSection);

            // Row 3: Ordered wishlist items
            listSection = new Grid { Margin = new Thickness(16, 4, 16, 12) };
            listHeaderRow = new RowDefinition { Height = new GridLength(30) };
            listSection.RowDefinitions.Add(listHeaderRow);
            listSection.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var listHeader = new Grid();
            listHeader.Children.Add(new TextBlock
            {
                Text = "优先级排序（#1 最优先）",
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            });
            ClearAllButton = new Button
            {
                Name = "ClearWishlist",
                Content = "清空",
                Style = (Style)Resources["DangerAction"],
                FontSize = 12,
                Height = 24,
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(8, 0, 8, 0),
                ToolTip = "清空全部心愿英雄（需二次点击确认）"
            };
            AutomationProperties.SetName(ClearAllButton, "清空心愿单");
            ClearAllButton.Click += delegate { OnClearAllClicked(); };
            listHeader.Children.Add(ClearAllButton);
            Grid.SetRow(listHeader, 0);
            listSection.Children.Add(listHeader);

            WishlistItemsPanel = new StackPanel { Name = "WishlistItems" };
            WishlistScroll = new ScrollViewer
            {
                Name = "WishlistScroll",
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = WishlistItemsPanel
            };
            WishlistScroll.Resources.Add(typeof(ScrollBar), (Style)Resources["VerticalScroll"]);
            Grid.SetRow(WishlistScroll, 1);
            listSection.Children.Add(WishlistScroll);

            EmptyLabel = new TextBlock
            {
                Name = "WishlistEmpty",
                Text = "心愿单为空 · 在上方搜索英雄或点击「浏览」添加",
                Foreground = dimBrush,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center
            };
            Grid.SetRow(EmptyLabel, 1);
            listSection.Children.Add(EmptyLabel);

            Grid.SetRow(listSection, 3);
            root.Children.Add(listSection);

            Content = new Border
            {
                BorderBrush = OuterEdgeBrush,
                Background = fieldBrush,
                BorderThickness = new Thickness(1),
                Child = root
            };

            SourceInitialized += delegate { ClampToMonitor(true); };
            DpiChanged += delegate { Dispatcher.BeginInvoke(new Action(delegate { ClampToMonitor(true); })); };
            Loaded += delegate
            {
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
            };
            Closed += delegate
            {
                searchDebounceTimer.Stop();
                clearConfirmTimer.Stop();
                dragScrollTimer.Stop();
                CancelReorder();
            };

            dragScrollTimer.Interval = TimeSpan.FromMilliseconds(60);
            dragScrollTimer.Tick += delegate { AutoScrollDrag(); };

            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    if (dragHeroId > 0) { CancelReorder(); e.Handled = true; return; }
                    if (confirmingClear)
                    {
                        ResetClearConfirmation();
                        e.Handled = true;
                        return;
                    }
                    Close();
                    e.Handled = true;
                }
            };

            Refresh();
        }

        void ApplyResponsiveLayout(double unscaledWidth, double unscaledHeight)
        {
            bool compact = unscaledHeight < 420.0;
            bool narrow = unscaledWidth < 400.0;
            double rail = narrow ? 12.0 : 16.0;

            titleRow.Height = new GridLength(compact ? 38.0 : 42.0);
            titleBar.Margin = new Thickness(rail, 0, narrow ? 6.0 : 8.0, 0);
            CloseButton.Width = narrow ? 32.0 : 34.0;
            CloseButton.Height = compact ? 30.0 : 32.0;
            toggleSection.Padding = compact
                ? new Thickness(rail, 6, rail, 7)
                : new Thickness(rail, 8, rail, 10);
            AutoToggle.Height = compact ? 26.0 : 29.0;
            searchSection.Margin = compact
                ? new Thickness(rail, 8, rail, 2)
                : new Thickness(rail, 10, rail, 4);
            SearchScroll.MaxHeight = (SearchRowHeight + SearchRowGap) * (compact ? 2 : 3);
            SearchScroll.Margin = new Thickness(0, compact ? 6 : 8, 0, 0);
            SearchDivider.Margin = new Thickness(0, compact ? 6 : 8, 0, 2);
            listSection.Margin = compact
                ? new Thickness(rail, 2, rail, 8)
                : new Thickness(rail, 4, rail, 12);
            listHeaderRow.Height = new GridLength(compact ? 26.0 : 30.0);
        }

        internal void ClampToMonitor(bool centerOnOwner)
        {
            App.ClampChildWindow(this, ownerWindow, PreferredWidthDip, PreferredHeightDip,
                MinWidthDip, MinHeightDip, getMonitors, getOwnerRect, centerOnOwner,
                getApplyChildRect != null ? getApplyChildRect() : null, ApplyResponsiveLayout);
        }

        void OnClearAllClicked()
        {
            if (options.Wishlist == null || options.Wishlist.Length == 0) return;
            if (!confirmingClear)
            {
                confirmingClear = true;
                ClearAllButton.Content = "确认清空？";
                ClearAllButton.Foreground = dangerBrush;
                ClearAllButton.Background = dangerHoverBrush;
                ClearAllButton.BorderBrush = dangerBrush;
                AutomationProperties.SetName(ClearAllButton, "再次点击确认清空心愿单");
                clearConfirmTimer.Stop();
                clearConfirmTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(200, ClearConfirmTimeoutMs));
                clearConfirmTimer.Start();
                return;
            }
            ResetClearConfirmation();
            options.Wishlist = new int[0];
            CommitChange(true);
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate { SearchBox.Focus(); }));
        }

        void ResetClearConfirmation()
        {
            clearConfirmTimer.Stop();
            if (!confirmingClear) return;
            confirmingClear = false;
            ClearAllButton.Content = "清空";
            ClearAllButton.ClearValue(Control.ForegroundProperty);
            ClearAllButton.ClearValue(Control.BackgroundProperty);
            ClearAllButton.ClearValue(Control.BorderBrushProperty);
            AutomationProperties.SetName(ClearAllButton, "清空心愿单");
        }

        void OnSearchTextChanged()
        {
            string query = SearchBox.Text ?? "";
            bool hasQuery = query.Length > 0;
            SearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
            ClearSearchButton.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;
            searchDebounceTimer.Stop();
            if (!hasQuery && !browseAll)
            {
                RefreshSearch();
                return;
            }
            if (SearchDebounceMs <= 0)
            {
                RefreshSearch();
                return;
            }
            searchDebounceTimer.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
            searchDebounceTimer.Start();
        }

        internal void FlushSearchNow()
        {
            searchDebounceTimer.Stop();
            RefreshSearch();
        }

        void CommitChange(bool refreshSearchBadges)
        {
            ResetClearConfirmation();
            options.Normalize();
            if (onChanged != null) onChanged();
            SyncHeaderAndToggle();
            RefreshWishlistItems();
            if (refreshSearchBadges) UpdateSearchResultBadges();
        }

        void AddHero(int id, bool restoreFocusToNextSearch)
        {
            if (id <= 0 || options.WishlistRank(id) > 0) return;
            int nextFocusHeroId = 0;
            if (restoreFocusToNextSearch)
            {
                bool seenCurrent = false;
                foreach (var child in SearchResultsPanel.Children.OfType<Border>())
                {
                    if (!(child.Tag is int)) continue;
                    int candidateId = (int)child.Tag;
                    if (candidateId == id) { seenCurrent = true; continue; }
                    if (seenCurrent && options.WishlistRank(candidateId) == 0)
                    {
                        nextFocusHeroId = candidateId;
                        break;
                    }
                }
            }
            var list = new List<int>(options.Wishlist ?? new int[0]);
            list.Add(id);
            options.Wishlist = list.ToArray();
            CommitChange(true);
            if (restoreFocusToNextSearch)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate
                {
                    Button nextBtn;
                    if (nextFocusHeroId > 0 && searchAddButtons.TryGetValue(nextFocusHeroId, out nextBtn) && nextBtn.IsEnabled)
                    {
                        nextBtn.Focus();
                        Keyboard.Focus(nextBtn);
                    }
                    else
                    {
                        SearchBox.Focus();
                        Keyboard.Focus(SearchBox);
                    }
                }));
            }
        }

        void AddFirstUnlistedMatch()
        {
            var matches = heroes.Search(SearchBox.Text);
            for (int i = 0; i < matches.Length; i++)
            {
                if (options.WishlistRank(matches[i].Id) == 0)
                {
                    AddHero(matches[i].Id, false);
                    return;
                }
            }
        }

        void MoveHero(int id, int newIndex, RowFocusKind focusKind)
        {
            var list = new List<int>(options.Wishlist ?? new int[0]);
            int index = list.IndexOf(id);
            if (index < 0 || newIndex < 0 || newIndex >= list.Count || index == newIndex) return;
            list.RemoveAt(index);
            list.Insert(newIndex, id);
            options.Wishlist = list.ToArray();
            CommitChange(true);
            RestoreWishlistFocus(id, focusKind);
        }

        void RemoveHero(int id, int oldIndex)
        {
            var list = new List<int>(options.Wishlist ?? new int[0]);
            if (!list.Remove(id)) return;
            options.Wishlist = list.ToArray();
            CommitChange(true);
            int fallbackHeroId = list.Count > 0 ? list[Math.Min(oldIndex, list.Count - 1)] : 0;
            RestoreWishlistFocus(fallbackHeroId, RowFocusKind.Delete);
        }

        void RestoreWishlistFocus(int heroId, RowFocusKind preferred)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(delegate
            {
                RowButtons btns;
                if (heroId > 0 && wishlistRowButtons.TryGetValue(heroId, out btns))
                {
                    Button target = PickFocusButton(btns, preferred);
                    if (target != null)
                    {
                        target.Focus();
                        Keyboard.Focus(target);
                        return;
                    }
                }
                SearchBox.Focus();
                Keyboard.Focus(SearchBox);
            }));
        }

        static Button PickFocusButton(RowButtons btns, RowFocusKind preferred)
        {
            Button[] order;
            switch (preferred)
            {
                case RowFocusKind.Top:
                    order = new[] { btns.Reorder, btns.Delete };
                    break;
                case RowFocusKind.Up:
                    order = new[] { btns.Reorder, btns.Delete };
                    break;
                case RowFocusKind.Down:
                    order = new[] { btns.Reorder, btns.Delete };
                    break;
                case RowFocusKind.Delete:
                    order = new[] { btns.Delete, btns.Reorder };
                    break;
                default:
                    order = new[] { btns.Reorder, btns.Delete };
                    break;
            }
            for (int i = 0; i < order.Length; i++)
                if (order[i] != null && order[i].IsEnabled) return order[i];
            return null;
        }

        Border CreatePortrait(int id, double size)
        {
            var border = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = FallbackPortraitBrush
            };
            var img = heroes.ImageOf(id);
            if (img != null) border.Background = new ImageBrush(img);
            RegisterPortrait(id, border);
            return border;
        }

        void RegisterPortrait(int id, Border border)
        {
            List<Border> list;
            if (!portraitBorders.TryGetValue(id, out list))
            {
                list = new List<Border>();
                portraitBorders[id] = list;
            }
            list.Add(border);
        }

        void PrunePortraitsFor(Panel panel)
        {
            var keys = portraitBorders.Keys.ToArray();
            for (int i = 0; i < keys.Length; i++)
            {
                int key = keys[i];
                var borders = portraitBorders[key];
                borders.RemoveAll(b => panel.IsAncestorOf(b));
                if (borders.Count == 0) portraitBorders.Remove(key);
            }
        }

        public void UpdateHeroIcon(int heroId)
        {
            if (heroId <= 0) return;
            List<Border> borders;
            if (!portraitBorders.TryGetValue(heroId, out borders)) return;
            var img = heroes.ImageOf(heroId);
            if (img == null) return;
            var brush = new ImageBrush(img);
            for (int i = 0; i < borders.Count; i++)
                borders[i].Background = brush;
        }

        public void RefreshCatalogMetadata()
        {
            Refresh();
        }

        bool IsPausedNow()
        {
            return options.AutoWishlist && engine.WishlistPausedForMatch &&
                engine.Phase == "ChampSelect" && engine.Supported;
        }

        void SyncHeaderAndToggle()
        {
            options.Normalize();
            updatingToggle = true;
            try { AutoToggle.IsChecked = options.AutoWishlist; }
            finally { updatingToggle = false; }

            int count = options.Wishlist.Length;
            CountLabel.Text = count > 0 ? count + " 个" : "空";
            ClearAllButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (count == 0) ResetClearConfirmation();
            EmptyLabel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

            bool paused = IsPausedNow();
            PausedBanner.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;
            lastRenderedAuto = options.AutoWishlist;
            lastRenderedPaused = paused;
        }

        // Targeted sync called by App.Render(): only touches sections whose data actually changed.
        public void SyncExternalState()
        {
            options.Normalize();
            bool paused = IsPausedNow();
            bool listChanged = lastRenderedWishlist == null ||
                lastRenderedWishlist.Length != options.Wishlist.Length ||
                !lastRenderedWishlist.SequenceEqual(options.Wishlist);
            bool headerChanged = listChanged || lastRenderedAuto != options.AutoWishlist || lastRenderedPaused != paused;
            if (!headerChanged) return;
            SyncHeaderAndToggle();
            if (listChanged)
            {
                RefreshWishlistItems();
                UpdateSearchResultBadges();
            }
        }

        public void Refresh()
        {
            SyncHeaderAndToggle();
            RefreshWishlistItems();
            RefreshSearch();
        }

        void UpdateSearchResultBadges()
        {
            if (SearchScroll.Visibility != Visibility.Visible) return;
            foreach (var pair in searchAddButtons)
            {
                int heroId = pair.Key;
                var addBtn = pair.Value;
                int rank = options.WishlistRank(heroId);
                string heroName = heroes.Name(heroId);
                addBtn.Content = rank > 0 ? "已在 #" + rank : "添加";
                addBtn.IsEnabled = rank == 0;
                addBtn.Foreground = rank > 0 ? goldBrush : mintBrush;
                AutomationProperties.SetName(addBtn,
                    rank > 0 ? heroName + "已在心愿单第" + rank + "位" : "添加" + heroName);
            }
        }

        void RefreshSearch()
        {
            string query = SearchBox.Text ?? "";
            bool hasQuery = query.Trim().Length > 0;
            SearchPlaceholder.Visibility = query.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            ClearSearchButton.Visibility = query.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            BrowseButton.Content = browseAll && !hasQuery ? "收起" : "浏览";

            bool showResults = hasQuery || browseAll;
            SearchScroll.Visibility = showResults ? Visibility.Visible : Visibility.Collapsed;
            SearchDivider.Visibility = showResults ? Visibility.Visible : Visibility.Collapsed;
            if (!showResults)
            {
                PrunePortraitsFor(SearchResultsPanel);
                SearchResultsPanel.Children.Clear();
                searchAddButtons.Clear();
                return;
            }

            SearchRebuildCount++;
            PrunePortraitsFor(SearchResultsPanel);
            SearchResultsPanel.Children.Clear();
            searchAddButtons.Clear();

            var matches = heroes.Search(query);
            if (matches.Length == 0)
            {
                SearchResultsPanel.Children.Add(new TextBlock
                {
                    Text = "未找到匹配英雄，可尝试输入中文名、称号或数字 ID",
                    Foreground = dimBrush,
                    FontSize = 12,
                    Margin = new Thickness(4, 10, 4, 10),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
                return;
            }

            int limit = Math.Min(matches.Length, MaxSearchDisplay);
            for (int i = 0; i < limit; i++)
            {
                var hero = matches[i];
                int rank = options.WishlistRank(hero.Id);
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var pic = CreatePortrait(hero.Id, 26);
                row.Children.Add(pic);

                // Grid (Auto / * / Auto) guarantees Title ellipsizes cleanly while ID is never clipped.
                var info = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                info.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                info.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameText = new TextBlock
                {
                    Text = hero.Name,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    Foreground = InkBrush,
                    VerticalAlignment = VerticalAlignment.Center
                };
                info.Children.Add(nameText);

                if (!String.IsNullOrEmpty(hero.Title))
                {
                    var titleText = new TextBlock
                    {
                        Text = " " + hero.Title,
                        FontSize = 12,
                        Foreground = dimBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    Grid.SetColumn(titleText, 1);
                    info.Children.Add(titleText);
                }

                var idText = new TextBlock
                {
                    Text = "ID " + hero.Id.ToString(CultureInfo.InvariantCulture),
                    FontSize = 11,
                    Foreground = dimBrush,
                    Opacity = 0.78,
                    FontFamily = MonoFont,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(idText, 2);
                info.Children.Add(idText);

                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var addBtn = new Button
                {
                    Tag = hero.Id,
                    Height = 24,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = 12,
                    Content = rank > 0 ? "已在 #" + rank : "添加",
                    IsEnabled = rank == 0,
                    Foreground = rank > 0 ? goldBrush : mintBrush
                };
                AutomationProperties.SetName(addBtn, rank > 0 ? hero.Name + "已在心愿单第" + rank + "位" : "添加" + hero.Name);
                int heroId = hero.Id;
                addBtn.Click += delegate { AddHero(heroId, true); };
                searchAddButtons[hero.Id] = addBtn;
                Grid.SetColumn(addBtn, 2);
                row.Children.Add(addBtn);

                SearchResultsPanel.Children.Add(new Border
                {
                    Tag = hero.Id,
                    Height = SearchRowHeight,
                    Background = SurfaceBrush,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 0, 8, 0),
                    Margin = new Thickness(0, 0, 0, SearchRowGap),
                    Child = row
                });
            }

            if (matches.Length > limit)
            {
                SearchResultsPanel.Children.Add(new TextBlock
                {
                    Text = "共 " + matches.Length + " 位匹配英雄，仅显示前 " + limit + " 位，请输入更精确关键词",
                    Foreground = dimBrush,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 4)
                });
            }
        }

        void RefreshWishlistItems()
        {
            WishlistRebuildCount++;
            PrunePortraitsFor(WishlistItemsPanel);
            WishlistItemsPanel.Children.Clear();
            wishlistRowButtons.Clear();
            var list = options.Wishlist ?? new int[0];
            lastRenderedWishlist = (int[])list.Clone();
            if (list.Length == 0) return;

            var dangerStyle = (Style)Resources["DangerAction"];

            for (int i = 0; i < list.Length; i++)
            {
                int id = list[i];
                int index = i;
                int rank = i + 1;
                string name = heroes.Name(id);
                string title = heroes.Title(id);

                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var rankText = new TextBlock
                {
                    Text = "#" + rank,
                    Foreground = goldBrush,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Typography.SetNumeralAlignment(rankText, FontNumeralAlignment.Tabular);
                row.Children.Add(rankText);

                var pic = CreatePortrait(id, 28);
                Grid.SetColumn(pic, 1);
                row.Children.Add(pic);

                var labelStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                labelStack.Children.Add(new TextBlock
                {
                    Text = name,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    Foreground = InkBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (!String.IsNullOrEmpty(title))
                {
                    labelStack.Children.Add(new TextBlock
                    {
                        Text = title,
                        FontSize = 12,
                        Foreground = dimBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                Grid.SetColumn(labelStack, 2);
                row.Children.Add(labelStack);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var reorderBtn = MakeOrderButton("⋮⋮", "拖动或使用 Ctrl+方向键调整" + name, true, delegate { });
                reorderBtn.Width = 27;
                reorderBtn.Cursor = Cursors.SizeAll;
                var delBtn = new Button
                {
                    Content = "删除",
                    Style = dangerStyle,
                    FontSize = 12,
                    Height = 24,
                    Padding = new Thickness(6, 0, 6, 0),
                    Margin = new Thickness(10, 0, 0, 0)
                };
                AutomationProperties.SetName(delBtn, "删除" + name);
                delBtn.Click += delegate { RemoveHero(id, index); };

                actions.Children.Add(reorderBtn);
                actions.Children.Add(delBtn);

                Grid.SetColumn(actions, 3);
                row.Children.Add(actions);

                var rowBorder = new Border
                {
                    Tag = id,
                    Background = SurfaceBrush,
                    BorderBrush = DividerBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 6, 6, 6),
                    Margin = new Thickness(0, 0, 0, 5),
                    Child = row
                };
                wishlistRowButtons[id] = new RowButtons { Reorder = reorderBtn, Delete = delBtn, Row = rowBorder };
                reorderBtn.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
                {
                    dragHeroId = id; dragStartIndex = index; dragInsertIndex = index;
                    dragStartPoint = e.GetPosition(WishlistScroll); dragPoint = dragStartPoint;
                    e.Handled = true;
                };
                reorderBtn.PreviewMouseMove += OnReorderMouseMove;
                reorderBtn.PreviewMouseLeftButtonUp += OnReorderMouseUp;
                reorderBtn.LostMouseCapture += delegate { if (dragHeroId > 0) CancelReorder(); };
                rowBorder.PreviewKeyDown += delegate(object sender, KeyEventArgs e)
                {
                    if (KeyboardReorder(id, e.Key, Keyboard.Modifiers)) e.Handled = true;
                };
                WishlistItemsPanel.Children.Add(rowBorder);
            }
        }

        internal bool KeyboardReorder(int id, Key key, ModifierKeys modifiers)
        {
            if ((modifiers & ModifierKeys.Control) == 0) return false;
            var list = options.Wishlist ?? new int[0];
            int index = Array.IndexOf(list, id);
            if (index < 0) return false;
            int target = key == Key.Up ? index - 1 : key == Key.Down ? index + 1 : -1;
            if (key == Key.Home) target = 0;
            if (key == Key.End) target = list.Length - 1;
            if (target < 0 || target >= list.Length || target == index) return false;
            MoveHero(id, target, key == Key.Down || key == Key.End ? RowFocusKind.Down : RowFocusKind.Up);
            return true;
        }

        void OnReorderMouseMove(object sender, MouseEventArgs e)
        {
            if (dragHeroId <= 0 || e.LeftButton != MouseButtonState.Pressed) return;
            dragPoint = e.GetPosition(WishlistScroll);
            if (!dragActive && (Math.Abs(dragPoint.X - dragStartPoint.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                Math.Abs(dragPoint.Y - dragStartPoint.Y) >= SystemParameters.MinimumVerticalDragDistance))
            {
                dragActive = true;
                dragCaptureTarget = (IInputElement)sender;
                Mouse.Capture(dragCaptureTarget);
                dragScrollTimer.Start();
            }
            if (dragActive) UpdateDragCue();
        }

        void OnReorderMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (dragHeroId <= 0) return;
            int id = dragHeroId;
            int target = dragInsertIndex;
            int source = dragStartIndex;
            bool active = dragActive;
            ClearDragState();
            if (Mouse.Captured == (IInputElement)sender) Mouse.Capture(null);
            if (active && target >= 0 && target != source)
                ReorderDrop(id, target);
            e.Handled = true;
        }

        internal bool ReorderDrop(int id, int target)
        {
            var list = options.Wishlist ?? new int[0];
            int source = Array.IndexOf(list, id);
            if (source < 0 || target < 0 || target >= list.Length || source == target) return false;
            MoveHero(id, target, RowFocusKind.Up);
            return true;
        }

        void UpdateDragCue()
        {
            Border next = null;
            int insertion = 0;
            foreach (var child in WishlistItemsPanel.Children.OfType<Border>())
            {
                if ((int)child.Tag == dragHeroId) continue;
                Point point = dragPoint;
                Point origin = child.TranslatePoint(new Point(0, 0), WishlistScroll);
                double middle = origin.Y + child.ActualHeight / 2;
                if (point.Y < middle) { next = child; break; }
                insertion++;
            }
            if (next == null) insertion = Math.Max(0, WishlistItemsPanel.Children.Count - 1);
            if (dragCueRow != next)
            {
                if (dragCueRow != null) { dragCueRow.BorderThickness = new Thickness(1); dragCueRow.BorderBrush = DividerBrush; }
                dragCueRow = next;
                if (dragCueRow != null) { dragCueRow.BorderBrush = mintBrush; dragCueRow.BorderThickness = new Thickness(1, 3, 1, 1); }
            }
            // Convert the insertion position among remaining rows to the original list index.
            dragInsertIndex = insertion >= dragStartIndex ? Math.Min(insertion, WishlistItemsPanel.Children.Count - 1) : insertion;
        }

        void AutoScrollDrag()
        {
            if (!dragActive) { dragScrollTimer.Stop(); return; }
            double edge = 28;
            if (dragPoint.Y < edge) WishlistScroll.ScrollToVerticalOffset(Math.Max(0, WishlistScroll.VerticalOffset - 12));
            else if (dragPoint.Y > WishlistScroll.ViewportHeight - edge)
                WishlistScroll.ScrollToVerticalOffset(Math.Min(WishlistScroll.ExtentHeight, WishlistScroll.VerticalOffset + 12));
            UpdateDragCue();
        }

        void CancelReorder()
        {
            IInputElement capture = dragCaptureTarget;
            ClearDragState();
            if (capture != null && Mouse.Captured == capture) Mouse.Capture(null);
        }

        void ClearDragState()
        {
            dragScrollTimer.Stop();
            if (dragCueRow != null) { dragCueRow.BorderThickness = new Thickness(1); dragCueRow.BorderBrush = DividerBrush; }
            dragCueRow = null;
            dragHeroId = 0; dragInsertIndex = -1; dragActive = false;
            dragCaptureTarget = null;
        }

        static Button MakeOrderButton(string text, string automationName, bool enabled, RoutedEventHandler click)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 12,
                Height = 24,
                Padding = new Thickness(6, 0, 6, 0),
                Margin = new Thickness(3, 0, 0, 0),
                IsEnabled = enabled
            };
            AutomationProperties.SetName(btn, automationName);
            btn.Click += click;
            return btn;
        }
    }
}
