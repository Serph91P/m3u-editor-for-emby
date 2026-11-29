using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Emby.M3uEditor.Plugin.Client;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>
    /// Downloads a self-update DLL only from this repository's GitHub release
    /// download origin and only accepts it when its SHA-256 digest matches the
    /// digest GitHub reports for the release asset.
    /// </summary>
    internal static class UpdateInstaller
    {
        internal const string RepositoryPath = "/Serph91P/m3u-editor-for-emby/";
        internal const string DllAssetName = "Emby.M3uEditor.Plugin.dll";
        internal const long MaximumDownloadBytes = 32L * 1024 * 1024;
        internal const int MinimumDownloadBytes = 1024;

        internal static bool IsTrustedDownloadUrl(string url)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;

            return uri.Scheme == Uri.UriSchemeHttps &&
                   string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                   uri.IsDefaultPort &&
                   string.IsNullOrEmpty(uri.UserInfo) &&
                   string.IsNullOrEmpty(uri.Query) &&
                   string.IsNullOrEmpty(uri.Fragment) &&
                   uri.AbsolutePath.StartsWith(RepositoryPath + "releases/download/", StringComparison.Ordinal) &&
                   uri.AbsolutePath.EndsWith("/" + DllAssetName, StringComparison.Ordinal) &&
                   uri.AbsolutePath.IndexOf("/../", StringComparison.Ordinal) < 0 &&
                   uri.AbsolutePath.IndexOf("%", StringComparison.Ordinal) < 0;
        }

        /// <summary>Returns the release page URL when it belongs to this repository, otherwise null.</summary>
        internal static string SanitizeReleaseUrl(string url)
        {
            Uri uri;
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri))
                return null;

            return uri.Scheme == Uri.UriSchemeHttps &&
                   string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
                   uri.IsDefaultPort &&
                   string.IsNullOrEmpty(uri.UserInfo) &&
                   uri.AbsolutePath.StartsWith(RepositoryPath, StringComparison.Ordinal)
                ? uri.AbsoluteUri
                : null;
        }

        /// <summary>Parses a GitHub asset digest of the form "sha256:&lt;64 hex&gt;".</summary>
        internal static string ParseSha256Digest(string digest)
        {
            const string prefix = "sha256:";
            if (string.IsNullOrEmpty(digest) || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;

            var hex = digest.Substring(prefix.Length);
            return hex.Length == 64 && hex.All(IsHex) ? hex.ToLowerInvariant() : null;
        }

        internal static async Task<byte[]> DownloadVerifiedAsync(
            HttpClient httpClient,
            string url,
            string expectedSha256,
            CancellationToken cancellationToken)
        {
            if (!IsTrustedDownloadUrl(url))
                throw new InvalidOperationException("The update download URL is not a release asset of this repository.");
            if (expectedSha256 == null || expectedSha256.Length != 64 || !expectedSha256.All(IsHex))
                throw new InvalidOperationException("The release does not publish a SHA-256 digest for the plugin DLL.");

            byte[] payload;
            using (var response = await httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                var declared = response.Content.Headers.ContentLength;
                if (declared.HasValue && declared.Value > MaximumDownloadBytes)
                    throw new InvalidOperationException("The update download exceeds the size limit.");

                using (var source = new LimitedResponseStream(
                    await response.Content.ReadAsStreamAsync().ConfigureAwait(false),
                    MaximumDownloadBytes,
                    "The update download exceeds the size limit."))
                using (var buffer = new MemoryStream())
                {
                    await source.CopyToAsync(buffer, 81920, cancellationToken).ConfigureAwait(false);
                    payload = buffer.ToArray();
                }
            }

            if (payload.Length < MinimumDownloadBytes)
                throw new InvalidOperationException("Downloaded file is too small. Aborting.");
            if (payload[0] != (byte)'M' || payload[1] != (byte)'Z')
                throw new InvalidOperationException("Downloaded file is not a .NET assembly. Aborting.");

            string actual;
            using (var sha = SHA256.Create())
                actual = string.Concat(sha.ComputeHash(payload).Select(value => value.ToString("x2")));
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Downloaded file does not match the published SHA-256 digest. Aborting.");

            return payload;
        }

        private static bool IsHex(char value)
        {
            return (value >= '0' && value <= '9') ||
                   (value >= 'a' && value <= 'f') ||
                   (value >= 'A' && value <= 'F');
        }
    }
}
