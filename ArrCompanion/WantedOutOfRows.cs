using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Users;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml.Linq;

namespace ArrCompanion
{
    /// <summary>
    /// Setting "Keep the Wanted libraries out of users' other home rows, Latest and My Media" (off by default;
    /// off, nothing is written to users). Emby adds every new library to a home row set to "all libraries
    /// except …", so the Wanted titles show in such rows. On, for every user, the way Home Screen Companion
    /// keeps its ranked libraries out: the libraries' GUIDs go in LatestItemsExcludes and MyMediaExcludes, and
    /// their internal id and GUID in the excluded folders of each saved home row on all libraries (no
    /// ParentId), except the rows meant to show them (see Skip). Written only when something changes.
    ///
    /// The template user of Home Screen Companion's Copy &amp; Sync gets them too: Copy all compares each row
    /// whole (excluded folders included) and replaces a user's rows that differ from the template's. Every
    /// id written is remembered in wanted-out-of-rows.json (outside the wanted folder, which goes when Wanted
    /// is turned off) and exactly those are taken out again when the setting or Wanted is turned off or the
    /// plugin is uninstalled. Copy &amp; Sync re-adds some users' rows with new ids, so a row is also known by
    /// what it shows (type, name, parent, tags).
    /// </summary>
    internal static class WantedOutOfRows
    {
        private static readonly object Gate = new object();
        private static string RecordPath => Path.Combine(Plugin.Instance.DataFolderPath, "wanted-out-of-rows.json");

        public sealed class RecordShape
        {
            public List<string> Ids { get; set; } = new List<string>();        // every id ever written (rows: internal + GUID)
            public List<string> Before { get; set; } = new List<string>();     // "user|row" that had them before: not ours
            public List<UserRecord> Users { get; set; } = new List<UserRecord>();
        }

        public sealed class UserRecord
        {
            public string UserId { get; set; } = "";
            public List<string> Latest { get; set; } = new List<string>();
            public List<string> MyMedia { get; set; } = new List<string>();
            public List<RowRecord> Rows { get; set; } = new List<RowRecord>();
        }

        public sealed class RowRecord
        {
            public string SectionId { get; set; } = "";
            public string Signature { get; set; } = "";
            public List<string> Folders { get; set; } = new List<string>();   // added to ExcludedFolders
            public List<string> Query { get; set; } = new List<string>();     // added to Query.ExcludeUserViewIds
        }

        /// <summary>As the settings say: in when Wanted and the setting are on, else out.</summary>
        internal static void Apply()
        {
            var c = Plugin.Instance?.Configuration;
            Run(c != null && c.WantedEnabled && c.WantedOutOfRows);
        }

        /// <summary>Everything written taken out again.</summary>
        internal static void Undo() => Run(false);

        private static void Run(bool keepOut)
        {
            var users = Wanted.Users;
            if (users == null || Wanted.Library == null || Wanted.Json == null) return;
            lock (Gate)
            {
                try { RunLocked(keepOut, users); }
                catch (Exception ex) { Log.Warn("Wanted out of rows: " + ex.Message); }
            }
        }

