using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HexSwap
{
    internal sealed class WishlistWindow : Window
    {
        const int MaxSearchDisplay = 24;

        readonly Options options;
        readonly HeroCatalog heroes;
        readonly Engine engine;
        readonly Action onChanged;

        internal readonly TextBox SearchBox;
        internal readonly Button ClearSearchButton;
        internal readonly TextBlock SearchPlaceholder;
        internal readonly CheckBox AutoToggle;
        internal readonly StackPanel SearchResultsPanel;
        internal readonly StackPanel WishlistItemsPanel;
        internal readonly TextBlock CountLabel;
        internal readonly TextBlock EmptyLabel;
        internal readonly Button ClearAllButton;
        internal readonly Border PausedBanner;
        internal readonly Button ResumeButton;

        bool updatingToggle;

        Brush BrushOf(string key, Color fallback)
        {
            var found = TryFindResource(key) as Brush;
            return found ?? new SolidColorBrush(fallback);
        }

        public WishlistWindow(Window owner, Options options, HeroCatalog heroes, Engine engine, Action onChanged)
        {
            this.options = options;
            this.heroes = heroes;
            this.engine = engine;
            this.onChanged = onChanged;

            foreach (DictionaryEntry entry in owner.Resources)
                Resources[entry.Key] = entry.Value;

            Owner = owner;
            Title = "英雄心愿单";
            Width = 420;
            Height = 528;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Background = BrushOf("Field", Color.FromRgb(0x10, 0x18, 0x21));
            Foreground = new SolidColorBrush(Color.FromRgb(0xED, 0xF5, 0xFB));
            FontFamily = owner.FontFamily;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

            var mint = BrushOf("Mint", Color.FromRgb(0x66, 0xEA, 0xD4));
            var dim = BrushOf("Dim", Color.FromRgb(0xA1, 0xB5, 0xC7));
            var gold = BrushOf("Gold", Color.FromRgb(0xF2, 0xC8, 0x8C));
            var field = BrushOf("Field", Color.FromRgb(0x10, 0x18, 0x21));
            var surface = new SolidColorBrush(Color.FromRgb(0x16, 0x23, 0x2F));
            var divider = new SolidColorBrush(Color.FromRgb(0x2B, 0x3B, 0x49));
            var outerEdge = new SolidColorBrush(Color.FromRgb(0x30, 0x42, 0x52));
            var controlEdge = BrushOf("ControlEdge", Color.FromRgb(0x70, 0x89, 0x9E));

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Row 0: Title bar
            var titleBar = new Grid { Name = "WishlistTitleBar", Background = Brushes.Transparent, Margin = new Thickness(16, 0, 4, 0) };
            var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = gold, Margin = new Thickness(0, 0, 8, 0) });
            titleLeft.Children.Add(new TextBlock { Text = "英雄心愿单", FontWeight = FontWeights.Bold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            CountLabel = new TextBlock { Name = "WishlistCount", FontSize = 12, Foreground = gold, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(CountLabel);
            titleBar.Children.Add(titleLeft);

            var closeBtn = new Button
            {
                Name = "WishlistClose",
                Width = 36,
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Right,
                ToolTip = "关闭（Esc）",
                Content = new System.Windows.Shapes.Path
                {
                    Style = (Style)Resources["HeaderIcon"],
                    Data = Geometry.Parse("M0 0L10 10M0 10L10 0")
                }
            };
            AutomationProperties.SetName(closeBtn, "关闭心愿单");
            closeBtn.Click += delegate { Close(); };
            titleBar.Children.Add(closeBtn);
            titleBar.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ButtonState == MouseButtonState.Pressed && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); }
                    catch (InvalidOperationException) { }
                }
            };
            Grid.SetRow(titleBar, 0);
            root.Children.Add(titleBar);

            // Row 1: Auto-wishlist switch & optional paused banner
            var toggleSection = new Border
            {
                Background = surface,
                BorderBrush = divider,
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
                CommitChange();
            };
            AutoToggle.Checked += onToggle;
            AutoToggle.Unchecked += onToggle;
            toggleStack.Children.Add(AutoToggle);
            toggleStack.Children.Add(new TextBlock
            {
                Text = "#1 顺位最高，支持向上升级；手动换人或取消后本局暂停，仅候补席高亮始终生效。",
                Foreground = dim,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0)
            });

            PausedBanner = new Border
            {
                Background = field,
                BorderBrush = gold,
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
                Foreground = gold,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            ResumeButton = new Button
            {
                Name = "WishlistPanelResume",
                Content = "恢复本局",
                Style = (Style)Resources["PrimaryAction"],
                Height = 22,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11,
                FontWeight = FontWeights.Bold
            };
            AutomationProperties.SetName(ResumeButton, "恢复本局心愿自动预约");
            ResumeButton.Click += delegate
            {
                engine.ResumeWishlistForMatch();
                Refresh();
            };
            Grid.SetColumn(ResumeButton, 1);
            pausedGrid.Children.Add(ResumeButton);
            PausedBanner.Child = pausedGrid;
            toggleStack.Children.Add(PausedBanner);

            toggleSection.Child = toggleStack;
            Grid.SetRow(toggleSection, 1);
            root.Children.Add(toggleSection);

            // Row 2: Search & add heroes
            var searchSection = new StackPanel { Margin = new Thickness(16, 10, 16, 6) };
            var searchFrame = new Border
            {
                Background = surface,
                BorderBrush = controlEdge,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Height = 30
            };
            var searchGrid = new Grid();
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            SearchPlaceholder = new TextBlock
            {
                Text = "搜索英雄中文名、称号或 ID（如 伊泽瑞尔 / 探险家 / 81）",
                Foreground = dim,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(9, 0, 0, 0),
                IsHitTestVisible = false
            };
            searchGrid.Children.Add(SearchPlaceholder);

            SearchBox = new TextBox
            {
                Name = "WishlistSearch",
                Style = null,
                Background = Brushes.Transparent,
                Foreground = Foreground,
                CaretBrush = mint,
                BorderThickness = new Thickness(0),
                FontSize = 12,
                Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(8, 0, 4, 0)
            };
            InputMethod.SetIsInputMethodEnabled(SearchBox, true);
            AutomationProperties.SetName(SearchBox, "搜索英雄");
            SearchBox.TextChanged += delegate { RefreshSearch(); };
            SearchBox.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    AddFirstUnlistedMatch();
                    e.Handled = true;
                }
            };
            searchGrid.Children.Add(SearchBox);

            ClearSearchButton = new Button
            {
                Name = "ClearSearch",
                Content = "×",
                Width = 26,
                Height = 26,
                FontSize = 14,
                Visibility = Visibility.Collapsed,
                ToolTip = "清空搜索"
            };
            AutomationProperties.SetName(ClearSearchButton, "清空搜索");
            ClearSearchButton.Click += delegate
            {
                SearchBox.Text = "";
                SearchBox.Focus();
            };
            Grid.SetColumn(ClearSearchButton, 1);
            searchGrid.Children.Add(ClearSearchButton);
            searchFrame.Child = searchGrid;
            searchSection.Children.Add(searchFrame);

            SearchResultsPanel = new StackPanel { Name = "SearchResults" };
            var searchScroll = new ScrollViewer
            {
                MaxHeight = 132,
                Margin = new Thickness(0, 6, 0, 0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = SearchResultsPanel
            };
            searchScroll.Resources.Add(typeof(ScrollBar), (Style)Resources["VerticalScroll"]);
            searchSection.Children.Add(searchScroll);

            Grid.SetRow(searchSection, 2);
            root.Children.Add(searchSection);

            // Row 3: Ordered wishlist items
            var listSection = new Grid { Margin = new Thickness(16, 4, 16, 12) };
            listSection.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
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
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                Padding = new Thickness(6, 2, 6, 2),
                ToolTip = "清空全部心愿英雄"
            };
            AutomationProperties.SetName(ClearAllButton, "清空心愿单");
            ClearAllButton.Click += delegate
            {
                if (options.Wishlist.Length == 0) return;
                options.Wishlist = new int[0];
                CommitChange();
            };
            listHeader.Children.Add(ClearAllButton);
            Grid.SetRow(listHeader, 0);
            listSection.Children.Add(listHeader);

            WishlistItemsPanel = new StackPanel { Name = "WishlistItems" };
            var listScroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = WishlistItemsPanel
            };
            listScroll.Resources.Add(typeof(ScrollBar), (Style)Resources["VerticalScroll"]);
            Grid.SetRow(listScroll, 1);
            listSection.Children.Add(listScroll);

            EmptyLabel = new TextBlock
            {
                Name = "WishlistEmpty",
                Text = "心愿单为空 · 在上方搜索英雄并点击「添加」",
                Foreground = dim,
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
                BorderBrush = outerEdge,
                Background = field,
                BorderThickness = new Thickness(1),
                Child = root
            };

            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };

            Refresh();
        }

        void CommitChange()
        {
            options.Normalize();
            if (onChanged != null) onChanged();
            Refresh();
        }

        void AddHero(int id)
        {
            if (id <= 0 || options.WishlistRank(id) > 0) return;
            var list = new List<int>(options.Wishlist ?? new int[0]);
            list.Add(id);
            options.Wishlist = list.ToArray();
            CommitChange();
        }

        void AddFirstUnlistedMatch()
        {
            var matches = heroes.Search(SearchBox.Text);
            for (int i = 0; i < matches.Length; i++)
            {
                if (options.WishlistRank(matches[i].Id) == 0)
                {
                    AddHero(matches[i].Id);
                    return;
                }
            }
        }

        void MoveHero(int id, int newIndex)
        {
            var list = new List<int>(options.Wishlist ?? new int[0]);
            int index = list.IndexOf(id);
            if (index < 0 || newIndex < 0 || newIndex >= list.Count || index == newIndex) return;
            list.RemoveAt(index);
            list.Insert(newIndex, id);
            options.Wishlist = list.ToArray();
            CommitChange();
        }

        void RemoveHero(int id)
        {
            var list = new List<int>(options.Wishlist ?? new int[0]);
            if (!list.Remove(id)) return;
            options.Wishlist = list.ToArray();
            CommitChange();
        }

        Border CreatePortrait(int id, double size)
        {
            var border = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = Brushes.DarkSlateGray
            };
            var img = heroes.ImageOf(id);
            if (img != null) border.Background = new ImageBrush(img);
            return border;
        }

        public void Refresh()
        {
            options.Normalize();
            updatingToggle = true;
            try { AutoToggle.IsChecked = options.AutoWishlist; }
            finally { updatingToggle = false; }

            int count = options.Wishlist.Length;
            CountLabel.Text = count > 0 ? count + " 个" : "空";
            ClearAllButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyLabel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;

            bool paused = options.AutoWishlist && engine.WishlistPausedForMatch &&
                engine.Phase == "ChampSelect" && engine.Supported;
            PausedBanner.Visibility = paused ? Visibility.Visible : Visibility.Collapsed;

            RefreshWishlistItems();
            RefreshSearch();
        }

        void RefreshSearch()
        {
            string query = SearchBox.Text ?? "";
            bool hasQuery = query.Length > 0;
            SearchPlaceholder.Visibility = hasQuery ? Visibility.Collapsed : Visibility.Visible;
            ClearSearchButton.Visibility = hasQuery ? Visibility.Visible : Visibility.Collapsed;

            var matches = heroes.Search(query);
            SearchResultsPanel.Children.Clear();

            var dim = BrushOf("Dim", Color.FromRgb(0xA1, 0xB5, 0xC7));
            var gold = BrushOf("Gold", Color.FromRgb(0xF2, 0xC8, 0x8C));
            var mint = BrushOf("Mint", Color.FromRgb(0x66, 0xEA, 0xD4));
            var surface = new SolidColorBrush(Color.FromRgb(0x16, 0x23, 0x2F));

            if (matches.Length == 0)
            {
                SearchResultsPanel.Children.Add(new TextBlock
                {
                    Text = "未找到匹配英雄，可尝试输入中文名、称号或数字 ID",
                    Foreground = dim,
                    FontSize = 12,
                    Margin = new Thickness(4, 8, 4, 8),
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

                var info = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = hero.Name,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    Foreground = Foreground,
                    VerticalAlignment = VerticalAlignment.Center
                });
                if (!String.IsNullOrEmpty(hero.Title))
                {
                    info.Children.Add(new TextBlock
                    {
                        Text = " " + hero.Title,
                        FontSize = 11,
                        Foreground = dim,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                info.Children.Add(new TextBlock
                {
                    Text = " #" + hero.Id.ToString(CultureInfo.InvariantCulture),
                    FontSize = 11,
                    Foreground = dim,
                    FontFamily = new FontFamily("Consolas"),
                    VerticalAlignment = VerticalAlignment.Center
                });
                Grid.SetColumn(info, 1);
                row.Children.Add(info);

                var addBtn = new Button
                {
                    Tag = hero.Id,
                    Height = 22,
                    Padding = new Thickness(8, 0, 8, 0),
                    FontSize = 11,
                    Content = rank > 0 ? "已在 #" + rank : "添加",
                    IsEnabled = rank == 0,
                    Foreground = rank > 0 ? gold : mint
                };
                AutomationProperties.SetName(addBtn, rank > 0 ? hero.Name + "已在心愿单第" + rank + "位" : "添加" + hero.Name);
                int heroId = hero.Id;
                addBtn.Click += delegate { AddHero(heroId); };
                Grid.SetColumn(addBtn, 2);
                row.Children.Add(addBtn);

                SearchResultsPanel.Children.Add(new Border
                {
                    Tag = hero.Id,
                    Background = surface,
                    CornerRadius = new CornerRadius(5),
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 0, 4),
                    Child = row
                });
            }

            if (matches.Length > limit)
            {
                SearchResultsPanel.Children.Add(new TextBlock
                {
                    Text = "共 " + matches.Length + " 位匹配英雄，仅显示前 " + limit + " 位，请输入更精确关键词",
                    Foreground = dim,
                    FontSize = 11,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 2, 0, 4)
                });
            }
        }

        void RefreshWishlistItems()
        {
            WishlistItemsPanel.Children.Clear();
            var list = options.Wishlist;
            if (list == null || list.Length == 0) return;

            var dim = BrushOf("Dim", Color.FromRgb(0xA1, 0xB5, 0xC7));
            var gold = BrushOf("Gold", Color.FromRgb(0xF2, 0xC8, 0x8C));
            var surface = new SolidColorBrush(Color.FromRgb(0x16, 0x23, 0x2F));
            var divider = new SolidColorBrush(Color.FromRgb(0x2B, 0x3B, 0x49));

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
                    Foreground = gold,
                    FontWeight = FontWeights.Bold,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                };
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
                    Foreground = Foreground,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                if (!String.IsNullOrEmpty(title))
                {
                    labelStack.Children.Add(new TextBlock
                    {
                        Text = title,
                        FontSize = 11,
                        Foreground = dim,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }
                Grid.SetColumn(labelStack, 2);
                row.Children.Add(labelStack);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                actions.Children.Add(MakeOrderButton("置顶", "置顶" + name, index > 0, delegate { MoveHero(id, 0); }));
                actions.Children.Add(MakeOrderButton("上移", "上移" + name, index > 0, delegate { MoveHero(id, index - 1); }));
                actions.Children.Add(MakeOrderButton("下移", "下移" + name, index < list.Length - 1, delegate { MoveHero(id, index + 1); }));
                var delBtn = MakeOrderButton("删除", "删除" + name, true, delegate { RemoveHero(id); });
                delBtn.Foreground = gold;
                actions.Children.Add(delBtn);

                Grid.SetColumn(actions, 3);
                row.Children.Add(actions);

                WishlistItemsPanel.Children.Add(new Border
                {
                    Tag = id,
                    Background = surface,
                    BorderBrush = divider,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 5, 6, 5),
                    Margin = new Thickness(0, 0, 0, 5),
                    Child = row
                });
            }
        }

        Button MakeOrderButton(string text, string automationName, bool enabled, RoutedEventHandler click)
        {
            var btn = new Button
            {
                Content = text,
                FontSize = 11,
                Padding = new Thickness(5, 2, 5, 2),
                Margin = new Thickness(2, 0, 0, 0),
                IsEnabled = enabled,
                Opacity = enabled ? 1.0 : 0.35
            };
            AutomationProperties.SetName(btn, automationName);
            btn.Click += click;
            return btn;
        }
    }
}
