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
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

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
        const int MaxMessageBytes = 4 * 1024 * 1024;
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

        internal LcuEventStream(WebSocket socket) { this.socket = socket; }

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
                    continue;
                string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                ClientEvent ev = ParseWampEvent(text);
                if (ev != null) return ev;
            }
            return null;
        }

        internal static ClientEvent ParseWampEvent(string json)
        {
            if (String.IsNullOrWhiteSpace(json)) return null;
            var serializer = new JavaScriptSerializer();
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

        internal LeagueClient(int port, string token)
        {
            this.port = port;
            authToken = Convert.ToBase64String(Encoding.UTF8.GetBytes("riot:" + token));
            // The LCU presents a self-signed certificate on loopback. This handler never
            // follows redirects, uses a proxy, or accepts an external request target.
            var handler = new HttpClientHandler {
                SslProtocols = System.Security.Authentication.SslProtocols.Tls12,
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

        public async Task<IClientEventStream> OpenEvents(CancellationToken token)
        {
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
                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connectCts.CancelAfter(3000);
                    await ws.ConnectAsync(new Uri("wss://127.0.0.1:" + port + "/"), connectCts.Token).ConfigureAwait(false);
                }
                foreach (string topic in LcuEventStream.SubscribeTopics)
                {
                    byte[] payload = Encoding.UTF8.GetBytes("[5,\"" + topic + "\"]");
                    await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                }
                return new LcuEventStream(ws);
            }
            catch
            {
                ws.Dispose();
                throw;
            }
        }

        public static IClient Connect()
        {
            int session = Process.GetCurrentProcess().SessionId;
            string command = null, folder = null;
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
                    folder = Path.GetDirectoryName(row["ExecutablePath"] as string);
                    parent = Convert.ToInt32(row["ParentProcessId"]);
                }
            }
            int port;
            var portMatch = Regex.Match(command ?? "", @"--app-port=(\d+)");
            var tokenMatch = Regex.Match(command ?? "", @"--remoting-auth-token=([^\s""]+)");
            if (tokenMatch.Success && Int32.TryParse(portMatch.Groups[1].Value, out port)
                && port > 0 && port <= 65535)
                return new LeagueClient(port, tokenMatch.Groups[1].Value);

            if (String.IsNullOrEmpty(folder))
            {
                var root = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Tencent\LOL", "InstallPath", null) as string;
                if (!String.IsNullOrEmpty(root)) folder = Path.Combine(root, "LeagueClient");
            }
            if (!String.IsNullOrEmpty(folder))
            {
                var path = Path.Combine(folder, "lockfile");
                if (File.Exists(path))
                {
                    string[] fields;
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream))
                        fields = reader.ReadToEnd().Trim().Split(':');
                    if (fields.Length == 5 && fields[0] == "LeagueClient" && fields[1] == parent.ToString()
                        && fields[4] == "https" && fields[3].Length > 0
                        && Int32.TryParse(fields[2], out port) && port > 0 && port <= 65535)
                        return new LeagueClient(port, fields[3]);
                }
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
