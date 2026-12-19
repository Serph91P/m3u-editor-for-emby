using System;
using System.Globalization;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>Live TV texts shown to viewers, in the Emby server language (German or English).</summary>
    internal static class LiveTvMessages
    {
        public static string LimitReached(string culture, string tunerName, int limit)
        {
            string text;
            if (IsGerman(culture))
                text = limit == 1
                    ? "{0}: Der einzige verfügbare Stream ist belegt. Bitte beende ihn oder schalte auf den Sender, der schon läuft."
                    : "{0}: Alle {1} gleichzeitigen Streams sind belegt. Bitte beende einen anderen Stream oder schalte auf einen Sender, der schon läuft.";
            else
                text = limit == 1
                    ? "{0}: The only available stream is in use. Stop it or switch to the channel that is already playing."
                    : "{0}: All {1} simultaneous streams are in use. Stop another stream or switch to a channel that is already playing.";
            return string.Format(CultureInfo.InvariantCulture, text, tunerName, limit);
        }

        public static string ChannelFailedHeader(string culture) =>
            IsGerman(culture) ? "Sender nicht verfügbar" : "Channel unavailable";

        public static string ChannelFailed(string culture, string channelName) =>
            string.Format(CultureInfo.InvariantCulture, IsGerman(culture)
                ? "{0} lässt sich gerade nicht abspielen. Der Sender hat vermutlich Probleme. Bitte probiere einen anderen."
                : "{0} cannot be played right now. The channel is probably having problems. Please try another one.", channelName);

        private static bool IsGerman(string culture) =>
            culture != null && (culture.Equals("de", StringComparison.OrdinalIgnoreCase) ||
                culture.StartsWith("de-", StringComparison.OrdinalIgnoreCase));
    }
}
