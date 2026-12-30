using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace HexSwap
{
    public class QueueInfo { public int id { get; set; } }
    public class GameData
    {
        public long gameId { get; set; }
        public QueueInfo queue { get; set; }
        public int queueId { get; set; }
        public bool isCustomGame { get; set; }
    }
    public class Flow
    {
        public const int MayhemQueue = 2400;
        public string phase { get; set; }
        public GameData gameData { get; set; }
        public static bool IsSupportedQueue(int id) { return id == MayhemQueue || id == 450; }
        public int QueueId()
        {
            if (gameData == null || gameData.isCustomGame) return 0;
            return gameData.queue == null ? gameData.queueId : gameData.queue.id;
        }
    }
    public class ReadyCheck
    {
        public string state { get; set; }
        public string playerResponse { get; set; }
    }
    public class Champion
    {
        public int cellId { get; set; }
        public int championId { get; set; }
    }
    public class SelectAction
    {
        public int? actorCellId { get; set; }
        public bool? isAllyAction { get; set; }
        public string type { get; set; }
        public bool? completed { get; set; }
    }
    public class SelectionTimer
    {
        public string phase { get; set; }
    }
    public class Selection
    {
        public int? localPlayerCellId { get; set; }
        public SelectionTimer timer { get; set; }
        public Champion[] myTeam { get; set; }
        public SelectAction[][] actions { get; set; }
        public Champion[] benchChampions { get; set; }
        public bool? benchEnabled { get; set; }
    }

    internal enum EventKind { Flow, Select, Ready }

    internal sealed class ClientEvent
    {
        public EventKind Kind;
        public bool Deleted;
        public Flow Flow;
        public Selection Select;
        public ReadyCheck Ready;
    }

    internal interface IClientEventStream : IDisposable
    {
        Task<ClientEvent> Next(CancellationToken token);
    }

    internal interface IEventClient
    {
        Task<IClientEventStream> OpenEvents(CancellationToken token);
    }

    internal interface IClient : IDisposable
    {
        Task<Flow> GameFlow();
        Task<bool> CanCreateLobby();
        Task CreateMayhemLobby();
        Task<Selection> Select();
        Task<ReadyCheck> Ready();
        Task Accept();
        Task PlayAgain();
        Task Swap(int id);
    }

    internal class ClientError : Exception
    {
        internal readonly int Code;
        internal ClientError(int code) { Code = code; }
    }

    public sealed class HeroInfo
    {
        public int id { get; set; }
        public string name { get; set; }
        public string description { get; set; }
    }

    internal interface IHeroAssets
    {
        Task<HeroInfo[]> Heroes();
        Task<byte[]> Icon(int id);
    }

    // .NET Framework 4.8 ClientWebSocket lacks a per-socket certificate callback.
    // Scope ServicePointManager validation strictly to active loopback LCU ports.
    internal sealed class LoopbackTlsScope : IDisposable
    {
        static readonly object gate = new object();
        static readonly Dictionary<int, int> ports = new Dictionary<int, int>();
        static RemoteCertificateValidationCallback previous;
        static bool installed;
        readonly int port;
        bool disposed;

        internal LoopbackTlsScope(int port)
        {
            this.port = port;
            lock (gate)
            {
                int count;
                ports.TryGetValue(port, out count);
                ports[port] = count + 1;
                if (!installed)
                {
                    previous = ServicePointManager.ServerCertificateValidationCallback;
                    ServicePointManager.ServerCertificateValidationCallback = Validate;
                    installed = true;
                }
            }
        }

        internal static bool Validate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
        {
            var req = sender as HttpWebRequest;
            if (req != null && IsAllowedLoopback(req.RequestUri) &&
                (req.Address == null || IsAllowedLoopback(req.Address)))
                return true;
            RemoteCertificateValidationCallback fallback;
            lock (gate) { fallback = previous; }
            if (fallback != null) return fallback(sender, cert, chain, errors);
            return errors == SslPolicyErrors.None;
        }

        static bool IsAllowedLoopback(Uri uri)
        {
            if (uri == null || !String.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal))
                return false;
            lock (gate)
            {
                int count;
                return ports.TryGetValue(uri.Port, out count) && count > 0;
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            lock (gate)
            {
                int count;
                if (ports.TryGetValue(port, out count))
                {
                    if (count <= 1) ports.Remove(port);
                    else ports[port] = count - 1;
                }
                if (installed && ports.Count == 0)
                {
                    if (ServicePointManager.ServerCertificateValidationCallback == Validate)
                        ServicePointManager.ServerCertificateValidationCallback = previous;
                    previous = null;
                    installed = false;
                }
            }
        }
    }

    internal sealed class LcuEventStream : IClientEventStream
    {
        internal const int MaxMessageBytes = 4 * 1024 * 1024;
        internal const int MaxRetainedBufferBytes = 256 * 1024;
        const string FlowPath = "/lol-gameflow/v1/session";
        const string ChampPath = "/lol-champ-select/v1/session";
        const string ReadyPath = "/lol-matchmaking/v1/ready-check";
        const string FlowTopic = "OnJsonApiEvent_lol-gameflow_v1_session";
        const string ChampTopic = "OnJsonApiEvent_lol-champ-select_v1_session";
        const string ReadyTopic = "OnJsonApiEvent_lol-matchmaking_v1_ready-check";

        internal static readonly string[] SubscribeTopics = { FlowTopic, ChampTopic, ReadyTopic };

        readonly WebSocket socket;
        readonly byte[] buffer = new byte[8192];
        readonly MemoryStream message = new MemoryStream();
        bool disposed;

        internal int BufferCapacity { get { return message.Capacity; } }

        internal LcuEventStream(WebSocket socket) { this.socket = socket; }

        void ShrinkBufferIfNeeded()
        {
            if (message.Capacity > MaxRetainedBufferBytes)
            {
                message.SetLength(0);
                message.Capacity = 0;
            }
        }

        public async Task<ClientEvent> Next(CancellationToken token)
        {
            while (!disposed && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult result;
                bool oversized = false;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try
                        {
                            if (socket.State == WebSocketState.CloseReceived)
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception) { }
                        return null;
                    }
                    if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                    {
                        if (message.Length + result.Count > MaxMessageBytes) oversized = true;
                        else message.Write(buffer, 0, result.Count);
                    }
                } while (!result.EndOfMessage);

                if (oversized || result.MessageType != WebSocketMessageType.Text || message.Length == 0)
                {
                    ShrinkBufferIfNeeded();
                    continue;
                }
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                ShrinkBufferIfNeeded();
                ClientEvent ev = ParseWampEvent(text);
                if (ev != null) return ev;
            }
            return null;
        }

        internal static ClientEvent ParseWampEvent(string json)
        {
            if (String.IsNullOrWhiteSpace(json)) return null;
            var serializer = new JavaScriptSerializer { MaxJsonLength = MaxMessageBytes };
            object parsed;
            try { parsed = serializer.DeserializeObject(json.TrimStart('\uFEFF')); }
            catch (Exception) { return null; }
            var frame = parsed as object[];
            if (frame == null || frame.Length < 3) return null;
            int opcode;
            try { opcode = Convert.ToInt32(frame[0]); }
            catch (Exception) { return null; }
            if (opcode != 8) return null;
            string topic = frame[1] as string;
            var envelope = frame[2] as Dictionary<string, object>;
            if (String.IsNullOrEmpty(topic) || envelope == null) return null;
            object rawType, rawUri, rawData;
            envelope.TryGetValue("eventType", out rawType);
            envelope.TryGetValue("uri", out rawUri);
            envelope.TryGetValue("data", out rawData);
            string eventType = rawType as string;
            string uri = rawUri as string;
            bool deleted = String.Equals(eventType, "Delete", StringComparison.OrdinalIgnoreCase);

            try
            {
                if (topic == FlowTopic)
                {
                    if (!String.IsNullOrEmpty(uri) && !String.Equals(uri, FlowPath, StringComparison.OrdinalIgnoreCase))
                        return null;
                    Flow flow = deleted || rawData == null ? null : serializer.ConvertToType<Flow>(rawData);
                    return new ClientEvent { Kind = EventKind.Flow, Deleted = deleted, Flow = flow };
                }
                if (topic == ChampTopic)
                {
                    if (!String.IsNullOrEmpty(uri) && !String.Equals(uri, ChampPath, StringComparison.OrdinalIgnoreCase))
                        return null;
                    Selection sel = deleted || rawData == null ? null : serializer.ConvertToType<Selection>(rawData);
                    return new ClientEvent { Kind = EventKind.Select, Deleted = deleted, Select = sel };
                }
                if (topic == ReadyTopic)
                {
                    if (!String.IsNullOrEmpty(uri) && !String.Equals(uri, ReadyPath, StringComparison.OrdinalIgnoreCase))
                        return null;
                    ReadyCheck rc = deleted || rawData == null ? null : serializer.ConvertToType<ReadyCheck>(rawData);
                    return new ClientEvent { Kind = EventKind.Ready, Deleted = deleted, Ready = rc };
                }
            }
            catch (Exception) { }
            return null;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { socket.Abort(); } catch (Exception) { }
            socket.Dispose();
            message.Dispose();
        }
    }

    internal sealed class LeagueClient : IClient, IHeroAssets, IEventClient
    {
        readonly HttpClient http;
        readonly int port;
        readonly string authToken;
        const string LobbyPath = "/lol-lobby/v2/lobby";
        const string ChampPath = "/lol-champ-select/v1/session";
        const string ReadyPath = "/lol-matchmaking/v1/ready-check";

        internal const int MaxLockfileBytes = 4096;
        internal int EventConnectTimeoutMs = 3000;

        internal LeagueClient(int port, string token)
        {
            this.port = port;
            authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes("riot:" + token));
            // The LCU presents a self-signed certificate on loopback. This handler never
            // follows redirects, uses a proxy, or accepts an external request target.
            var handler = new HttpClientHandler {
                SslProtocols = System.Security.Authentication.SslProtocols.None,
                UseProxy = false, AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 6,
                ServerCertificateCustomValidationCallback = (request, cert, chain, errors) =>
                    request.RequestUri.Host == "127.0.0.1" && request.RequestUri.Port == port
            };
            http = new HttpClient(handler) {
                BaseAddress = new Uri("https://127.0.0.1:" + port),
                Timeout = TimeSpan.FromMilliseconds(2000)
            };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", authToken);
            http.DefaultRequestHeaders.ExpectContinue = false;
        }

        internal static async Task SubscribeTopics(WebSocket ws, CancellationToken token)
        {
            foreach (string topic in LcuEventStream.SubscribeTopics)
            {
                byte[] payload = Encoding.UTF8.GetBytes("[5,\"" + topic + "\"]");
                await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
        }

        internal static async Task<IClientEventStream> OpenEventsCore(
            Func<CancellationToken, Task<WebSocket>> connect, int timeoutMs, CancellationToken token)
        {
            WebSocket ws = null;
            using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connectCts.CancelAfter(timeoutMs);
                try
                {
                    ws = await connect(connectCts.Token).ConfigureAwait(false);
                    await SubscribeTopics(ws, connectCts.Token).ConfigureAwait(false);
                    return new LcuEventStream(ws);
                }
                catch (OperationCanceledException)
                {
                    if (ws != null) ws.Dispose();
                    if (!token.IsCancellationRequested && connectCts.IsCancellationRequested)
                        throw new TimeoutException("Timed out opening LCU event stream.");
                    throw;
                }
                catch
                {
                    if (ws != null) ws.Dispose();
                    throw;
                }
            }
        }

        public Task<IClientEventStream> OpenEvents(CancellationToken token)
        {
            return OpenEventsCore(async ct => {
                if (ServicePointManager.SecurityProtocol != (SecurityProtocolType)0 &&
                    (ServicePointManager.SecurityProtocol & SecurityProtocolType.Tls12) == 0)
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var ws = new ClientWebSocket();
                ws.Options.Proxy = null;
                ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
                ws.Options.SetRequestHeader("Authorization", "Basic " + authToken);
                try
                {
                    using (new LoopbackTlsScope(port))
                        await ws.ConnectAsync(new Uri("wss://127.0.0.1:" + port + "/"), ct).ConfigureAwait(false);
                    return ws;
                }
                catch
                {
                    ws.Dispose();
                    throw;
                }
            }, EventConnectTimeoutMs, token);
        }

        internal static string ResolveLockfileFolder(string executablePath, string installPath)
        {
            if (!String.IsNullOrWhiteSpace(executablePath) &&
                executablePath.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            {
                try
                {
                    string dir = Path.GetDirectoryName(executablePath);
                    if (!String.IsNullOrEmpty(dir)) return dir;
                }
                catch (ArgumentException) { }
            }
            if (!String.IsNullOrWhiteSpace(installPath) &&
                installPath.IndexOfAny(Path.GetInvalidPathChars()) < 0)
            {
                try { return Path.Combine(installPath, "LeagueClient"); }
                catch (ArgumentException) { }
            }
            return null;
        }

        internal static bool TryReadLockfile(string path, int expectedPid, out int port, out string token)
        {
            port = 0;
            token = null;
            if (String.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            byte[] buffer = new byte[MaxLockfileBytes + 1];
            int total = 0;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                while (total < buffer.Length)
                {
                    int read = stream.Read(buffer, total, buffer.Length - total);
                    if (read <= 0) break;
                    total += read;
                }
            }
            if (total == 0 || total > MaxLockfileBytes) return false;
            string[] fields = Encoding.UTF8.GetString(buffer, 0, total).TrimStart('\uFEFF').Trim().Split(':');
            int parsedPort;
            if (fields.Length == 5 && fields[0] == "LeagueClient" && fields[1] == expectedPid.ToString()
                && fields[4] == "https" && fields[3].Length > 0
                && Int32.TryParse(fields[2], out parsedPort) && parsedPort > 0 && parsedPort <= 65535)
            {
                port = parsedPort;
                token = fields[3];
                return true;
            }
            return false;
        }

        internal static bool IsLeagueProcessRunning()
        {
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            foreach (var name in new[] { "LeagueClientUx", "League of Legends" })
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    foreach (var process in processes)
                    {
                        try { if (process.SessionId == session) return true; }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
                }
                finally
                {
                    foreach (var process in processes) process.Dispose();
                }
            }
            return false;
        }

        public static IClient Connect()
        {
            int session;
            using (var current = Process.GetCurrentProcess()) session = current.SessionId;
            string command = null, executablePath = null;
            int parent = 0;
            using (var search = new ManagementObjectSearcher(
                "SELECT CommandLine,ExecutablePath,ParentProcessId FROM Win32_Process " +
                "WHERE Name='LeagueClientUx.exe' AND SessionId=" + session))
            using (var results = search.Get())
            {
                if (results.Count == 0) throw new ClientError(-1);
                if (results.Count > 1) throw new ClientError(-2);
                foreach (ManagementObject row in results)
                using (row)
                {
                    command = row["CommandLine"] as string;
                    executablePath = row["ExecutablePath"] as string;
                    parent = Convert.ToInt32(row["ParentProcessId"]);
                }
            }
            int port;
            var portMatch = Regex.Match(command ?? "", @"--app-port=(\d+)");
            var tokenMatch = Regex.Match(command ?? "", @"--remoting-auth-token=([^\s""]+)");
            if (tokenMatch.Success && Int32.TryParse(portMatch.Groups[1].Value, out port)
                && port > 0 && port <= 65535)
                return new LeagueClient(port, tokenMatch.Groups[1].Value);

            string installPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Tencent\LOL", "InstallPath", null) as string;
            string folder = ResolveLockfileFolder(executablePath, installPath);
            if (!String.IsNullOrEmpty(folder))
            {
                string lockToken;
                if (TryReadLockfile(Path.Combine(folder, "lockfile"), parent, out port, out lockToken))
                    return new LeagueClient(port, lockToken);
            }
            throw new ClientError(String.IsNullOrEmpty(command) ? -3 : -4);
        }

        async Task<T> Get<T>(string path)
        {
            using (var response = await http.GetAsync(path).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) throw new ClientError((int)response.StatusCode);
                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return new JavaScriptSerializer().Deserialize<T>(json.TrimStart('\uFEFF'));
            }
        }

        async Task Post(string path, HttpContent content = null)
        {
            using (var response = await http.PostAsync(path, content).ConfigureAwait(false))
                if (!response.IsSuccessStatusCode) throw new ClientError((int)response.StatusCode);
        }

        public async Task<bool> CanCreateLobby()
        {
            // The session can be missing even while the client is changing phases.
            if (await Get<string>("/lol-gameflow/v1/gameflow-phase").ConfigureAwait(false) != "None")
                return false;
            using (var response = await http.GetAsync(LobbyPath).ConfigureAwait(false))
            {
                if (response.StatusCode == HttpStatusCode.NotFound) return true;
                if (!response.IsSuccessStatusCode) throw new ClientError((int)response.StatusCode);
                return false;
            }
        }

        public async Task CreateMayhemLobby()
        {
            var body = new JavaScriptSerializer().Serialize(new { queueId = Flow.MayhemQueue });
            using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                await Post(LobbyPath, content).ConfigureAwait(false);
        }

        public Task<HeroInfo[]> Heroes() { return Get<HeroInfo[]>("/lol-game-data/assets/v1/champion-summary.json"); }
        public Task<byte[]> Icon(int id)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException("id");
            return http.GetByteArrayAsync("/lol-game-data/assets/v1/champion-icons/" + id + ".png");
        }
        public Task<Flow> GameFlow() { return Get<Flow>("/lol-gameflow/v1/session"); }
        public Task<Selection> Select() { return Get<Selection>(ChampPath); }
        public Task<ReadyCheck> Ready() { return Get<ReadyCheck>(ReadyPath); }
        public Task Accept() { return Post(ReadyPath + "/accept"); }
        public Task PlayAgain() { return Post("/lol-lobby/v2/play-again"); }
        public Task Swap(int id)
        {
            if (id <= 0) throw new ArgumentOutOfRangeException("id");
            return Post(ChampPath + "/bench/swap/" + id);
        }
        public void Dispose() { http.Dispose(); }
    }
}
