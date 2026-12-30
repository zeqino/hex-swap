using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace HexSwap
{
    public sealed class Options
    {
        public const int DefaultDelayMinMs = 120;
        public const int DefaultDelayMaxMs = 200;
        public const int DelayLimitMinMs = 0;
        public const int DelayLimitMaxMs = 1000;

        public bool AutoAccept { get; set; }
        public bool AutoReturn { get; set; }
        public bool AutoExit { get; set; }
        public bool CopyChampionName { get; set; }
        public bool Pinned { get; set; }
        public bool DelaySwap { get; set; }
        public int DelayMinMs { get; set; }
        public int DelayMaxMs { get; set; }
        public double? WindowX { get; set; }
        public double? WindowY { get; set; }
        public int[] Wishlist { get; set; }
        public bool AutoWishlist { get; set; }
        public bool CheckUpdates { get; set; }
        public string IgnoredUpdateVersion { get; set; }
        public FloatingOptions Floating { get; set; }
        public Options()
        {
            Floating = new FloatingOptions();
            AutoAccept = true;
            AutoExit = false;
            Pinned = true;
            DelaySwap = true;
            DelayMinMs = DefaultDelayMinMs;
            DelayMaxMs = DefaultDelayMaxMs;
            Wishlist = new int[0];
            AutoWishlist = false;
            CheckUpdates = true;
            IgnoredUpdateVersion = "";
        }
        public bool CanAutoAccept(int queue) { return AutoAccept && Flow.IsSupportedQueue(queue); }

        public int WishlistRank(int championId)
        {
            if (championId <= 0 || Wishlist == null || Wishlist.Length == 0) return 0;
            for (int i = 0; i < Wishlist.Length; i++)
                if (Wishlist[i] == championId) return i + 1;
            return 0;
        }

        public bool IsHigherWishlistPriority(int candidateId, int currentId)
        {
            int candidateRank = WishlistRank(candidateId);
            if (candidateRank <= 0) return false;
            int currentRank = WishlistRank(currentId);
            return currentRank <= 0 || candidateRank < currentRank;
        }

        static bool IsValidCoordinate(double? value)
        {
            return value.HasValue && !double.IsNaN(value.Value) && !double.IsInfinity(value.Value);
        }

        public bool HasWindowPosition()
        {
            return IsValidCoordinate(WindowX) && IsValidCoordinate(WindowY);
        }

        public void Normalize()
        {
            if (Floating == null) Floating = new FloatingOptions();
            Floating.Normalize();
            if (DelayMinMs < DelayLimitMinMs) DelayMinMs = DelayLimitMinMs;
            else if (DelayMinMs > DelayLimitMaxMs) DelayMinMs = DelayLimitMaxMs;
            if (DelayMaxMs < DelayLimitMinMs) DelayMaxMs = DelayLimitMinMs;
            else if (DelayMaxMs > DelayLimitMaxMs) DelayMaxMs = DelayLimitMaxMs;
            if (DelayMinMs > DelayMaxMs)
            {
                int swap = DelayMinMs;
                DelayMinMs = DelayMaxMs;
                DelayMaxMs = swap;
            }
            if (!HasWindowPosition())
            {
                WindowX = null;
                WindowY = null;
            }
            else
            {
                WindowX = Math.Round(WindowX.Value);
                WindowY = Math.Round(WindowY.Value);
            }
            if (Wishlist == null || Wishlist.Length == 0)
            {
                Wishlist = new int[0];
            }
            else
            {
                var seen = new HashSet<int>();
                var cleaned = new List<int>(Wishlist.Length);
                for (int i = 0; i < Wishlist.Length; i++)
                {
                    int id = Wishlist[i];
                    if (id > 0 && seen.Add(id)) cleaned.Add(id);
                }
                Wishlist = cleaned.ToArray();
            }
            if (String.IsNullOrWhiteSpace(IgnoredUpdateVersion))
            {
                IgnoredUpdateVersion = "";
            }
            else
            {
                string normalizedTag;
                IgnoredUpdateVersion = Updater.TryNormalizeVersionTag(IgnoredUpdateVersion, out normalizedTag)
                    ? normalizedTag
                    : IgnoredUpdateVersion.Trim();
            }
        }

        public static Options Read(string file)
        {
            if (!File.Exists(file)) return new Options();
            try
            {
                var serializer = new JavaScriptSerializer();
                var values = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(file));
                if (values != null)
                {
                    // Keep any previously disabled queue opted out on upgrade.
                    if (!values.ContainsKey("AutoAccept"))
                    {
                        object mayhem, aram;
                        values["AutoAccept"] = values.TryGetValue("Mayhem", out mayhem) && Equals(mayhem, true) &&
                            values.TryGetValue("Aram", out aram) && Equals(aram, true);
                    }
                    object floating;
                    values.TryGetValue("Floating", out floating);
                    values.Remove("Floating");
                    var options = serializer.ConvertToType<Options>(values);
                    options.Floating = FloatingOptions.Read(floating);
                    options.Normalize();
                    return options;
                }
            }
            catch (Exception) { }
            // Avoid accidentally enabling automation or immediate swap after a corrupt settings file.
            return new Options { AutoAccept = false, DelaySwap = true };
        }

        public void Save(string file)
        {
            Normalize();
            string dir = Path.GetDirectoryName(file);
            if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, new JavaScriptSerializer().Serialize(this));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
                temp = null;
            }
            finally
            {
                if (temp != null)
                {
                    try { File.Delete(temp); }
                    catch (Exception) { }
                }
            }
        }
    }

    internal struct PixelRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width { get { return Right - Left; } }
        public int Height { get { return Bottom - Top; } }
        public PixelRect(int left, int top, int right, int bottom)
        {
            Left = left;
            Top = top;
            Right = right;
            Bottom = bottom;
        }
    }

    internal struct MonitorBounds
    {
        public PixelRect WorkArea;
        public uint DpiX;
        public uint DpiY;
        public MonitorBounds(PixelRect workArea, uint dpiX, uint dpiY)
        {
            WorkArea = workArea;
            DpiX = dpiX > 0 ? dpiX : 96;
            DpiY = dpiY > 0 ? dpiY : 96;
        }
    }

    internal static class WindowPlacement
    {
        public const double BaseWidthDip = 466.0;
        public const double BaseHeightDip = 528.0;
        public const double MinUnscaledWidthDip = 390.0;
        public const double MinUnscaledHeightDip = 378.0;
        public const double ChildOwnerInsetDip = 16.0;
        public const int MinimizedCoordinateThreshold = -30000;

        internal static int FindNearestMonitorIndex(double x, double y, MonitorBounds[] monitors)
        {
            int bestIndex = -1;
            double bestDistSq = double.PositiveInfinity;
            for (int i = 0; i < monitors.Length; i++)
            {
                var work = monitors[i].WorkArea;
                if (work.Width <= 0 || work.Height <= 0) continue;
                double nx = Math.Max(work.Left, Math.Min(x, work.Right - 1));
                double ny = Math.Max(work.Top, Math.Min(y, work.Bottom - 1));
                double dx = x - nx;
                double dy = y - ny;
                double distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIndex = i;
                }
            }
            return bestIndex;
        }

        public static bool IsMinimizedCoordinate(int x, int y)
        {
            return x <= MinimizedCoordinateThreshold && y <= MinimizedCoordinateThreshold;
        }

        public static void ComputeLogicalSize(double workWidthDip, double workHeightDip,
            out double unscaledWidth, out double unscaledHeight, out double scale)
        {
            scale = Math.Min(1.0, Math.Min(workWidthDip / MinUnscaledWidthDip, workHeightDip / MinUnscaledHeightDip));
            if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale)) scale = 1.0;
            unscaledWidth = Math.Min(BaseWidthDip, workWidthDip / scale);
            unscaledHeight = Math.Min(BaseHeightDip, workHeightDip / scale);
        }

        public static void ComputePhysicalSize(MonitorBounds monitor, out int widthPx, out int heightPx)
        {
            double workW = monitor.WorkArea.Width * 96.0 / monitor.DpiX;
            double workH = monitor.WorkArea.Height * 96.0 / monitor.DpiY;
            double unscaledW, unscaledH, scale;
            ComputeLogicalSize(workW, workH, out unscaledW, out unscaledH, out scale);
            widthPx = Math.Max(1, (int)Math.Round(unscaledW * scale * monitor.DpiX / 96.0));
            heightPx = Math.Max(1, (int)Math.Round(unscaledH * scale * monitor.DpiY / 96.0));
        }

        public static bool Resolve(double savedX, double savedY, MonitorBounds[] monitors,
            out MonitorBounds target, out PixelRect placed)
        {
            target = default(MonitorBounds);
            placed = default(PixelRect);
            if (monitors == null || monitors.Length == 0 ||
                double.IsNaN(savedX) || double.IsInfinity(savedX) ||
                double.IsNaN(savedY) || double.IsInfinity(savedY))
                return false;

            int bestIndex = -1;
            double bestDistSq = double.PositiveInfinity;
            for (int i = 0; i < monitors.Length; i++)
            {
                var work = monitors[i].WorkArea;
                if (work.Width <= 0 || work.Height <= 0) continue;
                double nx = Math.Max(work.Left, Math.Min(savedX, work.Right - 1));
                double ny = Math.Max(work.Top, Math.Min(savedY, work.Bottom - 1));
                double dx = savedX - nx;
                double dy = savedY - ny;
                double distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    bestIndex = i;
                }
            }
            if (bestIndex < 0) return false;

            target = monitors[bestIndex];
            int physW, physH;
            ComputePhysicalSize(target, out physW, out physH);
            double maxLeft = Math.Max(target.WorkArea.Left, target.WorkArea.Right - physW);
            double maxTop = Math.Max(target.WorkArea.Top, target.WorkArea.Bottom - physH);
            int clampedX = (int)Math.Round(Math.Max(target.WorkArea.Left, Math.Min(savedX, maxLeft)));
            int clampedY = (int)Math.Round(Math.Max(target.WorkArea.Top, Math.Min(savedY, maxTop)));
            placed = new PixelRect(clampedX, clampedY, clampedX + physW, clampedY + physH);
            return true;
        }

        public static bool ResolveChild(double preferredWidthDip, double preferredHeightDip,
            double minWidthDip, double minHeightDip, PixelRect ownerRect, MonitorBounds[] monitors,
            out MonitorBounds target, out double unscaledWidth, out double unscaledHeight,
            out double scale, out PixelRect placed)
        {
            return ResolveChild(preferredWidthDip, preferredHeightDip, minWidthDip, minHeightDip,
                ownerRect, ownerRect, monitors, out target, out unscaledWidth, out unscaledHeight,
                out scale, out placed);
        }

        public static bool ResolveChild(double preferredWidthDip, double preferredHeightDip,
            double minWidthDip, double minHeightDip, PixelRect anchorRect, PixelRect? ownerBounds,
            MonitorBounds[] monitors, out MonitorBounds target, out double unscaledWidth,
            out double unscaledHeight, out double scale, out PixelRect placed)
        {
            target = default(MonitorBounds);
            unscaledWidth = preferredWidthDip;
            unscaledHeight = preferredHeightDip;
            scale = 1.0;
            placed = default(PixelRect);
            if (monitors == null || monitors.Length == 0) return false;

            double centerX = (anchorRect.Left + anchorRect.Right) / 2.0;
            double centerY = (anchorRect.Top + anchorRect.Bottom) / 2.0;
            int bestIndex = FindNearestMonitorIndex(centerX, centerY, monitors);
            if (bestIndex < 0) return false;

            target = monitors[bestIndex];
            double workW = target.WorkArea.Width * 96.0 / target.DpiX;
            double workH = target.WorkArea.Height * 96.0 / target.DpiY;
            double availW = Math.Max(1.0, workW - ChildOwnerInsetDip);
            double availH = Math.Max(1.0, workH - ChildOwnerInsetDip);

            if (ownerBounds.HasValue && ownerBounds.Value.Width > 0 && ownerBounds.Value.Height > 0)
            {
                double ownerCx = (ownerBounds.Value.Left + ownerBounds.Value.Right) / 2.0;
                double ownerCy = (ownerBounds.Value.Top + ownerBounds.Value.Bottom) / 2.0;
                int ownerMonitorIndex = FindNearestMonitorIndex(ownerCx, ownerCy, monitors);
                var ownerMonitor = ownerMonitorIndex >= 0 ? monitors[ownerMonitorIndex] : target;
                double ownerW = ownerBounds.Value.Width * 96.0 / ownerMonitor.DpiX;
                double ownerH = ownerBounds.Value.Height * 96.0 / ownerMonitor.DpiY;
                availW = Math.Min(availW, Math.Max(1.0, ownerW - ChildOwnerInsetDip));
                availH = Math.Min(availH, Math.Max(1.0, ownerH - ChildOwnerInsetDip));
            }

            scale = Math.Min(1.0, Math.Min(availW / minWidthDip, availH / minHeightDip));
            if (scale <= 0 || double.IsNaN(scale) || double.IsInfinity(scale)) scale = 1.0;
            unscaledWidth = Math.Min(preferredWidthDip, availW / scale);
            unscaledHeight = Math.Min(preferredHeightDip, availH / scale);

            int physW = Math.Max(1, (int)Math.Round(unscaledWidth * scale * target.DpiX / 96.0));
            int physH = Math.Max(1, (int)Math.Round(unscaledHeight * scale * target.DpiY / 96.0));
            double desiredLeft = centerX - physW / 2.0;
            double desiredTop = centerY - physH / 2.0;
            double maxLeft = Math.Max(target.WorkArea.Left, target.WorkArea.Right - physW);
            double maxTop = Math.Max(target.WorkArea.Top, target.WorkArea.Bottom - physH);
            int clampedX = (int)Math.Round(Math.Max(target.WorkArea.Left, Math.Min(desiredLeft, maxLeft)));
            int clampedY = (int)Math.Round(Math.Max(target.WorkArea.Top, Math.Min(desiredTop, maxTop)));
            placed = new PixelRect(clampedX, clampedY, clampedX + physW, clampedY + physH);
            return true;
        }
    }

    internal enum ReturnStatus { Idle, Waiting, Sending, AwaitingResults, Requested, Failed }
    internal enum AutoExitStatus { Idle, WaitingForGameExit, CountingDown, Triggered }

    // Reference-counted 1ms Windows multimedia timer resolution scope for reservation waits.
    // On Windows 10 2004+ / Windows 11, timeBeginPeriod(1) is process-local, so Task.Delay
    // otherwise falls back to the ~15.6ms system clock tick.
    internal sealed class HighResolutionTimerScope : IDisposable
    {
        const uint PeriodMs = 1;
        static readonly object gate = new object();
        static int activeCount;
        static bool periodAcquired;

        internal static Func<uint, uint> BeginPeriod = DefaultBeginPeriod;
        internal static Func<uint, uint> EndPeriod = DefaultEndPeriod;
        internal static int ActiveCount { get { lock (gate) return activeCount; } }

        [DllImport("winmm.dll", ExactSpelling = true)]
        static extern uint timeBeginPeriod(uint uPeriod);

        [DllImport("winmm.dll", ExactSpelling = true)]
        static extern uint timeEndPeriod(uint uPeriod);

        static uint DefaultBeginPeriod(uint period)
        {
            try { return timeBeginPeriod(period); }
            catch (DllNotFoundException) { return 1; }
            catch (EntryPointNotFoundException) { return 1; }
        }

        static uint DefaultEndPeriod(uint period)
        {
            try { return timeEndPeriod(period); }
            catch (DllNotFoundException) { return 1; }
            catch (EntryPointNotFoundException) { return 1; }
        }

        bool disposed;

        HighResolutionTimerScope() { }

        public static IDisposable Acquire()
        {
            lock (gate)
            {
                if (activeCount == 0)
                {
                    uint result;
                    try { result = BeginPeriod(PeriodMs); }
                    catch (Exception) { result = 1; }
                    periodAcquired = (result == 0);
                }
                activeCount++;
            }
            return new HighResolutionTimerScope();
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                if (activeCount > 0) activeCount--;
                if (activeCount == 0 && periodAcquired)
                {
                    periodAcquired = false;
                    try { EndPeriod(PeriodMs); }
                    catch (Exception) { }
                }
            }
        }
    }

    // UI operations and continuations run on the dispatcher. Only discovery and I/O leave it.
    internal sealed class Engine : IDisposable
    {
        const int BenchCooldownMs = 3000;
        const int AramTeamSize = 5;
        const int SwapThrottleMs = 1000;
        const int AcceptDelayMinMs = 1200;
        const int AcceptDelayMaxMs = 2800;
        const int AcceptRetryBackoffMs = 1200;
        const int ReturnDelayMs = 3000;
        const int WishlistFailureCooldownMs = 5000;
        const int WishlistMaxEntryFailures = 2;
        const int WishlistMaxHeroMatchFailures = 3;

        readonly Func<IClient> discover;
        readonly Options settings;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Random random = new Random();
        readonly CancellationTokenSource stopCts = new CancellationTokenSource();
        readonly CancellationToken stopToken;
        readonly object stopGate = new object();
        readonly Dictionary<int, long> benchReadyAt = new Dictionary<int, long>();
        readonly Dictionary<int, int> benchEntryId = new Dictionary<int, int>();
        readonly HashSet<int> blockedBenchEntries = new HashSet<int>();
        readonly Dictionary<int, int> benchEntryFailures = new Dictionary<int, int>();
        readonly Dictionary<int, long> benchEntryRetryAfterMs = new Dictionary<int, long>();
        readonly Dictionary<int, int> heroMatchFailures = new Dictionary<int, int>();

        readonly Func<long> defaultNowMs;
        readonly Func<int, CancellationToken, Task> defaultDelayAsync;
        readonly Func<bool> defaultIsGameRunning;

        internal Func<long> NowMs;
        internal Func<int, CancellationToken, Task> DelayAsync;
        internal Func<int, int, int> NextRandom;
        internal Func<IDisposable> AcquireReservationTimer = HighResolutionTimerScope.Acquire;
        internal Func<bool> IsGameRunning;
        internal Func<bool> CanAutoExit = () => true;
        internal int AutoExitGraceMs = 6000;
        internal int AutoExitPollMs = 1000;
        internal int WsRetryMs = 15000;
        internal int ChampSelectWsRetryMs = 2000;

        IClient client;
        int lobbyCheck;
        public bool CreatingLobby { get; private set; }
        public bool CanCreateLobby
        {
            get { return !stopped && client != null && Error == 0 && Phase == "None" && !CreatingLobby; }
        }
        public IHeroAssets Assets { get { return client as IHeroAssets; } }
        bool stopped, runActive, stopCtsDisposed, accepted, sendingAccept, initialPicksComplete, hasSwapped;
        bool wishlistPausedForMatch, evaluatingWishlist, wishlistEvalQueued;
        bool hasConnectedClient, wasConnected;
        int revision, selectRevision, swapSelectSeq, attempts, reservationSeq, nextBenchEntryId, changedCount;
        long retryAfterMs, lastSwapAtMs, lastWsFailureMs = long.MinValue;
        CancellationTokenSource reservationCts, acceptCts, returnCts, autoExitCts;
        long gameId;
        long? lastReturnGameId;
        long returnAtMs;
        long autoExitAtMs;
        public ReturnStatus ReturnState { get; private set; }
        public int ReturnSeconds
        {
            get { return ReturnState == ReturnStatus.Waiting ? (int)Math.Max(0, (returnAtMs - NowMs() + 999) / 1000) : 0; }
        }
        public AutoExitStatus AutoExitState { get; private set; }
        public int AutoExitSeconds
        {
            get { return AutoExitState == AutoExitStatus.CountingDown ? (int)Math.Max(0, (autoExitAtMs - NowMs() + 999) / 1000) : 0; }
        }
        public Action AutoExitRequested = delegate {};
        public Action<int> CopyLiveChampionName = delegate {};
        public bool Accepted { get { return accepted; } }
        public bool Accepting { get { return acceptCts != null; } }
        public string PlayerResponse { get; private set; }
        public Action StatusChanged = delegate {};
        TaskCompletionSource<bool> waitingReservation;
        int matchChampion;
        bool matchChampionCopyHandled;
        Selection pendingSelect;
        bool swapSelectReceived;
        Selection swapSelectSnapshot;

        public int Error = -5;
        public int Current, Pending, Queue, Reserved;
        public int? ReservedDelayMs { get; private set; }
        public bool ReservedByWishlist { get; private set; }
        public int ReservedWishlistRank { get; private set; }
        public bool WishlistPausedForMatch { get { return wishlistPausedForMatch; } }
        public long SwapWaitMs
        {
            get { return hasSwapped ? Math.Max(0, lastSwapAtMs + SwapThrottleMs - NowMs()) : 0; }
        }
        public int[] Bench = new int[0];
        public string Phase = "";
        volatile bool usingEvents;
        public bool UsingEvents { get { return usingEvents; } }
        public bool PollingFallback { get; private set; }
        public Action Changed = delegate {};
        public Action<string, bool> Log = delegate {};
        public Func<int, string> Name = id => "#" + id;
        public bool Supported { get { return Flow.IsSupportedQueue(Queue); } }
        public bool WaitingForInitialPicks { get { return Phase == "ChampSelect" && Supported && !initialPicksComplete; } }
        public static bool IsInGamePhase(string phase)
        {
            return phase == "GameStart" || phase == "InProgress" || phase == "Reconnect";
        }

        public Engine(Func<IClient> discover, Options settings)
        {
            this.discover = discover;
            this.settings = settings;
            stopToken = stopCts.Token;
            defaultNowMs = () => clock.ElapsedMilliseconds;
            defaultDelayAsync = Task.Delay;
            defaultIsGameRunning = LeagueClient.IsLeagueProcessRunning;
            NowMs = defaultNowMs;
            DelayAsync = defaultDelayAsync;
            IsGameRunning = defaultIsGameRunning;
            NextRandom = (min, max) => { lock (random) { return random.Next(min, max + 1); } };
        }

        void NotifyChanged()
        {
            changedCount++;
            Changed();
        }

        bool UsingSystemTimer()
        {
            return DelayAsync == defaultDelayAsync && ReferenceEquals(NowMs, defaultNowMs);
        }

        async Task WaitReservationDelay(int waitMs, CancellationToken token)
        {
            if (!UsingSystemTimer())
            {
                await DelayAsync(waitMs, token);
                return;
            }
            if (waitMs <= 0) return;
            using (AcquireReservationTimer != null ? AcquireReservationTimer() : null)
            {
                await DelayAsync(waitMs, token);
            }
        }

        internal int WsRetryIntervalMs()
        {
            return Phase == "ChampSelect" ? Math.Min(WsRetryMs, ChampSelectWsRetryMs) : WsRetryMs;
        }

        internal void SetPollingFallback(bool active)
        {
            if (PollingFallback == active) return;
            PollingFallback = active;
            if (!stopped) StatusChanged();
        }

        public long CooldownRemainingMs(int id)
        {
            long readyAt;
            if (!benchReadyAt.TryGetValue(id, out readyAt)) return 0;
            long remaining = readyAt - NowMs();
            return remaining > 0 ? remaining : 0;
        }

        public void CancelReservation()
        {
            if (Reserved == 0) return;
            if (ReservedByWishlist)
            {
                int rank = ReservedWishlistRank;
                int id = Reserved;
                wishlistPausedForMatch = true;
                ClearReservation("已取消心愿 #" + rank + " 预约 · 本局自动预约已暂停 · " + Name(id), false, true);
            }
            else
            {
                ClearReservation("已取消预约" + Name(Reserved), false, true);
            }
        }

        public void PauseWishlistForMatch()
        {
            if (stopped || !settings.AutoWishlist || wishlistPausedForMatch || Phase != "ChampSelect" || !Supported) return;
            if (ReservedByWishlist) { CancelReservation(); return; }
            wishlistPausedForMatch = true;
            Log("本局心愿单自动预约已暂停", false);
            NotifyChanged();
        }

        public void ResumeWishlistForMatch()
        {
            if (stopped) return;
            bool wasPaused = wishlistPausedForMatch;
            wishlistPausedForMatch = false;
            blockedBenchEntries.Clear();
            benchEntryFailures.Clear();
            benchEntryRetryAfterMs.Clear();
            heroMatchFailures.Clear();
            if (wasPaused) Log("已恢复本局心愿单自动预约", false);
            int before = changedCount;
            EvaluateWishlist();
            if (changedCount == before) NotifyChanged();
        }

        public void UpdateWishlist()
        {
            if (stopped) return;
            settings.Normalize();
            int before = changedCount;
            EvaluateWishlist();
            if (changedCount == before) NotifyChanged();
        }

        void ResetWishlistMatchState()
        {
            wishlistPausedForMatch = false;
            benchEntryId.Clear();
            blockedBenchEntries.Clear();
            benchEntryFailures.Clear();
            benchEntryRetryAfterMs.Clear();
            heroMatchFailures.Clear();
        }

        void PauseWishlistOnManualAction()
        {
            if (settings.AutoWishlist && !wishlistPausedForMatch)
            {
                wishlistPausedForMatch = true;
                Log("手动操作 · 本局心愿自动预约已暂停", false);
            }
        }

        void ClearReservation(string message, bool error, bool notify)
        {
            if (Reserved == 0 && reservationCts == null) return;
            Reserved = 0;
            ReservedDelayMs = null;
            ReservedByWishlist = false;
            ReservedWishlistRank = 0;
            reservationSeq++;
            var cts = reservationCts;
            reservationCts = null;
            var waiting = waitingReservation;
            waitingReservation = null;
            if (waiting != null) waiting.TrySetCanceled();
            if (cts != null)
            {
                try { cts.Cancel(); } catch (Exception) { }
                cts.Dispose();
            }
            if (!stopped && !String.IsNullOrEmpty(message)) Log(message, error);
            if (!stopped && notify) NotifyChanged();
        }

        void CancelAcceptWait(bool reset=false)
        {
            var cts = acceptCts;
            if (cts == null || (sendingAccept && !reset)) return;
            acceptCts = null;
            sendingAccept = false;
            try { cts.Cancel(); } catch (Exception) { }
        }

        void ResetReadyCheck()
        {
            CancelAcceptWait(true);
            PlayerResponse = null;
            attempts = 0;
            accepted = false;
            retryAfterMs = 0;
        }

        internal async Task UpdateAutoAccept()
        {
            if (!settings.CanAutoAccept(Queue)) CancelAcceptWait();
            else if (!stopped && client != null && Phase == "ReadyCheck")
                await AcceptFromEvent(Queue, null);
        }

        internal async Task CreateMayhemLobby()
        {
            if (!CanCreateLobby) return;

            var connection = client;
            int check = lobbyCheck;
            CreatingLobby = true;
            StatusChanged();
            try
            {
                bool available = await connection.CanCreateLobby();
                if (stopped || connection != client || check != lobbyCheck) return;
                if (!available)
                {
                    Log("已有房间或客户端忙，已跳过建房", false);
                    return;
                }
                await connection.CreateMayhemLobby();
                if (!stopped && connection == client && check == lobbyCheck)
                    Log("已请求创建海克斯大乱斗房间", false);
            }
            catch (Exception)
            {
                if (!stopped && connection == client && check == lobbyCheck)
                    Log("未确认建房，请在客户端查看或手动创建", true);
            }
            finally
            {
                CreatingLobby = false;
                if (!stopped) StatusChanged();
            }
        }

        static bool IsReturnPhase(string phase)
        {
            return phase == "PreEndOfGame" || phase == "EndOfGame";
        }

        void SetFlow(Flow flow)
        {
            int queue = flow == null ? 0 : flow.QueueId();
            string phase = flow == null ? "None" : flow.phase ?? "None";
            long id = flow == null || flow.gameData == null ? 0 : flow.gameData.gameId;
            // Even a brief phase change invalidates a pending lobby request.
            if (phase != "None") lobbyCheck++;
            // Honor and results share the same deadline for this match.
            if (queue != Queue || id != gameId || !IsReturnPhase(phase))
            {
                CancelReturn();
                ReturnState = ReturnStatus.Idle;
            }
            if (Phase == "ReadyCheck" && queue != Queue) ResetReadyCheck();
            bool enteringChampSelect = phase == "ChampSelect" && Phase != "ChampSelect";
            bool leavingChampSelect = phase != "ChampSelect" || !Flow.IsSupportedQueue(queue);
            bool newChampSelectGame = phase == "ChampSelect" && id != 0 && gameId != 0 && id != gameId;
            if (leavingChampSelect || newChampSelectGame) ResetWishlistMatchState();
            if (enteringChampSelect || newChampSelectGame)
            {
                matchChampion = 0;
                matchChampionCopyHandled = false;
            }
            Queue = queue;
            Phase = phase;
            gameId = id;
            if (phase == "GameStart" || phase == "InProgress") TryCopyLiveChampionName();
            if (phase == "ChampSelect" || phase == "GameStart" || phase == "InProgress")
                lastReturnGameId = null;
        }

        void CancelReturn()
        {
            var cts = returnCts;
            returnCts = null;
            if (cts != null) cts.Cancel();
        }

        void SetReturnState(ReturnStatus state)
        {
            ReturnState = state;
            if (!stopped) StatusChanged();
        }

        void SetAutoExitState(AutoExitStatus state)
        {
            if (AutoExitState == state) return;
            AutoExitState = state;
            if (!stopped) StatusChanged();
        }

        void CancelAutoExit()
        {
            var cts = autoExitCts;
            autoExitCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch (Exception) { }
            }
            if (AutoExitState != AutoExitStatus.Idle)
            {
                AutoExitState = AutoExitStatus.Idle;
                if (!stopped) StatusChanged();
            }
        }

        internal void UpdateAutoExit()
        {
            if (!settings.AutoExit)
            {
                bool wasCounting = AutoExitState == AutoExitStatus.CountingDown;
                CancelAutoExit();
                if (wasCounting && !stopped)
                    Log("已取消随游戏自动退出", false);
            }
        }

        internal void CancelAutoExitForUpdate()
        {
            bool wasActive = autoExitCts != null ||
                AutoExitState == AutoExitStatus.CountingDown ||
                AutoExitState == AutoExitStatus.WaitingForGameExit;
            bool wasCounting = AutoExitState == AutoExitStatus.CountingDown;
            CancelAutoExit();
            if (wasCounting && wasActive && !stopped)
                Log("正在执行应用更新，已取消自动退出", false);
        }

        void OnClientConnected()
        {
            hasConnectedClient = true;
            wasConnected = true;
            bool wasCounting = AutoExitState == AutoExitStatus.CountingDown;
            if (autoExitCts != null || AutoExitState != AutoExitStatus.Idle)
            {
                CancelAutoExit();
                if (wasCounting && !stopped)
                    Log("客户端已重新连接，已取消自动退出", false);
            }
        }

        void OnClientDisconnected()
        {
            if (!wasConnected) return;
            wasConnected = false;
            if (stopped || !hasConnectedClient || !settings.AutoExit) return;
            if (CanAutoExit != null && !CanAutoExit())
            {
                Log("正在执行应用更新，已取消自动退出", false);
                return;
            }
            StartAutoExitWatch();
        }

        async Task<bool> CheckGameProcessRunningAsync()
        {
            if (Error == -2 || Error == -3 || Error == -4) return true;
            var check = IsGameRunning;
            if (check == null) return false;
            try
            {
                if (ReferenceEquals(check, defaultIsGameRunning))
                    return await Task.Run(check);
                return check();
            }
            catch (Exception)
            {
                // Fail-safe: never false-exit if process discovery fails transiently.
                return true;
            }
        }

        void StartAutoExitWatch()
        {
            CancelAutoExit();
            if (stopped) return;
            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            autoExitCts = cts;
            var _ = RunAutoExitWatchAsync(cts);
        }

        async Task RunAutoExitWatchAsync(CancellationTokenSource cts)
        {
            var token = cts.Token;
            try
            {
                while (!stopped && !token.IsCancellationRequested)
                {
                    if (!settings.AutoExit || wasConnected || (client != null && Error == 0))
                        return;
                    if (CanAutoExit != null && !CanAutoExit())
                    {
                        Log("正在执行应用更新，已取消自动退出", false);
                        return;
                    }

                    bool running = await CheckGameProcessRunningAsync();
                    if (stopped || token.IsCancellationRequested || !settings.AutoExit ||
                        wasConnected || (client != null && Error == 0))
                        return;
                    if (CanAutoExit != null && !CanAutoExit())
                    {
                        Log("正在执行应用更新，已取消自动退出", false);
                        return;
                    }

                    if (running)
                    {
                        if (AutoExitState == AutoExitStatus.CountingDown)
                            Log("检测到英雄联盟仍在运行，已暂缓自动退出", false);
                        SetAutoExitState(AutoExitStatus.WaitingForGameExit);
                        int pollMs = Math.Max(50, AutoExitPollMs);
                        await DelayAsync(pollMs, token);
                        continue;
                    }

                    int graceMs = Math.Max(0, AutoExitGraceMs);
                    long startNow = NowMs();
                    autoExitAtMs = startNow + graceMs;
                    if (AutoExitState != AutoExitStatus.CountingDown)
                    {
                        SetAutoExitState(AutoExitStatus.CountingDown);
                        int secs = Math.Max(1, (graceMs + 999) / 1000);
                        Log("游戏已退出，将于 " + secs + " 秒后自动退出（可在设置中关闭取消）", false);
                    }

                    long waitedMs = 0;
                    bool abortedToProcessWait = false;
                    while (!stopped && !token.IsCancellationRequested)
                    {
                        long elapsed = Math.Max(waitedMs, Math.Max(0, NowMs() - startNow));
                        long remaining = graceMs - elapsed;
                        if (remaining <= 0) break;
                        int step = (int)Math.Min(remaining, Math.Max(50, AutoExitPollMs));
                        await DelayAsync(step, token);
                        waitedMs += step;

                        if (stopped || token.IsCancellationRequested || !settings.AutoExit ||
                            wasConnected || (client != null && Error == 0))
                            return;
                        if (CanAutoExit != null && !CanAutoExit())
                        {
                            Log("正在执行应用更新，已取消自动退出", false);
                            return;
                        }

                        if (await CheckGameProcessRunningAsync())
                        {
                            abortedToProcessWait = true;
                            break;
                        }
                    }

                    if (stopped || token.IsCancellationRequested || !settings.AutoExit ||
                        wasConnected || (client != null && Error == 0))
                        return;
                    if (CanAutoExit != null && !CanAutoExit())
                    {
                        Log("正在执行应用更新，已取消自动退出", false);
                        return;
                    }

                    if (abortedToProcessWait || await CheckGameProcessRunningAsync())
                    {
                        Log("检测到英雄联盟仍在运行，已暂缓自动退出", false);
                        SetAutoExitState(AutoExitStatus.WaitingForGameExit);
                        int pollMs = Math.Max(50, AutoExitPollMs);
                        await DelayAsync(pollMs, token);
                        continue;
                    }

                    if (stopped || token.IsCancellationRequested || !settings.AutoExit ||
                        wasConnected || (client != null && Error == 0))
                        return;
                    if (CanAutoExit != null && !CanAutoExit())
                    {
                        Log("正在执行应用更新，已取消自动退出", false);
                        return;
                    }

                    SetAutoExitState(AutoExitStatus.Triggered);
                    Log("游戏已退出，正在自动关闭应用", false);
                    AutoExitRequested();
                    return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            finally
            {
                if (autoExitCts == cts)
                {
                    autoExitCts = null;
                    if (AutoExitState != AutoExitStatus.Triggered)
                        SetAutoExitState(AutoExitStatus.Idle);
                }
                cts.Dispose();
            }
        }

        internal async Task UpdateAutoReturn()
        {
            if (!settings.AutoReturn)
            {
                if (ReturnState == ReturnStatus.Waiting || ReturnState == ReturnStatus.AwaitingResults)
                {
                    CancelReturn();
                    SetReturnState(ReturnStatus.Idle);
                }
                return;
            }
            if (stopped || client == null || !Supported || !IsReturnPhase(Phase) || returnCts != null) return;
            bool retry = ReturnState == ReturnStatus.AwaitingResults;
            if (retry && Phase != "EndOfGame") return;
            // If either snapshot lacks an ID, wait for a new match before re-arming.
            if (lastReturnGameId.HasValue &&
                (gameId == 0 || lastReturnGameId == 0 || lastReturnGameId == gameId)) return;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            returnCts = cts;
            try
            {
                if (!retry)
                {
                    returnAtMs = NowMs() + ReturnDelayMs;
                    SetReturnState(ReturnStatus.Waiting);
                    Log("3 秒后自动返回房间", false);
                    await SafeDelay(ReturnDelayMs, cts.Token);
                }
                await RequestReturn(cts.Token, retry);
                // The results event can arrive while the early POST is still in flight.
                if (!retry && ReturnState == ReturnStatus.AwaitingResults && Phase == "EndOfGame")
                    await RequestReturn(cts.Token, true);
            }
            catch (Exception)
            {
                if (!cts.IsCancellationRequested)
                {
                    lastReturnGameId = gameId;
                    SetReturnState(ReturnStatus.Failed);
                    Log("自动返回房间失败，请在客户端手动返回", true);
                }
            }
            finally
            {
                if (returnCts == cts)
                {
                    returnCts = null;
                    if (ReturnState == ReturnStatus.Waiting) SetReturnState(ReturnStatus.Idle);
                }
                cts.Dispose();
            }
        }

        async Task RequestReturn(CancellationToken token, bool resultsOnly)
        {
            if (token.IsCancellationRequested || !settings.AutoReturn) return;
            // The player may already have returned manually without a flow event.
            var latest = await client.GameFlow();
            if (token.IsCancellationRequested || !settings.AutoReturn || latest == null ||
                !IsReturnPhase(latest.phase) || latest.QueueId() != Queue ||
                latest.gameData.gameId != gameId || (resultsOnly && latest.phase != "EndOfGame")) return;

            bool early = latest.phase == "PreEndOfGame";
            lastReturnGameId = gameId;
            SetReturnState(ReturnStatus.Sending);
            try { await client.PlayAgain(); }
            catch (ClientError)
            {
                if (token.IsCancellationRequested) return;
                if (!early) throw;
                lastReturnGameId = null;
                SetReturnState(settings.AutoReturn ? ReturnStatus.AwaitingResults : ReturnStatus.Idle);
                if (settings.AutoReturn) Log("暂时无法回房，进入战绩页后重试", false);
                return;
            }
            if (token.IsCancellationRequested) return;
            SetReturnState(ReturnStatus.Requested);
            Log("已请求返回房间", false);
        }

        static bool InitialPicksFinished(Selection select)
        {
            // All five allies can finish while the session is still in BAN_PICK.
            // A missing phase cannot confirm the start of the shared cooldown.
            if (select.timer == null ||
                !String.Equals(select.timer.phase, "FINALIZATION", StringComparison.OrdinalIgnoreCase))
                return false;

            // A partial roster must not start the countdown. Some sessions omit pick actions.
            var team = select.myTeam;
            if (team == null || team.Length != AramTeamSize || team.Any(p => p == null || p.championId <= 0))
                return false;
            var cells = new HashSet<int>(team.Select(p => p.cellId));
            if (cells.Count != AramTeamSize) return false;
            if (select.actions == null) return true;
            return !select.actions.Where(group => group != null).SelectMany(group => group).Any(action =>
                action != null && action.isAllyAction != false && action.actorCellId.HasValue &&
                cells.Contains(action.actorCellId.Value) && action.completed == false &&
                String.Equals(action.type, "pick", StringComparison.OrdinalIgnoreCase));
        }

        static string SwapTiming(long? readyAt, long sentAt)
        {
            return readyAt.HasValue ? " · 实际延迟 " + Math.Max(0, sentAt - readyAt.Value) + "ms" : "";
        }

        string ReservationStage(long now)
        {
            long readyAt;
            if (!benchReadyAt.TryGetValue(Reserved, out readyAt)) return "初选中";
            return now < readyAt ? "冷却中" : "冷却后 " + (now - readyAt) + "ms";
        }

        void SetRoster(Selection select)
        {
            selectRevision++;
            if (select == null)
            {
                Current = 0;
                Bench = new int[0];
                initialPicksComplete = false;
                if (Reserved != 0)
                {
                    string prefix = ReservedByWishlist ? "心愿 #" + ReservedWishlistRank + " " : "";
                    ClearReservation(prefix + "预约中止 · " + (Error == 0 ? "选人状态已变化" : "连接中断") +
                        " · " + ReservationStage(NowMs()) + " · " + Name(Reserved), true, false);
                }
                benchReadyAt.Clear();
                // A transient disconnect or missing selection snapshot is not a new match.
                // SetFlow resets the pause on a confirmed phase/game change.
                if (Error == 0 && Phase != "ChampSelect") ResetWishlistMatchState();
                return;
            }
            Champion me = null;
            if (select.myTeam != null)
                me = select.myTeam.FirstOrDefault(x => x != null && x.cellId == select.localPlayerCellId);
            int nextCurrent = me == null ? 0 : me.championId;
            if (Phase == "ChampSelect" && nextCurrent > 0) matchChampion = nextCurrent;
            int[] nextBench = select.benchEnabled == false || select.benchChampions == null
                ? new int[0]
                : select.benchChampions.Where(x => x != null).Select(x => x.championId)
                    .Where(id => id > 0 && id != nextCurrent).Distinct().ToArray();

            long now = NowMs();
            if (Reserved != 0 && !nextBench.Contains(Reserved))
            {
                bool obtained = nextCurrent == Reserved;
                string result = obtained ? "已换到" : "未抢到";
                string prefix = ReservedByWishlist ? "心愿 #" + ReservedWishlistRank + " " : "";
                ClearReservation(prefix + result + "（未发送）· " + ReservationStage(now) + " · " + Name(Reserved), !obtained, false);
            }

            var present = new HashSet<int>(nextBench);
            foreach (int stale in benchEntryId.Keys.Where(id => !present.Contains(id)).ToArray())
            {
                int staleEntry = benchEntryId[stale];
                benchEntryId.Remove(stale);
                blockedBenchEntries.Remove(staleEntry);
                benchEntryFailures.Remove(staleEntry);
                benchEntryRetryAfterMs.Remove(staleEntry);
            }
            foreach (int id in nextBench)
            {
                if (!benchEntryId.ContainsKey(id))
                    benchEntryId[id] = ++nextBenchEntryId;
            }

            if (!initialPicksComplete)
            {
                // Start once on the first confirmed finalization snapshot, including a late connection.
                if (nextCurrent > 0 && select.benchEnabled != false && InitialPicksFinished(select))
                {
                    initialPicksComplete = true;
                    foreach (int id in nextBench) benchReadyAt[id] = now + BenchCooldownMs;
                }
            }
            else
            {
                foreach (int stale in benchReadyAt.Keys.Where(id => !present.Contains(id)).ToArray())
                    benchReadyAt.Remove(stale);
                foreach (int id in nextBench)
                {
                    if (benchReadyAt.ContainsKey(id)) continue;
                    // Original owner has no 3s lock when putting their own previous hero onto the bench.
                    benchReadyAt[id] = id == Current ? now : now + BenchCooldownMs;
                }
            }

            Current = nextCurrent;
            Bench = nextBench;
            if (Phase == "GameStart" || Phase == "InProgress") TryCopyLiveChampionName();

            if (initialPicksComplete && waitingReservation != null)
            {
                var waiting = waitingReservation;
                waitingReservation = null;
                waiting.TrySetResult(true);
            }
        }

        void TryCopyLiveChampionName()
        {
            if (!settings.CopyChampionName || matchChampionCopyHandled || matchChampion <= 0 ||
                (Phase != "GameStart" && Phase != "InProgress")) return;
            matchChampionCopyHandled = true;
            try { CopyLiveChampionName(matchChampion); }
            catch (Exception ex) { Log("复制英雄名称失败 · " + ex.Message, true); }
        }

        async Task SafeDelay(int ms, CancellationToken token)
        {
            if (ms <= 0 || stopped || token.IsCancellationRequested) return;
            try { await DelayAsync(ms, token); }
            catch (OperationCanceledException) { }
        }

        async Task MaybeAccept(int queue, ReadyCheck initialReady)
        {
            if (stopped || Accepting || !settings.CanAutoAccept(queue) || accepted ||
                attempts >= 2 || NowMs() < retryAfterMs)
                return;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
            acceptCts = cts;
            StatusChanged();
            try
            {
                ReadyCheck ready;
                if (initialReady != null) ready = initialReady;
                else
                {
                    try { ready = await client.Ready(); }
                    catch (ClientError ex)
                    {
                        if (ex.Code == 404) return;
                        throw;
                    }
                }
                if (stopped || cts.IsCancellationRequested || ready == null) return;
                PlayerResponse = ready.playerResponse;
                if (ready.state != "InProgress" || ready.playerResponse != "None")
                    return;

                int waitMs = NextRandom(AcceptDelayMinMs, AcceptDelayMaxMs);
                if (waitMs > 0)
                {
                    try { await DelayAsync(waitMs, cts.Token); }
                    catch (OperationCanceledException) { return; }
                }
                if (stopped || cts.IsCancellationRequested || !settings.CanAutoAccept(queue)) return;

                // Revalidate ReadyCheck, GameFlow, queue and toggle after the human-like delay.
                ReadyCheck latestReady;
                try { latestReady = await client.Ready(); }
                catch (ClientError ex)
                {
                    if (ex.Code == 404) return;
                    throw;
                }
                if (stopped || cts.IsCancellationRequested || latestReady == null) return;
                PlayerResponse = latestReady.playerResponse;
                if (latestReady.state != "InProgress" || latestReady.playerResponse != "None")
                    return;

                Flow latestFlow;
                try { latestFlow = await client.GameFlow(); }
                catch (ClientError ex)
                {
                    if (ex.Code == 404) return;
                    throw;
                }
                if (stopped || cts.IsCancellationRequested || latestFlow == null ||
                    latestFlow.phase != "ReadyCheck" || latestFlow.QueueId() != queue || !settings.CanAutoAccept(queue))
                    return;

                attempts++;
                sendingAccept = true;
                try
                {
                    await client.Accept();
                    if (cts.IsCancellationRequested) return;
                    accepted = true;
                    Log("已自动接受对局", false);
                }
                catch (Exception ex)
                {
                    if (cts.IsCancellationRequested) return;
                    var failure = ex as ClientError;
                    if (failure != null && failure.Code < 500) attempts = 2;
                    retryAfterMs = NowMs() + AcceptRetryBackoffMs;
                    Log("自动接受未确认，请查看客户端", true);
                }
            }
            finally
            {
                if (acceptCts == cts)
                {
                    acceptCts = null;
                    sendingAccept = false;
                }
                cts.Dispose();
                if (!stopped) StatusChanged();
            }
        }

        async Task AcceptFromEvent(int queue, ReadyCheck initialReady)
        {
            try
            {
                await MaybeAccept(queue, initialReady);
                if (!stopped && !accepted && attempts > 0 && attempts < 2 &&
                    Phase == "ReadyCheck" && Queue == queue && settings.CanAutoAccept(queue))
                {
                    long wait = retryAfterMs - NowMs();
                    if (wait > 0) await SafeDelay((int)Math.Min(wait, Int32.MaxValue), stopToken);
                    if (!stopped && !accepted && attempts < 2 &&
                        Phase == "ReadyCheck" && Queue == queue && settings.CanAutoAccept(queue))
                        await MaybeAccept(queue, null);
                }
            }
            catch (ClientError) { }
            catch (Exception) { }
        }

        internal void HandleEvent(ClientEvent ev)
        {
            if (stopped || ev == null) return;
            if (ev.Kind == EventKind.Flow)
            {
                Error = 0;
                OnClientConnected();
                SetFlow(ev.Deleted ? null : ev.Flow);

                if (Phase != "ChampSelect" || !Supported)
                {
                    if (IsInGamePhase(Phase)) RememberMatchChampion(pendingSelect);
                    pendingSelect = null;
                    swapSelectReceived = false;
                    swapSelectSnapshot = null;
                    SetRoster(null);
                    TryCopyLiveChampionName();
                }
                else if (pendingSelect != null && Pending == 0)
                {
                    var cached = pendingSelect;
                    pendingSelect = null;
                    SetRoster(cached);
                }

                if (Phase != "ReadyCheck") ResetReadyCheck();
                if (Phase == "ChampSelect" && Supported)
                {
                    int before = changedCount;
                    EvaluateWishlist();
                    if (changedCount == before) NotifyChanged();
                }
                else
                {
                    NotifyChanged();
                }
                if (Phase == "ReadyCheck")
                {
                    var _ = AcceptFromEvent(Queue, null);
                }
                else if (IsReturnPhase(Phase))
                {
                    var _ = UpdateAutoReturn();
                }
                return;
            }

            if (ev.Kind == EventKind.Select)
            {
                if (Pending != 0)
                {
                    pendingSelect = null;
                    swapSelectSeq++;
                    swapSelectReceived = true;
                    swapSelectSnapshot = ev.Deleted ? null : ev.Select;
                    return;
                }
                if (ev.Deleted || ev.Select == null)
                {
                    pendingSelect = null;
                    SetRoster(null);
                    NotifyChanged();
                    return;
                }
                if (Phase == "ChampSelect" && Supported)
                {
                    Error = 0;
                    OnClientConnected();
                    pendingSelect = null;
                    SetRoster(ev.Select);
                    int before = changedCount;
                    EvaluateWishlist();
                    if (changedCount == before) NotifyChanged();
                }
                else if (Phase != "ChampSelect")
                {
                    // Guard against ChampSelect event arriving slightly ahead of GameFlow event.
                    pendingSelect = ev.Select;
                    if (IsInGamePhase(Phase))
                    {
                        RememberMatchChampion(ev.Select);
                        TryCopyLiveChampionName();
                    }
                }
                return;
            }

            if (ev.Kind == EventKind.Ready)
            {
                if (Phase == "ReadyCheck" && !ev.Deleted && ev.Ready != null)
                    PlayerResponse = ev.Ready.playerResponse;
                if (ev.Deleted || ev.Ready == null ||
                    ev.Ready.state != "InProgress" || ev.Ready.playerResponse != "None")
                {
                    CancelAcceptWait();
                    if (Phase == "ReadyCheck") StatusChanged();
                    return;
                }
                if (Phase == "ReadyCheck")
                {
                    var _ = AcceptFromEvent(Queue, ev.Ready);
                }
            }
        }

        void RememberMatchChampion(Selection select)
        {
            if (matchChampion > 0 || select == null || select.myTeam == null) return;
            Champion local = select.myTeam.FirstOrDefault(x => x != null && x.cellId == select.localPlayerCellId);
            if (local != null && local.championId > 0) matchChampion = local.championId;
        }

        async Task<bool> EnsureClient()
        {
            if (client != null) return true;
            try
            {
                var next = await Task.Run(discover);
                if (stopped) { next.Dispose(); return false; }
                client = next;
                lastWsFailureMs = long.MinValue;
                SetPollingFallback(false);
                return true;
            }
            catch (Exception ex)
            {
                if (stopped) return false;
                var failure = ex as ClientError;
                Error = failure == null ? -6 : failure.Code;
                lobbyCheck++;
                Phase = "";
                Queue = 0;
                pendingSelect = null;
                SetRoster(null);
                ResetReadyCheck();
                SetPollingFallback(false);
                OnClientDisconnected();
                NotifyChanged();
                return false;
            }
        }

        public Task Poll()
        {
            return Poll(true);
        }

        async Task Poll(bool awaitActions)
        {
            if (stopped || Pending != 0) return;
            int serial = revision;
            try
            {
                if (client == null)
                {
                    var next = await Task.Run(discover);
                    if (stopped) { next.Dispose(); return; }
                    client = next;
                }
                Flow flow;
                try { flow = await client.GameFlow(); }
                catch (ClientError ex)
                {
                    // An idle LCU may have no gameflow session at all.
                    if (ex.Code != 404) throw;
                    flow = new Flow { phase = "None" };
                }
                if (stopped || serial != revision) return;
                int queue = flow == null ? 0 : flow.QueueId();
                string phase = flow == null ? "None" : flow.phase ?? "None";
                Selection select = null;
                if (phase == "ChampSelect" && Flow.IsSupportedQueue(queue))
                {
                    try { select = await client.Select(); }
                    catch (ClientError ex)
                    {
                        if (ex.Code != 404) throw;
                        select = null;
                    }
                }
                if (stopped || serial != revision) return;
                Error = 0;
                OnClientConnected();
                SetFlow(flow);
                pendingSelect = null;
                SetRoster(select);
                if (phase == "ChampSelect" && Supported)
                {
                    int before = changedCount;
                    EvaluateWishlist();
                    if (changedCount == before) NotifyChanged();
                }
                else
                {
                    NotifyChanged();
                }
                if (phase == "ReadyCheck")
                {
                    if (awaitActions) await MaybeAccept(queue, null);
                    else { var _ = AcceptFromEvent(queue, null); }
                }
                else ResetReadyCheck();
                if (IsReturnPhase(phase))
                {
                    if (awaitActions) await UpdateAutoReturn();
                    else { var _ = UpdateAutoReturn(); }
                }
            }
            catch (Exception ex)
            {
                if (stopped || serial != revision) return;
                var failure = ex as ClientError;
                Error = failure == null ? -6 : failure.Code;
                lobbyCheck++;
                CancelReturn();
                ReturnState = ReturnStatus.Idle;
                Phase = "";
                Queue = 0;
                pendingSelect = null;
                SetRoster(null);
                ResetReadyCheck();
                if (client != null) { client.Dispose(); client = null; }
                SetPollingFallback(false);
                OnClientDisconnected();
                NotifyChanged();
            }
        }

        bool IsWishlistEntrySuppressed(int championId)
        {
            int heroFails;
            if (heroMatchFailures.TryGetValue(championId, out heroFails) &&
                heroFails >= WishlistMaxHeroMatchFailures)
                return true;
            int entryId;
            if (!benchEntryId.TryGetValue(championId, out entryId)) return false;
            if (blockedBenchEntries.Contains(entryId)) return true;
            long retryAfter;
            if (benchEntryRetryAfterMs.TryGetValue(entryId, out retryAfter) && NowMs() < retryAfter)
                return true;
            return false;
        }

        void RecordWishlistFailure(int championId, int entryId, int rank, bool immediateSkip)
        {
            int totalHeroFails;
            heroMatchFailures.TryGetValue(championId, out totalHeroFails);
            totalHeroFails++;
            heroMatchFailures[championId] = totalHeroFails;

            if (entryId <= 0) return;

            int entryFails;
            benchEntryFailures.TryGetValue(entryId, out entryFails);
            entryFails++;
            benchEntryFailures[entryId] = entryFails;

            if (immediateSkip || entryFails >= WishlistMaxEntryFailures || totalHeroFails >= WishlistMaxHeroMatchFailures)
            {
                blockedBenchEntries.Add(entryId);
                benchEntryRetryAfterMs.Remove(entryId);
                if (!stopped && entryFails >= WishlistMaxEntryFailures && !immediateSkip)
                    Log("心愿 #" + rank + " 连续失败，已跳过当前候补条目 · " + Name(championId), true);
            }
            else
            {
                benchEntryRetryAfterMs[entryId] = NowMs() + WishlistFailureCooldownMs;
            }
        }

        int SelectWishlistTarget(out int bestRank)
        {
            bestRank = 0;
            int bestId = 0;
            if (Bench == null || Bench.Length == 0 || Current <= 0) return 0;
            settings.Normalize();
            for (int i = 0; i < Bench.Length; i++)
            {
                int id = Bench[i];
                if (id <= 0 || id == Current) continue;
                if (!settings.IsHigherWishlistPriority(id, Current)) continue;
                if (IsWishlistEntrySuppressed(id)) continue;
                int rank = settings.WishlistRank(id);
                if (rank > 0 && (bestRank == 0 || rank < bestRank))
                {
                    bestRank = rank;
                    bestId = id;
                }
            }
            return bestId;
        }

        internal void EvaluateWishlist()
        {
            if (stopped) return;
            if (evaluatingWishlist)
            {
                wishlistEvalQueued = true;
                return;
            }
            evaluatingWishlist = true;
            try
            {
                do
                {
                    wishlistEvalQueued = false;
                    EvaluateWishlistCore();
                }
                while (wishlistEvalQueued && !stopped);
            }
            finally { evaluatingWishlist = false; }
        }

        void EvaluateWishlistCore()
        {
            if (stopped) return;
            if (!settings.AutoWishlist)
            {
                if (Reserved != 0 && ReservedByWishlist)
                    ClearReservation("已关闭心愿自动预约 · 取消" + Name(Reserved), false, true);
                return;
            }
            if (client == null || Error != 0 || Pending != 0 || !Supported ||
                Phase != "ChampSelect" || Current <= 0 || wishlistPausedForMatch)
                return;

            // Never override or cancel a manual reservation.
            if (Reserved != 0 && !ReservedByWishlist)
                return;

            int targetRank;
            int targetId = SelectWishlistTarget(out targetRank);
            if (targetId == 0)
            {
                if (Reserved != 0 && ReservedByWishlist)
                    ClearReservation("已取消心愿自动预约 · " + Name(Reserved), false, true);
                return;
            }

            if (Reserved == targetId && ReservedByWishlist)
            {
                ReservedWishlistRank = targetRank;
                return;
            }

            string switchPrefix = null;
            if (Reserved != 0 && ReservedByWishlist)
            {
                int oldId = Reserved;
                int oldRank = ReservedWishlistRank;
                ClearReservation(null, false, false);
                switchPrefix = "发现更高顺位心愿 #" + targetRank + "，改预约（原 #" + oldRank + " " + Name(oldId) + "）· ";
            }

            var _ = RunWishlistSwap(targetId, targetRank, switchPrefix);
        }

        int SampleExtraDelayMs()
        {
            settings.Normalize();
            int minMs = settings.DelayMinMs;
            int maxMs = settings.DelayMaxMs;
            return minMs == maxMs ? minMs : NextRandom(minMs, maxMs);
        }

        async Task<bool> RunWishlistSwap(int id, int rank, string switchPrefix)
        {
            if (stopped || client == null || Error != 0 || Pending != 0 || !Supported ||
                Phase != "ChampSelect" || Current <= 0 || !Bench.Contains(id) ||
                !settings.AutoWishlist || wishlistPausedForMatch)
                return false;

            long? readyAt = null;
            bool waitForPicks = WaitingForInitialPicks;
            long cooldownMs = CooldownRemainingMs(id);
            long throttleMs = SwapWaitMs;
            bool hadCooldownOrPicks = waitForPicks || cooldownMs > 0;
            bool needWait = hadCooldownOrPicks || throttleMs > 0;

            if (needWait)
            {
                int extraMs = hadCooldownOrPicks && settings.DelaySwap ? SampleExtraDelayMs() : 0;
                string plan = "计划延迟 " + extraMs + "ms";

                ClearReservation(null, false, false);
                int seq = ++reservationSeq;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                reservationCts = cts;
                Reserved = id;
                ReservedByWishlist = true;
                ReservedWishlistRank = rank;
                ReservedDelayMs = extraMs;
                var waiting = waitForPicks ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                waitingReservation = waiting;

                string reasonText = waitForPicks
                    ? "，等待初选阶段结束"
                    : hadCooldownOrPicks
                        ? " · " + plan
                        : " · 等待换人间隔";
                Log((switchPrefix ?? "") + "心愿 #" + rank + " 自动预约" + Name(id) + reasonText, false);
                NotifyChanged();
                bool proceedingToSwap = false;
                try
                {
                    if (waiting != null)
                    {
                        await waiting.Task;
                        if (stopped || seq != reservationSeq) return false;
                        Log("初选阶段已结束 · 心愿 #" + rank + " " + plan, false);
                    }
                    long now = NowMs();
                    long targetAt = now;
                    if (hadCooldownOrPicks)
                    {
                        long deadline;
                        if (stopped || seq != reservationSeq || !benchReadyAt.TryGetValue(id, out deadline)) return false;
                        readyAt = deadline;
                        targetAt = Math.Max(now, deadline) + extraMs;
                    }
                    if (hasSwapped)
                    {
                        long throttleAt = lastSwapAtMs + SwapThrottleMs;
                        if (throttleAt > targetAt) targetAt = throttleAt;
                    }
                    long waitMs = Math.Max(0, targetAt - now);
                    await WaitReservationDelay((int)Math.Min(waitMs, Int32.MaxValue), cts.Token);
                    if (!stopped && seq == reservationSeq &&
                        settings.AutoWishlist && !wishlistPausedForMatch &&
                        settings.IsHigherWishlistPriority(id, Current))
                    {
                        int latestRank = settings.WishlistRank(id);
                        if (latestRank > 0) rank = latestRank;
                        proceedingToSwap = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                finally
                {
                    if (reservationSeq == seq)
                    {
                        Reserved = 0;
                        ReservedByWishlist = false;
                        ReservedWishlistRank = 0;
                        ReservedDelayMs = null;
                        if (reservationCts == cts) reservationCts = null;
                        cts.Dispose();
                        if (!stopped && !proceedingToSwap) NotifyChanged();
                    }
                }
                if (!proceedingToSwap) return false;
            }
            else if (!String.IsNullOrEmpty(switchPrefix))
            {
                Log(switchPrefix + "心愿 #" + rank + " 立即换为" + Name(id), false);
            }
            return await ExecuteSwap(id, readyAt, rank, needWait);
        }

        public async Task<bool> Swap(int id)
        {
            if (stopped || client == null || Pending != 0 || !Supported ||
                Phase != "ChampSelect" || Current <= 0 || !Bench.Contains(id))
                return false;

            if (Reserved == id)
            {
                CancelReservation();
                return false;
            }

            long? readyAt = null;
            bool waitForPicks = settings.DelaySwap && WaitingForInitialPicks;
            if (waitForPicks || (settings.DelaySwap && CooldownRemainingMs(id) > 0))
            {
                PauseWishlistOnManualAction();
                int extraMs = SampleExtraDelayMs();
                string plan = "计划延迟 " + extraMs + "ms";

                ClearReservation(null, false, false);
                int seq = ++reservationSeq;
                var cts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
                reservationCts = cts;
                Reserved = id;
                ReservedByWishlist = false;
                ReservedWishlistRank = 0;
                ReservedDelayMs = extraMs;
                var waiting = waitForPicks ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                waitingReservation = waiting;
                Log("已预约换为" + Name(id) + (waitForPicks ? "，等待初选阶段结束" : " · " + plan), false);
                NotifyChanged();
                bool proceedingToSwap = false;
                try
                {
                    if (waiting != null)
                    {
                        await waiting.Task;
                        if (stopped || seq != reservationSeq) return false;
                        Log("初选阶段已结束 · " + plan, false);
                    }
                    // Keep the original deadline even after the target leaves the bench on success.
                    long deadline;
                    if (stopped || seq != reservationSeq || !benchReadyAt.TryGetValue(id, out deadline)) return false;
                    readyAt = deadline;
                    long now = NowMs();
                    long targetAt = Math.Max(now, deadline) + extraMs;
                    if (hasSwapped)
                    {
                        long throttleAt = lastSwapAtMs + SwapThrottleMs;
                        if (throttleAt > targetAt) targetAt = throttleAt;
                    }
                    long waitMs = Math.Max(0, targetAt - now);
                    await WaitReservationDelay((int)Math.Min(waitMs, Int32.MaxValue), cts.Token);
                    if (!stopped && seq == reservationSeq)
                        proceedingToSwap = true;
                }
                catch (OperationCanceledException)
                {
                    return false;
                }
                finally
                {
                    if (reservationSeq == seq)
                    {
                        Reserved = 0;
                        ReservedByWishlist = false;
                        ReservedWishlistRank = 0;
                        ReservedDelayMs = null;
                        if (reservationCts == cts) reservationCts = null;
                        cts.Dispose();
                        if (!stopped && !proceedingToSwap) NotifyChanged();
                    }
                }
                if (!proceedingToSwap) return false;
                return await ExecuteSwap(id, readyAt, 0, true);
            }
            if (SwapWaitMs > 0)
            {
                Log("未发送 · 操作过快 · " + Name(id), true);
                return false;
            }
            PauseWishlistOnManualAction();
            return await ExecuteSwap(id, readyAt, 0, false);
        }

        async Task<bool> ExecuteSwap(int id, long? readyAt, int wishlistRank, bool reservationCleared = false)
        {
            string sourcePrefix = wishlistRank > 0 ? "心愿 #" + wishlistRank + " " : "";
            if (stopped) return false;
            if (client == null || Pending != 0 || !Supported ||
                Phase != "ChampSelect" || Current <= 0 || !Bench.Contains(id))
            {
                Log(sourcePrefix + "未发送 · 选人状态已变化 · " + Name(id), true);
                if (reservationCleared && !stopped) NotifyChanged();
                return false;
            }

            if (SwapWaitMs > 0)
            {
                Log(sourcePrefix + "未发送 · 操作过快 · " + Name(id), true);
                if (reservationCleared && !stopped) NotifyChanged();
                return false;
            }
            // A rejected click must not discard a valid pending reservation.
            if (Reserved != 0) ClearReservation(null, false, false);
            int entryId;
            benchEntryId.TryGetValue(id, out entryId);
            var connection = client;
            hasSwapped = true;
            lastSwapAtMs = NowMs();
            revision++;
            swapSelectReceived = false;
            swapSelectSnapshot = null;
            Pending = id;
            long sentAt = NowMs();
            bool confirming = false;
            bool swapFailed = false;
            bool succeeded = false;
            try
            {
                try
                {
                    // Dispatch the HTTP POST before refreshing WPF UI so Render() never blocks the send path.
                    var swapTask = connection.Swap(id);
                    NotifyChanged();
                    await swapTask;
                }
                finally
                {
                    lastSwapAtMs = NowMs();
                }
                // Only confirm the exchange once the new hero belongs to this player's cell.
                confirming = true;
                foreach (var delay in new[] { 0, 100, 220, 400 })
                {
                    if (delay != 0)
                    {
                        try { await DelayAsync(delay, stopToken); }
                        catch (OperationCanceledException) { return false; }
                    }
                    if (stopped) return false;
                    int beforeSelect = swapSelectSeq;
                    var session = await connection.Select();
                    if (stopped) return false;
                    if (swapSelectSeq == beforeSelect)
                    {
                        swapSelectReceived = false;
                        swapSelectSnapshot = null;
                    }
                    SetRoster(session);
                    if (Current == id)
                    {
                        succeeded = true;
                        Log(sourcePrefix + "已换到" + Name(id) + SwapTiming(readyAt, sentAt), false);
                        return true;
                    }
                    if (!Bench.Contains(id)) break;
                }
                Log(sourcePrefix + "未确认换到" + Name(id) + SwapTiming(readyAt, sentAt) + " · 请查看客户端", true);
                if (wishlistRank > 0) RecordWishlistFailure(id, entryId, wishlistRank, false);
            }
            catch (Exception ex)
            {
                swapFailed = true;
                var failure = ex as ClientError;
                string reason = confirming ? "确认失败" : "请求失败";
                string status = failure == null ? "请查看客户端" : "HTTP " + failure.Code;
                if (!stopped) Log(sourcePrefix + reason + " · " + status + SwapTiming(readyAt, sentAt) + " · " + Name(id), true);
                if (wishlistRank > 0)
                {
                    bool immediateSkip = failure != null && failure.Code >= 400 && failure.Code < 500;
                    RecordWishlistFailure(id, entryId, wishlistRank, immediateSkip);
                }
            }
            finally
            {
                bool applyDeferred = swapSelectReceived;
                Selection deferred = swapSelectSnapshot;
                swapSelectReceived = false;
                swapSelectSnapshot = null;
                Pending = 0;
                revision++;
                if (!stopped)
                {
                    if (applyDeferred)
                    {
                        if (deferred == null) SetRoster(null);
                        else if (Phase == "ChampSelect" && Supported) SetRoster(deferred);
                    }
                    if (!applyDeferred && swapFailed && connection == client &&
                        Phase == "ChampSelect" && Supported)
                    {
                        NotifyChanged();
                        var _ = RefreshSelectAfterSwap(connection, selectRevision);
                    }
                    else if (Phase == "ChampSelect" && Supported)
                    {
                        int before = changedCount;
                        EvaluateWishlist();
                        if (changedCount == before) NotifyChanged();
                    }
                    else
                    {
                        NotifyChanged();
                    }
                }
            }
            return succeeded;
        }

        async Task RefreshSelectAfterSwap(IClient connection, int expectedSelectRevision)
        {
            try
            {
                var session = await connection.Select();
                if (stopped || connection != client || Pending != 0 ||
                    selectRevision != expectedSelectRevision ||
                    Phase != "ChampSelect" || !Supported)
                    return;
                SetRoster(session);
                int before = changedCount;
                EvaluateWishlist();
                if (changedCount == before) NotifyChanged();
            }
            catch (Exception) { }
            finally
            {
                if (!stopped && connection == client && Pending == 0 &&
                    Phase == "ChampSelect" && Supported)
                    EvaluateWishlist();
            }
        }

        internal int PollIntervalMs()
        {
            if (client == null) return 4000;
            if (Phase == "ChampSelect") return 1000;
            if (Phase == "Matchmaking" || Phase == "ReadyCheck") return 1500;
            if (Phase == "InProgress" || Phase == "GameStart" || Phase == "Reconnect") return 10000;
            return 3000;
        }

        public async Task Run()
        {
            lock (stopGate)
            {
                if (stopped) return;
                runActive = true;
            }
            try
            {
                while (!stopped)
                {
                    if (client == null)
                    {
                        if (!await EnsureClient())
                        {
                            if (stopped) break;
                            await SafeDelay(4000, stopToken);
                            continue;
                        }
                    }

                    var eventClient = client as IEventClient;
                    bool canTryWs = eventClient != null &&
                        (lastWsFailureMs == long.MinValue || NowMs() - lastWsFailureMs >= WsRetryIntervalMs());
                    if (canTryWs)
                    {
                        IClientEventStream stream = null;
                        try
                        {
                            stream = await eventClient.OpenEvents(stopToken);
                        }
                        catch (OperationCanceledException)
                        {
                            if (stream != null) stream.Dispose();
                            if (stopped) break;
                            stream = null;
                            lastWsFailureMs = NowMs();
                            SetPollingFallback(true);
                        }
                        catch (Exception)
                        {
                            if (stream != null) stream.Dispose();
                            stream = null;
                            lastWsFailureMs = NowMs();
                            SetPollingFallback(true);
                        }

                        if (stopped)
                        {
                            if (stream != null) stream.Dispose();
                            break;
                        }

                        if (stream != null)
                        {
                            lastWsFailureMs = long.MinValue;
                            SetPollingFallback(false);
                            try
                            {
                                // Pull initial snapshot via HTTP once subscribed without blocking WS consumption,
                                // and discard any stale WS events buffered before the authoritative snapshot.
                                Task<ClientEvent> nextEvent = stream.Next(stopToken);
                                bool streamClosed = false;
                                for (int syncAttempt = 0; syncAttempt < 3 && !stopped && client != null; syncAttempt++)
                                {
                                    int drained = 0;
                                    while (nextEvent.IsCompleted && drained < 64)
                                    {
                                        ClientEvent stale = await nextEvent;
                                        if (stale == null || stopped) { streamClosed = true; break; }
                                        drained++;
                                        nextEvent = stream.Next(stopToken);
                                    }
                                    if (streamClosed || stopped) break;
                                    await Poll(false);
                                    if (stopped || client == null) break;
                                    if (!nextEvent.IsCompleted) break;
                                }
                                if (!streamClosed && !stopped && client != null)
                                    usingEvents = true;
                                while (!streamClosed && !stopped && client != null)
                                {
                                    ClientEvent ev = await nextEvent;
                                    if (ev == null || stopped) break;
                                    HandleEvent(ev);
                                    nextEvent = stream.Next(stopToken);
                                }
                            }
                            catch (OperationCanceledException) { }
                            catch (Exception) { }
                            finally
                            {
                                usingEvents = false;
                                stream.Dispose();
                            }

                            if (stopped) break;
                            lastWsFailureMs = NowMs();
                            if (client == null)
                            {
                                SetPollingFallback(false);
                                await SafeDelay(4000, stopToken);
                                continue;
                            }
                            SetPollingFallback(true);
                            await Poll();
                            if (stopped) break;
                            await SafeDelay(PollIntervalMs(), stopToken);
                            continue;
                        }
                    }

                    await Poll();
                    if (stopped) break;
                    await SafeDelay(PollIntervalMs(), stopToken);
                }
            }
            finally
            {
                bool disposeCts;
                lock (stopGate)
                {
                    runActive = false;
                    disposeCts = stopped && !stopCtsDisposed;
                    if (disposeCts) stopCtsDisposed = true;
                }
                if (disposeCts) stopCts.Dispose();
            }
        }

        public void Dispose()
        {
            bool disposeCts;
            lock (stopGate)
            {
                if (stopped) return;
                stopped = true;
                disposeCts = !runActive && !stopCtsDisposed;
                if (disposeCts) stopCtsDisposed = true;
            }
            ClearReservation(null, false, false);
            CancelAcceptWait(true);
            CancelReturn();
            CancelAutoExit();
            try { stopCts.Cancel(); } catch (Exception) { }
            if (disposeCts) stopCts.Dispose();
            if (client != null) client.Dispose();
        }
    }
}
