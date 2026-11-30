using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Events;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ArrCompanion
{
    /// <summary>Wanted on the home screen: hearts and arriving titles reach Wanted here.</summary>
    public class WantedEntry : IServerEntryPoint
    {
        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private readonly ITaskManager _tasks;
        private Timer? _startTimer;
        private Timer? _rowsTimer;
        private readonly object _rowsLock = new object();

        public WantedEntry(ILibraryManager library, IUserManager users, IUserDataManager userData, IFileSystem fileSystem, IJsonSerializer json, ILogManager logManager,
            ISessionManager sessions, IMediaEncoder mediaEncoder, MediaBrowser.Model.Activity.IActivityManager activity, ITaskManager tasks)
        {
            _tasks = tasks;
            Wanted.Sessions = sessions;
            Wanted.Activity = activity;
#pragma warning disable CS0618 // IFfmpegManager is newer than Emby 4.9
            try { Wanted.EncoderPath = mediaEncoder.EncoderPath; } catch (Exception) { }
#pragma warning restore CS0618
            Log.Initialize(logManager);
            _library = library; _users = users; _userData = userData;
            Wanted.Library = library;
            Wanted.Users = users;
            Wanted.UserData = userData;
            Wanted.FileSystem = fileSystem;
            Wanted.Json = json;
        }

        public void Run()
        {
            _userData.UserDataSaved += OnUserDataSaved;
            _library.ItemAdded += OnItemAdded;
            // Wanted kept out of other home rows: again after a task (Home Screen Companion's Copy & Sync
            // rewrites rows) and for a new user (twice: Emby's new-user page saves the settings in steps).
            _tasks.TaskCompleted += OnTaskCompleted;
            _users.UserCreated += OnUserCreated;
            // After the library and the other plugins are up.
            _startTimer = new Timer(_ => Wanted.SyncInBackground(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            try { Wanted.OnUserDataSaved(e); }
            catch (Exception ex) { Log.Warn("Wanted heart: " + ex.Message); }
        }

        private void OnItemAdded(object? sender, ItemChangeEventArgs e)
        {
            var item = e.Item;
            if (item == null) return;
            Task.Run(() =>
            {
                try { Wanted.OnItemAdded(item); }
                catch (Exception ex) { Log.Warn("Wanted arrival: " + ex.Message); }
            });
        }

        private void OnTaskCompleted(object? sender, TaskCompletionEventArgs e) => RowsSoon(TimeSpan.FromSeconds(15));

        private void OnUserCreated(object? sender, GenericEventArgs<User> e)
        {
            RowsSoon(TimeSpan.FromSeconds(5));
            Task.Delay(TimeSpan.FromMinutes(1)).ContinueWith(_ => RowsSoon(TimeSpan.Zero));
        }

        // Debounced: one run after the last event.
        private void RowsSoon(TimeSpan delay)
        {
            var c = Plugin.Instance?.Configuration;
            if (c == null || !c.WantedEnabled || !c.WantedOutOfRows) return;
            lock (_rowsLock)
            {
                if (_rowsTimer == null) _rowsTimer = new Timer(_ => WantedOutOfRows.Apply(), null, delay, Timeout.InfiniteTimeSpan);
                else _rowsTimer.Change(delay, Timeout.InfiniteTimeSpan);
            }
        }

        public void Dispose()
        {
            _userData.UserDataSaved -= OnUserDataSaved;
            _library.ItemAdded -= OnItemAdded;
            _tasks.TaskCompleted -= OnTaskCompleted;
            _users.UserCreated -= OnUserCreated;
            _startTimer?.Dispose();
            _rowsTimer?.Dispose();
        }
    }

    /// <summary>
    /// A Wanted item plays a 10-second placeholder ("Not in the library yet" / "Requested"): a title without
    /// any source breaks some clients' detail pages (Apple TV).
    /// </summary>
    public class WantedSource : IMediaSourceProvider
    {
        public Task<List<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
        {
            var key = item.GetProviderId(Wanted.Marker);
            if (key == null) return Task.FromResult(new List<MediaSourceInfo>());
            var clip = Wanted.ClipPath(Wanted.IsRequested(key));
            if (!System.IO.File.Exists(clip)) return Task.FromResult(new List<MediaSourceInfo>());
            return Task.FromResult(new List<MediaSourceInfo>
            {
                new MediaSourceInfo
                {
                    Id = "arrcompanion_" + item.Id.ToString("N"),
                    Name = "Wanted",
                    Path = clip,
                    Protocol = MediaProtocol.File,
                    Type = MediaSourceType.Default,
                    Container = "mp4",
                    IsRemote = false,
                    SupportsDirectPlay = true,
                    SupportsDirectStream = true,
                    SupportsTranscoding = true,
                    SupportsProbing = false,
                    // No run time and no streams: the detail page shows no length, "Ends at" or video line.
                    RunTimeTicks = null,
                    MediaStreams = new List<MediaStream>()
                }
            });
        }

        // Emby 4.9 and 4.10 differ in this signature; with both the type loads on either.
        public Task<ILiveStream> OpenMediaSource(string openToken, string consumerId, List<ILiveStream> currentLiveStreams,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public virtual Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
