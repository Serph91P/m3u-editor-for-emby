using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>
    /// Caches the stream limit reported by m3u-editor. Playback starts use the cached value;
    /// only the first start, or a start that would otherwise be rejected, waits for a request.
    /// </summary>
    internal sealed class UpstreamStreamLimit
    {
        private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

        private readonly Func<PluginConfiguration, Task<int?>> _fetch;
        private readonly Func<DateTime> _utcNow;
        private readonly object _lock = new object();
        private string _source;
        private int? _limit;
        private DateTime _attemptedAt;
        private DateTime _succeededAt;
        private Task _refresh;

        public UpstreamStreamLimit(Func<PluginConfiguration, Task<int?>> fetch, Func<DateTime> utcNow = null)
        {
            _fetch = fetch;
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        /// <summary>Returns the reported limit, or null when m3u-editor has not reported a usable one.</summary>
        public async Task<int?> GetAsync(PluginConfiguration config, bool requireCurrent, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(config?.BaseUrl)) return null;

            Task refresh = null;
            bool wait;
            lock (_lock)
            {
                var source = config.BaseUrl + "\n" + config.Username + "\n" + config.Password;
                if (!string.Equals(source, _source, StringComparison.Ordinal))
                {
                    _source = source;
                    _limit = null;
                    _attemptedAt = _succeededAt = DateTime.MinValue;
                    _refresh = null;
                }

                var now = _utcNow();
                // A rejection must not be based on an old limit, but retrying clients must not flood the server.
                var due = now - _attemptedAt >= RetryAfter &&
                    (requireCurrent || now - _succeededAt >= FreshFor);
                if (_refresh == null && due)
                {
                    _attemptedAt = now;
                    _refresh = RefreshAsync(config, source);
                }
                refresh = _refresh;
                wait = requireCurrent || _limit == null;
            }

            if (refresh != null && wait)
            {
                var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                    await Task.WhenAny(refresh, cancelled.Task).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            lock (_lock) return _limit;
        }

        private async Task RefreshAsync(PluginConfiguration config, string source)
        {
            // Leave the caller's lock before any fetch code runs.
            await Task.Yield();
            int? limit = null;
            try
            {
                limit = await _fetch(config).ConfigureAwait(false);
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
                    if (string.Equals(source, _source, StringComparison.Ordinal))
                    {
                        if (limit > 0)
                        {
                            _limit = limit;
                            _succeededAt = _utcNow();
                        }
                        _refresh = null;
                    }
                }
            }
        }
    }
}
