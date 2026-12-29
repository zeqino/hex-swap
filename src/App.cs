using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

[assembly: AssemblyTitle("海克斯秒换")]
[assembly: AssemblyProduct("HexSwap")]
[assembly: AssemblyVersion("1.4.2.0")]
[assembly: AssemblyFileVersion("1.4.2.0")]

namespace HexSwap
{
    internal sealed class App
    {
        internal readonly HeroCatalog heroes;
        // True while a badge still needs another tick.
        delegate bool RefreshButton(bool timerOnly);
        readonly Dictionary<int,RefreshButton> refreshButtons = new Dictionary<int,RefreshButton>();
        readonly DispatcherTimer countdown = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(100) };
        readonly string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HexSwap", "settings.json");
        internal string SettingsFile { get; set; }
        internal readonly Window window;
        internal readonly Engine engine;
        internal readonly Options options;
        readonly bool demo;
        internal Func<Task<LaunchResult>> LaunchGame;
        bool requestingLaunch;
        long launchDeadline;
        string launchProblem, launchRecovery;
        long swapWaitTenths;
        double layoutHeight = 528;
        string lastStatus = "";
        int previousHero = -1;
        double pendingHistoryShift;
        Brush Mint { get { return (Brush)window.Resources["Mint"]; } }
        Brush Dim { get { return (Brush)window.Resources["Dim"]; } }
        Brush Gold { get { return (Brush)window.Resources["Gold"]; } }
        T Find<T>(string key) where T:class { return (T)window.FindName(key); }
        TextBlock Label(string key) { return Find<TextBlock>(key); }
        Button ButtonOf(string key) { return Find<Button>(key); }
        string Name(int id) { return heroes.Name(id); }

        static int fatalReported;

