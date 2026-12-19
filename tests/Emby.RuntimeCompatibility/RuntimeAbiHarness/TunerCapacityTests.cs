using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.RuntimeCompatibility
{
    internal sealed partial class RegistryLifecycleTests
    {
        private (MethodInfo Method, object Tuner) ConfigureTuner(ServerAssemblyLoadContext context, Assembly plugin)
        {
            var controller = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Controller.dll"));
            var model = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Model.dll"));
            var baseHost = controller.GetType("MediaBrowser.Controller.LiveTv.BaseTunerHost", true);
            var tuner = Activator.CreateInstance(model.GetType("MediaBrowser.Model.LiveTv.TunerHostInfo", true));
            NativePlaybackFixture.Set(tuner, "Id", "synthetic-tuner");
            NativePlaybackFixture.Set(tuner, "TunerCount", 3);
            var method = baseHost.GetMethods().Single(m => m.Name == "GetChannelStream" && m.GetParameters().Length == 6);

            // Only channel discovery is prefilled; admission and the plugin's deferred open are real.
            var channelType = controller.GetType("MediaBrowser.Controller.LiveTv.ChannelInfo", true);
            var cacheField = baseHost.GetField("_channelCache", Instance);
            var cache = Activator.CreateInstance(cacheField.FieldType);
            var entry = Activator.CreateInstance(cacheField.FieldType.GetGenericArguments()[1], true);
            var channels = Activator.CreateInstance(typeof(List<>).MakeGenericType(channelType));
            foreach (var id in new[] { "44", "45", "46", "47" })
            {
                var channel = Activator.CreateInstance(channelType);
                NativePlaybackFixture.Set(channel, "Id", id);
                NativePlaybackFixture.Set(channel, "Number", id);
                channels.GetType().GetMethod("Add").Invoke(channels, new[] { channel });
            }
            entry.GetType().GetField("Channels").SetValue(entry, channels);
            cache.GetType().GetMethod("TryAdd").Invoke(cache, new object[] { "synthetic-tuner", entry });
            cacheField.SetValue(_host, cache);
            var stats = _host.GetType().GetField("_streamStats", Instance);
            stats.SetValue(_host, Activator.CreateInstance(stats.FieldType));
            NativePlaybackFixture.Set(_host, "Logger", DispatchProxy.Create(model.GetType("MediaBrowser.Model.Logging.ILogger", true), typeof(OfflineLogger)));
            var config = plugin.GetType("Emby.M3uEditor.Plugin.Plugin", true).GetProperty("Instance").GetValue(null);
            config = config.GetType().GetProperty("Configuration").GetValue(config);
            NativePlaybackFixture.Set(config, "BaseUrl", "https://synthetic.example.test");
            NativePlaybackFixture.Set(config, "Username", "synthetic");
            NativePlaybackFixture.Set(config, "Password", "synthetic");
            return (method, tuner);
        }

        private void AssertNativeCapacity(ServerAssemblyLoadContext context, Assembly plugin, bool full)
        {
            var (method, tuner) = ConfigureTuner(context, plugin);
            var streams = Activator.CreateInstance(method.GetParameters()[4].ParameterType);
            var registered = (IDictionary)_managerType.GetField("_openStreams", Instance).GetValue(_manager);
            foreach (var value in registered.Values) streams.GetType().GetMethod("Add").Invoke(streams, new[] { value });
            try
            {
                var task = (Task)method.Invoke(_host, new object[] { tuner, null, "44", null, streams, CancellationToken.None });
                task.GetAwaiter().GetResult();
                Require(!full, "Native tuner admitted a fourth stream at limit three");
                var opened = NativePlaybackFixture.Get(task, "Result");
                Require(opened != null, "Native freed tuner slot could not open another channel");
                ((IDisposable)opened).Dispose();
                Console.WriteLine("Native BaseTunerHost: original TunerCount=3 reusable after final stop.");
            }
            catch (Exception exception) when (full && exception.GetBaseException().GetType().Name == "LiveTvConflictException")
            {
                Console.WriteLine("Native BaseTunerHost: fourth open rejected at original TunerCount=3.");
            }
        }

        // EmbyTV calls tuner hosts through ITunerHost, where the plugin counts distinct channels.
        private void ChannelAdmission(ServerAssemblyLoadContext context, Assembly plugin)
        {
            var (native, tuner) = ConfigureTuner(context, plugin);
            var config = plugin.GetType("Emby.M3uEditor.Plugin.Plugin", true).GetProperty("Instance").GetValue(null);
            config = config.GetType().GetProperty("Configuration").GetValue(config);
            // Without a server address there is no reported limit, so TunerCount=3 applies offline.
            NativePlaybackFixture.Set(config, "BaseUrl", "");
            var method = native.DeclaringType.Assembly.GetType("MediaBrowser.Controller.LiveTv.ITunerHost", true)
                .GetMethods().Single(m => m.Name == "GetChannelStream" && m.GetParameters().Length == 6);
            var streams = (IList)Activator.CreateInstance(method.GetParameters()[4].ParameterType);
            void Open(string channel)
            {
                var task = (Task)method.Invoke(_host, new object[] { tuner, null, channel, null, streams, CancellationToken.None });
                task.GetAwaiter().GetResult();
                var opened = NativePlaybackFixture.Get(task, "Result");
                Require(opened != null, "Channel admission returned no stream");
                streams.Add(opened);
            }
            try
            {
                for (var i = 0; i < 5; i++) Open("44");
                Open("45");
                Open("46");
                try
                {
                    Open("47");
                    Require(false, "Fourth distinct channel was admitted at limit three");
                }
                catch (Exception ex) when (ex.GetBaseException().GetType().Name == "LiveTvConflictException")
                {
                    Require(ex.GetBaseException().Message.Contains("All 3 simultaneous streams"), "Rejection does not name the applied limit");
                }
                Open("45");
                Console.WriteLine("ITunerHost admission: repeated opens share a slot, fourth distinct channel rejected.");
            }
            finally
            {
                foreach (var stream in streams) ((IDisposable)stream).Dispose();
            }
        }

        private void ConcurrentNativeOpens(ServerAssemblyLoadContext context, Assembly plugin)
        {
            var (admit, tuner) = ConfigureTuner(context, plugin);
            var controller = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Controller.dll"));
            var common = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Common.dll"));
            common.GetType("MediaBrowser.Common.Extensions.BaseExtensions", true).GetProperty("CryptographyProvider").SetValue(null,
                Activator.CreateInstance(_managerType.Assembly.GetType("Emby.Server.Implementations.Cryptography.CryptographyProvider", true)));
            var providerType = controller.GetType("MediaBrowser.Controller.Library.IMediaSourceProvider", true);
            var provider = DispatchProxy.Create(providerType, typeof(NativeFixtureProxy));
            ((NativeFixtureProxy)provider).Handler = (method, args) =>
            {
                Require(method.Name == "OpenMediaSource", "Unexpected tuner provider method");
                var open = (Task)admit.Invoke(_host, new[] { tuner, null, "44", null, args[2], args[3] });
                return GetType().GetMethod(nameof(RegisterTunerConsumer), Instance).MakeGenericMethod(method.ReturnType.GetGenericArguments()[0])
                    .Invoke(this, new[] { open, args[1] });
            };
            var providers = Array.CreateInstance(providerType, 1);
            providers.SetValue(provider, 0);
            var field = _managerType.GetField("_providers", Instance);
            var prior = field.GetValue(_manager);
            field.SetValue(_manager, providers);
            var openMethod = _managerType.GetMethod("OpenLiveStreamInternal2", Instance);
            var accepted = new System.Collections.Concurrent.ConcurrentBag<(OpenedStream Stream, string Owner)>();
            bool TryOpen(int index)
            {
                var owner = "synthetic-parallel-" + index;
                var request = Activator.CreateInstance(openMethod.GetParameters()[0].ParameterType);
                NativePlaybackFixture.Set(request, "OpenToken", Prefix(provider.GetType().FullName) + "synthetic");
                try
                {
                    var open = (Task)openMethod.Invoke(_manager, new[] { request, owner, (object)CancellationToken.None });
                    open.GetAwaiter().GetResult();
                    var stream = NativePlaybackFixture.Get(open, "Result");
                    var key = (string)NativePlaybackFixture.Get(NativePlaybackFixture.Get(stream, "MediaSource"), "LiveStreamId");
                    accepted.Add((new OpenedStream { Stream = stream, Key = key }, owner));
                    return true;
                }
                catch (Exception ex) when (ex.GetBaseException().GetType().Name == "LiveTvConflictException") { return false; }
            }
            try
            {
                // The actual native manager supplies the current registry and serializes concurrent admissions.
                using var start = new ManualResetEventSlim();
                var tasks = Enumerable.Range(0, 4).Select(i => Task.Run(() => { start.Wait(); return TryOpen(i); })).ToArray();
                start.Set();
                Task.WaitAll(tasks);
                var registry = (IDictionary)_managerType.GetField("_openStreams", Instance).GetValue(_manager);
                Require(tasks.Count(t => t.Result) == 3 && registry.Count == 3,
                    "Native parallel admission must register three distinct streams and reject the fourth");
                VerifyStaticPlaybackAtCapacity(context, plugin);
                Require(registry.Count == 3, "Movie/episode PlaybackInfo changed the occupied tuner count");
                Require(accepted.TryTake(out var ended), "Expected a native owner to stop");
                Stop(ended.Stream, ended.Owner);
                Require(Lookup(ended.Stream) == null && registry.Count == 2, "Exact close did not release the parallel slot");
                Require(TryOpen(4) && registry.Count == 3, "Freed parallel slot was not immediately reusable");
                Console.WriteLine("Concurrent native admission: three registered, fourth rejected, immediate slot reuse.");
            }
            finally
            {
                foreach (var live in accepted) Stop(live.Stream, live.Owner);
                field.SetValue(_manager, prior);
            }
        }

        private void VerifyStaticPlaybackAtCapacity(ServerAssemblyLoadContext context, Assembly plugin)
        {
            var controller = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Controller.dll"));
            var model = context.LoadFromAssemblyPath(Path.Combine(context.RuntimeDirectory, "MediaBrowser.Model.dll"));
            foreach (var kind in new[] { "Movies.Movie", "TV.Episode" })
            {
                var item = Activator.CreateInstance(controller.GetType("MediaBrowser.Controller.Entities." + kind, true));
                var source = Activator.CreateInstance(model.GetType("MediaBrowser.Model.Dto.MediaSourceInfo", true));
                var sourceId = "synthetic-finite-source";
                NativePlaybackFixture.Set(source, "Id", sourceId);
                NativePlaybackFixture.Set(source, "Path", "/synthetic/" + kind + ".mp4");
                NativePlaybackFixture.Set(source, "Container", "mp4");
                NativePlaybackFixture.Set(source, "RunTimeTicks", TimeSpan.FromSeconds(30).Ticks);
                var fixture = new NativePlaybackFixture(context, _manager, item, source);
                var adapterType = plugin.GetType("Emby.M3uEditor.Plugin.Service.LiveTvPlaybackEntryPoint", true);
                using var adapter = (IDisposable)Activator.CreateInstance(adapterType, fixture.SessionManager, _manager, null);
                adapterType.GetMethod("Run").Invoke(adapter, null);
                string owner = null;
                foreach (var ticks in new[] { 0L, 0L, TimeSpan.FromSeconds(10).Ticks })
                {
                    var response = fixture.PlaybackInfo(owner, null, sourceId, ticks);
                    Require(NativePlaybackFixture.Get(response, "ErrorCode") == null, "Static " + kind + " rejected at live capacity");
                    var selected = ((Array)NativePlaybackFixture.Get(response, "MediaSources")).GetValue(0);
                    Require((string)NativePlaybackFixture.Get(selected, "Id") == sourceId &&
                        string.IsNullOrEmpty((string)NativePlaybackFixture.Get(selected, "LiveStreamId")), "Static media unexpectedly received a live registration");
                    owner = (string)NativePlaybackFixture.Get(response, "PlaySessionId");
                    fixture.StartAndWait(owner, null, sourceId);
                }
                fixture.StopAndWait(owner, null, sourceId);
            }
            Console.WriteLine("Native static movie/episode PlaybackInfo, retry and seek negotiation succeeded at full tuner capacity (no decode).");
        }

        private async Task<T> RegisterTunerConsumer<T>(Task open, string owner)
        {
            await open;
            var stream = NativePlaybackFixture.Get(open, "Result");
            var info = NativePlaybackFixture.Get(stream, "MediaSource");
            NativePlaybackFixture.Set(info, "LiveStreamId", NativePlaybackFixture.Get(stream, "UniqueId"));
            NativePlaybackFixture.Set(info, "IsRemote", true);
            // This synthetic media-source provider supplies the consumer and hands the real stream to the manager.
            _liveType.GetMethod("AddConsumer").Invoke(stream, new object[] { owner });
            return (T)stream;
        }
    }
}
