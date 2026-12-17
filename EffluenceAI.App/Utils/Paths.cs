using System.IO;

namespace EffluenceAI.App.Utils
{
    public static class Paths
    {
        private const string AppFolderName = "EffluenceAI";

        /// <summary>Per-user app data root. Guaranteed to exist when accessed.</summary>
        public static string AppData
        {
            get
            {
                var dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    AppFolderName);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        /// <summary>Primary SQLite database file.</summary>
        public static string DbFile => Path.Combine(AppData, "effai.sqlite3");

        /// <summary>Logs directory (created on demand).</summary>
        public static string LogsDir
        {
            get
            {
                var dir = Path.Combine(AppData, "logs");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        /// <summary>Convenience to place a file within AppData, ensuring parent directories exist.</summary>
        public static string InAppData(string relativePath)
        {
            var full = Path.Combine(AppData, relativePath);
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
                Directory.CreateDirectory(parent);
            return full;
        }

        // Optional: unify with other components that need these conventional paths.
        public static string DefaultConfigPath => Path.Combine(AppData, "Config.json");
        public static string StateFilePath => Path.Combine(AppData, "state.json");

        /// <summary>
        /// Returns the effective datasets directory. If an override directory is provided (e.g., from config),
        /// it is used; otherwise defaults to %LocalAppData%\EffluenceAI\DataSets. Ensures the directory exists.
        /// </summary>
        public static string DataSetsDir(string? overrideDir = null)
        {
            var dir = !string.IsNullOrWhiteSpace(overrideDir)
                ? overrideDir!
                : Path.Combine(AppData, "DataSets");

            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
            return dir;
        }

    }
}
