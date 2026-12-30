using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Channel = System.Threading.Channels.Channel;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Service;
using MediaBrowser.Common.Security;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Tasks;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public partial class M3uEditorTunerHostTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Issue201_UnprovenV1AndRetiredMappingsStayBlockedAcrossRestart(bool legacy)
        {
            var tuner = new TunerHostInfo { Id = "synthetic-tuner" };
            var config = new PluginConfiguration { BaseUrl = "https://editor.example.test", Username = "lab", Password = "fixture" };
            using var env = new PluginTestEnvironment(config, new LiveTvOptions());
            var plugin = env.CreatePlugin();
            var logger = DispatchProxy.Create<ILogger, TestLogger>();
            using var handler = new TunerBarrierHandler { Lineup = Lineup(42, "Before") };
            var now = DateTime.UnixEpoch;
            var configuration = typeof(Plugin).GetField("_liveTvService", BindingFlags.Instance | BindingFlags.NonPublic);
            LiveTvService NewService(Func<PluginConfiguration> c) => new LiveTvService(logger, _ => new HttpClient(handler, false),
                c, () => { }, () => now);
            var host = MakeBareHost();
            typeof(BaseTunerHost).GetField("Logger", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(host, logger);
            ITunerHost native = host;
            using var warm = NewService(() => plugin.Configuration);
            configuration.SetValue(plugin, warm);
            async Task<ChannelInfo> ReadChannel() => Assert.Single(await native.GetChannels(tuner, CancellationToken.None), c => c.Number == "1");
            var saved = await ReadChannel();
            var savedSource = "xtream_live_" + saved.TunerChannelId;
            var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PluginConfiguration));
            PluginConfiguration RoundTrip(PluginConfiguration c)
            {
                using var xml = new MemoryStream();
                serializer.Serialize(xml, c);
                xml.Position = 0;
                return (PluginConfiguration)serializer.Deserialize(xml);
            }
            if (legacy)
            {
                // Exact historical reference for this row, including all v1 fields. Matching
                // current data must not be interpreted as proof of the saved row's origin.
                var record = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
                {
                    tuner.Id, config.BaseUrl, config.Username, StreamId = 42, Added = 123L, Name = "Before",
                    EpgId = string.Empty, CategoryId = (int?)null, ChannelNumber = "1"
                });
                var id = "v1" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(record)) + "_42";
                saved = new ChannelInfo { Id = host.GetChannelIdPrefix(tuner) + id, TunerChannelId = id };
                savedSource = "xtream_live_" + id;
            }
            else
            {
                var dashboardCopy = RoundTrip(plugin.Configuration);
                handler.Lineup = Lineup(43, "Replacement");
                now = now.AddSeconds(30);
                Assert.Equal("Replacement", (await ReadChannel()).Name);
                plugin.UpdateConfiguration(dashboardCopy);
                handler.Lineup = Lineup(42, "Before");
            }

            var persisted = RoundTrip(plugin.Configuration);
            using var cold = NewService(() => persisted);
            configuration.SetValue(plugin, cold);
            host.ClearCaches();
            Assert.Empty(await native.GetChannelStreamMediaSources(tuner, null, saved.Id, CancellationToken.None));
            await Assert.ThrowsAsync<FileNotFoundException>(() => native.GetChannelStream(tuner, null, saved.Id,
                savedSource, new List<ILiveStream>(), CancellationToken.None));
            var current = await ReadChannel();
            Assert.NotEqual(saved.Id, current.Id);
            Assert.EndsWith("/42.ts", Assert.Single(await native.GetChannelStreamMediaSources(tuner, null, current.Id, CancellationToken.None)).Path);
        }

        [Theory]
        [InlineData(42, false)]
        [InlineData(43, false)]
        [InlineData(42, true)]
        [InlineData(43, true)]
        public async Task Issue201_StartupWorkerReplacesNativeEntryWithoutManualRefresh(int currentId, bool restart)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            using var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var config = new PluginConfiguration
            {
                BaseUrl = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}",
                Username = "synthetic", Password = "fixture", EpgSource = EpgSourceMode.Disabled,
            };
            var tuner = new TunerHostInfo { Id = "synthetic-tuner", Type = "m3u-editor" };
            using var env = new PluginTestEnvironment(config, new LiveTvOptions { TunerHosts = new[] { tuner } });
            var plugin = env.CreatePlugin();
            var logger = DispatchProxy.Create<ILogger, TestLogger>();
            var logManager = DispatchProxy.Create<ILogManager, TestLogManager>();
            ((TestLogManager)logManager).Logger = logger;
            var app = DispatchProxy.Create<IServerApplicationHost, TestApplicationHost>();
            ((TestApplicationHost)app).ConfigurationManager = ((TestApplicationHost)plugin.ApplicationHost).ConfigurationManager;
            var host = MakeBareHost();
            SetField(host, "_applicationHost", app);
            typeof(BaseTunerHost).GetField("Logger", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(host, logger);
            var instance = typeof(M3uEditorTunerHost).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
            var previousInstance = instance.GetValue(null);
            instance.SetValue(null, host);
            ITunerHost native = host;
            using var handler = new TunerBarrierHandler { Lineup = Lineup(42, "Before") };
            var now = DateTime.UnixEpoch;
            LiveTvService NewService() => new LiveTvService(logger, _ => new HttpClient(handler, false),
                () => plugin.Configuration, () => { }, () => now);
            using var warm = NewService();
            var service = typeof(Plugin).GetField("_liveTvService", BindingFlags.Instance | BindingFlags.NonPublic);
            service.SetValue(plugin, warm);
            using var cold = restart ? NewService() : null;
            var library = DispatchProxy.Create<ILibraryManager, ArtworkLibrary>();
            var catalog = (ArtworkLibrary)library;
            var manager = DispatchProxy.Create<ITaskManager, TestGuideTaskManager>();
            var guide = (TestGuideTaskManager)manager;
            guide.Publish = async () => Install(await native.GetChannels(tuner, token));

            void Install(IEnumerable<ChannelInfo> channels) => catalog.Items = channels.Select(c =>
                (BaseItem)new LiveTvChannel { ExternalId = c.Id, Name = c.Name }).Append(
                    new LiveTvChannel { ExternalId = "other-tuner_8", Name = "Foreign" }).ToArray();
            async Task<MediaBrowser.Model.Dto.MediaSourceInfo[]> Sources(string id) =>
                (await native.GetChannelStreamMediaSources(tuner, null, id, token)).ToArray();
            try
            {
                Install(await native.GetChannels(tuner, token));
                var saved = catalog.Items.Cast<LiveTvChannel>().Single(c => c.Name == "Before");
                var control = catalog.Items.Cast<LiveTvChannel>().Single(c => c.Name == "Control").ExternalId;
                var savedSource = Assert.Single(await Sources(saved.ExternalId)).Id;
                if (restart)
                {
                    service.SetValue(plugin, cold);
                    host.ClearCaches();
                }
                handler.Lineup = Lineup(currentId, "After");
                now = now.AddSeconds(30);

                // Emby discovers server entry points and calls Run. No scan or guide invocation
                // from the test follows the provider change; the task manager owns publication.
                var type = typeof(Plugin).Assembly.GetType("Emby.M3uEditor.Plugin.Service.LiveTvCatalogEntryPoint");
                var security = DispatchProxy.Create<ISecurityManager, TestCatalogSecurity>();
                using var worker = type == null ? null : (IDisposable)Activator.CreateInstance(type, manager, library, security, logManager);
                (worker as IServerEntryPoint)?.Run();
                (worker as IServerEntryPoint)?.Run();
                await Task.WhenAny(guide.Completed.Task, Task.Delay(TimeSpan.FromSeconds(2), token));
                var current = Assert.Single(catalog.Items.Cast<LiveTvChannel>(), c => c.Name == "After");
                Assert.Equal(1, guide.Runs);
                Assert.Equal(control, Assert.Single(catalog.Items.Cast<LiveTvChannel>(), c => c.Name == "Control").ExternalId);
                Assert.Contains(catalog.Items, c => c.Name == "Foreign");
                Assert.DoesNotContain(catalog.Items, c => c.Name == "Before");
                Assert.Empty(await Sources(saved.ExternalId));
                var media = new Dictionary<int, byte[]>
                {
                    [42] = ReadFixture("black"), [43] = ReadFixture("red"), [44] = ReadFixture("blue"),
                };
                var serving = ServeAsync(server, media, token);
                await Assert.ThrowsAsync<FileNotFoundException>(() => native.GetChannelStream(tuner, current,
                    current.ExternalId, savedSource, new List<ILiveStream>(), token));
                async Task CheckMedia(LiveTvChannel channel, int upstreamId)
                {
                    var source = Assert.Single(await Sources(channel.ExternalId));
                    var stream = await native.GetChannelStream(tuner, channel, channel.ExternalId, source.Id, new List<ILiveStream>(), token);
                    try
                    {
                        using var output = new MemoryStream();
                        await ((M3uEditorLiveStream)stream).CopyToAsync(output, null, null, token);
                        Assert.Equal(media[upstreamId], output.ToArray());
                    }
                    finally { await stream.Close(); }
                }
                await CheckMedia(current, currentId);
                await CheckMedia(catalog.Items.Cast<LiveTvChannel>().Single(c => c.ExternalId == control), 44);
                Assert.Equal(new[] { currentId, 44 }, await serving);
            }
            finally
            {
                timeout.Cancel();
                instance.SetValue(null, previousInstance);
            }
        }

        [Fact]
        public async Task Issue201_PollingKeepsNativeCatalogDuringOutageAndRetriesMissingReadback()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var token = timeout.Token;
            var tuner = new TunerHostInfo { Id = "synthetic-tuner", Type = "m3u-editor" };
            var config = new PluginConfiguration { BaseUrl = "https://editor.example.test", Username = "lab", Password = "fixture" };
            using var env = new PluginTestEnvironment(config, new LiveTvOptions { TunerHosts = new[] { tuner } });
            var plugin = env.CreatePlugin();
            var logger = DispatchProxy.Create<ILogger, TestLogger>();
            var logManager = DispatchProxy.Create<ILogManager, TestLogManager>();
            ((TestLogManager)logManager).Logger = logger;
            var app = DispatchProxy.Create<IServerApplicationHost, TestApplicationHost>();
            ((TestApplicationHost)app).ConfigurationManager = ((TestApplicationHost)plugin.ApplicationHost).ConfigurationManager;
            var host = MakeBareHost();
            SetField(host, "_applicationHost", app);
            typeof(BaseTunerHost).GetField("Logger", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(host, logger);
            var instance = typeof(M3uEditorTunerHost).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic);
            var previousInstance = instance.GetValue(null);
            instance.SetValue(null, host);
            ITunerHost native = host;
            using var handler = new TunerBarrierHandler { Lineup = Lineup(42, "Before") };
            var now = DateTime.UnixEpoch;
            using var service = new LiveTvService(logger, _ => new HttpClient(handler, false), () => config, () => { }, () => now);
            typeof(Plugin).GetField("_liveTvService", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(plugin, service);
            var library = DispatchProxy.Create<ILibraryManager, ArtworkLibrary>();
            var catalog = (ArtworkLibrary)library;
            var manager = DispatchProxy.Create<ITaskManager, TestGuideTaskManager>();
            var guide = (TestGuideTaskManager)manager;
            var security = DispatchProxy.Create<ISecurityManager, TestCatalogSecurity>();
            var entitlement = (TestCatalogSecurity)security;
            var waits = Channel.CreateUnbounded<TimeSpan>();
            using var tick = new SemaphoreSlim(0);
            Task Delay(TimeSpan delay, CancellationToken stop)
            {
                var waiting = tick.WaitAsync(stop);
                waits.Writer.TryWrite(delay);
                return waiting;
            }
            async Task<TimeSpan> NextPoll()
            {
                now = now.AddMinutes(1);
                tick.Release();
                return await waits.Reader.ReadAsync(token);
            }
            void Install(IEnumerable<ChannelInfo> channels) => catalog.Items = channels.Select(c =>
                (BaseItem)new LiveTvChannel { ExternalId = c.Id, Name = c.Name }).ToArray();

            try
            {
                Install(await native.GetChannels(tuner, token));
                var previous = catalog.Items;
                using var worker = new LiveTvCatalogEntryPoint(manager, library, security, logManager, Delay);
                ((IServerEntryPoint)worker).Run();
                Assert.Equal(TimeSpan.FromMinutes(1), await waits.Reader.ReadAsync(token));
                Assert.Equal(0, guide.Runs);

                handler.LineupFails = true;
                await NextPoll();
                Assert.Equal(0, guide.Runs);
                Assert.Same(previous, catalog.Items);

                handler.LineupFails = false;
                handler.Lineup = Lineup(43, "After");
                entitlement.Allowed = false;
                Assert.Equal(TimeSpan.FromMinutes(5), await NextPoll());
                Assert.Equal(0, guide.Runs);
                Assert.Same(previous, catalog.Items);

                entitlement.Allowed = true;
                guide.State = TaskState.Running;
                await NextPoll();
                Assert.Equal(0, guide.Runs);
                guide.State = TaskState.Idle;
                guide.Publish = () => Task.CompletedTask; // Server task completed, but did not install items.
                Assert.Equal(TimeSpan.FromMinutes(5), await NextPoll());
                Assert.Equal(1, guide.Runs);
                Assert.Same(previous, catalog.Items);

                using var entered = new SemaphoreSlim(0);
                using var resume = new SemaphoreSlim(0);
                guide.Publish = async () =>
                {
                    entered.Release();
                    await resume.WaitAsync(token);
                    // Emby's ScheduledTaskWorker executes the task on Task.Run.
                    Install(await Task.Run(() => native.GetChannels(tuner, token), token));
                };
                var refresh = NextPoll();
                await entered.WaitAsync(token);
                worker.Run(); // No second worker while the native scheduler is in flight.
                now = now.AddSeconds(30);
                handler.LineupFails = true;
                // Standalone tuner requests still fail closed, not served from the guide snapshot.
                await Assert.ThrowsAsync<HttpRequestException>(() => native.GetChannels(tuner, token));
                resume.Release();
                Assert.Equal(TimeSpan.FromMinutes(1), await refresh);
                Assert.Equal(2, guide.Runs);
                Assert.DoesNotContain(catalog.Items, c => c.Name == "Before");
                Assert.Contains(catalog.Items, c => c.Name == "After");
                Assert.Equal(((LiveTvChannel)previous[1]).ExternalId, ((LiveTvChannel)catalog.Items[1]).ExternalId);
                handler.LineupFails = false;
                await NextPoll();
                Assert.Equal(2, guide.Runs);

                // Emby can intentionally omit a disabled channel from its stored catalog.
                var disabled = (LiveTvChannel)catalog.Items.Single(c => c.Name == "Control");
                env.ConfigurationManager.LiveTvOptions.ChannelOptions = new[]
                {
                    new ChannelOptions { Id = disabled.ExternalId, Disabled = false },
                    new ChannelOptions { Id = tuner.Id + "_" + disabled.ExternalId, Disabled = true },
                };
                catalog.Items = catalog.Items.Where(item => item != disabled).ToArray();
                await NextPoll();
                Assert.Equal(2, guide.Runs);
                var installed = catalog.Items;
                var savedId = ((LiveTvChannel)Assert.Single(installed)).ExternalId;
                var savedSource = Assert.Single(await native.GetChannelStreamMediaSources(tuner, null, savedId, token)).Id;
                handler.Lineup = "[]";
                await NextPoll();
                Assert.Equal(2, guide.Runs);
                Assert.Same(installed, catalog.Items);
                Assert.Empty(await native.GetChannelStreamMediaSources(tuner, null, savedId, token));
                await Assert.ThrowsAsync<FileNotFoundException>(() => native.GetChannelStream(tuner, null,
                    savedId, savedSource, new List<ILiveStream>(), token));

                guide.Publish = async () => Install((await native.GetChannels(tuner, token)).Where(c => c.Name != "Control"));
                handler.Lineup = Lineup(43, "After");
                await NextPoll();
                Assert.Equal(savedId, ((LiveTvChannel)Assert.Single(catalog.Items)).ExternalId);
                var recovered = Assert.Single(await native.GetChannelStreamMediaSources(tuner, null, savedId, token));
                Assert.Equal(savedSource, recovered.Id);
                Assert.EndsWith("/43.ts", recovered.Path);
                Assert.Equal(2, guide.Runs);
                Assert.Same(installed, catalog.Items);
            }
            finally { instance.SetValue(null, previousInstance); }
        }

        private static string Lineup(int id, string name) =>
            $"[{{\"stream_id\":{id},\"name\":\"{name}\",\"added\":123,\"num\":1}},{{\"stream_id\":44,\"name\":\"Control\",\"num\":2}}]";

        private static byte[] ReadFixture(string color) => File.ReadAllBytes(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "live-tv", color + ".mpegts"));

        private static async Task<int[]> ServeAsync(TcpListener server, Dictionary<int, byte[]> media, CancellationToken token)
        {
            var liveRequests = new List<int>();
            while (liveRequests.Count < 2)
            {
                using var client = await server.AcceptTcpClientAsync(token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(token);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
                if (request == null) continue;
                var live = request.StartsWith("GET /live/", StringComparison.Ordinal);
                var body = Encoding.ASCII.GetBytes("{\"user_info\":{\"auth\":1,\"max_connections\":\"2\"}}");
                if (live)
                {
                    var id = media.Keys.Single(i => request == $"GET /live/synthetic/fixture/{i}.ts HTTP/1.1");
                    body = media[id];
                    liveRequests.Add(id);
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: {body.Length}\r\n\r\n"), token);
                await stream.WriteAsync(body, token);
            }
            return liveRequests.ToArray();
        }

        private class TestGuideTaskManager : DispatchProxy
        {
            internal Func<Task> Publish;
            internal readonly TaskCompletionSource Completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal int Runs;
            internal TaskState State;
            private IScheduledTaskWorker _worker;
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (method.Name == "get_ScheduledTasks")
                {
                    _worker ??= Create<IScheduledTaskWorker, TestGuideWorker>();
                    ((TestGuideWorker)_worker).State = State;
                    return new[] { _worker };
                }
                if (method.Name == "Execute" && ReferenceEquals(args[0], _worker)) return Execute();
                throw new NotSupportedException(method.Name);
            }
            private async Task Execute()
            {
                Interlocked.Increment(ref Runs);
                await Publish();
                Completed.TrySetResult();
            }
        }

        private class TestCatalogSecurity : DispatchProxy
        {
            public bool Allowed = true;
            protected override object Invoke(MethodInfo method, object[] args)
            {
                Assert.Equal("IsFeatureAllowed", method.Name);
                Assert.Equal("dvr", args[0]);
                return Task.FromResult(Allowed);
            }
        }

        private class TestGuideWorker : DispatchProxy
        {
            internal TaskState State;
            protected override object Invoke(MethodInfo method, object[] args) => method.Name switch
            {
                "get_ScheduledTask" => new TestGuideTask(),
                "get_State" => State,
                _ => throw new NotSupportedException(method.Name),
            };
        }

        private class TestGuideTask : IScheduledTask
        {
            public string Key => "RefreshGuide";
            public string Name => "Localized guide name";
            public string Category => "Live TV";
            public string Description => "Synthetic native scheduler boundary";
            public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();
            public Task Execute(CancellationToken token, IProgress<double> progress) => throw new NotSupportedException();
        }
    }
}
