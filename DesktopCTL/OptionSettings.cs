using System.Text.Json;

namespace DesktopCTL
{
    // 設定画面の「復元MODE」。考え方は_works\オプション機能.md（2026-09-30）。
    public enum RestoreMode { Stable, Normal, Speed }

    // 設定画面上部のオプション（復元MODE・イレギュラー対応オプション）を端末ごとに
    // データフォルダーへ保存する。保存が無い・読めない場合は、通常起動・イレギュラー対応オン
    // （今の標準の動き）とする。
    public static class OptionSettings
    {
        private static readonly object Lock = new();
        private static SavedOptions? _cached;

        private sealed class SavedOptions
        {
            public string? RestoreMode { get; set; }
            public bool IrregularHandling { get; set; } = true;
            public List<string> ImportantApps { get; set; } = new();
        }

        // 重要アプリの指定（最大3件）。再生プロファイルのアプリ名で持つ（2026-10-02）。
        public static IReadOnlyList<string> ImportantApps
        {
            get
            {
                lock (Lock)
                {
                    return (Current.ImportantApps ?? new List<string>()).ToList();
                }
            }
        }

        public static void SaveImportantApps(IEnumerable<string> appNames)
        {
            lock (Lock)
            {
                Current.ImportantApps = appNames.Take(3).ToList();
                Save();
            }
        }

        public static RestoreMode RestoreMode
        {
            get
            {
                lock (Lock)
                {
                    return Enum.TryParse(Current.RestoreMode, out RestoreMode mode) ? mode : RestoreMode.Normal;
                }
            }
        }

        // オフのときは、復元でどんなエラーが出ても一律の短い案内だけを出す（2026-09-30）。
        public static bool IrregularHandling
        {
            get
            {
                lock (Lock)
                {
                    return Current.IrregularHandling;
                }
            }
        }

        public static void SaveRestoreMode(RestoreMode mode)
        {
            lock (Lock)
            {
                Current.RestoreMode = mode.ToString();
                Save();
            }
        }

        public static void SaveIrregularHandling(bool enabled)
        {
            lock (Lock)
            {
                Current.IrregularHandling = enabled;
                Save();
            }
        }

        private static SavedOptions Current => _cached ??= Load();

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                File.WriteAllText(AppPaths.OptionSettingsPath, JsonSerializer.Serialize(Current));
            }
            catch (Exception ex)
            {
                // 保存できなくても今回の起動中は選んだ設定で動く。
                ExecutionLogger.Warn($"Option settings save failed: {ex.Message}");
            }
        }

        private static SavedOptions Load()
        {
            try
            {
                if (File.Exists(AppPaths.OptionSettingsPath))
                {
                    return JsonSerializer.Deserialize<SavedOptions>(
                        File.ReadAllText(AppPaths.OptionSettingsPath)) ?? new SavedOptions();
                }
            }
            catch
            {
            }
            return new SavedOptions();
        }
    }
}
