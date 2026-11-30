using MediaBrowser.Model.Plugins;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ArrCompanion
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        // Sonarr and Radarr servers. The page shows one of each for now; everything that picks a
        // server goes through ArrInstance.Id, so more of each kind only needs the page.
        public List<ArrInstance> Instances { get; set; } = new List<ArrInstance>();

        // The missing titles file (missing_titles.json). Empty = the one Home Screen Companion keeps.
        public string MissingListPath { get; set; } = "";

        // For the posters. Empty = Home Screen Companion's TMDb key.
        public string TmdbApiKey { get; set; } = "";

        public List<ArrRule> Rules { get; set; } = new List<ArrRule>();
        // Rules run a few minutes after the file changes, not only on the scheduled task.
        public bool RunRulesOnListChange { get; set; } = true;

        // Titles never shown as missing nor added by a rule (TitleKey).
        public List<string> Ignored { get; set; } = new List<string>();

        // The languages the users speak (ISO 639-1): titles in them show green, any other as foreign.
        // Empty in the file = English (a list with a default would get the saved items added to it).
        public List<string> MyLanguages { get; set; } = new List<string>();

        // The ratings shown as pills on the Missing tab, in this order: imdb, rt, rtaudience, metacritic,
        // letterboxd, mdblist. A string, not a list: "" (none picked) stays "".
        public string RatingPills { get; set; } = "imdb,rt";
        internal static readonly string[] RatingSources = { "imdb", "rt", "rtaudience", "metacritic", "letterboxd", "mdblist" };

        // ---- Wanted on the home screen: the missing titles as items in two libraries of the plugin's own ----
        public bool WantedEnabled { get; set; }
        public bool WantedMovies { get; set; } = true;
        public bool WantedShows { get; set; } = true;
        public List<string> WantedLists { get; set; } = new List<string>();   // list names; empty = every list
        public int WantedMax { get; set; } = 50;                              // per kind
        public List<string> WantedUsers { get; set; } = new List<string>();   // user ids (N) whose heart requests
        public string WantedMode { get; set; } = WantedRequestMode.Direct;    // direct | queue
        public int WantedGraceSeconds { get; set; } = 60;                     // a heart taken back within this sends nothing
        public bool WantedNotifyAdmins { get; set; } = true;                  // a request: an Activity log entry and a message to admins
        public bool WantedOutOfRows { get; set; }                             // the Wanted libraries kept out of users' other home rows, Latest and My Media

        // The words Wanted puts on the posters, the Play card, the description and the message; empty = the default.
        public string WantedTextBadge { get; set; } = "";
        public string WantedTextRequestedBadge { get; set; } = "";
        public string WantedTextCardLine1 { get; set; } = "";
        public string WantedTextCardLine2 { get; set; } = "";
        public string WantedTextRequestedLine1 { get; set; } = "";
        public string WantedTextRequestedLine2 { get; set; } = "";
        public string WantedTextNote { get; set; } = "";
        public string WantedTextRequestedNote { get; set; } = "";
        public string WantedTextMessage { get; set; } = "";

        /// <summary>Ids for new instances and rules, and a rule's server that no longer exists.</summary>
        internal void Normalize()
        {
            Instances ??= new List<ArrInstance>();
            Rules ??= new List<ArrRule>();
            Ignored ??= new List<string>();
            MyLanguages = Codes(MyLanguages);
            var pills = (RatingPills ?? "").Split(',').Select(p => p.Trim().ToLowerInvariant()).ToList();
            RatingPills = string.Join(",", RatingSources.Where(pills.Contains));
            if (MyLanguages.Count == 0) MyLanguages.Add("en");
            foreach (var i in Instances)
            {
                if (string.IsNullOrWhiteSpace(i.Id)) i.Id = Guid.NewGuid().ToString("N");
                i.Kind = i.Kind == ArrKind.Sonarr ? ArrKind.Sonarr : ArrKind.Radarr;
            }
            foreach (var r in Rules)
            {
                if (string.IsNullOrWhiteSpace(r.Id)) r.Id = Guid.NewGuid().ToString("N");
                if (!string.IsNullOrEmpty(r.InstanceId) && Instances.All(i => i.Id != r.InstanceId)) r.InstanceId = "";
                r.Languages = Codes(r.Languages);
                r.ExcludeLanguages = Codes(r.ExcludeLanguages);
                r.MinMatch = Math.Max(0, Math.Min(100, r.MinMatch));
                r.MinImdb = Math.Round(Math.Max(0, Math.Min(10, r.MinImdb)), 1);
                r.MinRt = Math.Max(0, Math.Min(100, r.MinRt));
                r.MyLanguagesMode = r.MyLanguagesMode == ArrRule.Mine.Only || r.MyLanguagesMode == ArrRule.Mine.Not ? r.MyLanguagesMode : "";
            }
            WantedLists = (WantedLists ?? new List<string>()).Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            WantedUsers = (WantedUsers ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim().Replace("-", "").ToLowerInvariant()).Distinct().ToList();
            WantedMax = Math.Max(1, Math.Min(500, WantedMax <= 0 ? 50 : WantedMax));
            WantedMode = WantedMode == WantedRequestMode.Queue ? WantedRequestMode.Queue : WantedRequestMode.Direct;
            WantedGraceSeconds = Math.Max(5, Math.Min(3600, WantedGraceSeconds <= 0 ? 60 : WantedGraceSeconds));
            Ignored = Ignored.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>The languages set as the users' own; English when none is.</summary>
        internal List<string> MyLanguageCodes()
        {
            var codes = Codes(MyLanguages);
            return codes.Count > 0 ? codes : new List<string> { "en" };
        }

        private static List<string> Codes(List<string>? codes) =>
            (codes ?? new List<string>()).Select(ArrCompanion.Languages.Code).Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        /// <summary>The server for a kind: the one asked for, else the first of that kind that is set up.</summary>
        internal ArrInstance? InstanceFor(string kind, string? instanceId = null)
        {
            var ofKind = (Instances ?? new List<ArrInstance>()).Where(i => i.Kind == kind && i.IsSetUp).ToList();
            return ofKind.FirstOrDefault(i => !string.IsNullOrEmpty(instanceId) && i.Id == instanceId) ?? ofKind.FirstOrDefault();
        }
    }

    /// <summary>The words Wanted shows: the admin's own, else these defaults.</summary>
    public static class WantedText
    {
        public const string Badge = "WANTED";
        public const string RequestedBadge = "REQUESTED";
        public const string CardLine1 = "NOT IN THE LIBRARY YET";
        public const string CardLine2 = "ADD IT TO YOUR FAVOURITES TO REQUEST IT";
        public const string RequestedLine1 = "REQUESTED";
        public const string RequestedLine2 = "IT WILL BE HERE WHEN IT HAS BEEN DOWNLOADED";
        public const string Note = "Not in the library yet. Press \u2665 to request it.";
        public const string RequestedNote = "Requested. It will appear in the library once it's downloaded.";
        public const string Message = "Requested: {title}";

        private static string Or(string? own, string fallback) => string.IsNullOrWhiteSpace(own) ? fallback : own!.Trim();

        internal static string BadgeOf(PluginConfiguration c, bool requested) => requested ? Or(c.WantedTextRequestedBadge, RequestedBadge) : Or(c.WantedTextBadge, Badge);
        internal static string Line1(PluginConfiguration c, bool requested) => requested ? Or(c.WantedTextRequestedLine1, RequestedLine1) : Or(c.WantedTextCardLine1, CardLine1);
        internal static string Line2(PluginConfiguration c, bool requested) => requested ? Or(c.WantedTextRequestedLine2, RequestedLine2) : Or(c.WantedTextCardLine2, CardLine2);
        internal static string NoteOf(PluginConfiguration c, bool requested) => requested ? Or(c.WantedTextRequestedNote, RequestedNote) : Or(c.WantedTextNote, Note);
        internal static string MessageOf(PluginConfiguration c, string title)
        {
            var m = Or(c.WantedTextMessage, Message);
            return m.IndexOf("{title}", StringComparison.OrdinalIgnoreCase) >= 0
                ? System.Text.RegularExpressions.Regex.Replace(m, "\\{title\\}", title.Replace("$", "$$"), System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                : m + " " + title;
        }

        /// <summary>Everything that changes what is drawn or written on the items.</summary>
        internal static string Signature(PluginConfiguration c) => string.Join("\u001F", BadgeOf(c, false), BadgeOf(c, true), Line1(c, false), Line2(c, false),
            Line1(c, true), Line2(c, true), NoteOf(c, false), NoteOf(c, true));
    }

    public static class WantedRequestMode
    {
        public const string Direct = "direct";   // a heart adds the title to Sonarr / Radarr
        public const string Queue = "queue";     // a heart puts it on the Missing tab's requests for an admin
    }

    public static class ArrKind
    {
        public const string Sonarr = "sonarr";
        public const string Radarr = "radarr";

        public static string For(string mediaType) => mediaType == MediaType.Show ? Sonarr : Radarr;
        public static string Label(string kind) => kind == Sonarr ? "Sonarr" : "Radarr";
    }

    public static class MediaType
    {
        public const string Movie = "movie";
        public const string Show = "show";
    }

    public class ArrInstance
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = ArrKind.Radarr;
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public string ApiKey { get; set; } = "";

        // What an add uses unless the add dialog says otherwise (a rule always uses these).
        public string RootFolderPath { get; set; } = "";
        public int QualityProfileId { get; set; }
        public bool Monitored { get; set; } = true;
        public bool SearchOnAdd { get; set; } = true;
        public string MinimumAvailability { get; set; } = "released";   // Radarr: announced | inCinemas | released
        public string SeriesMonitor { get; set; } = "all";               // Sonarr: all | future | missing | existing | firstSeason | latestSeason | pilot | none
        public bool SeasonFolder { get; set; } = true;                   // Sonarr

        // The root folder last picked in the Add dialog: the dialog starts on it next time. Kept
        // by the server (an add sets it, a settings save keeps it); rules never use it.
        public string LastRootFolderPath { get; set; } = "";

        internal string BaseUrl => (Url ?? "").Trim().TrimEnd('/');
        internal string Key => (ApiKey ?? "").Trim();
        internal bool IsSetUp => BaseUrl.Length > 0 && Key.Length > 0;
        internal bool HasDefaults => (RootFolderPath ?? "").Trim().Length > 0 && QualityProfileId > 0;
        internal string Label => string.IsNullOrWhiteSpace(Name) ? ArrKind.Label(Kind) : Name.Trim();
    }

    /// <summary>
    /// Adds the titles that are missing from the library and high on a list: "the top 3 of
    /// Trending", "every movie on Oscars 2026 from 2020 on".
    /// </summary>
    public class ArrRule
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Enabled { get; set; } = true;
        public string List { get; set; } = "";          // the list's name in the file; "" = any list
        public string MediaType { get; set; } = "";     // movie | show | "" = both
        public int TopN { get; set; } = 3;              // places 1..TopN on the list; 0 = anywhere on it
        public int MinYear { get; set; }                // 0 = any year
        public int MaxPerRun { get; set; }              // 0 = no limit
        public string InstanceId { get; set; } = "";    // "" = the first server of the kind
        public List<string> Languages { get; set; } = new List<string>();         // only these original languages (ISO 639-1); empty = any
        public List<string> ExcludeLanguages { get; set; } = new List<string>();  // never these
        public int MinMatch { get; set; }               // match with the server's watching at least this (0-100); 0 = any
        public string MyLanguagesMode { get; set; } = "";   // only | not: the languages under Settings; "" = either
        public double MinImdb { get; set; }             // IMDb rating at least this (0-10); 0 = any
        public int MinRt { get; set; }                  // Rotten Tomatoes at least this % (0-100); 0 = any

        public static class Mine
        {
            public const string Only = "only";
            public const string Not = "not";
        }

        internal bool UsesDetails => (Languages?.Count ?? 0) > 0 || (ExcludeLanguages?.Count ?? 0) > 0 || MinMatch > 0
            || MyLanguagesMode == Mine.Only || MyLanguagesMode == Mine.Not;

        internal bool UsesRatings => MinImdb > 0 || MinRt > 0;

        /// <summary>The rule with "only / not my languages" turned into its language lists.</summary>
        internal ArrRule WithMyLanguages(List<string> mine)
        {
            if (MyLanguagesMode != Mine.Only && MyLanguagesMode != Mine.Not) return this;
            var copy = (ArrRule)MemberwiseClone();
            if (MyLanguagesMode == Mine.Only) copy.Languages = (Languages ?? new List<string>()).Concat(mine).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            else copy.ExcludeLanguages = (ExcludeLanguages ?? new List<string>()).Concat(mine).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            copy.MyLanguagesMode = "";
            return copy;
        }
    }
}
