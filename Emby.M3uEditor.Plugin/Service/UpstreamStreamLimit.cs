using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Client;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>
    /// Caches the stream limit reported by m3u-editor. Playback starts use the cached result;
    /// only a start without a cached result, or one that would otherwise be rejected, waits for a request.
    /// </summary>
    internal sealed class UpstreamStreamLimit
    {
        private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

        private readonly Func<(string Url, string Username, string Password), Task<M3uEditorConnectionResult>> _fetch;
        private readonly Func<DateTime> _utcNow;
        private readonly object _lock = new object();
        private (string Url, string Username, string Password) _source;
        private long _sourceGeneration;
        private int? _limit;
        private DateTime _attemptedAt;
        private DateTime _succeededAt;
        private Task _refresh;

        public UpstreamStreamLimit(
            Func<(string Url, string Username, string Password), Task<M3uEditorConnectionResult>> fetch,
            Func<DateTime> utcNow = null)
        {
            _fetch = fetch;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>Returns the reported limit, or null when m3u-editor has not reported a usable one.</summary>
        public async Task<int?> GetAsync(PluginConfiguration config, bool requireCurrent, CancellationToken cancellationToken)
        {
            var source = (Url: config?.BaseUrl, Username: config?.Username, Password: config?.Password);
            Task refresh;
            bool wait;
            long generation;
            lock (_lock)
            {
                if (!_source.Equals(source))
                {
                    _source = source;
                    _sourceGeneration++;
                    _limit = null;
                    _attemptedAt = _succeededAt = DateTime.MinValue;
                    _refresh = null;
                }
                if (string.IsNullOrWhiteSpace(source.Url)) return null;

                generation = _sourceGeneration;
                var now = _utcNow();
                // A rejection must not be based on an old limit, but retrying clients must not flood the server.
                var due = now - _attemptedAt >= RetryAfter &&
                    (requireCurrent || now - _succeededAt >= FreshFor);
                if (_refresh == null && due)
                {
                    _attemptedAt = now;
                    _refresh = RefreshAsync(source, generation);
                }
                refresh = _refresh;
                wait = requireCurrent || _succeededAt == DateTime.MinValue;
            }

            if (refresh != null && wait)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                    await Task.WhenAny(refresh, cancelled.Task).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            lock (_lock) return generation == _sourceGeneration ? _limit : null;
        }

        private async Task RefreshAsync((string Url, string Username, string Password) source, long generation)
        {
            // Leave the caller's lock before any fetch code runs.
            await Task.Yield();
            M3uEditorConnectionResult result = null;
            try
            {
                result = await _fetch(source).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is IOException || ex is OperationCanceledException ||
                ex is InvalidOperationException || ex is FormatException)
            {
                // Unreachable or invalid upstream: keep the last known limit.
            }
            finally
            {
                // Runs for unexpected errors too, so that a later start can ask again.
                lock (_lock)
                {
                    // A request from before a source change stays stale even if the same account returns.
                    if (generation == _sourceGeneration)
                    {
                        if (result?.Success == true)
                        {
                            _limit = result.MaxConnections;
                            _succeededAt = _utcNow();
                        }
                        _refresh = null;
                    }
                }
            }
        }
    }
}
