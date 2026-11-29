using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Service;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class LiveTvResponseLimitTests
    {
        [Fact]
        public void ApplyJsonResponseLimit_BoundsFreshClients()
        {
            using (var client = new HttpClient())
            {
                LiveTvService.ApplyJsonResponseLimit(client);
                Assert.Equal(LiveTvService.MaximumLiveTvJsonBytes, client.MaxResponseContentBufferSize);
            }
        }

        [Fact]
        public async Task GetStringAsync_NormalBody_IsReturned()
        {
            using (var client = new HttpClient(new StaticHandler("[{\"stream_id\":1}]", null)))
            {
                Assert.Equal("[{\"stream_id\":1}]",
                    await LiveTvService.GetStringAsync(client, "https://editor.example/player_api.php", CancellationToken.None));
            }
        }

        [Fact]
        public async Task GetStringAsync_DeclaredOversizeBody_IsRejected()
        {
            using (var client = new HttpClient(new StaticHandler("[]", LiveTvService.MaximumLiveTvJsonBytes + 1)))
            {
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    LiveTvService.GetStringAsync(client, "https://editor.example/player_api.php", CancellationToken.None));
            }
        }

        private sealed class StaticHandler : HttpMessageHandler
        {
            private readonly string _body;
            private readonly long? _declaredLength;

            public StaticHandler(string body, long? declaredLength)
            {
                _body = body;
                _declaredLength = declaredLength;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var content = new StringContent(_body);
                if (_declaredLength.HasValue) content.Headers.ContentLength = _declaredLength;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
    }
}
