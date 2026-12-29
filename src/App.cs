using System;
using System.Collections.Generic;
using System.Diagnostics;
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
[assembly: AssemblyVersion("1.7.0.0")]
[assembly: AssemblyFileVersion("1.7.0.0")]

namespace HexSwap
{
    internal sealed class App
    {
        internal readonly HeroCatalog heroes;
        // True while a badge still needs another tick.
        delegate bool RefreshButton(bool timerOnly);
        readonly Dictionary<int,RefreshButton> refreshButtons = new Dictionary<int,RefreshButton>();
        readonly DispatcherTimer countdown = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(100) };
        readonly DispatcherTimer positionSaveTimer = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(250) };
        readonly string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HexSwap", "settings.json");
        internal string SettingsFile { get; set; }
        internal readonly Window window;
        internal readonly Engine engine;
        internal readonly Options options;
        readonly bool demo;
        WishlistWindow wishlistWindow;
        internal WishlistWindow WishlistPanel { get { return wishlistWindow; } }
        internal Func<Task<LaunchResult>> LaunchGame;
        internal Func<MonitorBounds[]> GetMonitors;
        internal Func<PixelRect?> GetWindowPixelRect;
        internal Action<PixelRect> ApplyWindowPixelRect;
        internal Action SendToBottom;
        internal IUpdater UpdaterClient;
        internal Action<string> OpenBrowser;
        internal Func<string> GetCurrentExecutablePath;
        internal Func<int> GetCurrentProcessId;
        internal Action RequestAppExit;
        internal int AutoUpdateDelayMs = 2500;
        internal bool AutoUpdateEnabled;
        bool ownsUpdaterClient;
        bool windowClosed;
        bool checkingUpdate;
        bool applyingUpdate;
        UpdateInfo availableUpdate;
        CancellationTokenSource updateCts;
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
        int lastConnLogState = -1;
        bool lastPollingFallback;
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
                    app.window.Loaded += async delegate {
                        app.StartAutoUpdateCheck();
                        await app.engine.Run();
                    };
                    application.Run(app.window);
                }
            }
            catch (Exception ex)
            {
                ReportUnhandled(ex);
            }
        }

        internal App(bool demo, Demo preview=null, string settingsFile=null)
        {
            this.demo = demo;
            SettingsFile = settingsFile;
            using (var input = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                window = (Window)XamlReader.Load(input);
            options = settingsFile != null ? Options.Read(settingsFile) : demo ? new Options() : Options.Read(file);
            if (options.HasWindowPosition())
                window.WindowStartupLocation = WindowStartupLocation.Manual;
            GetMonitors = () => EnumerateMonitors(window);
            GetWindowPixelRect = ReadWindowPixelRect;
            ApplyWindowPixelRect = WriteWindowPixelRect;
            SendToBottom = DefaultSendToBottom;
            AutoUpdateEnabled = !demo;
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
            heroes.Updated = id => {
                if (id == 0 || id == engine.Current)
                {
                    previousHero = -1;
                    Render();
                }
                if (id != 0 && refreshButtons.ContainsKey(id))
                    refreshButtons[id](false);
                if (wishlistWindow != null)
                    wishlistWindow.Refresh();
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
            positionSaveTimer.Tick += delegate {
                positionSaveTimer.Stop();
                RecordWindowPosition(true);
            };
            EventHandler onDisplayChanged = delegate {
                if (window.IsLoaded && positionManaged)
                    window.Dispatcher.BeginInvoke(new Action(delegate { FitCurrentMonitor(true); }));
            };
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += onDisplayChanged;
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
                Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= onDisplayChanged;
                positionSaveTimer.Stop();
                countdown.Stop();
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
            Find<Grid>("TitleBar").MouseLeftButtonDown += delegate(object s,MouseButtonEventArgs e) {
                if (e.ButtonState == MouseButtonState.Pressed && Mouse.LeftButton == MouseButtonState.Pressed)
                {
                    positionSaveTimer.Stop();
                    try { window.DragMove(); }
                    catch (InvalidOperationException) { }
                    positionManaged = true;
                    FitCurrentMonitor(true);
                    RecordWindowPosition(true);
                }
            };
            ButtonOf("Exit").Click += delegate { window.Close(); };
            if (!demo) LaunchGame = () => Task.Run((Func<LaunchResult>)GameLauncher.Start);
            ButtonOf("Launch").Click += async delegate { await StartLeague(); };
            ButtonOf("Minimize").Click += delegate { window.WindowState=WindowState.Minimized; };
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
            ButtonOf("Help").Click += delegate { Help(); };
            var checkUpdates = Find<CheckBox>("CheckUpdates");
            checkUpdates.IsChecked = options.CheckUpdates;
            RoutedEventHandler onCheckUpdatesToggle = delegate {
                options.CheckUpdates = checkUpdates.IsChecked == true;
                Log(options.CheckUpdates ? "已开启启动时检查更新" : "已关闭启动时检查更新", false);
                Save();
            };
            checkUpdates.Checked += onCheckUpdatesToggle;
            checkUpdates.Unchecked += onCheckUpdatesToggle;
            ButtonOf("CheckUpdateBtn").Click += async delegate { await CheckForUpdatesAsync(true); };
            ButtonOf("UpdateNowBtn").Click += async delegate { await ApplyUpdateAsync(); };
            ButtonOf("UpdateNotesBtn").Click += delegate { OpenReleasePage(updateFallbackUrl); };
            ButtonOf("IgnoreUpdateBtn").Click += delegate { DismissOrIgnoreUpdate(); };
            ButtonOf("WishlistBtn").Click += delegate { OpenWishlistWindow(); };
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

        static MonitorBounds[] EnumerateMonitors(Window window)
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens == null || screens.Length == 0) return new MonitorBounds[0];
            uint fallbackX = 96, fallbackY = 96;
            var source = PresentationSource.FromVisual(window);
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
            var hwnd = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return null;
            RECT rect;
            if (!GetWindowRect(hwnd, out rect)) return null;
            return new PixelRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
        }

        void WriteWindowPixelRect(PixelRect rect)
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
            Find<RowDefinition>("TitleRow").Height = new GridLength(compact ? 40 : 46);
            Find<RowDefinition>("SummaryRow").Height = new GridLength(compact ? 90 : 118);
            Find<RowDefinition>("HistoryRow").Height = new GridLength(compact ? 93 : 103);
            Find<Grid>("HistoryArea").RowDefinitions[0].Height = new GridLength(compact ? 32 : 38);
            layoutHeight = height;
            UpdateEmptyMark();
            Find<StackPanel>("Empty").Margin = new Thickness(0,0,0,compact ? 0 : 22);
            var summary = Find<Grid>("Summary");
            double summaryInset = width < 430 ? 12 : 21;
            summary.Margin = new Thickness(summaryInset,0,summaryInset,0);
            Find<Border>("HistoryFrame").Padding = new Thickness(summaryInset,0,summaryInset-6,8);
            Find<Grid>("UpdateBannerContent").Margin = width < 430 ? new Thickness(10,5,8,5) : new Thickness(18,5,14,5);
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

        internal WishlistWindow OpenWishlistWindow()
        {
            if (wishlistWindow != null)
            {
                if (wishlistWindow.WindowState == WindowState.Minimized)
                    wishlistWindow.WindowState = WindowState.Normal;
                wishlistWindow.Refresh();
                if (window.ShowActivated) wishlistWindow.Activate();
                return wishlistWindow;
            }
            var panel = new WishlistWindow(window, options, heroes, engine, delegate {
                Save();
                engine.UpdateWishlist();
            });
            panel.ShowActivated = window.ShowActivated;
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

        void UpdateWishlistUi()
        {
            var btn = ButtonOf("WishlistBtn");
            int count = options.Wishlist == null ? 0 : options.Wishlist.Length;
            btn.Content = count > 0 ? "心愿 " + count : "心愿单";
            btn.Foreground = count > 0 ? (options.AutoWishlist ? Mint : Gold) : Dim;
            btn.ToolTip = count > 0
                ? "管理英雄心愿单（已添加 " + count + " 个 · " + (options.AutoWishlist ? "自动预约已开启" : "仅高亮显示") + "）"
                : "管理有序英雄心愿单与自动预约开关";
            if (wishlistWindow != null) wishlistWindow.Refresh();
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
            System.Windows.Automation.AutomationProperties.SetHelpText(pin, tip);
            Find<RotateTransform>("PinAngle").Angle = effectiveTopmost ? 0 : 35;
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

        internal async Task CheckForUpdatesAsync(bool manual)
        {
            if (windowClosed || checkingUpdate || applyingUpdate) return;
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
                updateBannerVisible = true;
                updateBannerInfoOnly = false;
                updateBannerError = false;
                showUpdateProgress = false;
                updateProgressPercent = 0;
                updateBannerText = "发现新版 " + result.Latest.TagName;
                RenderUpdateBanner();
                Log(manual
                    ? "发现新版本 " + result.Latest.TagName
                    : "发现新版本 " + result.Latest.TagName + "，可在上方一键更新", false);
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
            var cts = updateCts;
            if (cts == null || cts.IsCancellationRequested) return;

            var targetRelease = availableUpdate;
            var updater = UpdaterClient;
            applyingUpdate = true;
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
                applyResult = await updater.DownloadAndPrepareAsync(targetRelease, exePath, reportProgress, cts.Token);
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
                updateBannerText = "发现新版 " + targetRelease.TagName;
                RenderUpdateBanner();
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
            checkBtn.Content = checkingUpdate ? "检查中…" : "检查更新";

            var banner = Find<Border>("UpdateBanner");
            banner.Visibility = updateBannerVisible ? Visibility.Visible : Visibility.Collapsed;
            if (!updateBannerVisible) return;

            var dot = Find<Ellipse>("UpdateDot");
            var status = Label("UpdateStatus");
            Brush tone = updateBannerError ? Gold : (updateBannerInfoOnly || applyingUpdate ? Mint : Gold);
            dot.Fill = tone;
            status.Foreground = tone;
            status.Text = updateBannerText ?? "";
            status.ToolTip = status.Text.Length > 0 ? status.Text : null;

            var nowBtn = ButtonOf("UpdateNowBtn");
            var notesBtn = ButtonOf("UpdateNotesBtn");
            var ignoreBtn = ButtonOf("IgnoreUpdateBtn");

            if (updateBannerInfoOnly)
            {
                nowBtn.Visibility = Visibility.Collapsed;
                notesBtn.Visibility = updateBannerError ? Visibility.Visible : Visibility.Collapsed;
                notesBtn.Content = "打开发布页";
                ignoreBtn.Visibility = Visibility.Visible;
                ignoreBtn.Content = "关闭";
                System.Windows.Automation.AutomationProperties.SetName(ignoreBtn, "关闭更新提示");
            }
            else if (applyingUpdate)
            {
                nowBtn.Visibility = Visibility.Visible;
                nowBtn.IsEnabled = false;
                nowBtn.Content = "更新中…";
                notesBtn.Visibility = Visibility.Collapsed;
                ignoreBtn.Visibility = Visibility.Collapsed;
            }
            else
            {
                nowBtn.Visibility = Visibility.Visible;
                nowBtn.IsEnabled = availableUpdate != null;
                nowBtn.Content = updateBannerError ? "重试更新" : "一键更新";
                notesBtn.Visibility = Visibility.Visible;
                notesBtn.Content = updateBannerError ? "打开下载页" : "查看日志";
                ignoreBtn.Visibility = Visibility.Visible;
                ignoreBtn.Content = "忽略此版";
                System.Windows.Automation.AutomationProperties.SetName(ignoreBtn, "忽略此版本");
            }

            var track = Find<Grid>("UpdateProgressTrack");
            track.Visibility = showUpdateProgress ? Visibility.Visible : Visibility.Collapsed;
            if (showUpdateProgress)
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

        void Help()
        {
            MessageBox.Show(window,
                "游戏未运行时，点击「启动英雄联盟」可通过 WeGame 启动国服客户端。如需登录、验证、选区或更新，请在 WeGame 中完成。\n\n" +
                "仅支持海克斯大乱斗与普通大乱斗。两种模式共用「自动接受对局」开关。最小化仍有效，关闭窗口即可停止。\n\n" +
                "工具会自动记住上次拖拽后的窗口位置，并在多屏与不同缩放比例下防越界还原。标题栏图钉可切换窗口置顶（默认开启），进入对局后会自动取消置顶并沉底，对局结束后自动恢复。\n\n" +
                "客户端已连接且空闲时，点击「创建海克斯房」可创建并进入海克斯大乱斗房间。已有队伍会保留，进房后请在客户端手动开始匹配。\n\n" +
                "「自动返回房间」默认关闭。开启后，两种大乱斗从点赞页开始倒计时，3 秒后尝试回房，可能跳过点赞。没有点赞页时从战绩页开始。等待期间可关闭开关取消，不会自动开始匹配。\n\n" +
                "开启「延迟换人」后，自己选完就能预约。即使我方 5 人已选完，也要等客户端确认初选阶段结束，首批候补英雄才统一开始 3 秒冷却。之后新上架的英雄单独计时。\n\n" +
                "头像右下角显示剩余冷却秒数。冷却结束后点击立即换人。提前预约会在冷却后增加附加延迟（默认 120~200 毫秒，范围 0~1000 毫秒）。按回车或离开两个输入框保存。上下限相等时使用固定延迟。再次点击同一英雄可取消预约。关闭「延迟换人」后点击立即换人。两次请求至少间隔 1 秒。\n\n" +
                "「计划延迟」在点击预约时确定。预约期间修改延迟，下次预约生效。「实际延迟」从冷却结束算到发出请求，不含初选和冷却时间。立即换人只显示结果。悬停或按 Tab 进入记录后用上下键查看全文。\n\n" +
                "点击「心愿单」可按优先级顺序管理心愿英雄（#1 最高）。候补席中的心愿英雄始终显示金色边框与 #1/#2 顺位角标。开启「心愿单自动预约」（默认关闭）后，候补席出现更高顺位心愿英雄时会自动预约/换人，支持向上升级（如 #2 升至 #1，绝不反向降级），并始终严格优先顺位最靠前的目标；手动预约不会被覆盖，手动换人或取消自动预约后本局自动暂停，可点击「恢复本局」或待下一局自动恢复。\n\n" +
                "软件更新：底部可开关「启动检查更新」（默认开启）或随时点击「检查更新」。检测到 GitHub Releases 新版本后，顶部提示条提供「一键更新」「查看日志」与「忽略此版」；一键更新通过标准 HTTPS 从 GitHub 官方域名下载安装包，并严格核验 PE 文件头与 SHA256SUMS.txt 校验值后安全替换重启，若目录只读或校验失败则拒绝执行并可一键打开发布页手动下载。\n\n" +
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
                tip.Foreground = Gold;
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
            bool pollingFallback = engine.Error == 0 && engine.PollingFallback;
            var color = engine.Error == 0 && !pollingFallback ? Mint : Gold;
            var status = pollingFallback ? "轮询降级中"
                : demo ? "演示模式"
                : engine.Error == 0 ? "已连接"
                : engine.Error == -5 ? "连接中"
                : "未连接";
            var conn = Label("Connection");
            conn.Text = status;
            conn.Foreground = color;
            conn.ToolTip = pollingFallback
                ? "事件推送暂时中断，当前降级为定时轮询（选人阶段每 2 秒自动重连）"
                : null;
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
            UpdateWishlistUi();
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
                var wishRankText = new TextBlock {FontSize=10,FontWeight=FontWeights.Bold,
                    Foreground=(Brush)window.Resources["Field"],HorizontalAlignment=HorizontalAlignment.Center};
                var wishBadge = new Border {Tag="WishlistBadge",Child=wishRankText,Background=Gold,
                    CornerRadius=new CornerRadius(4),Padding=new Thickness(4,0,4,1),Margin=new Thickness(2),
                    HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top,
                    Visibility=Visibility.Collapsed,IsHitTestVisible=false};
                var overlay = new Grid();
                overlay.Children.Add(badge);
                overlay.Children.Add(wishBadge);
                portrait.Child=overlay;
                var stack=new StackPanel();
                stack.Children.Add(portrait);
                var label = new TextBlock { FontSize=12, HorizontalAlignment=HorizontalAlignment.Center,
                    TextTrimming=TextTrimming.CharacterEllipsis, MaxWidth=80, Margin=new Thickness(0,4,0,0) };
                stack.Children.Add(label);
                var button = new Button {Tag=id, Content=stack, Height=93, Margin=new Thickness(1,0,1,4),
                    Foreground=Brushes.White};
                // Preserve focus and any click in progress while the image loads.
                int lastSeconds = -1;
                int lastWishRank = -1;
                bool wasBlocked = false;
                refreshButtons[id] = timerOnly => {
                    int remaining = options.DelaySwap ? (int)((engine.CooldownRemainingMs(id)+999)/1000) : 0;
                    int wishRank = options.WishlistRank(id);
                    bool reserved = engine.Reserved == id;
                    bool canReserve = options.DelaySwap && (engine.WaitingForInitialPicks || remaining>0);
                    bool blocked = swapWaitTenths>0 && !reserved && !canReserve;
                    if (timerOnly && remaining==lastSeconds && blocked==wasBlocked && wishRank==lastWishRank) return remaining>0;
                    lastSeconds=remaining;
                    lastWishRank=wishRank;
                    wasBlocked=blocked;
                    button.IsEnabled=!blocked;
                    portrait.Opacity=blocked ? .55 : 1;
                    badge.Visibility=remaining>0 ? Visibility.Visible : Visibility.Collapsed;
                    seconds.Text=remaining>0 ? remaining+"秒" : "";
                    wishBadge.Visibility=wishRank>0 ? Visibility.Visible : Visibility.Collapsed;
                    wishRankText.Text=wishRank>0 ? "#"+wishRank : "";
                    var pic=heroes.ImageOf(id);
                    var prior=portrait.Background as ImageBrush;
                    if (pic==null) portrait.Background=Brushes.DarkSlateGray;
                    else if (prior==null || prior.ImageSource!=pic) portrait.Background=new ImageBrush(pic);
                    bool highlighted = reserved || wishRank>0;
                    portrait.BorderBrush=highlighted ? Gold : Brushes.Transparent;
                    portrait.BorderThickness=highlighted ? new Thickness(2) : new Thickness(0);
                    label.Text=Name(id);
                    label.Foreground=reserved ? Gold : blocked ? Dim : wishRank>0 ? Gold : Brushes.White;
                    string action=reserved ? "取消预约" : canReserve ? "预约换为" : blocked ? "暂不能换为" : "立即换为";
                    string timing=remaining>0 ? "，冷却剩余 "+remaining+" 秒" : "";
                    string wishNote=wishRank>0 ? "，心愿 #"+wishRank : "";
                    button.ToolTip=reserved
                        ? (engine.ReservedByWishlist
                            ? "心愿 #"+engine.ReservedWishlistRank+" 自动预约 "+label.Text+timing+"（点击取消并暂停本局）"
                            : "已预约 "+label.Text+timing+"（点击取消预约）")
                        : (wishRank>0 ? "心愿 #"+wishRank+" · " : "")+action+" "+label.Text+"  "+heroes.Title(id)+timing;
                    System.Windows.Automation.AutomationProperties.SetName(button,action+label.Text+wishNote+timing);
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
