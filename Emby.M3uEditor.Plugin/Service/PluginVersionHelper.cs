using System;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Emby.M3uEditor.Plugin.Service
{
    /// <summary>Returns the running DLL's stamped release version, or its numeric assembly version.</summary>
    internal static class PluginVersionHelper
    {
        public static string CurrentVersion { get; }
        public static bool HasInformationalVersion { get; }

        static PluginVersionHelper()
        {
            var asm = typeof(Plugin).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            (CurrentVersion, HasInformationalVersion) = Resolve(info?.InformationalVersion, asm.GetName().Version);
        }

        internal static (string Version, bool Reliable) Resolve(string informationalVersion, Version assemblyVersion)
        {
            // A stamped stable has three segments. A four-part host version
            // does not prove whether a legacy build was stable or beta.
            var match = Regex.Match(informationalVersion ?? "",
                @"\A((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
            return match.Success ? (match.Groups[1].Value, true) : (assemblyVersion?.ToString() ?? "0.0.0", false);
        }
    }
}
