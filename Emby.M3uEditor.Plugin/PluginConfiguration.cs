using System;
using MediaBrowser.Model.Plugins;

namespace Emby.M3uEditor.Plugin
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        // m3u-editor Xtream-compatible connection
        public string BaseUrl { get; set; } = string.Empty;
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string HttpUserAgent { get; set; } = string.Empty;
        public bool EnableDiagnosticsLogging { get; set; }
        // Versioned m3u-editor managed publishing state. Existing Xtream settings remain authoritative.
        public bool ManagedPublishingEnabled { get; set; }
        public int ManagedPublishingApiVersion { get; set; }
        public int ManagedPublishingIntegrationId { get; set; }
        public bool ManagedSetupReady { get; set; }
        public string ManagedSetupLastResult { get; set; } = string.Empty;
        public string ManagedCatalogRevision { get; set; } = string.Empty;
        public string ManagedActiveGeneration { get; set; } = string.Empty;
        public string ManagedPreviousGeneration { get; set; } = string.Empty;
        public string ManagedMappingsJson { get; set; } = string.Empty;
        public string ManagedApprovedOutputRoots { get; set; } = string.Empty;
        // Empty preserves the legacy DataFolderPath/managed-publishing location.
        public string ManagedPublishingOutputRoot { get; set; } = string.Empty;
        public string ManagedDirectoryOwnershipJson { get; set; } = string.Empty;
        public string ManagedDryRunSummary { get; set; } = string.Empty;
        public int ManagedOmittedVersions { get; set; }
        public string ManagedLastError { get; set; } = string.Empty;
        public long ManagedLastSuccessTicks { get; set; }

        // Managed playback cache is deliberately opt-in. These primitive values
        // remain XML-compatible durable configuration, not runtime state.
        public bool ManagedPlaybackCacheEnabled { get; set; } = false;
        public string ManagedPlaybackCacheMode { get; set; } = "off";
        public int ManagedPlaybackCacheNextCount { get; set; } = 1;
        public bool ManagedPlaybackCacheDeleteAfterWatched { get; set; } = false;
        public int ManagedPlaybackCacheDeleteGraceHours { get; set; } = 24;
        public string[] ManagedPlaybackCacheUserIds { get; set; } = new string[0];

        // Live TV
        public bool EnableLiveTv { get; set; } = true;
        public string LiveTvOutputFormat { get; set; } = "ts";
        public int LiveTvTunerCount { get; set; } = 0;
        [Obsolete("Use EnableDiagnosticsLogging instead")]
        public bool EnableLiveTvDiagnostics { get; set; }

        // EPG / Guide Data
        private EpgSourceMode? _epgSource;
        private bool _enableEpg = true;
        // A setter invocation proves modern XML/JSON presence, independent of element order.
        public EpgSourceMode EpgSource
        {
            get => _epgSource ?? (_enableEpg ? EpgSourceMode.XtreamServer : EpgSourceMode.Disabled);
            set => _epgSource = value;
        }
        public string CustomEpgUrl { get; set; } = string.Empty;
        // Back-compat: migrate EnableEpg (bool) → EpgSource on first load
        [Obsolete("Use EpgSource instead")] public bool EnableEpg
        {
            get => _enableEpg;
            set => _enableEpg = value;
        }
        public int EpgCacheMinutes { get; set; } = 30;
        public int EpgDaysToFetch { get; set; } = 2;
        public int M3UCacheMinutes { get; set; } = 15;

        // Category filtering
        public int[] SelectedLiveCategoryIds { get; set; } = new int[0];
        public bool IncludeAdultChannels { get; set; }

        // Channel name cleaning (Live TV channel display names).
        // Default OFF: channels like "BBC One HD" / "Das Erste HD" are
        // distinct broadcasts with their own EPG IDs; stripping the suffix
        // breaks EPG matching and merges separate channels visually. Users
        // can opt in via the dedicated toggle in the Live TV settings.
        public string ChannelRemoveTerms { get; set; } = string.Empty;
        public bool EnableChannelNameCleaning { get; set; } = false;
        public bool UseM3uLogoForAllChannelImages { get; set; } = false;

        // Cached Live TV categories (JSON array, populated on refresh)
        public string CachedLiveCategories { get; set; } = string.Empty;

        // Update tracking
        public string LastInstalledVersion { get; set; } = string.Empty;
        public bool UseBetaChannel { get; set; }

        // Live TV state (persisted across restarts)
        public string LastChannelListHash { get; set; } = string.Empty;
        public string LiveTvChannelReferencesJson { get; set; } = string.Empty;
    }

    public enum EpgSourceMode
    {
        XtreamServer = 0,
        CustomUrl    = 1,
        Disabled     = 2,
    }
}
