using Microsoft.Win32;

namespace Resume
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

        // ReDesktop固有の保存データ。いずれもアプリフォルダー内のdataへ置き、
        // アプリフォルダーを移動しても一緒に付いて行くようにする。
        // state.json: 「PC終了」「PC再起動」直前の記録（次回起動時の復元に使う）
        // snapshot.json: 設定画面から保存した定例状態
        // restore-request.txt: 「PC終了」「PC再起動」で作る、次回起動時1回限りの復元予約
        public static string StatePath { get; } =
            Path.Combine(DataDirectory, "state.json");

        public static string SnapshotPath { get; } =
            Path.Combine(DataDirectory, "snapshot.json");

        public static string RestoreRequestPath { get; } =
            Path.Combine(DataDirectory, "restore-request.txt");

        public static string SettingsPath { get; } =
            Path.Combine(DataDirectory, "settings.json");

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
            // ReDesktopはプロフィール一覧を持たないため、profilesフォルダーは作らない。
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(LastPositionsDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(WindowSnapshotDirectory);
            Directory.CreateDirectory(ReproductionProgressDirectory);

            MigrateLegacyAppData();
            RecordCurrentInstallLocation();
        }

        private static void RecordCurrentInstallLocation()
        {
            const string registryPath = @"Software\MediaHouse\ReDesktop";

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

        private static void MigrateLegacyAppData()
        {
            // 旧版はログをアプリフォルダー直下のlogsへ出していた。current.logの続きを
            // 失わないよう、data\logsへ移す。
            MigrateDirectory(
                Path.Combine(ApplicationDirectory, "logs"),
                LogsDirectory,
                Path.Combine(DataDirectory, "legacy_backup", "logs"));

            var legacyRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "ReDesktop");

            if (!Directory.Exists(legacyRoot))
                return;

            // 旧版の保存先（%AppData%\ReDesktop\Resume）にあった設定・定例状態などを
            // dataへ移す。同名のファイルが既にdataにある場合は上書きせず退避する。
            MigrateDirectory(
                Path.Combine(legacyRoot, "Resume"),
                DataDirectory,
                Path.Combine(DataDirectory, "legacy_backup", "Resume"));

            if (!IsSameOrChildPath(ApplicationDirectory, legacyRoot))
            {
                // 旧版で想定外の補助ファイルが作られていた場合も、
                // AppData側へ残さずアプリフォルダー内に保全する。
                MigrateDirectory(
                    legacyRoot,
                    Path.Combine(DataDirectory, "legacy_backup", "unclassified"),
                    Path.Combine(DataDirectory, "legacy_backup", "unclassified_collisions"));
            }

            DeleteDirectoryIfEmpty(legacyRoot);
        }

        private static void MigrateDirectory(
            string sourceDirectory,
            string destinationDirectory,
            string collisionBackupDirectory)
        {
            if (!Directory.Exists(sourceDirectory))
                return;

            string[] sourceFiles;
            try
            {
                sourceFiles = Directory.GetFiles(
                    sourceDirectory,
                    "*",
                    SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                MigrationWarningsInternal.Add(
                    $"旧データの一覧取得に失敗しました: {sourceDirectory} ({ex.Message})");
                return;
            }

            foreach (var sourcePath in sourceFiles)
            {
                try
                {
                    var relativePath = Path.GetRelativePath(sourceDirectory, sourcePath);
                    var destinationPath = Path.Combine(destinationDirectory, relativePath);

                    if (File.Exists(destinationPath))
                    {
                        destinationPath = GetUniquePath(
                            Path.Combine(collisionBackupDirectory, relativePath));
                    }

                    var destinationParent = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(destinationParent))
                        Directory.CreateDirectory(destinationParent);

                    MoveFile(sourcePath, destinationPath);
                }
                catch (Exception ex)
                {
                    MigrationWarningsInternal.Add(
                        $"旧データの移行に失敗しました: {sourcePath} ({ex.Message})");
                }
            }

            DeleteEmptyDirectories(sourceDirectory);
        }

        private static void MoveFile(string sourcePath, string destinationPath)
        {
            try
            {
                File.Move(sourcePath, destinationPath);
            }
            catch (IOException)
            {
                File.Copy(sourcePath, destinationPath, overwrite: false);

                var sourceLength = new FileInfo(sourcePath).Length;
                var destinationLength = new FileInfo(destinationPath).Length;
                if (sourceLength != destinationLength)
                {
                    File.Delete(destinationPath);
                    throw new IOException("コピー後のファイルサイズが一致しません。");
                }

                File.Delete(sourcePath);
            }
        }

        private static string GetUniquePath(string requestedPath)
        {
            if (!File.Exists(requestedPath) && !Directory.Exists(requestedPath))
                return requestedPath;

            var directory = Path.GetDirectoryName(requestedPath) ?? DataDirectory;
            var name = Path.GetFileNameWithoutExtension(requestedPath);
            var extension = Path.GetExtension(requestedPath);

            for (var number = 1; ; number++)
            {
                var candidate = Path.Combine(directory, $"{name}_{number}{extension}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                    return candidate;
            }
        }

        private static bool IsSameOrChildPath(string candidatePath, string parentPath)
        {
            var candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parentPath));

            return candidate.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(
                       parent + Path.DirectorySeparatorChar,
                       StringComparison.OrdinalIgnoreCase);
        }

        private static void DeleteEmptyDirectories(string rootDirectory)
        {
            foreach (var directory in Directory.GetDirectories(
                rootDirectory,
                "*",
                SearchOption.AllDirectories).OrderByDescending(path => path.Length))
            {
                DeleteDirectoryIfEmpty(directory);
            }

            DeleteDirectoryIfEmpty(rootDirectory);
        }

        private static void DeleteDirectoryIfEmpty(string directory)
        {
            try
            {
                if (Directory.Exists(directory) &&
                    !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex)
            {
                MigrationWarningsInternal.Add(
                    $"空になった旧フォルダーを削除できませんでした: {directory} ({ex.Message})");
            }
        }
    }
}
