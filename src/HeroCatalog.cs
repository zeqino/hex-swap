using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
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

    // The client is authoritative. Cached data and bundled resources keep the first
    // render immediate, even if a particular client build lacks the assets API.
    internal sealed class HeroCatalog
    {
        readonly ResourceManager bundled = new ResourceManager("Heroes", Assembly.GetExecutingAssembly());
        readonly Dictionary<int,HeroInfo> names = new Dictionary<int,HeroInfo>();
        readonly Dictionary<int,BitmapImage> images = new Dictionary<int,BitmapImage>();
        readonly Dictionary<int,DateTime> nextFetch = new Dictionary<int,DateTime>();
        readonly string directory;
        int[] bundledIds;
        HeroEntry[] cachedAllHeroes;
        IHeroAssets source;
        DateTime nextSummary;
        int generation;
        bool selecting, busy, resyncNeeded;
        int latestCurrent;
        int[] latestBench = new int[0];
        // ID 0 denotes a metadata refresh for the whole roster.
        public Action<int> Updated = delegate {};

        public HeroCatalog(string directory)
        {
            this.directory = directory;
            if (directory == null) return;
            try
            {
                string path = Path.Combine(directory,"heroes.json");
                if (File.Exists(path))
                    Merge(new JavaScriptSerializer().Deserialize<HeroInfo[]>(File.ReadAllText(path)));
            }
            catch (Exception) { names.Clear(); }
        }

        public string Name(int id)
        {
            HeroInfo hero;
            // In the mainland Chinese locale the actual name is in description.
            if (names.TryGetValue(id,out hero))
                return String.IsNullOrWhiteSpace(hero.description) ? hero.name : hero.description;
            return bundled.GetString("n"+id) ?? "#" + id;
        }

        public string Title(int id)
        {
            HeroInfo hero;
            if (names.TryGetValue(id,out hero))
                return String.IsNullOrWhiteSpace(hero.description) ? "" : hero.name;
            return bundled.GetString("t"+id) ?? "";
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
            cachedAllHeroes = idSet.OrderBy(id => id)
                .Select(id => new HeroEntry { Id = id, Name = Name(id), Title = Title(id) })
                .ToArray();
            return cachedAllHeroes;
        }

        public HeroEntry[] Search(string query)
        {
            var all = AllHeroes();
            if (String.IsNullOrWhiteSpace(query)) return all;
            string q = query.Trim();
            string numQ = q;
            if (numQ.StartsWith("#", StringComparison.Ordinal))
                numQ = numQ.Substring(1).Trim();
            else if (numQ.StartsWith("ID", StringComparison.OrdinalIgnoreCase))
                numQ = numQ.Substring(2).Trim();
            var scored = new List<Tuple<int, HeroEntry>>();
            foreach (var hero in all)
            {
                string idText = hero.Id.ToString(CultureInfo.InvariantCulture);
                int score = -1;
                if ((numQ.Length > 0 && String.Equals(idText, numQ, StringComparison.OrdinalIgnoreCase)) ||
                    String.Equals(hero.Name, q, StringComparison.OrdinalIgnoreCase))
                    score = 0;
                else if (hero.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    score = 1;
                else if (hero.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    score = 2;
                else if (!String.IsNullOrEmpty(hero.Title) &&
                    hero.Title.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    score = 3;
                else if (numQ.Length > 0 && idText.IndexOf(numQ, StringComparison.OrdinalIgnoreCase) >= 0)
                    score = 4;
                if (score >= 0) scored.Add(Tuple.Create(score, hero));
            }
            return scored.OrderBy(x => x.Item1).ThenBy(x => x.Item2.Id).Select(x => x.Item2).ToArray();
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
