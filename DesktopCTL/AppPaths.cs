using Microsoft.Win32;

namespace DesktopCTL
{
    internal static class AppPaths
    {
        private static readonly List<string> MigrationWarningsInternal = new();

        public static string ApplicationDirectory { get; } =
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

        public static string DataDirectory { get; } =
            Path.Combine(ApplicationDirectory, "data");

        public static string ProfilesDirectory { get; } =
            Path.Combine(DataDirectory, "profiles");

        public static string LastPositionsDirectory { get; } =
            Path.Combine(DataDirectory, "last_positions");

        public static string LogsDirectory { get; } =
            Path.Combine(DataDirectory, "logs");

        public static string WindowSnapshotDirectory { get; } =
            Path.Combine(DataDirectory, "window_snapshot");

        // 実行ごとの進行記録（内部管理ファイル）。各工程の区切りと実行終了時だけ
        // 書き出し、実行中の細かい更新はプロセス内メモリに留める。固定名で上書き
        // すると前回実行分が消え、編集画面の「前回の再生結果」や後からの追跡に
        // 使えないため、ログや画面状況記録と同じく実行ごとの固有名で残す。
        public static string ReproductionProgressDirectory { get; } =
            Path.Combine(DataDirectory, "reproduction_progress");

        public static string ReproductionProgressPath(string executionId) =>
            Path.Combine(ReproductionProgressDirectory, $"reproduction_progress_{executionId}.json");

        // DesktopCTL固有の保存データ。アプリフォルダー内のdataへ置き、
        // アプリフォルダーを移動しても一緒に付いて行くようにする。
        // snapshot.json: 管理者が記録した画面（記録はこの1種類だけ）
        public static string SnapshotPath { get; } =
            Path.Combine(DataDirectory, "snapshot.json");

        public static string AppLaunchProfilesPath { get; } =
            Path.Combine(DataDirectory, "app_launch_profiles.json");

        public static string PreferencesWindowSizePath { get; } =
            Path.Combine(DataDirectory, "preferences_window_size.json");

        public static string OptionSettingsPath { get; } =
            Path.Combine(DataDirectory, "option_settings.json");

        // 起動待ち時間の初期ライブラリー（読み込み専用、実行ファイルと同じ
        // フォルダーに配置される関連ファイル）。app_launch_profiles.jsonは
        // 端末側で育つ学習データで別物。
        public static string AppLaunchLibraryPath { get; } =
            Path.Combine(ApplicationDirectory, "app_launch_library.json");

        // ログ本体(startform_{yyyyMMdd_HHmmss}_{pid}.log)と同じく、実行ごとに
        // 固有のファイル名で残す。固定名だと次の実行開始時に前回分が上書きで
        // 消え、追跡記録として機能しない（2026-09-10指摘）。
        public static string WindowSnapshotPath(string executionId) =>
            Path.Combine(WindowSnapshotDirectory, $"window_snapshot_{executionId}.json");

        public static IReadOnlyList<string> MigrationWarnings => MigrationWarningsInternal;

        // ユーザーディレクトリー配下の絶対パスをプレースホルダーへ正規化する対応表。
        // マルチブートOSや別PCでユーザー名が異なっていても、実行時に今のマシンの
        // 実フォルダーへ展開し直せるようにする。より深い階層（Local/Roaming）を
        // 先に判定し、それ以外のユーザーフォルダー直下は最後にUSERPROFILEで拾う。
        private static readonly (Environment.SpecialFolder Folder, string Token)[] PortablePathTokens =
        {
            (Environment.SpecialFolder.LocalApplicationData, "%LOCALAPPDATA%"),
            (Environment.SpecialFolder.ApplicationData, "%APPDATA%"),
            (Environment.SpecialFolder.UserProfile, "%USERPROFILE%"),
        };

        /// <summary>
        /// 抽出時の絶対パスのうち、今のユーザーフォルダー配下に該当する部分を
        /// プレースホルダーへ置き換える。対象外のパス（共有ドライブ等）はそのまま返す。
        /// </summary>
        public static string NormalizeUserPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
                return path ?? string.Empty;

            foreach (var (folder, token) in PortablePathTokens)
            {
                string folderPath = Environment.GetFolderPath(folder);
                if (string.IsNullOrEmpty(folderPath))
                    continue;

                if (path.Equals(folderPath, StringComparison.OrdinalIgnoreCase))
                    return token;

                if (path.StartsWith(folderPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return token + path.Substring(folderPath.Length);
            }

            return path;
        }

        /// <summary>
        /// NormalizeUserPathで置き換えたプレースホルダーを、実行時の今のマシンの
        /// 実フォルダーへ展開する。プレースホルダーを含まないパスはそのまま返す。
        /// </summary>
        public static string ExpandUserPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path ?? string.Empty;

            foreach (var (folder, token) in PortablePathTokens)
            {
                if (path.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                    return Environment.GetFolderPath(folder) + path.Substring(token.Length);
            }

            return path;
        }

        public static void Initialize()
        {
            // DesktopCTLはプロフィール一覧を持たないため、profilesフォルダーは作らない。
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(LastPositionsDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(WindowSnapshotDirectory);
            Directory.CreateDirectory(ReproductionProgressDirectory);

            RecordCurrentInstallLocation();
        }

        private static void RecordCurrentInstallLocation()
        {
            const string registryPath = @"Software\MediaHouse\DesktopCTL";

            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(registryPath);
                if (key is null)
                    throw new InvalidOperationException("追跡用レジストリキーを作成できませんでした。");

                var currentPath = Path.GetFullPath(ApplicationDirectory);
                var knownPaths = (key.GetValue("KnownInstallPaths") as string[] ?? [])
                    .Prepend(currentPath)
                    .Where(path => !string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path))
                    .Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(20)
                    .ToArray();

                key.SetValue("CurrentInstallPath", currentPath, RegistryValueKind.String);
                key.SetValue("KnownInstallPaths", knownPaths, RegistryValueKind.MultiString);
            }
            catch (Exception ex)
            {
                MigrationWarningsInternal.Add($"現在のアプリフォルダーを追跡情報へ記録できませんでした: {ex.Message}");
            }
        }
    }
}
