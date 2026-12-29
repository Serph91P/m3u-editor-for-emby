using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;

namespace Emby.M3uEditor.Plugin.Service
{
    public sealed class LiveTvCatalogEntryPoint : IServerEntryPoint, IDisposable
    {
        // Emby's built-in guide task reconciles the native channel items as well as programs.
        internal const string GuideTaskKey = "RefreshGuide";
        private readonly ITaskManager _tasks;
        private readonly ILibraryManager _library;
        private readonly ISecurityManager _security;
        private readonly ILogger _logger;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly object _lifecycle = new object();
        private CancellationTokenSource _stop;
        private bool _disposed;

        public LiveTvCatalogEntryPoint(ITaskManager tasks, ILibraryManager library, ISecurityManager security, ILogManager logManager)
            : this(tasks, library, security, logManager, Task.Delay)
        {
        }

        internal LiveTvCatalogEntryPoint(ITaskManager tasks, ILibraryManager library, ISecurityManager security, ILogManager logManager,
            Func<TimeSpan, CancellationToken, Task> delay)
        {
            _tasks = tasks;
            _library = library;
            _security = security;
            _logger = logManager.GetLogger("M3uEditor.LiveTv");
            _delay = delay;
        }

        public void Run()
        {
            lock (_lifecycle)
            {
                if (_disposed || _stop != null) return;
                var stop = _stop = new CancellationTokenSource();
                _ = Task.Run(() => MonitorAsync(stop));
            }
        }

        public void Dispose()
        {
            lock (_lifecycle)
            {
                _disposed = true;
                _stop?.Cancel();
            }
        }

        private async Task MonitorAsync(CancellationTokenSource stop)
        {
            var token = stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var delay = TimeSpan.FromMinutes(1);
                    try
                    {
                        if (!await CheckCatalogAsync(token).ConfigureAwait(false)) delay = TimeSpan.FromMinutes(5);
                    }
                    catch (Exception ex)
                    {
                        if (token.IsCancellationRequested) return;
                        // Invalid/failed reads are not an empty lineup and must not trigger the guide task.
                        _logger.Warn("Automatic Live TV catalog check deferred ({0}).", ex.GetType().Name);
                    }
                    await _delay(delay, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                lock (_lifecycle)
                {
                    _stop = null;
                    stop.Dispose();
                }
            }
        }

        private async Task<bool> CheckCatalogAsync(CancellationToken token)
        {
            var plugin = Plugin.InstanceOrNull;
            var config = plugin?.Configuration;
            var host = M3uEditorTunerHost.Instance;
            if (host == null || config == null || !config.EnableLiveTv || string.IsNullOrWhiteSpace(config.BaseUrl)
                || string.IsNullOrWhiteSpace(config.Username) || string.IsNullOrWhiteSpace(config.Password)) return true;
            var tuner = host.FindRegisteredTunerHost("Automatic catalog check", out var options);
            if (tuner == null) return true;
            var guide = _tasks.ScheduledTasks?.FirstOrDefault(w => w?.ScheduledTask?.Key == GuideTaskKey);
            if (guide == null || guide.State != TaskState.Idle) return true;
            if (guide.ScheduledTask is IConfigurableScheduledTask configurable && (!configurable.IsEnabled || configurable.IsHidden))
                return true;

            var channels = await ((ITunerHost)host).GetChannels(tuner, token).ConfigureAwait(false);
            // Never use an ambiguous empty result as an automatic instruction to delete the native catalog.
            if (channels.Count == 0) return true;
            var expected = EnabledChannelIds(channels, options.ChannelOptions);
            var prefix = host.GetChannelIdPrefix(tuner);
            if (CatalogMatches(prefix, expected)) return true;
            // Without DVR entitlement the native task may clean the catalog without scanning tuners.
            if (!await _security.IsFeatureAllowed("dvr", token).ConfigureAwait(false)) return false;
            token.ThrowIfCancellationRequested();
            if (guide.State != TaskState.Idle) return true;

            // Use the scheduler (not ScheduledTask.Execute directly) to preserve normal task ownership.
            // Keep the successfully read lineup available to this task's callbacks even if the backend
            // goes down or the normal short lineup cache expires during the native refresh.
            await host.WithCatalogSnapshotAsync(tuner, channels, () => _tasks.Execute(guide, new TaskOptions()))
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // The native guide can complete with a caught catalog error. Verify actual items, not just status.
            return CatalogMatches(prefix, expected);
        }

        private static HashSet<string> EnabledChannelIds(List<ChannelInfo> channels, ChannelOptions[] configured)
        {
            var options = new Dictionary<string, ChannelOptions>(StringComparer.OrdinalIgnoreCase);
            if (configured != null)
                foreach (var item in configured)
                    if (!string.IsNullOrEmpty(item?.Id) && !options.ContainsKey(item.Id)) options.Add(item.Id, item);

            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var channel in channels)
            {
                // Follow Emby's management-ID precedence so an intentionally disabled channel
                // is not mistaken for a failed publication on every background poll.
                if (!options.TryGetValue(channel.TunerHostId + "_" + channel.Id, out var option))
                    options.TryGetValue(channel.Id, out option);
                if (option?.Disabled != true) expected.Add(channel.Id);
            }
            return expected;
        }

        private bool CatalogMatches(string prefix, HashSet<string> expected)
        {
            if (string.IsNullOrEmpty(prefix)) throw new InvalidOperationException("Missing m3u-editor tuner prefix.");
            var items = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { nameof(LiveTvChannel) }, Recursive = true });
            var installed = items.OfType<LiveTvChannel>().Select(c => c.ExternalId)
                .Where(id => id != null && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            return expected.SetEquals(installed);
        }
    }
}
