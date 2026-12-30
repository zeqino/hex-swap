using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

[assembly: AssemblyTitle("海克斯秒换")]
[assembly: AssemblyProduct("HexSwap")]
[assembly: AssemblyVersion("1.11.0.0")]
[assembly: AssemblyFileVersion("1.11.0.0")]

namespace HexSwap
{
    internal sealed partial class App
    {
        static readonly FontFamily MonoFont = new FontFamily("Consolas");
        static readonly Brush MintPillBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0x66, 0xEA, 0xD4)));
        static readonly Brush GoldPillBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x66, 0xF2, 0xC8, 0x8C)));
        static readonly Brush DangerPillBorder = Freeze(new SolidColorBrush(Color.FromArgb(0x88, 0xF2, 0x8B, 0x82)));
        static readonly Brush DefaultPillBorder = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x51, 0x64)));
        static readonly Brush CooldownBg = Freeze(new SolidColorBrush(Color.FromArgb(0xE0, 0x10, 0x18, 0x21)));
        static readonly Brush FallbackHeroBg = Freeze(new SolidColorBrush(Color.FromRgb(0x2F, 0x4F, 0x4F)));
        static readonly Brush DelayOffDotBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x55, 0x6B, 0x7F)));
        static readonly Brush PresetActiveBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x19, 0x36, 0x3B)));

        static Brush Freeze(SolidColorBrush brush)
        {
            brush.Freeze();
            return brush;
        }

        internal readonly HeroCatalog heroes;
        // True while a badge still needs another tick.
        delegate bool RefreshButton(bool timerOnly);
        readonly Dictionary<int,RefreshButton> refreshButtons = new Dictionary<int,RefreshButton>();
        readonly DispatcherTimer countdown = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(100) };
        readonly DispatcherTimer positionSaveTimer = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(250) };
        readonly DispatcherTimer updateAutoDismissTimer = new DispatcherTimer();
        readonly string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HexSwap", "settings.json");
        internal string SettingsFile { get; set; }
        internal readonly Window window;
        internal readonly Engine engine;
        internal readonly Options options;
        readonly bool demo;
        WishlistWindow wishlistWindow;
        HelpWindow helpWindow;
        internal WishlistWindow WishlistPanel { get { return wishlistWindow; } }
        internal HelpWindow HelpPanel { get { return helpWindow; } }
        internal Func<Task<LaunchResult>> LaunchGame;
        internal Func<MonitorBounds[]> GetMonitors;
        internal Func<PixelRect?> GetWindowPixelRect;
        internal Action<PixelRect> ApplyWindowPixelRect;
        internal Action<Window, PixelRect> ApplyChildPixelRect { get; set; }
        internal Action SendToBottom;
        internal IUpdater UpdaterClient;
        internal Action<string> OpenBrowser;
        internal Func<string> GetCurrentExecutablePath;
        internal Func<int> GetCurrentProcessId;
        internal Action RequestAppExit;
        internal int AutoUpdateDelayMs = 2500;
        internal int UpToDateAutoDismissMs = 4500;
        internal bool AutoUpdateEnabled;
        internal bool AutoExitEnabled;
        bool ownsUpdaterClient;
        bool windowClosed;
        bool checkingUpdate;
        bool applyingUpdate;
        UpdateInfo availableUpdate;
        CancellationTokenSource updateCts;
        CancellationTokenSource downloadCts;
        bool updateBannerVisible;
        bool updateBannerInfoOnly;
        bool updateBannerError;
        string updateBannerText;
        string updateFallbackUrl;
        bool showUpdateProgress;
        int updateProgressPercent;
        bool applyingPosition, positionManaged, wasInGame;
        bool requestingLaunch;
        long launchDeadline;
        string launchProblem, launchRecovery;
        long swapWaitTenths;
        double layoutHeight = 528;
        bool isCompactWidth;
        int lastConnLogState = -1;
        bool lastPollingFallback;
        int previousHero = -1;
        double pendingHistoryShift;
        bool syncingDelayUi;
        internal Action<string> ClipboardWriter = text => Clipboard.SetText(text);
        Brush Mint { get { return (Brush)window.Resources["Mint"]; } }
        Brush Dim { get { return (Brush)window.Resources["Dim"]; } }
        Brush Gold { get { return (Brush)window.Resources["Gold"]; } }
        Brush GoldSubtle { get { return (Brush)window.Resources["GoldSubtle"]; } }
        Brush Danger { get { return (Brush)window.Resources["Danger"]; } }
        Brush ActionInk { get { return (Brush)window.Resources["ActionInk"]; } }
        Brush RingIdle { get { return (Brush)window.Resources["RingIdle"]; } }
        Brush Ink { get { return (Brush)window.Resources["Ink"]; } }
        Brush PillBg { get { return (Brush)window.Resources["PillBg"]; } }
        Brush PillHover { get { return (Brush)window.Resources["PillHover"]; } }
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
                    if (!demo)
                    {
                        try { Updater.CleanupResidualFiles(Assembly.GetExecutingAssembly().Location); }
                        catch (Exception) { }
                    }
                    var application = new Application();
                    application.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e) {
                        e.Handled = true;
                        ReportUnhandled(e.Exception);
                        try { application.Shutdown(1); } catch (Exception) { }
                    };
                    var app = new App(demo);
                    application.MainWindow = app.window;
                    application.ShutdownMode = ShutdownMode.OnMainWindowClose;
                    application.Startup += async delegate {
                        if (app.options.Floating.Enabled) app.StartFloating();
                        else app.window.Show();
                        app.StartAutoUpdateCheck();
                        await app.engine.Run();
                    };
                    application.Run();
                }
            }
            catch (Exception ex)
            {
                ReportUnhandled(ex);
            }
        }

        internal static T LoadView<T>(string name)
        {
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var reader = new StreamReader(input))
            {
                string xaml = reader.ReadToEnd();
                string asmName = Assembly.GetExecutingAssembly().GetName().Name;
                if (asmName != "HexSwap")
                    xaml = xaml.Replace("clr-namespace:HexSwap;assembly=HexSwap", "clr-namespace:HexSwap;assembly=" + asmName);
                return (T)XamlReader.Parse(xaml);
            }
        }

        internal App(bool demo, Demo preview=null, string settingsFile=null)
        {
            this.demo = demo;
            SettingsFile = settingsFile;
            window = LoadView<Window>("Main.xaml");
            FocusCue.Attach(window);
            string versionTag = Updater.FormatVersionTag(Updater.GetCurrentAppVersion());
            Label("HistoryVersion").Text = versionTag;
            Label("MenuVersion").Text = versionTag;

            options = settingsFile != null ? Options.Read(settingsFile) : demo ? new Options() : Options.Read(file);
            if (options.HasWindowPosition())
                window.WindowStartupLocation = WindowStartupLocation.Manual;
            GetMonitors = () => EnumerateMonitors(window);
            GetWindowPixelRect = ReadWindowPixelRect;
            ApplyWindowPixelRect = WriteWindowPixelRect;
            SendToBottom = DefaultSendToBottom;
            AutoUpdateEnabled = !demo;
            AutoExitEnabled = !demo;
            if (!demo)
            {
                UpdaterClient = new Updater();
                ownsUpdaterClient = true;
            }
            OpenBrowser = OpenOfficialReleaseInBrowser;
            GetCurrentExecutablePath = () => Assembly.GetExecutingAssembly().Location;
            GetCurrentProcessId = () => {
                using (var p = Process.GetCurrentProcess()) return p.Id;
            };
            RequestAppExit = () => window.Close();
            updateCts = new CancellationTokenSource();
            heroes = new HeroCatalog(demo ? null : Path.Combine(Path.GetDirectoryName(file),"heroes"));
            engine = new Engine(demo ? (Func<IClient>)(() => preview ?? new Demo()) : LeagueClient.Connect,options);
            if (demo) engine.IsGameRunning = () => false;
            engine.CanAutoExit = () => !applyingUpdate;
            engine.AutoExitRequested = delegate {
                Action trigger = delegate {
                    if (windowClosed || applyingUpdate) return;
                    if (!AutoExitEnabled)
                    {
                        Log("演示模式：已触发随游戏自动退出（演示模式不会关闭窗口）", false);
                        return;
                    }
                    if (RequestAppExit != null) RequestAppExit();
                };
                if (window.Dispatcher.CheckAccess()) trigger();
                else window.Dispatcher.BeginInvoke(trigger);
            };
            heroes.Updated = id => {
                if (id == 0 || id == engine.Current)
                {
                    previousHero = -1;
                    Render();
                }
                if (id != 0 && refreshButtons.ContainsKey(id))
                    refreshButtons[id](false);
                if (wishlistWindow != null)
                {
                    if (id == 0) wishlistWindow.RefreshCatalogMetadata();
                    else wishlistWindow.UpdateHeroIcon(id);
                }
            };
            engine.Changed = async delegate {
                Render();
                await heroes.Sync(engine.Assets,engine.Supported && engine.Phase=="ChampSelect",
                    engine.Current,engine.Bench);
            };
            engine.Log = Log;
            engine.Name = Name;
            engine.CopyLiveChampionName = id => {
                Action copy = delegate {
                    try
                    {
                        string championName = Name(id);
                        if (String.IsNullOrWhiteSpace(championName) || championName.StartsWith("#", StringComparison.Ordinal))
                        {
                            Log("未能识别当前英雄，未复制名称", true);
                            return;
                        }
                        ClipboardWriter(championName);
                        Log("已复制当前英雄名称：" + championName, false);
                    }
                    catch (Exception ex) { Log("复制英雄名称失败 · " + ex.Message, true); }
                };
                try
                {
                    if (window.Dispatcher.CheckAccess()) copy();
                    else window.Dispatcher.BeginInvoke(copy);
                }
                catch (Exception ex) { try { Log("复制英雄名称失败 · " + ex.Message, true); } catch (Exception) { } }
            };
            engine.StatusChanged = Render;
            countdown.Tick += delegate { UpdateTimers(true); };
            positionSaveTimer.Tick += delegate {
                positionSaveTimer.Stop();
                RecordWindowPosition(true);
            };
            updateAutoDismissTimer.Tick += delegate {
                updateAutoDismissTimer.Stop();
                if (updateBannerVisible && updateBannerInfoOnly && !updateBannerError && !applyingUpdate)
                {
                    updateBannerVisible = false;
                    updateBannerInfoOnly = false;
                    RenderUpdateBanner();
                }
            };
            EventHandler onDisplayChanged = delegate {
                window.Dispatcher.BeginInvoke(new Action(delegate {
                    if (windowClosed) return;
                    if (window.IsLoaded && positionManaged) FitCurrentMonitor(true);
                    if (Strip != null && Strip.IsVisible) Strip.Reflow();
                }));
            };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += onDisplayChanged;
            Microsoft.Win32.UserPreferenceChangedEventHandler onWorkAreaChanged = delegate(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e) {
                if (e.Category == Microsoft.Win32.UserPreferenceCategory.Desktop) onDisplayChanged(sender, e);
            };
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += onWorkAreaChanged;
            window.LocationChanged += delegate {
                if (window.IsLoaded && !applyingPosition && window.WindowState == WindowState.Normal)
                {
                    positionSaveTimer.Stop();
                    positionSaveTimer.Start();
                }
            };
            window.StateChanged += delegate {
                if (window.WindowState != WindowState.Normal) positionSaveTimer.Stop();
            };
            window.Closing += delegate {
                positionSaveTimer.Stop();
                CommitDelayRange();
                RecordWindowPosition(true);
            };
            window.Closed += delegate {
                windowClosed = true;
                DisposeFloating();
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= onDisplayChanged;
                Microsoft.Win32.SystemEvents.UserPreferenceChanged -= onWorkAreaChanged;
                positionSaveTimer.Stop();
                countdown.Stop();
                updateAutoDismissTimer.Stop();
                if (downloadCts != null)
                {
                    try { downloadCts.Cancel(); } catch (Exception) { }
                    downloadCts.Dispose();
                    downloadCts = null;
                }
                if (updateCts != null)
                {
                    try { updateCts.Cancel(); } catch (Exception) { }
                    updateCts.Dispose();
                    updateCts = null;
                }
                if (ownsUpdaterClient && UpdaterClient != null)
                {
                    UpdaterClient.Dispose();
                    UpdaterClient = null;
                }
                if (wishlistWindow != null)
                {
                    var panel = wishlistWindow;
                    wishlistWindow = null;
                    try { panel.Close(); } catch (Exception) { }
                }
                if (helpWindow != null)
                {
                    var help = helpWindow;
                    helpWindow = null;
                    try { help.Close(); } catch (Exception) { }
                }
                heroes.Updated = delegate {};
                engine.Dispose();
            };
            window.SourceInitialized += delegate {
                if (options.HasWindowPosition())
                {
                    positionManaged = true;
                    if (!RestoreWindowPosition()) FitCurrentMonitor(true);
                }
                else
                {
                    positionManaged = window.WindowStartupLocation == WindowStartupLocation.CenterScreen;
                    FitCurrentMonitor(positionManaged);
                }
            };
            window.DpiChanged += delegate {
                window.Dispatcher.BeginInvoke(new Action(delegate { FitCurrentMonitor(positionManaged); }));
            };
            window.PreviewKeyDown += OnWindowPreviewKeyDown;
            Find<Grid>("TitleBar").MouseLeftButtonDown += delegate(object s,MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    SetMoreMenuOpen(false);
                    SetDelayPopoverOpen(false);
                    positionSaveTimer.Stop();
                    try { window.DragMove(); }
                    catch (InvalidOperationException) { }
                    positionManaged = true;
                    FitCurrentMonitor(true);
                    RecordWindowPosition(true);
                }
            };
            ButtonOf("FloatBtn").Click += delegate { StartFloating(); };
            ButtonOf("Exit").Click += delegate { window.Close(); };
            if (!demo) LaunchGame = () => Task.Run((Func<LaunchResult>)GameLauncher.Start);
            ButtonOf("Launch").Click += async delegate { await StartLeague(); };
            ButtonOf("Minimize").Click += delegate {
                SetMoreMenuOpen(false);
                SetDelayPopoverOpen(false);
                if (!FocusCue.GetShowFocusVisual(window))
                    FocusCue.ClearControlFocus(window);
                window.WindowState = WindowState.Minimized;
            };
            ButtonOf("MoreBtn").Click += delegate { SetMoreMenuOpen(!IsMoreMenuOpen); };
            ButtonOf("AutoStatusBtn").Click += delegate { SetMoreMenuOpen(true); };
            Find<Border>("MoreMenuBackdrop").MouseLeftButtonDown += delegate { SetMoreMenuOpen(false); };
            ButtonOf("DelayBtn").Click += delegate { SetDelayPopoverOpen(!IsDelayPopoverOpen); };
            Find<Border>("DelayBackdrop").MouseLeftButtonDown += delegate { SetDelayPopoverOpen(false); };
            ButtonOf("DelayPreset0").Click += delegate { ApplyDelayPreset(false, options.DelayMinMs, options.DelayMaxMs); };
            ButtonOf("DelayPresetFast").Click += delegate { ApplyDelayPreset(true, 20, 60); };
            ButtonOf("DelayPresetDefault").Click += delegate { ApplyDelayPreset(true, Options.DefaultDelayMinMs, Options.DefaultDelayMaxMs); };
            ButtonOf("CancelReturn").Click += delegate { Find<CheckBox>("AutoReturn").IsChecked = false; };
            ButtonOf("UpdateBadgeBtn").Click += delegate { ToggleUpdateBannerFromBadge(); };
            var pin = Find<ToggleButton>("Pin");
            pin.IsChecked = options.Pinned;
            RoutedEventHandler onPin = delegate {
                options.Pinned = pin.IsChecked == true;
                UpdatePin();
                Describe();
                Save();
            };
            pin.Checked += onPin;
            pin.Unchecked += onPin;
            ButtonOf("Help").Click += delegate { SetMoreMenuOpen(false); SetDelayPopoverOpen(false); OpenHelpWindow(); };
            var checkUpdates = Find<CheckBox>("CheckUpdates");
            checkUpdates.IsChecked = options.CheckUpdates;
            RoutedEventHandler onCheckUpdatesToggle = delegate {
                options.CheckUpdates = checkUpdates.IsChecked == true;
                Log(options.CheckUpdates ? "已开启启动时检查更新" : "已关闭启动时检查更新", false);
                Save();
            };
            checkUpdates.Checked += onCheckUpdatesToggle;
            checkUpdates.Unchecked += onCheckUpdatesToggle;
            ButtonOf("CheckUpdateBtn").Click += async delegate {
                SetMoreMenuOpen(false);
                await CheckForUpdatesAsync(true);
            };
            ButtonOf("UpdateNowBtn").Click += async delegate { await ApplyUpdateAsync(); };
            ButtonOf("UpdateNotesBtn").Click += delegate { OpenReleasePage(updateFallbackUrl); };
            ButtonOf("IgnoreUpdateBtn").Click += delegate { DismissOrIgnoreUpdate(); };
            ButtonOf("CancelUpdateBtn").Click += delegate { CancelUpdateDownload(); };
            ButtonOf("CloseUpdateBtn").Click += delegate { CollapseOrCloseUpdateBanner(); };
            ButtonOf("WishlistBtn").Click += delegate { SetMoreMenuOpen(false); SetDelayPopoverOpen(false); OpenWishlistWindow(); };
            ButtonOf("ResumeWishlist").Click += delegate { engine.ResumeWishlistForMatch(); };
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
            var autoExit = Find<CheckBox>("AutoExit");
            autoExit.IsChecked = options.AutoExit;
            RoutedEventHandler onAutoExitToggle = delegate {
                options.AutoExit = autoExit.IsChecked == true;
                Log(options.AutoExit ? "已开启随游戏自动退出" : "已关闭随游戏自动退出", false);
                Save();
                engine.UpdateAutoExit();
                Render();
            };
            autoExit.Checked += onAutoExitToggle;
            autoExit.Unchecked += onAutoExitToggle;
            var copyChampionName = Find<CheckBox>("CopyChampionName");
            copyChampionName.IsChecked = options.CopyChampionName;
            RoutedEventHandler onCopyChampionToggle = delegate {
                options.CopyChampionName = copyChampionName.IsChecked == true;
                Log(options.CopyChampionName ? "已开启进入对局时复制当前英雄名称" : "已关闭进入对局时复制当前英雄名称", false);
                Save();
            };
            copyChampionName.Checked += onCopyChampionToggle;
            copyChampionName.Unchecked += onCopyChampionToggle;
            var delaySwap = Find<CheckBox>("DelaySwap");
            delaySwap.IsChecked = options.DelaySwap;
            RoutedEventHandler onDelayToggle = delegate {
                if (syncingDelayUi) return;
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
                    if (e.Key == Key.Enter) { CommitDelayRange(); Keyboard.ClearFocus(); e.Handled = true; return; }
                    if (e.Key == Key.Escape)
                    {
                        if (HasUncommittedDelayEdit())
                        {
                            RevertDelayInputs();
                            if (IsDelayPopoverOpen) Find<CheckBox>("DelaySwap").Focus();
                            else Keyboard.ClearFocus();
                        }
                        else if (IsDelayPopoverOpen)
                        {
                            SetDelayPopoverOpen(false);
                        }
                        else
                        {
                            Keyboard.ClearFocus();
                        }
                        e.Handled = true;
                    }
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

        internal bool IsMoreMenuOpen
        {
            get { return Find<Grid>("MoreMenuLayer").Visibility == Visibility.Visible; }
        }

        internal void SetMoreMenuOpen(bool open)
        {
            var layer = Find<Grid>("MoreMenuLayer");
            bool wasOpen = layer.Visibility == Visibility.Visible;
            if (wasOpen == open) return;
            if (open) SetDelayPopoverOpen(false);
            layer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            if (open)
            {
                var firstItem = Find<CheckBox>("AutoAccept");
                firstItem.Focus();
            }
            else if (layer.IsKeyboardFocusWithin)
            {
                ButtonOf("MoreBtn").Focus();
            }
        }

        internal bool IsDelayPopoverOpen
        {
            get { return Find<Grid>("DelayPopoverLayer").Visibility == Visibility.Visible; }
        }

        internal void SetDelayPopoverOpen(bool open, bool commitInputs = true)
        {
            var layer = Find<Grid>("DelayPopoverLayer");
            bool wasOpen = layer.Visibility == Visibility.Visible;
            if (wasOpen == open) return;
            if (open)
            {
                SetMoreMenuOpen(false);
                layer.Visibility = Visibility.Visible;
                UpdateDelayControls();
                Find<CheckBox>("DelaySwap").Focus();
            }
            else
            {
                if (commitInputs) CommitDelayRange();
                bool hadFocus = layer.IsKeyboardFocusWithin;
                layer.Visibility = Visibility.Collapsed;
                UpdateDelayControls();
                if (hadFocus) ButtonOf("DelayBtn").Focus();
            }
        }

        bool HasUncommittedDelayEdit()
        {
            var minBox = Find<TextBox>("DelayMin");
            var maxBox = Find<TextBox>("DelayMax");
            return (minBox.Text ?? "").Trim() != options.DelayMinMs.ToString() ||
                   (maxBox.Text ?? "").Trim() != options.DelayMaxMs.ToString();
        }

        void RevertDelayInputs()
        {
            Find<TextBox>("DelayMin").Text = options.DelayMinMs.ToString();
            Find<TextBox>("DelayMax").Text = options.DelayMaxMs.ToString();
        }

        void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F1)
            {
                SetMoreMenuOpen(false);
                SetDelayPopoverOpen(false);
                OpenHelpWindow();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.W && Keyboard.Modifiers == ModifierKeys.Control)
            {
                SetMoreMenuOpen(false);
                SetDelayPopoverOpen(false);
                OpenWishlistWindow();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                if (IsMoreMenuOpen)
                {
                    SetMoreMenuOpen(false);
                    e.Handled = true;
                    return;
                }
                if (IsDelayPopoverOpen)
                {
                    var minBox = Find<TextBox>("DelayMin");
                    var maxBox = Find<TextBox>("DelayMax");
                    if ((minBox.IsKeyboardFocused || maxBox.IsKeyboardFocused) && HasUncommittedDelayEdit())
                    {
                        RevertDelayInputs();
                        Find<CheckBox>("DelaySwap").Focus();
                    }
                    else
                    {
                        SetDelayPopoverOpen(false);
                    }
                    e.Handled = true;
                    return;
                }
                var minInput = Find<TextBox>("DelayMin");
                var maxInput = Find<TextBox>("DelayMax");
                if (minInput.IsKeyboardFocused || maxInput.IsKeyboardFocused)
                {
                    RevertDelayInputs();
                    Keyboard.ClearFocus();
                    e.Handled = true;
                    return;
                }
                if (engine.Reserved != 0)
                {
                    engine.CancelReservation();
                    e.Handled = true;
                }
            }
        }

        static void RaiseLiveRegion(TextBlock tb)
        {
            if (tb == null || !AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged)) return;
            var peer = UIElementAutomationPeer.CreatePeerForElement(tb);
            if (peer != null) peer.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        const uint SWP_NOSIZE = 0x0001;
        const uint SWP_NOMOVE = 0x0002;
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        struct POINT { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr hwndInsertAfter, int x, int y, int cx, int cy, uint flags);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsIconic(IntPtr hwnd);

        [DllImport("shcore.dll")]
        static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        internal static void ClampChildWindow(Window child, Window owner,
            double preferredWidthDip, double preferredHeightDip, double minWidthDip, double minHeightDip,
            Func<MonitorBounds[]> getMonitors, Func<PixelRect?> getOwnerRect, bool centerOnOwner,
            Action<Window, PixelRect> applyChildRect = null, Action<double, double> onLayoutSize = null)
        {
            if (child == null) return;
            var monitors = getMonitors != null ? getMonitors() : EnumerateMonitors(owner ?? child);
            if (monitors == null || monitors.Length == 0) return;

            var rawOwnerRect = getOwnerRect != null ? getOwnerRect() : ReadWindowPixelRectFor(owner);
            PixelRect? validOwnerRect = rawOwnerRect.HasValue &&
                !WindowPlacement.IsMinimizedCoordinate(rawOwnerRect.Value.Left, rawOwnerRect.Value.Top) &&
                rawOwnerRect.Value.Width > 0 && rawOwnerRect.Value.Height > 0
                ? rawOwnerRect
                : (PixelRect?)null;

            PixelRect anchorRect;
            if (centerOnOwner)
            {
                anchorRect = validOwnerRect.HasValue ? validOwnerRect.Value : monitors[0].WorkArea;
            }
            else
            {
                var childRect = ReadWindowPixelRectFor(child);
                if (childRect.HasValue && !WindowPlacement.IsMinimizedCoordinate(childRect.Value.Left, childRect.Value.Top))
                    anchorRect = childRect.Value;
                else
                    anchorRect = validOwnerRect.HasValue ? validOwnerRect.Value : monitors[0].WorkArea;
            }

            MonitorBounds target;
            double unscaledW, unscaledH, scale;
            PixelRect placed;
            if (!WindowPlacement.ResolveChild(preferredWidthDip, preferredHeightDip, minWidthDip, minHeightDip,
                anchorRect, owner is FloatingWindow ? null : validOwnerRect, monitors, out target, out unscaledW, out unscaledH, out scale, out placed))
                return;

            if (onLayoutSize != null) onLayoutSize(unscaledW, unscaledH);

            var content = child.Content as FrameworkElement;
            if (content != null)
                content.LayoutTransform = scale < 1.0 ? new ScaleTransform(scale, scale) : Transform.Identity;
            child.Width = unscaledW * scale;
            child.Height = unscaledH * scale;

            var hwnd = new System.Windows.Interop.WindowInteropHelper(child).Handle;
            if (applyChildRect != null)
            {
                applyChildRect(child, placed);
            }
            else if (hwnd != IntPtr.Zero)
            {
                SetWindowPos(hwnd, IntPtr.Zero, placed.Left, placed.Top, placed.Width, placed.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
                RECT actual;
                if (GetWindowRect(hwnd, out actual) &&
                    (actual.Left != placed.Left || actual.Top != placed.Top ||
                     actual.Right != placed.Right || actual.Bottom != placed.Bottom))
                {
                    SetWindowPos(hwnd, IntPtr.Zero, placed.Left, placed.Top, placed.Width, placed.Height,
                        SWP_NOZORDER | SWP_NOACTIVATE);
                }
            }
            else
            {
                child.Left = placed.Left * 96.0 / target.DpiX;
                child.Top = placed.Top * 96.0 / target.DpiY;
            }
        }

        internal static PixelRect? ReadWindowPixelRectFor(Window w)
        {
            if (w == null) return null;
            var hwnd = new System.Windows.Interop.WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return null;
            RECT rect;
            if (!GetWindowRect(hwnd, out rect)) return null;
            return new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        static MonitorBounds[] EnumerateMonitors(Window window)
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens == null || screens.Length == 0) return new MonitorBounds[0];
            uint fallbackX = 96, fallbackY = 96;
            var source = window != null ? PresentationSource.FromVisual(window) : null;
            if (source != null && source.CompositionTarget != null)
            {
                var matrix = source.CompositionTarget.TransformToDevice;
                if (matrix.M11 > 0) fallbackX = (uint)Math.Round(96.0 * matrix.M11);
                if (matrix.M22 > 0) fallbackY = (uint)Math.Round(96.0 * matrix.M22);
            }
            var list = new List<MonitorBounds>(screens.Length);
            foreach (var screen in screens)
            {
                var area = screen.WorkingArea;
                if (area.Width <= 0 || area.Height <= 0) continue;
                uint dpiX = fallbackX, dpiY = fallbackY;
                try
                {
                    var center = new POINT { X = area.Left + area.Width / 2, Y = area.Top + area.Height / 2 };
                    IntPtr monitor = MonitorFromPoint(center, MONITOR_DEFAULTTONEAREST);
                    uint x, y;
                    if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out x, out y) == 0 && x > 0 && y > 0)
                    {
                        dpiX = x;
                        dpiY = y;
                    }
                }
                catch (DllNotFoundException) { }
                catch (EntryPointNotFoundException) { }
                list.Add(new MonitorBounds(new PixelRect(area.Left, area.Top, area.Right, area.Bottom), dpiX, dpiY));
            }
            return list.ToArray();
        }

        PixelRect? ReadWindowPixelRect()
        {
            return ReadWindowPixelRectFor(window);
        }

        void WriteWindowPixelRect(PixelRect rect)
        {
            PlaceWindow(window, rect);
        }

        internal static void PlaceWindow(Window window, PixelRect rect)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height,
                SWP_NOZORDER | SWP_NOACTIVATE);
            RECT actual;
            if (GetWindowRect(hwnd, out actual) &&
                (actual.Left != rect.Left || actual.Top != rect.Top ||
                 actual.Right != rect.Right || actual.Bottom != rect.Bottom))
            {
                SetWindowPos(hwnd, IntPtr.Zero, rect.Left, rect.Top, rect.Width, rect.Height,
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        void DefaultSendToBottom()
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        void ApplyPlacement(MonitorBounds target, PixelRect placed)
        {
            applyingPosition = true;
            try
            {
                FitWorkArea(new Size(target.WorkArea.Width * 96.0 / target.DpiX,
                    target.WorkArea.Height * 96.0 / target.DpiY));
                if (ApplyWindowPixelRect != null) ApplyWindowPixelRect(placed);
            }
            finally { applyingPosition = false; }
        }

        internal bool RestoreWindowPosition()
        {
            if (!options.HasWindowPosition()) return false;
            var monitors = GetMonitors != null ? GetMonitors() : new MonitorBounds[0];
            MonitorBounds target;
            PixelRect placed;
            if (!WindowPlacement.Resolve(options.WindowX.Value, options.WindowY.Value, monitors, out target, out placed))
                return false;
            ApplyPlacement(target, placed);
            return true;
        }

        internal void EnsureWindowOnScreen()
        {
            if (window.WindowState != WindowState.Normal) return;
            var current = GetWindowPixelRect != null ? GetWindowPixelRect() : null;
            if (!current.HasValue || WindowPlacement.IsMinimizedCoordinate(current.Value.Left, current.Value.Top))
                return;
            var monitors = GetMonitors != null ? GetMonitors() : new MonitorBounds[0];
            MonitorBounds target;
            PixelRect placed;
            if (!WindowPlacement.Resolve(current.Value.Left, current.Value.Top, monitors, out target, out placed))
                return;
            if (placed.Left != current.Value.Left || placed.Top != current.Value.Top ||
                placed.Width != current.Value.Width || placed.Height != current.Value.Height)
            {
                ApplyPlacement(target, placed);
            }
        }

        internal bool RecordWindowPosition(bool save)
        {
            if (window.WindowState != WindowState.Normal) return false;
            if (double.IsNaN(window.Left) || double.IsInfinity(window.Left) ||
                double.IsNaN(window.Top) || double.IsInfinity(window.Top)) return false;
            var rect = GetWindowPixelRect != null ? GetWindowPixelRect() : null;
            if (!rect.HasValue) return false;
            int x = rect.Value.Left;
            int y = rect.Value.Top;
            if (WindowPlacement.IsMinimizedCoordinate(x, y)) return false;
            bool changed = !options.WindowX.HasValue || !options.WindowY.HasValue ||
                options.WindowX.Value != x || options.WindowY.Value != y;
            options.WindowX = x;
            options.WindowY = y;
            if (save && changed) Save();
            return true;
        }

        void FitCurrentMonitor(bool clampToWorkArea)
        {
            var source=PresentationSource.FromVisual(window);
            if (source==null || source.CompositionTarget==null) return;
            var handle=new System.Windows.Interop.WindowInteropHelper(window).Handle;
            var area=System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            double width = 0, height = 0;
            try
            {
                uint dpiX, dpiY;
                IntPtr monitor = MonitorFromWindow(handle, MONITOR_DEFAULTTONEAREST);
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
            if (clampToWorkArea) EnsureWindowOnScreen();
        }

        internal void FitWorkArea(Size work)
        {
            // Give the bench a scrollable viewport before shrinking text or targets.
            double width, height, scale;
            WindowPlacement.ComputeLogicalSize(work.Width, work.Height, out width, out height, out scale);
            bool compact = height < 470;
            bool narrow = width < 430;
            isCompactWidth = narrow;
            double rail = narrow ? 12 : 20;

            Find<RowDefinition>("TitleRow").Height = new GridLength(compact ? 40 : 46);
            Find<RowDefinition>("SummaryRow").Height = new GridLength(compact ? 84 : 100);
            Find<RowDefinition>("HistoryRow").Height = new GridLength(compact ? 93 : 103);
            Find<Grid>("HistoryArea").RowDefinitions[0].Height = new GridLength(compact ? 30 : 34);
            layoutHeight = height;
            UpdateEmptyMark();
            Find<StackPanel>("Empty").Margin = new Thickness(0,0,0,compact ? 0 : 22);

            // Unified left alignment baseline across TitleBar, Summary, BenchArea, and HistoryFrame.
            Find<Grid>("TitleBar").Margin = new Thickness(rail, 0, narrow ? 6 : 8, 0);
            Label("AppTitle").Margin = narrow ? new Thickness(7, 0, 8, 0) : new Thickness(10, 0, 14, 0);
            double headerBtnW = narrow ? 32 : 34;
            double headerBtnH = compact ? 30 : 32;
            var moreBtn = ButtonOf("MoreBtn");
            var pinBtn = Find<ToggleButton>("Pin");
            var minBtn = ButtonOf("Minimize");
            var exitBtn = ButtonOf("Exit");
            ButtonOf("FloatBtn").Width = moreBtn.Width = pinBtn.Width = minBtn.Width = exitBtn.Width = headerBtnW;
            ButtonOf("FloatBtn").Height = moreBtn.Height = pinBtn.Height = minBtn.Height = exitBtn.Height = headerBtnH;

            var summary = Find<Grid>("Summary");
            summary.Margin = new Thickness(rail, 0, rail, 0);
            summary.ColumnDefinitions[0].Width = new GridLength(narrow ? 72 : 78);
            Find<StackPanel>("SummaryInfo").Margin = narrow ? new Thickness(0, 0, 10, 0) : new Thickness(0, 0, 14, 0);
            bool compactCreate = compact || narrow;
            var createBtn = ButtonOf("CreateLobby");
            createBtn.Height = compactCreate ? 30 : 34;
            createBtn.MinWidth = narrow ? 102 : 118;
            createBtn.Padding = narrow ? new Thickness(12, 0, 12, 0) : new Thickness(16, 0, 16, 0);
            createBtn.FontSize = narrow ? 12 : 13;

            var currentLabel = Label("Current");
            currentLabel.TextWrapping = compact ? TextWrapping.NoWrap : TextWrapping.Wrap;
            currentLabel.MaxHeight = compact ? 28 : 48;
            var autoStatusBtn = ButtonOf("AutoStatusBtn");
            autoStatusBtn.Margin = compact ? new Thickness(-6, 0, 0, -2) : new Thickness(-6, 1, 0, -2);

            Find<Grid>("BenchArea").Margin = new Thickness(rail, 0, rail, 0);
            Label("Count").Margin = narrow ? new Thickness(5, 0, 5, 0) : new Thickness(6, 0, 8, 0);
            ButtonOf("WishlistBtn").Padding = narrow ? new Thickness(5, 0, 5, 0) : new Thickness(7, 0, 7, 0);
            ButtonOf("DelayBtn").Padding = narrow ? new Thickness(6, 0, 6, 0) : new Thickness(8, 0, 8, 0);

            var delayPopover = Find<Border>("DelayPopover");
            double delayTop = (compact ? 40 : 46) + (compact ? 84 : 100) + 32;
            double delayBottom = compact ? 8 : 10;
            delayPopover.Width = narrow ? 276 : 278;
            delayPopover.Padding = compact ? new Thickness(11, 9, 11, 9) : new Thickness(12, 10, 12, 10);
            if (delayPopup == null) delayPopover.Margin = new Thickness(0, delayTop, rail, delayBottom);
            delayPopover.MaxHeight = Math.Max(140, height - delayTop - delayBottom - 2);

            Find<Border>("HistoryFrame").Padding = new Thickness(rail, 0, narrow ? 10 : 16, 8);
            Find<Border>("UpdateBanner").Margin = narrow || compact
                ? new Thickness(8, 0, 8, 0)
                : new Thickness(12, 0, 12, 0);

            var moreMenu = Find<Border>("MoreMenu");
            moreMenu.Width = narrow ? 208 : 216;
            moreMenu.Padding = compact ? new Thickness(6, 4, 6, 4) : new Thickness(6);
            double menuTop = compact ? 36 : 42;
            double menuBottom = compact ? 8 : 10;
            moreMenu.Margin = new Thickness(0, menuTop, narrow ? 6 : 10, menuBottom);
            moreMenu.MaxHeight = Math.Max(160, height - menuTop - menuBottom - 2);
            double menuItemH = compact ? 26 : 28;
            Find<CheckBox>("AutoAccept").Height = menuItemH;
            Find<CheckBox>("AutoReturn").Height = menuItemH;
            Find<CheckBox>("AutoExit").Height = menuItemH;
            Find<CheckBox>("CheckUpdates").Height = menuItemH;
            ButtonOf("CheckUpdateBtn").Height = menuItemH;
            ButtonOf("Help").Height = menuItemH;
            var divMargin = compact ? new Thickness(4, 3, 4, 3) : new Thickness(4, 5, 4, 5);
            Find<Border>("MenuDivider1").Margin = divMargin;
            Find<Border>("MenuDivider2").Margin = divMargin;

            RenderUpdateBanner();
            ((FrameworkElement)window.Content).LayoutTransform = scale < 1 ? new ScaleTransform(scale,scale) : Transform.Identity;
            window.Width = width * scale;
            window.Height = height * scale;
        }

        internal void Save()
        {
            string target = SettingsFile ?? (demo ? null : file);
            if (target == null) return;
            try { options.Save(target); }
            catch (Exception) { Log("无法保存，设置仅在本次运行有效",true); }
        }

        internal WishlistWindow OpenWishlistWindow()
        {
            SetMoreMenuOpen(false);
            SetDelayPopoverOpen(false);
            if (wishlistWindow != null)
            {
                if (wishlistWindow.WindowState == WindowState.Minimized)
                    wishlistWindow.WindowState = WindowState.Normal;
                wishlistWindow.SyncExternalState();
                if (window.ShowActivated) wishlistWindow.Activate();
                return wishlistWindow;
            }
            Window host = Strip != null && Strip.IsVisible ? (Window)Strip : window;
            var panel = new WishlistWindow(host, options, heroes, engine, delegate {
                Save();
                engine.UpdateWishlist();
            }, () => GetMonitors != null ? GetMonitors() : EnumerateMonitors(host),
               () => host == Strip ? ReadWindowPixelRectFor(host) : GetWindowPixelRect != null ? GetWindowPixelRect() : ReadWindowPixelRect(),
               () => ApplyChildPixelRect);
            panel.ShowActivated = window.ShowActivated;
            if (FocusCue.GetShowFocusVisual(window))
                FocusCue.SetShowFocusVisual(panel, true);
            panel.Closed += delegate {
                if (wishlistWindow == panel) wishlistWindow = null;
                if (window.IsLoaded && window.IsVisible && window.ShowActivated)
                {
                    try { window.Activate(); } catch (Exception) { }
                }
            };
            wishlistWindow = panel;
            panel.Show();
            return panel;
        }

        internal HelpWindow OpenHelpWindow()
        {
            SetMoreMenuOpen(false);
            SetDelayPopoverOpen(false);
            if (helpWindow != null)
            {
                if (helpWindow.WindowState == WindowState.Minimized)
                    helpWindow.WindowState = WindowState.Normal;
                if (window.ShowActivated) helpWindow.Activate();
                return helpWindow;
            }
            string versionTag = Updater.FormatVersionTag(Updater.GetCurrentAppVersion());
            var help = new HelpWindow(window, versionTag,
                () => GetMonitors != null ? GetMonitors() : EnumerateMonitors(window),
                () => GetWindowPixelRect != null ? GetWindowPixelRect() : ReadWindowPixelRect(),
                () => ApplyChildPixelRect);
            help.ShowActivated = window.ShowActivated;
            if (FocusCue.GetShowFocusVisual(window))
                FocusCue.SetShowFocusVisual(help, true);
            help.Closed += delegate {
                if (helpWindow == help) helpWindow = null;
                if (window.IsLoaded && window.IsVisible && window.ShowActivated)
                {
                    try { window.Activate(); } catch (Exception) { }
                }
            };
            helpWindow = help;
            help.Show();
            return help;
        }

        void UpdateAutoStatusUi()
        {
            var btn = ButtonOf("AutoStatusBtn");
            var text = Label("AutoStatusText");
            var items = new List<string>(3);
            if (options.AutoAccept) items.Add("自动接受");
            if (options.AutoReturn) items.Add("自动回房");
            if (options.AutoExit) items.Add("随游戏退出");
            if (items.Count == 0)
            {
                btn.Visibility = Visibility.Collapsed;
                text.Text = "";
                AutomationProperties.SetName(btn, "自动化设置");
                return;
            }
            string summary = "已开：" + String.Join(" · ", items);
            bool changed = text.Text != summary;
            text.Text = summary;
            btn.Visibility = Visibility.Visible;
            AutomationProperties.SetName(btn, summary + "，点击打开自动化设置");
            if (changed) RaiseLiveRegion(text);
        }

        void UpdateWishlistUi()
        {
            var btn = ButtonOf("WishlistBtn");
            var label = Label("WishlistBtnText");
            int count = options.Wishlist == null ? 0 : options.Wishlist.Length;
            string caption = count > 0 ? "心愿 " + count : "心愿单";
            label.Text = caption;
            AutomationProperties.SetName(btn, caption);
            btn.Foreground = count > 0 ? (options.AutoWishlist ? Mint : Gold) : Ink;
            btn.BorderBrush = count > 0 ? (options.AutoWishlist ? MintPillBorder : GoldPillBorder) : DefaultPillBorder;
            btn.ToolTip = count > 0
                ? "管理英雄心愿单（已添加 " + count + " 个 · " + (options.AutoWishlist ? "自动预约已开启" : "仅高亮显示") + " · Ctrl+W）"
                : "管理有序英雄心愿单与自动预约开关（Ctrl+W）";
            if (wishlistWindow != null) wishlistWindow.SyncExternalState();
        }

        void ApplyDelayPreset(bool enableDelay, int minMs, int maxMs)
        {
            bool modeChanged = options.DelaySwap != enableDelay;
            if (!enableDelay)
            {
                options.DelaySwap = false;
                syncingDelayUi = true;
                try { Find<CheckBox>("DelaySwap").IsChecked = false; }
                finally { syncingDelayUi = false; }
                engine.CancelReservation();
                UpdateDelayControls();
                if (modeChanged)
                {
                    Log("已切换为立即换人", false);
                    Save();
                    Render();
                }
                return;
            }
            int oldMin = options.DelayMinMs, oldMax = options.DelayMaxMs;
            options.DelaySwap = true;
            options.DelayMinMs = minMs;
            options.DelayMaxMs = maxMs;
            options.Normalize();
            syncingDelayUi = true;
            try
            {
                Find<CheckBox>("DelaySwap").IsChecked = true;
                Find<TextBox>("DelayMin").Text = options.DelayMinMs.ToString();
                Find<TextBox>("DelayMax").Text = options.DelayMaxMs.ToString();
            }
            finally { syncingDelayUi = false; }
            UpdateDelayControls();
            bool rangeChanged = options.DelayMinMs != oldMin || options.DelayMaxMs != oldMax;
            if (modeChanged || rangeChanged)
            {
                Log(modeChanged
                    ? "已切换为延迟换人 · 附加延迟 " + DelayRangeText()
                    : (engine.Reserved != 0 ? "下次预约生效 · 附加延迟 " + DelayRangeText()
                        : "已设置附加延迟为 " + DelayRangeText()), false);
                Save();
                Render();
            }
        }

        string DelayCapsuleText()
        {
            if (!options.DelaySwap) return "即时换人";
            return options.DelayMinMs == options.DelayMaxMs
                ? "延迟 " + options.DelayMinMs + "ms"
                : "延迟 " + options.DelayMinMs + "\u2013" + options.DelayMaxMs + "ms";
        }

        void StyleDelayPreset(Button btn, bool active)
        {
            btn.Background = active ? PresetActiveBgBrush : PillBg;
            btn.BorderBrush = active ? MintPillBorder : DefaultPillBorder;
            btn.Foreground = active ? Mint : Ink;
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }

        void UpdateDelayControls()
        {
            bool delayOn = options.DelaySwap;
            bool expanded = IsDelayPopoverOpen;

            var range = Find<StackPanel>("DelayRange");
            range.IsEnabled = delayOn;
            range.Opacity = delayOn ? 1 : .45;
            Label("DelayRangeLabel").Opacity = delayOn ? 1 : .45;

            var btn = ButtonOf("DelayBtn");
            var dot = Find<Ellipse>("DelayBtnDot");
            var text = Label("DelayBtnText");
            string caption = DelayCapsuleText();
            text.Text = caption;
            dot.Fill = delayOn ? Mint : DelayOffDotBrush;
            Find<RotateTransform>("DelayBtnChevronAngle").Angle = expanded ? 180 : 0;

            if (expanded)
            {
                btn.Background = PillHover;
                btn.BorderBrush = MintPillBorder;
                btn.Foreground = Mint;
            }
            else
            {
                btn.Background = PillBg;
                btn.BorderBrush = DefaultPillBorder;
                btn.Foreground = delayOn ? Ink : Dim;
            }

            AutomationProperties.SetName(btn, "延迟换人设置，" + caption);
            btn.ToolTip = delayOn
                ? "当前：延迟换人（预约冷却后附加 " + DelayRangeText() + "）\n点击调整延迟开关、范围或快捷预设"
                : "当前：即时换人（点击候补头像立即请求换人）\n点击调整延迟开关、范围或快捷预设";

            StyleDelayPreset(ButtonOf("DelayPreset0"), !delayOn);
            StyleDelayPreset(ButtonOf("DelayPresetFast"), delayOn && options.DelayMinMs == 20 && options.DelayMaxMs == 60);
            StyleDelayPreset(ButtonOf("DelayPresetDefault"), delayOn && options.DelayMinMs == Options.DefaultDelayMinMs && options.DelayMaxMs == Options.DefaultDelayMaxMs);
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
            UpdateDelayControls();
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

        internal bool IsInGame { get { return engine.Error == 0 && Engine.IsInGamePhase(engine.Phase); } }
        internal bool IsTopmostSuppressed { get { return options.Pinned && IsInGame; } }

        void UpdatePin()
        {
            bool inGame = IsInGame;
            bool effectiveTopmost = options.Pinned && !inGame;
            bool suppressed = options.Pinned && inGame;
            bool wasTopmost = window.Topmost;
            bool enteredGame = inGame && !wasInGame;
            wasInGame = inGame;

            if (window.Topmost != effectiveTopmost)
                window.Topmost = effectiveTopmost;

            if (inGame && (enteredGame || wasTopmost))
            {
                if (SendToBottom != null) SendToBottom();
            }

            var pin = Find<ToggleButton>("Pin");
            pin.Foreground = effectiveTopmost ? Mint : suppressed ? Gold : Dim;
            string tip = effectiveTopmost
                ? "已置顶（点击取消置顶，对局中自动取消并沉底）"
                : suppressed
                    ? "对局中已自动取消置顶，结束后自动恢复"
                    : "窗口置顶";
            pin.ToolTip = tip;
            AutomationProperties.SetHelpText(pin, tip);
            Find<RotateTransform>("PinAngle").Angle = effectiveTopmost ? 0 : 35;
        }

        void Log(string text,bool error)
        {
            if (Strip != null && Strip.IsVisible) Strip.Notify(text, error);
            var logs = Find<StackPanel>("Logs");
            var row = new Grid { Height=26 };
            row.Children.Add(new TextBlock {Text=DateTime.Now.ToString("HH:mm:ss.fff"),HorizontalAlignment=HorizontalAlignment.Left,
                VerticalAlignment=VerticalAlignment.Center,Foreground=Dim,FontFamily=MonoFont,FontSize=11});
            row.Children.Add(new TextBlock {Text=text,Style=(Style)window.Resources["LogText"],VerticalAlignment=VerticalAlignment.Center,
                Margin=new Thickness(82,0,0,0),TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=text,
                Foreground=error ? Danger : Mint, FontSize=12});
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

        static string FormatPackageSize(long bytes)
        {
            if (bytes <= 0) return null;
            if (bytes >= 1024L * 1024L)
                return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            return Math.Max(1, (int)Math.Round(bytes / 1024.0)).ToString(CultureInfo.InvariantCulture) + " KB";
        }

        static string FormatAvailableBannerText(UpdateInfo release)
        {
            if (release == null) return "";
            string size = FormatPackageSize(release.ExeSize);
            return size != null
                ? "发现新版 " + release.TagName + " · " + size
                : "发现新版 " + release.TagName;
        }

        static void OpenOfficialReleaseInBrowser(string url)
        {
            string safeUrl = Updater.IsOfficialGitHubUrl(url) ? url : Updater.DefaultReleasesPageUrl;
            try
            {
                var proc = Process.Start(new ProcessStartInfo(safeUrl) { UseShellExecute = true });
                if (proc != null) proc.Dispose();
            }
            catch (Exception) { }
        }

        void OpenReleasePage(string preferredUrl)
        {
            string url = preferredUrl;
            if (String.IsNullOrWhiteSpace(url) && availableUpdate != null)
                url = availableUpdate.ReleaseUrl;
            if (!Updater.IsOfficialGitHubUrl(url))
                url = Updater.DefaultReleasesPageUrl;
            if (OpenBrowser != null) OpenBrowser(url);
        }

        internal void StartAutoUpdateCheck()
        {
            var ignoredTask = RunAutoUpdateCheckAsync();
            if (ignoredTask != null)
            {
                ignoredTask.ContinueWith(delegate { }, TaskContinuationOptions.OnlyOnFaulted);
            }
        }

        internal async Task RunAutoUpdateCheckAsync()
        {
            if (windowClosed || !AutoUpdateEnabled || !options.CheckUpdates || UpdaterClient == null)
                return;
            var cts = updateCts;
            if (cts == null || cts.IsCancellationRequested) return;
            try
            {
                if (AutoUpdateDelayMs > 0)
                    await Task.Delay(AutoUpdateDelayMs, cts.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            if (windowClosed || !options.CheckUpdates || UpdaterClient == null) return;
            await CheckForUpdatesAsync(false);
        }

        void StartAutoDismissTimer()
        {
            updateAutoDismissTimer.Stop();
            if (UpToDateAutoDismissMs <= 0) return;
            updateAutoDismissTimer.Interval = TimeSpan.FromMilliseconds(UpToDateAutoDismissMs);
            updateAutoDismissTimer.Start();
        }

        void ToggleUpdateBannerFromBadge()
        {
            if (availableUpdate == null && !applyingUpdate) return;
            updateAutoDismissTimer.Stop();
            updateBannerInfoOnly = false;
            updateBannerVisible = applyingUpdate ? true : !updateBannerVisible;
            if (updateBannerVisible && String.IsNullOrEmpty(updateBannerText) && availableUpdate != null)
                updateBannerText = FormatAvailableBannerText(availableUpdate);
            RenderUpdateBanner();
        }

        void CollapseOrCloseUpdateBanner()
        {
            updateAutoDismissTimer.Stop();
            updateBannerVisible = false;
            if (updateBannerInfoOnly)
            {
                updateBannerInfoOnly = false;
                updateBannerError = false;
            }
            RenderUpdateBanner();
        }

        internal void CancelUpdateDownload()
        {
            if (!applyingUpdate) return;
            var cts = downloadCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (Exception) { }
            }
        }

        internal async Task CheckForUpdatesAsync(bool manual)
        {
            if (windowClosed || checkingUpdate || applyingUpdate) return;
            updateAutoDismissTimer.Stop();
            var updater = UpdaterClient;
            if (updater == null)
            {
                if (manual)
                {
                    availableUpdate = null;
                    updateBannerVisible = true;
                    updateBannerInfoOnly = true;
                    updateBannerError = false;
                    showUpdateProgress = false;
                    updateBannerText = "演示模式不检查在线更新";
                    updateFallbackUrl = Updater.DefaultReleasesPageUrl;
                    RenderUpdateBanner();
                    StartAutoDismissTimer();
                    Log("演示模式不检查在线更新", false);
                }
                return;
            }
            var cts = updateCts;
            if (cts == null || cts.IsCancellationRequested) return;

            checkingUpdate = true;
            RenderUpdateBanner();
            UpdateCheckResult result;
            try
            {
                result = await updater.CheckLatestAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                checkingUpdate = false;
                if (!windowClosed) RenderUpdateBanner();
                return;
            }
            catch (Exception)
            {
                result = new UpdateCheckResult
                {
                    Status = UpdateCheckStatus.Failed,
                    CurrentVersion = updater.CurrentVersion,
                    ErrorMessage = "网络连接失败"
                };
            }
            checkingUpdate = false;
            if (windowClosed) return;

            if (result == null)
            {
                RenderUpdateBanner();
                return;
            }

            if (result.Status == UpdateCheckStatus.UpdateAvailable && result.Latest != null)
            {
                bool ignored = !manual && Updater.IsSameVersionTag(options.IgnoredUpdateVersion, result.Latest.TagName);
                if (ignored)
                {
                    RenderUpdateBanner();
                    return;
                }
                availableUpdate = result.Latest;
                updateFallbackUrl = result.Latest.ReleaseUrl ?? Updater.DefaultReleasesPageUrl;
                bool quietMode = !manual && ((engine.Phase == "ChampSelect" && engine.Supported) || layoutHeight < 470);
                updateBannerVisible = !quietMode;
                updateBannerInfoOnly = false;
                updateBannerError = false;
                showUpdateProgress = false;
                updateProgressPercent = 0;
                updateBannerText = FormatAvailableBannerText(result.Latest);
                RenderUpdateBanner();
                Log(manual
                    ? "发现新版本 " + result.Latest.TagName
                    : "发现新版本 " + result.Latest.TagName + "，可点击标题栏徽章更新", false);
                return;
            }

            if (result.Status == UpdateCheckStatus.UpToDate)
            {
                if (manual)
                {
                    string curTag = Updater.FormatVersionTag(result.CurrentVersion ?? updater.CurrentVersion);
                    availableUpdate = null;
                    updateFallbackUrl = Updater.DefaultReleasesPageUrl;
                    updateBannerVisible = true;
                    updateBannerInfoOnly = true;
                    updateBannerError = false;
                    showUpdateProgress = false;
                    updateBannerText = "已是最新版 " + curTag;
                    RenderUpdateBanner();
                    StartAutoDismissTimer();
                    Log("已是最新版 " + curTag, false);
                }
                else
                {
                    RenderUpdateBanner();
                }
                return;
            }

            if (manual)
            {
                string reason = String.IsNullOrWhiteSpace(result.ErrorMessage) ? "网络异常" : result.ErrorMessage;
                availableUpdate = null;
                updateFallbackUrl = Updater.DefaultReleasesPageUrl;
                updateBannerVisible = true;
                updateBannerInfoOnly = true;
                updateBannerError = true;
                showUpdateProgress = false;
                updateBannerText = "检查失败（" + reason + "）";
                RenderUpdateBanner();
                Log("检查更新失败（" + reason + "）", true);
            }
            else
            {
                RenderUpdateBanner();
            }
        }

        internal async Task ApplyUpdateAsync()
        {
            if (windowClosed || applyingUpdate || checkingUpdate || availableUpdate == null || UpdaterClient == null)
                return;
            var rootCts = updateCts;
            if (rootCts == null || rootCts.IsCancellationRequested) return;

            updateAutoDismissTimer.Stop();
            var targetRelease = availableUpdate;
            var updater = UpdaterClient;
            var childCts = CancellationTokenSource.CreateLinkedTokenSource(rootCts.Token);
            downloadCts = childCts;

            applyingUpdate = true;
            engine.CancelAutoExitForUpdate();
            updateBannerVisible = true;
            updateBannerInfoOnly = false;
            updateBannerError = false;
            showUpdateProgress = true;
            updateProgressPercent = 0;
            updateFallbackUrl = targetRelease.ReleaseUrl ?? Updater.DefaultReleasesPageUrl;
            updateBannerText = "正在准备更新 " + targetRelease.TagName + "…";
            RenderUpdateBanner();

            Action<UpdateProgress> reportProgress = progress => {
                if (windowClosed || progress == null) return;
                Action applyUi = delegate {
                    if (windowClosed || !applyingUpdate) return;
                    updateProgressPercent = Math.Max(0, Math.Min(100, progress.Percent));
                    switch (progress.Stage)
                    {
                        case UpdateStage.CheckingPermission:
                            updateBannerText = "正在检查目录写入权限…";
                            break;
                        case UpdateStage.DownloadingChecksum:
                            updateBannerText = "正在获取 SHA-256 校验文件…";
                            break;
                        case UpdateStage.DownloadingBinary:
                            updateBannerText = "正在下载 " + targetRelease.TagName + " · " + updateProgressPercent + "%";
                            break;
                        case UpdateStage.Verifying:
                            updateProgressPercent = 100;
                            updateBannerText = "正在校验 SHA-256…";
                            break;
                        case UpdateStage.LaunchingUpdater:
                            updateProgressPercent = 100;
                            updateBannerText = "校验通过，即将重启更新…";
                            break;
                    }
                    RenderUpdateBanner();
                };
                if (window.Dispatcher.CheckAccess()) applyUi();
                else window.Dispatcher.BeginInvoke(applyUi);
            };

            string exePath = GetCurrentExecutablePath != null ? GetCurrentExecutablePath() : "";
            UpdateApplyResult applyResult;
            try
            {
                applyResult = await updater.DownloadAndPrepareAsync(targetRelease, exePath, reportProgress, childCts.Token);
            }
            catch (OperationCanceledException)
            {
                applyResult = new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Cancelled,
                    FallbackUrl = updateFallbackUrl
                };
            }
            catch (Exception ex)
            {
                applyResult = new UpdateApplyResult
                {
                    Status = UpdateApplyStatus.Failed,
                    ErrorMessage = ex.Message,
                    FallbackUrl = updateFallbackUrl
                };
            }
            finally
            {
                if (downloadCts == childCts) downloadCts = null;
                childCts.Dispose();
            }

            if (windowClosed) return;
            if (applyResult == null)
            {
                applyingUpdate = false;
                showUpdateProgress = false;
                updateBannerError = true;
                updateBannerText = "更新失败：未知错误";
                RenderUpdateBanner();
                return;
            }

            if (!String.IsNullOrWhiteSpace(applyResult.FallbackUrl))
                updateFallbackUrl = applyResult.FallbackUrl;

            if (applyResult.Status == UpdateApplyStatus.ReadyToRestart)
            {
                updateBannerError = false;
                updateProgressPercent = 100;
                updateBannerText = "校验通过，即将重启更新…";
                RenderUpdateBanner();

                int pid = GetCurrentProcessId != null ? GetCurrentProcessId() : 0;
                string launchErr;
                if (updater.LaunchReplacement(exePath, applyResult.StagedPath, pid, out launchErr))
                {
                    Log("校验通过，即将重启并更新至 " + targetRelease.TagName, false);
                    if (RequestAppExit != null) RequestAppExit();
                    return;
                }

                applyingUpdate = false;
                showUpdateProgress = false;
                updateBannerError = true;
                string errMsg = String.IsNullOrWhiteSpace(launchErr) ? "启动替换进程失败" : launchErr;
                updateBannerText = "更新失败：" + errMsg;
                RenderUpdateBanner();
                Log(updateBannerText, true);
                return;
            }

            applyingUpdate = false;
            showUpdateProgress = false;

            if (applyResult.Status == UpdateApplyStatus.PermissionDenied)
            {
                updateBannerError = true;
                updateBannerText = String.IsNullOrWhiteSpace(applyResult.ErrorMessage)
                    ? "当前目录无写入权限，已为你打开下载页"
                    : applyResult.ErrorMessage;
                RenderUpdateBanner();
                Log(updateBannerText, true);
                OpenReleasePage(updateFallbackUrl);
                return;
            }

            if (applyResult.Status == UpdateApplyStatus.Cancelled)
            {
                updateBannerError = false;
                updateBannerText = FormatAvailableBannerText(targetRelease);
                RenderUpdateBanner();
                Log("已取消更新下载", false);
                return;
            }

            updateBannerError = true;
            string failReason = String.IsNullOrWhiteSpace(applyResult.ErrorMessage) ? "请手动下载替换" : applyResult.ErrorMessage;
            updateBannerText = "更新失败：" + failReason;
            RenderUpdateBanner();
            Log(updateBannerText, true);
        }

        void DismissOrIgnoreUpdate()
        {
            if (applyingUpdate) return;
            updateAutoDismissTimer.Stop();
            if (!updateBannerInfoOnly && availableUpdate != null)
            {
                string tag = availableUpdate.TagName;
                options.IgnoredUpdateVersion = tag;
                Save();
                Log("已忽略版本 " + tag + "（手动检查更新仍可查看）", false);
                availableUpdate = null;
            }
            updateBannerVisible = false;
            updateBannerInfoOnly = false;
            updateBannerError = false;
            showUpdateProgress = false;
            RenderUpdateBanner();
        }

        void RenderUpdateBanner()
        {
            var checkBtn = ButtonOf("CheckUpdateBtn");
            checkBtn.IsEnabled = !checkingUpdate && !applyingUpdate;
            var checkHint = Label("CheckUpdateHint");
            checkHint.Text = checkingUpdate ? "检查中…" : (availableUpdate != null ? availableUpdate.TagName : "");
            checkHint.Foreground = availableUpdate != null ? Gold : Dim;

            var badgeBtn = ButtonOf("UpdateBadgeBtn");
            bool showBadge = availableUpdate != null || applyingUpdate;
            badgeBtn.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
            // Free space for the live connection label when the update badge shares a narrow header.
            Find<System.Windows.Shapes.Path>("Mark").Visibility = isCompactWidth && showBadge ? Visibility.Collapsed : Visibility.Visible;
            Label("AppTitle").FontSize = isCompactWidth && showBadge ? 13 : 15;
            if (showBadge)
            {
                string tag = availableUpdate != null ? availableUpdate.TagName : "";
                badgeBtn.Content = applyingUpdate
                    ? (isCompactWidth ? "↑ 更新中" : "↑ " + updateProgressPercent + "%")
                    : (isCompactWidth ? "↑ 新版" : "↑ " + tag);
                Brush badgeTone = updateBannerError ? Danger : (applyingUpdate ? Mint : Gold);
                badgeBtn.Foreground = badgeTone;
                badgeBtn.BorderBrush = updateBannerError ? DangerPillBorder : (applyingUpdate ? MintPillBorder : GoldPillBorder);
                badgeBtn.ToolTip = applyingUpdate
                    ? "正在下载更新，点击查看进度"
                    : (updateBannerVisible ? "点击收起更新卡片" : "发现新版本 " + tag + "，点击展开更新操作");
            }

            var banner = Find<Border>("UpdateBanner");
            banner.Visibility = updateBannerVisible ? Visibility.Visible : Visibility.Collapsed;
            Find<Grid>("HistoryArea").Visibility = updateBannerVisible ? Visibility.Hidden : Visibility.Visible;
            if (!updateBannerVisible) return;

            var dot = Find<Ellipse>("UpdateDot");
            var status = Label("UpdateStatus");
            Brush tone = updateBannerError ? Danger : (updateBannerInfoOnly || applyingUpdate ? Mint : Gold);
            dot.Fill = tone;
            status.Foreground = tone;
            string nextText = updateBannerText ?? "";
            bool textChanged = status.Text != nextText;
            status.Text = nextText;
            status.ToolTip = status.Text.Length > 0 ? status.Text : null;
            if (textChanged) RaiseLiveRegion(status);

            var actionsRow = Find<Grid>("UpdateActionsRow");
            var progressWrap = Find<Border>("UpdateProgressWrap");
            var nowBtn = ButtonOf("UpdateNowBtn");
            var notesBtn = ButtonOf("UpdateNotesBtn");
            var ignoreBtn = ButtonOf("IgnoreUpdateBtn");
            var cancelBtn = ButtonOf("CancelUpdateBtn");
            var closeBtn = ButtonOf("CloseUpdateBtn");

            closeBtn.ToolTip = updateBannerInfoOnly ? "关闭提示" : "收起更新卡片（可从标题栏徽章重新打开）";
            AutomationProperties.SetName(closeBtn, updateBannerInfoOnly ? "关闭更新提示" : "收起更新提示");

            if (updateBannerInfoOnly)
            {
                progressWrap.Visibility = Visibility.Collapsed;
                nowBtn.Visibility = Visibility.Collapsed;
                ignoreBtn.Visibility = Visibility.Collapsed;
                cancelBtn.Visibility = Visibility.Collapsed;
                if (updateBannerError)
                {
                    actionsRow.Visibility = Visibility.Visible;
                    notesBtn.Visibility = Visibility.Visible;
                    notesBtn.Content = "打开发布页";
                    notesBtn.Margin = new Thickness(0);
                }
                else
                {
                    notesBtn.Visibility = Visibility.Collapsed;
                    actionsRow.Visibility = Visibility.Collapsed;
                }
            }
            else if (applyingUpdate)
            {
                actionsRow.Visibility = Visibility.Visible;
                progressWrap.Visibility = showUpdateProgress ? Visibility.Visible : Visibility.Collapsed;
                nowBtn.Visibility = Visibility.Visible;
                nowBtn.IsEnabled = false;
                nowBtn.Content = "更新中…";
                nowBtn.Margin = new Thickness(0, 0, 6, 0);
                notesBtn.Visibility = Visibility.Collapsed;
                ignoreBtn.Visibility = Visibility.Collapsed;
                cancelBtn.Visibility = Visibility.Visible;
                cancelBtn.IsEnabled = true;
            }
            else if (updateBannerError)
            {
                actionsRow.Visibility = Visibility.Visible;
                progressWrap.Visibility = Visibility.Collapsed;
                nowBtn.Visibility = Visibility.Visible;
                nowBtn.IsEnabled = availableUpdate != null;
                nowBtn.Content = "重试";
                nowBtn.Margin = new Thickness(0, 0, 6, 0);
                notesBtn.Visibility = Visibility.Visible;
                notesBtn.Content = "手动下载";
                notesBtn.Margin = new Thickness(0);
                ignoreBtn.Visibility = Visibility.Collapsed;
                cancelBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                actionsRow.Visibility = Visibility.Visible;
                progressWrap.Visibility = Visibility.Collapsed;
                nowBtn.Visibility = Visibility.Visible;
                nowBtn.IsEnabled = availableUpdate != null;
                nowBtn.Content = "一键更新";
                nowBtn.Margin = new Thickness(0, 0, 6, 0);
                notesBtn.Visibility = Visibility.Visible;
                notesBtn.Content = "查看日志";
                notesBtn.Margin = new Thickness(0, 0, 6, 0);
                ignoreBtn.Visibility = Visibility.Visible;
                ignoreBtn.Content = "忽略此版";
                AutomationProperties.SetName(ignoreBtn, "忽略此版本");
                cancelBtn.Visibility = Visibility.Collapsed;
            }

            if (showUpdateProgress && applyingUpdate)
            {
                int pct = Math.Max(0, Math.Min(100, updateProgressPercent));
                Find<ColumnDefinition>("UpdateProgressFillCol").Width = pct == 0
                    ? new GridLength(0)
                    : new GridLength(pct, GridUnitType.Star);
                Find<ColumnDefinition>("UpdateProgressRestCol").Width = pct == 100
                    ? new GridLength(0)
                    : new GridLength(100 - pct, GridUnitType.Star);
            }
        }

        void Empty(string title,string hint)
        {
            Label("Reason").Text=title;
            Label("Hint").Text=hint;
        }

        void UpdateEmptyMark()
        {
            bool hasAction = ButtonOf("Launch").Visibility == Visibility.Visible ||
                ButtonOf("CancelReturn").Visibility == Visibility.Visible;
            double minimum = hasAction ? 510 : 480;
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
            bool canCancel = engine.ReturnState == ReturnStatus.Waiting ||
                engine.ReturnState == ReturnStatus.AwaitingResults;
            ButtonOf("CancelReturn").Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
            UpdateEmptyMark();
            switch (engine.ReturnState)
            {
                case ReturnStatus.Waiting:
                    int seconds = engine.ReturnSeconds;
                    Empty(seconds>0 ? seconds+" 秒后自动返回房间" : "正在确认结算状态…",
                        "点击下方按钮或在设置中关闭「自动返回房间」可取消本次返回");
                    break;
                case ReturnStatus.Sending: Empty("正在请求返回房间…","请稍候"); break;
                case ReturnStatus.AwaitingResults: Empty("等待战绩页重试回房","点击下方按钮或在设置中关闭「自动返回房间」可取消重试"); break;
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
            bool autoExiting = engine.Error != 0 && engine.AutoExitState == AutoExitStatus.CountingDown;
            bool waitingGameExit = engine.Error != 0 && engine.AutoExitState == AutoExitStatus.WaitingForGameExit;
            ButtonOf("Launch").Visibility = engine.Error == -1 && LaunchGame != null && !starting && !autoExiting && !waitingGameExit
                ? Visibility.Visible : Visibility.Collapsed;
            ButtonOf("CancelReturn").Visibility = Visibility.Collapsed;
            var createBtn = ButtonOf("CreateLobby");
            createBtn.IsEnabled = engine.CanCreateLobby;
            createBtn.Content = engine.CreatingLobby ? "创建中…" : "创建海克斯房";
            UpdateEmptyMark();
            var reason = Label("Reason");
            bool hasProblem = launchProblem != null;
            bool returnFailed = engine.Error == 0 &&
                (engine.Phase == "PreEndOfGame" || engine.Phase == "EndOfGame") &&
                engine.ReturnState == ReturnStatus.Failed;
            reason.Foreground = (hasProblem || returnFailed) ? Danger : window.Foreground;
            if (engine.Error != 0)
            {
                if (autoExiting)
                {
                    int secs = engine.AutoExitSeconds;
                    phase = "即将自动退出";
                    Label("Phase").Text = "游戏已退出";
                    string nextReason = secs > 0
                        ? "游戏已退出，将于 " + secs + " 秒后自动退出"
                        : "游戏已退出，正在自动退出…";
                    bool changed = reason.Text != nextReason;
                    Empty(nextReason, "可在右上角设置中关闭「随游戏自动退出」取消");
                    if (changed) RaiseLiveRegion(reason);
                }
                else if (waitingGameExit && (engine.Error == -1 || engine.Error == -6))
                {
                    phase = "等待游戏退出";
                    Label("Phase").Text = "检测到游戏运行中";
                    Empty("英雄联盟仍在运行", "客户端重连或对局全部退出后将自动处理，可在设置中调整");
                }
                else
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
                                if (changed) RaiseLiveRegion(reason);
                            }
                            else Empty("等待英雄联盟启动","通过 WeGame 启动，登录后自动连接");
                            break;
                        case -2: Empty("检测到多个客户端","请只保留一个客户端，工具将自动重连"); break;
                        case -3: Empty("无法读取客户端连接信息","请用相同权限运行游戏和本工具。\n若游戏以管理员身份运行，请同样启动本工具。"); break;
                        case -4: Empty("当前客户端未提供连接信息","请确认已登录游戏，工具将自动重试"); break;
                        default: Empty("暂时无法连接","请确认游戏已启动，工具将自动重试"); break;
                    }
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
                else if (Engine.IsInGamePhase(engine.Phase))
                {
                    string hint = engine.Supported && options.AutoReturn
                        ? "赛后将自动回房，可能跳过点赞" : "下一局选人时会自动显示候补英雄";
                    if (IsTopmostSuppressed)
                        hint += "\n对局中已自动取消置顶，结束后自动恢复";
                    Empty("候补席已关闭", hint);
                }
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
            var resume = ButtonOf("ResumeWishlist");
            bool wishlistPaused = options.AutoWishlist && engine.WishlistPausedForMatch &&
                engine.Phase == "ChampSelect" && engine.Supported;
            resume.Visibility = wishlistPaused ? Visibility.Visible : Visibility.Collapsed;
            string prevText = tip.Text;
            tip.Foreground = Dim;
            if (engine.Bench.Length == 0)
            {
                if (wishlistPaused)
                {
                    tip.Text = "本局心愿自动预约已暂停";
                    tip.Foreground = Gold;
                }
                else tip.Text = "";
            }
            else if (engine.Pending != 0)
            {
                tip.Text = "正在换英雄…";
                tip.Foreground = Mint;
            }
            else if (engine.Reserved != 0)
            {
                if (engine.ReservedByWishlist)
                {
                    string delayPart = engine.ReservedDelayMs.HasValue && engine.ReservedDelayMs.Value > 0
                        ? " · 本次 +" + engine.ReservedDelayMs.Value + "ms" : "";
                    tip.Text = "心愿 #" + engine.ReservedWishlistRank + " 自动预约 " + Name(engine.Reserved) + delayPart +
                        (engine.WaitingForInitialPicks ? " · 等初选结束" : "") + " · 再点取消";
                }
                else
                {
                    tip.Text = "已预约 " + Name(engine.Reserved) + " · 本次 +" + engine.ReservedDelayMs + "ms" +
                        (engine.WaitingForInitialPicks ? " · 等初选结束" : "") +
                        (wishlistPaused ? " · 心愿已暂停" : " · 再点取消");
                }
                tip.Foreground = Mint;
            }
            else if (engine.Current <= 0)
            {
                tip.Text = "请先在游戏中选择初始英雄";
                tip.Foreground = Gold;
            }
            else if (wishlistPaused)
            {
                tip.Text = "本局心愿自动预约已暂停 · 点击右侧恢复";
                tip.Foreground = Gold;
            }
            else if (options.DelaySwap && engine.WaitingForInitialPicks)
                tip.Text = "可点击预约 · 客户端结束初选后，候补英雄统一冷却 3 秒";
            else if (swapWaitTenths > 0)
            {
                tip.Text = (swapWaitTenths / 10.0).ToString("0.0",CultureInfo.InvariantCulture) +
                    " 秒后可再次换人" + (options.DelaySwap && engine.Bench.Any(id => engine.CooldownRemainingMs(id)>0)
                        ? " · 倒计时中的英雄仍可预约" : "");
                tip.Foreground = Gold;
            }
            else tip.Text = options.DelaySwap
                ? "已就绪立即换 · 倒计时中点击预约，冷却后 +" + DelayRangeText()
                : "点击头像立即换英雄（立即模式）";
            tip.ToolTip = tip.Text.Length > 0 ? tip.Text : null;
            if (tip.Text != prevText) RaiseLiveRegion(tip);
        }

        void Render()
        {
            bool pollingFallback = engine.Error == 0 && engine.PollingFallback;
            bool autoExiting = engine.Error != 0 && engine.AutoExitState == AutoExitStatus.CountingDown;
            var color = engine.Error == 0 && !pollingFallback ? Mint : Gold;
            var status = pollingFallback ? "轮询降级中"
                : autoExiting ? "即将退出"
                : demo ? "演示模式"
                : engine.Error == 0 ? "已连接"
                : engine.Error == -5 ? "连接中"
                : "未连接";
            var conn = Label("Connection");
            bool connChanged = conn.Text != status;
            conn.Text = status;
            conn.Foreground = color;
            conn.ToolTip = pollingFallback
                ? "事件推送暂时中断，当前降级为定时轮询（选人阶段每 2 秒自动重连）"
                : autoExiting
                    ? "游戏已退出，将于 " + Math.Max(1, engine.AutoExitSeconds) + " 秒后自动退出（可在设置中关闭取消）"
                    : null;
            if (connChanged) RaiseLiveRegion(conn);
            Find<Ellipse>("Light").Fill = color;
            if (!demo && engine.Error != -5)
            {
                int connState = engine.Error == 0 ? 1 : 0;
                if (connState != lastConnLogState)
                {
                    Log(connState == 1 ? "已连接英雄联盟客户端" : "客户端未连接，正在自动重试", connState != 1);
                    lastConnLogState = connState;
                }
                if (pollingFallback != lastPollingFallback)
                {
                    if (pollingFallback) Log("事件推送已中断，降级为轮询并自动重连", true);
                    else if (connState == 1) Log("已恢复客户端实时事件推送", false);
                    lastPollingFallback = pollingFallback;
                }
            }
            else if (pollingFallback != lastPollingFallback)
            {
                lastPollingFallback = pollingFallback;
            }
            UpdatePin();
            UpdateAutoStatusUi();
            UpdateWishlistUi();
            Describe();
            if (previousHero!=engine.Current)
            {
                previousHero=engine.Current;
                var picture=heroes.ImageOf(engine.Current);
                Find<Ellipse>("Portrait").Fill=picture==null ? null : new ImageBrush(picture);
                Find<Ellipse>("Ring").Stroke=picture==null ? RingIdle : Gold;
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
                var portrait = new Border {Width=64, Height=64, CornerRadius=new CornerRadius(7)};
                var seconds = new TextBlock {FontSize=10.5,FontWeight=FontWeights.Bold,
                    Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center};
                Typography.SetNumeralAlignment(seconds, FontNumeralAlignment.Tabular);
                var badge = new Border {Tag="CooldownBadge",Child=seconds,Background=CooldownBg,
                    CornerRadius=new CornerRadius(4),Padding=new Thickness(3,0,3,1),Margin=new Thickness(0,0,1.5,1.5),
                    HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom,
                    IsHitTestVisible=false};
                var wishRankText = new TextBlock {FontSize=10.5,FontWeight=FontWeights.Bold,
                    Foreground=(Brush)window.Resources["Field"],HorizontalAlignment=HorizontalAlignment.Center};
                Typography.SetNumeralAlignment(wishRankText, FontNumeralAlignment.Tabular);
                var wishBadge = new Border {Tag="WishlistBadge",Child=wishRankText,Background=Gold,
                    CornerRadius=new CornerRadius(4),Padding=new Thickness(4,0,4,1),Margin=new Thickness(2),
                    HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,
                    Visibility=Visibility.Collapsed,IsHitTestVisible=false};
                var reservedText = new TextBlock {Text="已预约",FontSize=9.5,FontWeight=FontWeights.Bold,
                    Foreground=ActionInk,HorizontalAlignment=HorizontalAlignment.Center};
                var reservedBadge = new Border {Tag="ReservedBadge",Child=reservedText,Background=Mint,
                    CornerRadius=new CornerRadius(4),Padding=new Thickness(2.5,0,2.5,1),Margin=new Thickness(1.5,0,0,1.5),
                    HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Bottom,
                    Visibility=Visibility.Collapsed,IsHitTestVisible=false};
                var overlay = new Grid();
                overlay.Children.Add(badge);
                overlay.Children.Add(wishBadge);
                overlay.Children.Add(reservedBadge);
                portrait.Child=overlay;
                var stack=new StackPanel();
                stack.Children.Add(portrait);
                var label = new TextBlock { FontSize=12, HorizontalAlignment=HorizontalAlignment.Center,
                    TextTrimming=TextTrimming.CharacterEllipsis, MaxWidth=78, Margin=new Thickness(0,4,0,0) };
                stack.Children.Add(label);
                var button = new Button {Tag=id, Content=stack, Height=93, Margin=new Thickness(1,0,1,4),
                    Foreground=Brushes.White};
                // Preserve focus and any click in progress while the image loads.
                int lastSeconds = -1;
                int lastWishRank = -1;
                bool wasBlocked = false;
                bool wasReserved = false;
                refreshButtons[id] = timerOnly => {
                    int remaining = options.DelaySwap ? (int)((engine.CooldownRemainingMs(id)+999)/1000) : 0;
                    int wishRank = options.WishlistRank(id);
                    bool reserved = engine.Reserved == id;
                    bool canReserve = options.DelaySwap && (engine.WaitingForInitialPicks || remaining>0);
                    bool blocked = swapWaitTenths>0 && !reserved && !canReserve;
                    if (timerOnly && remaining==lastSeconds && blocked==wasBlocked && wishRank==lastWishRank && reserved==wasReserved)
                        return remaining>0;
                    lastSeconds=remaining;
                    lastWishRank=wishRank;
                    wasBlocked=blocked;
                    wasReserved=reserved;
                    button.IsEnabled=!blocked;
                    portrait.Opacity=blocked ? .55 : 1;
                    badge.Visibility=remaining>0 ? Visibility.Visible : Visibility.Collapsed;
                    seconds.Text=remaining>0 ? remaining+"秒" : "";
                    wishBadge.Visibility=wishRank>0 ? Visibility.Visible : Visibility.Collapsed;
                    wishRankText.Text=wishRank>0 ? "#"+wishRank : "";
                    reservedBadge.Visibility=reserved ? Visibility.Visible : Visibility.Collapsed;
                    var pic=heroes.ImageOf(id);
                    var prior=portrait.Background as ImageBrush;
                    if (pic==null) portrait.Background=FallbackHeroBg;
                    else if (prior==null || prior.ImageSource!=pic) portrait.Background=new ImageBrush(pic);
                    // Dual-dimension encoding: Reserved = Mint 2px + "已预约" pill + Mint name;
                    // Wishlist-only = subtle 1px Gold border + top-right Gold #N badge + White name.
                    if (reserved)
                    {
                        portrait.BorderBrush = Mint;
                        portrait.BorderThickness = new Thickness(2);
                        label.Foreground = Mint;
                    }
                    else if (wishRank > 0)
                    {
                        portrait.BorderBrush = GoldSubtle;
                        portrait.BorderThickness = new Thickness(1);
                        label.Foreground = blocked ? Dim : Brushes.White;
                    }
                    else
                    {
                        portrait.BorderBrush = Brushes.Transparent;
                        portrait.BorderThickness = new Thickness(0);
                        label.Foreground = blocked ? Dim : Brushes.White;
                    }
                    label.Text=Name(id);
                    string action=reserved ? "取消预约" : canReserve ? "预约换为" : blocked ? "暂不能换为" : "立即换为";
                    string timing=remaining>0 ? "，冷却剩余 "+remaining+" 秒" : "";
                    string wishNote=wishRank>0 ? "，心愿 #"+wishRank : "";
                    button.ToolTip=reserved
                        ? (engine.ReservedByWishlist
                            ? "心愿 #"+engine.ReservedWishlistRank+" 自动预约 "+label.Text+timing+"（点击取消并暂停本局）"
                            : "已预约 "+label.Text+timing+"（点击取消预约）")
                        : (wishRank>0 ? "心愿 #"+wishRank+" · " : "")+action+" "+label.Text+"  "+heroes.Title(id)+timing;
                    AutomationProperties.SetName(button,action+label.Text+wishNote+timing);
                    if (Strip != null && Strip.IsVisible)
                        Strip.UpdateHero(id, portrait.Background, button.IsEnabled, remaining, wishRank, reserved, (string)button.ToolTip);
                    return remaining>0;
                };
                button.Click += async delegate { await engine.Swap(id); };
                grid.Children.Insert(slot,button);
            }
            SyncFloating();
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
            bool running=engine.ReturnSeconds>0 || engine.AutoExitSeconds>0 || wait>0;
            if (timerOnly && engine.ReturnState==ReturnStatus.Waiting) DescribeReturn();
            if (timerOnly && engine.AutoExitState==AutoExitStatus.CountingDown) Describe();
            foreach (var update in refreshButtons.Values) running |= update(timerOnly);
            var interval=TimeSpan.FromMilliseconds(wait>0 ? Math.Min(100,wait) : 250);
            if (countdown.Interval!=interval) countdown.Interval=interval;
            countdown.IsEnabled=running;
        }
    }
}
