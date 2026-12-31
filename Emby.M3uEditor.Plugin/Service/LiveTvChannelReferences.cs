using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text.Json;
using Emby.M3uEditor.Plugin.Client.Models;

namespace Emby.M3uEditor.Plugin.Service
{
    // One observation per currently visible stream ID, not a continuity claim about the provider.
    // Retiring a row removes its version, so even an observed A -> B -> A cannot revive a saved ID.
    internal static class LiveTvChannelReferences
    {
        internal static string AssignVersions(PluginConfiguration config, List<LiveStreamInfo> lineup)
        {
            var stored = config.LiveTvChannelReferencesJson;
            Dictionary<int, Observation> previous = null;
            if (!string.IsNullOrEmpty(stored))
            {
                try { previous = JsonSerializer.Deserialize<Dictionary<int, Observation>>(stored); }
                catch (JsonException) { } // Missing/damaged history does not authorize an old reference.
            }
            var scope = Fingerprint(new { config.BaseUrl, config.Username, config.Password });
            var current = new Dictionary<int, Observation>(lineup.Count);
            var changed = previous == null || previous.Count != lineup.Count;
            foreach (var row in lineup)
            {
                var fingerprint = Fingerprint(new
                {
                    scope, row.Added, row.Name, row.EpgChannelId, row.CategoryId, row.ChannelNumber
                });
                if (previous == null || !previous.TryGetValue(row.StreamId, out var item) || item == null
                    || item.Fingerprint != fingerprint || !Guid.TryParseExact(item.Version, "N", out _))
                {
                    item = new Observation { Fingerprint = fingerprint, Version = Guid.NewGuid().ToString("N") };
                    changed = true;
                }
                current.Add(row.StreamId, item);
                row.ReferenceVersion = item.Version;
            }
            return changed ? JsonSerializer.Serialize(current) : stored;
        }

        internal static string Fingerprint<T>(T value)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(JsonSerializer.SerializeToUtf8Bytes(value))).Replace("-", string.Empty);
        }

        private sealed class Observation
        {
            public string Fingerprint { get; set; }
            public string Version { get; set; }
        }
    }
}
