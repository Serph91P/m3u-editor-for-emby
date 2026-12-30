using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Client;
using Emby.M3uEditor.Plugin.Client.Models;
using MediaBrowser.Model.Logging;
using STJ = System.Text.Json;
using Emby.M3uEditor.Plugin.Util;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>
    /// Service for generating M3U playlists and XMLTV EPG files for Live TV.
    /// </summary>
    public class LiveTvService : IDisposable
    {
        private static readonly STJ.JsonSerializerOptions JsonOptions = new STJ.JsonSerializerOptions
        {
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
            PropertyNameCaseInsensitive = true,
        };

        private readonly ILogger _logger;
        private readonly Func<int, HttpClient> _httpClientFactory;
        private readonly Func<PluginConfiguration> _configurationProvider;
        private readonly Action _saveConfiguration;
        private readonly Func<DateTime> _utcNow;
        private readonly SemaphoreSlim _m3uLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _lineupLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _epgLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _xmltvLock = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim _primaryLock = new SemaphoreSlim(1, 1);
        private PrimaryGuideScope _primaryScope;
        private readonly object _perChannelEpgLock = new object();
        private long _cacheGeneration;
        private List<LiveStreamInfo> _lineup;
        private DateTime _lineupValidUntil;
        private ExceptionDispatchInfo _lineupFailure;
        private DateTime _lineupRetryAfter;
        private string _effectiveConfigurationKey;
        private bool _lineupStateNeedsSave;

        private Dictionary<int, (List<EpgProgram> Programs, DateTime CacheTime)> _perChannelEpgCache
            = new Dictionary<int, (List<EpgProgram>, DateTime)>();

        // XMLTV bulk EPG cache: epg_channel_id → programs (populated from /xmltv.php)
        private volatile Dictionary<string, List<EpgProgram>> _xmltvCache;
        private DateTime _xmltvCacheTime = DateTime.MinValue;
        // _xmltvFailed is set true after a fetch failure to avoid hammering the server.
        // It is reset either by InvalidateCache() or automatically once the cache TTL
        // has elapsed from the failure time, allowing transparent recovery.
        private volatile bool _xmltvFailed;
        private DateTime _xmltvFailedTime = DateTime.MinValue;
        private Dictionary<int, string> _epgChannelIdByStreamId = new Dictionary<int, string>();

        private volatile string _cachedM3U;
        private volatile string _cachedEpgXml;
        private DateTime _m3uCacheTime = DateTime.MinValue;
        private DateTime _epgCacheTime = DateTime.MinValue;
        private bool _disposed;

        public LiveTvService(ILogger logger)
            : this(
                logger,
                timeout => Plugin.CreateHttpClient(timeout),
                () => Plugin.Instance.Configuration,
                () => Plugin.Instance.SaveConfiguration())
        {
        }

        internal LiveTvService(ILogger logger, Func<int, HttpClient> httpClientFactory)
            : this(
                logger,
                httpClientFactory,
                () => Plugin.Instance.Configuration,
                () => Plugin.Instance.SaveConfiguration())
        {
        }

        internal LiveTvService(
            ILogger logger,
            Func<int, HttpClient> httpClientFactory,
            Func<PluginConfiguration> configurationProvider,
            Action saveConfiguration,
            Func<DateTime> utcNow = null)
        {
            _logger = logger;
            _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
            _configurationProvider = configurationProvider ?? throw new ArgumentNullException(nameof(configurationProvider));
            _saveConfiguration = saveConfiguration ?? throw new ArgumentNullException(nameof(saveConfiguration));
            _utcNow = utcNow ?? (() => DateTime.UtcNow);
        }

        private PluginConfiguration GetConfiguration()
        {
            lock (Plugin.ConfigurationTransactionGate)
            {
                var config = _configurationProvider()
                    ?? throw new InvalidOperationException("Plugin configuration is unavailable.");
                var key = STJ.JsonSerializer.Serialize(new
                {
                    config.BaseUrl,
                    config.Username,
                    config.Password,
                    config.HttpUserAgent,
                    config.EnableLiveTv,
                    config.LiveTvOutputFormat,
                    config.EpgSource,
                    config.CustomEpgUrl,
                    config.EpgCacheMinutes,
                    config.EpgDaysToFetch,
                    config.M3UCacheMinutes,
                    config.SelectedLiveCategoryIds,
                    config.IncludeAdultChannels,
                    config.ChannelRemoveTerms,
                    config.EnableChannelNameCleaning,
                    config.UseM3uLogoForAllChannelImages
                });
                lock (_perChannelEpgLock)
                {
                    if (_effectiveConfigurationKey != null && _effectiveConfigurationKey != key)
                    {
                        InvalidateCache();
                        M3uEditorTunerHost.Instance?.ClearCaches();
                    }
                    _effectiveConfigurationKey = key;
                }
                return config;
            }
        }

        internal void RefreshConfiguration() { GetConfiguration(); }
        internal long CacheGeneration { get { lock (_perChannelEpgLock) return _cacheGeneration; } }
        internal bool PublishIfCurrent(long generation, CancellationToken cancellationToken, Action publish)
        {
            lock (_perChannelEpgLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _cacheGeneration) return false;
                publish();
                return true;
            }
        }

        internal static void RequireCurrentLineup(bool isCurrent)
        {
            if (!isCurrent) throw new InvalidOperationException("The Live TV lineup changed during this request. Retry the request.");
        }

        /// <summary>Exposed for unit testing only: indicates whether the last XMLTV fetch failed.</summary>
        internal bool XmltvFailed => _xmltvFailed;

        /// <summary>Exposed for unit testing only: the time the last XMLTV fetch failure occurred.</summary>
        internal DateTime XmltvFailedTime => _xmltvFailedTime;

        /// <summary>Exposed for unit testing only: whether the M3U cache is populated.</summary>
        internal bool HasCachedM3U => _cachedM3U != null;

        /// <summary>Exposed for unit testing only: whether the EPG XML cache is populated.</summary>
        internal bool HasCachedEpgXml => _cachedEpgXml != null;

        /// <summary>Exposed for unit testing only: number of entries in the per-channel EPG cache.</summary>
        internal int PerChannelEpgCacheCount
        {
            get { lock (_perChannelEpgLock) { return _perChannelEpgCache.Count; } }
        }

        /// <summary>Exposed for unit testing only: whether the bulk XMLTV cache is populated.</summary>
        internal bool HasXmltvCache => _xmltvCache != null;

        /// <summary>
        /// Gets the M3U playlist for Live TV channels.
        /// </summary>
        public async Task<string> GetM3UPlaylistAsync(CancellationToken cancellationToken)
        {
            await _m3uLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var snapshot = await GetChannelSnapshotAsync(cancellationToken, useFreshSnapshot: true).ConfigureAwait(false);
                var config = snapshot.Configuration;
                lock (_perChannelEpgLock)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireCurrentLineup(snapshot.Generation == _cacheGeneration);
                    if (_cachedM3U != null
                        && _utcNow() - _m3uCacheTime < TimeSpan.FromMinutes(config.M3UCacheMinutes))
                        return _cachedM3U;
                }

                _logger.Info("Generating M3U playlist");
                Dictionary<int, string> categoryMap;
                try
                {
                    var categories = await GetLiveCategoriesAsync(cancellationToken).ConfigureAwait(false);
                    categoryMap = categories.ToDictionary(c => c.CategoryId, c => c.CategoryName);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    _logger.Warn("Failed to fetch live categories for M3U group-title; categories will be omitted ({0})", ex.GetType().Name);
                    categoryMap = new Dictionary<int, string>();
                }

                var channels = snapshot.Channels;
                GetConfiguration();
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] m3u-build channels={0} categories={1}",
                        channels.Count, categoryMap.Count);
                }
                var m3u = GenerateM3U(channels, config, categoryMap);

                lock (_perChannelEpgLock)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RequireCurrentLineup(snapshot.Generation == _cacheGeneration);
                    _cachedM3U = m3u;
                    _m3uCacheTime = _utcNow();
                    return m3u;
                }
            }
            finally
            {
                _m3uLock.Release();
            }
        }

        /// <summary>
        /// Gets the XMLTV EPG for Live TV channels.
        /// </summary>
        public async Task<string> GetXmltvEpgAsync(CancellationToken cancellationToken)
        {
            await _epgLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = GetConfiguration();
                if (_cachedEpgXml != null && DateTime.UtcNow - _epgCacheTime < TimeSpan.FromMinutes(config.EpgCacheMinutes))
                {
                    _logger.Debug("Returning cached XMLTV EPG");
                    return _cachedEpgXml;
                }

                _logger.Info("Generating XMLTV EPG");
                var snapshot = await GetChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
                var channels = snapshot.Channels;
                config = GetConfiguration();
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] xmltv-build sourceChannels={0} epgSource={1} days={2}",
                        channels.Count, config.EpgSource, config.EpgDaysToFetch);
                }
                var epgXml = await GenerateXmltvAsync(channels, config, cancellationToken).ConfigureAwait(false);
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] xmltv-build complete bytes={0}", Encoding.UTF8.GetByteCount(epgXml));
                }

                lock (_perChannelEpgLock)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (snapshot.Generation == _cacheGeneration)
                    {
                        _cachedEpgXml = epgXml;
                        _epgCacheTime = DateTime.UtcNow;
                    }
                }

                return epgXml;
            }
            finally
            {
                _epgLock.Release();
            }
        }

        /// <summary>
        /// Gets the live TV categories from the Xtream API.
        /// </summary>
        public async Task<List<Category>> GetLiveCategoriesAsync(CancellationToken cancellationToken)
        {
            var config = GetConfiguration();
            var url = string.Format(
                CultureInfo.InvariantCulture,
                "{0}/player_api.php?username={1}&password={2}&action=get_live_categories",
                config.BaseUrl, Uri.EscapeDataString(config.Username ?? string.Empty), Uri.EscapeDataString(config.Password ?? string.Empty));

            using (var httpClient = _httpClientFactory(10))
            {
                var json = await GetStringAsync(httpClient, url, cancellationToken).ConfigureAwait(false);
                var categories = STJ.JsonSerializer.Deserialize<List<Category>>(json, JsonOptions)
                    ?? new List<Category>();
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] live-categories fetched count={0}", categories.Count);
                }
                return categories.OrderBy(c => c.CategoryName).ToList();
            }
        }

        /// <summary>
        /// Invalidates the M3U and EPG caches.
        /// </summary>
        public void InvalidateCache()
        {
            lock (_perChannelEpgLock)
            {
                _cacheGeneration++;
                _cachedM3U = null;
                _lineup = null;
                _lineupFailure = null;
                _primaryScope = null;
                _cachedEpgXml = null;
                _m3uCacheTime = DateTime.MinValue;
                _epgCacheTime = DateTime.MinValue;
                _perChannelEpgCache = new Dictionary<int, (List<EpgProgram>, DateTime)>();
                _xmltvCache = null;
                _xmltvCacheTime = DateTime.MinValue;
                _xmltvFailed = false;
                _xmltvFailedTime = DateTime.MinValue;
                _epgChannelIdByStreamId = new Dictionary<int, string>();
            }
            _logger.Info("Live TV cache invalidated");
        }

        /// <summary>
        /// Gets filtered channels from the Xtream API, applying category filters,
        /// adult filtering, and channel overrides.
        /// </summary>
        internal async Task<List<LiveStreamInfo>> GetFilteredChannelsAsync(CancellationToken cancellationToken)
        {
            return (await GetChannelSnapshotAsync(cancellationToken).ConfigureAwait(false)).Channels;
        }

        internal async Task<(List<LiveStreamInfo> Channels, long Generation, PluginConfiguration Configuration)> GetChannelSnapshotAsync(
            CancellationToken cancellationToken, bool useFreshSnapshot = false)
        {
            await _lineupLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                PluginConfiguration config;
                long generation;
                lock (Plugin.ConfigurationTransactionGate)
                {
                    config = GetConfiguration();
                    lock (_perChannelEpgLock)
                    {
                        generation = _cacheGeneration;
                        if (useFreshSnapshot)
                        {
                            var now = _utcNow();
                            if (_lineupFailure != null && now < _lineupRetryAfter) _lineupFailure.Throw();
                            if (_lineup != null && now < _lineupValidUntil) return (_lineup, generation, config);
                        }
                    }
                }

                try
                {
                    return await FetchChannelSnapshotAsync(config, generation, useFreshSnapshot, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException || ex is STJ.JsonException || ex is System.IO.IOException
                    || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    var diagnostics = IsLiveTvDiagnosticsEnabled();
                    PublishIfCurrent(generation, cancellationToken, () =>
                    {
                        _lineup = null;
                        _lineupFailure = ExceptionDispatchInfo.Capture(ex);
                        _lineupRetryAfter = _utcNow().AddSeconds(5);
                        if (diagnostics) _logger.Info("[livetv-diag] lineup check failed");
                    });
                    throw;
                }
            }
            finally
            {
                _lineupLock.Release();
            }
        }

        private async Task<(List<LiveStreamInfo> Channels, long Generation, PluginConfiguration Configuration)> FetchChannelSnapshotAsync(
            PluginConfiguration config, long generation, bool cacheSnapshot, CancellationToken cancellationToken)
        {
            var diagnostics = IsLiveTvDiagnosticsEnabled();
            if (diagnostics)
            {
                _logger.Info("[livetv-diag] channel-filter start selectedCategories={0} includeAdult={1} nameCleaning={2}",
                    config.SelectedLiveCategoryIds != null ? config.SelectedLiveCategoryIds.Length : 0,
                    config.IncludeAdultChannels,
                    config.EnableChannelNameCleaning);
            }

            var allChannels = await FetchAllChannelsAsync(config, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (diagnostics)
            {
                _logger.Info("[livetv-diag] all-channel-fetch rawChannels={0}", allChannels.Count);
            }

            // A duplicate stream ID is ambiguous even if filtering would leave only one of its rows.
            if (allChannels.Any(channel => channel == null)) throw new STJ.JsonException("Invalid live lineup entry.");
            var providerLineupWasEmpty = allChannels.Count == 0;
            allChannels = allChannels.GroupBy(channel => channel.StreamId)
                .Where(group => group.Key > 0 && group.Count() == 1).Select(group => group.First()).ToList();
            if (config.SelectedLiveCategoryIds != null && config.SelectedLiveCategoryIds.Length > 0)
            {
                var beforeCategoryFilter = allChannels.Count;
                allChannels = FilterChannelsBySelectedCategories(allChannels, config.SelectedLiveCategoryIds);
                if (diagnostics)
                {
                    _logger.Info("[livetv-diag] category-filter before={0} after={1} removed={2}",
                        beforeCategoryFilter, allChannels.Count, beforeCategoryFilter - allChannels.Count);
                }
            }

            var beforeAdultFilter = allChannels.Count;
            // Filter adult channels
            if (!config.IncludeAdultChannels)
            {
                allChannels = allChannels.Where(c => !c.IsAdultChannel).ToList();
            }
            if (diagnostics)
            {
                _logger.Info("[livetv-diag] adult-filter before={0} after={1} removed={2}",
                    beforeAdultFilter, allChannels.Count, beforeAdultFilter - allChannels.Count);
                LogLiveTvChannelDiagnostics(allChannels, "filtered");
            }

            // Channel hash: detect changes and invalidate dependent caches.
            // This is the canonical drift-detection point; ALL Live-TV cache layers
            // (M3U, EPG XML, bulk XMLTV, per-channel EPG, tuner channel cache) must
            // be wiped here, otherwise renamed/added/deleted channels at the Xtream
            // provider remain invisible until each layer's TTL expires independently.
            var newHash = StrmSyncService.ComputeChannelListHash(allChannels);
            lock (Plugin.ConfigurationTransactionGate)
            {
                var currentConfig = GetConfiguration();
                lock (_perChannelEpgLock)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != _cacheGeneration) return (allChannels, generation, config);
                    // A raw empty response may be transient. Return no playable rows, but
                    // don't retire saved references without a nonempty provider observation.
                    var referenceState = providerLineupWasEmpty ? currentConfig.LiveTvChannelReferencesJson
                        : LiveTvChannelReferences.AssignVersions(currentConfig, allChannels);
                    if (newHash != currentConfig.LastChannelListHash || referenceState != currentConfig.LiveTvChannelReferencesJson)
                    {
                        _lineup = null;
                        _logger.Info("Channel list changed; invalidating dependent caches");
                        if (diagnostics)
                        {
                            _logger.Info("[livetv-diag] channel-hash changed channels={0} m3uCached={1} epgXmlCached={2} xmltvCached={3} perChannelEpgEntries={4}",
                                allChannels.Count,
                                _cachedM3U != null,
                                _cachedEpgXml != null,
                                _xmltvCache != null,
                                PerChannelEpgCacheCount);
                        }
                        _cacheGeneration++;
                        generation = _cacheGeneration;
                        _primaryScope = null;

                        // Wipe M3U, EPG XML, and bulk XMLTV caches so the next request rebuilds
                        // them against the fresh channel list. Note: we do NOT take _m3uLock /
                        // _epgLock / _xmltvLock here because GetFilteredChannelsAsync may be
                        // called from inside those locked sections. The short state gate
                        // fences all publishers without recursively entering a fetch lock.
                        _cachedM3U = null;
                        _m3uCacheTime = DateTime.MinValue;
                        _cachedEpgXml = null;
                        _epgCacheTime = DateTime.MinValue;
                        _xmltvCache = null;
                        _xmltvCacheTime = DateTime.MinValue;
                        _xmltvFailed = false;
                        _xmltvFailedTime = DateTime.MinValue;
                        _epgChannelIdByStreamId = new Dictionary<int, string>();

                        // Local IDs can be remapped or recycled without an absent scan.
                        PruneStaleEpgEntries(_perChannelEpgCache, null);

                        // Drop the tuner channel cache so Emby's next channel scan picks up
                        // the fresh channel set immediately rather than after its cache TTL.
                        M3uEditorTunerHost.Instance?.OnChannelListChanged();
                        currentConfig.LastChannelListHash = newHash;
                        currentConfig.LiveTvChannelReferencesJson = referenceState;
                        _lineupStateNeedsSave = true;
                    }
                    else
                    {
                        _logger.Debug("Channel list unchanged");
                        if (diagnostics)
                        {
                            _logger.Info("[livetv-diag] channel-hash unchanged m3uCached={0} epgXmlCached={1} xmltvCached={2} perChannelEpgEntries={3}",
                                _cachedM3U != null,
                                _cachedEpgXml != null,
                                _xmltvCache != null,
                                PerChannelEpgCacheCount);
                        }
                    }
                    // Retry a failed save on the next read without reviving retired IDs in memory.
                    if (_lineupStateNeedsSave)
                    {
                        _saveConfiguration();
                        _lineupStateNeedsSave = false;
                    }
                    _lineupFailure = null;
                    if (cacheSnapshot || _lineup != null)
                    {
                        _lineup = allChannels;
                        _lineupValidUntil = _utcNow().AddSeconds(allChannels.Count == 0 ? 5 : 30);
                    }
                }
            }
            _logger.Debug("Checked {0} Live TV channels", allChannels.Count);
            return (allChannels, generation, config);
        }

        /// <summary>
        /// Removes per-channel EPG entries whose StreamId is no longer in the live
        /// channel set. Pulled out so unit tests can exercise the drift-prune
        /// behaviour without standing up a full HTTP/Xtream environment. Returns
        /// the number of entries removed.
        /// </summary>
        internal static int PruneStaleEpgEntries(
            Dictionary<int, (List<EpgProgram> Programs, DateTime CacheTime)> cache,
            HashSet<int> liveStreamIds)
        {
            if (cache == null || cache.Count == 0) return 0;
            if (liveStreamIds == null) liveStreamIds = new HashSet<int>();
            // Materialize the keys snapshot first so we can mutate the dictionary
            // afterwards without invalidating an active enumerator.
            var stale = cache.Keys.Where(key => !liveStreamIds.Contains(key)).ToList();
            foreach (var key in stale) cache.Remove(key);
            return stale.Count;
        }

        internal static List<LiveStreamInfo> FilterChannelsBySelectedCategories(
            List<LiveStreamInfo> channels,
            int[] selectedCategoryIds)
        {
            if (channels == null) return new List<LiveStreamInfo>();
            if (selectedCategoryIds == null || selectedCategoryIds.Length == 0) return channels;

            var selected = new HashSet<int>(selectedCategoryIds);
            return channels
                .Where(c => c.CategoryId.HasValue && selected.Contains(c.CategoryId.Value))
                .ToList();
        }

        private async Task<List<LiveStreamInfo>> FetchAllChannelsAsync(PluginConfiguration config, CancellationToken cancellationToken)
        {
            var url = string.Format(
                CultureInfo.InvariantCulture,
                "{0}/player_api.php?username={1}&password={2}&action=get_live_streams",
                config.BaseUrl, Uri.EscapeDataString(config.Username ?? string.Empty), Uri.EscapeDataString(config.Password ?? string.Empty));

            using (var httpClient = _httpClientFactory(30))
            {
                var json = await GetStringAsync(httpClient, url, cancellationToken).ConfigureAwait(false);
                var channels = STJ.JsonSerializer.Deserialize<List<LiveStreamInfo>>(json, JsonOptions)
                    ?? throw new STJ.JsonException("A live lineup must be a JSON array.");
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] fetch-all-channels responseBytes={0} channels={1}",
                        Encoding.UTF8.GetByteCount(json), channels.Count);
                }
                return channels;
            }
        }


        private static string GenerateM3U(
            List<LiveStreamInfo> channels,
            PluginConfiguration config,
            Dictionary<int, string> categoryNames)
        {
            var sb = new StringBuilder();
            sb.AppendLine("#EXTM3U");

            var extinf = new StringBuilder();
            foreach (var channel in channels.OrderBy(c => c.ChannelNumberSortKey).ThenBy(c => c.StreamId))
            {
                var cleanName = ChannelNameCleaner.CleanChannelName(
                    channel.Name,
                    config.ChannelRemoveTerms,
                    config.EnableChannelNameCleaning);

                var epgId = !string.IsNullOrEmpty(channel.EpgChannelId)
                    ? channel.EpgChannelId
                    : channel.StreamId.ToString(CultureInfo.InvariantCulture);

                extinf.Clear();
                extinf.Append("#EXTINF:-1");
                extinf.AppendFormat(CultureInfo.InvariantCulture, " tvg-id=\"{0}\"", EscapeAttribute(epgId));
                extinf.AppendFormat(CultureInfo.InvariantCulture, " tvg-name=\"{0}\"", EscapeAttribute(cleanName));
                var channelNumber = channel.DisplayChannelNumber;
                extinf.AppendFormat(CultureInfo.InvariantCulture, " tvg-chno=\"{0}\"",
                    Regex.IsMatch(channelNumber, @"\A[0-9]+(?:\.[0-9]+)?\z") ? channelNumber : "0");

                if (!string.IsNullOrEmpty(channel.StreamIcon))
                {
                    extinf.AppendFormat(CultureInfo.InvariantCulture, " tvg-logo=\"{0}\"", EscapeAttribute(channel.StreamIcon));
                }

                if (channel.CategoryId.HasValue
                    && categoryNames.TryGetValue(channel.CategoryId.Value, out var groupTitle)
                    && !string.IsNullOrEmpty(groupTitle))
                {
                    extinf.AppendFormat(CultureInfo.InvariantCulture, " group-title=\"{0}\"", EscapeAttribute(groupTitle));
                }

                extinf.AppendFormat(CultureInfo.InvariantCulture, ",{0}", EscapeAttribute(cleanName));

                sb.Append(extinf).AppendLine();
                sb.AppendLine(BuildStreamUrl(config, channel));
            }

            return sb.ToString();
        }

        internal static string BuildStreamUrl(PluginConfiguration config, LiveStreamInfo channel)
        {
            var extension = string.Equals(config.LiveTvOutputFormat, "ts", StringComparison.OrdinalIgnoreCase) ? "ts" : "m3u8";
            return string.Format(CultureInfo.InvariantCulture,
                "{0}/live/{1}/{2}/{3}.{4}",
                config.BaseUrl, Uri.EscapeDataString(config.Username ?? string.Empty), Uri.EscapeDataString(config.Password ?? string.Empty), channel.StreamId, extension);
        }

        private async Task<string> GenerateXmltvAsync(List<LiveStreamInfo> channels, PluginConfiguration config, CancellationToken cancellationToken)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<tv generator-info-name=\"m3u-editor for Emby\">");

            // Channel definitions
            foreach (var channel in channels.OrderBy(c => c.ChannelNumberSortKey).ThenBy(c => c.StreamId))
            {
                var cleanName = ChannelNameCleaner.CleanChannelName(
                    channel.Name,
                    config.ChannelRemoveTerms,
                    config.EnableChannelNameCleaning);

                var channelId = !string.IsNullOrEmpty(channel.EpgChannelId)
                    ? channel.EpgChannelId
                    : channel.StreamId.ToString(CultureInfo.InvariantCulture);

                sb.AppendFormat(CultureInfo.InvariantCulture, "  <channel id=\"{0}\">\n", EscapeXml(channelId));
                sb.AppendFormat(CultureInfo.InvariantCulture, "    <display-name>{0}</display-name>\n", EscapeXml(cleanName));
                if (!string.IsNullOrEmpty(channel.StreamIcon))
                {
                    var sanitizedIcon = Util.UrlValidator.SanitizeHttpUrl(channel.StreamIcon);
                    if (sanitizedIcon != null)
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, "    <icon src=\"{0}\" />\n", EscapeXml(sanitizedIcon));
                    }
                }
                sb.AppendLine("  </channel>");
            }

            // Fetch EPG data if enabled
            if (config.EpgSource != EpgSourceMode.Disabled)
            {
                var epgData = await FetchEpgDataAsync(channels, config, cancellationToken).ConfigureAwait(false);

                foreach (var entry in epgData.OrderBy(p => p.Program.StartTimestamp))
                {
                    var program = entry.Program;
                    var startStr = FormatXmltvTime(program.StartTimestamp);
                    var stopStr = FormatXmltvTime(program.StopTimestamp);

                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "  <programme start=\"{0}\" stop=\"{1}\" channel=\"{2}\">\n",
                        startStr, stopStr, EscapeXml(entry.ChannelId));
                    var titleText = program.IsPlainText ? program.Title : DecodeBase64(program.Title);
                    sb.AppendFormat(CultureInfo.InvariantCulture,
                        "    <title>{0}</title>\n", EscapeXml(titleText));
                    var desc = program.IsPlainText ? program.Description : DecodeBase64(program.Description);
                    if (!string.IsNullOrEmpty(desc))
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture,
                            "    <desc>{0}</desc>\n", EscapeXml(desc));
                    }
                    AppendXmltvPosterIcon(sb, program);
                    AppendXmltvIdentity(sb, program);
                    // XMLTV's published DTD has no <live> programme child. The
                    // internal and JSON IsLive fields remain unchanged; omit only
                    // the non-standard re-export element.
                    if (program.IsPreviouslyShown) sb.AppendLine("    <previously-shown />");
                    if (program.IsPremiere) sb.AppendLine("    <premiere />");
                    if (program.IsNew) sb.AppendLine("    <new />");
                    AppendXmltvImages(sb, program);
                    sb.AppendLine("  </programme>");
                }
            }

            sb.AppendLine("</tv>");
            return sb.ToString();
        }

        internal static void AppendXmltvArtwork(StringBuilder sb, EpgProgram program)
        {
            AppendXmltvPosterIcon(sb, program);
            AppendXmltvIdentity(sb, program);
            AppendXmltvImages(sb, program);
        }

        private static void AppendXmltvIdentity(StringBuilder sb, EpgProgram program)
        {
            // episode-num is a standard XMLTV extension point. Preserve only the
            // explicit producer contract; generic Id is a transport occurrence.
            if (!string.IsNullOrWhiteSpace(program.ContentId))
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <episode-num system=\"m3u-editor:content-id\">{0}</episode-num>\n",
                    EscapeXml(program.ContentId.Trim()));
            }
            if (!string.IsNullOrWhiteSpace(program.SeriesId))
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <episode-num system=\"m3u-editor:series-id\">{0}</episode-num>\n",
                    EscapeXml(program.SeriesId.Trim()));
            }
        }

        private static void AppendXmltvPosterIcon(StringBuilder sb, EpgProgram program)
        {
            string posterUrl;
            int posterWidth;
            int posterHeight;
            GetValidatedXmltvPoster(program, out posterUrl, out posterWidth, out posterHeight);
            if (posterUrl != null)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <icon src=\"{0}\" width=\"{1}\" height=\"{2}\" />\n",
                    EscapeXml(posterUrl), posterWidth, posterHeight);
            }
        }

        private static void AppendXmltvImages(StringBuilder sb, EpgProgram program)
        {
            string posterUrl;
            int posterWidth;
            int posterHeight;
            GetValidatedXmltvPoster(program, out posterUrl, out posterWidth, out posterHeight);
            if (posterUrl != null)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <image type=\"poster\" orient=\"P\">{0}</image>\n", EscapeXml(posterUrl));
            }

            var backdropUrl = Util.UrlValidator.SanitizeHttpUrl(program.BackdropUrl)
                ?? Util.UrlValidator.SanitizeHttpUrl(program.BackdropImageUrl);
            if (backdropUrl != null)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <image type=\"backdrop\" orient=\"L\">{0}</image>\n", EscapeXml(backdropUrl));
            }

            var stillUrl = Util.UrlValidator.SanitizeHttpUrl(program.ThumbImageUrl);
            if (stillUrl != null)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    <image type=\"still\" orient=\"L\">{0}</image>\n", EscapeXml(stillUrl));
            }
        }

        private static void GetValidatedXmltvPoster(
            EpgProgram program,
            out string posterUrl,
            out int posterWidth,
            out int posterHeight)
        {
            posterUrl = Util.UrlValidator.SanitizeHttpUrl(program.PosterUrl);
            posterWidth = program.PosterWidth;
            posterHeight = program.PosterHeight;
            if (posterUrl == null || posterWidth <= 0 || posterHeight <= posterWidth)
            {
                posterUrl = Util.UrlValidator.SanitizeHttpUrl(program.ImageUrl);
                posterWidth = program.ImageWidth;
                posterHeight = program.ImageHeight;
            }
            if (posterUrl == null || posterWidth <= 0 || posterHeight <= posterWidth)
            {
                posterUrl = null;
                posterWidth = 0;
                posterHeight = 0;
            }
        }

        private async Task<List<(EpgProgram Program, string ChannelId)>> FetchEpgDataAsync(
            List<LiveStreamInfo> channels,
            PluginConfiguration config,
            CancellationToken cancellationToken)
        {
            var allPrograms = new List<(EpgProgram Program, string ChannelId)>();
            var now = DateTimeOffset.UtcNow;
            var endTime = now.AddDays(config.EpgDaysToFetch);

            using (var semaphore = new SemaphoreSlim(5))
            {
                var tasks = channels.Select(async channel =>
                {
                    await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var programs = await FetchEpgForChannelCachedAsync(channel.StreamId, cancellationToken).ConfigureAwait(false);

                        if (programs == null)
                        {
                            if (IsLiveTvDiagnosticsEnabled())
                            {
                                _logger.Info("[livetv-diag] epg-data stream={0} listings=null", channel.StreamId);
                            }
                            return new List<(EpgProgram Program, string ChannelId)>();
                        }

                        var channelId = !string.IsNullOrEmpty(channel.EpgChannelId)
                            ? channel.EpgChannelId
                            : channel.StreamId.ToString(CultureInfo.InvariantCulture);

                        var nowUnix = now.ToUnixTimeSeconds();
                        var endUnix = endTime.ToUnixTimeSeconds();
                        // Export association is local: an obsolete snapshot must never mutate cache-owned programmes.
                        var filtered = programs
                            .Where(p => p.StopTimestamp > nowUnix && p.StartTimestamp < endUnix)
                            .Select(p => (Program: p, ChannelId: string.IsNullOrEmpty(p.ChannelId) ? channelId : p.ChannelId))
                            .ToList();
                        if (IsLiveTvDiagnosticsEnabled())
                        {
                            _logger.Info("[livetv-diag] epg-data programs={0} windowPrograms={1}", programs.Count, filtered.Count);
                        }
                        return filtered;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (HttpRequestException ex)
                    {
                        _logger.Debug("Failed to fetch EPG for channel {0}: {1}", channel.StreamId, ex.Message);
                        return new List<(EpgProgram Program, string ChannelId)>();
                    }
                    catch (TaskCanceledException ex)
                    {
                        _logger.Debug("Failed to fetch EPG for channel {0}: {1}", channel.StreamId, ex.Message);
                        return new List<(EpgProgram Program, string ChannelId)>();
                    }
                    catch (STJ.JsonException ex)
                    {
                        _logger.Debug("Failed to fetch EPG for channel {0}: {1}", channel.StreamId, ex.Message);
                        return new List<(EpgProgram Program, string ChannelId)>();
                    }
                    catch (InvalidOperationException ex)
                    {
                        _logger.Debug("Failed to fetch EPG for channel {0}: {1}", channel.StreamId, ex.Message);
                        return new List<(EpgProgram Program, string ChannelId)>();
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                });

                var results = await Task.WhenAll(tasks).ConfigureAwait(false);
                foreach (var result in results)
                {
                    allPrograms.AddRange(result);
                }
            }

            _logger.Info("Fetched {0} EPG programs for {1} channels", allPrograms.Count, channels.Count);
            return allPrograms;
        }

        /// <summary>
        /// Fetches EPG data for a single channel, with per-channel caching.
        /// Tries the bulk XMLTV endpoint first (preserves Live/Repeat/New/Premiere flags);
        /// falls back to per-channel JSON (get_simple_data_table) when XMLTV is unavailable.
        /// </summary>
        internal async Task<List<EpgProgram>> FetchEpgForChannelCachedAsync(int streamId, CancellationToken cancellationToken)
        {
            var config = GetConfiguration();
            if (config.EpgSource == EpgSourceMode.CustomUrl && string.IsNullOrWhiteSpace(config.CustomEpgUrl))
                throw new InvalidOperationException("Custom EPG URL is required when Custom URL mode is selected.");
            if (config.EpgSource == EpgSourceMode.Disabled) return new List<EpgProgram>();
            var cacheTtl = TimeSpan.FromMinutes(config.EpgCacheMinutes);
            long generation;
            lock (_perChannelEpgLock) generation = _cacheGeneration;

            // 1. Check per-channel cache (fastest path)
            lock (_perChannelEpgLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (List<EpgProgram> Programs, DateTime CacheTime) entry;
                if (_perChannelEpgCache.TryGetValue(streamId, out entry)
                    && DateTime.UtcNow - entry.CacheTime < cacheTtl)
                {
                    return entry.Programs;
                }
            }

            // 2. Try XMLTV bulk cache if available and fresh
            var xmltvCacheFresh = _xmltvCache != null && DateTime.UtcNow - _xmltvCacheTime < cacheTtl;
            if (xmltvCacheFresh)
            {
                var programs = PopulateFromXmltvCache(streamId, generation, cancellationToken);
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] stream={0} xmltv-cache-hit programs={1}", streamId, programs != null ? programs.Count : 0);
                }
                if (programs != null) return await OverlayAndCacheAsync(programs, streamId, generation, "xmltv", cancellationToken).ConfigureAwait(false);
            }

            // 3. If XMLTV cache is stale and either hasn't failed or the failure is old enough
            //    to warrant a retry (once the TTL has elapsed since the failure), try fetching it.
            //    This ensures the plugin recovers transparently when the upstream EPG source
            //    comes back online, without requiring a manual "Refresh Cache" action.
            var xmltvFailedButRetryDue = _xmltvFailed && DateTime.UtcNow - _xmltvFailedTime >= TimeSpan.FromMinutes(5);
            if (!xmltvCacheFresh && (!_xmltvFailed || xmltvFailedButRetryDue))
            {
                var xmltvOk = await TryFetchXmltvEpgAsync(cancellationToken).ConfigureAwait(false);
                generation = xmltvOk.Generation;
                lock (_perChannelEpgLock)
                    if (generation != _cacheGeneration) return new List<EpgProgram>();
                if (IsLiveTvDiagnosticsEnabled())
                {
                    _logger.Info("[livetv-diag] stream={0} xmltv-refetch attempted ok={1} failedFlag={2}", streamId, xmltvOk, _xmltvFailed);
                }
                if (xmltvOk.Success)
                {
                    var programs = PopulateFromXmltvCache(streamId, generation, cancellationToken);
                    if (programs != null) return await OverlayAndCacheAsync(programs, streamId, generation, "xmltv", cancellationToken).ConfigureAwait(false);
                }
            }

            // 4. Fall back to per-channel JSON (get_simple_data_table) - m3u-editor Xtream output only.
            //    Custom URL mode does not fall back: if the user's URL failed, return empty so
            //    GetProgramsInternal shows a dummy placeholder rather than silently using a
            //    different source.
            if (GetConfiguration().EpgSource != EpgSourceMode.XtreamServer)
            {
                _logger.Debug("FetchEpgForChannelCachedAsync: custom URL failed, returning empty for stream {0}", streamId);
                return new List<EpgProgram>();
            }

            _logger.Debug("FetchEpgForChannelCachedAsync: using JSON fallback for stream {0}", streamId);
            var epgListings = await FetchEpgForChannelAsync(streamId, cancellationToken).ConfigureAwait(false);
            var jsonPrograms = epgListings?.Listings ?? new List<EpgProgram>();
            if (IsLiveTvDiagnosticsEnabled())
            {
                _logger.Info("[livetv-diag] stream={0} json-fallback programs={1}", streamId, jsonPrograms.Count);
            }

            return await OverlayAndCacheAsync(jsonPrograms, streamId, generation, "json", cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Looks up programs for streamId in the XMLTV cache, populates _perChannelEpgCache, and returns them.
        /// Returns null if the channel is not present in the XMLTV data.
        /// </summary>
        private List<EpgProgram> PopulateFromXmltvCache(int streamId, long generation, CancellationToken cancellationToken)
        {
            var diagnostics = IsLiveTvDiagnosticsEnabled();
            lock (_perChannelEpgLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _cacheGeneration) return null;
                string epgChannelId;
                if (!_epgChannelIdByStreamId.TryGetValue(streamId, out epgChannelId))
                {
                    epgChannelId = streamId.ToString(CultureInfo.InvariantCulture);
                }

                List<EpgProgram> xmltvPrograms;
                if (_xmltvCache == null || !_xmltvCache.TryGetValue(epgChannelId, out xmltvPrograms))
                {
                    if (diagnostics)
                    {
                        _logger.Info("[livetv-diag] xmltv-cache-miss xmltvCacheChannels={0}", _xmltvCache != null ? _xmltvCache.Count : 0);
                    }
                    return null;
                }

                return xmltvPrograms;
            }
        }

        /// <summary>
        /// Attempts to fetch the full XMLTV EPG from /xmltv.php and populate _xmltvCache.
        /// Builds the stream_id ↔ epg_channel_id mapping from the channel list.
        /// Returns true on success, false if the fetch failed (sets _xmltvFailed).
        /// </summary>
        private async Task<(bool Success, long Generation)> TryFetchXmltvEpgAsync(CancellationToken cancellationToken)
        {
            await _xmltvLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = GetConfiguration();
                var cacheTtl = TimeSpan.FromMinutes(config.EpgCacheMinutes);
                long generation;
                lock (_perChannelEpgLock) generation = _cacheGeneration;

                // Already fresh?
                if (_xmltvCache != null && DateTime.UtcNow - _xmltvCacheTime < cacheTtl)
                    return (true, generation);
                if (_xmltvFailed && DateTime.UtcNow - _xmltvFailedTime < TimeSpan.FromMinutes(5))
                    return (false, generation);

                try
                {
                    // Build stream_id → epg_channel_id mapping from the channel list
                    var snapshot = await GetChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    var channels = snapshot.Channels;
                    generation = snapshot.Generation;
                    config = GetConfiguration();
                    if (config.EpgSource == EpgSourceMode.Disabled) return (false, generation);
                    string url;
                    if (config.EpgSource == EpgSourceMode.CustomUrl)
                    {
                        if (string.IsNullOrWhiteSpace(config.CustomEpgUrl)) return (false, generation);
                        url = config.CustomEpgUrl;
                        _logger.Info("Fetching bulk XMLTV EPG from custom URL");
                    }
                    else
                    {
                        url = string.Format(CultureInfo.InvariantCulture,
                            "{0}/xmltv.php?username={1}&password={2}", config.BaseUrl,
                            Uri.EscapeDataString(config.Username ?? string.Empty), Uri.EscapeDataString(config.Password ?? string.Empty));
                        _logger.Info("Fetching bulk XMLTV EPG from {0}/xmltv.php", config.BaseUrl);
                    }
                    var mapping = new Dictionary<int, string>(channels.Count);
                    foreach (var ch in channels)
                    {
                        var epgId = !string.IsNullOrEmpty(ch.EpgChannelId)
                            ? ch.EpgChannelId
                            : ch.StreamId.ToString(CultureInfo.InvariantCulture);
                        mapping[ch.StreamId] = epgId;
                    }
                    if (IsLiveTvDiagnosticsEnabled())
                    {
                        _logger.Info("[livetv-diag] xmltv-fetch channelMapping entries={0}", mapping.Count);
                    }

                    var now = DateTimeOffset.UtcNow;
                    var filterEndUnix = now.AddDays(config.EpgDaysToFetch).ToUnixTimeSeconds();
                    lock (_perChannelEpgLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (generation != _cacheGeneration) return (false, generation);
                        _primaryScope = new PrimaryGuideScope(config, channels.Select(c => c.StreamId).ToArray(),
                            now.ToUnixTimeSeconds(), filterEndUnix);
                    }

                    Dictionary<string, List<EpgProgram>> xmltvData;
                    using (var httpClient = _httpClientFactory(180))
                    {
                        // ResponseContentRead keeps the caller token active through body buffering.
                        using (var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false))
                        {
                            response.EnsureSuccessStatusCode();
                            using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                xmltvData = XmltvParser.Parse(stream, now.ToUnixTimeSeconds(), filterEndUnix);
                        }
                    }

                    lock (_perChannelEpgLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (generation != _cacheGeneration) return (false, generation);
                        // The producer filters programme starts; the normal guide also keeps already-running programmes.
                        var firstStart = xmltvData.Values.SelectMany(p => p).Select(p => p.StartTimestamp)
                            .DefaultIfEmpty(now.ToUnixTimeSeconds()).Min();
                        _primaryScope = new PrimaryGuideScope(config, channels.Select(c => c.StreamId).ToArray(),
                            Math.Min(now.ToUnixTimeSeconds(), firstStart), filterEndUnix);
                        _xmltvCache = xmltvData;
                        _epgChannelIdByStreamId = mapping;
                        _xmltvCacheTime = DateTime.UtcNow;
                        _xmltvFailed = false;
                        _xmltvFailedTime = DateTime.MinValue;
                    }

                    _logger.Info("XMLTV EPG fetched: {0} channels with program data", xmltvData.Count);
                    return (true, generation);
                }
                catch (Exception ex) when (!(ex is OperationCanceledException) || !cancellationToken.IsCancellationRequested)
                {
                    lock (_perChannelEpgLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (generation != _cacheGeneration) return (false, generation);
                        _xmltvFailed = true;
                        _xmltvFailedTime = DateTime.UtcNow;
                    }
                    var isCustom = config.EpgSource == EpgSourceMode.CustomUrl;
                    _logger.Warn(isCustom
                        ? "Custom EPG URL fetch failed - no fallback: {0}"
                        : "XMLTV EPG fetch failed, will fall back to per-channel JSON: {0}", ex.Message);
                    return (false, generation);
                }
            }
            finally
            {
                _xmltvLock.Release();
            }
        }

        private sealed class PrimaryGuideScope
        {
            internal readonly PluginConfiguration Configuration;
            internal readonly int[] StreamIds;
            internal readonly long Start, Stop;
            internal readonly Dictionary<string, List<PreservedPrimaryEntry>> Projections = new Dictionary<string, List<PreservedPrimaryEntry>>();
            internal readonly Dictionary<string, long> ProjectionStarts = new Dictionary<string, long>();
            internal PrimaryGuideScope(PluginConfiguration config, int[] streams, long start, long stop)
            {
                Configuration = new PluginConfiguration { BaseUrl = config.BaseUrl, Username = config.Username,
                    Password = config.Password, EpgSource = config.EpgSource };
                StreamIds = streams; Start = start; Stop = stop;
            }
        }

        private async Task<List<EpgProgram>> OverlayAndCacheAsync(List<EpgProgram> programs, int streamId,
            long generation, string format, CancellationToken cancellationToken)
        {
            GetConfiguration();
            PrimaryGuideScope scope;
            lock (_perChannelEpgLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _cacheGeneration) return new List<EpgProgram>();
                scope = _primaryScope;
            }
            List<PreservedPrimaryEntry> entries = null;
            if (scope != null && scope.Configuration.EpgSource == EpgSourceMode.XtreamServer)
            {
                // Serialize loaders outside the state gate; waiters can independently cancel.
                await _primaryLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    GetConfiguration();
                    lock (_perChannelEpgLock)
                        if (generation != _cacheGeneration || scope != _primaryScope) return new List<EpgProgram>();
                    var neededStart = Math.Min(scope.Start, programs
                        .Where(p => p.StopTimestamp > scope.Start && p.StartTimestamp < scope.Stop)
                        .Select(p => p.StartTimestamp).DefaultIfEmpty(scope.Start).Min());
                    var loaded = scope.Projections.TryGetValue(format, out entries);
                    if (!loaded || (entries != null && neededStart < scope.ProjectionStarts[format]))
                    {
                        // Lazy JSON channels may reveal earlier starts; fetch only the missing interval for all streams.
                        var stop = loaded ? scope.ProjectionStarts[format] : scope.Stop;
                        var additional = await new PreservedPrimaryClient(_httpClientFactory).FetchAsync(scope.Configuration,
                            scope.StreamIds, neededStart, stop, format, cancellationToken).ConfigureAwait(false);
                        entries = additional == null ? null : (loaded ? entries.Concat(additional).ToList() : additional);
                        GetConfiguration();
                        lock (_perChannelEpgLock)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (generation != _cacheGeneration || scope != _primaryScope) return new List<EpgProgram>();
                            scope.Projections[format] = entries;
                            scope.ProjectionStarts[format] = neededStart;
                        }
                    }
                }
                finally { _primaryLock.Release(); }
            }
            var result = PreservedPrimaryOverlay.Apply(programs, streamId, entries, format,
                () => _logger.Warn("Primary projection conflicts with a legacy marker; keeping the normal guide record."));
            lock (_perChannelEpgLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (generation != _cacheGeneration || scope != _primaryScope) return new List<EpgProgram>();
                _perChannelEpgCache[streamId] = (result, DateTime.UtcNow);
                return result;
            }
        }

        private async Task<EpgListings> FetchEpgForChannelAsync(int streamId, CancellationToken cancellationToken)
        {
            var config = GetConfiguration();
            var url = string.Format(
                CultureInfo.InvariantCulture,
                "{0}/player_api.php?username={1}&password={2}&action=get_simple_data_table&stream_id={3}",
                config.BaseUrl, Uri.EscapeDataString(config.Username ?? string.Empty), Uri.EscapeDataString(config.Password ?? string.Empty), streamId);

            using (var httpClient = _httpClientFactory(10))
            {
                var json = await GetStringAsync(httpClient, url, cancellationToken).ConfigureAwait(false);
                return STJ.JsonSerializer.Deserialize<EpgListings>(json, JsonOptions);
            }
        }

        /// <summary>
        /// Upper bound for buffered Live TV JSON responses (channel lists, categories, EPG).
        /// Generous for very large playlists while preventing an endless or hostile
        /// upstream body from exhausting Emby server memory.
        /// </summary>
        internal const long MaximumLiveTvJsonBytes = 128L * 1024 * 1024;

        /// <summary>
        /// Applies the Live TV JSON buffer limit to a fresh client. HttpClient enforces it
        /// for declared and streamed bodies while ResponseContentRead buffering keeps the
        /// caller token active.
        /// </summary>
        internal static void ApplyJsonResponseLimit(HttpClient client)
        {
            try
            {
                if (client.MaxResponseContentBufferSize > MaximumLiveTvJsonBytes)
                    client.MaxResponseContentBufferSize = MaximumLiveTvJsonBytes;
            }
            catch (InvalidOperationException)
            {
                // The client already sent a request; its existing limit stays in effect.
            }
        }

        internal static async Task<string> GetStringAsync(HttpClient client, string url, CancellationToken cancellationToken)
        {
            ApplyJsonResponseLimit(client);
            using (var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return text;
            }
        }

        private bool IsLiveTvDiagnosticsEnabled()
        {
            var config = GetConfiguration();
#pragma warning disable 0618
            var legacyLiveTvDiagnostics = config.EnableLiveTvDiagnostics;
#pragma warning restore 0618
            return config.EnableDiagnosticsLogging || legacyLiveTvDiagnostics;
        }

        private void LogLiveTvChannelDiagnostics(
            List<LiveStreamInfo> channels,
            string phase)
        {
            var total = channels?.Count ?? 0;
            var withEpgId = channels?.Count(c => !string.IsNullOrEmpty(c.EpgChannelId)) ?? 0;
            var withIcon = channels?.Count(c => !string.IsNullOrEmpty(c.StreamIcon)) ?? 0;
            var withValidIcon = channels?.Count(c => Util.UrlValidator.SanitizeHttpUrl(c.StreamIcon) != null) ?? 0;
            var withCategory = channels?.Count(c => c.CategoryId.HasValue) ?? 0;
            var withStats = channels?.Count(c => c.StreamStats != null) ?? 0;
            var adult = channels?.Count(c => c.IsAdultChannel) ?? 0;

            _logger.Info("[livetv-diag] channel-summary phase={0} total={1} epgIds={2} icons={3} validIcons={4} categories={5} stats={6} adult={7}",
                phase,
                total,
                withEpgId,
                withIcon,
                withValidIcon,
                withCategory,
                withStats,
                adult);
        }

        private static string FormatXmltvTime(long unixTimestamp)
        {
            var dt = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp).UtcDateTime;
            return dt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
        }

        private static string EscapeXml(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;")
                .Replace("'", "&apos;");
        }

        internal static string DecodeBase64(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            try
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(value));
            }
            catch (FormatException)
            {
                return value;
            }
        }

        private static string EscapeAttribute(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            // M3U has no portable quote escape. Normalize delimiters, not HTML/URL data.
            var result = new StringBuilder(value.Length);
            foreach (var character in value)
            {
                result.Append(char.IsControl(character) || character == '\u2028' || character == '\u2029'
                    ? ' '
                    : character == '"' ? '\'' : character);
            }
            return result.ToString();
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    _m3uLock.Dispose();
                    _lineupLock.Dispose();
                    _epgLock.Dispose();
                    _xmltvLock.Dispose();
                    _primaryLock.Dispose();
                }
                _disposed = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
        }
    }
}
