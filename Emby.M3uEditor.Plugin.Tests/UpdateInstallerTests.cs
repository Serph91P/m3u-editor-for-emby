using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Service;
using Xunit;

namespace Emby.M3uEditor.Plugin.Tests
{
    public class UpdateInstallerTests
    {
        private const string TrustedUrl =
            "https://github.com/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll";

        [Theory]
        [InlineData(TrustedUrl, true)]
        [InlineData("http://github.com/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData("https://evil.example/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData("https://github.com/attacker/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData("https://github.com:8443/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData("https://user@github.com/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData("https://github.com/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/other.dll", false)]
        [InlineData("https://github.com/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll?x=1", false)]
        [InlineData("https://github.com.evil.example/Serph91P/m3u-editor-for-emby/releases/download/v9.9.9/Emby.M3uEditor.Plugin.dll", false)]
        [InlineData(null, false)]
        [InlineData("not a url", false)]
        public void IsTrustedDownloadUrl_OnlyAcceptsThisRepositoryReleaseAsset(string url, bool expected)
        {
            Assert.Equal(expected, UpdateInstaller.IsTrustedDownloadUrl(url));
        }

        [Theory]
        [InlineData("https://github.com/Serph91P/m3u-editor-for-emby/releases/tag/v1.0.0", true)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("https://evil.example/Serph91P/m3u-editor-for-emby/releases/tag/v1.0.0", false)]
        [InlineData("http://github.com/Serph91P/m3u-editor-for-emby/releases/tag/v1.0.0", false)]
        public void SanitizeReleaseUrl_KeepsOnlyRepositoryPages(string url, bool kept)
        {
            Assert.Equal(kept, UpdateInstaller.SanitizeReleaseUrl(url) != null);
        }

        [Theory]
        [InlineData("sha256:519062a47efbb551d88fd565aaae96e527e06faab170c0cc3b7a103313b4a95f", true)]
        [InlineData("SHA256:519062A47EFBB551D88FD565AAAE96E527E06FAAB170C0CC3B7A103313B4A95F", true)]
        [InlineData("sha1:519062a47efbb551d88fd565aaae96e527e06faa", false)]
        [InlineData("sha256:xyz", false)]
        [InlineData(null, false)]
        public void ParseSha256Digest_RequiresSha256Hex(string digest, bool valid)
        {
            var parsed = UpdateInstaller.ParseSha256Digest(digest);
            Assert.Equal(valid, parsed != null);
            if (valid) Assert.Equal(parsed.ToLowerInvariant(), parsed);
        }

        [Fact]
        public async Task DownloadVerifiedAsync_MatchingDigest_ReturnsPayload()
        {
            var payload = CreatePayload(4096);
            using (var client = new HttpClient(new StaticHandler(payload)))
            {
                var bytes = await UpdateInstaller.DownloadVerifiedAsync(client, TrustedUrl, Sha256(payload), CancellationToken.None);
                Assert.Equal(payload, bytes);
            }
        }

        [Fact]
        public async Task DownloadVerifiedAsync_DigestMismatch_Throws()
        {
            var payload = CreatePayload(4096);
            using (var client = new HttpClient(new StaticHandler(payload)))
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateInstaller.DownloadVerifiedAsync(client, TrustedUrl, new string('0', 64), CancellationToken.None));
                Assert.Contains("SHA-256", error.Message);
            }
        }

        [Fact]
        public async Task DownloadVerifiedAsync_MissingDigest_ThrowsWithoutRequest()
        {
            var handler = new StaticHandler(CreatePayload(4096));
            using (var client = new HttpClient(handler))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateInstaller.DownloadVerifiedAsync(client, TrustedUrl, null, CancellationToken.None));
                Assert.Equal(0, handler.Requests);
            }
        }

        [Fact]
        public async Task DownloadVerifiedAsync_UntrustedUrl_ThrowsWithoutRequest()
        {
            var payload = CreatePayload(4096);
            var handler = new StaticHandler(payload);
            using (var client = new HttpClient(handler))
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateInstaller.DownloadVerifiedAsync(client, "https://evil.example/Emby.M3uEditor.Plugin.dll", Sha256(payload), CancellationToken.None));
                Assert.Equal(0, handler.Requests);
            }
        }

        [Fact]
        public async Task DownloadVerifiedAsync_OversizeBody_Throws()
        {
            var payload = CreatePayload((int)UpdateInstaller.MaximumDownloadBytes + 1);
            using (var client = new HttpClient(new StaticHandler(payload, omitLength: true)))
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateInstaller.DownloadVerifiedAsync(client, TrustedUrl, Sha256(payload), CancellationToken.None));
                Assert.Contains("size limit", error.Message);
            }
        }

        [Fact]
        public async Task DownloadVerifiedAsync_NonPePayload_Throws()
        {
            var payload = Enumerable.Repeat((byte)'A', 4096).ToArray();
            using (var client = new HttpClient(new StaticHandler(payload)))
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateInstaller.DownloadVerifiedAsync(client, TrustedUrl, Sha256(payload), CancellationToken.None));
                Assert.Contains(".NET assembly", error.Message);
            }
        }

        [Fact]
        public void ExtractDllAssetDigest_ReadsGitHubAssetDigest()
        {
            const string json = "{\"assets\":[{\"name\":\"other.zip\",\"digest\":\"sha256:aa\"}," +
                "{\"name\":\"Emby.M3uEditor.Plugin.dll\",\"digest\":\"sha256:" +
                "519062a47efbb551d88fd565aaae96e527e06faab170c0cc3b7a103313b4a95f\"," +
                "\"browser_download_url\":\"" + TrustedUrl + "\"}]}";

            Assert.Equal(
                "sha256:519062a47efbb551d88fd565aaae96e527e06faab170c0cc3b7a103313b4a95f",
                UpdateChecker.ExtractDllAssetDigest(json, "Emby.M3uEditor.Plugin.dll"));
            Assert.Null(UpdateChecker.ExtractDllAssetDigest("{\"assets\":[]}", "Emby.M3uEditor.Plugin.dll"));
        }

        private static byte[] CreatePayload(int size)
        {
            var payload = new byte[size];
            new Random(42).NextBytes(payload);
            payload[0] = (byte)'M';
            payload[1] = (byte)'Z';
            return payload;
        }

        private static string Sha256(byte[] payload)
        {
            using (var sha = SHA256.Create())
                return string.Concat(sha.ComputeHash(payload).Select(value => value.ToString("x2")));
        }

        private sealed class StaticHandler : HttpMessageHandler
        {
            private readonly byte[] _payload;
            private readonly bool _omitLength;

            public StaticHandler(byte[] payload, bool omitLength = false)
            {
                _payload = payload;
                _omitLength = omitLength;
            }

            public int Requests { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Requests++;
                HttpContent content = _omitLength
                    ? (HttpContent)new StreamContent(new System.IO.MemoryStream(_payload))
                    : new ByteArrayContent(_payload);
                if (_omitLength) content.Headers.ContentLength = null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
        }
    }
}
