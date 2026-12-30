using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;

namespace HexSwap
{
    internal sealed class HeroEntry
    {
        public int Id;
        public string Name;
        public string Title;
    }

    internal sealed class HeroAliasEntry
    {
        public int id { get; set; }
        public string[] terms { get; set; }
    }

    // The client is authoritative. Cached data and bundled resources keep the first
    // render immediate, even if a particular client build lacks the assets API.
    internal sealed class HeroCatalog
    {
        sealed class TimedWebClient : WebClient
        {
            protected override WebRequest GetWebRequest(Uri address)
            {
                var request = base.GetWebRequest(address);
                request.Timeout = 8000;
                return request;
            }
        }
        readonly ResourceManager bundled = new ResourceManager("Heroes", Assembly.GetExecutingAssembly());
        readonly Dictionary<int,HeroInfo> names = new Dictionary<int,HeroInfo>();
        readonly Dictionary<int,string[]> aliases = new Dictionary<int,string[]>();
        readonly Dictionary<int,BitmapImage> images = new Dictionary<int,BitmapImage>();
        readonly Dictionary<int,DateTime> nextFetch = new Dictionary<int,DateTime>();
        readonly string directory;
        int[] bundledIds;
        HeroEntry[] cachedAllHeroes;
        IHeroAssets source;
        DateTime nextSummary;
        DateTime nextAliasRefresh;
        int generation;
        bool selecting, busy, resyncNeeded;
        int latestCurrent;
        int[] latestBench = new int[0];
        // ID 0 denotes a metadata refresh for the whole roster.
        public Action<int> Updated = delegate {};

        public HeroCatalog(string directory)
        {
            this.directory = directory;
            LoadBundledAliases();
            if (directory == null) return;
            try
            {
                string path = Path.Combine(directory,"heroes.json");
                if (File.Exists(path))
                    Merge(new JavaScriptSerializer().Deserialize<HeroInfo[]>(File.ReadAllText(path)));
            }
            catch (Exception) { names.Clear(); }
            try
            {
                string path = Path.Combine(directory,"hero-aliases.json");
                if (File.Exists(path)) MergeAliases(new JavaScriptSerializer().Deserialize<HeroAliasEntry[]>(File.ReadAllText(path)));
            }
            catch (Exception) { /* Keep the embedded snapshot when the cache is unreadable. */ }
        }

