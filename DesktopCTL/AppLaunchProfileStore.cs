using System.Text.Json;

namespace DesktopCTL
{
    // Step1の画面安定待ちで「変化がない状態がどれだけ続けば落ち着いたとみなすか」を
    // アプリ（プロセス名）ごとに管理する。初期値はライブラリーから設定し、NG時だけ利用者確認用に1秒加算する。
    // 利用者は設定画面で確認・修正・初期化できる。ここで持つ値は待つ長さの目安であり、落ち着いた
    // かどうかの判定基準そのもの（画面の変化が止まったことの観測）は置き換えない。
    public static class AppLaunchProfileStore
    {
        private static readonly object Lock = new();
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        // 実測データが一件もないアプリに使う既定値。短すぎる一時的なウインドウの
        // ちらつきだけは除きたいが、未知のアプリを毎回長く待たせたくもないため、
        // 控えめな値から始め、実測が貯まり次第その値に置き換わる。
        public static readonly TimeSpan DefaultRequiredStableSpan = TimeSpan.FromSeconds(3);

        // 実測1回だけではその時の機械の負荷によるブレの可能性があるため、
        // 極端に短い測定値で以後ずっと短くなりすぎないよう下限として扱う。
        private static readonly TimeSpan MinimumRequiredStableSpan = TimeSpan.FromSeconds(1);
        // アプリごとの既定値は app_launch_library.json（ソース同梱、実行ファイルと同じフォルダー）に置く。
        // 値の出どころ・決め方・見直しの規則は AGENTS.md 第17章を正とし、ここには重ねて書かない。
        private static Dictionary<string, long>? _defaultWaitLibraryCache;

