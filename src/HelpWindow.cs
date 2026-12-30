using System;
using System.Collections;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace HexSwap
{
    internal sealed class HelpWindow : Window
    {
        internal const double PreferredWidthDip = 446.0;
        internal const double PreferredHeightDip = 460.0;
        internal const double MinWidthDip = 360.0;
        internal const double MinHeightDip = 330.0;

        static readonly FontFamily MonoFont = new FontFamily("Consolas");
        static readonly Brush SurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0x23, 0x2F)));
        static readonly Brush FooterBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x12, 0x1D, 0x28)));
        static readonly Brush DividerBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x2B, 0x3B, 0x49)));
        static readonly Brush OuterEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x30, 0x42, 0x52)));
        static readonly Brush InkBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xED, 0xF5, 0xFB)));

        static Brush Freeze(SolidColorBrush brush)
        {
            brush.Freeze();
            return brush;
        }

        readonly Window ownerWindow;
        readonly Func<MonitorBounds[]> getMonitors;
        readonly Func<PixelRect?> getOwnerRect;
        readonly Func<Action<Window, PixelRect>> getApplyChildRect;
        internal readonly ScrollViewer BodyScroll;
        internal readonly Button CloseTitleButton;
        internal readonly Button CloseFooterButton;
        internal readonly TextBlock VersionBadge;

        readonly RowDefinition titleRow;
        readonly RowDefinition footerRow;
        readonly Grid titleBar;
        readonly StackPanel contentStack;
        readonly Border footerBorder;

        Brush BrushOf(string key, Brush fallback)
        {
            var found = TryFindResource(key) as Brush;
            return found ?? fallback;
        }

        public HelpWindow(Window owner, string versionTag, Func<MonitorBounds[]> getMonitors, Func<PixelRect?> getOwnerRect,
            Func<Action<Window, PixelRect>> getApplyChildRect = null)
        {
            ownerWindow = owner;
            this.getMonitors = getMonitors;
            this.getOwnerRect = getOwnerRect;
            this.getApplyChildRect = getApplyChildRect;

            foreach (DictionaryEntry entry in owner.Resources)
                Resources[entry.Key] = entry.Value;

            Owner = owner;
            Title = "海克斯秒换 · 使用说明";
            Width = PreferredWidthDip;
            Height = PreferredHeightDip;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;

            var field = BrushOf("Field", Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x18, 0x21))));
            var mint = BrushOf("Mint", Freeze(new SolidColorBrush(Color.FromRgb(0x66, 0xEA, 0xD4))));
            var dim = BrushOf("Dim", Freeze(new SolidColorBrush(Color.FromRgb(0xA1, 0xB5, 0xC7))));
            var gold = BrushOf("Gold", Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xC8, 0x8C))));

            Background = field;
            Foreground = InkBrush;
            FontFamily = owner.FontFamily;
            FontSize = 13;
            UseLayoutRounding = true;
            SnapsToDevicePixels = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
            FocusCue.Attach(this);

            var root = new Grid();
            titleRow = new RowDefinition { Height = new GridLength(42) };
            footerRow = new RowDefinition { Height = new GridLength(44) };
            root.RowDefinitions.Add(titleRow);
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(footerRow);

            // Row 0: Title bar
            titleBar = new Grid
            {
                Name = "HelpTitleBar",
                Background = Brushes.Transparent,
                Margin = new Thickness(18, 0, 8, 0)
            };
            var titleLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleLeft.Children.Add(new Ellipse { Width = 7, Height = 7, Fill = mint, Margin = new Thickness(0, 0, 8, 0) });
            titleLeft.Children.Add(new TextBlock
            {
                Text = "使用说明",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center
            });
            VersionBadge = new TextBlock
            {
                Name = "HelpVersion",
                Text = String.IsNullOrWhiteSpace(versionTag) ? "v1.10.1" : versionTag,
                FontFamily = MonoFont,
                FontSize = 11,
                Foreground = dim,
                Margin = new Thickness(8, 1, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            titleLeft.Children.Add(VersionBadge);
            titleBar.Children.Add(titleLeft);

            CloseTitleButton = new Button
            {
                Name = "HelpClose",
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
            AutomationProperties.SetName(CloseTitleButton, "关闭使用说明");
            CloseTitleButton.Click += delegate { Close(); };
            titleBar.Children.Add(CloseTitleButton);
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

            // Row 1: Scrollable structured sections
            var bodyHost = new Border
            {
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(0, 1, 0, 1),
                Background = field
            };
            contentStack = new StackPanel { Margin = new Thickness(18, 14, 14, 16) };

            AddSection(contentStack, "快速换人与延迟预约", mint, new[]
            {
                "点击候补席标题右侧的延迟胶囊（如「延迟 120–200ms」或「即时换人」）可展开就地迷你浮层，调整「启用延迟换人」开关、0~1000ms 附加延迟区间，或一键切换 0ms（即时换人）/ 20–60 / 120–200 预设（按回车、移出或关闭浮层保存，按 Esc 放弃未提交修改或关闭浮层）。",
                "开启「延迟换人」后，自己选完即可预约。即使我方 5 人已选完，也需等客户端确认初选阶段结束，首批候补英雄才统一开始 3 秒冷却；之后队友换下的英雄单独计时。头像右下角显示剩余冷却秒数，冷却结束后点击立即换人，提前预约会在冷却后附加延迟。",
                "已预约英雄以薄荷绿边框与左下角「已预约」标识标出，再次点击同一头像或按 Esc 可取消预约。两次换人请求至少间隔 1 秒。",
                "「计划延迟」在预约时确定，修改后下次生效；「实际延迟」从冷却结束算至请求发出，不含初选与冷却时间。悬停日志或按 Tab 后用方向键可浏览完整记录。",
                "常用快捷键：Esc 取消预约 / 关闭弹窗，Ctrl+W 打开心愿单，F1 打开本说明。"
            }, dim);

            AddDivider(contentStack);

            AddSection(contentStack, "英雄心愿单", gold, new[]
            {
                "点击候补席旁的「心愿单」按钮（或按 Ctrl+W）可按顺位维护有序心愿列表（#1 最优先）。候补席中的心愿英雄始终显示右上角金色 #1/#2 顺位角标与淡金细边。",
                "开启「心愿单自动预约」（默认关闭）后，出现更高顺位心愿英雄时会自动预约或换人，支持向上升级（如 #2 升至 #1，绝不反向降级），并始终优先顺位最靠前的目标。",
                "手动预约不会被覆盖；手动换人或取消自动预约后本局自动暂停，可点击「恢复本局」立即恢复，下一局也会自动恢复。"
            }, dim);

            AddDivider(contentStack);

            AddSection(contentStack, "悬浮候补席", mint, new[]
            {
                "点击标题栏悬浮按钮切换。拖动六点手柄或空白区域移动，双击手柄切换横排与竖排。滚轮浏览候补，Ctrl+滚轮调整头像大小。金边数字代表心愿顺位，薄荷绿底条表示已预约。",
                "右键可锁定位置、设置仅选人显示、管理心愿单、调整延迟或暂停本局自动预约。选择隐藏到托盘后不会自动弹出；双击托盘图标或点击展开按钮恢复主窗口。"
            }, dim);

            AddDivider(contentStack);

            AddSection(contentStack, "智能置顶与自动操作", mint, new[]
            {
                "未检测到客户端时，点击「启动英雄联盟」可通过本机 WeGame 启动国服；登录、验证、选区与更新请在 WeGame 内完成。",
                "客户端空闲时可点击「创建海克斯房」建房（保留现有队伍，需手动开始匹配）。点击标题栏右上角设置图标（⚙）或顶部状态回显，可开关「自动接受对局」（默认开启）、「自动返回房间」（默认关闭，结算页 3 秒后尝试回房，可能跳过点赞；倒计时期间可直接点击按钮或关闭开关取消）与「随游戏自动退出」（默认关闭，仅在本次已连接过客户端后生效，确认客户端与对局进程均退出并经过短暂宽限期后自动关闭本工具，低配模式进对局、瞬断重连、未启动游戏或正在更新时不会误关）。",
                "窗口拖拽后自动记住多屏坐标并防越界还原。标题栏图钉可切换置顶（默认开启）；进入对局后会自动取消置顶并沉底，对局结束后自动恢复。"
            }, dim);

            AddDivider(contentStack);

            AddSection(contentStack, "自动更新与安全说明", mint, new[]
            {
                "点击标题栏右上角设置图标可开关「启动检查更新」（默认开启）或手动「检查更新」。检测到新版后标题栏显示版本徽章，展开操作卡时不会挤压候补席视口。",
                "「一键更新」通过独立标准 HTTPS 从 GitHub 官方发布域名下载，严格校验 PE 文件头与 SHA256SUMS.txt 摘要后安全替换并重启，下载中可随时取消；目录只读或校验失败时拒绝执行并可手动前往发布页。",
                "英雄名称与头像自动跟随本机客户端同步，失败时回退本地缓存与内置资料。启动参数 --demo 可离线试用，不修改正式设置。"
            }, dim);

            AddDivider(contentStack);

            AddSection(contentStack, "权限与免责声明", dim, new[]
            {
                "直接双击 HexSwap.exe 会自动请求管理员权限，在 UAC 弹窗点击「是」即可直接连接国服 WeGame/英雄联盟客户端，无需每次手动右键「以管理员身份运行」。若仍提示权限不足，请确认已退出旧实例并以管理员权限重新启动。",
                "本工具仅通过英雄联盟本地接口（LCU API）交互，不修改游戏文件、不向游戏进程注入代码。第三方自动化可能违反游戏规则并带来账号处罚风险，请遵守所在区服规范。",
                "HexSwap is not endorsed by Riot Games and does not reflect the views or opinions of Riot Games or anyone officially involved in producing or managing Riot Games properties. Riot Games and all associated properties are trademarks or registered trademarks of Riot Games, Inc."
            }, dim, lastSmall: true);

            BodyScroll = new ScrollViewer
            {
                Name = "HelpScroll",
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = true,
                FocusVisualStyle = null,
                Content = contentStack
            };
            BodyScroll.Resources.Add(typeof(ScrollBar), (Style)Resources["VerticalScroll"]);
            bodyHost.Child = BodyScroll;
            Grid.SetRow(bodyHost, 1);
            root.Children.Add(bodyHost);

            // Row 2: Footer
            footerBorder = new Border
            {
                Background = FooterBrush,
                Padding = new Thickness(18, 0, 16, 0)
            };
            var footerGrid = new Grid();
            footerGrid.Children.Add(new TextBlock
            {
                Text = "按 Esc 关闭 · 当前版本 " + VersionBadge.Text,
                Foreground = dim,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            CloseFooterButton = new Button
            {
                Name = "HelpConfirmClose",
                Content = "我知道了",
                Style = (Style)Resources["SecondaryPill"],
                Height = 26,
                Padding = new Thickness(14, 0, 14, 0),
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(CloseFooterButton, "关闭使用说明窗口");
            CloseFooterButton.Click += delegate { Close(); };
            footerGrid.Children.Add(CloseFooterButton);
            footerBorder.Child = footerGrid;
            Grid.SetRow(footerBorder, 2);
            root.Children.Add(footerBorder);

            Content = new Border
            {
                BorderBrush = OuterEdgeBrush,
                Background = field,
                BorderThickness = new Thickness(1),
                Child = root
            };

            SourceInitialized += delegate { ClampToMonitor(true); };
            DpiChanged += delegate { Dispatcher.BeginInvoke(new Action(delegate { ClampToMonitor(true); })); };
            Loaded += delegate { CloseFooterButton.Focus(); };

            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape)
                {
                    Close();
                    e.Handled = true;
                }
            };
        }

        static void AddDivider(StackPanel parent)
        {
            parent.Children.Add(new Border
            {
                Height = 1,
                Background = DividerBrush,
                Margin = new Thickness(0, 10, 0, 12)
            });
        }

        static void AddSection(StackPanel parent, string heading, Brush accent, string[] paragraphs, Brush bodyBrush, bool lastSmall = false)
        {
            parent.Children.Add(new TextBlock
            {
                Text = heading,
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = accent,
                Margin = new Thickness(0, 0, 0, 6)
            });

            for (int i = 0; i < paragraphs.Length; i++)
            {
                bool isDisclaimer = lastSmall && i == paragraphs.Length - 1;
                parent.Children.Add(new TextBlock
                {
                    Text = paragraphs[i],
                    FontSize = 12,
                    Foreground = isDisclaimer ? bodyBrush : InkBrush,
                    Opacity = isDisclaimer ? 0.78 : 0.92,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19,
                    Margin = new Thickness(0, 0, 0, i == paragraphs.Length - 1 ? 0 : 6)
                });
            }
        }

        void ApplyResponsiveLayout(double unscaledWidth, double unscaledHeight)
        {
            bool compact = unscaledHeight < 420.0;
            bool narrow = unscaledWidth < 400.0;
            double rail = narrow ? 14.0 : 18.0;

            titleRow.Height = new GridLength(compact ? 38.0 : 42.0);
            footerRow.Height = new GridLength(compact ? 40.0 : 44.0);
            titleBar.Margin = new Thickness(rail, 0, narrow ? 6.0 : 8.0, 0);
            CloseTitleButton.Width = narrow ? 32.0 : 34.0;
            CloseTitleButton.Height = compact ? 30.0 : 32.0;
            contentStack.Margin = compact
                ? new Thickness(rail, 10, 12, 12)
                : new Thickness(rail, 14, 14, 16);
            footerBorder.Padding = new Thickness(rail, 0, narrow ? 12.0 : 16.0, 0);
        }

        internal void ClampToMonitor(bool centerOnOwner)
        {
            App.ClampChildWindow(this, ownerWindow, PreferredWidthDip, PreferredHeightDip,
                MinWidthDip, MinHeightDip, getMonitors, getOwnerRect, centerOnOwner,
                getApplyChildRect != null ? getApplyChildRect() : null, ApplyResponsiveLayout);
        }
    }
}
