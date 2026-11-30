using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Users;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ArrCompanion
{
    /// <summary>
    /// Wanted on the home screen: the missing titles as file-less movies and shows in two libraries of the
    /// plugin's own ("Wanted Movies", "Wanted Shows", each on an empty folder in the plugin's data folder),
    /// with their TMDb poster (with a Wanted badge drawn on it), overview, ids and trailer link. A heart from
    /// an allowed user requests the title: after a grace period it goes to Sonarr / Radarr, or to the
    /// requests on the Missing tab. The items go when the title arrives in the library or leaves the lists.
    /// </summary>
    internal static class Wanted
    {
        internal const string Marker = "ArrCompanion";       // provider id on every Wanted item: the title key
        internal const string WantedTag = "Wanted";
        internal const string RequestedTag = "Requested";
        internal const string MoviesName = "Wanted Movies";
        internal const string ShowsName = "Wanted Shows";
        private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(150);
        private static readonly TimeSpan KeepDetails = TimeSpan.FromDays(30);
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        internal static ILibraryManager? Library;
        internal static IUserManager? Users;
        internal static IUserDataManager? UserData;
        internal static IFileSystem? FileSystem;
        internal static IJsonSerializer? Json;

        private static readonly SemaphoreSlim RunGate = new SemaphoreSlim(1, 1);
        private static readonly object Gate = new object();
        private static int _again;

        // ---- What the plugin keeps (wanted.json) ----

        public sealed class StoreShape
        {
            public List<Held> Titles { get; set; } = new List<Held>();
            public List<Request> Requests { get; set; } = new List<Request>();
        }

        public sealed class Held
        {
            public string Key { get; set; } = "";
            public string Type { get; set; } = MediaType.Movie;
            public string Name { get; set; } = "";
            public int? Year { get; set; }
            public string Imdb { get; set; } = "";
            public int Tmdb { get; set; }
            public int Tvdb { get; set; }
            public List<MissingList.Place> Places { get; set; } = new List<MissingList.Place>();
            public int? BestRank { get; set; }
            public string Overview { get; set; } = "";
            public string Poster { get; set; } = "";       // TMDb poster path or an image URL
            public string Trailer { get; set; } = "";      // YouTube URL
            public DateTime DetailsUtc { get; set; }
            public bool Requested { get; set; }
            public string RequestedBy { get; set; } = "";
        }

        /// <summary>A heart waiting for an admin (request mode "queue").</summary>
        public sealed class Request
        {
            public string Key { get; set; } = "";
            public string Title { get; set; } = "";
            public int? Year { get; set; }
            public string Type { get; set; } = "";
            public List<string> Users { get; set; } = new List<string>();
            public DateTime AtUtc { get; set; }
        }

        private static StoreShape? _store;
        private static string Folder => Path.Combine(Plugin.Instance.DataFolderPath, "wanted");
        private static string StorePath => Path.Combine(Folder, "wanted.json");
        private static string ImagesFolder => Path.Combine(Folder, "images");
        internal static string MoviesFolder => Path.Combine(Folder, "library", "movies");
        internal static string ShowsFolder => Path.Combine(Folder, "library", "shows");

        private static StoreShape Store()
        {
            if (_store != null) return _store;
            try { if (File.Exists(StorePath) && Json != null) _store = Json.DeserializeFromFile<StoreShape>(StorePath); }
            catch (Exception ex) { Log.Warn("wanted.json could not be read: " + ex.Message); }
            _store ??= new StoreShape();
            _store.Titles ??= new List<Held>();
            _store.Requests ??= new List<Request>();
            return _store;
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                Json?.SerializeToFile(Store(), StorePath);
            }
            catch (Exception ex) { Log.Warn("wanted.json could not be saved: " + ex.Message); }
        }

        /// <summary>The titles that have a Wanted item, for the Missing tab (HSC counts them as in the library).</summary>
        internal static List<Held> HeldTitles()
        {
            lock (Gate) return Store().Titles.ToList();
        }

        internal static List<Request> Requests()
        {
            lock (Gate) return Store().Requests.Select(r => new Request { Key = r.Key, Title = r.Title, Year = r.Year, Type = r.Type, Users = r.Users.ToList(), AtUtc = r.AtUtc }).ToList();
        }

        // ---- Turning it on and off ----

        /// <summary>Settings saved: libraries made or removed, then a sync. In the background.</summary>
        internal static void ApplyInBackground() => Task.Run(async () =>
        {
            try { await ApplyAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { Log.Warn("Wanted: " + ex.Message); }
        });

        internal static async Task ApplyAsync(CancellationToken ct)
        {
            if (Library == null) return;
            var config = Plugin.Instance.Configuration;
            await RunGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var on = config.WantedEnabled;
                await EnsureLibraryAsync(MoviesName, CollectionTypeMovies, MoviesFolder, on && config.WantedMovies, ct).ConfigureAwait(false);
                await EnsureLibraryAsync(ShowsName, CollectionTypeShows, ShowsFolder, on && config.WantedShows, ct).ConfigureAwait(false);
                // Kept out of the users' other home rows, Latest and My Media (or put back): as the setting says.
                WantedOutOfRows.Apply();
                if (!on) { DeleteFiles(); return; }
                try { await EnsureClipsAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) { Log.Warn("Wanted clip: " + ex.Message); }
                await SyncLockedAsync(config, ct).ConfigureAwait(false);
            }
            finally { RunGate.Release(); }
        }

        private const string CollectionTypeMovies = "movies";
        private const string CollectionTypeShows = "tvshows";

        /// <summary>Uninstalled (or turned off): the items and the libraries go.</summary>
        internal static void RemoveAll()
        {
            if (Library == null) return;
            WantedOutOfRows.Undo();
            DeleteItems(Items());
            foreach (var dir in new[] { MoviesFolder, ShowsFolder })
            {
                var lib = FindLibrary(dir);
                if (lib == null) continue;
                Library.RemoveVirtualFolder(lib.InternalId, true);
                Log.Info("Wanted: removed the library " + lib.Name);
            }
            DeleteFiles();
        }

        /// <summary>Its own files (record, posters, clips, the empty library folders) go too.</summary>
        private static void DeleteFiles()
        {
            lock (Gate)
            {
                _store = null;
                try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
                catch (Exception ex) { Log.Warn("Wanted: could not remove " + Folder + ": " + ex.Message); }
            }
        }

        private static CollectionFolder? FindLibrary(string dir)
        {
            foreach (var v in Library!.GetVirtualFolders())
            {
                if (v.Locations == null || !v.Locations.Any(l => SamePath(l, dir))) continue;
                if (Library.GetItemById(v.ItemId) is CollectionFolder cf) return cf;
            }
            return null;
        }

        /// <summary>The Wanted libraries there are now: internal id and GUID (N) of each.</summary>
        internal static List<(string Internal, string Guid)> LibraryIds()
        {
            var ids = new List<(string, string)>();
            if (Library == null) return ids;
            foreach (var dir in new[] { MoviesFolder, ShowsFolder })
            {
                var lib = FindLibrary(dir);
                if (lib != null) ids.Add((lib.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture), lib.Id.ToString("N")));
            }
            return ids;
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

        private static async Task EnsureLibraryAsync(string name, string contentType, string dir, bool wanted, CancellationToken ct)
        {
            var lib = FindLibrary(dir);
            if (!wanted)
            {
                if (lib == null) return;
                var kind = contentType == CollectionTypeShows ? typeof(Series) : typeof(Movie);
                DeleteItems(Items().Where(i => i.GetType() == kind).ToList());
                Library!.RemoveVirtualFolder(lib.InternalId, true);
                lock (Gate)
                {
                    Store().Titles.RemoveAll(t => (t.Type == MediaType.Show) == (contentType == CollectionTypeShows));
                    Save();
                }
                Log.Info("Wanted: removed the library " + name);
                return;
            }
            if (lib == null)
            {
                Directory.CreateDirectory(dir);
                var options = new LibraryOptions
                {
                    ContentType = contentType,
                    PathInfos = new[] { new MediaPathInfo { Path = dir } },
                    EnableRealtimeMonitor = false,
                    SaveLocalMetadata = false,
                    EnableChapterImageExtraction = false,
                    ExtractChapterImagesDuringLibraryScan = false
                };
                lib = Library!.AddVirtualFolder(name, options, false);
                Log.Info("Wanted: made the library " + name + " on " + dir);
            }
            // The library's folder item, the parent of the Wanted items: made by a scan of this library only.
            if (Library!.FindByPath(dir, true) == null && FileSystem != null)
                await lib.ValidateChildren(new Progress<double>(), ct, new MetadataRefreshOptions(new DirectoryService(FileSystem)), true).ConfigureAwait(false);
        }

        // ---- Sync ----

        /// <summary>After the missing list changed (or on the task): items made, changed and removed, in the background.</summary>
        internal static void SyncInBackground()
        {
            if (Library == null || !Plugin.Instance.Configuration.WantedEnabled) return;
            if (Interlocked.Exchange(ref _again, 1) == 1) return;   // one queued run is enough
            Task.Run(async () =>
            {
                try { await ApplyAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) { Log.Warn("Wanted sync: " + ex.Message); }
                finally { Volatile.Write(ref _again, 0); }
            });
        }

        internal static List<BaseItem> Items() =>
            Library == null ? new List<BaseItem>() : Library.GetItemList(new InternalItemsQuery
            {
                HasAnyProviderId = new[] { Marker },
                IncludeItemTypes = new[] { "Movie", "Series" },
                Recursive = true
            }).ToList();

        private static void DeleteItems(List<BaseItem> items)
        {
            foreach (var i in items)
            {
                try { Library!.DeleteItem(i, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false }, false); }
                catch (Exception ex) { Log.Warn("Wanted: could not remove " + i.Name + ": " + ex.Message); }
            }
        }

        /// <summary>The real movies and shows (with a file or folder, outside the Wanted libraries), by id.</summary>
        private static HashSet<string> RealIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var wantedRoot = Path.Combine(Folder, "library");
            foreach (var i in Library!.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { "Movie", "Series" }, Recursive = true, IsVirtualItem = false, HasPath = true }))
            {
                if (string.IsNullOrEmpty(i.Path) || i.Path.StartsWith(wantedRoot, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var id in IdsOf(i)) ids.Add(id);
            }
            return ids;
        }

        private static IEnumerable<string> IdsOf(BaseItem i)
        {
            var imdb = i.GetProviderId(MetadataProviders.Imdb);
            if (!string.IsNullOrWhiteSpace(imdb)) yield return "imdb:" + imdb.Trim();
            var type = i is Series ? MediaType.Show : MediaType.Movie;
            var tmdb = i.GetProviderId(MetadataProviders.Tmdb);
            if (!string.IsNullOrWhiteSpace(tmdb)) yield return "tmdb:" + type + ":" + tmdb.Trim();
            var tvdb = i.GetProviderId(MetadataProviders.Tvdb);
            if (i is Series && !string.IsNullOrWhiteSpace(tvdb)) yield return "tvdb:" + tvdb.Trim();
        }

        private static IEnumerable<string> IdsOf(Held t)
        {
            if (t.Imdb.Length > 0) yield return "imdb:" + t.Imdb;
            if (t.Tmdb > 0) yield return "tmdb:" + t.Type + ":" + t.Tmdb;
            if (t.Type == MediaType.Show && t.Tvdb > 0) yield return "tvdb:" + t.Tvdb;
        }

        private static async Task SyncLockedAsync(PluginConfiguration config, CancellationToken ct)
        {
            var json = Json!;
            // The file without the held titles added back: HSC's own view of what is missing.
            var catalog = await Catalog.BuildAsync(config, json, ct, withWanted: false).ConfigureAwait(false);
            if (!catalog.File.Found) { Log.Debug("Wanted: no missing titles file yet"); return; }
            var lists = new HashSet<string>(config.WantedLists ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            bool OnPickedLists(IEnumerable<MissingList.Place> places) => lists.Count == 0 || places.Any(p => lists.Contains(p.List));
            bool KindOn(string type) => type == MediaType.Show ? config.WantedShows : config.WantedMovies;

            var real = RealIds();
            var onLists = MissingList.SourceIds(json);
            Dictionary<string, Held> held;
            lock (Gate) held = Store().Titles.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);

            var desired = new List<Held>();
            var byKey = catalog.Rows.ToDictionary(r => r.Key, StringComparer.OrdinalIgnoreCase);
            foreach (var kind in new[] { MediaType.Movie, MediaType.Show })
            {
                if (!KindOn(kind)) continue;
                // Requested through Wanted: kept (with the Requested badge) until the title arrives or leaves the lists.
                var kept = held.Values.Where(h => h.Type == kind && h.Requested && !IdsOf(h).Any(real.Contains)
                    && !config.Ignored.Contains(h.Key, StringComparer.OrdinalIgnoreCase)
                    && (byKey.ContainsKey(h.Key) || MissingList.OnLists(onLists, h.Imdb, h.Tmdb, h.Type, h.Name, h.Year))).ToList();
                desired.AddRange(kept);
                var room = Math.Max(0, config.WantedMax - kept.Count);
                var fromFile = catalog.Rows
                    .Where(r => r.Type == kind && (r.Status == Catalog.Status.Missing || r.Status == Catalog.Status.NoServer) && OnPickedLists(r.Places))
                    .Where(r => kept.All(k => !string.Equals(k.Key, r.Key, StringComparison.OrdinalIgnoreCase)))
                    .Select(r => Merge(held.TryGetValue(r.Key, out var h) ? h : null, r));
                // HSC counts a Wanted item as in the library, so a held title is gone from its file: still wanted
                // while it is on a list, has no real item and is not in Sonarr / Radarr.
                var stillHeld = held.Values.Where(h => h.Type == kind && !h.Requested && !byKey.ContainsKey(h.Key)
                    && !config.Ignored.Contains(h.Key, StringComparer.OrdinalIgnoreCase)
                    && OnPickedLists(h.Places) && !IdsOf(h).Any(real.Contains)
                    && MissingList.OnLists(onLists, h.Imdb, h.Tmdb, h.Type, h.Name, h.Year));
                var inArr = await InArrAsync(config, kind, stillHeld.ToList(), ct).ConfigureAwait(false);
                desired.AddRange(fromFile.Concat(stillHeld.Where(h => !inArr.Contains(h.Key)))
                    .Where(h => !IdsOf(h).Any(real.Contains))
                    .OrderBy(h => h.BestRank ?? int.MaxValue).ThenBy(h => h.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Take(room));
            }

            await DetailsAsync(config, desired, ct).ConfigureAwait(false);

            var wantedKeys = new HashSet<string>(desired.Select(d => d.Key), StringComparer.OrdinalIgnoreCase);
            var items = Items();
            int removed = 0, made = 0, changed = 0;
            foreach (var item in items.Where(i => !wantedKeys.Contains(i.GetProviderId(Marker) ?? "")).ToList())
            {
                DeleteItems(new List<BaseItem> { item });
                removed++;
            }
            var itemsByKey = items.GroupBy(i => i.GetProviderId(Marker) ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var parents = new Dictionary<string, (Folder? Parent, BaseItem[] Libraries)>();
            foreach (var t in desired)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (itemsByKey.TryGetValue(t.Key, out var existing))
                    {
                        if (await UpdateItemAsync(existing, t, ct).ConfigureAwait(false)) changed++;
                        continue;
                    }
                    var dir = t.Type == MediaType.Show ? ShowsFolder : MoviesFolder;
                    if (!parents.TryGetValue(dir, out var parent))
                    {
                        var folder = Library!.FindByPath(dir, true) as Folder;
                        parents[dir] = parent = (folder, folder != null ? Library.GetCollectionFolders(folder) : Array.Empty<BaseItem>());
                    }
                    if (parent.Parent == null) { Log.Warn("Wanted: the library folder " + dir + " is not known to Emby yet"); continue; }
                    await CreateItemAsync(t, parent.Parent, parent.Libraries, ct).ConfigureAwait(false);
                    made++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Warn("Wanted: " + t.Name + ": " + ex.Message); }
                await Task.Delay(Pace, ct).ConfigureAwait(false);
            }
            lock (Gate)
            {
                Store().Titles = desired;
                Save();
            }
            if (made + changed + removed > 0) Log.Info($"Wanted: {made} made, {changed} changed, {removed} removed ({desired.Count} in all)");
        }

        private static Held Merge(Held? had, Catalog.Row r)
        {
            var h = had ?? new Held { Key = r.Key };
            h.Type = r.Type; h.Name = r.Title; h.Year = r.Year; h.Imdb = r.Imdb; h.Tmdb = r.Tmdb > 0 ? r.Tmdb : h.Tmdb; h.Tvdb = r.Tvdb;
            h.Places = r.Places; h.BestRank = r.BestRank;
            return h;
        }

        /// <summary>The keys of these titles that Sonarr / Radarr (as last read) hold.</summary>
        private static async Task<HashSet<string>> InArrAsync(PluginConfiguration config, string type, List<Held> titles, CancellationToken ct)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var instance = config.InstanceFor(ArrKind.For(type));
            if (instance == null || titles.Count == 0) return result;
            var client = new ArrClient(Json!);
            List<ArrClient.LibraryEntry>? list = client.Stored(instance);
            if (list == null)
            {
                try { list = await client.LibraryAsync(instance, ct).ConfigureAwait(false); }
                catch (Exception ex) { Log.Debug("Wanted: " + instance.Label + ": " + ex.Message); return result; }
            }
            var holdings = new ArrClient.Holdings(list);
            foreach (var t in titles)
                if (holdings.Has(ToTitle(t))) result.Add(t.Key);
            return result;
        }

        internal static MissingList.Title ToTitle(Held h) => new MissingList.Title
        {
            Key = h.Key, Type = h.Type, Name = h.Name, Year = h.Year, Imdb = h.Imdb, Tmdb = h.Tmdb, Tvdb = h.Tvdb, Places = h.Places, BestRank = h.BestRank
        };

        // ---- TMDb: overview, poster and trailer ----

        public sealed class TmdbVideo { public string? key { get; set; } public string? site { get; set; } public string? type { get; set; } public bool official { get; set; } public string? iso_639_1 { get; set; } }
        public sealed class TmdbVideos { public List<TmdbVideo>? results { get; set; } }
        public sealed class TmdbTitle
        {
            public int id { get; set; }
            public string? overview { get; set; }
            public string? poster_path { get; set; }
            public TmdbVideos? videos { get; set; }
        }

        private static async Task DetailsAsync(PluginConfiguration config, List<Held> titles, CancellationToken ct)
        {
            var key = Posters.ApiKey(config);
            var known = Posters.Known(titles.Select(t => t.Key), Json!);
            var toAsk = titles.Count(t => DateTime.UtcNow - t.DetailsUtc > KeepDetails);
            if (toAsk > 0) Log.Info($"Wanted: looking up {toAsk} titles ({(key.Length > 0 ? "TMDb" : "Emby's metadata providers")})");
            foreach (var t in titles.Where(t => DateTime.UtcNow - t.DetailsUtc > KeepDetails))
            {
                if (key.Length == 0)
                {
                    try
                    {
                        var (poster, overview, trailers) = await Posters.EmbyRemoteAsync(ToTitle(t), ct).ConfigureAwait(false);
                        t.Poster = poster.Length > 0 ? poster : known.TryGetValue(t.Key, out var e) ? e.Path : "";
                        t.Overview = overview;
                        t.Trailer = trailers.FirstOrDefault(x => x.IndexOf("youtube", StringComparison.OrdinalIgnoreCase) >= 0) ?? trailers.FirstOrDefault() ?? "";
                        t.DetailsUtc = DateTime.UtcNow;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { Log.Debug("Wanted: Emby's metadata of " + t.Name + ": " + ex.Message); }
                    await Task.Delay(Pace, ct).ConfigureAwait(false);
                    continue;
                }
                try
                {
                    bool show = t.Type == MediaType.Show;
                    int id = t.Tmdb;
                    if (id <= 0 && t.Imdb.Length > 0)
                    {
                        var find = await Posters.Get<Posters.TmdbFind>($"find/{Uri.EscapeDataString(t.Imdb)}?external_source=imdb_id", key, Json!, ct).ConfigureAwait(false);
                        id = ((show ? find?.tv_results : find?.movie_results)?.FirstOrDefault()?.id) ?? 0;
                    }
                    if (id <= 0) { t.DetailsUtc = DateTime.UtcNow; continue; }
                    if (t.Tmdb <= 0) t.Tmdb = id;
                    var lang = Posters.MetadataLanguage();
                    var short2 = lang.Split('-')[0];
                    var d = await Posters.Get<TmdbTitle>((show ? "tv/" : "movie/") + id + "?append_to_response=videos&language=" + Uri.EscapeDataString(lang)
                        + "&include_video_language=" + Uri.EscapeDataString(short2 + ",en,null"), key, Json!, ct).ConfigureAwait(false);
                    if (d != null)
                    {
                        t.Overview = d.overview ?? "";
                        if (!string.IsNullOrEmpty(d.poster_path)) t.Poster = d.poster_path!;
                        var videos = (d.videos?.results ?? new List<TmdbVideo>()).Where(v => v.site == "YouTube" && !string.IsNullOrEmpty(v.key)).ToList();
                        var best = videos.OrderBy(v => v.type == "Trailer" ? 0 : v.type == "Teaser" ? 1 : 2).ThenBy(v => v.official ? 0 : 1)
                            .ThenBy(v => v.iso_639_1 == short2 ? 0 : 1).FirstOrDefault();
                        t.Trailer = best != null ? "https://www.youtube.com/watch?v=" + best.key : "";
                    }
                    t.DetailsUtc = DateTime.UtcNow;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Log.Debug("Wanted: TMDb details of " + t.Name + ": " + ex.Message); }
                await Task.Delay(Pace, ct).ConfigureAwait(false);
            }
        }

        // ---- The items ----

        private static async Task CreateItemAsync(Held t, Folder parent, BaseItem[] libraries, CancellationToken ct)
        {
            BaseItem item = t.Type == MediaType.Show ? new Series() : (BaseItem)new Movie();
            item.Id = Library!.GetNewItemIdFromName(Marker + "|" + t.Key, item.GetType());
            item.DateCreated = DateTimeOffset.UtcNow;
            Fill(item, t);
            item.ImageInfos = await ImagesAsync(t, ct).ConfigureAwait(false);
            item.SetParent(parent);
            Library.CreateItems(new List<BaseItem> { item }, parent, null, libraries, true, ct);
        }

        private static void Fill(BaseItem item, Held t)
        {
            item.Name = t.Name;
            item.ProductionYear = t.Year;
            item.PremiereDate = t.Year > 0 ? new DateTimeOffset(t.Year.Value, 1, 1, 0, 0, 0, TimeSpan.Zero) : (DateTimeOffset?)null;
            // The note first, on its own line: what the heart does (or that it was requested). Emby's apps show
            // the overview as HTML (a plain line break is lost), so the break is a <br>; the note's own <, > and & are escaped.
            var note = WantedText.NoteOf(Plugin.Instance.Configuration, t.Requested).Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            item.Overview = string.IsNullOrWhiteSpace(t.Overview) ? note : note + "<br><br>" + t.Overview;
            // Only the plugin's own id: with IMDb / TMDb ids other plugins and auto-collections would take the
            // title as owned, and a metadata refresh could fetch it again.
            item.SetProviderId(Marker, t.Key);
            item.RemoteTrailers = t.Trailer.Length > 0 ? new[] { t.Trailer } : Array.Empty<string>();
            // Tags others put on the item (a Home Screen Companion source's own tag, say) stay.
            var others = (item.Tags ?? Array.Empty<string>()).Where(x => !string.Equals(x, WantedTag, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(x, RequestedTag, StringComparison.OrdinalIgnoreCase));
            item.Tags = (t.Requested ? new[] { WantedTag, RequestedTag } : new[] { WantedTag }).Concat(others).ToArray();
            item.IsLocked = true;
        }

        /// <summary>The item made right again (state, details, poster); true when something changed.</summary>
        private static async Task<bool> UpdateItemAsync(BaseItem item, Held t, CancellationToken ct)
        {
            string Sig(BaseItem i) => string.Join("|", i.Name, i.ProductionYear, i.Overview, string.Join(",", i.Tags ?? Array.Empty<string>()),
                string.Join(",", i.RemoteTrailers ?? Array.Empty<string>()),
                string.Join(",", (i.ImageInfos ?? Array.Empty<ItemImageInfo>()).Select(x => x.Path + "@" + x.DateModified.Ticks)));
            var before = Sig(item);
            Fill(item, t);
            var images = await ImagesAsync(t, ct).ConfigureAwait(false);
            if (images.Length > 0 || (item.ImageInfos?.Length ?? 0) == 0) item.ImageInfos = images;
            if (Sig(item) == before) return false;
            item.UpdateToRepository(ItemUpdateType.MetadataEdit | ItemUpdateType.ImageUpdate);
            return true;
        }

        private static string FileId(string key)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "").Substring(0, 16).ToLowerInvariant();
        }

        /// <summary>The poster with the badge for the title's state, drawn once per state and kept.</summary>
        private static async Task<ItemImageInfo[]> ImagesAsync(Held t, CancellationToken ct)
        {
            try
            {
                Directory.CreateDirectory(ImagesFolder);
                var id = FileId(t.Key);
                var state = t.Requested ? "requested" : "wanted";
                var label = WantedText.BadgeOf(Plugin.Instance.Configuration, t.Requested);
                var source = Path.Combine(ImagesFolder, id + ".source.jpg");
                // Keyed on the words too: new words in the settings draw the posters again.
                var drawn = Path.Combine(ImagesFolder, id + "." + state + "-" + FileId(label).Substring(0, 8) + ".jpg");
                // TMDb's image server in the size a poster needs, whatever size the lookup gave.
                var url = System.Text.RegularExpressions.Regex.Replace(Posters.Url(t.Poster, "w500"), @"(image\.tmdb\.org/t/p/)[^/]+/", "$1w500/");
                var sourceMark = Path.Combine(ImagesFolder, id + ".source.txt");
                // A new poster: the old drawings go.
                if (url.Length > 0 && (!File.Exists(source) || !File.Exists(sourceMark) || File.ReadAllText(sourceMark) != url))
                {
                    var bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
                    File.WriteAllBytes(source, bytes);
                    File.WriteAllText(sourceMark, url);
                    foreach (var old in Directory.GetFiles(ImagesFolder, id + ".*.jpg").Where(f => !f.EndsWith(".source.jpg"))) File.Delete(old);
                }
                // No poster (any more): the plain card, not an old one.
                if (url.Length == 0 && File.Exists(sourceMark))
                {
                    foreach (var old in Directory.GetFiles(ImagesFolder, id + ".*")) File.Delete(old);
                }
                if (!File.Exists(drawn))
                {
                    var art = Badge.Draw(File.Exists(source) ? File.ReadAllBytes(source) : null, t.Name, t.Requested, label);
                    if (art == null) return Array.Empty<ItemImageInfo>();
                    File.WriteAllBytes(drawn, art);
                    // The same state drawn with other words before: gone.
                    foreach (var old in Directory.GetFiles(ImagesFolder, id + "." + state + "*.jpg").Where(f => !SamePath(f, drawn))) File.Delete(old);
                }
                return new[] { new ItemImageInfo { Path = drawn, Type = ImageType.Primary, DateModified = File.GetLastWriteTimeUtc(drawn) } };
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Log.Warn("Wanted: poster of " + t.Name + ": " + ex.Message);
                return Array.Empty<ItemImageInfo>();
            }
        }

        /// <summary>A real movie or show arrived: its Wanted item goes at once.</summary>
        internal static void OnItemAdded(BaseItem item)
        {
            if (Library == null || !(item is Movie || item is Series) || string.IsNullOrEmpty(item.Path)) return;
            if (item.GetProviderId(Marker) != null || item.Path.StartsWith(Path.Combine(Folder, "library"), StringComparison.OrdinalIgnoreCase)) return;
            var ids = new HashSet<string>(IdsOf(item), StringComparer.OrdinalIgnoreCase);
            if (ids.Count == 0) return;
            List<Held> gone;
            lock (Gate) gone = Store().Titles.Where(t => IdsOf(t).Any(ids.Contains)).ToList();
            if (gone.Count == 0) return;
            var keys = new HashSet<string>(gone.Select(g => g.Key), StringComparer.OrdinalIgnoreCase);
            DeleteItems(Items().Where(i => keys.Contains(i.GetProviderId(Marker) ?? "")).ToList());
            lock (Gate)
            {
                Store().Titles.RemoveAll(t => keys.Contains(t.Key));
                Store().Requests.RemoveAll(r => keys.Contains(r.Key));
                Save();
            }
            Log.Info("Wanted: " + item.Name + " arrived in the library; its Wanted item was removed");
        }

        // ---- Play: a short placeholder clip ----

        internal static string? EncoderPath;
        private const int ClipSeconds = 10;

        /// <summary>The clip for a state, keyed on its words: new words in the settings make a new clip.</summary>
        internal static string ClipPath(bool requested)
        {
            var c = Plugin.Instance.Configuration;
            return Path.Combine(ImagesFolder, (requested ? "clip-requested-" : "clip-wanted-")
                + FileId(WantedText.Line1(c, requested) + "\n" + WantedText.Line2(c, requested)).Substring(0, 8) + ".mp4");
        }

        /// <summary>The Wanted and Requested clips, made once with Emby's ffmpeg from a drawn card.</summary>
        internal static async Task EnsureClipsAsync(CancellationToken ct)
        {
            if (string.IsNullOrEmpty(EncoderPath) || !File.Exists(EncoderPath)) { Log.Warn("Wanted: Emby's ffmpeg was not found; Play shows nothing"); return; }
            Directory.CreateDirectory(ImagesFolder);
            foreach (var requested in new[] { false, true })
            {
                var clip = ClipPath(requested);
                if (File.Exists(clip) && new FileInfo(clip).Length > 0) continue;
                var config = Plugin.Instance.Configuration;
                var card = Badge.Card(requested, WantedText.Line1(config, requested), WantedText.Line2(config, requested));
                if (card == null) continue;
                var png = Path.ChangeExtension(clip, ".png");
                File.WriteAllBytes(png, card);
                var tmp = clip + ".tmp.mp4";
                var args = $"-y -hide_banner -loglevel error -loop 1 -framerate 25 -i \"{png}\" -f lavfi -i anullsrc=r=48000:cl=stereo -t {ClipSeconds} "
                    + $"-c:v libx264 -preset veryfast -tune stillimage -pix_fmt yuv420p -c:a aac -b:a 64k -shortest -movflags +faststart \"{tmp}\"";
                var psi = new System.Diagnostics.ProcessStartInfo(EncoderPath, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                using (var p = System.Diagnostics.Process.Start(psi)!)
                {
                    var err = await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    p.WaitForExit(60000);
                    if (p.ExitCode != 0 || !File.Exists(tmp)) { Log.Warn("Wanted: the clip could not be made: " + err); continue; }
                }
                if (File.Exists(clip)) File.Delete(clip);
                File.Move(tmp, clip);
                Log.Info("Wanted: made " + clip);
                // The clips made with other words before: gone.
                foreach (var old in Directory.GetFiles(ImagesFolder, (requested ? "clip-requested" : "clip-wanted") + "*")
                    .Where(f => !SamePath(f, clip) && !SamePath(f, png))) { try { File.Delete(old); } catch (IOException) { } }
            }
        }

        internal static bool IsRequested(string key)
        {
            lock (Gate) return Store().Titles.Any(t => t.Requested && string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
        }

        // ---- Heart = request ----

        private static readonly Dictionary<string, CancellationTokenSource> Pending = new Dictionary<string, CancellationTokenSource>();
        private static readonly Dictionary<string, DateTime> LastHeart = new Dictionary<string, DateTime>();
        internal static ISessionManager? Sessions;

        private static void ResetPlayState(User user, BaseItem item)
        {
            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);   // after the client's last progress report
                    var data = UserData?.GetUserData(user, item);
                    if (data == null || !(data.Played || data.PlaybackPositionTicks > 0 || data.PlayCount > 0)) return;
                    data.Played = false;
                    data.PlaybackPositionTicks = 0;
                    data.PlayCount = 0;
                    data.LastPlayedDate = null;
                    UserData!.SaveUserData(user, item, data, UserDataSaveReason.TogglePlayed, CancellationToken.None);
                }
                catch (Exception ex) { Log.Debug("Wanted: play state of " + item.Name + ": " + ex.Message); }
            });
        }

        /// <summary>A line on the user's open clients, best effort (Emby's web client shows the text only).</summary>
        private static void Notify(User user, string text)
        {
            if (Sessions == null) return;
            try
            {
                var safe = System.Net.WebUtility.HtmlEncode(text);
                foreach (var s in Sessions.Sessions.Where(x => x.UserInternalId == user.InternalId && x.IsActive).ToList())
                    _ = Sessions.SendMessageCommand(null, s.Id, new MessageCommand { Header = "Arr Companion", Text = safe, TimeoutMs = 6000 }, CancellationToken.None);
            }
            catch (Exception ex) { Log.Debug("Wanted: message to " + user.Name + ": " + ex.Message); }
        }

        internal static MediaBrowser.Model.Activity.IActivityManager? Activity;

        /// <summary>
        /// A request reaches the admins: an entry in Emby's Activity log (the Dashboard) and a line on the
        /// admins' open clients, best effort. Setting "Tell the admins", on by default.
        /// </summary>
        private static void NotifyAdmins(User user, BaseItem item, string title)
        {
            if (!Plugin.Instance.Configuration.WantedNotifyAdmins) return;
            var text = user.Name + " requested " + title;
            try
            {
                Activity?.Create(new MediaBrowser.Model.Activity.ActivityLogEntry
                {
                    Name = text,
                    Type = "ArrCompanionRequest",
                    ShortOverview = Plugin.Instance.Configuration.WantedMode == WantedRequestMode.Queue || Plugin.Instance.Configuration.InstanceFor(ArrKind.For(item is Series ? MediaType.Show : MediaType.Movie)) == null
                        ? "Waiting on the Missing tab of Arr Companion" : "Sent to Sonarr / Radarr",
                    // Emby keys activity entries on internal ids.
                    ItemId = item.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    UserId = user.InternalId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    Severity = MediaBrowser.Model.Logging.LogSeverity.Info
                });
            }
            catch (Exception ex) { Log.Warn("Wanted: activity entry: " + ex.Message); }
            if (Sessions == null || Users == null) return;
            try
            {
                var safe = System.Net.WebUtility.HtmlEncode(text);
                foreach (var s in Sessions.Sessions.Where(x => x.IsActive && x.UserInternalId != user.InternalId).ToList())
                {
                    var u = Users.GetUserById(s.UserInternalId);
                    if (u?.Policy?.IsAdministrator != true) continue;
                    _ = Sessions.SendMessageCommand(null, s.Id, new MessageCommand { Header = "Arr Companion", Text = safe, TimeoutMs = 8000 }, CancellationToken.None);
                }
            }
            catch (Exception ex) { Log.Debug("Wanted: message to the admins: " + ex.Message); }
        }

        internal static void OnUserDataSaved(UserDataSaveEventArgs e)
        {
            var item = e.Item;
            var key = item?.GetProviderId(Marker);
            if (item == null || key == null || e.User == null || e.UserData == null) return;
            var config = Plugin.Instance.Configuration;
            if (!config.WantedEnabled) return;
            if (e.SaveReason != UserDataSaveReason.UpdateUserRating)
            {
                // Played the placeholder clip: nothing to resume or to count as watched.
                if (e.UserData.Played || e.UserData.PlaybackPositionTicks > 0 || e.UserData.PlayCount > 0) ResetPlayState(e.User, item);
                return;
            }
            var userId = e.User.Id.ToString("N");
            var pendingKey = userId + "|" + key;
            lock (Pending)
            {
                if (!e.UserData.IsFavorite)
                {
                    if (Pending.TryGetValue(pendingKey, out var had))
                    {
                        had.Cancel();
                        Pending.Remove(pendingKey);
                        Log.Info($"Wanted: {e.User.Name} took the heart off {item.Name} within the grace period; nothing sent");
                    }
                    return;
                }
                if (Pending.ContainsKey(pendingKey)) return;
                // A client that sends the heart twice: one request.
                if (LastHeart.TryGetValue(pendingKey, out var last) && DateTime.UtcNow - last < TimeSpan.FromMinutes(2)) return;
                if (!config.WantedUsers.Contains(userId))
                {
                    Log.Debug($"Wanted: {e.User.Name} may not request; the heart on {item.Name} does nothing");
                    return;
                }
                lock (Gate) if (Store().Titles.Any(t => t.Key == key && t.Requested)) return;
                var cts = new CancellationTokenSource();
                Pending[pendingKey] = cts;
                var user = e.User;
                Log.Info($"Wanted: {user.Name} hearted {item.Name}; requesting in {config.WantedGraceSeconds} s");
                Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(config.WantedGraceSeconds), cts.Token).ConfigureAwait(false);
                        lock (Pending) { Pending.Remove(pendingKey); LastHeart[pendingKey] = DateTime.UtcNow; }
                        // Still hearted (a heart taken off on another client may not have reached this handler).
                        if (UserData != null && UserData.GetUserData(user, item)?.IsFavorite != true) return;
                        if (await RequestAsync(key, user.Name, CancellationToken.None).ConfigureAwait(false))
                        {
                            // Sent: the heart comes off again, so Favourites does not fill with titles the server lacks.
                            var data = UserData?.GetUserData(user, item);
                            if (data != null && data.IsFavorite)
                            {
                                data.IsFavorite = false;
                                UserData!.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserRating, CancellationToken.None);
                            }
                            var title = item.Name + (item.ProductionYear > 0 ? " (" + item.ProductionYear + ")" : "");
                            Notify(user, WantedText.MessageOf(Plugin.Instance.Configuration, title));
                            NotifyAdmins(user, item, title);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { Log.Warn("Wanted: request of " + item.Name + ": " + ex.Message); }
                });
            }
        }

        /// <summary>A user's request: to Sonarr / Radarr at once, or onto the requests for an admin.</summary>
        internal static async Task<bool> RequestAsync(string key, string userName, CancellationToken ct)
        {
            var config = Plugin.Instance.Configuration;
            Held? t;
            lock (Gate) t = Store().Titles.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            if (t == null || t.Requested) return false;
            var instance = config.InstanceFor(ArrKind.For(t.Type));
            var best = t.Places.Where(p => p.Rank != null).OrderBy(p => p.Rank).FirstOrDefault() ?? t.Places.FirstOrDefault();
            var entry = new History.Entry
            {
                AtUtc = DateTime.UtcNow, Key = t.Key, Title = t.Name, Year = t.Year, Type = t.Type, By = "Wanted · " + userName,
                List = best?.List ?? "", Rank = best?.Rank, InstanceId = instance?.Id ?? "", InstanceName = instance?.Label ?? ""
            };
            if (config.WantedMode == WantedRequestMode.Queue || instance == null)
            {
                lock (Gate)
                {
                    var r = Store().Requests.FirstOrDefault(x => x.Key == t.Key);
                    if (r == null) Store().Requests.Add(r = new Request { Key = t.Key, Title = t.Name, Year = t.Year, Type = t.Type, AtUtc = DateTime.UtcNow });
                    if (!r.Users.Contains(userName)) r.Users.Add(userName);
                    Save();
                }
                entry.Queued = true;
                entry.Message = instance == null ? $"Requested; {ArrKind.Label(ArrKind.For(t.Type))} is not set up, so it waits on the Missing tab" : "Requested; waiting for an admin on the Missing tab";
                History.Add(new[] { entry }, Json!);
                await MarkRequestedAsync(t.Key, userName, ct).ConfigureAwait(false);
                Log.Info($"Wanted: {userName} requested {t.Name}; queued");
                return true;
            }
            var res = await new ArrClient(Json!).AddAsync(instance, ToTitle(t), ArrClient.AddOptions.From(instance), ct).ConfigureAwait(false);
            entry.Success = res.Success; entry.AlreadyIn = res.AlreadyIn; entry.Message = res.Message;
            History.Add(new[] { entry }, Json!);
            if (res.Success || res.AlreadyIn)
            {
                await MarkRequestedAsync(t.Key, userName, ct).ConfigureAwait(false);
                Log.Info($"Wanted: {userName} requested {t.Name}; added to {instance.Label}");
                return true;
            }
            Log.Warn($"Wanted: {userName} requested {t.Name}; {instance.Label}: {res.Message}");
            return false;
        }

        /// <summary>The item shows Requested (badge and tag).</summary>
        internal static async Task MarkRequestedAsync(string key, string userName, CancellationToken ct)
        {
            Held? t;
            lock (Gate)
            {
                t = Store().Titles.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                if (t == null) return;
                t.Requested = true;
                if (userName.Length > 0 && !t.RequestedBy.Split(',').Contains(userName)) t.RequestedBy = t.RequestedBy.Length == 0 ? userName : t.RequestedBy + "," + userName;
                Save();
            }
            var item = Items().FirstOrDefault(i => string.Equals(i.GetProviderId(Marker), key, StringComparison.OrdinalIgnoreCase));
            if (item != null) await UpdateItemAsync(item, t, ct).ConfigureAwait(false);
        }

        /// <summary>An admin added titles from the Missing tab: their requests are done.</summary>
        internal static async Task AddedAsync(IEnumerable<string> keys, CancellationToken ct)
        {
            var set = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            List<string> held;
            lock (Gate)
            {
                Store().Requests.RemoveAll(r => set.Contains(r.Key));
                held = Store().Titles.Where(t => set.Contains(t.Key)).Select(t => t.Key).ToList();
                Save();
            }
            foreach (var k in held) await MarkRequestedAsync(k, "", ct).ConfigureAwait(false);
        }

        /// <summary>Approved without Sonarr / Radarr: off the queue; the item keeps the Requested badge.</summary>
        internal static void Approved(string key)
        {
            lock (Gate)
            {
                if (Store().Requests.RemoveAll(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase)) > 0) Save();
            }
        }

        /// <summary>Declined on the Missing tab: off the queue, and the item shows Wanted again.</summary>
        internal static async Task DeclineAsync(string key, CancellationToken ct)
        {
            Held? t;
            lock (Gate)
            {
                Store().Requests.RemoveAll(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));
                t = Store().Titles.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
                if (t != null) { t.Requested = false; t.RequestedBy = ""; }
                Save();
            }
            lock (Pending)
                foreach (var k in LastHeart.Keys.Where(k => k.EndsWith("|" + key, StringComparison.OrdinalIgnoreCase)).ToList()) LastHeart.Remove(k);
            if (t == null) return;
            var item = Items().FirstOrDefault(i => string.Equals(i.GetProviderId(Marker), key, StringComparison.OrdinalIgnoreCase));
            if (item != null) await UpdateItemAsync(item, t, ct).ConfigureAwait(false);
        }

        /// <summary>Hidden on the Missing tab: its requests go (the item goes at the next sync).</summary>
        internal static void Declined(IEnumerable<string> keys)
        {
            var set = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
            lock (Gate)
            {
                if (Store().Requests.RemoveAll(r => set.Contains(r.Key)) > 0) Save();
            }
        }
    }
}