        void LoadBundledAliases()
        {
            try
            {
                using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("HeroAliases.json"))
                {
                    if (stream == null) return;
                    using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8))
                        MergeAliases(new JavaScriptSerializer().Deserialize<HeroAliasEntry[]>(reader.ReadToEnd()));
                }
            }
            catch (Exception) { /* Search remains available from the regular champion catalog. */ }
        }

        bool MergeAliases(HeroAliasEntry[] entries)
        {
            if (entries == null) return false;
            bool changed = false;
            foreach (var entry in entries)
            {
                if (entry == null || entry.id <= 0 || entry.terms == null) continue;
                var terms = entry.terms.Where(x => !String.IsNullOrWhiteSpace(x) && x.Length <= 80)
                    .Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(48).ToArray();
                if (terms.Length == 0) continue;
                string[] old;
                if (aliases.TryGetValue(entry.id, out old) && old.SequenceEqual(terms, StringComparer.OrdinalIgnoreCase)) continue;
                aliases[entry.id] = terms;
                changed = true;
            }
            if (changed) cachedAllHeroes = null;
            return changed;
        }

        public string Name(int id)
        {
            HeroInfo hero;
            // In the mainland Chinese locale the actual name is in description.
            if (names.TryGetValue(id,out hero))
                return String.IsNullOrWhiteSpace(hero.description) ? hero.name : hero.description;
            string value = bundled.GetString("n"+id);
            if (value != null) return value;
            string[] terms;
            if (aliases.TryGetValue(id, out terms) && terms.Length > 0) return terms[0];
            return "#" + id;
        }

        public string Title(int id)
        {
            HeroInfo hero;
            if (names.TryGetValue(id,out hero))
                return String.IsNullOrWhiteSpace(hero.description) ? "" : hero.name;
            string value = bundled.GetString("t"+id);
            if (value != null) return value;
            string[] terms;
            if (aliases.TryGetValue(id, out terms) && terms.Length > 1) return terms[1];
            return "";
        }

        int[] GetBundledIds()
        {
            if (bundledIds != null) return bundledIds;
            var ids = new List<int>();
            try
            {
                var set = bundled.GetResourceSet(CultureInfo.InvariantCulture, true, true);
                if (set != null)
                {
                    foreach (DictionaryEntry entry in set)
                    {
                        var key = entry.Key as string;
                        int id;
                        if (key != null && key.Length > 1 && key[0] == 'n' &&
                            Int32.TryParse(key.Substring(1), out id) && id > 0)
                            ids.Add(id);
                    }
                }
            }
            catch (Exception) { }
            ids.Sort();
            bundledIds = ids.ToArray();
            return bundledIds;
        }

        public HeroEntry[] AllHeroes()
        {
            if (cachedAllHeroes != null) return cachedAllHeroes;
            var idSet = new HashSet<int>(GetBundledIds());
            foreach (int id in names.Keys)
                if (id > 0) idSet.Add(id);
            foreach (int id in aliases.Keys)
                if (id > 0) idSet.Add(id);
            cachedAllHeroes = idSet.OrderBy(id => id)
                .Select(id => new HeroEntry { Id = id, Name = Name(id), Title = Title(id) })
                .ToArray();
            return cachedAllHeroes;
        }

        public HeroEntry[] Search(string query)
        {
            var all = AllHeroes();
            if (String.IsNullOrWhiteSpace(query)) return all;
            string q = Normalize(query);
            if (q.Length == 0) return all;
            string numQ = q;
            if (numQ.StartsWith("id", StringComparison.Ordinal))
                numQ = numQ.Substring(1).Trim();
            if (numQ.StartsWith("d", StringComparison.Ordinal)) numQ = numQ.Substring(1);
            var scored = new List<Tuple<int, HeroEntry>>();
            foreach (var hero in all)
            {
                string idText = hero.Id.ToString(CultureInfo.InvariantCulture);
                int score = (numQ.Length > 0 && idText == numQ) ? 0 : -1;
                var fields = new List<string> { hero.Name, hero.Title };
                string[] aliasTerms;
                if (aliases.TryGetValue(hero.Id, out aliasTerms)) fields.AddRange(aliasTerms);
                if (score < 0) score = BestFieldScore(fields, q);
                if (score >= 0) scored.Add(Tuple.Create(score, hero));
            }
            return scored.OrderBy(x => x.Item1).ThenBy(x => x.Item2.Id).Select(x => x.Item2).ToArray();
        }

        static string Normalize(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            string form = value.Trim().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
            var chars = new System.Text.StringBuilder(form.Length);
            foreach (char c in form)
                if (Char.IsLetterOrDigit(c)) chars.Append(c);
            return chars.ToString();
        }

        static int BestFieldScore(IEnumerable<string> fields, string query)
        {
            int best = -1;
            foreach (string field in fields)
            {
                string normalized = Normalize(field);
                if (normalized.Length == 0) continue;
                int score = String.Equals(normalized, query, StringComparison.Ordinal) ? 1 :
                    normalized.StartsWith(query, StringComparison.Ordinal) ? 2 :
                    normalized.IndexOf(query, StringComparison.Ordinal) >= 0 ? 3 : -1;
                if (score >= 0 && (best < 0 || score < best)) best = score;
            }
            return best;
        }

        bool Merge(HeroInfo[] entries)
        {
            if (entries == null) return false;
            bool changed = false;
            foreach (var hero in entries)
            {
                if (hero == null || hero.id <= 0 || String.IsNullOrWhiteSpace(hero.name) ||
                    hero.name.Length > 64 || (hero.description ?? "").Length > 64) continue;
                HeroInfo old;
                if (names.TryGetValue(hero.id,out old) && old.name == hero.name &&
                    old.description == hero.description) continue;
                names[hero.id] = hero;
                changed = true;
            }
            if (changed) cachedAllHeroes = null;
            return changed;
        }

        static BitmapImage Decode(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 24 || bytes.Length > 1048576 ||
                BitConverter.ToUInt64(bytes,0) != 0x0a1a0a0d474e5089UL) throw new InvalidDataException();
            int width = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(bytes,16));
            int height = System.Net.IPAddress.NetworkToHostOrder(BitConverter.ToInt32(bytes,20));
            if (width != height || width < 32 || width > 512) throw new InvalidDataException();
            using (var stream = new MemoryStream(bytes))
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
        }

        public BitmapImage ImageOf(int id)
        {
            if (id <= 0) return null;
            BitmapImage image;
            if (images.TryGetValue(id,out image)) return image;
            if (directory != null)
            {
                try
                {
                    string path = Path.Combine(directory,id+".png");
                    if (File.Exists(path)) image = Decode(File.ReadAllBytes(path));
                }
                catch (Exception) { image = null; }
            }
            if (image == null)
            {
                var fallback = bundled.GetObject("p"+id) as byte[];
                if (fallback != null) image = Decode(fallback);
            }
            images[id] = image;
            return image;
        }

        void Save(string name, byte[] bytes)
        {
            if (directory == null) return;
            string temp = null;
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory,name);
                if (File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bytes)) return;
                temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temp,bytes);
                if (File.Exists(path)) File.Replace(temp,path,null);
                else File.Move(temp,path);
                temp = null;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                if (temp != null)
                {
                    try { File.Delete(temp); }
                    catch (Exception) { }
                }
            }
        }

        async Task RefreshNames(IHeroAssets assets, int token)
        {
            try
            {
                var entries = await assets.Heroes();
                if (token != generation) return;
                if (entries == null || !entries.Any(x => x != null && x.id > 0)) return;
                nextSummary = DateTime.UtcNow.AddHours(1);
                if (!Merge(entries)) return;
                Updated(0);
                var snapshot = names.Values.ToArray();
                await Task.Run(() => {
                    var json = new JavaScriptSerializer().Serialize(snapshot);
                    Save("heroes.json", System.Text.Encoding.UTF8.GetBytes(json));
                });
            }
            catch (Exception) { /* Keep the previous catalog and retry later. */ }
        }

        async Task RefreshAliases(int token)
        {
            try
            {
                var entries = await Task.Run(() =>
                {
                    using (var web = new TimedWebClient())
                    {
                        web.Encoding = System.Text.Encoding.UTF8;
                        web.Headers[HttpRequestHeader.UserAgent] = "HexSwap/1.10.1";
                        byte[] payload = web.DownloadData("https://game.gtimg.cn/images/lol/act/img/js/heroList/hero_list.js");
                        if (payload == null || payload.Length == 0 || payload.Length > 2097152) return null;
                        string json = System.Text.Encoding.UTF8.GetString(payload);
                        var raw = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(json);
                        object rows;
                        if (raw == null || !raw.TryGetValue("hero", out rows)) return null;
                        var list = rows as object[];
                        if (list == null || list.Length == 0 || list.Length > 500) return null;
                        var result = new List<HeroAliasEntry>();
                        foreach (var row in list)
                        {
                            var item = row as Dictionary<string,object>;
                            if (item == null) continue;
                            int id;
                            object idValue;
                            if (!item.TryGetValue("heroId", out idValue) || !Int32.TryParse(Convert.ToString(idValue, CultureInfo.InvariantCulture), out id) || id <= 0) continue;
                            var terms = new List<string>();
                            foreach (string key in new[] { "name", "title", "alias", "keywords" })
                            {
                                object value;
                                if (!item.TryGetValue(key, out value) || value == null) continue;
                                terms.AddRange(Convert.ToString(value, CultureInfo.InvariantCulture).Split(new[] { ',', '，', ';', '；', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                            }
                            result.Add(new HeroAliasEntry { id = id, terms = terms.ToArray() });
                        }
                        return result.Count > 0 ? result.ToArray() : null;
                    }
                });
                if (token != generation || entries == null) return;
                nextAliasRefresh = DateTime.UtcNow.AddDays(1);
                if (!MergeAliases(entries)) return;
                Updated(0);
                var snapshot = aliases.Select(x => new HeroAliasEntry { id = x.Key, terms = x.Value }).ToArray();
                await Task.Run(() => Save("hero-aliases.json", System.Text.Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(snapshot))));
            }
            catch (Exception) { nextAliasRefresh = DateTime.UtcNow.AddHours(1); /* Keep the embedded or cached snapshot. */ }
        }

        async Task RefreshIcon(IHeroAssets assets, int id, int token)
        {
            try
            {
                var bytes = await assets.Icon(id);
                if (token != generation) return;
                // Decode & freeze PNG off the WPF UI dispatcher so icon refreshes do not stall swap sends.
                var image = await Task.Run(() => Decode(bytes));
                if (token != generation) return;
                images[id] = image;
                nextFetch[id] = DateTime.MaxValue;
                Updated(id);
                await Task.Run(() => Save(id+".png",bytes));
            }
            catch (Exception)
            {
                if (token == generation) nextFetch[id] = DateTime.UtcNow.AddSeconds(10);
            }
        }

        // Called on the UI dispatcher, independently of ready checks and swaps.
        public async Task Sync(IHeroAssets client, bool inSelection, int current, int[] bench)
        {
            latestCurrent = current;
            latestBench = bench == null ? new int[0] : (int[])bench.Clone();
            if (client != source || selecting != inSelection)
            {
                generation++;
                source = client;
                selecting = inSelection;
                nextFetch.Clear();
                nextSummary = DateTime.MinValue;
            }
            if (busy)
            {
                resyncNeeded = client != null;
                return;
            }
            if (client == null) return;
            busy = true;
            try
            {
                do
                {
                    resyncNeeded = false;
                    var assets = source;
                    if (assets == null) break;
                    int token = generation;
                    int cur = latestCurrent;
                    int[] curBench = latestBench;
                    var summary = Task.CompletedTask;
                    if (DateTime.UtcNow >= nextSummary)
                    {
                        nextSummary = DateTime.UtcNow.AddSeconds(30);
                        summary = RefreshNames(assets, token);
                    }
                    if (DateTime.UtcNow >= nextAliasRefresh)
                    {
                        nextAliasRefresh = DateTime.UtcNow.AddMinutes(1);
                        Task aliasRefresh = RefreshAliases(token);
                    }
                    if (selecting)
                    {
                        // Leave capacity on the local HTTP connection pool for gameplay requests.
                        var ids = new[] {cur}.Concat(curBench).Where(id => id > 0 &&
                            (!nextFetch.ContainsKey(id) || DateTime.UtcNow >= nextFetch[id])).Distinct().ToArray();
                        for (int i=0; i<ids.Length && generation == token; i+=2)
                            await Task.WhenAll(ids.Skip(i).Take(2).Select(id => RefreshIcon(assets, id, token)));
                    }
                    await summary;
                }
                while (resyncNeeded && source != null);
            }
            finally { busy = false; }
        }
    }
}
