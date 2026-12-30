using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;
using HexSwap;

class Tests : Demo
{
    int accepts, swaps, returns;
    bool failReturn;
    TaskCompletionSource<bool> pendingReturn;
    bool unavailable, failAccept, failAccept500, failSwap;
    Func<int, int> swapErrorForHero;
    Action onCheck;
    Action<int> onSwapStart;
    TaskCompletionSource<bool> pending;

    public override Task PlayAgain()
    {
        returns++;
        if (pendingReturn != null) return pendingReturn.Task;
        if (failReturn) throw new ClientError(409);
        // Keep reporting EndOfGame until the client sends a new snapshot.
        return Task.FromResult(true);
    }

    public override Task Accept()
    {
        accepts++;
        if (failAccept) throw new ClientError(409);
        if (failAccept500) throw new ClientError(503);
        return base.Accept();
    }
    public override Task<ReadyCheck> Ready()
    {
        if (onCheck != null) onCheck();
        return base.Ready();
    }
    public override async Task Swap(int id)
    {
        swaps++;
        if (onSwapStart != null) onSwapStart(id);
        if (pending != null) await pending.Task;
        if (swapErrorForHero != null)
        {
            int code = swapErrorForHero(id);
            if (code != 0) throw new ClientError(code);
        }
        if (failSwap) throw new ClientError(500);
        if (unavailable) { Heroes = new[] { 103, 99 }; return; }
        await base.Swap(id);
    }

    static void Assert(bool ok, string label)
    {
        Console.WriteLine((ok ? "PASS " : "FAIL ") + label);
        if (!ok) throw new Exception("FAIL: " + label);
    }

    sealed class FakeSocket : WebSocket
    {
        readonly Queue<Tuple<byte[], WebSocketMessageType, bool>> chunks =
            new Queue<Tuple<byte[], WebSocketMessageType, bool>>();
        WebSocketState state = WebSocketState.Open;
        public bool Aborted, Disposed;

        public void EnqueueText(string text, int chunkSize)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            for (int i = 0; i < bytes.Length; i += chunkSize)
            {
                int len = Math.Min(chunkSize, bytes.Length - i);
                byte[] slice = new byte[len];
                Buffer.BlockCopy(bytes, i, slice, 0, len);
                chunks.Enqueue(Tuple.Create(slice, WebSocketMessageType.Text, i + len >= bytes.Length));
            }
        }
        public void EnqueueClose()
        {
            chunks.Enqueue(Tuple.Create(new byte[0], WebSocketMessageType.Close, true));
        }