        // app_launch_library.jsonを読み込む。ファイル欠落・壊れている場合は
        // 空辞書扱いにし、既定値（DefaultRequiredStableSpan=3秒）へ自然に
        // フォールバックさせる。
        private static Dictionary<string, long> LoadDefaultWaitLibrary()
        {
            if (_defaultWaitLibraryCache != null)
                return _defaultWaitLibraryCache;

            try
            {
                if (File.Exists(AppPaths.AppLaunchLibraryPath))
                {
                    var json = File.ReadAllText(AppPaths.AppLaunchLibraryPath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, long>>(json);
                    _defaultWaitLibraryCache = loaded != null
                        ? new Dictionary<string, long>(loaded, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    ExecutionLogger.Warn($"App launch library not found: {AppPaths.AppLaunchLibraryPath}");
                    _defaultWaitLibraryCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"App launch library load failed, using defaults: {ex.Message}");
                _defaultWaitLibraryCache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            }

            return _defaultWaitLibraryCache;
        }

        private static long? GetLibraryDefaultMs(string processName) =>
            LoadDefaultWaitLibrary().TryGetValue(processName, out var ms) ? ms : null;

        // 手動設定や学習値に関係なく、初期値表にあるそのアプリの時間を返す。表に無ければ既定の3秒。
        public static TimeSpan GetLibraryDefaultSpan(string processName) =>
            GetLibraryDefaultMs(processName) is long ms && ms > 0
                ? TimeSpan.FromMilliseconds(ms)
                : DefaultRequiredStableSpan;

        private static Dictionary<string, AppLaunchProfileEntry>? _cache;

        // 安定待ちが「変化なしと判断するまで待つ長さ」を返す。手動設定があれば
        // それを最優先し、なければ初期ライブラリー値またはNG時の利用者確認用調整値を使う。
        public static TimeSpan GetRequiredStableSpan(string processName)
        {
            var entry = GetEntry(processName);
            long? ms = entry?.ManualOverrideMs ?? entry?.ObservedMaxMs ?? GetLibraryDefaultMs(processName);
            if (ms is null or <= 0)
                return DefaultRequiredStableSpan;

            var span = TimeSpan.FromMilliseconds(ms.Value);
            return span < MinimumRequiredStableSpan ? MinimumRequiredStableSpan : span;
        }

        public static AppLaunchProfileEntry? GetEntry(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return null;

            lock (Lock)
            {
                var all = Load();
                return all.TryGetValue(NormalizeKey(processName), out var entry) ? entry : null;
            }
        }

        public static List<AppLaunchProfileEntry> GetAll()
        {
            lock (Lock)
            {
                return Load().Values
                    .OrderBy(e => e.ProcessName, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        public static void SetManualOverride(string processName, TimeSpan? value)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return;

            lock (Lock)
            {
                var all = Load();
                string key = NormalizeKey(processName);
                if (!all.TryGetValue(key, out var entry))
                {
                    entry = new AppLaunchProfileEntry { ProcessName = processName };
                    all[key] = entry;
                }

                entry.ManualOverrideMs = value.HasValue ? (long)value.Value.TotalMilliseconds : null;
                entry.LastUpdatedUtc = DateTime.UtcNow;
                Save(all);
            }
        }

        public static void SetAllManualOverrides(TimeSpan value)
        {
            if (value <= TimeSpan.Zero)
                return;

            lock (Lock)
            {
                var all = Load();
                long milliseconds = (long)value.TotalMilliseconds;
                var updatedAt = DateTime.UtcNow;

                foreach (var entry in all.Values)
                {
                    entry.ManualOverrideMs = milliseconds;
                    entry.LastUpdatedUtc = updatedAt;
                }

                Save(all);
            }
        }

        public static void ResetEntry(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return;

            lock (Lock)
            {
                var all = Load();
                all.Remove(NormalizeKey(processName));
                Save(all);
            }
        }

        // 再現プロファイルに含まれるアプリのうち、まだ一覧に無いものだけへ
        // 既定値を入れて追加する。既に一覧にあるアプリ（実測済み・手動設定済み）
        // は触らない。
        public static void EnsureTrackedApps(IEnumerable<string> processNames)
        {
            lock (Lock)
            {
                var all = Load();
                bool changed = false;

                foreach (var processName in processNames
                             .Where(n => !string.IsNullOrWhiteSpace(n))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string key = NormalizeKey(processName);
                    if (all.ContainsKey(key))
                        continue;

                    var library = LoadDefaultWaitLibrary();
                    all[key] = new AppLaunchProfileEntry
                    {
                        ProcessName = processName,
                        ObservedMaxMs = library.TryGetValue(processName, out var defaultMs)
                            ? defaultMs
                            : null,
                        LastUpdatedUtc = DateTime.UtcNow
                    };
                    changed = true;
                }

                if (changed)
                    Save(all);
            }
        }

        // 渡されたアプリ（現在の再現プロファイルに含まれるもの）だけを既定値へ
        // 戻し、更新日時を今にする。実測回数・手動設定は既定値へのリセットに
        // 伴い解除する。
        public static void ResetToDefaults(IEnumerable<string> processNames)
        {
            lock (Lock)
            {
                var all = Load();
                var library = LoadDefaultWaitLibrary();

                foreach (var processName in processNames
                             .Where(n => !string.IsNullOrWhiteSpace(n))
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string key = NormalizeKey(processName);
                    all[key] = new AppLaunchProfileEntry
                    {
                        ProcessName = processName,
                        ObservedMaxMs = library.TryGetValue(processName, out var defaultMs)
                            ? defaultMs
                            : null,
                        LastUpdatedUtc = DateTime.UtcNow
                    };
                }

                Save(all);
            }
        }

        // 初期値の表（app_launch_library.json）にあるアプリをすべて、表の値のまま一覧へ読み込む。
        // 表に無いアプリ（プロフィール由来等）は触らない（2026-09-28利用者判断：Defaultボタン）。
        public static void LoadLibraryDefaults()
        {
            lock (Lock)
            {
                var all = Load();
                var updatedAt = DateTime.UtcNow;
                foreach (var (processName, defaultMs) in LoadDefaultWaitLibrary())
                {
                    all[NormalizeKey(processName)] = new AppLaunchProfileEntry
                    {
                        ProcessName = processName,
                        ObservedMaxMs = defaultMs,
                        LastUpdatedUtc = updatedAt
                    };
                }

                Save(all);
            }
        }

        // 渡されたアプリを一覧から外し、保存値も消す。
        public static void RemoveEntries(IEnumerable<string> processNames)
        {
            lock (Lock)
            {
                var all = Load();
                foreach (var processName in processNames.Where(n => !string.IsNullOrWhiteSpace(n)))
                    all.Remove(NormalizeKey(processName));
                Save(all);
            }
        }

        // Step1でNG（確認できず）になった対象に対して呼ぶ。設定時間を1秒だけ
        // 伸ばして保存する。利用者が設定画面で確認・修正するための値であり、
        // 成功時の経過時間を自動保存することはしない。再判定でもNGなら、利用者が
        // 設定画面を閉じるたびにさらに1秒ずつ伸びていく。
        // 赤い印（イレギュラー発生の表示）はこことは別に、その場限りの表示として
        // 扱う（保存しない）。
        public static void RecordIrregular(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
                return;

            lock (Lock)
            {
                var all = Load();
                string key = NormalizeKey(processName);
                if (!all.TryGetValue(key, out var entry))
                {
                    entry = new AppLaunchProfileEntry { ProcessName = processName };
                    all[key] = entry;
                }

                // 一覧に無いアプリは、初期値の表の値、表にも無ければ既定値を元に1秒足す
                // （2026-09-28利用者判断：一覧から外したアプリが3秒＋1秒で戻り、表の値へ届かなかった）。
                long currentMs = entry.ManualOverrideMs ?? entry.ObservedMaxMs
                    ?? GetLibraryDefaultMs(processName)
                    ?? (long)DefaultRequiredStableSpan.TotalMilliseconds;
                entry.ObservedMaxMs = currentMs + 1000;
                entry.ManualOverrideMs = null;
                entry.LastUpdatedUtc = DateTime.UtcNow;

                Save(all);
            }
        }

        private static string NormalizeKey(string processName) => processName.Trim().ToLowerInvariant();

        private static Dictionary<string, AppLaunchProfileEntry> Load()
        {
            if (_cache != null)
                return _cache;

            try
            {
                if (File.Exists(AppPaths.AppLaunchProfilesPath))
                {
                    var json = File.ReadAllText(AppPaths.AppLaunchProfilesPath);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, AppLaunchProfileEntry>>(json, JsonOptions);
                    _cache = loaded ?? new Dictionary<string, AppLaunchProfileEntry>();
                }
                else
                {
                    _cache = new Dictionary<string, AppLaunchProfileEntry>();
                }
            }
            catch (Exception ex)
            {
                // 壊れたファイルで安定待ち自体を止めない。既定値扱いにして続行する。
                ExecutionLogger.Warn($"App launch profile load failed, using defaults: {ex.Message}");
                _cache = new Dictionary<string, AppLaunchProfileEntry>();
            }

            return _cache;
        }

        private static void Save(Dictionary<string, AppLaunchProfileEntry> all)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                var json = JsonSerializer.Serialize(all, JsonOptions);
                File.WriteAllText(AppPaths.AppLaunchProfilesPath, json);
                _cache = all;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"App launch profile save failed: {ex.Message}");
            }
        }
    }

    public class AppLaunchProfileEntry
    {
        public string ProcessName { get; set; } = string.Empty;
        public long? ObservedMaxMs { get; set; }
        public long? LastObservedMs { get; set; }
        public int? SampleCount { get; set; }
        public long? ManualOverrideMs { get; set; }
        public DateTime? LastUpdatedUtc { get; set; }
    }
}
