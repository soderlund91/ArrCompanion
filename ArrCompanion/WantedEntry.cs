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
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ArrCompanion
{
    /// <summary>Wanted on the home screen: hearts, new users and arriving titles reach Wanted here.</summary>
    public class WantedEntry : IServerEntryPoint
    {
        private readonly ILibraryManager _library;
        private readonly IUserManager _users;
        private readonly IUserDataManager _userData;
        private Timer? _startTimer;

        public WantedEntry(ILibraryManager library, IUserManager users, IUserDataManager userData, IFileSystem fileSystem, IJsonSerializer json, ILogManager logManager,
            ISessionManager sessions, IMediaEncoder mediaEncoder)
        {
            Wanted.Sessions = sessions;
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
            _users.UserCreated += OnUserCreated;
            _library.ItemAdded += OnItemAdded;
            // After the library and the other plugins are up.
            _startTimer = new Timer(_ => Wanted.SyncInBackground(), null, TimeSpan.FromSeconds(60), Timeout.InfiniteTimeSpan);
        }

        private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
        {
            try { Wanted.OnUserDataSaved(e); }
            catch (Exception ex) { Log.Warn("Wanted heart: " + ex.Message); }
        }

        private void OnUserCreated(object? sender, GenericEventArgs<User> e)
        {
            try { if (e.Argument != null) Wanted.OnUserCreated(e.Argument); }
            catch (Exception ex) { Log.Warn("Wanted new user: " + ex.Message); }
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

        public void Dispose()
        {
            _userData.UserDataSaved -= OnUserDataSaved;
            _users.UserCreated -= OnUserCreated;
            _library.ItemAdded -= OnItemAdded;
            _startTimer?.Dispose();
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
                    RunTimeTicks = TimeSpan.FromSeconds(10).Ticks,
                    Bitrate = 300000,
                    Size = new System.IO.FileInfo(clip).Length,
                    MediaStreams = new List<MediaStream>
                    {
                        new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264", Width = 1280, Height = 720, BitRate = 230000, IsDefault = true, PixelFormat = "yuv420p", Profile = "High" },
                        new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Channels = 2, SampleRate = 48000, BitRate = 64000, IsDefault = true }
                    },
                    DefaultAudioStreamIndex = 1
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
