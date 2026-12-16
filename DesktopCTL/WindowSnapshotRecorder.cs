using System.Text.Json;

namespace DesktopCTL
{
    /// <summary>
    /// ステップ1で実行前に確認した既存ウィンドウの状況を記録する1件分。
    /// LogWindowCandidateSnapshotが出すログと同じ内容を、後から検証できる形でファイルにも残す。
    /// </summary>
    internal sealed class WindowSnapshotEntryRecord
    {
        public int RecordNumber { get; set; }
        public int ProfileEntryIndex { get; set; } = -1;
        public string Stage { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public int RawCandidateCount { get; set; }
        public int ClaimedCandidateCount { get; set; }
        public List<WindowSnapshotCandidateRecord> Candidates { get; set; } = new();
        public string Decision { get; set; } = string.Empty;
        public string? DecisionHwnd { get; set; }
    }

    internal sealed class WindowSnapshotCandidateRecord
    {
        public string Hwnd { get; set; } = string.Empty;
        public int ProcessId { get; set; }
        public bool Visible { get; set; }
        public bool Claimed { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? ComparisonValue { get; set; }
        public bool? ContentMatch { get; set; }
        public string ExclusionReason { get; set; } = string.Empty;
    }

    /// <summary>
    /// 対象ごとの判定とは別に、画面全体に何が開いていたかをそのまま残す1回分。
    /// 実行前(before_execution)と実行後(after_execution)を対で残すことで、
    /// 対象ごとの記録だけでは追えない「全体としてどう変わったか」を検証できるようにする
    /// （2026-09-12指摘：BeforeとAfterはセットで保存する方が追跡しやすい）。
    /// </summary>
    internal sealed class WindowSnapshotOverviewRecord
    {
        public string Stage { get; set; } = string.Empty;
        public DateTime CapturedAt { get; set; }
        public List<WindowOverviewEntryRecord> Windows { get; set; } = new();
    }

    internal sealed class WindowOverviewEntryRecord
    {
        public string ProcessName { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string File { get; set; } = string.Empty;
        public string BrowserProfile { get; set; } = string.Empty;
        public string BrowserAccount { get; set; } = string.Empty;
        public string WindowState { get; set; } = string.Empty;
        public int Monitor { get; set; }
        /// <summary>
        /// File・ブラウザー情報の出どころ。終了時の記録では表示内容を読み直さないため、
        /// ステップ5で確認済みの記録値を入れた場合は "step5_confirmed"、読んでいない場合は
        /// "not_read" とする。実行前の全画面記録のように実際に読み取った場合はnull。
        /// </summary>
        public string? ContentSource { get; set; }
    }

    internal sealed class WindowSnapshotDocument
    {
        public string ExecutionId { get; set; } = string.Empty;
        public string ProfileName { get; set; } = string.Empty;
        public DateTime CapturedAt { get; set; }
        public bool ReproductionCompleted { get; set; }
        public List<WindowSnapshotOverviewRecord> Overviews { get; set; } = new();
        public List<WindowSnapshotEntryRecord> Entries { get; set; } = new();
    }

    /// <summary>
    /// ステップ1の既存ウィンドウ確認結果を一時ファイルへ保存する。
    /// ログ本体(startform_{タイムスタンプ}_{pid}.log)と同じく、実行ごとに固有の
    /// ファイル名で残す。固定名で毎回上書きすると、追跡記録として機能しない
    /// （2026-09-10指摘：通れば不要という判断はできない領域のため、成功した
    /// 実行の記録も含めて残す）。
    /// 増え続けないよう、ログと同じ仕組みで7日を過ぎたものと20件を超えたものを消す
    /// （2026-10-03利用者指定）。ただし「選択を閉じる」が閉じる対象を決める根拠にするため、
    /// プロフィールごとの最後の完了した復元の記録1件は消さない。
    /// </summary>
    internal sealed class WindowSnapshotRecorder
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private const int MaxSnapshotFiles = 20;
        private static readonly TimeSpan MaxSnapshotAge = TimeSpan.FromDays(7);
        private readonly WindowSnapshotDocument _document;
        private readonly string _path;

        private WindowSnapshotRecorder(WindowSnapshotDocument document, string path)
        {
            _document = document;
            _path = path;
        }