        private static void RunLocked(bool keepOut, IUserManager users)
        {
            var libs = keepOut ? Wanted.LibraryIds() : new List<(string Internal, string Guid)>();
            var record = Load();
            if (libs.Count == 0 && record == null) return;   // off and nothing written: nothing to do
            bool first = record == null;
            record ??= new RecordShape();

            var configIds = libs.Select(l => l.Guid).ToList();
            var rowIds = libs.SelectMany(l => new[] { l.Internal, l.Guid }).ToList();
            foreach (var id in rowIds) if (!record.Ids.Contains(id, StringComparer.OrdinalIgnoreCase)) record.Ids.Add(id);
            var known = record.Ids.ToList();
            var ctx = new Context(known);

            int usersChanged = 0, rowsChanged = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var user in users.GetUserList(new UserQuery()))
            {
                var userId = user.Id.ToString("N");
                seen.Add(userId);
                try
                {
                    var rec = record.Users.FirstOrDefault(u => u.UserId == userId);
                    if (rec == null) { rec = new UserRecord { UserId = userId }; record.Users.Add(rec); }

                    // Latest and My Media: the user configuration, by GUID.
                    var cfg = users.GetUserConfiguration(user);
                    var latest = Reconcile(cfg.LatestItemsExcludes, rec.Latest, configIds);
                    var myMedia = Reconcile(cfg.MyMediaExcludes, rec.MyMedia, configIds);
                    if (latest != null || myMedia != null)
                    {
                        if (latest != null) cfg.LatestItemsExcludes = latest;
                        if (myMedia != null) cfg.MyMediaExcludes = myMedia;
                        users.UpdateConfiguration(user.InternalId, cfg);
                        usersChanged++;
                    }

                    // Saved home rows carry their own excluded folders.
                    var sections = users.GetHomeSections(user.InternalId, CancellationToken.None)?.Sections ?? Array.Empty<ContentSection>();
                    var present = new HashSet<string>(sections.Select(s => s.Id ?? ""), StringComparer.OrdinalIgnoreCase);
                    var claimed = new HashSet<RowRecord>();
                    foreach (var section in sections)
                    {
                        if (string.IsNullOrEmpty(section.Id)) continue;
                        var sig = Signature(section);
                        // By id; else a remembered row whose id is gone and that shows the same (Copy & Sync re-added it).
                        var row = rec.Rows.FirstOrDefault(r => r.SectionId == section.Id && !claimed.Contains(r))
                                  ?? rec.Rows.FirstOrDefault(r => !present.Contains(r.SectionId) && r.Signature == sig && !claimed.Contains(r));
                        var folders = section.ExcludedFolders;
                        var query = QueryExcludes(section);
                        bool ofKind = ctx.Eligible(section, userId);
                        bool eligible = keepOut && ofKind;
                        if (row == null)
                        {
                            if (!ofKind) continue;   // never a row of another kind (e.g. HSC's top-list rows, which exclude every library)
                            // A row that already has them and is not one of ours: a copy of a row we wrote (Copy &
                            // Sync), unless it had them before the setting was first turned on.
                            var had = Has(folders, known).Concat(Has(query, known)).ToList();
                            if (first && had.Count > 0) { record.Before.Add(userId + "|" + sig); continue; }
                            if (had.Count > 0 && record.Before.Contains(userId + "|" + sig)) continue;
                            if (!keepOut && had.Count == 0) continue;
                            row = new RowRecord { SectionId = section.Id, Signature = sig, Folders = Has(folders, known), Query = Has(query, known) };
                            rec.Rows.Add(row);
                        }
                        claimed.Add(row);
                        row.SectionId = section.Id;
                        row.Signature = sig;
                        var want = eligible ? rowIds : new List<string>();
                        var newFolders = Reconcile(folders, row.Folders, want);
                        // Query.ExcludeUserViewIds only where the row already uses it (else it would change from null).
                        var newQuery = query != null ? Reconcile(query, row.Query, want) : null;
                        if (newFolders == null && newQuery == null) continue;
                        if (newFolders != null) section.ExcludedFolders = newFolders;
                        if (newQuery != null) SetQueryExcludes(section, newQuery);
                        users.UpdateHomeSection(user.InternalId, section, CancellationToken.None);
                        rowsChanged++;
                    }
                    // Rows that are gone, and rows with nothing of ours left, are forgotten.
                    rec.Rows.RemoveAll(r => !claimed.Contains(r) || (r.Folders.Count == 0 && r.Query.Count == 0));
                }
                catch (Exception ex) { Log.Warn("Wanted out of rows: user " + user.Name + ": " + ex.Message); }
            }
            foreach (var line in ctx.Skipped.Distinct()) Log.Debug("Wanted out of rows: left alone: " + line);
            record.Users.RemoveAll(u => !seen.Contains(u.UserId) || u.Latest.Count == 0 && u.MyMedia.Count == 0 && u.Rows.Count == 0);
            if (usersChanged + rowsChanged > 0)
                Log.Info($"Wanted libraries {(keepOut ? "kept out of" : "put back in")} {usersChanged} users' Latest / My Media and {rowsChanged} home rows");
            if (!keepOut && record.Users.Count == 0) Delete();
            else Save(record);
        }

        // ---- Which rows ----

        private sealed class Context
        {
            private readonly HashSet<string> _wantedLibs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly List<(string Internal, string Guid)> _allLibs = new List<(string, string)>();
            private readonly HashSet<string> _hscTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);       // tags of HSC's sources: its own rows
            private readonly HashSet<string> _hscWantedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // sources whose rule takes the Wanted / Requested tag
            private readonly HashSet<string> _wantedItemTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<string> _hscRowIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // tracked by HSC, or copied by Copy & Sync from a source / top-list
            private readonly Dictionary<string, string?> _tagNames = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            internal readonly List<string> Skipped = new List<string>();

