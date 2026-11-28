using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Logging;
using Emby.M3uEditor.Plugin.Util;

namespace Emby.M3uEditor.Plugin.Service
{
    // Keep the original open's ownership when native PlaybackInfo replaces only the play session.
    public sealed class LiveTvPlaybackEntryPoint : IServerEntryPoint, IDisposable
    {
        private readonly ISessionManager _sessions;
        private readonly IMediaSourceManager _sources;
        private readonly ILogger _logger;
        private readonly MethodInfo _closeConsumer;
        // PlayState is only the last projection; an unstarted retry can still own this source.
        private static readonly FieldInfo NativePlaySessions = typeof(SessionInfo).GetField("_playSessions", BindingFlags.Instance | BindingFlags.NonPublic);
        private readonly ConditionalWeakTable<PlaySessionInfo, PlaybackStopEventArgs> _pendingStops = new ConditionalWeakTable<PlaySessionInfo, PlaybackStopEventArgs>();
        private bool _running;

        public LiveTvPlaybackEntryPoint(ISessionManager sessions, IMediaSourceManager sources, ILogManager logManager)
        {
            _sessions = sessions;
            _sources = sources;
            _logger = logManager?.GetLogger("M3uEditor.LiveTv");
            // The 4.8 SDK only exposes close-all; never use it for consumer cleanup.
            _closeConsumer = typeof(IMediaSourceManager).GetMethod("CloseLiveStream", new[] { typeof(string), typeof(string) });
        }

        public void Run()
        {
            if (_running || _closeConsumer == null) return;
            _running = true;
            _sessions.PlaybackStart += OnPlaybackStart;
            _sessions.PlaybackStopped += OnPlaybackStopped;
        }

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            _sessions.PlaybackStart -= OnPlaybackStart;
            _sessions.PlaybackStopped -= OnPlaybackStopped;
        }

        private M3uEditorLiveStream FindStream(PlaybackProgressEventArgs args)
        {
            if (string.IsNullOrEmpty(args?.MediaSourceId)) return null;
            return _sources.GetLiveStreamInfoByUniqueId(args.MediaSourceId) as M3uEditorLiveStream;
        }

        private void OnPlaybackStart(object sender, PlaybackProgressEventArgs args)
        {
            FindStream(args)?.BindPlaybackSession(args.Session, args.PlaySessionId, _sessions.Sessions);
            if (args?.PlaySession == null) return;
            PlaybackStopEventArgs pending;
            lock (_pendingStops)
            {
                if (!_pendingStops.TryGetValue(args.PlaySession, out pending)) return;
                _pendingStops.Remove(args.PlaySession);
            }
            CloseStoppedConsumer(pending, args.PlaySession);
        }

        private void OnPlaybackStopped(object sender, PlaybackStopEventArgs args) => CloseStoppedConsumer(args);

        private async void CloseStoppedConsumer(PlaybackStopEventArgs args, PlaySessionInfo replacement = null)
        {
            try
            {
                if (args == null || (args.PlaySession != null && args.PlaySession.Id != args.PlaySessionId)) return;
                var stream = FindStream(args);
                if (stream == null) return;
                string consumerId;
                if (args.PlaySession != null)
                {
                    // Native events are queued; a stop may arrive before its start callback.
                    stream.BindPlaybackSession(args.Session, args.PlaySessionId, _sessions.Sessions, args.PlaySession);
                    consumerId = stream.TakeRenegotiatedConsumer(args.Session, args.PlaySessionId);
                }
                else
                {
                    lock (_pendingStops)
                        consumerId = TakeReplacedConsumer(stream, args, replacement);
                }
                if (consumerId != null)
                    await ((Task)_closeConsumer.Invoke(_sources, new object[] { stream.MediaSource.LiveStreamId, consumerId })).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // async-void event boundary: even unexpected post-await failures must not escape into the host.
                if (Diagnostics.IsEnabled)
                    _logger?.Warn("Live TV renegotiated playback cleanup failed.");
            }
        }

        private string TakeReplacedConsumer(M3uEditorLiveStream stream, PlaybackStopEventArgs stop, PlaySessionInfo replacement)
        {
            var session = stop.Session;
            if (!stream.IsMissingSessionOwner(session, stop.PlaySessionId) ||
                !(NativePlaySessions?.GetValue(session) is ConcurrentDictionary<string, PlaySessionInfo> playSessions)) return null;

            var switchedSourceId = session.PlayState.MediaSourceId;
            if (replacement != null && (!ReferenceEquals(session.GetPlaySessionInfo(replacement.Id), replacement) ||
                replacement.PlayState.MediaSourceId != switchedSourceId)) return null;

            var plays = playSessions.ToArray();
            var hasActiveReplacement = false;
            foreach (var play in plays)
            {
                var sourceId = play.Value.PlayState.MediaSourceId;
                if (sourceId == stop.MediaSourceId) return null;
                if (string.IsNullOrEmpty(sourceId))
                {
                    // The replacement's source is only visible after start. Wait for that exact native play.
                    if (replacement == null && plays.Length == 1) _pendingStops.GetValue(play.Value, _ => stop);
                    return null;
                }
                hasActiveReplacement |= sourceId == switchedSourceId;
            }
            if (!hasActiveReplacement ||
                !(_sources.GetLiveStreamInfoByUniqueId(switchedSourceId) is M3uEditorLiveStream active) || ReferenceEquals(active, stream)) return null;
            return stream.TakeRenegotiatedConsumer(session, stop.PlaySessionId, switchedSourceId);
        }
    }
}
