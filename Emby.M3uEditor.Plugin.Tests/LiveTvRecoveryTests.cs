using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Client.Models;
using Emby.M3uEditor.Plugin.Service;
using MediaBrowser.Model.Logging;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class LiveTvRecoveryTests
    {
        [Fact]
        public async Task WarmPlaylistReconcilesWithoutGuideAndKeepsUnchangedExport()
        {
            using var fixture = new Fixture();
            fixture.Body = Lineup(1);
            Assert.Contains("/1.ts", await fixture.Playlist());
            fixture.Body = Lineup(3);
            Assert.Contains("/1.ts", await fixture.Playlist());
            Assert.Equal(1, fixture.Scans);
            fixture.Now = fixture.Now.AddSeconds(30);
            Assert.Contains("/3.ts", await fixture.Playlist());
            Assert.Equal(2, fixture.Scans);
            fixture.Now = fixture.Now.AddSeconds(30);
            Assert.Contains("/3.ts", await fixture.Playlist());
            Assert.Equal(3, fixture.Scans);
            Assert.Equal(2, fixture.CategoryReads);
            Assert.Equal(0, fixture.GuideReads);
        }

        [Fact]
        public async Task ValidEmptyLineupExpiresSoonerAndReplacesRemovedChannels()
        {
            using var fixture = new Fixture();
            fixture.Body = Lineup(1);
            Assert.Contains("/1.ts", await fixture.Playlist());
            fixture.Now = fixture.Now.AddSeconds(30);
            fixture.Body = "[]";
            Assert.DoesNotContain("#EXTINF", await fixture.Playlist());
            fixture.Body = Lineup(2, 3);
            Assert.DoesNotContain("#EXTINF", await fixture.Playlist());
            Assert.Equal(2, fixture.Scans);
            fixture.Now = fixture.Now.AddSeconds(5);
            var recovered = await fixture.Playlist();
            Assert.Contains("/2.ts", recovered);
            Assert.Contains("/3.ts", recovered);
            Assert.DoesNotContain("/1.ts", recovered);
        }

        [Fact]
        public async Task ExpiredLineupFailureIsNotAnEmptyLineupAndRecovers()
        {
            using var fixture = new Fixture();
            fixture.Body = Lineup(1);
            await fixture.Playlist();
            fixture.Now = fixture.Now.AddSeconds(30);
            fixture.Failed = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => fixture.Playlist());
            fixture.Failed = false;
            fixture.Body = Lineup(3);
            fixture.Now = fixture.Now.AddSeconds(5);
            Assert.Contains("/3.ts", await fixture.Playlist());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task XmltvCacheStateDoesNotControlExportRecovery(bool warmGuide)
        {
            using var fixture = new Fixture();
            fixture.Body = Lineup(1);
            Assert.Contains("/1.ts", await fixture.Playlist());
            if (warmGuide) await fixture.Guide();
            var before = fixture.GuideReads;
            fixture.Body = Lineup(3);
            if (warmGuide) await fixture.Guide();
            Assert.Equal(before, fixture.GuideReads);
            fixture.Now = fixture.Now.AddSeconds(30);
            Assert.Contains("/3.ts", await fixture.Playlist());
            Assert.Equal(before, fixture.GuideReads);
        }

        [Fact]
        public async Task DuplicateIdsAreAmbiguousEvenWhenTheOtherRowIsFiltered()
        {
            using var fixture = new Fixture();
            fixture.Config.SelectedLiveCategoryIds = new[] { 1 };
            fixture.Body = "[{\"stream_id\":42,\"category_id\":1},{\"stream_id\":42,\"category_id\":2},{\"stream_id\":43,\"category_id\":2}]";
            Assert.DoesNotContain("#EXTINF", await fixture.Playlist());
        }

        [Fact]
        public async Task ExpiredSnapshotCoalescesCallersAfterCanceledFetch()
        {
            using var fixture = new Fixture();
            using var cts = new CancellationTokenSource();
            fixture.Body = Lineup(1);
            await fixture.Playlist();
            fixture.Now = fixture.Now.AddSeconds(30);
            fixture.Block = true;
            var canceled = fixture.Snapshot(cts.Token);
            await fixture.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            fixture.Body = Lineup(3);
            var callers = Enumerable.Range(0, 5).Select(_ => fixture.Snapshot(CancellationToken.None)).ToArray();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
            Assert.All(await Task.WhenAll(callers), channels => Assert.Equal(3, Assert.Single(channels).StreamId));
            Assert.Equal(3, fixture.Scans);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task LineupDiagnosticsAreOptInAndDoNotIncludePayloadOrCredentials(bool enabled)
        {
            using var fixture = new Fixture();
            fixture.Config.EnableDiagnosticsLogging = enabled;
            fixture.Body = "[{\"stream_id\":42,\"name\":\"private-name\",\"epg_channel_id\":\"private-guide\",\"stream_icon\":\"https://icon.example.test/private-icon\"}]";
            await fixture.Playlist();
            var lines = fixture.Logs.Where(line => line.Contains("[livetv-diag]")).ToArray();
            Assert.Equal(enabled, lines.Length > 0);
            Assert.DoesNotContain(lines, line => line.Contains("private-") || line.Contains("example.test") || line.Contains("fixture"));
        }

        private static string Lineup(params int[] ids) => "[" + string.Join(",", Array.ConvertAll(ids,
            id => "{\"stream_id\":" + id + ",\"epg_channel_id\":\"lab1\"}")) + "]";

        private sealed class Fixture : HttpMessageHandler
        {
            private readonly LiveTvService _service;
            public readonly PluginConfiguration Config = new PluginConfiguration
                { BaseUrl = "https://editor.example.test", Username = "lab", Password = "fixture" };
            public readonly ConcurrentQueue<string> Logs = new ConcurrentQueue<string>();
            public readonly TaskCompletionSource<bool> Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Block;
            public DateTime Now = DateTime.UnixEpoch;
            public string Body;
            public bool Failed;
            public int Scans, CategoryReads, GuideReads;

            public Fixture()
            {
                var logger = DispatchProxy.Create<ILogger, CaptureLogger>();
                ((CaptureLogger)logger).Lines = Logs;
                _service = new LiveTvService(logger, _ => new HttpClient(this, false), () => Config, () => { }, () => Now);
            }

            public Task<string> Playlist() => _service.GetM3UPlaylistAsync(CancellationToken.None);
            public Task<string> Guide() => _service.GetXmltvEpgAsync(CancellationToken.None);
            public async Task<List<LiveStreamInfo>> Snapshot(CancellationToken token) =>
                (await _service.GetChannelSnapshotAsync(token, useFreshSnapshot: true)).Channels;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                var query = request.RequestUri.Query;
                if (query.Contains("get_live_streams"))
                {
                    Scans++;
                    if (Block)
                    {
                        Block = false;
                        Entered.TrySetResult(true);
                        await new TaskCompletionSource<bool>().Task.WaitAsync(token);
                    }
                    return Reply(Body, Failed ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
                }
                if (query.Contains("get_live_categories"))
                {
                    CategoryReads++;
                    return Reply("[]");
                }
                GuideReads++;
                return Reply("<tv/>");
            }

            private static HttpResponseMessage Reply(string body, HttpStatusCode status = HttpStatusCode.OK) =>
                new HttpResponseMessage(status) { Content = new StringContent(body) };

            protected override void Dispose(bool disposing)
            {
                if (disposing) _service.Dispose();
                base.Dispose(disposing);
            }
        }

        public class CaptureLogger : DispatchProxy
        {
            public ConcurrentQueue<string> Lines;
            protected override object Invoke(MethodInfo method, object[] args)
            {
                if (args.Length != 0 && args[0] is string message)
                    Lines.Enqueue(args.Length > 1 && args[1] is object[] values ? string.Format(message, values) : message);
                return null;
            }
        }
    }
}