            internal Context(List<string> wantedLibIds)
            {
                foreach (var l in wantedLibIds) _wantedLibs.Add(l);
                foreach (var f in Wanted.Library!.GetVirtualFolders())
                {
                    if (string.IsNullOrEmpty(f.ItemId) || !long.TryParse(f.ItemId, out var n)) continue;
                    var guid = Wanted.Library.GetItemById(n)?.Id.ToString("N") ?? "";
                    _allLibs.Add((f.ItemId, guid));
                }
                foreach (var item in Wanted.Items())
                    foreach (var t in item.Tags ?? Array.Empty<string>()) _wantedItemTags.Add(t);
                ReadHsc();
            }

            private void ReadHsc()
            {
                try
                {
                    var dir = Path.GetDirectoryName(Plugin.Instance.ConfigurationFilePath);
                    var path = dir == null ? null : Path.Combine(dir, "HomeScreenCompanion.xml");
                    if (path == null || !File.Exists(path)) return;
                    var doc = XDocument.Load(path);
                    foreach (var tc in doc.Descendants("TagConfig"))
                    {
                        var tags = new List<string>();
                        var tag = (string?)tc.Element("Tag");
                        if (!string.IsNullOrWhiteSpace(tag)) tags.Add(tag!.Trim());
                        tags.AddRange((tc.Element("ExtraTags")?.Elements() ?? Enumerable.Empty<XElement>()).Select(e => e.Value.Trim()).Where(v => v.Length > 0));
                        foreach (var t in tags) _hscTags.Add(t);
                        // Rules: MediaInfoFilters/…/Criteria ("Tag:exact:Wanted") and MediaInfoConditions.
                        var rules = tc.Descendants("Criteria").SelectMany(c => c.Elements()).Select(e => e.Value)
                            .Concat((tc.Element("MediaInfoConditions")?.Elements() ?? Enumerable.Empty<XElement>()).Select(e => e.Value));
                        if (rules.Any(r => r.StartsWith("Tag:", StringComparison.OrdinalIgnoreCase) && NamedLikeWanted(r.Substring(r.LastIndexOf(':') + 1))))
                            foreach (var t in tags) _hscWantedTags.Add(t);
                    }
                    foreach (var id in doc.Descendants("HomeSectionTracking").Select(t => (string?)t.Element("SectionId")))
                        if (!string.IsNullOrEmpty(id)) _hscRowIds.Add(id!);
                    foreach (var a in doc.Descendants("HomeSyncAddition"))
                    {
                        var key = (string?)a.Element("Key") ?? "";
                        var id = (string?)a.Element("SectionId");
                        if (!string.IsNullOrEmpty(id) && (key.StartsWith("src:", StringComparison.Ordinal) || key.StartsWith("tl:", StringComparison.Ordinal)))
                            _hscRowIds.Add(id!);
                    }
                }
                catch (Exception ex) { Log.Warn("Wanted out of rows: Home Screen Companion's settings could not be read: " + ex.Message); }
            }

            private static bool NamedLikeWanted(string name) =>
                name.IndexOf(Wanted.WantedTag, StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf(Wanted.RequestedTag, StringComparison.OrdinalIgnoreCase) >= 0;

            private string? TagName(string id)
            {
                if (_tagNames.TryGetValue(id, out var name)) return name;
                name = null;
                if (long.TryParse(id, out var n)) name = Wanted.Library!.GetItemById(n)?.Name;
                else if (Guid.TryParse(id, out var g)) name = Wanted.Library!.GetItemById(g)?.Name;
                return _tagNames[id] = name;
            }

            /// <summary>
            /// A row on all libraries (no ParentId) that is not meant to show the Wanted titles: not My Media,
            /// a collection or playlist row, not Home Screen Companion's own (its sources' tags, its tracked
            /// rows), not a row on a tag the Wanted items carry or named like Wanted / Requested, not a row on
            /// the Wanted libraries only. Unsure: left alone.
            /// </summary>
            internal bool Eligible(ContentSection s, string userId)
            {
                string label = (s.CustomName ?? s.Name ?? s.SectionType ?? "") + " (user " + userId + ")";
                if (!string.IsNullOrWhiteSpace(s.ParentId)) return false;
                var type = s.SectionType ?? "";
                if (type == "userviews" || type == "boxset" || type == "collections" || type == "playlist") return false;
                if (_hscRowIds.Contains(s.Id ?? "")) return false;
                foreach (var id in (s.Query?.TagIds ?? Array.Empty<string>()).Where(t => !string.IsNullOrWhiteSpace(t)))
                {
                    var name = TagName(id.Trim());
                    if (name == null) { Skipped.Add(label + ": tag " + id + " not found"); return false; }
                    if (_hscTags.Contains(name) || _hscWantedTags.Contains(name) || _wantedItemTags.Contains(name) || NamedLikeWanted(name)) return false;
                }
                // On the Wanted libraries only: every other library excluded.
                var ex = new HashSet<string>((s.ExcludedFolders ?? Array.Empty<string>()).Select(e => e.Trim().Replace("-", "")), StringComparer.OrdinalIgnoreCase);
                var included = _allLibs.Where(l => !ex.Contains(l.Internal) && !ex.Contains(l.Guid)).ToList();
                if (included.Count > 0 && included.All(l => _wantedLibs.Contains(l.Internal))) return false;
                return true;
            }
        }

