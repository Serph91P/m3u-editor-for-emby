using System;
using System.Collections.Generic;
using System.Linq;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>
    /// Recognizes a channel that does not play. Emby does not tell the plugin why a transcode ended, but a
    /// client that keeps retrying makes the same playback end the same channel shortly after opening it, again
    /// and again. Switching channels or stopping does not: each playback then ends only once.
    /// </summary>
    internal sealed class ChannelFailureNotifier
    {
        private const int FailuresBeforeNotice = 2;
        private static readonly TimeSpan ShortLived = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

        private readonly Action<string, string> _notify;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly Dictionary<string, Failures> _failures = new Dictionary<string, Failures>(StringComparer.Ordinal);

        /// <summary>Creates a notifier that reports through <paramref name="notify"/>.</summary>
        /// <param name="notify">Receives the play session ID and the channel name, at most once per failing playback.</param>
        public ChannelFailureNotifier(Action<string, string> notify, Func<DateTimeOffset> utcNow = null)
        {
            _notify = notify;
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        }

        public void OnTranscodeEnded(string channelId, string channelName, string playSessionId, DateTimeOffset openedAt)
        {
            var now = _utcNow();
            if (string.IsNullOrEmpty(playSessionId) || now - openedAt >= ShortLived) return;

            lock (_failures)
            {
                foreach (var expired in _failures.Where(f => now - f.Value.LastAt >= Window).Select(f => f.Key).ToList())
                    _failures.Remove(expired);

                var key = playSessionId + "\n" + channelId;
                if (!_failures.TryGetValue(key, out var failures))
                    _failures[key] = failures = new Failures();
                failures.LastAt = now;
                if (++failures.Count != FailuresBeforeNotice) return;
            }
            _notify(playSessionId, channelName);
        }

        private sealed class Failures
        {
            public int Count;
            public DateTimeOffset LastAt;
        }
    }
}
