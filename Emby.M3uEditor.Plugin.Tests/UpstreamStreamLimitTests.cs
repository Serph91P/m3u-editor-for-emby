using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Service;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class UpstreamStreamLimitTests
    {
        private const string Tuner = "tuner";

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
            var limit = new UpstreamStreamLimit(_ => { calls++; return Task.FromResult(reported); }, () => now);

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
                return Task.FromResult<int?>(3);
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

        [Fact]
        public async Task UnexpectedFailureDoesNotBlockLaterRequests()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var fail = true;
            var limit = new UpstreamStreamLimit(
                _ => fail ? throw new NotSupportedException("synthetic") : Task.FromResult<int?>(4), () => now);
            Assert.Null(await limit.GetAsync(Config(), false, CancellationToken.None));

            fail = false;
            now = now.AddMinutes(1);
            Assert.Equal(4, await limit.GetAsync(Config(), false, CancellationToken.None));
        }

        [Fact]
        public async Task StaleLimitDoesNotDelayPlaybackAndCancellationStopsWaiting()
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var pending = new TaskCompletionSource<int?>();
            var next = Task.FromResult<int?>(3);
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
            pending.SetResult(null);
        }
    }
}