        static void ReportUnhandled(Exception ex)
        {
            if (Interlocked.Exchange(ref fatalReported, 1) != 0) return;
            try
            {
                string detail = ex == null ? "" : "\n\n" + ex.Message;
                MessageBox.Show("程序遇到未预期的错误，即将退出。" + detail,
                    "海克斯秒换", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch (Exception) { }
        }

        internal static Mutex TryAcquireInstance(string name)
        {
            bool first;
            try
            {
                MutexSecurity security = null;
                try
                {
                    using (var identity = WindowsIdentity.GetCurrent())
                    {
                        if (identity != null && identity.User != null)
                        {
                            security = new MutexSecurity();
                            security.AddAccessRule(new MutexAccessRule(
                                identity.User, MutexRights.FullControl, AccessControlType.Allow));
                        }
                    }
                }
                catch (Exception) { security = null; }
                var mutex = security != null
                    ? new Mutex(true, name, out first, security)
                    : new Mutex(true, name, out first);
                if (!first) { mutex.Dispose(); return null; }
                return mutex;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        [STAThread]
        static void Main(string[] args)
        {
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) {
                ReportUnhandled(e.ExceptionObject as Exception);
            };
            TaskScheduler.UnobservedTaskException += delegate(object s, UnobservedTaskExceptionEventArgs e) {
                e.SetObserved();
            };
            try
            {
                bool demo = args.Contains("--demo");
                using (var mutex = TryAcquireInstance(@"Local\HexSwap.Desktop" + (demo ? ".Demo" : "")))
                {
                    if (mutex == null) { MessageBox.Show("工具已在运行，请查看任务栏。", "海克斯秒换"); return; }
                    var application = new Application();
                    application.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e) {
                        e.Handled = true;
                        ReportUnhandled(e.Exception);
                        try { application.Shutdown(1); } catch (Exception) { }
                    };
                    var app = new App(demo);
                    app.window.Loaded += async delegate { await app.engine.Run(); };
                    application.Run(app.window);
                }
            }
            catch (Exception ex)
            {
                ReportUnhandled(ex);
            }
        }

        internal App(bool demo, Demo preview=null)
        {
            this.demo = demo;
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                window = (Window)XamlReader.Load(input);
            options = demo ? new Options() : Options.Read(file);
            heroes = new HeroCatalog(demo ? null : Path.Combine(Path.GetDirectoryName(file),"heroes"));
            engine = new Engine(demo ? (Func<IClient>)(() => preview ?? new Demo()) : LeagueClient.Connect,options);
            heroes.Updated = id => {
                if (id == 0 || id == engine.Current)
                {
                    previousHero = -1;
                    Render();
                }
                if (id != 0 && refreshButtons.ContainsKey(id))
                    refreshButtons[id](false);
            };
            engine.Changed = async delegate {
                Render();
                await heroes.Sync(engine.Assets,engine.Supported && engine.Phase=="ChampSelect",
                    engine.Current,engine.Bench);
            };
            engine.Log = Log;
            engine.Name = Name;
            engine.StatusChanged = Render;
            countdown.Tick += delegate { UpdateTimers(true); };
            window.Closing += delegate { CommitDelayRange(); };
            window.Closed += delegate {
                countdown.Stop();
                heroes.Updated = delegate {};
                engine.Dispose();
            };
            window.SourceInitialized += delegate { FitCurrentMonitor(); };
            window.DpiChanged += delegate { window.Dispatcher.BeginInvoke(new Action(FitCurrentMonitor)); };
            Find<Grid>("TitleBar").MouseLeftButtonDown += delegate(object s,MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    try { window.DragMove(); }
                    catch (InvalidOperationException) { }
                    FitCurrentMonitor();
                }
            };
            ButtonOf("Exit").Click += delegate { window.Close(); };
            if (!demo) LaunchGame = () => Task.Run((Func<LaunchResult>)GameLauncher.Start);
            ButtonOf("Launch").Click += async delegate { await StartLeague(); };
            ButtonOf("Minimize").Click += delegate { window.WindowState=WindowState.Minimized; };
            var pin = Find<ToggleButton>("Pin");
            pin.IsChecked = options.Pinned;
            RoutedEventHandler onPin = delegate { options.Pinned=pin.IsChecked==true; UpdatePin(); Save(); };
            pin.Checked += onPin;
            pin.Unchecked += onPin;
            ButtonOf("Help").Click += delegate { Help(); };
            UpdatePin();
            ButtonOf("CreateLobby").Click += async delegate { await engine.CreateMayhemLobby(); };
            var autoAccept = Find<CheckBox>("AutoAccept");
            autoAccept.IsChecked = options.AutoAccept;
            RoutedEventHandler onAcceptToggle = async delegate {
                options.AutoAccept = autoAccept.IsChecked == true;
                Log(options.AutoAccept ? "已开启自动接受对局" : "已关闭自动接受对局",false);
                Save();
                Render();
                await engine.UpdateAutoAccept();
            };
            autoAccept.Checked += onAcceptToggle;
            autoAccept.Unchecked += onAcceptToggle;
            var autoReturn = Find<CheckBox>("AutoReturn");
            autoReturn.IsChecked = options.AutoReturn;
            RoutedEventHandler onReturnToggle = async delegate {
                options.AutoReturn = autoReturn.IsChecked == true;
                Log(options.AutoReturn ? "已开启自动返回房间" : "已关闭自动返回房间",false);
                Save();
                Render();
                await engine.UpdateAutoReturn();
            };
            autoReturn.Checked += onReturnToggle;
            autoReturn.Unchecked += onReturnToggle;
            var delaySwap = Find<CheckBox>("DelaySwap");
            delaySwap.IsChecked = options.DelaySwap;
            RoutedEventHandler onDelayToggle = delegate {
                bool on = delaySwap.IsChecked == true;
                options.DelaySwap = on;
                if (!on) engine.CancelReservation();
                UpdateDelayControls();
                Log(on ? "已切换为延迟换人（默认）" : "已切换为立即换人",false);
                Save();
                Render();
            };
            delaySwap.Checked += onDelayToggle;
            delaySwap.Unchecked += onDelayToggle;
            foreach (string key in new[]{"DelayMin","DelayMax"})
            {
                var box = Find<TextBox>(key);
                box.Text = (key=="DelayMin" ? options.DelayMinMs : options.DelayMaxMs).ToString();
                box.PreviewTextInput += delegate(object s,TextCompositionEventArgs e) {
                    e.Handled = String.IsNullOrEmpty(e.Text) || e.Text.Any(ch => ch < '0' || ch > '9');
                };
                box.PreviewKeyDown += delegate(object s,KeyEventArgs e) {
                    if (e.Key == Key.Space) { e.Handled = true; return; }
                    if (e.Key == Key.Enter) { CommitDelayRange(); Keyboard.ClearFocus(); e.Handled = true; }
                };
                DataObject.AddPastingHandler(box, delegate(object s,DataObjectPastingEventArgs e) {
                    e.CancelCommand();
                    if (!e.DataObject.GetDataPresent(typeof(string))) return;
                    var pasted = (e.DataObject.GetData(typeof(string)) as string ?? "").Trim();
                    if (pasted.Length == 0 || pasted.Any(ch => ch < '0' || ch > '9')) return;
                    var current = box.Text ?? "";
                    int start = box.SelectionStart;
                    int length = box.SelectionLength;
                    string next = current.Substring(0, start) + pasted + current.Substring(start + length);
                    if (box.MaxLength > 0 && next.Length > box.MaxLength)
                        next = next.Substring(0, box.MaxLength);
                    box.Text = next;
                    box.CaretIndex = Math.Min(start + pasted.Length, next.Length);
                });
            }
            var range = Find<StackPanel>("DelayRange");
            range.LostKeyboardFocus += delegate(object sender, KeyboardFocusChangedEventArgs e) {
                var next = e.NewFocus as DependencyObject;
                if (next == null || !range.IsAncestorOf(next)) CommitDelayRange();
            };
            UpdateDelayControls();
            Log(demo ? "演示模式，不会操作客户端" : "第三方自动化可能带来账号风险，详见使用说明",false);
            Render();
        }

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        void FitCurrentMonitor()
        {
            var source=PresentationSource.FromVisual(window);
            if (source==null || source.CompositionTarget==null) return;
            var handle=new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var area=System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            double width = 0, height = 0;
            try
            {
                uint dpiX, dpiY;
                IntPtr monitor = MonitorFromWindow(handle, 2);
                if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out dpiX, out dpiY) == 0 && dpiX > 0 && dpiY > 0)
                {
                    width = area.Width * 96.0 / dpiX;
                    height = area.Height * 96.0 / dpiY;
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            if (width <= 0 || height <= 0)
            {
                var size=source.CompositionTarget.TransformFromDevice.Transform(new Vector(area.Width,area.Height));
                width = size.X;
                height = size.Y;
            }
            if (width>0 && height>0) FitWorkArea(new Size(width,height));
        }

        internal void FitWorkArea(Size work)
        {
            // Give the bench a scrollable viewport before shrinking text or targets.
            double scale = Math.Min(1, Math.Min(work.Width / 390, work.Height / 378));
            double width = Math.Min(466, work.Width / scale);
            double height = Math.Min(528, work.Height / scale);
            bool compact = height < 470;
            var rows = Find<Grid>("Layout").RowDefinitions;
            rows[0].Height = new GridLength(compact ? 40 : 46);
            rows[1].Height = new GridLength(compact ? 90 : 118);
            rows[3].Height = new GridLength(compact ? 93 : 103);
            Find<Grid>("HistoryArea").RowDefinitions[0].Height = new GridLength(compact ? 32 : 38);
            layoutHeight = height;
            UpdateEmptyMark();
            Find<StackPanel>("Empty").Margin = new Thickness(0,0,0,compact ? 0 : 22);
            var summary = Find<Grid>("Summary");
            double summaryInset = width < 430 ? 12 : 21;
            summary.Margin = new Thickness(summaryInset,0,summaryInset,0);
            Find<Border>("HistoryFrame").Padding = new Thickness(summaryInset,0,summaryInset-6,8);
            summary.ColumnDefinitions[0].Width = new GridLength(width < 430 ? 70 : 78);
            summary.ColumnDefinitions[2].Width = new GridLength(width < 430 ? 150 : 170);
            double inset = width < 430 ? 8 : 18;
            Find<Grid>("BenchArea").Margin = new Thickness(inset,0,inset,0);
            ((FrameworkElement)window.Content).LayoutTransform = scale < 1 ? new ScaleTransform(scale,scale) : Transform.Identity;
            window.Width = width * scale;
            window.Height = height * scale;
        }

        void Save()
        {
            string target = SettingsFile ?? (demo ? null : file);
            if (target == null) return;
            try { options.Save(target); }
            catch (Exception) { Log("无法保存，设置仅在本次运行有效",true); }
        }

        void UpdateDelayControls()
        {
            var range = Find<StackPanel>("DelayRange");
            range.IsEnabled = options.DelaySwap;
            range.Opacity = options.DelaySwap ? 1 : .45;
        }

        void CommitDelayRange()
        {
            var minBox = Find<TextBox>("DelayMin");
            var maxBox = Find<TextBox>("DelayMax");
            int minVal, maxVal;
            if (!Int32.TryParse((minBox.Text ?? "").Trim(), out minVal)) minVal = options.DelayMinMs;
            if (!Int32.TryParse((maxBox.Text ?? "").Trim(), out maxVal)) maxVal = options.DelayMaxMs;
            int oldMin = options.DelayMinMs, oldMax = options.DelayMaxMs;
            options.DelayMinMs = minVal;
            options.DelayMaxMs = maxVal;
            options.Normalize();
            minBox.Text = options.DelayMinMs.ToString();
            maxBox.Text = options.DelayMaxMs.ToString();
            if (options.DelayMinMs != oldMin || options.DelayMaxMs != oldMax)
            {
                Log(engine.Reserved != 0 ? "下次预约生效 · 附加延迟 " + DelayRangeText()
                    : "已设置附加延迟为 " + DelayRangeText(), false);
                Save();
                Render();
            }
        }

        string DelayRangeText()
        {
            return options.DelayMinMs + (options.DelayMinMs == options.DelayMaxMs ? "" : "~" + options.DelayMaxMs) + "ms";
        }

        void UpdatePin()
        {
            window.Topmost = options.Pinned;
            var pin = Find<ToggleButton>("Pin");
            pin.Foreground = options.Pinned ? Mint : Dim;
            pin.ToolTip = options.Pinned ? "取消置顶" : "窗口置顶";
            Find<RotateTransform>("PinAngle").Angle = options.Pinned ? 0 : 35;
        }

        void Log(string text,bool error)
        {
            var logs = Find<StackPanel>("Logs");
            var row = new Grid { Height=26 };
            row.Children.Add(new TextBlock {Text=DateTime.Now.ToString("HH:mm:ss.fff"),HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Center,Foreground=Dim,FontFamily=new FontFamily("Consolas"),FontSize=11});
            row.Children.Add(new TextBlock {Text=text,Style=(Style)window.Resources["LogText"],VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(82,0,0,0),TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=text,
                Foreground=error ? Gold : Mint, FontSize=12});
            logs.Children.Insert(0,row);
            if (logs.Children.Count>30) logs.Children.RemoveAt(30);
            var history=Find<ScrollViewer>("History");
            // Several messages can arrive before WPF applies the next scroll offset.
            if (history.VerticalOffset <= 0) return;
            pendingHistoryShift += row.Height;
            if (pendingHistoryShift > row.Height) return;
            history.Dispatcher.BeginInvoke(DispatcherPriority.Loaded,new Action(delegate {
                if (history.VerticalOffset > 0)
                    history.ScrollToVerticalOffset(history.VerticalOffset + pendingHistoryShift);
                pendingHistoryShift=0;
            }));
        }

        void Help()
        {
            MessageBox.Show(window,
                "游戏未运行时，点击「启动英雄联盟」可通过 WeGame 启动国服客户端。如需登录、验证、选区或更新，请在 WeGame 中完成。\n\n" +
                "仅支持海克斯大乱斗与普通大乱斗。两种模式共用「自动接受对局」开关。最小化仍有效，关闭窗口即可停止。\n\n" +
                "客户端已连接且空闲时，点击「创建海克斯房」可创建并进入海克斯大乱斗房间。已有队伍会保留，进房后请在客户端手动开始匹配。\n\n" +
                "「自动返回房间」默认关闭。开启后，两种大乱斗从点赞页开始倒计时，3 秒后尝试回房，可能跳过点赞。没有点赞页时从战绩页开始。等待期间可关闭开关取消，不会自动开始匹配。\n\n" +
                "开启「延迟换人」后，自己选完就能预约。即使我方 5 人已选完，也要等客户端确认初选阶段结束，首批候补英雄才统一开始 3 秒冷却。之后新上架的英雄单独计时。\n\n" +
                "头像右下角显示剩余冷却秒数。冷却结束后点击立即换人。提前预约会在冷却后增加附加延迟（默认 120~200 毫秒，范围 0~1000 毫秒）。按回车或离开两个输入框保存。上下限相等时使用固定延迟。再次点击同一英雄可取消预约。关闭「延迟换人」后点击立即换人。两次请求至少间隔 1 秒。\n\n" +
                "「计划延迟」在点击预约时确定。预约期间修改延迟，下次预约生效。「实际延迟」从冷却结束算到发出请求，不含初选和冷却时间。立即换人只显示结果。悬停或按 Tab 进入记录后用上下键查看全文。\n\n" +
                "英雄名称和头像自动跟随本机游戏客户端更新。读取失败时优先使用缓存，其次使用内置资料。\n\n" +
                "若提示权限不足，请用相同权限运行客户端和工具。客户端更新可能导致连接失败。第三方自动化可能违反游戏规则，带来账号处罚风险。\n\n" +
                "启动时添加 --demo 参数可离线试用，不会修改正式设置。\n\n" +
                "HexSwap is not endorsed by Riot Games and does not reflect the views or opinions of Riot Games or anyone officially involved in producing or managing Riot Games properties. Riot Games and all associated properties are trademarks or registered trademarks of Riot Games, Inc.",
                "海克斯秒换 · 使用说明", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        void Empty(string title,string hint)
        {
            Label("Reason").Text=title;
            Label("Hint").Text=hint;
        }

        void UpdateEmptyMark()
        {
            double minimum = ButtonOf("Launch").Visibility == Visibility.Visible ? 510 : 480;
            Find<Grid>("EmptyMark").Visibility = layoutHeight < minimum ? Visibility.Collapsed : Visibility.Visible;
        }

        void LaunchProblem(string problem, string recovery)
        {
            launchProblem = problem;
            launchRecovery = recovery;
            Log(problem + "，" + recovery, true);
        }

        async Task StartLeague()
        {
            if (LaunchGame == null || engine.Error != -1 || requestingLaunch || launchDeadline != 0) return;
            launchProblem = null;
            requestingLaunch = true;
            Render();
            LaunchResult result;
            try { result = await LaunchGame(); }
            catch (Exception) { result = LaunchResult.Failed; }
            requestingLaunch = false;
            if (!window.IsLoaded || engine.Error != -1) return;
            switch (result)
            {
                case LaunchResult.Requested:
                case LaunchResult.AlreadyRunning:
                    launchDeadline = engine.NowMs() + 90000;
                    Log(result == LaunchResult.Requested ? "已请求 WeGame 启动英雄联盟" : "英雄联盟已在运行，等待客户端连接",false);
                    break;
                case LaunchResult.NotInstalled: LaunchProblem("未找到 WeGame","请检查安装位置或修复安装后重试"); break;
                case LaunchResult.Cancelled: Log("已取消启动英雄联盟",false); break;
                default: LaunchProblem("启动英雄联盟失败","请确认 WeGame 能正常打开后重试"); break;
            }
            Render();
        }

        void DescribeReturn()
        {
            switch (engine.ReturnState)
            {
                case ReturnStatus.Waiting:
                    int seconds = engine.ReturnSeconds;
                    Empty(seconds>0 ? seconds+" 秒后自动返回房间" : "正在确认结算状态…",
                        "关闭「自动返回房间」可取消本次返回");
                    break;
                case ReturnStatus.Sending: Empty("正在请求返回房间…","请稍候"); break;
                case ReturnStatus.AwaitingResults: Empty("等待战绩页重试回房","关闭「自动返回房间」可取消重试"); break;
                case ReturnStatus.Requested: Empty("已请求返回房间","请在客户端确认返回结果"); break;
                case ReturnStatus.Failed: Empty("自动返回房间失败","请在客户端手动返回房间"); break;
                default:
                    if (engine.Phase=="PreEndOfGame") Empty("等待战绩结算","请在客户端查看结算结果");
                    else Empty("战绩结算","可在客户端查看战绩或手动返回房间");
                    break;
            }
        }

        void Describe()
        {
            string phase = "等待选人";
            // Client discovery refreshes the disconnected view every four seconds.
            if (engine.Error != -1)
            {
                launchDeadline = 0;
                launchProblem = null;
            }
            else if (launchDeadline != 0 && engine.NowMs() >= launchDeadline)
            {
                launchDeadline = 0;
                LaunchProblem("尚未检测到游戏","请在 WeGame 中检查登录或更新状态");
            }
            bool starting = requestingLaunch || launchDeadline != 0;
            ButtonOf("Launch").Visibility = engine.Error == -1 && LaunchGame != null && !starting
                ? Visibility.Visible : Visibility.Collapsed;
            ButtonOf("CreateLobby").IsEnabled = engine.CanCreateLobby;
            UpdateEmptyMark();
            var reason = Label("Reason");
            bool hasProblem = launchProblem != null;
            reason.Foreground = hasProblem ? Gold : window.Foreground;
            if (engine.Error != 0)
            {
                phase=engine.Error==-5 ? "正在连接" : "等待连接";
                Label("Phase").Text="等待客户端";
                switch(engine.Error)
                {
                    case -5: Empty("正在连接客户端",""); break;
                    case -1:
                        if (starting)
                        {
                            phase="正在启动";
                            Empty("正在启动英雄联盟…","如需登录、验证或更新，请在 WeGame 中完成");
                        }
                        else if (hasProblem)
                        {
                            bool changed = reason.Text != launchProblem;
                            Empty(launchProblem,launchRecovery);
                            if (changed && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                            {
                                var peer = UIElementAutomationPeer.CreatePeerForElement(reason);
                                if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
                            }
                        }
                        else Empty("等待英雄联盟启动","通过 WeGame 启动，登录后自动连接");
                        break;
                    case -2: Empty("检测到多个客户端","请只保留一个客户端，工具将自动重连"); break;
                    case -3: Empty("无法读取客户端连接信息","请用相同权限运行游戏和本工具。\n若游戏以管理员身份运行，请同样启动本工具。"); break;
                    case -4: Empty("当前客户端未提供连接信息","请确认已登录游戏，工具将自动重试"); break;
                    default: Empty("暂时无法连接","请确认游戏已启动，工具将自动重试"); break;
                }
            }
            else
            {
                string mode = engine.Queue==Flow.MayhemQueue ? "海克斯大乱斗" : engine.Queue==450 ? "普通大乱斗" : "";
                switch(engine.Phase)
                {
                    case "Lobby": phase="游戏大厅"; break;
                    case "Matchmaking": phase="匹配中"; break;
                    case "ReadyCheck": phase="匹配成功"; break;
                    case "ChampSelect": phase="选择英雄"; break;
                    case "InProgress": case "GameStart": case "Reconnect": phase="对局进行中"; break;
                    case "EndOfGame": case "PreEndOfGame": case "WaitingForStats": phase="对局结束"; break;
                }
                Label("Phase").Text = mode.Length>0 ? mode : "客户端已连接";
                if (engine.Phase=="ChampSelect" && engine.Supported)
                {
                    Empty("候补席暂时为空","有新英雄时会自动显示");
                    if (engine.Current==0) phase="等待初选";
                }
                else if (engine.Phase=="ReadyCheck")
                {
                    if (engine.Accepted) Empty("已自动接受对局","等待其他玩家确认");
                    else if (engine.PlayerResponse=="Accepted") Empty("已接受对局","等待其他玩家确认");
                    else if (engine.PlayerResponse=="Declined") Empty("已拒绝对局","请在客户端查看匹配状态");
                    else if (engine.Accepting && options.CanAutoAccept(engine.Queue))
                        Empty("正在自动确认…","请留意客户端的确认结果");
                    else Empty("请在客户端确认对局","若已确认，请等待其他玩家");
                }
                else if (engine.Phase=="PreEndOfGame" || engine.Phase=="EndOfGame") DescribeReturn();
                else if (engine.Phase=="WaitingForStats")
                    Empty("等待战绩结算",engine.Supported && options.AutoReturn
                        ? "进入点赞页或战绩页后开始回房倒计时" : "请在客户端查看结算结果");
                else if (engine.Phase=="InProgress" || engine.Phase=="GameStart" || engine.Phase=="Reconnect")
                    Empty("候补席已关闭",engine.Supported && options.AutoReturn
                        ? "赛后将自动回房，可能跳过点赞" : "下一局选人时会自动显示候补英雄");
                else if (!engine.Supported && (engine.Phase=="ChampSelect" || engine.Phase=="Matchmaking"))
                    Empty("当前队列未启用","仅支持海克斯大乱斗和普通大乱斗");
                else if (engine.Phase=="None" && engine.CreatingLobby)
                    Empty("正在创建海克斯大乱斗房间…","进房后可在客户端开始匹配");
                else if (engine.Phase=="Lobby" && engine.Supported)
                    Empty("已在房间","可在客户端开始匹配");
                else Empty("等待大乱斗选人","进入选人阶段后，候补英雄会自动显示");
            }
            Label("Current").Text = engine.Current>0 ? Name(engine.Current) : phase;
            Label("Current").ToolTip = Label("Current").Text;
            Label("Current").FontSize = Label("Current").Text.Length>6 ? 16 : 20;
        }

        void UpdateBenchTip()
        {
            var tip = Label("Tip");
            tip.Foreground = Dim;
            if (engine.Bench.Length == 0) tip.Text = "";
            else if (engine.Pending != 0)
            {
                tip.Text = "正在换英雄…";
                tip.Foreground = Mint;
            }
            else if (engine.Reserved != 0)
            {
                tip.Text = "已预约 " + Name(engine.Reserved) + " · 本次 +" + engine.ReservedDelayMs + "ms" +
                    (engine.WaitingForInitialPicks ? " · 等初选结束" : "") + " · 再点取消";
                tip.Foreground = Gold;
            }
            else if (engine.Current <= 0)
            {
                tip.Text = "请先在游戏中选择初始英雄";
                tip.Foreground = Gold;
            }
            else if (options.DelaySwap && engine.WaitingForInitialPicks)
                tip.Text = "可点击预约 · 客户端结束初选后，候补英雄统一冷却 3 秒";
            else if (swapWaitTenths > 0)
            {
                tip.Text = (swapWaitTenths / 10.0).ToString("0.0",System.Globalization.CultureInfo.InvariantCulture) +
                    " 秒后可再次换人" + (options.DelaySwap && engine.Bench.Any(id => engine.CooldownRemainingMs(id)>0)
                        ? " · 倒计时中的英雄仍可预约" : "");
                tip.Foreground = Gold;
            }
            else tip.Text = options.DelaySwap
                ? "已就绪立即换 · 倒计时中点击预约，冷却后 +" + DelayRangeText()
                : "点击头像立即换英雄（立即模式）";
            tip.ToolTip = tip.Text.Length > 0 ? tip.Text : null;
        }

        void Render()
        {
            var color = engine.Error==0 ? Mint : Gold;
            var status = demo ? "演示模式" : engine.Error==0 ? "已连接" : engine.Error==-5 ? "连接中" : "未连接";
            Label("Connection").Text=status;
            Label("Connection").Foreground=color;
            Find<Ellipse>("Light").Fill=color;
            if (status!=lastStatus && !demo && engine.Error!=-5)
                Log(engine.Error==0 ? "已连接英雄联盟客户端" : "客户端未连接，正在自动重试",engine.Error!=0);
            lastStatus=status;
            Describe();
            if (previousHero!=engine.Current)
            {
                previousHero=engine.Current;
                var picture=heroes.ImageOf(engine.Current);
                Find<Ellipse>("Portrait").Fill=picture==null ? null : new ImageBrush(picture);
                Find<Ellipse>("Ring").Stroke=picture==null ? Dim : Gold;
                Find<System.Windows.Shapes.Path>("Placeholder").Visibility=picture==null ? Visibility.Visible : Visibility.Hidden;
            }
            var grid = Find<UniformGrid>("Bench");
            int count=engine.Bench.Length;
            Label("Count").Text=count.ToString();
            Find<StackPanel>("Empty").Visibility=count>0 ? Visibility.Collapsed : Visibility.Visible;
            grid.IsEnabled=engine.Pending==0 && engine.Current>0;
            grid.Opacity=grid.IsEnabled ? 1 : .62;
            // WPF sends Click on release. Detaching a pressed button on an unrelated
            // roster update loses its mouse capture. Replace only slots that changed.
            for (int slot=grid.Children.Count-1; slot>=0; slot--)
            {
                int oldId=(int)((Button)grid.Children[slot]).Tag;
                if (slot<count && engine.Bench[slot]==oldId) continue;
                refreshButtons.Remove(oldId);
                grid.Children.RemoveAt(slot);
            }
            for (int slot=0; slot<count; slot++)
            {
                int id=engine.Bench[slot];
                if (refreshButtons.ContainsKey(id)) continue;
                var portrait = new Border {Width=62, Height=62, CornerRadius=new CornerRadius(7)};
                var seconds = new TextBlock {FontSize=12,FontWeight=FontWeights.Bold,
                    Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center};
                var badge = new Border {Child=seconds,Background=(Brush)window.Resources["Field"],
                    CornerRadius=new CornerRadius(4),Padding=new Thickness(4,1,4,1),Margin=new Thickness(3),
                    HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,
                    IsHitTestVisible=false};
                portrait.Child=badge;
                var stack=new StackPanel();
                stack.Children.Add(portrait);
                var label = new TextBlock { FontSize=12, HorizontalAlignment=HorizontalAlignment.Center,
                    TextTrimming=TextTrimming.CharacterEllipsis, MaxWidth=80, Margin=new Thickness(0,4,0,0) };
                stack.Children.Add(label);
                var button = new Button {Tag=id, Content=stack, Height=93, Margin=new Thickness(1,0,1,4),
                    Foreground=Brushes.White};
                // Preserve focus and any click in progress while the image loads.
                int lastSeconds = -1;
                bool wasBlocked = false;
                refreshButtons[id] = timerOnly => {
                    int remaining = options.DelaySwap ? (int)((engine.CooldownRemainingMs(id)+999)/1000) : 0;
                    bool reserved = engine.Reserved == id;
                    bool canReserve = options.DelaySwap && (engine.WaitingForInitialPicks || remaining>0);
                    bool blocked = swapWaitTenths>0 && !reserved && !canReserve;
                    if (timerOnly && remaining==lastSeconds && blocked==wasBlocked) return remaining>0;
                    lastSeconds=remaining;
                    wasBlocked=blocked;
                    button.IsEnabled=!blocked;
                    portrait.Opacity=blocked ? .55 : 1;
                    badge.Visibility=remaining>0 ? Visibility.Visible : Visibility.Collapsed;
                    seconds.Text=remaining>0 ? remaining+"秒" : "";
                    var pic=heroes.ImageOf(id);
                    var prior=portrait.Background as ImageBrush;
                    if (pic==null) portrait.Background=Brushes.DarkSlateGray;
                    else if (prior==null || prior.ImageSource!=pic) portrait.Background=new ImageBrush(pic);
                    portrait.BorderBrush=reserved ? Gold : Brushes.Transparent;
                    portrait.BorderThickness=reserved ? new Thickness(2) : new Thickness(0);
                    label.Text=Name(id);
                    label.Foreground=reserved ? Gold : blocked ? Dim : Brushes.White;
                    string action=reserved ? "取消预约" : canReserve ? "预约换为" : blocked ? "暂不能换为" : "立即换为";
                    string timing=remaining>0 ? "，冷却剩余 "+remaining+" 秒" : "";
                    button.ToolTip=reserved ? "已预约 "+label.Text+timing+"（点击取消预约）"
                        : action+" "+label.Text+"  "+heroes.Title(id)+timing;
                    System.Windows.Automation.AutomationProperties.SetName(button,action+label.Text+timing);
                    return remaining>0;
                };
                button.Click += async delegate { await engine.Swap(id); };
                grid.Children.Insert(slot,button);
            }
            UpdateTimers(false);
        }

        internal void UpdateTimers(bool timerOnly)
        {
            long wait=engine.Bench.Length>0 && engine.Pending==0 ? engine.SwapWaitMs : 0;
            long tenths=(wait+99)/100;
            if (!timerOnly || tenths!=swapWaitTenths)
            {
                swapWaitTenths=tenths;
                UpdateBenchTip();
            }
            bool running=engine.ReturnSeconds>0 || wait>0;
            if (timerOnly && engine.ReturnState==ReturnStatus.Waiting) DescribeReturn();
            foreach (var update in refreshButtons.Values) running |= update(timerOnly);
            var interval=TimeSpan.FromMilliseconds(wait>0 ? Math.Min(100,wait) : 100);
            if (countdown.Interval!=interval) countdown.Interval=interval;
            countdown.IsEnabled=running;
        }
    }
}
