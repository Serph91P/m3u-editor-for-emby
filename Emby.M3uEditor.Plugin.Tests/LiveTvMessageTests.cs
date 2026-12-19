using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Service;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Session;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class LiveTvMessageTests
    {
        [Theory]
        [InlineData("de", 5, "IPTV: Alle 5 gleichzeitigen Streams sind belegt.")]
        [InlineData("de-DE", 2, "IPTV: Alle 2 gleichzeitigen Streams sind belegt.")]
        [InlineData("de", 1, "IPTV: Der einzige verfügbare Stream ist belegt.")]
        [InlineData("en-us", 7, "IPTV: All 7 simultaneous streams are in use.")]
        [InlineData("en-us", 1, "IPTV: The only available stream is in use.")]
        [InlineData("fr", 3, "IPTV: All 3 simultaneous streams are in use.")]
        [InlineData(null, 3, "IPTV: All 3 simultaneous streams are in use.")]
        public void LimitMessage_NamesTunerAndAppliedLimit(string culture, int limit, string expected)
        {
            Assert.StartsWith(expected, LiveTvMessages.LimitReached(culture, "IPTV", limit));
        }

        [Fact]
        public void RepeatedShortLivedTranscode_NotifiesOncePerPlayback()
        {
            var now = DateTimeOffset.UnixEpoch;
            var notices = new List<string>();
            var notifier = new ChannelFailureNotifier((play, channel) => notices.Add(play + ":" + channel), () => now);

            for (var i = 0; i < 5; i++)
            {
                notifier.OnTranscodeEnded("1", "One", "play", now);
                now = now.AddSeconds(2);
            }
            Assert.Equal(new[] { "play:One" }, notices);

            notifier.OnTranscodeEnded("1", "One", "retry", now);
            notifier.OnTranscodeEnded("1", "One", "retry", now);
            Assert.Equal(new[] { "play:One", "retry:One" }, notices);
        }

        [Fact]
        public void SwitchingChannelsOrStoppingLater_DoesNotNotify()
        {
            var now = DateTimeOffset.UnixEpoch;
            var notices = 0;
            var notifier = new ChannelFailureNotifier((play, channel) => notices++, () => now);

            for (var i = 0; i < 5; i++) notifier.OnTranscodeEnded("1", "One", "play-" + i, now);
            notifier.OnTranscodeEnded("1", "One", "zap", now);
            notifier.OnTranscodeEnded("2", "Two", "zap", now);
            for (var i = 0; i < 3; i++) notifier.OnTranscodeEnded("1", "One", "watched", now.AddSeconds(-30));
            for (var i = 0; i < 3; i++) notifier.OnTranscodeEnded("1", "One", null, now);
            notifier.OnTranscodeEnded("1", "One", "rare", now);
            now = now.AddMinutes(2);
            notifier.OnTranscodeEnded("1", "One", "rare", now);

            Assert.Equal(0, notices);
        }

        [Fact]
        public void LiveStream_ReportsOnlyTranscodesThatOpenedItThemselves()
        {
            var ended = new List<string>();
            foreach (var (opened, closed) in new (string, string)[] { (null, "play"), ("play", "play"), (null, "Recording_1"), (null, null) })
            {
                using (var stream = new M3uEditorLiveStream(new MediaSourceInfo { Id = "xtream_live_1" }, "tuner", new HttpClient()))
                {
                    stream.TranscodeEnded = (source, id) => ended.Add(source.SourceId + ":" + id);
                    stream.AddConsumer(opened);
                    stream.RemoveConsumer(closed);
                    stream.RemoveConsumer(closed);
                }
            }
            Assert.Equal(new[] { "xtream_live_1:play" }, ended);
        }

        [Theory]
        [InlineData("de", "Sender nicht verfügbar", "Sport 1 lässt sich gerade nicht abspielen.")]
        [InlineData("en-us", "Channel unavailable", "Sport 1 cannot be played right now.")]
        public async Task FailedChannel_MessagesOnlyTheAffectedSessionInServerLanguage(string culture, string header, string text)
        {
            using (var affected = Session("affected", "play"))
            using (var other = Session("other", "other-play"))
            {
                var sent = new List<(string Session, MessageCommand Message)>();
                var host = Host(culture, new[] { other, affected }, (id, message) => sent.Add((id, message)));

                await host.NotifyChannelFailedAsync("play", "Sport 1");
                await host.NotifyChannelFailedAsync("already-stopped", "Sport 1");

                var only = Assert.Single(sent);
                Assert.Equal("affected", only.Session);
                Assert.Equal(header, only.Message.Header);
                Assert.StartsWith(text, only.Message.Text);
            }
        }

        [Fact]
        public async Task FailedNotice_NeverEscapesIntoPlayback()
        {
            using (var session = Session("affected", "play"))
                await Host("de", new[] { session }, (id, message) => throw new InvalidOperationException("offline"))
                    .NotifyChannelFailedAsync("play", "Sport 1");
        }

        private static SessionInfo Session(string id, string playSessionId)
        {
            var session = new SessionInfo(null, DispatchProxy.Create<ILogger, OwnershipLogger>()) { Id = id };
            session.RegisterPlaySession(new PlaybackStartInfo { PlaySessionId = playSessionId });
            return session;
        }

        private static M3uEditorTunerHost Host(string culture, SessionInfo[] sessions, Action<string, MessageCommand> send)
        {
            var configuration = Proxy<IServerConfigurationManager>((method, args) => new ServerConfiguration { UICulture = culture });
            var manager = Proxy<ISessionManager>((method, args) =>
            {
                if (method.Name == "get_Sessions") return sessions;
                Assert.Equal("SendMessageCommand", method.Name);
                Assert.Null(args[0]);
                send((string)args[1], (MessageCommand)args[2]);
                return Task.CompletedTask;
            });
            var host = (M3uEditorTunerHost)RuntimeHelpers.GetUninitializedObject(typeof(M3uEditorTunerHost));
            typeof(M3uEditorTunerHost).GetField("_applicationHost", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(host,
                Proxy<IServerApplicationHost>((method, args) => method.ReturnType == typeof(ISessionManager) ? manager : (object)configuration));
            return host;
        }

        private static T Proxy<T>(Func<MethodInfo, object[], object> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, HandlerProxy>();
            ((HandlerProxy)(object)proxy).Handler = handler;
            return proxy;
        }

        public class HandlerProxy : DispatchProxy
        {
            public Func<MethodInfo, object[], object> Handler { get; set; }
            protected override object Invoke(MethodInfo targetMethod, object[] args) => Handler(targetMethod, args);
        }
    }
}