        // ---- Helpers ----

        /// <summary>A row by what it shows, for when Copy &amp; Sync gives it a new id.</summary>
        private static string Signature(ContentSection s) => string.Join("|", s.SectionType ?? "", s.CustomName ?? s.Name ?? "", s.ParentId ?? "",
            string.Join(",", s.Query?.TagIds ?? Array.Empty<string>()));

        private static List<string> Has(string[]? list, List<string> ids) =>
            (list ?? Array.Empty<string>()).Where(x => ids.Contains(x, StringComparer.OrdinalIgnoreCase)).ToList();

        /// <summary>
        /// The list with ours as wanted: ours no longer wanted taken out, wanted ones missing added (and
        /// remembered). Null when nothing changes. Never touches an id that is not ours.
        /// </summary>
        private static string[]? Reconcile(string[]? current, List<string> ours, List<string> want)
        {
            var list = (current ?? Array.Empty<string>()).ToList();
            bool changed = false;
            foreach (var id in ours.Where(o => !want.Contains(o, StringComparer.OrdinalIgnoreCase)).ToList())
            {
                ours.Remove(id);
                if (list.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) > 0) changed = true;
            }
            foreach (var id in want)
            {
                if (list.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    continue;   // there already (ours from before, or the admin's own): left as it is
                }
                list.Add(id);
                if (!ours.Contains(id, StringComparer.OrdinalIgnoreCase)) ours.Add(id);
                changed = true;
            }
            return changed ? list.ToArray() : null;
        }

        private static string[]? QueryExcludes(ContentSection s)
        {
            try
            {
                var q = s.Query;
                return q?.GetType().GetProperty("ExcludeUserViewIds")?.GetValue(q) as string[];
            }
            catch (Exception) { return null; }
        }

        private static void SetQueryExcludes(ContentSection s, string[] ids)
        {
            try
            {
                var q = s.Query;
                var p = q?.GetType().GetProperty("ExcludeUserViewIds");
                if (p != null && p.CanWrite && p.PropertyType == typeof(string[])) p.SetValue(q, ids);
            }
            catch (Exception) { }
        }

        private static RecordShape? Load()
        {
            try
            {
                if (!File.Exists(RecordPath)) return null;
                var r = Wanted.Json!.DeserializeFromFile<RecordShape>(RecordPath);
                if (r == null) return null;
                r.Ids ??= new List<string>(); r.Before ??= new List<string>(); r.Users ??= new List<UserRecord>();
                foreach (var u in r.Users)
                {
                    u.Latest ??= new List<string>(); u.MyMedia ??= new List<string>(); u.Rows ??= new List<RowRecord>();
                    foreach (var row in u.Rows) { row.Folders ??= new List<string>(); row.Query ??= new List<string>(); }
                }
                return r;
            }
            catch (Exception ex) { Log.Warn("wanted-out-of-rows.json could not be read: " + ex.Message); return null; }
        }

        private static void Save(RecordShape r)
        {
            try { Wanted.Json!.SerializeToFile(r, RecordPath); }
            catch (Exception ex) { Log.Warn("wanted-out-of-rows.json could not be saved: " + ex.Message); }
        }

        private static void Delete()
        {
            try { if (File.Exists(RecordPath)) File.Delete(RecordPath); }
            catch (Exception ex) { Log.Warn("wanted-out-of-rows.json could not be removed: " + ex.Message); }
        }
    }
}
