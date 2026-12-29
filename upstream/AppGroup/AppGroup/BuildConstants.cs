using System;
using System.IO;

namespace AppGroup {
    /// <summary>
    /// Single source of truth for the fork's public identity and update endpoints.
    /// Keep this file in sync with the actual GitHub repositories before publishing a release.
    /// </summary>
    public static class BuildConstants {
        public const string ForkOwner = "wuzaki12";
        public const string ForkRepo = ForkOwner + "/AppGroup";
        public const string RbTrayForkRepo = ForkOwner + "/rbtray";

        public const string ForkOwnerUrl = "https://github.com/" + ForkOwner;
        public const string ForkRepoUrl = "https://github.com/" + ForkRepo;
        public const string ReleasesApiUrl = "https://api.github.com/repos/" + ForkRepo + "/releases?per_page=30";
        public const string LatestReleasePageUrl = "https://github.com/" + ForkRepo + "/releases/latest";

        public const string UpstreamRepoUrl = "https://github.com/iandiv/AppGroup";
        public const string UpstreamRbTrayUrl = "https://github.com/benbuck/rbtray";

        /// <summary>Refuse to run an update asset whose GitHub asset "digest" does not contain a SHA-256.</summary>
        public const bool RequireUpdateSha256Digest = true;

        public static void TracePopup(string message) {
            if (Environment.GetEnvironmentVariable("APPGROUP_POPUP_DEBUG") != "1") return;
            try {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "appgroup_popup_debug.log"),
                    $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch { }
        }
    }
}