        public static WindowSnapshotRecorder Begin(string executionId, string profileName)
        {
            CleanupOldSnapshots();
            var recorder = new WindowSnapshotRecorder(
                new WindowSnapshotDocument
                {
                    ExecutionId = executionId,
                    ProfileName = profileName,
                    CapturedAt = DateTime.Now
                },
                AppPaths.WindowSnapshotPath(executionId));
            recorder.Save();
            return recorder;
        }

        private static void CleanupOldSnapshots()
        {
            try
            {
                if (!Directory.Exists(AppPaths.WindowSnapshotDirectory))
                    return;

                var files = Directory.EnumerateFiles(AppPaths.WindowSnapshotDirectory, "window_snapshot_*.json")
                    .Select(path => new FileInfo(path))
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .ToList();
                var deleteBefore = DateTime.UtcNow - MaxSnapshotAge;
                var completedProfiles = new HashSet<string>(StringComparer.Ordinal);
                int deleted = 0;
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    // 新しい順に見て、プロフィールごとに最初に出てくる完了した記録は残す。
                    bool latestCompletedOfProfile = false;
                    try
                    {
                        var document = JsonSerializer.Deserialize<WindowSnapshotDocument>(
                            File.ReadAllText(file.FullName), JsonOptions);
                        if (document != null && document.ReproductionCompleted)
                            latestCompletedOfProfile = completedProfiles.Add(document.ProfileName);
                    }
                    catch
                    {
                    }

                    if (latestCompletedOfProfile ||
                        (i < MaxSnapshotFiles && file.LastWriteTimeUtc >= deleteBefore))
                        continue;
                    try
                    {
                        file.Delete();
                        deleted++;
                    }
                    catch
                    {
                    }
                }
                if (deleted > 0)
                    ExecutionLogger.Info($"Window snapshot cleanup deleted={deleted} total={files.Count}");
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"Window snapshot cleanup failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 指定プロフィールの直近の完了した復元で、最終確認済みとして割り当てたウィンドウを返す。
        /// 途中工程の観測結果は、利用者が「選択を閉じる」対象を決める根拠に使わない。
        /// </summary>
        public static IReadOnlyList<WindowSnapshotEntryRecord> LoadLatestCompletedEntries(string profileName)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(AppPaths.WindowSnapshotDirectory, "window_snapshot_*.json")
                             .Select(path => new FileInfo(path))
                             .OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    var document = JsonSerializer.Deserialize<WindowSnapshotDocument>(File.ReadAllText(file.FullName), JsonOptions);
                    if (document == null || !document.ReproductionCompleted ||
                        !string.Equals(document.ProfileName, profileName, StringComparison.Ordinal))
                        continue;

                    return document.Entries
                        .Where(entry => entry.Stage == "completion_confirmed" &&
                                        entry.Decision == "completion_confirmed" &&
                                        entry.ProfileEntryIndex >= 0 &&
                                        !string.IsNullOrWhiteSpace(entry.DecisionHwnd))
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"Close completion report read failed profile={profileName}: {ex.Message}");
            }

            return Array.Empty<WindowSnapshotEntryRecord>();
        }

        public void MarkReproductionCompleted()
        {
            _document.ReproductionCompleted = true;
            _document.CapturedAt = DateTime.Now;
            Save();
        }

        public void RecordEntry(WindowSnapshotEntryRecord entry)
        {
            _document.Entries.Add(entry);
            _document.CapturedAt = DateTime.Now;
            Save();
        }

        public void RecordOverview(WindowSnapshotOverviewRecord overview)
        {
            _document.Overviews.Add(overview);
            _document.CapturedAt = DateTime.Now;
            Save();
        }

        // 記録の書き込みに失敗しても再現実行は止めない（AGENTS.md 第11章）。毎回全体を書き直すため、
        // 次に書き込めた時点で抜けは埋まる（2026-09-28実機：ファイルが一時的に他プロセスに開かれ、
        // 上書きが拒否された例外で再現実行全体が中断していた）。
        private void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.WindowSnapshotDirectory);
                var temporaryPath = _path + ".new";
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_document, JsonOptions));
                File.Move(temporaryPath, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"Window snapshot record write failed path={_path}: {ex.Message}");
            }
        }
    }
}
