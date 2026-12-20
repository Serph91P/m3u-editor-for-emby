using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Client;
using Emby.M3uEditor.Plugin.Service;
using Emby.M3uEditor.Plugin.Tests.Fakes;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class UpstreamStreamLimitTests
    {
        private const string Tuner = "tuner";

        private static M3uEditorConnectionResult Reported(int? limit) =>
            new M3uEditorConnectionResult { Success = true, MaxConnections = limit };

        private static List<ILiveStream> Streams(params int[] channels)
        {
            return channels.Select(id => (ILiveStream)new M3uEditorLiveStream(
                new MediaSourceInfo { Id = "xtream_live_" + id }, Tuner, new HttpClient())).ToList();
        }

        private static PluginConfiguration Config(string password = "synthetic")
        {
            return new PluginConfiguration { BaseUrl = "https://source.example.test", Username = "synthetic", Password = password };
        }

        [Fact]
        public void RepeatedOpensOfOneChannelOccupyOneSlot()
        {
            var open = Streams(8930456, 8930456, 8930456, 8930456, 8930456);

            Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_8930456", open, 1));
            Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_8930447", open, 3));
            Assert.False(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_8930447", open, 1));
        }

        [Fact]
        public void DistinctChannelsAreLimitedButOpenChannelsStayJoinable()
        {
            var open = Streams(1, 2, 3);

            Assert.False(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_4", open, 3));
            Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_2", open, 3));
            Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_4", open, 4));
            Assert.True(M3uEditorTunerHost.CanOpenChannel("other-tuner", "m3u-editor_4", open, 1));
        }

        [Fact]
        public void RecordingWithoutOriginalStreamIdStillCountsAsItsChannel()
        {
            var open = Streams(1);
            open[0].OriginalStreamId = null;

            Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_1", open, 1));
            Assert.False(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_2", open, 1));
        }

        [Fact]
        public async Task LimitIsFetchedOnceAndRevalidatedBeforeRejecting()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var calls = 0;
            int? reported = 3;
            var limit = new UpstreamStreamLimit(_ => { calls++; return Task.FromResult(Reported(reported)); }, () => now);

            Assert.Equal(3, await limit.GetAsync(Config(), false, CancellationToken.None));
            reported = 5;
            Assert.Equal(3, await limit.GetAsync(Config(), false, CancellationToken.None));
            Assert.Equal(3, await limit.GetAsync(Config(), true, CancellationToken.None));
            Assert.Equal(1, calls);

            now = now.AddMinutes(1);
            Assert.Equal(5, await limit.GetAsync(Config(), true, CancellationToken.None));
            Assert.Equal(2, calls);
        }

        [Fact]
        public async Task FailureKeepsLastLimitAndDoesNotRetryEveryStart()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var calls = 0;
            var fail = false;
            var limit = new UpstreamStreamLimit(_ =>
            {
                calls++;
                if (fail) throw new HttpRequestException("synthetic");
                return Task.FromResult(Reported(3));
            }, () => now);
            Assert.Equal(3, await limit.GetAsync(Config(), false, CancellationToken.None));

            fail = true;
            now = now.AddMinutes(10);
            Assert.Equal(3, await limit.GetAsync(Config(), true, CancellationToken.None));
            Assert.Equal(3, await limit.GetAsync(Config(), true, CancellationToken.None));
            Assert.Equal(2, calls);

            // Another account must never inherit the previous limit.
            Assert.Null(await limit.GetAsync(Config("changed"), false, CancellationToken.None));
            Assert.Equal(3, calls);
        }

        [Theory]
        [InlineData(2, 5, true)]
        [InlineData(5, 2, false)]
        public async Task AuthenticatedResponseWithoutLimitRestoresFallback(int reported, int fallback, bool admit)
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var handler = new FakeHttpHandler();
            const string request = "player_api.php?username=";
            handler.RespondWith(request, "{\"user_info\":{\"auth\":1,\"max_connections\":" + reported + "}}");
            handler.RespondWith(request, "{}", HttpStatusCode.Unauthorized);
            handler.RespondWith(request, "{\"user_info\":{\"auth\":0}}");
            handler.RespondWith(request, "{");
            handler.RespondWith(request, "{\"user_info\":{\"auth\":1}}");
            using var http = new HttpClient(handler);
            var client = new M3uEditorClient(http);
            var limit = new UpstreamStreamLimit(c =>
                client.TestConnectionWithMetadataAsync(c.Url, c.Username, c.Password, CancellationToken.None),
                () => now);
            var config = Config();
            Assert.Equal(reported, await limit.GetAsync(config, false, CancellationToken.None));
            for (var i = 0; i < 3; i++)
            {
                now = now.AddSeconds(30);
                Assert.Equal(reported, await limit.GetAsync(config, true, CancellationToken.None));
            }

            now = now.AddSeconds(30);
            var effective = await limit.GetAsync(config, true, CancellationToken.None) ?? fallback;
            Assert.Equal(fallback, effective);
            var open = Streams(1, 2);
            try
            {
                Assert.Equal(admit, M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_3", open, effective));
                Assert.True(M3uEditorTunerHost.CanOpenChannel(Tuner, "m3u-editor_2", open, effective));
            }
            finally
            {
                foreach (var stream in open.Cast<IDisposable>()) stream.Dispose();
            }
        }

        [Fact]
        public async Task ReturningToAnAccountDoesNotAcceptItsEarlierInFlightRefresh()
        {
            var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldResult = new TaskCompletionSource<M3uEditorConnectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var currentResult = new TaskCompletionSource<M3uEditorConnectionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            var limit = new UpstreamStreamLimit(_ =>
            {
                switch (Interlocked.Increment(ref calls))
                {
                    case 1: started.SetResult(true); return oldResult.Task;
                    case 2: return Task.FromResult(Reported(7));
                    case 3: return currentResult.Task;
                    default: throw new InvalidOperationException("Unexpected duplicate refresh");
                }
            });
            var config = Config();
            var old = limit.GetAsync(config, false, CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(7, await limit.GetAsync(Config("other"), false, CancellationToken.None));
            var current = limit.GetAsync(config, false, CancellationToken.None);
            oldResult.SetResult(Reported(2));
            Assert.Null(await old.WaitAsync(TimeSpan.FromSeconds(5)));

            var concurrent = limit.GetAsync(config, false, CancellationToken.None);
            Assert.False(concurrent.IsCompleted);
            currentResult.SetResult(Reported(5));
            Assert.Equal(5, await current.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(5, await concurrent.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(3, calls);
        }

        [Fact]
        public async Task UnexpectedFailureDoesNotBlockLaterRequests()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var fail = true;
            var limit = new UpstreamStreamLimit(
                _ => fail ? throw new NotSupportedException("synthetic") : Task.FromResult(Reported(4)), () => now);
            Assert.Null(await limit.GetAsync(Config(), false, CancellationToken.None));

            fail = false;
            now = now.AddMinutes(1);
            Assert.Equal(4, await limit.GetAsync(Config(), false, CancellationToken.None));
        }

        [Fact]
        public async Task StaleLimitDoesNotDelayPlaybackAndCancellationStopsWaiting()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var pending = new TaskCompletionSource<M3uEditorConnectionResult>();
            var next = Task.FromResult(Reported(3));
            var limit = new UpstreamStreamLimit(_ => next, () => now);
            Assert.Equal(3, await limit.GetAsync(Config(), false, CancellationToken.None));

            next = pending.Task;
            now = now.AddMinutes(10);
            Assert.Equal(3, await limit.GetAsync(Config(), false, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));
            using (var cancellation = new CancellationTokenSource())
            {
                var waiting = limit.GetAsync(Config(), true, cancellation.Token);
                Assert.False(waiting.IsCompleted);
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            }
            pending.SetResult(Reported(null));
        }
    }
}