        public override WebSocketCloseStatus? CloseStatus { get { return null; } }
        public override string CloseStatusDescription { get { return null; } }
        public override WebSocketState State { get { return state; } }
        public override string SubProtocol { get { return null; } }
        public override void Abort() { Aborted = true; state = WebSocketState.Aborted; }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.Closed;
            return Task.FromResult(0);
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string statusDescription, CancellationToken cancellationToken)
        {
            state = WebSocketState.Closed;
            return Task.FromResult(0);
        }
        public override void Dispose() { Disposed = true; }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (chunks.Count == 0)
            {
                state = WebSocketState.CloseReceived;
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }
            var item = chunks.Dequeue();
            if (item.Item2 == WebSocketMessageType.Close)
            {
                state = WebSocketState.CloseReceived;
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }
            Buffer.BlockCopy(item.Item1, 0, buffer.Array, buffer.Offset, item.Item1.Length);
            return Task.FromResult(new WebSocketReceiveResult(item.Item1.Length, item.Item2, item.Item3));
        }
        public int SendCount;
        public int HangSendOnCall = -1;
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            SendCount++;
            if (HangSendOnCall == SendCount)
                return Task.Delay(Timeout.Infinite, cancellationToken);
            return Task.FromResult(0);
        }
    }

    sealed class FakeEventStream : IClientEventStream
    {
        readonly object gate = new object();
        readonly Queue<TaskCompletionSource<ClientEvent>> waiters = new Queue<TaskCompletionSource<ClientEvent>>();
        readonly Queue<ClientEvent> buffered = new Queue<ClientEvent>();
        bool closed;
        Exception error;
        public bool Disposed;

        public void Push(ClientEvent ev)
        {
            TaskCompletionSource<ClientEvent> waiter = null;
            lock (gate)
            {
                if (waiters.Count > 0) waiter = waiters.Dequeue();
                else buffered.Enqueue(ev);
            }
            if (waiter != null) waiter.TrySetResult(ev);
        }
        public void Close()
        {
            List<TaskCompletionSource<ClientEvent>> pending = null;
            lock (gate)
            {
                closed = true;
                if (waiters.Count > 0)
                {
                    pending = new List<TaskCompletionSource<ClientEvent>>(waiters);
                    waiters.Clear();
                }
            }
            if (pending != null)
                foreach (var w in pending) w.TrySetResult(null);
        }
        public void Fail(Exception ex)
        {
            List<TaskCompletionSource<ClientEvent>> pending = null;
            lock (gate)
            {
                error = ex;
                if (waiters.Count > 0)
                {
                    pending = new List<TaskCompletionSource<ClientEvent>>(waiters);
                    waiters.Clear();
                }
            }
            if (pending != null)
                foreach (var w in pending) w.TrySetException(ex);
        }
        public Task<ClientEvent> Next(CancellationToken token)
        {
            TaskCompletionSource<ClientEvent> tcs;
            lock (gate)
            {
                if (error != null)
                {
                    var ex = error; error = null;
                    var failed = new TaskCompletionSource<ClientEvent>();
                    failed.SetException(ex);
                    return failed.Task;
                }
                if (buffered.Count > 0) return Task.FromResult(buffered.Dequeue());
                if (closed) return Task.FromResult<ClientEvent>(null);
                tcs = new TaskCompletionSource<ClientEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
                waiters.Enqueue(tcs);
            }
            token.Register(() => tcs.TrySetCanceled());
            return tcs.Task;
        }
        public void Dispose()
        {
            Disposed = true;
            Close();
        }
    }

    sealed class EventDemoClient : Demo, IEventClient
    {
        public int FlowGets, SelectGets, OpenCalls;
        public bool FailOpen;
        public FakeEventStream Stream;

        public override Task<Flow> GameFlow()
        {
            FlowGets++;
            return base.GameFlow();
        }
        public override Task<Selection> Select()
        {
            SelectGets++;
            return base.Select();
        }
        public Task<IClientEventStream> OpenEvents(CancellationToken token)
        {
            OpenCalls++;
            if (FailOpen) throw new IOException("WS handshake failed");
            Stream = new FakeEventStream();
            return Task.FromResult<IClientEventStream>(Stream);
        }
    }

    static void TestLaunchCommand()
    {
        const string exe = @"D:\Program Files (x86)\WeGame\wegame.exe";
        Assert(GameLauncher.ParseWeGamePath(exe) == exe &&
            GameLauncher.ParseWeGamePath("\"" + exe + "\",0") == exe &&
            GameLauncher.ParseWeGamePath("\"" + exe + "\" \"%1\"") == exe,
            "recognize installed WeGame paths and drop icon index or URL placeholder");
        Assert(GameLauncher.ParseWeGamePath("wegame.exe") == null &&
            GameLauncher.ParseWeGamePath(exe + " --other") == null &&
            GameLauncher.ParseWeGamePath(@"C:\Other\notwegame.exe") == null &&
            GameLauncher.BuildStartInfo(null, null) == null, "reject unknown executables and registry arguments");
        Assert(GameLauncher.NormalizeInstallRoot(@"C:\") == @"C:\" &&
            GameLauncher.NormalizeInstallRoot(@"C:\\\") == @"C:\" &&
            GameLauncher.NormalizeInstallRoot(@"D:\Games\LOL\") == @"D:\Games\LOL" &&
            GameLauncher.NormalizeInstallRoot(@"relative\path") == null,
            "NormalizeInstallRoot preserves drive root backslash without creating drive-relative paths");
        string root = Path.Combine(Path.GetTempPath(), "英雄联盟 (26) " + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(root, "LeagueClient");
        string stub = Path.Combine(folder, "LeagueClient.exe");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(stub, new byte[0]);
            var info = GameLauncher.BuildStartInfo(exe, root + "\\");
            Assert(info.FileName == exe && info.WorkingDirectory == Path.GetDirectoryName(exe) &&
                info.Arguments == "--StartFor=26 --AddPath=\"" + root + "\" --AutoLaunch=1",
                "request automatic League launch with a quoted Chinese install directory");
            Assert(GameLauncher.BuildStartInfo(exe, null).Arguments == "--StartFor=26 --AutoLaunch=1" &&
                GameLauncher.BuildStartInfo(exe, root + "\" --GameName=other").Arguments == "--StartFor=26 --AutoLaunch=1",
                "missing or invalid install hint leaves game discovery to WeGame");
        }
        finally
        {
            File.Delete(stub);
            Directory.Delete(folder);
            Directory.Delete(root);
        }
    }

    static async Task TestTlsScope()
    {
        var allowed = (HttpWebRequest)WebRequest.Create("https://127.0.0.1:41234/");
        var wrongPort = (HttpWebRequest)WebRequest.Create("https://127.0.0.1:41235/");
        var wrongHost = (HttpWebRequest)WebRequest.Create("https://localhost:41234/");
        var external = (HttpWebRequest)WebRequest.Create("https://example.com:443/");

        var before = ServicePointManager.ServerCertificateValidationCallback;
        using (new LoopbackTlsScope(41234))
        {
            Assert(LoopbackTlsScope.Validate(allowed, null, null, SslPolicyErrors.RemoteCertificateChainErrors),
                "TLS scope allows exact 127.0.0.1:<port>");
            Assert(!LoopbackTlsScope.Validate(wrongPort, null, null, SslPolicyErrors.RemoteCertificateChainErrors),
                "TLS scope rejects other loopback port");
            Assert(!LoopbackTlsScope.Validate(wrongHost, null, null, SslPolicyErrors.RemoteCertificateChainErrors),
                "TLS scope rejects non-127.0.0.1 host");
            Assert(!LoopbackTlsScope.Validate(external, null, null, SslPolicyErrors.RemoteCertificateChainErrors),
                "TLS scope rejects external host");
            Assert(LoopbackTlsScope.Validate(external, null, null, SslPolicyErrors.None),
                "TLS scope still allows valid certs");
        }
        Assert(!LoopbackTlsScope.Validate(allowed, null, null, SslPolicyErrors.RemoteCertificateChainErrors),
            "TLS scope revoked after dispose");
        Assert(ServicePointManager.ServerCertificateValidationCallback == before,
            "TLS scope restores previous callback");
        await Task.FromResult(0);
    }

    static async Task TestWampFragmentationAndParsing()
    {
        var sock = new FakeSocket();
        // Ignored opcode + ignored sub-URI + fragmented ChampSelect + fragmented Flow + Delete Ready + Close
        sock.EnqueueText("[0,\"welcome\"]", 5);
        sock.EnqueueText("[8,\"OnJsonApiEvent_lol-champ-select_v1_session\",{\"uri\":\"/lol-champ-select/v1/session/timer\",\"eventType\":\"Update\",\"data\":{\"adjustedTimeLeftInPhase\":10000}}]", 17);
        sock.EnqueueText("[8,\"OnJsonApiEvent_lol-champ-select_v1_session\",{\"uri\":\"/lol-champ-select/v1/session\",\"eventType\":\"Update\",\"data\":{\"localPlayerCellId\":1,\"benchEnabled\":true,\"myTeam\":[{\"cellId\":1,\"championId\":103}]," +
            "\"actions\":[[{\"actorCellId\":1,\"type\":\"pick\",\"completed\":false,\"isAllyAction\":true}]]," +
            "\"benchChampions\":[{\"championId\":81},{\"championId\":222}]}}]", 13);
        sock.EnqueueText("[8,\"OnJsonApiEvent_lol-gameflow_v1_session\",{\"uri\":\"/lol-gameflow/v1/session\",\"eventType\":\"Update\",\"data\":{\"phase\":\"InProgress\",\"gameData\":{\"queue\":{\"id\":2400}}}}]", 11);
        sock.EnqueueText("[8,\"OnJsonApiEvent_lol-matchmaking_v1_ready-check\",{\"uri\":\"/lol-matchmaking/v1/ready-check\",\"eventType\":\"Delete\",\"data\":null}]", 19);
        sock.EnqueueClose();

        using (var stream = new LcuEventStream(sock))
        {
            var e1 = await stream.Next(CancellationToken.None);
            Assert(e1 != null && e1.Kind == EventKind.Select && !e1.Deleted &&
                e1.Select != null && e1.Select.benchChampions.Length == 2,
                "WAMP fragmented Select assembled and sub-URI ignored");
            var pick = e1.Select.actions.Single().Single();
            Assert(pick.actorCellId == 1 && pick.type == "pick" && pick.completed == false && pick.isAllyAction == true,
                "fragmented champ select events preserve pick confirmation state");
            var e2 = await stream.Next(CancellationToken.None);
            Assert(e2 != null && e2.Kind == EventKind.Flow && e2.Flow.phase == "InProgress" && e2.Flow.QueueId() == 2400,
                "WAMP fragmented Flow assembled");
            var e3 = await stream.Next(CancellationToken.None);
            Assert(e3 != null && e3.Kind == EventKind.Ready && e3.Deleted && e3.Ready == null,
                "WAMP Delete event handled");
            var e4 = await stream.Next(CancellationToken.None);
            Assert(e4 == null, "WAMP Close returns null");
        }
        Assert(sock.Disposed && sock.Aborted, "LcuEventStream disposes underlying socket");
    }

    static async Task TestWebSocketEventDrivenAndDegradation()
    {
        var evClient = new EventDemoClient();
        evClient.Session = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options { AutoAccept = false };
        long fakeNow = 1000;
        var pollDelays = new List<int>();
        TaskCompletionSource<bool> activeDelayGate = null;

        using (var app = new Engine(() => evClient, prefs))
        {
            app.NowMs = () => fakeNow;
            app.WsRetryMs = 5000;
            app.DelayAsync = async (ms, ct) => {
                pollDelays.Add(ms);
                fakeNow += ms;
                var gate = new TaskCompletionSource<bool>();
                activeDelayGate = gate;
                using (ct.Register(() => gate.TrySetCanceled()))
                    await gate.Task;
            };

            var runTask = app.Run();
            // Wait briefly for initial snapshot + WS listen
            for (int i = 0; i < 40 && !app.UsingEvents; i++) await Task.Delay(10);
            Assert(app.UsingEvents && evClient.OpenCalls == 1 && evClient.FlowGets == 1 && evClient.SelectGets == 0,
                "WS connected and fetched single initial snapshot");

            // Push ChampSelect via WS (even Select slightly before Flow!)
            evClient.Stream.Push(new ClientEvent {
                Kind = EventKind.Select,
                Select = new Selection {
                    localPlayerCellId = 2, benchEnabled = true,
                    myTeam = new[] { new Champion { cellId = 2, championId = 103 } },
                    benchChampions = new[] { new Champion { championId = 81 } }
                }
            });
            evClient.Stream.Push(new ClientEvent {
                Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } }
            });
            for (int i = 0; i < 40 && app.Current != 103; i++) await Task.Delay(10);
            Assert(app.Phase == "ChampSelect" && app.Current == 103 && app.Bench.Length == 1 && app.Bench[0] == 81,
                "WS drove ChampSelect state (including early Select event)");

            // Transition to InProgress via WS
            evClient.Stream.Push(new ClientEvent {
                Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = 2400 } } }
            });
            for (int i = 0; i < 40 && app.Phase != "InProgress"; i++) await Task.Delay(10);
            Assert(app.Phase == "InProgress" && app.Current == 0 && app.Bench.Length == 0,
                "WS drove InProgress state and cleared roster");
            Assert(evClient.FlowGets == 1 && evClient.SelectGets == 0,
                "0 HTTP polling while WS is online in ChampSelect and InProgress");

            // Simulate WS drop + handshake failure -> graceful degradation to long-interval polling
            evClient.Session = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
            evClient.FailOpen = true;
            var oldStream = evClient.Stream;
            oldStream.Fail(new IOException("WS dropped"));
            for (int i = 0; i < 40 && pollDelays.Count < 1; i++) await Task.Delay(10);
            Assert(!app.UsingEvents && oldStream.Disposed && pollDelays[0] == 10000,
                "WS disconnect degrades to 10s polling in InProgress");

            // Allow WS reconnect on next cycle after backoff elapsed
            evClient.FailOpen = false;
            activeDelayGate.TrySetResult(true);
            for (int i = 0; i < 40 && !app.UsingEvents; i++) await Task.Delay(10);
            Assert(app.UsingEvents && evClient.OpenCalls == 2,
                "WS automatically reconnects after retry backoff");

            app.Dispose();
            await runTask;
        }
    }

    static async Task TestClickAfterInitialPhaseChange()
    {
        var client = new Tests { Heroes = new[] { 103, 81, 222 } };
        client.Session.phase = "Lobby";
        var prefs = new Options { DelaySwap = true, DelayMinMs = 160, DelayMaxMs = 160 };
        var gate = new TaskCompletionSource<bool>();
        long now = 0;
        int waitMs = 0;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { waitMs = ms; return gate.Task; };
            await app.Poll();
            client.Session.phase = "ChampSelect";
            app.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = client.Session });

            var roster = await client.Select();
            var json = new JavaScriptSerializer();
            Action<string> update = phase => {
                var data = new {
                    roster.localPlayerCellId, roster.myTeam, roster.benchEnabled, roster.benchChampions,
                    timer = new { phase }
                };
                app.HandleEvent(LcuEventStream.ParseWampEvent(json.Serialize(new object[] {
                    8, "OnJsonApiEvent_lol-champ-select_v1_session",
                    new { uri = "/lol-champ-select/v1/session", eventType = "Update", data }
                })));
            };

            // All five allies already have champions. Only the session phase changes.
            update("BAN_PICK");
            Assert(app.WaitingForInitialPicks && app.Current == 103 && app.Bench.Contains(81),
                "a complete ally roster in BAN_PICK is reservable but cannot begin the shared cooldown");
            now = 1235;
            update("FINALIZATION");
            now += 787;
            update("FINALIZATION");
            now = 1235 + 1786;
            var swap = app.Swap(81);
            Assert(client.swaps == 0 && app.Reserved == 81 && waitMs == 1214 + 160,
                "click 1786ms into finalization still waits 1214ms plus offset when allies finished 1235ms earlier");
            now += waitMs;
            gate.SetResult(true);
            Assert(await swap && client.swaps == 1 && app.Current == 81,
                "delayed initial click swaps once after finalization cooldown");

            // A later selection can stay in BAN_PICK for more than the entire cooldown.
            app.HandleEvent(new ClientEvent { Kind = EventKind.Select, Deleted = true });
            client.Heroes = new[] { 103, 81, 222 };
            waitMs = 0;
            update("BAN_PICK");
            now += 6614;
            var early = app.Swap(81);
            Assert(app.Reserved == 81 && client.swaps == 1 && waitMs == 0,
                "a long BAN_PICK never makes an initial hero ready");
            app.CancelReservation();
            Assert(!await early, "can cancel while waiting for finalization");
            update("FINALIZATION");
            now += 3000;
            Assert(await app.Swap(222) && client.swaps == 2 && waitMs == 0,
                "a fresh click exactly 3s after finalization skips the extra delay");
        }
    }

    async Task TestInitialPicks()
    {
        var prefs = new Options { DelaySwap = true, DelayMinMs = 0, DelayMaxMs = 0 };
        long now = 0;
        var waits = new List<int>();
        var gate = new TaskCompletionSource<bool>();
        Heroes = new[] { 103, 81, 222, 99, 22, 64 };
        swaps = 0; unavailable = false; failSwap = false; pending = null;
        Session = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        using (var app = new Engine(() => this, prefs))
        {
            app.NowMs = () => now;
            var errors = new List<string>();
            app.Log = (msg, error) => { if (error) errors.Add(msg); };
            app.DelayAsync = (ms, ct) => { waits.Add(ms); return gate.Task; };
            await app.Poll();
            Session.phase = "ChampSelect";
            app.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = Session });
            var roster = new Selection {
                localPlayerCellId = 0, benchEnabled = true,
                timer = new SelectionTimer { phase = "FINALIZATION" },
                myTeam = new[] { 103, 157, 45, 0, 0 }.Select((id, cell) =>
                    new Champion { cellId = cell, championId = id }).ToArray()
            };
            Action<int> update = count => {
                roster.benchChampions = Heroes.Skip(1).Take(count).Select(id => new Champion { championId = id }).ToArray();
                app.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = roster });
            };
            var team = roster.myTeam;
            roster.myTeam = team.Take(3).ToArray();
            update(3);
            Assert(app.WaitingForInitialPicks, "partial roster of three selected champions cannot start cooldown");
            roster.myTeam = team;
            update(3);
            var early = app.Swap(81);
            Assert(app.Reserved == 81 && swaps == 0 && waits.Count == 0,
                "even with 0ms extra, initial reservation waits for all teammates before starting timer");
            now += 4500;
            roster.myTeam[3].championId = 51;
            update(4);
            Assert(!early.IsCompleted && waits.Count == 0 && swaps == 0, "one teammate still choosing after 4.5s");
            app.CancelReservation();
            Assert(!await early, "cancel while waiting for picks");
            var removed = app.Swap(22);
            now += 312;
            update(3);
            Assert(!await removed && swaps == 0, "removing a target cancels an early reservation");
            Assert(errors.Count == 1 && !errors[0].Contains("ms") && errors[0].Contains("初选"),
                "initial picks do not count as swap delay and manual cancellation is not a miss");
            prefs.DelayMinMs = prefs.DelayMaxMs = 175;
            var reservation = app.Swap(81);
            now += 2000;
            roster.myTeam[4].championId = 55;
            var lastPick = new SelectAction { actorCellId = 4, type = "pick", completed = false };
            roster.actions = new[] { new[] {
                lastPick,
                new SelectAction { actorCellId = 6, type = "pick", completed = false },
                new SelectAction { actorCellId = 3, type = "ban", completed = false }
            } };
            update(4);
            Assert(app.WaitingForInitialPicks && waits.Count == 0 && swaps == 0,
                "a visible champion with an unconfirmed ally pick does not start the timer");
            now += 1000;
            lastPick.completed = true;
            update(5);
            for (int i = 0; i < 100 && waits.Count == 0; i++) await Task.Delay(5);
            Assert(app.Bench.All(id => app.CooldownRemainingMs(id) == 3000) &&
                waits.Single() == 3175 && swaps == 0, "complete finalization snapshot starts shared 3s cooldown plus one configured delay");
            now += 800;
            update(5);
            Assert(app.Bench.All(id => app.CooldownRemainingMs(id) == 2200) && waits.Count == 1,
                "repeated snapshots do not restart initial cooldown");
            now += 2375;
            gate.SetResult(true);
            Assert(await reservation && swaps == 1 && app.Current == 81, "early reservation submits once after shared cooldown");
        }
    }

    async Task TestBenchCooldownReservationAndThrottle()
    {
        var prefs = new Options { AutoAccept = false, DelaySwap = true };
        long fakeNow = 10000;
        int lastRandMin = 0, lastRandMax = 0, forcedJitter = 165;
        var recordedDelays = new List<int>();
        TaskCompletionSource<bool> delayGate = null;
        var logs = new List<string>();

        Heroes = new[] { 103, 81 };
        Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        swaps = 0; unavailable = false; failSwap = false; pending = null;

        using (var app = new Engine(() => this, prefs))
        {
            app.NowMs = () => fakeNow;
            app.NextRandom = (min, max) => { lastRandMin = min; lastRandMax = max; return forcedJitter; };
            app.DelayAsync = async (ms, ct) => {
                recordedDelays.Add(ms);
                if (delayGate != null)
                {
                    var g = delayGate;
                    using (ct.Register(() => g.TrySetCanceled()))
                        await g.Task;
                }
                fakeNow += ms;
            };
            app.Log = (msg, err) => logs.Add(msg);

            // 1. First snapshot already has a complete team. Start a full shared cooldown.
            await app.Poll();
            Assert(app.CooldownRemainingMs(81) == 3000, "initial bench hero has 3000ms cooldown");
            delayGate = new TaskCompletionSource<bool>();
            var initialSwap = app.Swap(81);
            Assert(!initialSwap.IsCompleted && app.Reserved == 81 && swaps == 0,
                "delay mode reserves an initial bench hero before sending a request");
            Assert(recordedDelays.Single() == 3000 + forcedJitter, "initial bench uses cooldown plus configured delay");
            delayGate.SetResult(true);
            Assert(await initialSwap && app.Current == 81 && app.Bench[0] == 103 && swaps == 1,
                "initial bench hero swaps once after delay");
            delayGate = null;

            // 2. Hero 103 was our previous Current -> 0ms cooldown!
            Assert(app.CooldownRemainingMs(103) == 0, "hero just swapped away by self has 0ms cooldown");

            // 3. 1000ms client throttle after successful swap
            fakeNow += 999;
            Assert(app.SwapWaitMs == 1 && !await app.Swap(103) && swaps == 1,
                "swap throttled at 999ms after previous swap");
            fakeNow += 1;
            recordedDelays.Clear();
            Assert(app.SwapWaitMs == 0 && await app.Swap(103) && app.Current == 103 && swaps == 2,
                "self-dropped hero swaps after throttle passes");
            Assert(recordedDelays.Count == 0, "self-dropped hero with no cooldown swaps immediately");

            // 4. 1000ms client throttle after FAILED swap
            fakeNow += 1000;
            failSwap = true;
            Assert(!await app.Swap(81) && swaps == 3, "failed swap returns false");
            failSwap = false;
            fakeNow += 500;
            Assert(app.SwapWaitMs == 500 && !await app.Swap(81) && swaps == 3, "swap throttled at 500ms after failed swap");
            fakeNow += 500; // now 1000ms since failure

            // 5. Teammate adds new heroes 222 and 99 -> 3000ms cooldown
            Heroes = new[] { 103, 81, 222, 99 };
            await app.Poll();
            Assert(app.CooldownRemainingMs(222) == 3000 && app.CooldownRemainingMs(99) == 3000,
                "teammate-added bench heroes start 3000ms cooldown");
            Assert(app.CooldownRemainingMs(81) == 0, "existing hero remains ready");

            // 6. Clicking cooling-down hero in DelaySwap=true reserves (does NOT swap immediately)
            fakeNow += 400; // 2600ms remaining
            recordedDelays.Clear();
            delayGate = new TaskCompletionSource<bool>();
            var reserve222 = app.Swap(222);
            Assert(app.Reserved == 222 && swaps == 3, "cooling-down hero enters reserved state without immediate POST");
            Assert(lastRandMin == 120 && lastRandMax == 200 && recordedDelays[0] == 2600 + forcedJitter,
                "reservation waits remaining cooldown + random [120, 200]ms");

            // 7. Clicking same reserved hero cancels reservation
            Assert(!await app.Swap(222) && app.Reserved == 0, "clicking same hero cancels reservation");
            Assert(!await reserve222 && swaps == 3, "cancelled reservation does not execute swap");

            // 8. Switching reservation target to another hero (99)
            recordedDelays.Clear();
            delayGate = new TaskCompletionSource<bool>();
            var firstRes = app.Swap(222);
            Assert(app.Reserved == 222, "re-reserved 222");
            var gateFor99 = new TaskCompletionSource<bool>();
            delayGate = gateFor99;
            var secondRes = app.Swap(99);
            Assert(app.Reserved == 99 && !await firstRes, "switching reservation cancels previous target");

            // 9. Let 99's reservation expire -> executes swap cleanly
            gateFor99.SetResult(true);
            Assert(await secondRes && app.Current == 99 && app.Reserved == 0 && swaps == 4,
                "reservation fires single swap after 3000 + [120,200]ms");

            // 10. Hero taken by teammate during wait auto-cancels reservation
            fakeNow += 1000;
            Heroes = new[] { 99, 81, 222, 157 };
            await app.Poll();
            Assert(app.CooldownRemainingMs(157) == 3000, "new hero 157 starts 3000ms cooldown");
            delayGate = new TaskCompletionSource<bool>();
            var res157 = app.Swap(157);
            Assert(app.Reserved == 157, "reserved 157");
            fakeNow += 3042;
            Heroes = new[] { 99, 81, 222 }; // teammate took 157
            await app.Poll();
            Assert(app.Reserved == 0 && !await res157 && swaps == 4,
                "reservation auto-cancels when hero leaves bench");
            Assert(logs.Last().Contains("#157") && !logs.Last().Contains("3042ms") &&
                logs.Last().Contains("未发送") && logs.Last().Contains("冷却后 42ms"),
                "missed reservation reports elapsed time: " + logs.Last());

            // 11. Leaving ChampSelect clears cooldown records and cancels active reservation
            Heroes = new[] { 99, 81, 222, 51 };
            await app.Poll();
            delayGate = new TaskCompletionSource<bool>();
            var res51 = app.Swap(51);
            Assert(app.Reserved == 51, "reserved 51");
            fakeNow += 120;
            Session.phase = "Lobby";
            await app.Poll();
            Assert(app.Reserved == 0 && !await res51 && app.CooldownRemainingMs(51) == 0,
                "leaving ChampSelect cancels reservation and clears bench cooldown tracking");
            Assert(logs.Last().Contains("预约中止") && !logs.Last().Contains("ms"),
                "ending champ select during cooldown reports an interruption without wait time");

            // 12. Custom DelayMinMs/DelayMaxMs, equal fixed offset, 0ms, and live normalization
            Session.phase = "ChampSelect";
            Heroes = new[] { 103, 81 };
            await app.Poll();
            Heroes = new[] { 103, 81, 64, 55, 45 };
            await app.Poll();
            Assert(app.CooldownRemainingMs(64) == 3000, "hero 64 tracked at 3000ms cooldown");

            // Custom range [80, 320]
            prefs.DelayMinMs = 80; prefs.DelayMaxMs = 320;
            forcedJitter = 275;
            recordedDelays.Clear();
            delayGate = new TaskCompletionSource<bool>();
            var customRes = app.Swap(64);
            Assert(app.Reserved == 64 && lastRandMin == 80 && lastRandMax == 320 && recordedDelays[0] == 3000 + 275,
                "custom DelayMinMs/DelayMaxMs range applied to reservation");
            Assert(!await app.Swap(64) && !await customRes, "custom reservation cancelled cleanly");

            // Equal min == max -> fixed offset (ignores RNG)
            prefs.DelayMinMs = 150; prefs.DelayMaxMs = 150;
            lastRandMin = -1; lastRandMax = -1;
            recordedDelays.Clear();
            delayGate = new TaskCompletionSource<bool>();
            var fixedRes = app.Swap(55);
            Assert(app.Reserved == 55 && lastRandMin == -1 && recordedDelays[0] == 3000 + 150,
                "equal DelayMinMs==DelayMaxMs triggers at fixed offset");
            Assert(!await app.Swap(55) && !await fixedRes, "fixed reservation cancelled cleanly");

            // Unsorted + out-of-range values normalized live (1500, -20) -> [0, 1000]
            prefs.DelayMinMs = 1500; prefs.DelayMaxMs = -20;
            forcedJitter = 420;
            recordedDelays.Clear();
            delayGate = new TaskCompletionSource<bool>();
            var normRes = app.Swap(45);
            Assert(prefs.DelayMinMs == 0 && prefs.DelayMaxMs == 1000 &&
                lastRandMin == 0 && lastRandMax == 1000 && recordedDelays[0] == 3000 + 420,
                "unsorted/out-of-range delay bounds clamped and normalized live");
            Assert(!await app.Swap(45) && !await normRes, "normalized reservation cancelled cleanly");

            // 13. DelaySwap = false (Immediate Mode) swaps newly added hero immediately (still honoring 1000ms throttle)
            prefs.DelayMinMs = 120; prefs.DelayMaxMs = 200;
            prefs.DelaySwap = false;
            delayGate = null;
            Assert(await app.Swap(64) && app.Current == 64 && swaps == 5,
                "DelaySwap=false swaps newly added hero immediately");
            // Verify 1000ms throttle still enforced in immediate mode
            fakeNow += 400;
            Assert(!await app.Swap(81) && swaps == 5, "1000ms throttle enforced in immediate mode");

            // Ready clicks skip the extra delay even when a fixed offset is configured.
            fakeNow += 5000;
            prefs.DelaySwap = true;
            prefs.DelayMinMs = prefs.DelayMaxMs = 800;
            recordedDelays.Clear();
            Assert(await app.Swap(55) && app.Reserved == 0 && swaps == 6 && recordedDelays.Count == 0,
                "hero on bench longer than 3s skips configured 800ms delay");

            Heroes = Heroes.Concat(new[] { 22 }).ToArray();
            await app.Poll();
            fakeNow += 2999;
            delayGate = new TaskCompletionSource<bool>();
            var almostReady = app.Swap(22);
            Assert(app.Reserved == 22 && swaps == 6 && recordedDelays.Single() == 801,
                "at 2999ms a click still waits 1ms plus the configured delay");
            app.CancelReservation();
            Assert(!await almostReady && swaps == 6, "can cancel a reservation just before expiry");
            fakeNow += 1;
            delayGate = null;
            recordedDelays.Clear();
            Assert(await app.Swap(22) && swaps == 7 && app.Reserved == 0 && recordedDelays.Count == 0,
                "at exactly 3000ms a new click swaps immediately");

            prefs.DelayMinMs = prefs.DelayMaxMs = 0;
            fakeNow += 1000;
            Assert(await app.Swap(55) && swaps == 8 && recordedDelays.Count == 0,
                "zero delay does not wait on a ready hero");
            Heroes = Heroes.Concat(new[] { 412 }).ToArray();
            await app.Poll();
            Assert(await app.Swap(412) && swaps == 9 && recordedDelays.Single() == 3000,
                "zero extra delay preserves remaining cooldown");
        }
    }

    static async Task TestEarlySwapTiming()
    {
        var client = new Tests { pending = new TaskCompletionSource<bool>() };
        var prefs = new Options { DelayMinMs = 70, DelayMaxMs = 180 };
        var logs = new List<string>();
        long now = 0;
        using (var engine = new Engine(() => client, prefs))
        {
            engine.NowMs = () => now;
            engine.Log = (text, error) => logs.Add(text);
            engine.NextRandom = (min, max) => 120;
            engine.DelayAsync = (ms, ct) => { now += ms + 4; return Task.FromResult(0); };
            await engine.Poll();
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Deleted = true });
            var roster = await client.Select();
            roster.timer.phase = "BAN_PICK";
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = roster });
            var swap = engine.Swap(81);
            Assert(engine.ReservedDelayMs==120, "delay is available as soon as the initial pick is reserved");
            prefs.DelayMinMs=10;
            prefs.DelayMaxMs=20;
            now += 1150;
            roster.timer.phase = "FINALIZATION";
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = roster });
            for (int i = 0; i < 100 && client.swaps == 0; i++) await Task.Delay(5);
            Assert(client.swaps == 1 && now == 4274 && !engine.ReservedDelayMs.HasValue,
                "editing settings preserves the original plan and clears it when sent");
            now += 97;
            client.pending.SetResult(true);
            Assert(await swap && logs.Last() == "已换到#81 · 实际延迟 124ms",
                "4371ms from click must exclude picks, cooldown and confirmation from delay: " + logs.Last());
            Assert(logs.Any(x => x.Contains("计划延迟 120ms")) && !logs.Any(x => x.Contains("3120ms") || x.Contains("4371ms")),
                "plan shows only the sampled delay");
        }
    }

    static async Task TestSwapTiming()
    {
        var client = new Tests { failSwap = true };
        var prefs = new Options { DelayMinMs = 150, DelayMaxMs = 150 };
        long now = 100;
        var errors = new List<string>();
        using (var engine = new Engine(() => client, prefs))
        {
            engine.NowMs = () => now;
            engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            engine.Log = (text, error) => { if (error) errors.Add(text); };
            await engine.Poll();
            now += 400;
            client.pending = new TaskCompletionSource<bool>();
            var swap = engine.Swap(81);
            now += 38;
            client.pending.SetResult(true);
            Assert(!await swap && errors.Count == 1 && errors[0] == "请求失败 · HTTP 500 · 实际延迟 150ms · #81",
                "mid-cooldown click excludes the remaining cooldown even on rejection: " + errors.LastOrDefault());

            now += 1000;
            client.failSwap = false;
            client.unavailable = true;
            client.pending = new TaskCompletionSource<bool>();
            swap = engine.Swap(81);
            now += 71;
            client.pending.SetResult(true);
            Assert(!await swap && errors.Count == 2 && errors[1] == "未确认换到#81 · 请查看客户端",
                "immediate swap reports the outcome without timing: " + errors.LastOrDefault());
        }
    }

    async Task TestAutoAcceptHumanDelayAndRevalidation()
    {
        var prefs = new Options { AutoAccept = true };
        long fakeNow = 0;
        int randMin = 0, randMax = 0, delayRecorded = 0;
        Action duringDelay = null;

        Session = new Flow { phase = "ReadyCheck", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        Check = new ReadyCheck { state = "InProgress", playerResponse = "None" };
        accepts = 0; failAccept = false; failAccept500 = false; onCheck = null;

        using (var app = new Engine(() => this, prefs))
        {
            app.NowMs = () => fakeNow;
            app.NextRandom = (min, max) => { randMin = min; randMax = max; return 1950; };
            app.DelayAsync = (ms, ct) => {
                delayRecorded = ms;
                fakeNow += ms;
                if (duringDelay != null) duringDelay();
                return Task.FromResult(0);
            };

            // Toggle disabled during the random 1200-2800ms delay -> aborted
            duringDelay = () => prefs.AutoAccept = false;
            await app.Poll();
            Assert(randMin == 1200 && randMax == 2800 && delayRecorded == 1950 && accepts == 0,
                "auto-accept waits 1200~2800ms and aborts if toggle disabled during delay");

            // ReadyCheck state changed during delay -> aborted
            prefs.AutoAccept = true;
            duringDelay = () => Check.state = "Completed";
            await app.Poll();
            Assert(accepts == 0, "auto-accept aborts if ReadyCheck ends during delay");

            // Player responded manually during delay -> aborted
            Check.state = "InProgress";
            duringDelay = () => Check.playerResponse = "Declined";
            await app.Poll();
            Assert(accepts == 0, "auto-accept aborts if player responds during delay");

            // Phase changed during delay -> aborted
            Check.playerResponse = "None";
            duringDelay = () => Session.phase = "Matchmaking";
            await app.Poll();
            Assert(accepts == 0, "auto-accept aborts if phase leaves ReadyCheck during delay");

            // Still valid after delay -> accepts once
            Session.phase = "ReadyCheck";
            duringDelay = null;
            await app.Poll();
            Assert(accepts == 1, "auto-accept succeeds after human-like delay");

            // 5xx retry backoff 1200ms and attempts cap at 2
            Session.phase = "Matchmaking"; await app.Poll();
            Session.phase = "ReadyCheck"; failAccept500 = true;
            await app.Poll();
            Assert(accepts == 2, "5xx first attempt recorded");
            // Within 1200ms backoff -> no retry yet
            fakeNow += 800;
            await app.Poll();
            Assert(accepts == 2, "5xx respects 1200ms backoff");
            // After 1200ms -> 2nd attempt
            fakeNow += 500;
            await app.Poll();
            Assert(accepts == 3, "5xx retries after 1200ms backoff");
            // Attempts reached 2 -> no 3rd attempt even after backoff
            fakeNow += 2000;
            await app.Poll();
            Assert(accepts == 3, "5xx stops at attempts == 2");
        }
    }

    static async Task TestLiveAcceptToggle()
    {
        var client=new Tests();
        client.Session.phase="ReadyCheck";
        var prefs=new Options { AutoAccept=false };
        using (var app=new Engine(()=>client,prefs))
        {
            await app.Poll();
            var first=new TaskCompletionSource<bool>();
            app.DelayAsync=(ms,ct)=>first.Task;
            prefs.AutoAccept=true;
            var canceled=app.UpdateAutoAccept();
            prefs.AutoAccept=false;
            await app.UpdateAutoAccept();
            Assert(!app.Accepting && client.accepts==0, "disabling cancels an active ready check");
            var second=new TaskCompletionSource<bool>();
            app.DelayAsync=(ms,ct)=>second.Task;
            prefs.AutoAccept=true;
            var active=app.UpdateAutoAccept();
            first.SetResult(true);
            await canceled;
            Assert(app.Accepting && client.accepts==0, "stale wait cannot cancel a newly enabled check");
            second.SetResult(true);
            await active;
            await app.UpdateAutoAccept();
            Assert(app.Accepted && client.accepts==1, "re-enabling accepts once without another flow event");
            client.Session.phase="Lobby";
            await app.Poll();
            prefs.AutoAccept=false;
            client.Session.phase="ReadyCheck";
            await app.Poll();
            client.Check.playerResponse="Declined";
            prefs.AutoAccept=true;
            await app.UpdateAutoAccept();
            Assert(app.PlayerResponse=="Declined" && client.accepts==1 && !app.Accepted,
                "enabling after a manual decline preserves the response");
        }
    }

    sealed class LobbyClient : Demo
    {
        public int Checks, Creates;
        public bool Occupied, Reject, Offline;
        public TaskCompletionSource<bool> Gate;

        public LobbyClient() { Session = new Flow { phase = "None" }; }
        public override Task<Flow> GameFlow()
        {
            if (Offline) throw new ClientError(503);
            return base.GameFlow();
        }
        public override Task<bool> CanCreateLobby()
        {
            Checks++;
            return Gate == null ? Task.FromResult(!Occupied) : Gate.Task;
        }
        public override Task CreateMayhemLobby()
        {
            Creates++;
            if (Reject) throw new ClientError(409);
            return base.CreateMayhemLobby();
        }
    }

    static async Task TestCreateLobby()
    {
        var client = new LobbyClient();
        var prefs = new Options { AutoAccept = false };
        using (var engine = new Engine(() => client, prefs))
        {
            await engine.CreateMayhemLobby();
            await engine.Poll();
            Assert(engine.CanCreateLobby && client.Checks == 0, "connecting while idle waits for a click");
            await engine.CreateMayhemLobby();
            Assert(client.Creates == 1 && engine.Phase == "None", "click requests a lobby without assuming success");
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = client.Session });
            Assert(engine.Phase == "Lobby" && engine.Queue == 2400, "Mayhem lobby confirmed via flow event");
            client.Session = new Flow { phase = "None" };
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Deleted = true });
            await engine.Poll();
            await engine.Poll();
            Assert(client.Checks == 1 && client.Creates == 1, "leaving a lobby does not trigger recreation via WS or polling");

            client.Offline = true;
            await engine.Poll();
            Assert(!engine.CanCreateLobby, "creation unavailable while disconnected");
            await engine.CreateMayhemLobby();
            client.Offline = false;
            await engine.Poll();
            Assert(engine.CanCreateLobby && client.Checks == 1 && client.Creates == 1, "reconnecting does not create a lobby");
            await engine.CreateMayhemLobby();
            Assert(client.Creates == 2, "a new click can create another lobby after leaving");
        }
        foreach (var phase in new[] { "Lobby", "Matchmaking", "ReadyCheck", "ChampSelect", "InProgress", "EndOfGame", "Unknown" })
        {
            client = new LobbyClient();
            client.Session.phase = phase;
            using (var engine = new Engine(() => client, prefs))
            {
                await engine.Poll();
                await engine.CreateMayhemLobby();
                client.Session.phase = "None";
                await engine.Poll();
                Assert(client.Checks == 0 && client.Creates == 0, "skip busy connection without deferring creation: " + phase);
            }
        }
        client = new LobbyClient { Occupied = true };
        using (var engine = new Engine(() => client, prefs))
        {
            await engine.Poll();
            await engine.CreateMayhemLobby();
            Assert(client.Checks == 1 && client.Creates == 0, "existing party wins over a stale idle snapshot");
            client.Gate = new TaskCompletionSource<bool>();
            var check = engine.CreateMayhemLobby();
            await engine.CreateMayhemLobby();
            Assert(engine.CreatingLobby && !engine.CanCreateLobby && client.Checks == 2, "ignore double clicks during lobby check");
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = new Flow { phase = "Lobby" } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Deleted = true });
            client.Gate.SetResult(true);
            await check;
            Assert(engine.CanCreateLobby && client.Creates == 0, "joining and leaving during preflight invalidates the original request");
        }
        client = new LobbyClient { Reject = true };
        using (var engine = new Engine(() => client, prefs))
        {
            int errors = 0;
            engine.Log = (text, error) => { if (error) errors++; };
            await engine.Poll();
            await engine.CreateMayhemLobby();
            await engine.Poll();
            Assert(client.Creates == 1 && errors == 1 && engine.CanCreateLobby,
                "a rejected lobby is reported once without disconnecting or repeating");
            client.Reject = false;
            await engine.CreateMayhemLobby();
            Assert(client.Creates == 2 && client.Session.phase == "Lobby", "a new click retries a failed request");
        }
    }

    static async Task TestEarlyReturn()
    {
        var client = new Tests();
        var prefs = new Options { AutoReturn = true };
        var flow = client.Session;
        flow.phase = "WaitingForStats";
        flow.gameData.gameId = 5000000000L;
        var ev = new ClientEvent { Kind = EventKind.Flow, Flow = flow };
        int waits = 0;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => 0;
            var gate = new TaskCompletionSource<bool>();
            await app.Poll();
            app.DelayAsync = (ms, ct) => { waits++; return gate.Task; };
            flow.phase = "PreEndOfGame";
            app.HandleEvent(ev);
            Assert(waits == 1 && app.ReturnSeconds == 3, "countdown starts on honor screen");
            gate.SetResult(true);
            Assert(client.returns == 1, "honor screen lasting over 3s triggers early return");
            flow.phase = "EndOfGame";
            app.HandleEvent(ev);
            Assert(waits == 1 && client.returns == 1, "results do not repeat an accepted early request");

            flow.gameData.gameId++;
            flow.gameData.queue.id = 450;
            flow.phase = "PreEndOfGame";
            gate = new TaskCompletionSource<bool>();
            app.HandleEvent(ev);
            flow.phase = "EndOfGame";
            app.HandleEvent(ev);
            gate.SetResult(true);
            Assert(waits == 2 && client.returns == 2, "honor and results share one countdown");

            flow.gameData.gameId++;
            client.failReturn = true;
            flow.phase = "PreEndOfGame";
            await app.Poll();
            await app.Poll();
            Assert(waits == 3 && client.returns == 3, "no repeated attempts while waiting for results");
            client.failReturn = false;
            flow.phase = "EndOfGame";
            await app.Poll();
            await app.Poll();
            Assert(waits == 3 && client.returns == 4, "rejected early return retries once without another delay");

            flow.gameData.gameId++;
            flow.phase = "PreEndOfGame";
            client.pendingReturn = new TaskCompletionSource<bool>();
            var waiting = app.Poll();
            flow.phase = "EndOfGame";
            app.HandleEvent(ev);
            var pending = client.pendingReturn;
            client.pendingReturn = null;
            pending.SetException(new ClientError(409));
            await waiting;
            Assert(waits == 4 && client.returns == 6, "results event during the rejected request is honored");

            flow.gameData.gameId++;
            flow.phase = "PreEndOfGame";
            client.failReturn = true;
            await app.Poll();
            prefs.AutoReturn = false;
            await app.UpdateAutoReturn();
            flow.phase = "EndOfGame";
            await app.Poll();
            Assert(client.returns == 7 && app.ReturnState == ReturnStatus.Idle, "disable cancels deferred retry");
        }
    }

    static async Task TestAutoReturn()
    {
        var client = new Tests();
        var prefs = new Options { AutoAccept = false };
        var flow = client.Session;
        var data = flow.gameData;
        data.gameId = 5000000000L;
        int waits = 0, errors = 0;
        using (var app = new Engine(() => client, prefs))
        {
            app.Log = (text, error) => { if (error) errors++; };
            app.DelayAsync = (ms, ct) => { waits++; return Task.FromResult(0); };
            flow.phase = "EndOfGame";
            await app.Poll();
            Assert(!prefs.AutoReturn && waits == 0, "return is opt-in");
            prefs.AutoReturn = true;
            foreach (string phase in new[] { "InProgress", "WaitingForStats" })
            {
                flow.phase = phase;
                await app.Poll();
            }
            flow.phase = "PreEndOfGame";
            data.queue.id = 420;
            await app.Poll();
            data.queue.id = 2400;
            data.isCustomGame = true;
            await app.Poll();
            data.isCustomGame = false;
            Assert(waits == 0 && client.returns == 0, "skip live play, pending stats, ranked and custom matches");
            flow.phase = "EndOfGame";

            var ev = new ClientEvent { Kind = EventKind.Flow, Flow = flow };
            var gate = new TaskCompletionSource<bool>();
            app.DelayAsync = (ms, ct) => { waits++; return gate.Task; };
            app.HandleEvent(ev);
            app.HandleEvent(ev);
            Assert(waits == 1 && client.returns == 0, "duplicate results share a single wait");
            prefs.AutoReturn = false;
            await app.UpdateAutoReturn();
            prefs.AutoReturn = true;
            gate.SetResult(true);
            Assert(client.returns == 0, "turning off cancels the pending return");

            app.DelayAsync = (ms, ct) => { flow.phase = "Lobby"; return Task.FromResult(0); };
            await app.Poll();
            Assert(client.returns == 0, "manual return without a flow event is respected");
            flow.phase = "EndOfGame";
            app.DelayAsync = (ms, ct) => { data.gameId++; return Task.FromResult(0); };
            await app.Poll();
            Assert(client.returns == 0, "a different game invalidates the previous request");

            int delay = 0;
            app.DelayAsync = (ms, ct) => { delay = ms; return Task.FromResult(0); };
            app.HandleEvent(ev);
            Assert(delay == 3000 && client.returns == 1, "WS returns after 3s with auto-accept disabled");
            app.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Deleted = true });
            await app.Poll();
            data.gameId = 0;
            await app.Poll();
            Assert(client.returns == 1, "same results after reconnect cannot duplicate a return");
            data.queue.id = 450;
            flow.phase = "InProgress";
            await app.Poll();
            flow.phase = "EndOfGame";
            await app.Poll();
            await app.Poll();
            Assert(client.returns == 2, "polling returns once for regular ARAM without a game ID");
            flow.phase = "InProgress";
            await app.Poll();
            flow.phase = "EndOfGame";
            client.failReturn = true;
            await app.Poll();
            await app.Poll();
            Assert(client.returns == 3 && errors == 1 && app.Error == 0 && app.ReturnState == ReturnStatus.Failed,
                "new match re-arms return and a rejected request logs once without disconnecting");

            flow.phase = "InProgress";
            await app.Poll();
            flow.phase = "EndOfGame";
            app.DelayAsync = (ms, ct) => Task.Delay(Timeout.Infinite, ct);
            var waiting = app.Poll();
            app.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = new Flow { phase = "Lobby" } });
            Assert(await Task.WhenAny(waiting, Task.Delay(1000)) == waiting && client.returns == 3,
                "leaving results via WS cancels the polling delay");
        }
    }

    sealed class ConflictClient : Demo
    {
        public int SelectCalls;
        public int SwapCode;
        public TaskCompletionSource<bool> SwapGate;
        public override Task<Selection> Select()
        {
            SelectCalls++;
            return base.Select();
        }
        public override async Task Swap(int id)
        {
            if (SwapGate != null) await SwapGate.Task;
            if (SwapCode != 0) throw new ClientError(SwapCode);
            await base.Swap(id);
        }
    }

    static async Task TestPendingSwapWsEventsAndConflictRecovery()
    {
        // 1. 409 conflict while WS Select arrives -> applies deferred snapshot and starts 3s cooldown without extra Select()
        var client = new ConflictClient { Heroes = new[] { 103, 81 }, SwapCode = 409 };
        var prefs = new Options { DelaySwap = true, DelayMinMs = 0, DelayMaxMs = 0 };
        long now = 10000;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            await app.Poll();
            now += 3000;
            int selectsBefore = client.SelectCalls;
            client.SwapGate = new TaskCompletionSource<bool>();
            var swap = app.Swap(81);
            Assert(app.Pending == 81, "H-1: swap is pending");

            // Teammate takes 81 and puts 222 on bench via WS during our in-flight Swap(81)
            app.HandleEvent(new ClientEvent {
                Kind = EventKind.Select,
                Select = new Selection {
                    localPlayerCellId = 2, benchEnabled = true,
                    timer = new SelectionTimer { phase = "FINALIZATION" },
                    myTeam = new[] { 1, 2, 103, 3, 4 }.Select((cid, cell) => new Champion { cellId = cell, championId = cid }).ToArray(),
                    benchChampions = new[] { new Champion { championId = 222 } }
                }
            });
            // Still pending -> roster hasn't jumped mid-swap yet
            Assert(app.Pending == 81 && app.Bench.SequenceEqual(new[] { 81 }), "H-1: deferred Select waits until Pending clears");

            client.SwapGate.SetResult(true);
            Assert(!await swap && app.Pending == 0, "H-1: 409 swap returns false");
            Assert(app.Bench.SequenceEqual(new[] { 222 }) && app.CooldownRemainingMs(222) == 3000,
                "H-1: deferred WS Select applied in finally and starts 3s cooldown on new hero");
            Assert(client.SelectCalls == selectsBefore, "H-1: no redundant Select() when WS update arrived during swap");

            // 2. 409 conflict while WS Select Deleted arrives -> clears roster in finally
            now += 3000;
            client.SwapGate = new TaskCompletionSource<bool>();
            swap = app.Swap(222);
            app.HandleEvent(new ClientEvent { Kind = EventKind.Select, Deleted = true });
            client.SwapGate.SetResult(true);
            Assert(!await swap && app.Pending == 0 && app.Current == 0 && app.Bench.Length == 0,
                "H-1: deferred WS Select Deleted clears roster in finally");

            // 3. 409 conflict with NO WS update during swap -> triggers async client.Select() recovery
            client.Heroes = new[] { 103, 81 };
            await app.Poll();
            now += 3000;
            selectsBefore = client.SelectCalls;
            client.SwapGate = new TaskCompletionSource<bool>();
            swap = app.Swap(81);
            // Server state changed (teammate took 81 and dropped 64) without sending WS event
            client.Heroes = new[] { 103, 64 };
            client.SwapGate.SetResult(true);
            Assert(!await swap && app.Pending == 0, "H-1: 409 swap without WS event returns false");
            for (int i = 0; i < 40 && !app.Bench.SequenceEqual(new[] { 64 }); i++) await Task.Delay(5);
            Assert(client.SelectCalls == selectsBefore + 1 && app.Bench.SequenceEqual(new[] { 64 }) &&
                app.CooldownRemainingMs(64) == 3000,
                "H-1: failed swap without WS update triggers async Select() recovery");
        }
    }

    static async Task TestDisposeDuringDiscovery()
    {
        // Case 1: discover throws ClientError(-1) after Dispose() -> Run() must not touch disposed stopCts.Token
        var entered = new TaskCompletionSource<bool>();
        var release = new TaskCompletionSource<bool>();
        var prefs = new Options { AutoAccept = false };
        var engine = new Engine(() => {
            entered.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
            throw new ClientError(-1);
        }, prefs);
        var runTask = engine.Run();
        await entered.Task;
        engine.Dispose();
        release.SetResult(true);
        await runTask;
        Assert(true, "H-2: Dispose during failing discovery exits Run() without ObjectDisposedException");

        // Case 2: discover returns a client after Dispose() -> disposes client and exits cleanly
        entered = new TaskCompletionSource<bool>();
        release = new TaskCompletionSource<bool>();
        bool returnedClientDisposed = false;
        var engine2 = new Engine(() => {
            entered.TrySetResult(true);
            release.Task.GetAwaiter().GetResult();
            return new DisposableClient(() => returnedClientDisposed = true);
        }, prefs);
        var runTask2 = engine2.Run();
        await entered.Task;
        engine2.Dispose();
        release.SetResult(true);
        await runTask2;
        Assert(returnedClientDisposed, "H-2: Dispose during succeeding discovery disposes client and exits cleanly");
    }

    sealed class DisposableClient : IClient
    {
        readonly Demo inner = new Demo();
        readonly Action onDispose;
        public DisposableClient(Action onDispose) { this.onDispose = onDispose; }
        public Task<Flow> GameFlow() { return inner.GameFlow(); }
        public Task<bool> CanCreateLobby() { return inner.CanCreateLobby(); }
        public Task CreateMayhemLobby() { return inner.CreateMayhemLobby(); }
        public Task<Selection> Select() { return inner.Select(); }
        public Task<ReadyCheck> Ready() { return inner.Ready(); }
        public Task Accept() { return inner.Accept(); }
        public Task PlayAgain() { return inner.PlayAgain(); }
        public Task Swap(int id) { return inner.Swap(id); }
        public void Dispose() { onDispose(); }
    }

    static async Task TestReservationRespectsSwapThrottle()
    {
        var client = new Tests { Heroes = new[] { 103, 81, 222 } };
        var prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 150, DelayMaxMs = 150 };
        long now = 10000;
        var delays = new List<int>();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { delays.Add(ms); now += ms; return Task.FromResult(0); };

            await app.Poll();
            // Hero 81 becomes ready at 13000. Wait until 13000.
            now = 13000;
            // New hero 99 enters at 10600 -> wait: let's add hero 99 at 12600 so its deadline is 15600
            client.Heroes = new[] { 103, 81, 222 };
            now = 15000;
            // Add hero 99 at 12600? Let's just add hero 99 at 15000 (deadline 18000), then advance to 17400 (600ms left),
            // swap ready hero 81 at 17400 (throttle until 18400), then at 17600 (800ms throttle, 400ms cooldown) reserve 99!
            client.Heroes = new[] { 103, 81, 222, 99 };
            await app.Poll(); // 99 deadline = 18000
            now = 17400;
            Assert(await app.Swap(81) && client.swaps == 1, "M-1: initial swap sets throttle until 18400");
            now = 17600; // 400ms cooldown on 99 (+150ms = 18150), but throttle is until 18400 (800ms remaining)
            delays.Clear();
            Assert(await app.Swap(99) && client.swaps == 2 && app.Current == 99 && delays.Single() == 800,
                "M-1: reservation extends wait to swap throttle deadline instead of failing with throttle error");

            // Verify longer cooldown+extra still dominates when > throttle
            now = 20000;
            client.Heroes = new[] { 99, 81, 222, 103, 55 };
            await app.Poll(); // 55 deadline = 23000
            Assert(await app.Swap(81) && client.swaps == 3, "M-1: swap sets throttle until 21000");
            delays.Clear();
            Assert(await app.Swap(55) && client.swaps == 4 && app.Current == 55 && delays.Single() == 3150,
                "M-1: reservation keeps cooldown+extra when later than throttle deadline");
        }
    }

    sealed class RaceEventClient : Demo, IEventClient
    {
        public FakeEventStream Stream;
        public List<ClientEvent> BufferedBeforeReturn = new List<ClientEvent>();
        public Action OnFirstGameFlow;
        public int FlowCalls;

        public override Task<Flow> GameFlow()
        {
            FlowCalls++;
            if (FlowCalls == 1 && OnFirstGameFlow != null) OnFirstGameFlow();
            return base.GameFlow();
        }

        public Task<IClientEventStream> OpenEvents(CancellationToken token)
        {
            Stream = new FakeEventStream();
            foreach (var ev in BufferedBeforeReturn) Stream.Push(ev);
            return Task.FromResult<IClientEventStream>(Stream);
        }
    }

    static async Task TestWsInitialPollNonBlockingAndStaleEventProtection()
    {
        // 1. Initial Poll in ReadyCheck with AutoAccept=true must NOT block WS event loop
        var client = new RaceEventClient();
        client.Session = new Flow { phase = "ReadyCheck", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options { AutoAccept = true, AutoReturn = true };
        var delayGate = new TaskCompletionSource<bool>();
        using (var app = new Engine(() => client, prefs))
        {
            app.DelayAsync = (ms, ct) => {
                var tcs = new TaskCompletionSource<bool>();
                ct.Register(() => tcs.TrySetCanceled());
                delayGate.Task.ContinueWith(_ => tcs.TrySetResult(true));
                return tcs.Task;
            };
            var runTask = app.Run();
            for (int i = 0; i < 100 && (!app.UsingEvents || !app.Accepting); i++) await Task.Delay(10);
            Assert(app.UsingEvents && app.Accepting && app.Phase == "ReadyCheck",
                "M-3: WS connected and auto-accept started without blocking");

            // Push ChampSelect via WS while auto-accept delay is still blocked!
            client.Stream.Push(new ClientEvent {
                Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } }
            });
            for (int i = 0; i < 100 && (app.Phase != "ChampSelect" || app.Accepting); i++) await Task.Delay(10);
            Assert(app.Phase == "ChampSelect" && !app.Accepting,
                "M-3: WS event consumed immediately while initial auto-accept delay was active");
            app.Dispose();
            await runTask;
        }

        // 2. Stale WS event buffered before initial HTTP snapshot must NOT roll back newer snapshot
        var client2 = new RaceEventClient();
        client2.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        client2.BufferedBeforeReturn.Add(new ClientEvent {
            Kind = EventKind.Flow,
            Flow = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } }
        });
        using (var app = new Engine(() => client2, new Options { AutoAccept = false }))
        {
            var runTask = app.Run();
            for (int i = 0; i < 40 && (!app.UsingEvents || app.Current != 103); i++) await Task.Delay(10);
            await Task.Delay(30);
            Assert(app.Phase == "ChampSelect" && app.Current == 103 && client2.FlowCalls == 1,
                "M-3: stale WS event buffered before initial Poll does not roll back ChampSelect");
            app.Dispose();
            await runTask;
        }

        // 3. Stale WS event arriving DURING initial HTTP snapshot triggers reconciliation and preserves latest state
        var client3 = new RaceEventClient();
        client3.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        client3.OnFirstGameFlow = () => {
            client3.Stream.Push(new ClientEvent {
                Kind = EventKind.Flow,
                Flow = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } }
            });
        };
        using (var app = new Engine(() => client3, new Options { AutoAccept = false }))
        {
            var runTask = app.Run();
            for (int i = 0; i < 40 && client3.FlowCalls < 2; i++) await Task.Delay(10);
            await Task.Delay(30);
            Assert(app.Phase == "ChampSelect" && app.Current == 103 && client3.FlowCalls == 2,
                "M-3: WS event arriving during initial Poll reconciles to authoritative HTTP state");
            app.Dispose();
            await runTask;
        }
    }

    sealed class Transient404Client : Demo, IDisposable
    {
        public bool Select404, Ready404, Flow503;
        public bool Disposed;
        public int Creates;
        public TaskCompletionSource<bool> LobbyGate;

        public override Task<Flow> GameFlow()
        {
            if (Flow503) throw new ClientError(503);
            return base.GameFlow();
        }
        public override Task<Selection> Select()
        {
            if (Select404) throw new ClientError(404);
            return base.Select();
        }
        public override Task<ReadyCheck> Ready()
        {
            if (Ready404) throw new ClientError(404);
            return base.Ready();
        }
        public override Task<bool> CanCreateLobby()
        {
            return LobbyGate == null ? base.CanCreateLobby() : LobbyGate.Task;
        }
        public override Task CreateMayhemLobby()
        {
            Creates++;
            return base.CreateMayhemLobby();
        }
        void IDisposable.Dispose() { Disposed = true; }
    }

    static async Task TestTransient404AndLobbyCheckInvalidation()
    {
        var client = new Transient404Client { Select404 = true };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        using (var app = new Engine(() => client, new Options { AutoAccept = true }))
        {
            await app.Poll();
            Assert(app.Error == 0 && app.Phase == "ChampSelect" && !app.CanCreateLobby &&
                app.Current == 0 && app.Bench.Length == 0 && !client.Disposed,
                "M-4: transient Select() 404 keeps ChampSelect phase and does not enable CreateLobby");

            client.Select404 = false;
            client.Ready404 = true;
            client.Session.phase = "ReadyCheck";
            await app.Poll();
            Assert(app.Error == 0 && app.Phase == "ReadyCheck" && !app.CanCreateLobby && !client.Disposed,
                "M-4: transient Ready() 404 keeps ReadyCheck phase and does not disconnect");

            // Exception resetting phase increments lobbyCheck, invalidating in-flight CreateMayhemLobby
            client.Ready404 = false;
            client.Session.phase = "None";
            await app.Poll();
            Assert(app.CanCreateLobby, "M-4: idle client allows lobby creation");
            client.LobbyGate = new TaskCompletionSource<bool>();
            var createTask = app.CreateMayhemLobby();
            client.Flow503 = true;
            await app.Poll();
            Assert(app.Error == 503 && app.Phase == "", "M-4: 503 resets phase");
            client.LobbyGate.SetResult(true);
            await createTask;
            Assert(client.Creates == 0, "M-4: error phase reset invalidates pending CreateMayhemLobby");
        }
    }

    static async Task TestWsSubscribeTimeout()
    {
        // 1. Hanging SendAsync during subscription times out and disposes socket
        var sock = new FakeSocket { HangSendOnCall = 2 };
        bool timedOut = false;
        try
        {
            await LeagueClient.OpenEventsCore(ct => Task.FromResult<WebSocket>(sock), 80, CancellationToken.None);
        }
        catch (TimeoutException) { timedOut = true; }
        Assert(timedOut && sock.Disposed && sock.SendCount == 2,
            "M-5: connectCts timeout covers WS subscribe SendAsync calls and disposes socket");

        // 2. Caller cancellation throws OperationCanceledException (not TimeoutException)
        var sock2 = new FakeSocket { HangSendOnCall = 1 };
        var callerCts = new CancellationTokenSource();
        callerCts.CancelAfter(40);
        bool cancelled = false;
        try
        {
            await LeagueClient.OpenEventsCore(ct => Task.FromResult<WebSocket>(sock2), 5000, callerCts.Token);
        }
        catch (OperationCanceledException) { cancelled = true; }
        callerCts.Dispose();
        Assert(cancelled && sock2.Disposed,
            "M-5: caller cancellation during WS subscribe throws OperationCanceledException");
    }

    static async Task TestBoundariesAndEdgeCases()
    {
        // M-6: benchChampions containing null elements
        var client = new Tests();
        using (var app = new Engine(() => client, new Options { AutoAccept = false }))
        {
            await app.Poll();
            app.HandleEvent(new ClientEvent {
                Kind = EventKind.Select,
                Select = new Selection {
                    localPlayerCellId = 2, benchEnabled = true,
                    timer = new SelectionTimer { phase = "FINALIZATION" },
                    myTeam = new[] { 1, 2, 103, 3, 4 }.Select((cid, cell) => new Champion { cellId = cell, championId = cid }).ToArray(),
                    benchChampions = new[] { null, new Champion { championId = 81 }, null, new Champion { championId = 222 } }
                }
            });
            Assert(app.Bench.SequenceEqual(new[] { 81, 222 }), "M-6: null entries in benchChampions are ignored safely");
        }

        // M-6: InstallPath invalid chars and lockfile size limit
        Assert(LeagueClient.ResolveLockfileFolder(null, "\"C:\\LOL\"|<bad>") == null,
            "M-6: invalid InstallPath characters return null instead of throwing");
        Assert(LeagueClient.ResolveLockfileFolder(null, @"C:\LOL") == @"C:\LOL\LeagueClient",
            "M-6: valid InstallPath resolves LeagueClient folder");

        string dir = Path.Combine(Path.GetTempPath(), "HexSwapLock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string okLock = Path.Combine(dir, "ok.lock");
            File.WriteAllText(okLock, "LeagueClient:4321:54321:secret_token:https");
            int port; string token;
            Assert(LeagueClient.TryReadLockfile(okLock, 4321, out port, out token) && port == 54321 && token == "secret_token",
                "M-6: valid lockfile parsed");
            Assert(!LeagueClient.TryReadLockfile(okLock, 9999, out port, out token),
                "M-6: lockfile with mismatched PID rejected");

            string hugeLock = Path.Combine(dir, "huge.lock");
            File.WriteAllText(hugeLock, "LeagueClient:4321:54321:" + new string('a', LeagueClient.MaxLockfileBytes + 10) + ":https");
            Assert(!LeagueClient.TryReadLockfile(hugeLock, 4321, out port, out token),
                "M-6: lockfile exceeding 4 KB limit rejected");

            // L-3: Options.Save with bare relative filename (no directory part)
            string oldCwd = Environment.CurrentDirectory;
            try
            {
                Environment.CurrentDirectory = dir;
                new Options { AutoAccept = false, DelayMinMs = 50, DelayMaxMs = 100 }.Save("relative-settings.json");
                var loaded = Options.Read("relative-settings.json");
                Assert(!loaded.AutoAccept && loaded.DelayMinMs == 50 && loaded.DelayMaxMs == 100 &&
                    Directory.GetFiles(dir, "*.tmp").Length == 0,
                    "L-3: Options.Save handles bare relative filename without leaving temp files");
            }
            finally { Environment.CurrentDirectory = oldCwd; }
        }
        finally { Directory.Delete(dir, true); }

        // L-4: WAMP large message (>256KB) shrinks buffer, oversized (>4MB) is dropped & shrinks buffer,
        // and >2MB valid JSON parses with unified MaxJsonLength
        var sock = new FakeSocket();
        string pad300k = new string('x', 300 * 1024);
        string largeMsg = "[8,\"OnJsonApiEvent_lol-gameflow_v1_session\",{\"uri\":\"/lol-gameflow/v1/session\",\"eventType\":\"Update\",\"extra\":\"" +
            pad300k + "\",\"data\":{\"phase\":\"Lobby\",\"gameData\":{\"queue\":{\"id\":2400}}}}]";
        sock.EnqueueText(largeMsg, 4096);
        string hugePad = new string('y', 2200 * 1024);
        string twoPointTwoMb = "[8,\"OnJsonApiEvent_lol-gameflow_v1_session\",{\"uri\":\"/lol-gameflow/v1/session\",\"eventType\":\"Update\",\"extra\":\"" +
            hugePad + "\",\"data\":{\"phase\":\"ChampSelect\",\"gameData\":{\"queue\":{\"id\":450}}}}]";
        sock.EnqueueText(twoPointTwoMb, 8192);
        sock.EnqueueClose();
        using (var stream = new LcuEventStream(sock))
        {
            var e1 = await stream.Next(CancellationToken.None);
            Assert(e1 != null && e1.Flow.phase == "Lobby" && stream.BufferCapacity <= LcuEventStream.MaxRetainedBufferBytes,
                "L-4: LcuEventStream shrinks MemoryStream capacity after large (>256KB) message");
            var e2 = await stream.Next(CancellationToken.None);
            Assert(e2 != null && e2.Flow.phase == "ChampSelect" && stream.BufferCapacity <= LcuEventStream.MaxRetainedBufferBytes,
                "L-4: LcuEventStream parses >2MB JSON under unified 4MB limit and shrinks buffer");
        }
    }

    static void TestWindowPlacementAndOptions()
    {
        var defaults = new Options();
        Assert(defaults.Pinned && !defaults.HasWindowPosition() &&
            !defaults.WindowX.HasValue && !defaults.WindowY.HasValue,
            "defaults enable Pinned=true and leave window position unset");

        // NaN, Infinity, and half-specified coordinates normalize back to unset (center)
        var bad = new Options { WindowX = double.NaN, WindowY = 100 };
        bad.Normalize();
        Assert(!bad.HasWindowPosition() && !bad.WindowX.HasValue && !bad.WindowY.HasValue,
            "Options.Normalize clears NaN window coordinates");
        bad = new Options { WindowX = double.PositiveInfinity, WindowY = 200 };
        bad.Normalize();
        Assert(!bad.HasWindowPosition(), "Options.Normalize clears Infinity window coordinates");
        bad = new Options { WindowX = 320, WindowY = null };
        bad.Normalize();
        Assert(!bad.HasWindowPosition() && !bad.WindowX.HasValue,
            "Options.Normalize clears partial window coordinates");

        string config = Path.GetTempFileName();
        try
        {
            var custom = new Options { Pinned = false, WindowX = -1200.4, WindowY = 240.6 };
            custom.Save(config);
            var loaded = Options.Read(config);
            Assert(!loaded.Pinned && loaded.HasWindowPosition() &&
                loaded.WindowX == -1200 && loaded.WindowY == 241,
                "Options saves and restores Pinned=false and rounded multi-monitor coordinates");

            // Legacy settings without WindowX/WindowY or Pinned
            File.WriteAllText(config, "{\"AutoAccept\":true,\"DelaySwap\":true}");
            var legacyNoPin = Options.Read(config);
            Assert(legacyNoPin.Pinned && !legacyNoPin.HasWindowPosition(),
                "legacy settings without Pinned or window position default to Pinned=true and centered");

            File.WriteAllText(config, "{\"AutoAccept\":true,\"Pinned\":false}");
            var legacyUnpinned = Options.Read(config);
            Assert(!legacyUnpinned.Pinned && !legacyUnpinned.HasWindowPosition(),
                "legacy settings with Pinned=false preserve unpinned preference and centered startup");
        }
        finally { File.Delete(config); }

        // Mixed-DPI multi-monitor placement: 150% left, 100% primary, 200% right
        var left150 = new MonitorBounds(new PixelRect(-2560, 0, 0, 1380), 144, 144);
        var primary100 = new MonitorBounds(new PixelRect(0, 0, 1920, 1040), 96, 96);
        var right200 = new MonitorBounds(new PixelRect(1920, 0, 5760, 2080), 192, 192);
        var allThree = new[] { left150, primary100, right200 };

        MonitorBounds target;
        PixelRect placed;
        Assert(WindowPlacement.Resolve(-1200, 200, allThree, out target, out placed) &&
            target.DpiX == 144 && placed.Left == -1200 && placed.Top == 200 &&
            placed.Width == 699 && placed.Height == 792,
            "mixed-DPI 150% left monitor restores exact physical pixels without drift");

        Assert(WindowPlacement.Resolve(2400, 300, allThree, out target, out placed) &&
            target.DpiX == 192 && placed.Left == 2400 && placed.Top == 300 &&
            placed.Width == 932 && placed.Height == 1056,
            "mixed-DPI 200% right monitor restores exact physical pixels without drift");

        // Shared border x == 1920 selects right monitor [1920, 5760), not primary [0, 1920)
        Assert(WindowPlacement.Resolve(1920, 100, allThree, out target, out placed) &&
            target.DpiX == 192 && placed.Left == 1920 && placed.Top == 100,
            "shared monitor boundary resolves to the monitor starting at that pixel");

        // Unplugging right monitor clamps (2400, 300) into primary work area
        var primaryOnly = new[] { primary100 };
        Assert(WindowPlacement.Resolve(2400, 300, primaryOnly, out target, out placed) &&
            placed.Left == 1920 - 466 && placed.Top == 300 &&
            placed.Right <= primary100.WorkArea.Right && placed.Bottom <= primary100.WorkArea.Bottom,
            "unplugged right monitor clamps saved position into primary working area");

        // Unplugging left monitor and extreme out-of-bounds coordinates clamp cleanly without overflow
        Assert(WindowPlacement.Resolve(-1200, 200, primaryOnly, out target, out placed) &&
            placed.Left == 0 && placed.Top == 200,
            "unplugged left monitor clamps saved position to primary left edge");

        Assert(WindowPlacement.Resolve(1e12, -1e12, primaryOnly, out target, out placed) &&
            placed.Left == 1920 - 466 && placed.Top == 0,
            "extreme out-of-bounds coordinates clamp safely without integer overflow");

        // Small high-DPI screen scales and clamps cleanly within work area
        var small200 = new[] { new MonitorBounds(new PixelRect(0, 0, 1280, 640), 192, 192) };
        Assert(WindowPlacement.Resolve(1000, 500, small200, out target, out placed) &&
            placed.Left >= 0 && placed.Top >= 0 &&
            placed.Right <= 1280 && placed.Bottom <= 640,
            "small 200% DPI screen scales and clamps window fully inside work area");

        // Child window clamping: owner-constrained height on regular & compact windows + 1080p@200% + ultra-small 200%
        double childW, childH, childScale;
        var ownerEdge = new PixelRect(1454, 512, 1920, 1040); // 466x528 regular main window docked at bottom-right
        Assert(WindowPlacement.ResolveChild(428, 460, 360, 340, ownerEdge, primaryOnly,
            out target, out childW, out childH, out childScale, out placed) &&
            childScale == 1.0 && childW == 428 && childH == 460 &&
            placed.Left >= ownerEdge.Left && placed.Right <= ownerEdge.Right &&
            placed.Top >= ownerEdge.Top && placed.Bottom <= ownerEdge.Bottom &&
            placed.Left >= 0 && placed.Top >= 0 && placed.Right <= 1920 && placed.Bottom <= 1040,
            "regular 466x528 child window stays centered inside owner bounds and monitor work area");

        var ownerCompact = new PixelRect(300, 200, 690, 578); // 390x378 compact main window
        Assert(WindowPlacement.ResolveChild(428, 460, 360, 340, ownerCompact, primaryOnly,
            out target, out childW, out childH, out childScale, out placed) &&
            childScale == 1.0 && childW == 374 && childH == 362 &&
            placed.Left >= ownerCompact.Left && placed.Right <= ownerCompact.Right &&
            placed.Top >= ownerCompact.Top && placed.Bottom <= ownerCompact.Bottom,
            "compact 390x378 main window shrinks child to 374x362 so it never overflows owner vertically or horizontally");

        // Dragged child keeps owner height cap while clamping near dragged anchor
        var draggedAnchor = new PixelRect(1600, 700, 1974, 1062);
        Assert(WindowPlacement.ResolveChild(428, 460, 360, 340, draggedAnchor, ownerCompact, primaryOnly,
            out target, out childW, out childH, out childScale, out placed) &&
            childScale == 1.0 && childW == 374 && childH == 362 &&
            placed.Right <= 1920 && placed.Bottom <= 1040,
            "dragged child window preserves owner size cap while clamping to monitor work area");

        var laptop200 = new[] { new MonitorBounds(new PixelRect(0, 0, 1920, 1000), 192, 192) };
        Assert(WindowPlacement.ResolveChild(428, 460, 360, 340, new PixelRect(988, 0, 1920, 1000), laptop200,
            out target, out childW, out childH, out childScale, out placed) &&
            childScale == 1.0 && childH == 460 && placed.Top >= 0 && placed.Bottom <= 1000 &&
            placed.Left >= 988 && placed.Right <= 1920,
            "1080p@200% adapts child window height inside owner and work area without clipping");

        Assert(WindowPlacement.ResolveChild(428, 460, 360, 340, new PixelRect(200, 0, 860, 640), small200,
            out target, out childW, out childH, out childScale, out placed) &&
            childScale < 1.0 && placed.Left >= 0 && placed.Top >= 0 &&
            placed.Right <= 1280 && placed.Bottom <= 640 && placed.Height <= 640,
            "ultra-small 200% screen scales child window proportionally inside owner and work area");

        Assert(WindowPlacement.IsMinimizedCoordinate(-32000, -32000) &&
            !WindowPlacement.IsMinimizedCoordinate(-1920, 100),
            "minimized sentinel (-32000, -32000) is rejected while left-monitor negative coords stay valid");

        // In-game phase classification
        foreach (string p in new[] { "GameStart", "InProgress", "Reconnect" })
            Assert(Engine.IsInGamePhase(p), "in-game phase recognized: " + p);
        foreach (string p in new[] { "WaitingForStats", "PreEndOfGame", "EndOfGame", "Lobby",
            "Matchmaking", "ReadyCheck", "ChampSelect", "None", "", null })
            Assert(!Engine.IsInGamePhase(p), "non-game phase not treated as in-game: " + (p ?? "<null>"));
    }

    static void TestWishlistOptionsSerialization()
    {
        var defaults = new Options();
        Assert(!defaults.AutoWishlist && defaults.Wishlist != null && defaults.Wishlist.Length == 0,
            "wishlist defaults to empty list and AutoWishlist=false");

        var dirty = new Options { Wishlist = new[] { 81, 0, -5, 222, 81, 99, -1, 222 }, AutoWishlist = true };
        dirty.Normalize();
        Assert(dirty.Wishlist.SequenceEqual(new[] { 81, 222, 99 }),
            "Options.Normalize deduplicates, filters <=0 and preserves wishlist order");
        Assert(dirty.WishlistRank(81) == 1 && dirty.WishlistRank(222) == 2 &&
            dirty.WishlistRank(99) == 3 && dirty.WishlistRank(103) == 0 && dirty.WishlistRank(0) == 0,
            "WishlistRank returns 1-based rank or 0 for non-wishlist");
        Assert(dirty.IsHigherWishlistPriority(81, 103) && dirty.IsHigherWishlistPriority(99, 103) &&
            dirty.IsHigherWishlistPriority(81, 222) && dirty.IsHigherWishlistPriority(222, 99) &&
            !dirty.IsHigherWishlistPriority(99, 222) && !dirty.IsHigherWishlistPriority(222, 222) &&
            !dirty.IsHigherWishlistPriority(103, 81) && !dirty.IsHigherWishlistPriority(103, 45),
            "IsHigherWishlistPriority enforces #1 > #2 > #3 > non-wishlist");

        string config = Path.GetTempFileName();
        try
        {
            dirty.Save(config);
            var reloaded = Options.Read(config);
            Assert(reloaded.AutoWishlist && reloaded.Wishlist.SequenceEqual(new[] { 81, 222, 99 }),
                "Options saves and reloads ordered Wishlist and AutoWishlist=true");

            // Legacy settings.json without Wishlist or AutoWishlist
            File.WriteAllText(config, "{\"AutoAccept\":true,\"DelaySwap\":true,\"Pinned\":true}");
            var legacy = Options.Read(config);
            Assert(!legacy.AutoWishlist && legacy.Wishlist != null && legacy.Wishlist.Length == 0,
                "legacy settings without wishlist fields default to AutoWishlist=false and empty list");

            // Null/dirty Wishlist in JSON normalizes cleanly
            File.WriteAllText(config, "{\"Wishlist\":[157,0,-2,157,81],\"AutoWishlist\":true}");
            var cleaned = Options.Read(config);
            Assert(cleaned.AutoWishlist && cleaned.Wishlist.SequenceEqual(new[] { 157, 81 }),
                "Options.Read normalizes dirty Wishlist arrays from JSON");

            File.WriteAllText(config, "{\"Wishlist\":null}");
            var nullList = Options.Read(config);
            Assert(!nullList.AutoWishlist && nullList.Wishlist != null && nullList.Wishlist.Length == 0,
                "Options.Read handles null Wishlist safely");

            File.WriteAllText(config, "{");
            var corrupt = Options.Read(config);
            Assert(!corrupt.AutoWishlist && corrupt.Wishlist != null && corrupt.Wishlist.Length == 0,
                "corrupt settings fail closed with AutoWishlist=false");
        }
        finally { File.Delete(config); }
    }

    static void TestCopyChampionNameFlow()
    {
        var client = new Demo();
        var disabled = new Options();
        Assert(!disabled.CopyChampionName, "CopyChampionName defaults off");
        using (var engine = new Engine(() => client, disabled))
        {
            int copies = 0;
            engine.CopyLiveChampionName = id => copies++;
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 42 } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = new Selection {
                localPlayerCellId = 2, myTeam = new[] { new Champion { cellId = 2, championId = 103 } }
            } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 42 } } });
            Assert(copies == 0, "disabled copy setting never invokes clipboard callback");
        }

        var enabled = new Options { CopyChampionName = true };
        using (var engine = new Engine(() => client, enabled))
        {
            var copied = new List<int>();
            engine.CopyLiveChampionName = id => copied.Add(id);
            var selection = new Selection { localPlayerCellId = 2,
                myTeam = new[] { new Champion { cellId = 2, championId = 103 } } };
            // Selection can arrive first and must survive the phase event that clears the roster.
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = selection });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 77 } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = selection });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "GameStart", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 77 } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "Reconnect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 77 } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 77 } } });
            Assert(copied.SequenceEqual(new[] { 103 }), "GameStart/phase resync/reconnect copies only once using the selected champion");
        }

        using (var engine = new Engine(() => client, new Options { CopyChampionName = true }))
        {
            int copies = 0;
            engine.CopyLiveChampionName = id => copies++;
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = new Selection {
                localPlayerCellId = 2, myTeam = new[] { new Champion { cellId = 2, championId = 0 } }
            } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } } });
            Assert(copies == 0, "unknown champion id does not invoke clipboard callback");
        }

        using (var engine = new Engine(() => client, new Options { CopyChampionName = true }))
        {
            var copied = new List<int>();
            engine.CopyLiveChampionName = id => copied.Add(id);
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 88 } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = new Selection {
                localPlayerCellId = 2, myTeam = new[] { new Champion { cellId = 2, championId = 222 } }
            } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue }, gameId = 88 } } });
            Assert(copied.SequenceEqual(new[] { 222 }), "late resync selection in live phase copies once when identity arrives after phase");
        }

        using (var engine = new Engine(() => client, new Options { CopyChampionName = true }))
        {
            int attempts = 0;
            engine.CopyLiveChampionName = id => { attempts++; throw new InvalidOperationException("clipboard unavailable"); };
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = new Selection {
                localPlayerCellId = 2, myTeam = new[] { new Champion { cellId = 2, championId = 103 } }
            } });
            engine.HandleEvent(new ClientEvent { Kind = EventKind.Flow,
                Flow = new Flow { phase = "InProgress", gameData = new GameData { queue = new QueueInfo { id = Flow.MayhemQueue } } } });
            Assert(attempts == 1 && engine.Phase == "InProgress", "clipboard callback failure is swallowed and does not interrupt game flow");
        }

        string config = Path.GetTempFileName();
        try
        {
            enabled.Save(config);
            Assert(Options.Read(config).CopyChampionName, "CopyChampionName persists when enabled");
            File.WriteAllText(config, "{\"AutoAccept\":true}");
            Assert(!Options.Read(config).CopyChampionName, "legacy settings default CopyChampionName to off");
        }
        finally { File.Delete(config); }
    }

    static async Task TestWishlistAutoSwapAndUpgrading()
    {
        // 1. Holding non-wishlist hero -> auto-reserves in BAN_PICK, waits for FINALIZATION + 3s + extraMs, swaps with source log
        var client = new Tests { Heroes = new[] { 103, 81, 222 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options
        {
            AutoAccept = false,
            DelaySwap = true,
            DelayMinMs = 150,
            DelayMaxMs = 150,
            Wishlist = new[] { 81, 222, 99 },
            AutoWishlist = true
        };
        long now = 1000;
        var delays = new List<int>();
        var gate = new TaskCompletionSource<bool>();
        var logs = new List<string>();

        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                delays.Add(ms);
                var g = gate;
                if (g != null)
                {
                    using (ct.Register(() => g.TrySetCanceled()))
                        await g.Task;
                }
                now += ms;
            };
            app.Log = (msg, err) => logs.Add(msg);

            // Connect in Lobby first, then enter ChampSelect in BAN_PICK
            client.Session.phase = "Lobby";
            await app.Poll();
            client.Session.phase = "ChampSelect";
            app.HandleEvent(new ClientEvent { Kind = EventKind.Flow, Flow = client.Session });
            var banPick = await client.Select();
            banPick.timer.phase = "BAN_PICK";
            app.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = banPick });

            Assert(app.Reserved == 81 && app.ReservedByWishlist && app.ReservedWishlistRank == 1 &&
                app.WaitingForInitialPicks && client.swaps == 0,
                "wishlist auto-reserves #1 during BAN_PICK without premature swap");
            Assert(logs.Any(m => m.Contains("心愿 #1")), "wishlist auto-reservation logs #1 source");

            var finalSel = await client.Select();
            finalSel.timer.phase = "FINALIZATION";
            app.HandleEvent(new ClientEvent { Kind = EventKind.Select, Select = finalSel });
            for (int i = 0; i < 40 && delays.Count == 0; i++) await Task.Delay(5);
            Assert(delays.Count == 1 && delays[0] == 3150 && client.swaps == 0,
                "wishlist waits full 3s cooldown + configured extra delay after FINALIZATION");
            gate.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 81; i++) await Task.Delay(5);
            Assert(app.Current == 81 && client.swaps == 1 && !app.ReservedByWishlist && app.Reserved == 0,
                "wishlist swaps non-wishlist hero to #1 once cooldown + delay elapses");
            Assert(logs.Any(m => m.Contains("心愿 #1") && m.Contains("已换到#81")),
                "wishlist swap success log records #1 source");
        }

        // 2. Holding #2: #3 on bench NEVER downgrades; #1 upgrades #2 -> #1 and NEVER bounces back to #2
        client = new Tests { Heroes = new[] { 222, 99 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        now = 10000;
        gate = null;
        delays.Clear();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                delays.Add(ms);
                var g = gate;
                if (g != null)
                {
                    using (ct.Register(() => g.TrySetCanceled()))
                        await g.Task;
                }
                now += ms;
            };

            await app.Poll();
            Assert(app.Current == 222 && app.Reserved == 0 && client.swaps == 0,
                "holding #2 ignores cooling #3 on bench");
            now += 5000;
            await app.Poll();
            Assert(app.Current == 222 && app.Reserved == 0 && client.swaps == 0,
                "holding #2 never downgrades to ready #3 on bench");

            // #1 arrives on bench -> auto-upgrades #2 -> #1
            gate = new TaskCompletionSource<bool>();
            client.Heroes = new[] { 222, 99, 81 };
            await app.Poll();
            Assert(app.Reserved == 81 && app.ReservedByWishlist && app.ReservedWishlistRank == 1 && client.swaps == 0,
                "holding #2 auto-reserves newly arrived #1");
            gate.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 81; i++) await Task.Delay(5);
            Assert(app.Current == 81 && client.swaps == 1 && app.Bench.Contains(222) && app.CooldownRemainingMs(222) == 0,
                "upgraded from #2 to #1 with #2 dropped onto bench at 0ms cooldown");

            // Even after throttle passes and multiple polls, #1 NEVER bounces back to #2 or #3
            gate = null;
            now += 5000;
            await app.Poll();
            await app.Poll();
            Assert(app.Current == 81 && app.Reserved == 0 && client.swaps == 1,
                "holding #1 never bounces back to dropped #2 or #3");
        }
    }

    static async Task TestWishlistPurePrioritySwitchAndFallback()
    {
        // 1. Pure rank priority: ready #2 + cooling #1 -> strictly locks #1; when #1 leaves -> auto falls back to #2
        var client = new Tests { Heroes = new[] { 103, 222 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options
        {
            AutoAccept = false,
            DelaySwap = true,
            DelayMinMs = 120,
            DelayMaxMs = 120,
            Wishlist = new[] { 81, 222 },
            AutoWishlist = false
        };
        long now = 5000;
        TaskCompletionSource<bool> gate = null;
        var logs = new List<string>();

        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                var g = gate;
                if (g != null)
                {
                    using (ct.Register(() => g.TrySetCanceled()))
                        await g.Task;
                }
                now += ms;
            };
            app.Log = (msg, err) => logs.Add(msg);

            await app.Poll();
            now += 4000; // #2 (222) is now completely ready (0ms cooldown)
            Assert(app.CooldownRemainingMs(222) == 0, "#2 is ready before #1 arrives");

            // #1 (81) arrives with 3000ms cooldown; enable AutoWishlist simultaneously
            gate = new TaskCompletionSource<bool>();
            prefs.AutoWishlist = true;
            client.Heroes = new[] { 103, 222, 81 };
            await app.Poll();
            Assert(app.CooldownRemainingMs(222) == 0 && app.CooldownRemainingMs(81) == 3000,
                "bench has ready #2 and cooling #1");
            Assert(app.Reserved == 81 && app.ReservedByWishlist && app.ReservedWishlistRank == 1 && client.swaps == 0,
                "pure rank priority locks cooling #1 instead of grabbing ready #2");

            // #1 leaves bench (teammate took it) -> does NOT pause and seamlessly swaps ready #2
            gate = null;
            client.Heroes = new[] { 103, 222 };
            await app.Poll();
            for (int i = 0; i < 40 && app.Current != 222; i++) await Task.Delay(5);
            Assert(!app.WishlistPausedForMatch && app.Current == 222 && client.swaps == 1,
                "after #1 leaves bench, auto-wishlist stays active and seamlessly falls back to #2");
            Assert(logs.Any(m => m.Contains("心愿 #1") && m.Contains("未抢到")),
                "missed #1 logs wishlist source");
        }

        // 2. Auto-reserving #2 -> #1 appears mid-wait -> cancels #2 and switches to #1
        client = new Tests { Heroes = new[] { 103, 222 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs.AutoWishlist = true;
        now = 20000;
        var gate2 = new TaskCompletionSource<bool>();
        var gate1 = new TaskCompletionSource<bool>();
        int delayIdx = 0;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                var g = delayIdx++ == 0 ? gate2 : gate1;
                using (ct.Register(() => g.TrySetCanceled()))
                    await g.Task;
                now += ms;
            };
            await app.Poll();
            Assert(app.Reserved == 222 && app.ReservedByWishlist && app.ReservedWishlistRank == 2 && client.swaps == 0,
                "initially auto-reserves #2 while #1 is absent");

            now += 500;
            client.Heroes = new[] { 103, 222, 81 };
            await app.Poll();
            Assert(app.Reserved == 81 && app.ReservedByWishlist && app.ReservedWishlistRank == 1 &&
                !app.WishlistPausedForMatch && client.swaps == 0,
                "switches auto-reservation from #2 to newly arrived #1 without pausing");

            gate1.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 81; i++) await Task.Delay(5);
            Assert(app.Current == 81 && client.swaps == 1,
                "switched #1 reservation executes swap cleanly");
        }

        // 3. #1 fails with HTTP 409 (grabbed on race) -> stays active, waits 1s throttle, seamlessly falls back to #2
        client = new Tests { Heroes = new[] { 103, 222, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        client.swapErrorForHero = id => {
            if (id == 81)
            {
                client.Heroes = new[] { 103, 222 };
                return 409;
            }
            return 0;
        };
        now = 30000;
        var throttleGate = new TaskCompletionSource<bool>();
        var recordedWaits = new List<int>();
        prefs.AutoWishlist = false;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                recordedWaits.Add(ms);
                using (ct.Register(() => throttleGate.TrySetCanceled()))
                    await throttleGate.Task;
                now += ms;
            };
            await app.Poll();
            now += 5000; // Both 81 and 222 are ready
            prefs.AutoWishlist = true;
            app.UpdateWishlist();
            for (int i = 0; i < 40 && app.Reserved != 222; i++) await Task.Delay(5);
            Assert(!app.WishlistPausedForMatch && client.swaps == 1 &&
                app.Reserved == 222 && app.ReservedByWishlist && recordedWaits.Single() == 1000,
                "after #1 gets HTTP 409, auto-wishlist falls back to #2 and respects 1s throttle");

            throttleGate.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 222; i++) await Task.Delay(5);
            Assert(app.Current == 222 && client.swaps == 2,
                "fallback #2 swaps cleanly after 1s throttle");
        }
    }

    static async Task TestWishlistManualOverridePauseAndAntiLoop()
    {
        // 1. Active manual reservation is NEVER overridden by wishlist
        var client = new Tests { Heroes = new[] { 103, 99 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options
        {
            AutoAccept = false,
            DelaySwap = true,
            DelayMinMs = 150,
            DelayMaxMs = 150,
            Wishlist = new[] { 81, 222 },
            AutoWishlist = false
        };
        long now = 1000;
        var manualGate = new TaskCompletionSource<bool>();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                using (ct.Register(() => manualGate.TrySetCanceled()))
                    await manualGate.Task;
                now += ms;
            };
            await app.Poll();
            var manualSwap = app.Swap(99);
            Assert(app.Reserved == 99 && !app.ReservedByWishlist, "manual reservation active on non-wishlist hero");

            // Enable AutoWishlist and add #1 on bench while manual reservation is active
            prefs.AutoWishlist = true;
            client.Heroes = new[] { 103, 99, 81 };
            await app.Poll();
            app.UpdateWishlist();
            Assert(app.Reserved == 99 && !app.ReservedByWishlist && client.swaps == 0,
                "wishlist never overrides or cancels active manual reservation");

            app.CancelReservation();
            Assert(!await manualSwap, "manual reservation cancels cleanly");
        }

        // 2. Manual swap pauses match; ResumeWishlistForMatch restores; cancelling wishlist auto-reservation pauses until next ChampSelect
        client = new Tests { Heroes = new[] { 222, 99 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs.AutoWishlist = true;
        now = 10000;
        TaskCompletionSource<bool> gate = null;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                var g = gate;
                if (g != null)
                {
                    using (ct.Register(() => g.TrySetCanceled()))
                        await g.Task;
                }
                now += ms;
            };
            await app.Poll();
            now += 5000; // 99 is ready
            // User manually swaps from #2 (222) to non-wishlist 99 -> pauses match so #2 isn't snatched back
            Assert(await app.Swap(99) && app.Current == 99 && app.WishlistPausedForMatch,
                "manual swap immediately pauses wishlist auto-reservation for current match");

            now += 5000;
            client.Heroes = new[] { 99, 222, 81 };
            await app.Poll();
            Assert(app.Current == 99 && app.Reserved == 0 && client.swaps == 1,
                "paused match does not auto-swap even when #1 arrives");

            // Manual resume immediately re-enables wishlist for this match
            gate = new TaskCompletionSource<bool>();
            app.ResumeWishlistForMatch();
            Assert(!app.WishlistPausedForMatch && app.Reserved == 81 && app.ReservedByWishlist,
                "ResumeWishlistForMatch re-enables and reserves #1 immediately");

            // User manually cancels wishlist reservation by clicking #1 again -> pauses match
            Assert(!await app.Swap(81) && app.Reserved == 0 && app.WishlistPausedForMatch,
                "manually cancelling wishlist reservation pauses current match");
            now += 5000;
            await app.Poll();
            Assert(app.Reserved == 0 && client.swaps == 1,
                "remains paused across polls after manual cancellation");

            // Entering next ChampSelect resets pause automatically
            client.Session.phase = "Lobby";
            await app.Poll();
            Assert(!app.WishlistPausedForMatch, "leaving ChampSelect clears match pause");
            client.Session.phase = "ChampSelect";
            client.Heroes = new[] { 103, 81 };
            gate = new TaskCompletionSource<bool>();
            await app.Poll();
            Assert(!app.WishlistPausedForMatch && app.Reserved == 81 && app.ReservedByWishlist,
                "new ChampSelect automatically re-arms wishlist");
            app.Dispose();
        }

        // 3. Anti-loop / anti-spam protection on repeated failures for unchanged bench entry
        // 3a: 4xx error skips entry immediately and falls back to #2
        client = new Tests { Heroes = new[] { 103, 81, 222 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        client.swapErrorForHero = id => id == 81 ? 403 : 0; // 81 rejected (e.g. unowned) and stays on bench
        prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 0, DelayMaxMs = 0, Wishlist = new[] { 81, 222 }, AutoWishlist = false };
        now = 20000;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            await app.Poll();
            now += 5000; // both ready
            prefs.AutoWishlist = true;
            app.UpdateWishlist();
            for (int i = 0; i < 40 && app.Current != 222; i++) await Task.Delay(5);
            Assert(app.Current == 222 && client.swaps == 2,
                "4xx on #1 immediately skips unchanged entry and falls back to #2");
            // Further polls while #1 stays on bench must NOT spam #1 again
            now += 20000;
            await app.Poll();
            await app.Poll();
            Assert(app.Current == 222 && client.swaps == 2,
                "unchanged 4xx-rejected #1 entry is never retried across polls");
        }

        // 3b: 5xx repeated failure on same bench entry enforces cooldown and caps retries at 2
        client = new Tests { Heroes = new[] { 103, 81 }, failSwap = true };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 0, DelayMaxMs = 0, Wishlist = new[] { 81 }, AutoWishlist = false };
        now = 50000;
        var errLogs = new List<string>();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            app.Log = (msg, err) => { if (err) errLogs.Add(msg); };
            await app.Poll();
            now += 5000;
            prefs.AutoWishlist = true;
            app.UpdateWishlist();
            for (int i = 0; i < 40 && client.swaps < 1; i++) await Task.Delay(5);
            Assert(client.swaps == 1, "first 5xx attempt executed once");

            // Within 5s failure cooldown: repeated polls do NOT retry
            now += 2000;
            await app.Poll();
            await app.Poll();
            Assert(client.swaps == 1, "5xx failure cooldown suppresses immediate retries");

            // After 5s cooldown: second attempt fails and permanently skips current bench entry
            now += 4000;
            await app.Poll();
            for (int i = 0; i < 40 && client.swaps < 2; i++) await Task.Delay(5);
            Assert(client.swaps == 2 && errLogs.Any(m => m.Contains("跳过")),
                "second 5xx failure skips unchanged bench entry");

            // Even 60s later across many polls, unchanged entry is NOT spammed
            now += 60000;
            await app.Poll();
            await app.Poll();
            await app.Poll();
            Assert(client.swaps == 2, "permanently skipped bench entry causes zero further API calls");

            // If 81 leaves bench and later re-enters as a new bench entry, it is eligible again
            client.Heroes = new[] { 103 };
            await app.Poll();
            client.failSwap = false;
            client.Heroes = new[] { 103, 81 };
            await app.Poll();
            for (int i = 0; i < 40 && app.Current != 81; i++) await Task.Delay(5);
            Assert(app.Current == 81 && client.swaps == 3,
                "re-appearing hero gets a fresh bench entry and swaps cleanly");
        }
    }

    sealed class SyncThrowSwapClient : Demo
    {
        public override Task Swap(int id)
        {
            throw new ClientError(503);
        }
    }

    sealed class ActionDisposable : IDisposable
    {
        Action onDispose;
        public ActionDisposable(Action onDispose) { this.onDispose = onDispose; }
        public void Dispose()
        {
            var act = Interlocked.Exchange(ref onDispose, null);
            if (act != null) act();
        }
    }

    static async Task TestSwapDispatchBeforeUiRefresh()
    {
        // 1. Manual reservation expiry dispatches HTTP Swap BEFORE any UI Changed() (no double render)
        var client = new Tests { Heroes = new[] { 103, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 30, DelayMaxMs = 30 };
        long now = 1000;
        var delayGate = new TaskCompletionSource<bool>();
        var trace = new List<string>();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                using (ct.Register(() => delayGate.TrySetCanceled()))
                    await delayGate.Task;
                now += ms;
            };
            await app.Poll();

            client.pending = new TaskCompletionSource<bool>();
            var swap = app.Swap(81);
            Assert(app.Reserved == 81 && client.swaps == 0, "manual reservation armed before trace");

            app.Changed = () => trace.Add("changed:res=" + app.Reserved + ":pen=" + app.Pending);
            client.onSwapStart = id => trace.Add("swap:" + id + ":res=" + app.Reserved + ":pen=" + app.Pending);

            delayGate.SetResult(true);
            for (int i = 0; i < 40 && trace.Count < 2; i++) await Task.Delay(5);
            Assert(trace.Count == 2 &&
                trace[0] == "swap:81:res=0:pen=81" &&
                trace[1] == "changed:res=0:pen=81",
                "manual reservation dispatches Swap before single UI refresh: " + String.Join(" -> ", trace));

            client.pending.SetResult(true);
            Assert(await swap && app.Current == 81 && app.Pending == 0 && trace.Last() == "changed:res=0:pen=0",
                "manual reservation completes and notifies UI cleanly after confirmation");
        }

        // 2. Wishlist reservation expiry dispatches Swap before single UI refresh
        client = new Tests { Heroes = new[] { 103, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 20, DelayMaxMs = 20, Wishlist = new[] { 81 }, AutoWishlist = true };
        now = 2000;
        delayGate = new TaskCompletionSource<bool>();
        trace.Clear();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                using (ct.Register(() => delayGate.TrySetCanceled()))
                    await delayGate.Task;
                now += ms;
            };
            await app.Poll();
            Assert(app.Reserved == 81 && app.ReservedByWishlist && client.swaps == 0, "wishlist reservation armed");

            client.pending = new TaskCompletionSource<bool>();
            app.Changed = () => trace.Add("changed:res=" + app.Reserved + ":pen=" + app.Pending);
            client.onSwapStart = id => trace.Add("swap:" + id + ":res=" + app.Reserved + ":pen=" + app.Pending);

            delayGate.SetResult(true);
            for (int i = 0; i < 40 && trace.Count < 2; i++) await Task.Delay(5);
            Assert(trace.Count == 2 &&
                trace[0] == "swap:81:res=0:pen=81" &&
                trace[1] == "changed:res=0:pen=81",
                "wishlist reservation dispatches Swap before single UI refresh: " + String.Join(" -> ", trace));

            client.pending.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 81; i++) await Task.Delay(5);
            Assert(app.Current == 81 && app.Pending == 0, "wishlist reservation completed");
        }

        // 3. Immediate ready wishlist hero on Select event dispatches Swap before HandleEvent UI refresh
        client = new Tests { Heroes = new[] { 103, 222 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 20, DelayMaxMs = 20, Wishlist = new[] { 103, 222 }, AutoWishlist = false };
        now = 3000;
        trace.Clear();
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            await app.Poll();
            now += 5000; // 222 is now ready (0ms cooldown)
            prefs.Wishlist = new[] { 222 };
            prefs.AutoWishlist = true;
            client.pending = new TaskCompletionSource<bool>();
            app.Changed = () => trace.Add("changed:pen=" + app.Pending);
            client.onSwapStart = id => trace.Add("swap:" + id + ":pen=" + app.Pending);

            app.HandleEvent(new ClientEvent {
                Kind = EventKind.Select,
                Select = await client.Select()
            });
            Assert(trace.Count == 2 && trace[0] == "swap:222:pen=222" && trace[1] == "changed:pen=222",
                "ready wishlist hero on Select event dispatches Swap before UI render: " + String.Join(" -> ", trace));
            client.pending.SetResult(true);
            for (int i = 0; i < 40 && app.Current != 222; i++) await Task.Delay(5);
            Assert(app.Current == 222 && app.Pending == 0, "immediate wishlist swap completed");
        }

        // 4. Wishlist reservation aborted at wake-up (AutoWishlist turned off) still notifies UI to clear badge
        client = new Tests { Heroes = new[] { 103, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 20, DelayMaxMs = 20, Wishlist = new[] { 81 }, AutoWishlist = true };
        now = 4000;
        delayGate = new TaskCompletionSource<bool>();
        int changedAfterDisable = 0;
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = async (ms, ct) => {
                using (ct.Register(() => delayGate.TrySetCanceled()))
                    await delayGate.Task;
                now += ms;
            };
            await app.Poll();
            Assert(app.Reserved == 81 && app.ReservedByWishlist, "wishlist reserved before disable");
            app.Changed = () => changedAfterDisable++;
            prefs.AutoWishlist = false;
            delayGate.SetResult(true);
            for (int i = 0; i < 40 && app.Reserved != 0; i++) await Task.Delay(5);
            Assert(app.Reserved == 0 && client.swaps == 0 && changedAfterDisable == 1,
                "aborted wishlist wake-up still triggers single UI refresh");
        }

        // 5. Synchronous throw from connection.Swap(id) preserves Pending=0, throttle, error log, and Changed()
        var syncThrow = new SyncThrowSwapClient { Heroes = new[] { 103, 81 } };
        syncThrow.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        prefs = new Options { AutoAccept = false, DelaySwap = false };
        now = 5000;
        int syncThrowChanged = 0;
        var syncErrors = new List<string>();
        using (var app = new Engine(() => syncThrow, prefs))
        {
            app.NowMs = () => now;
            app.Log = (msg, err) => { if (err) syncErrors.Add(msg); };
            await app.Poll();
            app.Changed = () => syncThrowChanged++;
            Assert(!await app.Swap(81) && app.Pending == 0 && app.SwapWaitMs == 1000 &&
                syncThrowChanged >= 1 && syncErrors.Any(m => m.Contains("HTTP 503")),
                "synchronous throw from connection.Swap resets Pending, enforces throttle and notifies UI");
        }
    }

    static async Task TestHighResolutionTimerScopeAndInjection()
    {
        // 1. Reference counting, double-dispose idempotency, and failure fallback on HighResolutionTimerScope
        var origBegin = HighResolutionTimerScope.BeginPeriod;
        var origEnd = HighResolutionTimerScope.EndPeriod;
        try
        {
            int beginCalls = 0, endCalls = 0;
            uint lastBegin = 0, lastEnd = 0;
            HighResolutionTimerScope.BeginPeriod = p => { beginCalls++; lastBegin = p; return 0; };
            HighResolutionTimerScope.EndPeriod = p => { endCalls++; lastEnd = p; return 0; };

            var s1 = HighResolutionTimerScope.Acquire();
            Assert(beginCalls == 1 && lastBegin == 1 && endCalls == 0 && HighResolutionTimerScope.ActiveCount == 1,
                "first Acquire invokes timeBeginPeriod(1)");
            var s2 = HighResolutionTimerScope.Acquire();
            Assert(beginCalls == 1 && endCalls == 0 && HighResolutionTimerScope.ActiveCount == 2,
                "nested Acquire increments refcount without duplicate timeBeginPeriod");
            s1.Dispose();
            s1.Dispose(); // idempotent double-dispose
            Assert(endCalls == 0 && HighResolutionTimerScope.ActiveCount == 1,
                "disposing one nested scope (even twice) keeps period active");
            s2.Dispose();
            Assert(endCalls == 1 && lastEnd == 1 && HighResolutionTimerScope.ActiveCount == 0,
                "disposing final scope invokes timeEndPeriod(1) once");

            // Non-zero return / missing DLL degrades cleanly without calling EndPeriod
            beginCalls = endCalls = 0;
            HighResolutionTimerScope.BeginPeriod = p => { beginCalls++; return 97; };
            using (HighResolutionTimerScope.Acquire())
            {
                Assert(beginCalls == 1 && HighResolutionTimerScope.ActiveCount == 1,
                    "failed timeBeginPeriod falls back without throwing");
            }
            Assert(endCalls == 0 && HighResolutionTimerScope.ActiveCount == 0,
                "failed timeBeginPeriod does not call timeEndPeriod on dispose");

            beginCalls = endCalls = 0;
            HighResolutionTimerScope.BeginPeriod = p => { beginCalls++; throw new DllNotFoundException("winmm"); };
            using (HighResolutionTimerScope.Acquire())
            {
                Assert(beginCalls == 1 && HighResolutionTimerScope.ActiveCount == 1,
                    "DllNotFoundException falls back safely");
            }
            Assert(endCalls == 0 && HighResolutionTimerScope.ActiveCount == 0,
                "DllNotFoundException never calls timeEndPeriod");
        }
        finally
        {
            HighResolutionTimerScope.BeginPeriod = origBegin;
            HighResolutionTimerScope.EndPeriod = origEnd;
        }

        // Real winmm.dll smoke check
        using (HighResolutionTimerScope.Acquire())
        {
            Assert(HighResolutionTimerScope.ActiveCount == 1, "real HighResolutionTimerScope acquires cleanly");
        }
        Assert(HighResolutionTimerScope.ActiveCount == 0, "real HighResolutionTimerScope releases cleanly");

        // 2. Engine with injected fake clock/DelayAsync does NOT acquire system timer scope
        var client = new Tests { Heroes = new[] { 103, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options { AutoAccept = false, DelaySwap = true, DelayMinMs = 20, DelayMaxMs = 20 };
        long now = 1000;
        int acquired = 0, disposed = 0;
        Func<IDisposable> fakeTimerFactory = () => {
            acquired++;
            return new ActionDisposable(() => disposed++);
        };
        using (var app = new Engine(() => client, prefs))
        {
            app.NowMs = () => now;
            app.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
            app.AcquireReservationTimer = fakeTimerFactory;
            await app.Poll();
            Assert(await app.Swap(81) && acquired == 0 && disposed == 0,
                "injected DelayAsync/NowMs skips real HighResolutionTimerScope");
        }

        // 3. Engine with real default clock/DelayAsync acquires and releases scope even on cancellation (manual & wishlist)
        client = new Tests { Heroes = new[] { 103, 81 } };
        client.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        using (var app = new Engine(() => client, prefs))
        {
            app.AcquireReservationTimer = fakeTimerFactory;
            await app.Poll();
            var manualRes = app.Swap(81);
            Assert(app.Reserved == 81 && acquired == 1 && disposed == 0,
                "real-clock manual reservation acquires high-res timer scope");
            app.CancelReservation();
            Assert(!await manualRes && acquired == 1 && disposed == 1,
                "cancelling manual reservation disposes high-res timer scope");

            // Wishlist reservation with real clock also pairs acquire & dispose cleanly on cancel
            prefs.Wishlist = new[] { 81 };
            prefs.AutoWishlist = true;
            app.ResumeWishlistForMatch();
            Assert(app.Reserved == 81 && app.ReservedByWishlist && acquired == 2 && disposed == 1,
                "real-clock wishlist reservation acquires high-res timer scope");
            app.CancelReservation();
            for (int i = 0; i < 40 && disposed < 2; i++) await Task.Delay(5);
            Assert(acquired == 2 && disposed == 2,
                "cancelling wishlist reservation disposes high-res timer scope");
        }
    }

    static async Task TestChampSelectFastWsReconnectAndPollingFallback()
    {
        var evClient = new EventDemoClient();
        evClient.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
        var prefs = new Options { AutoAccept = false };
        long fakeNow = 10000;
        var pollDelays = new List<int>();
        TaskCompletionSource<bool> activeDelayGate = null;

        using (var app = new Engine(() => evClient, prefs))
        {
            app.NowMs = () => fakeNow;
            app.WsRetryMs = 15000;
            app.ChampSelectWsRetryMs = 2000;
            app.DelayAsync = async (ms, ct) => {
                pollDelays.Add(ms);
                var gate = new TaskCompletionSource<bool>();
                activeDelayGate = gate;
                using (ct.Register(() => gate.TrySetCanceled()))
                    await gate.Task;
                fakeNow += ms;
            };

            var runTask = app.Run();
            for (int i = 0; i < 40 && !app.UsingEvents; i++) await Task.Delay(10);
            Assert(app.UsingEvents && !app.PollingFallback && evClient.OpenCalls == 1,
                "ChampSelect starts on WebSocket without polling fallback");

            // Drop WS in ChampSelect -> PollingFallback=true, polls every 1000ms, retries WS at 2000ms (not 15000ms)
            evClient.FailOpen = true;
            evClient.Stream.Fail(new IOException("WS dropped in ChampSelect"));
            for (int i = 0; i < 40 && pollDelays.Count < 1; i++) await Task.Delay(10);
            Assert(!app.UsingEvents && app.PollingFallback && pollDelays[0] == 1000 && evClient.OpenCalls == 1,
                "ChampSelect WS drop enters PollingFallback with 1000ms poll interval");

            // 1st poll delay (+1000ms -> elapsed 1000ms < 2000ms): stays in polling fallback without calling OpenEvents yet
            activeDelayGate.TrySetResult(true);
            for (int i = 0; i < 40 && pollDelays.Count < 2; i++) await Task.Delay(10);
            Assert(app.PollingFallback && evClient.OpenCalls == 1 && pollDelays[1] == 1000,
                "1000ms after ChampSelect WS drop still waits before retry");

            // 2nd poll delay (+1000ms -> elapsed 2000ms >= ChampSelectWsRetryMs): reconnects WS and clears PollingFallback
            evClient.FailOpen = false;
            activeDelayGate.TrySetResult(true);
            for (int i = 0; i < 40 && !app.UsingEvents; i++) await Task.Delay(10);
            Assert(app.UsingEvents && !app.PollingFallback && evClient.OpenCalls == 2,
                "ChampSelect reconnects WS after 2000ms backoff and clears PollingFallback");

            // Drop WS in Lobby (15000ms backoff) -> entering ChampSelect accelerates reconnect immediately
            evClient.Session = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
            evClient.Stream.Push(new ClientEvent { Kind = EventKind.Flow, Flow = evClient.Session });
            for (int i = 0; i < 40 && app.Phase != "Lobby"; i++) await Task.Delay(10);
            Assert(app.Phase == "Lobby" && app.WsRetryIntervalMs() == 15000,
                "non-ChampSelect keeps gentler 15000ms WS retry interval");

            pollDelays.Clear();
            evClient.FailOpen = true;
            evClient.Stream.Fail(new IOException("WS dropped in Lobby"));
            for (int i = 0; i < 40 && pollDelays.Count < 1; i++) await Task.Delay(10);
            Assert(app.PollingFallback && pollDelays[0] == 3000 && evClient.OpenCalls == 2,
                "Lobby WS drop enters PollingFallback with 3000ms poll interval");

            // Lobby advances 3000ms (< 15000ms) while client enters ChampSelect -> next cycle retries WS right away
            evClient.Session = new Flow { phase = "ChampSelect", gameData = new GameData { queue = new QueueInfo { id = 2400 } } };
            evClient.FailOpen = false;
            activeDelayGate.TrySetResult(true);
            for (int i = 0; i < 40 && pollDelays.Count < 2; i++) await Task.Delay(10);
            Assert(app.Phase == "ChampSelect" && app.WsRetryIntervalMs() == 2000 && pollDelays[1] == 1000,
                "entering ChampSelect via polling shrinks WS retry interval to 2000ms");

            activeDelayGate.TrySetResult(true);
            for (int i = 0; i < 40 && !app.UsingEvents; i++) await Task.Delay(10);
            Assert(app.UsingEvents && !app.PollingFallback && evClient.OpenCalls == 3,
                "entering ChampSelect accelerates WS reconnect without waiting full 15s Lobby backoff");

            app.Dispose();
            await runTask;
        }
    }

    async Task Run()
    {
        var prefs = new Options();
        Assert(prefs.AutoAccept && prefs.DelaySwap &&
            prefs.DelayMinMs == 120 && prefs.DelayMaxMs == 200,
            "defaults include DelaySwap=true and DelayMinMs/DelayMaxMs=120/200");
        var config = Path.GetTempFileName();
        try
        {
            prefs.AutoAccept = false;
            prefs.DelaySwap = false;
            prefs.DelayMinMs = 80;
            prefs.DelayMaxMs = 260;
            prefs.Save(config);
            var saved = Options.Read(config);
            Assert(!saved.AutoAccept && !saved.DelaySwap &&
                saved.DelayMinMs == 80 && saved.DelayMaxMs == 260,
                "save and reload DelaySwap and custom DelayMinMs/DelayMaxMs");

            // Normalization: min > max and out-of-range clamping on Read/Save
            File.WriteAllText(config, "{\"DelayMinMs\":350,\"DelayMaxMs\":150}");
            var swappedRange = Options.Read(config);
            Assert(swappedRange.DelayMinMs == 150 && swappedRange.DelayMaxMs == 350,
                "Options.Read normalizes min > max");

            File.WriteAllText(config, "{\"DelayMinMs\":-50,\"DelayMaxMs\":5000}");
            var clamped = Options.Read(config);
            Assert(clamped.DelayMinMs == 0 && clamped.DelayMaxMs == 1000,
                "Options.Read clamps delay bounds to [0, 1000]");

            // Legacy settings.json without DelaySwap/DelayMinMs/DelayMaxMs defaults cleanly
            File.WriteAllText(config, "{\"Mayhem\":true,\"Aram\":true,\"Pinned\":true}");
            var legacy = Options.Read(config);
            Assert(legacy.AutoAccept && legacy.Pinned && legacy.DelaySwap && !legacy.AutoReturn &&
                legacy.DelayMinMs == 120 && legacy.DelayMaxMs == 200,
                "legacy settings without delay fields default to true and 120/200");
            foreach (var pair in new[] { new { Mayhem=true, Aram=false }, new { Mayhem=false, Aram=true },
                new { Mayhem=false, Aram=false } })
            {
                File.WriteAllText(config, new JavaScriptSerializer().Serialize(pair));
                Assert(!Options.Read(config).AutoAccept, "legacy disabled queue keeps shared auto-accept off");
            }
            File.WriteAllText(config, "{\"AutoAccept\":true,\"Mayhem\":false,\"Aram\":false,\"AutoReturn\":true,\"AutoCreateLobby\":true}");
            var migrated = Options.Read(config);
            Assert(migrated.AutoAccept && migrated.AutoReturn, "shared switch overrides legacy fields");
            migrated.Save(config);
            string json = File.ReadAllText(config);
            Assert(json.Contains("AutoAccept") && !json.Contains("Mayhem") && !json.Contains("Aram"),
                "saved settings only contain the shared accept switch");
            Assert(!json.Contains("AutoCreateLobby"), "legacy auto-create setting is ignored and removed on save");

            File.WriteAllText(config, "{");
            var corrupt = Options.Read(config);
            Assert(!corrupt.AutoAccept && corrupt.DelaySwap && !corrupt.AutoReturn &&
                corrupt.DelayMinMs == 120 && corrupt.DelayMaxMs == 200,
                "corrupt config fails closed with DelaySwap=true and 120/200");
        }
        finally { File.Delete(config); }

        prefs = new Options();
        long fakeNow = 0;
        var queue = Session.gameData.queue;
        using (var app = new Engine(() => this, prefs))
        {
            app.NowMs = () => fakeNow;
            app.DelayAsync = (ms, ct) => { fakeNow += ms; return Task.FromResult(0); };

            Session.phase = "ReadyCheck";
            prefs.AutoAccept = false;
            queue.id = 2400; await app.Poll();
            queue.id = 450; await app.Poll();
            Assert(accepts == 0, "shared switch disables both ARAM queues");
            prefs.AutoAccept = true;
            Session.gameData.isCustomGame = true; await app.Poll();
            Session.gameData.isCustomGame = false;
            queue.id = 420; await app.Poll();
            queue.id = 0; await app.Poll();
            Assert(accepts == 0, "custom, ranked and unknown ignored");
            queue.id = 2400;
            Check.playerResponse = "Accepted"; await app.Poll();
            Check.playerResponse = "Declined"; await app.Poll();
            Check.playerResponse = "None"; Check.state = "Completed"; await app.Poll();
            Assert(accepts == 0, "previous responses and ended checks ignored");
            Check.state = "InProgress";
            onCheck = () => prefs.AutoAccept = false; await app.Poll();
            prefs.AutoAccept = true; onCheck = () => queue.id = 450; await app.Poll();
            Assert(accepts == 0, "queue or switch changed while waiting");
            queue.id = 2400; onCheck = null;
            await app.Poll(); await app.Poll();
            Assert(accepts == 1, "mayhem accepted once");
            Session.phase = "Matchmaking"; await app.Poll();
            Session.phase = "ReadyCheck"; queue.id = 450;
            await app.Poll();
            Assert(accepts == 2, "same switch accepts regular ARAM on the next match");
            Session.phase = "Matchmaking"; await app.Poll();
            Session.phase = "ReadyCheck"; failAccept = true;
            await app.Poll(); await app.Poll();
            Assert(accepts == 3, "no retry on 409");
            Session.phase = "ChampSelect"; queue.id = 420; await app.Poll();
            Assert(!await app.Swap(81) && swaps == 0 && app.Bench.Length == 0, "no swaps in ranked");
            queue.id = 450; await app.Poll();
            Assert(!await app.Swap(1000) && swaps == 0, "invalid hero rejected");
            pending = new TaskCompletionSource<bool>();
            var first = app.Swap(81);
            Assert(!await app.Swap(99) && swaps == 1, "concurrent click rejected");
            pending.SetResult(true);
            Assert(await first && app.Current == 81 && app.Bench[0] == 103, "swap and refresh");
            fakeNow += 1000;
            unavailable = true; queue.id = 2400; await app.Poll();
            Assert(!await app.Swap(222) && app.Pending == 0, "teammate took the hero");
            Session.phase = "InProgress"; await app.Poll();
            Assert(app.Current == 0 && app.Bench.Length == 0, "cleared after selection");
        }
        bool fail = true;
        using (var app = new Engine(() => { if (fail) throw new ClientError(-3); return this; }, prefs))
        {
            await app.Poll(); Assert(app.Error == -3, "access diagnostic");
            fail = false; await app.Poll(); Assert(app.Error == 0, "reconnected");
        }

        TestLaunchCommand();
        await TestTlsScope();
        await TestWampFragmentationAndParsing();
        await TestWebSocketEventDrivenAndDegradation();
        await TestClickAfterInitialPhaseChange();
        await TestInitialPicks();
        await TestBenchCooldownReservationAndThrottle();
        await TestEarlySwapTiming();
        await TestSwapTiming();
        await TestAutoAcceptHumanDelayAndRevalidation();
        await TestLiveAcceptToggle();
        await TestCreateLobby();
        await TestAutoReturn();
        await TestEarlyReturn();
        await TestPendingSwapWsEventsAndConflictRecovery();
        await TestDisposeDuringDiscovery();
        await TestReservationRespectsSwapThrottle();
        await TestWsInitialPollNonBlockingAndStaleEventProtection();
        await TestTransient404AndLobbyCheckInvalidation();
        await TestWsSubscribeTimeout();
        await TestBoundariesAndEdgeCases();
        TestWindowPlacementAndOptions();
        TestFloating();
        TestWishlistOptionsSerialization();
        TestCopyChampionNameFlow();
        await TestWishlistAutoSwapAndUpgrading();
        await TestWishlistPurePrioritySwitchAndFallback();
        await TestWishlistManualOverridePauseAndAntiLoop();
        await TestSwapDispatchBeforeUiRefresh();
        await TestHighResolutionTimerScopeAndInjection();
        await TestChampSelectFastWsReconnectAndPollingFallback();
        TestUpdaterOptionsAndParsing();
        TestUpdaterUrlWhitelistAndCleanup();
        await TestUpdaterEndToEndHttpAndVerification();
        TestUpdaterReplacementScriptAndRollback();
        await TestAutoExitOptionsAndBehavior();
        TestAppManifest();
        TestFocusVisibleXamlContract();
    }

    static void TestFloating()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "{\"AutoAccept\":false,\"DelayMinMs\":35}");
            var legacy = Options.Read(file);
            var f = legacy.Floating;
            Assert(!f.Enabled && !f.Vertical && f.Topmost && f.Snap && !f.Locked && f.HoverOpaque && f.Notices &&
                !f.SelectOnly && f.Size == 44 && f.Opacity == 95, "upgrades preserve full mode and floating defaults");
            File.WriteAllText(file, "{\"AutoAccept\":true,\"DelayMinMs\":35,\"Floating\":{\"Locked\":true,\"Size\":33,\"Opacity\":-1,\"Topmost\":\"bad\",\"Row\":{\"X\":12}}}");
            var bad = Options.Read(file);
            Assert(bad.AutoAccept && bad.DelayMinMs == 35 && bad.Floating.Locked && bad.Floating.Topmost &&
                bad.Floating.Size == 44 && bad.Floating.Opacity == 95 && bad.Floating.Row == null,
                "bad floating fields are isolated from other preferences");
            legacy.WindowX = -240; legacy.WindowY = 180;
            f.Enabled = f.Vertical = true;
            f.Row = new BenchAnchor { X = -1100, Y = 70 };
            f.Column = new BenchAnchor { X = -9, Y = -8, Right = true, Bottom = true };
            legacy.Save(file);
            var saved = Options.Read(file);
            Assert(saved.WindowX == -240 && saved.WindowY == 180 && saved.Floating.Enabled && saved.Floating.Vertical &&
                saved.Floating.Row.X == -1100 && saved.Floating.Anchor.Bottom && saved.Floating.Anchor.X == -9,
                "full, row and column positions round-trip independently");
        }
        finally { File.Delete(file); }

        foreach (uint dpi in new uint[] { 96, 120, 144, 168, 192 })
        {
            var area = new PixelRect(-1250, -777, -30, -47);
            var screen = new MonitorBounds(area, dpi, dpi);
            foreach (bool vertical in new[] { false, true })
            foreach (int size in FloatingOptions.Sizes)
            foreach (int count in new[] { 0, 1, 2, 5, 10, 12 })
            {
                var f = new FloatingOptions { Size = size, Vertical = vertical };
                var small = BenchLayout.Measure(screen, f, 1);
                small.Place(screen, area.Right, area.Bottom);
                var layout = BenchLayout.Measure(screen, f, count);
                layout.Restore(screen, small.Capture(screen));
                var r = layout.Rect;
                if (r.Left < area.Left || r.Top < area.Top || r.Right != area.Right || r.Bottom != area.Bottom ||
                    layout.Portrait < 32 || layout.Portrait > size || layout.Viewport < 1)
                    throw new Exception("Floating anchor/DPI mismatch: " + dpi + "/" + count + "/" + size);
                layout.Restore(screen, new BenchAnchor { X = Int32.MinValue, Y = Int32.MaxValue, Right = true });
                if (layout.Rect.Left != area.Left || layout.Rect.Bottom != area.Bottom) throw new Exception("Disconnected monitor");
            }
            int edge = 0, pad = (int)Math.Round(8 * dpi / 96.0);
            Assert(BenchLayout.SnapAxis(12 * (int)dpi / 96, 0, 500, dpi, ref edge) == pad &&
                BenchLayout.SnapAxis(20 * (int)dpi / 96, 0, 500, dpi, ref edge) == pad &&
                BenchLayout.SnapAxis(20 * (int)dpi / 96 + 1, 0, 500, dpi, ref edge) > pad &&
                BenchLayout.SnapAxis(500, 0, 500, dpi, ref edge) == 500 - pad, "floating snap hysteresis at " + dpi + " DPI");
        }
        var tight = BenchLayout.Measure(new MonitorBounds(new PixelRect(0,0,800,720),192,192),
            new FloatingOptions { Vertical = true }, 12);
        Assert(tight.Portrait == 32 && tight.Viewport < 12 * 38 - 6, "shrink before scrolling one axis");
    }

    static void TestAppManifest()
    {
        string manifestPath = Path.Combine("src", "app.manifest");
        Assert(File.Exists(manifestPath), "src/app.manifest exists at repository root");
        var doc = new XmlDocument();
        doc.Load(manifestPath);

        var idNode = doc.SelectSingleNode("/*[local-name()='assembly']/*[local-name()='assemblyIdentity']");
        var levelNode = doc.SelectSingleNode("//*[local-name()='requestedExecutionLevel']");
        var dpiNode = doc.SelectSingleNode("//*[local-name()='dpiAwareness']");

        Assert(idNode != null && levelNode != null && dpiNode != null,
            "src/app.manifest defines assemblyIdentity, requestedExecutionLevel, and dpiAwareness");

        string manifestVersion = idNode.Attributes["version"] != null ? idNode.Attributes["version"].Value : "";
        string level = levelNode.Attributes["level"] != null ? levelNode.Attributes["level"].Value : "";
        string uiAccess = levelNode.Attributes["uiAccess"] != null ? levelNode.Attributes["uiAccess"].Value : "";
        string dpi = dpiNode.InnerText != null ? dpiNode.InnerText.Trim() : "";

        Assert(level == "requireAdministrator" && uiAccess == "false",
            "src/app.manifest requests requireAdministrator with uiAccess=false");
        Assert(dpi.IndexOf("PerMonitorV2", StringComparison.Ordinal) >= 0,
            "src/app.manifest declares PerMonitorV2 dpiAwareness");

        string appSource = File.ReadAllText(Path.Combine("src", "App.cs"), Encoding.UTF8);
        var asmMatch = Regex.Match(appSource, @"\[assembly:\s*AssemblyVersion\(""(\d+\.\d+\.\d+\.\d+)""\)\]");
        var fileMatch = Regex.Match(appSource, @"\[assembly:\s*AssemblyFileVersion\(""(\d+\.\d+\.\d+\.\d+)""\)\]");
        Assert(asmMatch.Success && fileMatch.Success &&
            manifestVersion == asmMatch.Groups[1].Value &&
            manifestVersion == fileMatch.Groups[1].Value,
            "src/app.manifest version matches AssemblyVersion and AssemblyFileVersion (" + manifestVersion + ")");
    }

    static void TestFocusVisibleXamlContract()
    {
        string xamlPath = Path.Combine("src", "Main.xaml");
        Assert(File.Exists(xamlPath), "src/Main.xaml exists for focus-visible contract check");
        var doc = new XmlDocument();
        doc.Load(xamlPath);

        string[] gatedStyleKeys = {
            "Action", "TitleBarAction", "TitleBarCloseAction", "SecondaryPill",
            "DangerAction", "QuietStatusAction", "PrimaryAction", "LogText"
        };
        foreach (string key in gatedStyleKeys)
        {
            var style = doc.SelectSingleNode("//*[local-name()='Style' and @*[local-name()='Key']='" + key + "']");
            Assert(style != null, "Main.xaml defines style " + key);
            var bareTriggers = style.SelectNodes(".//*[local-name()='Trigger' and @Property='IsKeyboardFocused']");
            Assert(bareTriggers == null || bareTriggers.Count == 0,
                "Style " + key + " has no bare IsKeyboardFocused trigger (must use FocusCue.ShowFocusVisual)");
            var gatedMulti = style.SelectNodes(
                ".//*[local-name()='MultiTrigger' and " +
                ".//*[local-name()='Condition' and @Property='IsKeyboardFocused' and @Value='True'] and " +
                ".//*[local-name()='Condition' and @Property='local:FocusCue.ShowFocusVisual' and @Value='True']]");
            Assert(gatedMulti != null && gatedMulti.Count >= 1,
                "Style " + key + " gates focus visual with IsKeyboardFocused + FocusCue.ShowFocusVisual");
        }

        // Implicit CheckBox style must also gate with FocusCue.ShowFocusVisual
        var checkBoxStyle = doc.SelectSingleNode("//*[local-name()='Style' and @TargetType='CheckBox' and not(@*[local-name()='Key'])]");
        Assert(checkBoxStyle != null, "Main.xaml defines implicit CheckBox style");
        var checkBoxBare = checkBoxStyle.SelectNodes(".//*[local-name()='Trigger' and @Property='IsKeyboardFocused']");
        Assert(checkBoxBare == null || checkBoxBare.Count == 0,
            "CheckBox style has no bare IsKeyboardFocused trigger");
        var checkBoxMulti = checkBoxStyle.SelectNodes(
            ".//*[local-name()='MultiTrigger' and " +
            ".//*[local-name()='Condition' and @Property='IsKeyboardFocused' and @Value='True'] and " +
            ".//*[local-name()='Condition' and @Property='local:FocusCue.ShowFocusVisual' and @Value='True']]");
        Assert(checkBoxMulti != null && checkBoxMulti.Count >= 1,
            "CheckBox style gates focus visual with IsKeyboardFocused + FocusCue.ShowFocusVisual");

        // Implicit TextBox style intentionally retains bare IsKeyboardFocused trigger for text input border
        var textBoxStyle = doc.SelectSingleNode("//*[local-name()='Style' and @TargetType='TextBox' and not(@*[local-name()='Key'])]");
        Assert(textBoxStyle != null, "Main.xaml defines implicit TextBox style");
        var textBoxFocus = textBoxStyle.SelectNodes(".//*[local-name()='Trigger' and @Property='IsKeyboardFocused' and @Value='True']");
        Assert(textBoxFocus != null && textBoxFocus.Count >= 1,
            "TextBox style retains active input border on IsKeyboardFocused");

        // Title bar buttons use dedicated TitleBarAction / TitleBarCloseAction styles
        foreach (string name in new[] { "FloatBtn", "MoreBtn", "Pin", "Minimize" })
        {
            var btn = doc.SelectSingleNode("//*[@*[local-name()='Name']='" + name + "']");
            Assert(btn != null && btn.Attributes["Style"] != null && btn.Attributes["Style"].Value.Contains("TitleBarAction"),
                "Title bar button " + name + " uses TitleBarAction");
        }
        var exitBtn = doc.SelectSingleNode("//*[@*[local-name()='Name']='Exit']");
        Assert(exitBtn != null && exitBtn.Attributes["Style"] != null && exitBtn.Attributes["Style"].Value.Contains("TitleBarCloseAction"),
            "Title bar Exit button uses TitleBarCloseAction");

        // Delay capsule & preset buttons use SecondaryPill (focus-visible gated)
        foreach (string name in new[] { "DelayBtn", "DelayPreset0", "DelayPresetFast", "DelayPresetDefault" })
        {
            var btn = doc.SelectSingleNode("//*[@*[local-name()='Name']='" + name + "']");
            Assert(btn != null && btn.Attributes["Style"] != null && btn.Attributes["Style"].Value.Contains("SecondaryPill"),
                "Delay control " + name + " uses focus-visible gated SecondaryPill style");
        }
    }

    static async Task TestAutoExitOptionsAndBehavior()
    {
        // 1. Options.AutoExit defaults false, serializes cleanly, and stays false on legacy/corrupt config
        var defaults = new Options();
        Assert(!defaults.AutoExit, "Options.AutoExit defaults to false");
        string cfg = Path.GetTempFileName();
        try
        {
            File.WriteAllText(cfg, "{\"AutoAccept\":true,\"AutoReturn\":true,\"Pinned\":true}");
            var legacy = Options.Read(cfg);
            Assert(!legacy.AutoExit, "legacy settings.json without AutoExit defaults to false");

            legacy.AutoExit = true;
            legacy.Save(cfg);
            string raw = File.ReadAllText(cfg);
            var reloaded = Options.Read(cfg);
            Assert(raw.Contains("AutoExit") && reloaded.AutoExit, "Options persists AutoExit=true");

            File.WriteAllText(cfg, "{broken");
            Assert(!Options.Read(cfg).AutoExit, "corrupt settings.json fails closed with AutoExit=false");
        }
        finally { File.Delete(cfg); }

        // 2. Never connected to LCU -> AutoExit=true must NEVER trigger exit
        {
            long now = 1000;
            int exits = 0;
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            using (var engine = new Engine(() => { throw new ClientError(-1); }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                await engine.Poll();
                await Task.Delay(20);
                Assert(exits == 0 && engine.AutoExitState == AutoExitStatus.Idle,
                    "AutoExit never triggers before connecting to LCU at least once");
            }
        }

        // 3. Enabling AutoExit while already disconnected must NOT immediately exit;
        //    it arms on the next connect -> disconnect transition.
        {
            bool online = true;
            long now = 1000;
            int exits = 0;
            var demo = new Demo { Session = new Flow { phase = "Lobby", gameData = new GameData { queue = new QueueInfo { id = 2400 } } } };
            var prefs = new Options { AutoAccept = false, AutoExit = false };
            Func<IClient> discover = () => {
                if (!online) throw new ClientError(-1);
                return demo;
            };
            using (var engine = new Engine(discover, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                Assert(engine.Error == 0, "connected before first disconnect");

                // Disconnect while AutoExit is OFF
                online = false;
                demo.Session = null; // still uses existing client until client fails
            }
            // Use a disconnectable client wrapper so active Poll() throws cleanly on disconnect
            var failClient = new DisconnectableDemo();
            prefs = new Options { AutoAccept = false, AutoExit = false };
            now = 1000;
            exits = 0;
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                Assert(engine.Error == 0, "AutoExit toggle-while-disconnected: initial connect");

                failClient.Disconnected = true;
                await engine.Poll();
                Assert(engine.Error != 0 && exits == 0, "disconnect with AutoExit=false does not trigger exit");

                // User enables AutoExit while disconnected -> must NOT exit immediately
                prefs.AutoExit = true;
                engine.UpdateAutoExit();
                await engine.Poll();
                await Task.Delay(20);
                Assert(exits == 0 && engine.AutoExitState == AutoExitStatus.Idle,
                    "enabling AutoExit while disconnected does not trigger immediate exit");

                // Reconnect, then disconnect again -> now triggers after grace period
                failClient.Disconnected = false;
                await engine.Poll();
                Assert(engine.Error == 0, "reconnected to arm AutoExit");

                failClient.Disconnected = true;
                await engine.Poll();
                Assert(exits == 1 && engine.AutoExitState == AutoExitStatus.Triggered && now >= 7000,
                    "subsequent connect -> disconnect with AutoExit=true triggers after grace period");
            }
        }

        // 4. Connected -> disconnected with game processes exited -> triggers after grace period
        {
            var failClient = new DisconnectableDemo();
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            long now = 5000;
            int exits = 0;
            var logs = new List<string>();
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
                engine.Log = (msg, err) => logs.Add(msg);
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                failClient.Disconnected = true;
                await engine.Poll();
                Assert(exits == 1 && now == 11000 && engine.AutoExitState == AutoExitStatus.Triggered &&
                    logs.Any(m => m.Contains("6 秒后自动退出")),
                    "connected -> disconnected with no game processes triggers auto-exit after full 6000ms grace period");
            }
        }

        // 5. LCU reconnects during grace period -> cancels exit
        {
            var failClient = new DisconnectableDemo();
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            long now = 2000;
            int exits = 0;
            var gate = new TaskCompletionSource<bool>();
            var logs = new List<string>();
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = async (ms, ct) => {
                    using (ct.Register(() => gate.TrySetCanceled()))
                        await gate.Task;
                    now += ms;
                };
                engine.Log = (msg, err) => logs.Add(msg);
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                failClient.Disconnected = true;
                await engine.Poll();
                Assert(engine.AutoExitState == AutoExitStatus.CountingDown && exits == 0,
                    "entered grace countdown on disconnect");

                failClient.Disconnected = false;
                await engine.Poll();
                gate.TrySetResult(true);
                await Task.Delay(20);
                Assert(exits == 0 && engine.AutoExitState == AutoExitStatus.Idle &&
                    logs.Any(m => m.Contains("重新连接") && m.Contains("取消自动退出")),
                    "LCU reconnect during grace period cancels auto-exit cleanly");
            }
        }

        // 6. Low-spec mode: League of Legends match process still running -> does NOT exit until match process also exits
        {
            var failClient = new DisconnectableDemo();
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            long now = 1000;
            int exits = 0;
            bool matchRunning = true;
            var stepGates = new Queue<TaskCompletionSource<bool>>();
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 2000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => matchRunning;
                engine.DelayAsync = async (ms, ct) => {
                    var tcs = new TaskCompletionSource<bool>();
                    stepGates.Enqueue(tcs);
                    using (ct.Register(() => tcs.TrySetCanceled()))
                        await tcs.Task;
                    now += ms;
                };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                failClient.Disconnected = true;
                await engine.Poll();
                Assert(engine.AutoExitState == AutoExitStatus.WaitingForGameExit && exits == 0,
                    "low-spec mode: LCU disconnect while League of Legends runs stays in WaitingForGameExit without exiting");

                // Several poll ticks while match process is still running -> still never exits
                for (int i = 0; i < 3; i++)
                {
                    Assert(stepGates.Count == 1, "low-spec wait tick queued");
                    stepGates.Dequeue().SetResult(true);
                    await Task.Delay(10);
                    Assert(engine.AutoExitState == AutoExitStatus.WaitingForGameExit && exits == 0,
                        "low-spec mode continues waiting while game process is alive");
                }

                // Match process exits -> transitions to CountingDown, then mid-grace game restarts once -> aborts back to waiting!
                matchRunning = false;
                stepGates.Dequeue().SetResult(true);
                await Task.Delay(10);
                Assert(engine.AutoExitState == AutoExitStatus.CountingDown && exits == 0,
                    "transitions to CountingDown once game process exits");

                matchRunning = true;
                stepGates.Dequeue().SetResult(true);
                await Task.Delay(10);
                Assert(engine.AutoExitState == AutoExitStatus.WaitingForGameExit && exits == 0,
                    "game process appearing during grace period aborts countdown back to WaitingForGameExit");

                // Finally match process exits permanently -> grace period elapses -> triggers exit!
                matchRunning = false;
                stepGates.Dequeue().SetResult(true);
                await Task.Delay(10);
                Assert(engine.AutoExitState == AutoExitStatus.CountingDown && exits == 0,
                    "re-enters CountingDown after match process finally exits");

                while (stepGates.Count > 0 && exits == 0)
                {
                    stepGates.Dequeue().SetResult(true);
                    await Task.Delay(10);
                }
                Assert(exits == 1 && engine.AutoExitState == AutoExitStatus.Triggered,
                    "low-spec mode triggers auto-exit only after both LCU and League of Legends exit and grace period completes");
            }
        }

        // 7. Disabling AutoExit switch during grace period -> cancels exit
        {
            var failClient = new DisconnectableDemo();
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            long now = 1000;
            int exits = 0;
            var gate = new TaskCompletionSource<bool>();
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 6000;
                engine.AutoExitPollMs = 1000;
                engine.IsGameRunning = () => false;
                engine.DelayAsync = async (ms, ct) => {
                    using (ct.Register(() => gate.TrySetCanceled()))
                        await gate.Task;
                    now += ms;
                };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                failClient.Disconnected = true;
                await engine.Poll();
                Assert(engine.AutoExitState == AutoExitStatus.CountingDown && exits == 0,
                    "AutoExit counting down before user turns toggle off");

                prefs.AutoExit = false;
                engine.UpdateAutoExit();
                gate.TrySetResult(true);
                await Task.Delay(20);
                Assert(exits == 0 && engine.AutoExitState == AutoExitStatus.Idle,
                    "disabling AutoExit during grace period cancels auto-exit");
            }
        }

        // 8. CanAutoExit returning false (e.g. applying update) prevents and cancels auto-exit
        {
            var failClient = new DisconnectableDemo();
            var prefs = new Options { AutoAccept = false, AutoExit = true };
            long now = 1000;
            int exits = 0;
            bool updating = true;
            using (var engine = new Engine(() => {
                if (failClient.Disconnected) throw new ClientError(-1);
                return failClient;
            }, prefs))
            {
                engine.NowMs = () => now;
                engine.AutoExitGraceMs = 2000;
                engine.AutoExitPollMs = 500;
                engine.IsGameRunning = () => false;
                engine.CanAutoExit = () => !updating;
                engine.DelayAsync = (ms, ct) => { now += ms; return Task.FromResult(0); };
                engine.AutoExitRequested = () => exits++;

                await engine.Poll();
                failClient.Disconnected = true;
                await engine.Poll();
                Assert(exits == 0 && engine.AutoExitState == AutoExitStatus.Idle,
                    "CanAutoExit=false blocks auto-exit while update is applying");
            }
        }
    }

    sealed class DisconnectableDemo : Demo
    {
        public bool Disconnected;
        public override Task<Flow> GameFlow()
        {
            if (Disconnected) throw new ClientError(-6);
            return base.GameFlow();
        }
    }

    static string ComputeSha256Hex(byte[] data)
    {
        using (var sha = SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(data);
            var sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }

    static byte[] MakeFakePePayload(int size, byte fill)
    {
        byte[] data = new byte[size];
        data[0] = 0x4D; // 'M'
        data[1] = 0x5A; // 'Z'
        for (int i = 2; i < data.Length; i++) data[i] = (byte)((i + fill) & 0xFF);
        return data;
    }

    static int FindFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    static void TestUpdaterOptionsAndParsing()
    {
        // 1. Options serialization, normalization & legacy compatibility
        var defaults = new Options();
        Assert(defaults.CheckUpdates && defaults.IgnoredUpdateVersion == "",
            "Options defaults CheckUpdates=true and IgnoredUpdateVersion=\"\"");

        string cfg = Path.GetTempFileName();
        try
        {
            // Legacy settings without CheckUpdates / IgnoredUpdateVersion
            File.WriteAllText(cfg, "{\"AutoAccept\":true,\"Pinned\":true}");
            var legacy = Options.Read(cfg);
            Assert(legacy.CheckUpdates && legacy.IgnoredUpdateVersion == "",
                "legacy settings.json defaults CheckUpdates=true and IgnoredUpdateVersion=\"\"");

            // Normalization: trim + normalize version tag
            var custom = new Options { CheckUpdates = false, IgnoredUpdateVersion = "  V1.7.0.0  " };
            custom.Save(cfg);
            var loaded = Options.Read(cfg);
            Assert(!loaded.CheckUpdates && loaded.IgnoredUpdateVersion == "v1.7.0",
                "Options persists CheckUpdates=false and normalizes IgnoredUpdateVersion to v1.7.0");

            File.WriteAllText(cfg, "{\"IgnoredUpdateVersion\":\"   \"}");
            var blank = Options.Read(cfg);
            Assert(blank.CheckUpdates && blank.IgnoredUpdateVersion == "",
                "whitespace IgnoredUpdateVersion normalizes to empty string");

            File.WriteAllText(cfg, "{\"IgnoredUpdateVersion\":\"1.8.2\"}");
            var bare = Options.Read(cfg);
            Assert(bare.IgnoredUpdateVersion == "v1.8.2",
                "bare SemVer IgnoredUpdateVersion normalizes with v prefix");
        }
        finally { File.Delete(cfg); }

        // 2. SemVer parsing & comparison
        Version v;
        string norm;
        Assert(Updater.TryParseVersionTag("v1.7.0", out v, out norm) && v == new Version(1, 7, 0, 0) && norm == "v1.7.0",
            "TryParseVersionTag parses v1.7.0");
        Assert(Updater.TryParseVersionTag("1.6.1.0", out v, out norm) && v == new Version(1, 6, 1, 0) && norm == "v1.6.1",
            "TryParseVersionTag parses 4-part 1.6.1.0");
        Assert(Updater.TryParseVersionTag("V1.10.2.3", out v, out norm) && v == new Version(1, 10, 2, 3) && norm == "v1.10.2.3",
            "TryParseVersionTag preserves non-zero revision");
        Assert(!Updater.TryParseVersionTag("v1.7.0-beta.1", out v, out norm) && Updater.IsPrereleaseTag("v1.7.0-beta.1"),
            "prerelease beta tag rejected by strict parser");
        Assert(!Updater.TryParseVersionTag("v1.7.0-rc1", out v, out norm) && Updater.IsPrereleaseTag("v1.7.0-rc1"),
            "prerelease rc tag rejected by strict parser");
        Assert(!Updater.TryParseVersionTag("latest", out v, out norm) && !Updater.TryParseVersionTag("v1.7", out v, out norm) &&
            !Updater.TryParseVersionTag("v1.7.0.0.1", out v, out norm) && !Updater.TryParseVersionTag("", out v, out norm),
            "invalid tags rejected cleanly");

        using (var updater = new Updater(new Version(1, 6, 1, 0), Updater.DefaultLatestReleaseApiUrl, null))
        {
            var newer = updater.ParseReleaseJson(
                "{\"tag_name\":\"v1.7.0\",\"draft\":false,\"prerelease\":false," +
                "\"html_url\":\"https://github.com/zeqino/hex-swap/releases/tag/v1.7.0\"," +
                "\"assets\":[" +
                "{\"name\":\"HexSwap.exe\",\"size\":5000000,\"browser_download_url\":\"https://github.com/zeqino/hex-swap/releases/download/v1.7.0/HexSwap.exe\"}," +
                "{\"name\":\"SHA256SUMS.txt\",\"size\":78,\"browser_download_url\":\"https://objects.githubusercontent.com/test/SHA256SUMS.txt\"}" +
                "]}");
            Assert(newer.Status == UpdateCheckStatus.UpdateAvailable && newer.Latest != null &&
                newer.Latest.TagName == "v1.7.0" && newer.Latest.Version == new Version(1, 7, 0, 0) &&
                newer.Latest.ExeDownloadUrl.EndsWith("/HexSwap.exe") && newer.Latest.SumsDownloadUrl.EndsWith("/SHA256SUMS.txt"),
                "ParseReleaseJson detects v1.7.0 > 1.6.1 and extracts assets");

            var same = updater.ParseReleaseJson("{\"tag_name\":\"v1.6.1\",\"draft\":false,\"prerelease\":false}");
            Assert(same.Status == UpdateCheckStatus.UpToDate, "same version reports UpToDate");

            var older = updater.ParseReleaseJson("{\"tag_name\":\"v1.6.0\",\"draft\":false,\"prerelease\":false}");
            Assert(older.Status == UpdateCheckStatus.UpToDate, "older version reports UpToDate");

            var draft = updater.ParseReleaseJson("{\"tag_name\":\"v2.0.0\",\"draft\":true,\"prerelease\":false}");
            Assert(draft.Status == UpdateCheckStatus.UpToDate, "draft release ignored");

            var pre = updater.ParseReleaseJson("{\"tag_name\":\"v2.0.0\",\"draft\":false,\"prerelease\":true}");
            Assert(pre.Status == UpdateCheckStatus.UpToDate, "prerelease flag ignored");

            var preTag = updater.ParseReleaseJson("{\"tag_name\":\"v1.7.0-rc.1\",\"draft\":false,\"prerelease\":false}");
            Assert(preTag.Status == UpdateCheckStatus.UpToDate, "prerelease tag suffix ignored");

            var badTag = updater.ParseReleaseJson("{\"tag_name\":\"not-a-semver\",\"draft\":false,\"prerelease\":false}");
            Assert(badTag.Status == UpdateCheckStatus.Failed, "invalid tag fails safely");

            var evilAsset = updater.ParseReleaseJson(
                "{\"tag_name\":\"v1.7.0\",\"draft\":false,\"prerelease\":false," +
                "\"html_url\":\"https://github.com/zeqino/hex-swap/releases/tag/v1.7.0\"," +
                "\"assets\":[{\"name\":\"HexSwap.exe\",\"browser_download_url\":\"https://evil.example.com/HexSwap.exe\"}]}");
            Assert(evilAsset.Status == UpdateCheckStatus.Failed, "untrusted asset download host rejected during parse");
        }

        // 3. SHA256SUMS.txt strict parsing
        string validHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        string upperHash = validHash.ToUpperInvariant();
        string parsed;
        Assert(Updater.TryParseSha256Sums(validHash + "  HexSwap.exe\n", "HexSwap.exe", out parsed) && parsed == validHash,
            "SHA256SUMS parses standard two-space format");
        Assert(Updater.TryParseSha256Sums(upperHash + " *HexSwap.exe\r\n", "HexSwap.exe", out parsed) && parsed == validHash,
            "SHA256SUMS parses uppercase *HexSwap.exe format and lowercases");
        Assert(Updater.TryParseSha256Sums("\uFEFF" + validHash + "  *./HexSwap.exe\n", "HexSwap.exe", out parsed) && parsed == validHash,
            "SHA256SUMS parses BOM + two-space asterisk ./HexSwap.exe");
        Assert(!Updater.TryParseSha256Sums(validHash.Substring(0, 63) + "  HexSwap.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects 63-char hash");
        Assert(!Updater.TryParseSha256Sums(validHash + "a  HexSwap.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects 65-char hash");
        Assert(!Updater.TryParseSha256Sums(new string('g', 64) + "  HexSwap.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects non-hex characters");
        Assert(!Updater.TryParseSha256Sums(validHash + "  Other.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects missing HexSwap.exe entry");
        Assert(!Updater.TryParseSha256Sums(validHash + "  sub/HexSwap.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects subdirectory path mismatch");
        Assert(!Updater.TryParseSha256Sums(
            validHash + "  HexSwap.exe\n" + new string('f', 64) + "  HexSwap.exe\n", "HexSwap.exe", out parsed),
            "SHA256SUMS rejects conflicting duplicate entries");
    }

    static void TestUpdaterUrlWhitelistAndCleanup()
    {
        // HTTPS + official GitHub hosts whitelist
        Assert(Updater.IsOfficialGitHubUrl("https://api.github.com/repos/zeqino/hex-swap/releases/latest"),
            "whitelist accepts api.github.com");
        Assert(Updater.IsOfficialGitHubUrl("https://github.com/zeqino/hex-swap/releases/download/v1.7.0/HexSwap.exe"),
            "whitelist accepts github.com");
        Assert(Updater.IsOfficialGitHubUrl("https://objects.githubusercontent.com/github-production-release-asset/123"),
            "whitelist accepts objects.githubusercontent.com");
        Assert(Updater.IsOfficialGitHubUrl("https://release-assets.githubusercontent.com/assets/123"),
            "whitelist accepts release-assets.githubusercontent.com");

        Assert(!Updater.IsOfficialGitHubUrl("http://github.com/zeqino/hex-swap/releases/latest"),
            "whitelist rejects http://");
        Assert(!Updater.IsOfficialGitHubUrl("http://api.github.com/repos/zeqino/hex-swap/releases/latest"),
            "whitelist rejects http:// api.github.com");
        Assert(!Updater.IsOfficialGitHubUrl("https://evil.com/HexSwap.exe"),
            "whitelist rejects non-official domain");
        Assert(!Updater.IsOfficialGitHubUrl("https://github.com.evil.com/HexSwap.exe"),
            "whitelist rejects lookalike suffix domain");
        Assert(!Updater.IsOfficialGitHubUrl("https://github.com:8443/HexSwap.exe"),
            "whitelist rejects non-default port");
        Assert(!Updater.IsOfficialGitHubUrl("https://github.com@evil.com/HexSwap.exe"),
            "whitelist rejects userinfo spoofing");
        Assert(!Updater.IsOfficialGitHubUrl("file:///C:/Windows/notepad.exe"),
            "whitelist rejects file:// scheme");

        // Startup residual cleanup
        string dir = Path.Combine(Path.GetTempPath(), "HexSwapCleanup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string exe = Path.Combine(dir, "HexSwap.exe");
            string oldFile = Path.Combine(dir, "HexSwap.exe.old");
            string tmp1 = Path.Combine(dir, "HexSwap.exe.update.abc123.tmp");
            string tmp2 = Path.Combine(dir, "HexSwap.exe.writecheck.def456.tmp");
            string keep = Path.Combine(dir, "notes.txt");
            File.WriteAllText(exe, "exe");
            File.WriteAllText(oldFile, "old");
            File.WriteAllText(tmp1, "tmp1");
            File.WriteAllText(tmp2, "tmp2");
            File.WriteAllText(keep, "keep");

            Updater.CleanupResidualFiles(exe);
            Assert(File.Exists(exe) && File.Exists(keep) &&
                !File.Exists(oldFile) && !File.Exists(tmp1) && !File.Exists(tmp2),
                "CleanupResidualFiles deletes .old and .update/.writecheck .tmp while preserving exe and other files");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (Exception) { }
        }
    }

    static async Task TestUpdaterEndToEndHttpAndVerification()
    {
        int port = FindFreeTcpPort();
        string baseUrl = "http://127.0.0.1:" + port + "/";
        Uri testOrigin = new Uri(baseUrl);

        byte[] goodPe = MakeFakePePayload(72 * 1024, 17);
        string goodHash = ComputeSha256Hex(goodPe);

        byte[] nonPe = new byte[72 * 1024];
        nonPe[0] = 0x50; nonPe[1] = 0x4B; // PK (not MZ)
        string nonPeHash = ComputeSha256Hex(nonPe);

        byte[] tinyPe = MakeFakePePayload(1024, 3);
        string tinyHash = ComputeSha256Hex(tinyPe);

        string capturedUserAgent = null;
        int binaryDownloadHits = 0;

        using (var server = new HttpListener())
        {
            server.Prefixes.Add(baseUrl);
            server.Start();
            var serverCts = new CancellationTokenSource();
            var loopTask = Task.Run(async () => {
                while (!serverCts.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try { ctx = await server.GetContextAsync(); }
                    catch (Exception) { break; }
                    try
                    {
                        string path = ctx.Request.Url.AbsolutePath;
                        if (path == "/releases/latest")
                        {
                            capturedUserAgent = ctx.Request.Headers["User-Agent"];
                            string json =
                                "{\"tag_name\":\"v1.7.0\",\"draft\":false,\"prerelease\":false," +
                                "\"html_url\":\"https://github.com/zeqino/hex-swap/releases/tag/v1.7.0\"," +
                                "\"assets\":[" +
                                "{\"name\":\"HexSwap.exe\",\"size\":" + goodPe.Length + ",\"browser_download_url\":\"" + baseUrl + "good/HexSwap.exe\"}," +
                                "{\"name\":\"SHA256SUMS.txt\",\"size\":78,\"browser_download_url\":\"" + baseUrl + "good/SHA256SUMS.txt\"}" +
                                "]}";
                            byte[] body = Encoding.UTF8.GetBytes(json);
                            ctx.Response.ContentType = "application/json";
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
                        }
                        else if (path == "/good/SHA256SUMS.txt")
                        {
                            byte[] body = Encoding.UTF8.GetBytes(goodHash + "  HexSwap.exe\n");
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
                        }
                        else if (path == "/good/HexSwap.exe")
                        {
                            binaryDownloadHits++;
                            ctx.Response.ContentLength64 = goodPe.Length;
                            await ctx.Response.OutputStream.WriteAsync(goodPe, 0, goodPe.Length);
                        }
                        else if (path == "/badhash/SHA256SUMS.txt")
                        {
                            byte[] body = Encoding.UTF8.GetBytes(new string('0', 64) + "  HexSwap.exe\n");
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
                        }
                        else if (path == "/nonpe/SHA256SUMS.txt")
                        {
                            byte[] body = Encoding.UTF8.GetBytes(nonPeHash + "  HexSwap.exe\n");
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
                        }
                        else if (path == "/nonpe/HexSwap.exe")
                        {
                            ctx.Response.ContentLength64 = nonPe.Length;
                            await ctx.Response.OutputStream.WriteAsync(nonPe, 0, nonPe.Length);
                        }
                        else if (path == "/tiny/SHA256SUMS.txt")
                        {
                            byte[] body = Encoding.UTF8.GetBytes(tinyHash + "  HexSwap.exe\n");
                            ctx.Response.ContentLength64 = body.Length;
                            await ctx.Response.OutputStream.WriteAsync(body, 0, body.Length);
                        }
                        else if (path == "/tiny/HexSwap.exe")
                        {
                            ctx.Response.ContentLength64 = tinyPe.Length;
                            await ctx.Response.OutputStream.WriteAsync(tinyPe, 0, tinyPe.Length);
                        }
                        else
                        {
                            ctx.Response.StatusCode = 404;
                        }
                    }
                    finally
                    {
                        try { ctx.Response.OutputStream.Close(); } catch (Exception) { }
                    }
                }
            });

            string tempDir = Path.Combine(Path.GetTempPath(), "HexSwapE2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string targetExe = Path.Combine(tempDir, "HexSwap.exe");
            File.WriteAllBytes(targetExe, MakeFakePePayload(70 * 1024, 1));

            try
            {
                using (var updater = new Updater(new Version(1, 6, 1, 0), baseUrl + "releases/latest", testOrigin))
                {
                    // 1. Check latest & verify User-Agent
                    var check = await updater.CheckLatestAsync(CancellationToken.None);
                    Assert(check.Status == UpdateCheckStatus.UpdateAvailable && check.Latest != null &&
                        check.Latest.TagName == "v1.7.0" && capturedUserAgent == "HexSwap/1.6.1",
                        "local HttpListener check returns v1.7.0 with User-Agent HexSwap/1.6.1");

                    // 2. Happy path: download, report progress, verify PE + SHA-256, stage on disk
                    var stages = new List<UpdateStage>();
                    var percents = new List<int>();
                    var okRes = await updater.DownloadAndPrepareAsync(check.Latest, targetExe, p => {
                        stages.Add(p.Stage);
                        if (p.Stage == UpdateStage.DownloadingBinary) percents.Add(p.Percent);
                    }, CancellationToken.None);
                    Assert(okRes.Status == UpdateApplyStatus.ReadyToRestart &&
                        !String.IsNullOrEmpty(okRes.StagedPath) && File.Exists(okRes.StagedPath) &&
                        File.ReadAllBytes(okRes.StagedPath).SequenceEqual(goodPe) &&
                        stages.Contains(UpdateStage.DownloadingChecksum) &&
                        stages.Contains(UpdateStage.DownloadingBinary) &&
                        stages.Contains(UpdateStage.Verifying) &&
                        percents.Any(p => p == 100),
                        "end-to-end download verifies PE header + SHA-256 and stages verified file");
                    File.Delete(okRes.StagedPath);

                    // 3. SHA-256 mismatch rejects and deletes temp file immediately
                    var badHashRelease = new UpdateInfo
                    {
                        TagName = "v1.7.0",
                        Version = new Version(1, 7, 0, 0),
                        ReleaseUrl = "https://github.com/zeqino/hex-swap/releases/tag/v1.7.0",
                        ExeDownloadUrl = baseUrl + "good/HexSwap.exe",
                        SumsDownloadUrl = baseUrl + "badhash/SHA256SUMS.txt"
                    };
                    var badHashRes = await updater.DownloadAndPrepareAsync(badHashRelease, targetExe, null, CancellationToken.None);
                    Assert(badHashRes.Status == UpdateApplyStatus.Failed &&
                        badHashRes.ErrorMessage.Contains("SHA-256") &&
                        Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                        "SHA-256 mismatch rejects update and cleans up staged temp file");

                    // 4. Non-PE file (even with matching SHA-256) rejects and cleans up temp file
                    var nonPeRelease = new UpdateInfo
                    {
                        TagName = "v1.7.0",
                        Version = new Version(1, 7, 0, 0),
                        ReleaseUrl = "https://github.com/zeqino/hex-swap/releases/tag/v1.7.0",
                        ExeDownloadUrl = baseUrl + "nonpe/HexSwap.exe",
                        SumsDownloadUrl = baseUrl + "nonpe/SHA256SUMS.txt"
                    };
                    var nonPeRes = await updater.DownloadAndPrepareAsync(nonPeRelease, targetExe, null, CancellationToken.None);
                    Assert(nonPeRes.Status == UpdateApplyStatus.Failed &&
                        nonPeRes.ErrorMessage.Contains("PE") &&
                        Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                        "non-PE payload rejected even with matching SHA-256 and temp file cleaned");

                    // 5. Undersized PE (<= 64 KB) rejected and cleaned
                    var tinyRelease = new UpdateInfo
                    {
                        TagName = "v1.7.0",
                        Version = new Version(1, 7, 0, 0),
                        ReleaseUrl = "https://github.com/zeqino/hex-swap/releases/tag/v1.7.0",
                        ExeDownloadUrl = baseUrl + "tiny/HexSwap.exe",
                        SumsDownloadUrl = baseUrl + "tiny/SHA256SUMS.txt"
                    };
                    var tinyRes = await updater.DownloadAndPrepareAsync(tinyRelease, targetExe, null, CancellationToken.None);
                    Assert(tinyRes.Status == UpdateApplyStatus.Failed &&
                        Directory.GetFiles(tempDir, "*.tmp").Length == 0,
                        "undersized binary (<= 64 KB) rejected and temp file cleaned");

                    // 6. Read-only directory pre-check fails fast with PermissionDenied and never downloads binary
                    int hitsBefore = binaryDownloadHits;
                    string roDir = Path.Combine(tempDir, "readonly_dir");
                    Directory.CreateDirectory(roDir);
                    FileSystemAccessRule denyRule = null;
                    try
                    {
                        using (var id = WindowsIdentity.GetCurrent())
                        {
                            denyRule = new FileSystemAccessRule(
                                id.User,
                                FileSystemRights.CreateFiles | FileSystemRights.WriteData,
                                AccessControlType.Deny);
                            var acl = Directory.GetAccessControl(roDir);
                            acl.AddAccessRule(denyRule);
                            Directory.SetAccessControl(roDir, acl);
                        }
                        var roRes = await updater.DownloadAndPrepareAsync(
                            check.Latest, Path.Combine(roDir, "HexSwap.exe"), null, CancellationToken.None);
                        Assert(roRes.Status == UpdateApplyStatus.PermissionDenied &&
                            roRes.FallbackUrl == "https://github.com/zeqino/hex-swap/releases/tag/v1.7.0" &&
                            binaryDownloadHits == hitsBefore,
                            "read-only directory pre-check returns PermissionDenied with fallback URL without downloading");
                    }
                    finally
                    {
                        if (denyRule != null)
                        {
                            try
                            {
                                var acl = Directory.GetAccessControl(roDir);
                                acl.RemoveAccessRule(denyRule);
                                Directory.SetAccessControl(roDir, acl);
                            }
                            catch (Exception) { }
                        }
                    }
                }
            }
            finally
            {
                serverCts.Cancel();
                try { server.Stop(); } catch (Exception) { }
                try { loopTask.Wait(2000); } catch (Exception) { }
                serverCts.Dispose();
                try { Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }
    }

    static void TestUpdaterReplacementScriptAndRollback()
    {
        // 1. Replacement script contains zero interpolated paths/PID (injection-proof)
        string trickyRoot = Path.Combine(Path.GetTempPath(), "HexSwap & '测试' [1]; $(calc)_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(trickyRoot);
        try
        {
            string target = Path.Combine(trickyRoot, "HexSwap.exe");
            string staged = Path.Combine(trickyRoot, "HexSwap.exe.update.1234.tmp");
            string backup = target + ".old";
            string scriptPath = Path.Combine(Path.GetTempPath(), "HexSwap-test-upd-" + Guid.NewGuid().ToString("N") + ".ps1");

            string script = Updater.BuildReplacementScript();
            Assert(script.Contains("$env:HEXSWAP_PID") && script.Contains("$env:HEXSWAP_TARGET") &&
                script.Contains("$env:HEXSWAP_STAGED") && script.Contains("$env:HEXSWAP_BACKUP") &&
                !script.Contains(trickyRoot) && !script.Contains(target) && !script.Contains(staged),
                "replacement script uses environment variables exclusively with zero path interpolation");

            byte[] oldBytes = MakeFakePePayload(70 * 1024, 11);
            byte[] newBytes = MakeFakePePayload(74 * 1024, 22);
            File.WriteAllBytes(target, oldBytes);
            File.WriteAllBytes(staged, newBytes);
            File.WriteAllText(scriptPath, script, new UTF8Encoding(false));

            var psi = Updater.CreateReplacementStartInfo(scriptPath, target, staged, backup, 0, true);
            Assert(!psi.UseShellExecute && psi.CreateNoWindow &&
                psi.EnvironmentVariables["HEXSWAP_TARGET"] == target &&
                psi.EnvironmentVariables["HEXSWAP_STAGED"] == staged &&
                psi.EnvironmentVariables["HEXSWAP_BACKUP"] == backup &&
                psi.EnvironmentVariables["HEXSWAP_PID"] == "0",
                "CreateReplacementStartInfo populates ProcessStartInfo.EnvironmentVariables safely");

            using (var proc = Process.Start(psi))
            {
                Assert(proc.WaitForExit(15000) && proc.ExitCode == 0,
                    "atomic replacement script succeeds on path with spaces, &, quotes, brackets, and Chinese chars");
            }
            Assert(File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(newBytes) &&
                !File.Exists(staged) && !File.Exists(backup) && !File.Exists(scriptPath),
                "atomic replacement swaps binary and cleans up staged, backup, and self script");

            // 2. Rollback verification: lock staged file so Step 3 fails after Step 2 moved old binary to backup
            string rbScript = Path.Combine(Path.GetTempPath(), "HexSwap-test-rb-" + Guid.NewGuid().ToString("N") + ".ps1");
            File.WriteAllBytes(target, oldBytes);
            File.WriteAllBytes(staged, newBytes);
            File.WriteAllText(rbScript, script, new UTF8Encoding(false));

            int rollbackExit;
            using (var lockStaged = new FileStream(staged, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var rbPsi = Updater.CreateReplacementStartInfo(rbScript, target, staged, backup, 0, true);
                using (var proc = Process.Start(rbPsi))
                {
                    Assert(proc.WaitForExit(15000), "rollback script exits promptly on locked staged file");
                    rollbackExit = proc.ExitCode;
                }
            }
            Assert(rollbackExit == 5 && File.Exists(target) && File.ReadAllBytes(target).SequenceEqual(oldBytes) &&
                !File.Exists(backup) && !File.Exists(rbScript),
                "failed staged move rolls back original executable from backup and removes self script");
        }
        finally
        {
            try { Directory.Delete(trickyRoot, true); } catch (Exception) { }
        }
    }

    static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--fixture")
        {
            try
            {
                using (var client = new LeagueClient(Int32.Parse(args[1]), "fixture"))
                {
                    var entry = client.Heroes().GetAwaiter().GetResult()[0];
                    Assert(entry.id == 103 && entry.description == "阿狸", "HTTPS localized champion summary");
                    var png = client.Icon(entry.id).GetAwaiter().GetResult();
                    Assert(png.Length > 1000 && png[0] == 137, "HTTPS champion PNG");
                    var engine = new Engine(() => client, new Options { AutoReturn = true });
                    engine.Poll().GetAwaiter().GetResult();
                    Assert(engine.Error == 0 && engine.Phase == "None", "HTTPS missing idle session handled");
                    engine.CreateMayhemLobby().GetAwaiter().GetResult();
                    engine.Poll().GetAwaiter().GetResult();
                    Assert(engine.Phase == "Lobby" && engine.Queue == 2400, "HTTPS created Mayhem lobby");
                    Assert(!client.CanCreateLobby().GetAwaiter().GetResult(), "HTTPS busy phase prevents creation");
                    engine.Poll().GetAwaiter().GetResult();
                    Assert(engine.Error == 0 && engine.Phase == "ReadyCheck", "HTTPS ready check");
                    engine.Poll().GetAwaiter().GetResult();
                    Assert(engine.Bench.Length == 1 && engine.Current == 103, "HTTPS roster");
                    Assert(!engine.WaitingForInitialPicks, "HTTPS snapshot confirms finalization");
                    Assert(engine.Swap(81).GetAwaiter().GetResult(), "HTTPS swap and verify");
                    engine.Poll().GetAwaiter().GetResult();
                    if (engine.ReturnState == ReturnStatus.AwaitingResults)
                        engine.Poll().GetAwaiter().GetResult();
                    engine.Poll().GetAwaiter().GetResult();
                    Assert(engine.Phase == "Lobby", "HTTPS return to lobby");
                }
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.GetType().Name + " " + e.HResult);
                Console.Error.WriteLine(e.Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args.Length > 0 && args[0] == "--probe")
        {
            try
            {
                using (var c = LeagueClient.Connect())
                {
                    Console.WriteLine("LCU phase: " + c.GameFlow().GetAwaiter().GetResult().phase);
                }
            }
            catch (ClientError e) { Console.WriteLine("LCU status: " + e.Code); }
            catch (Exception e) { Console.WriteLine(e.GetType().Name); }
            return;
        }
        new Tests().Run().GetAwaiter().GetResult();
    }
}
