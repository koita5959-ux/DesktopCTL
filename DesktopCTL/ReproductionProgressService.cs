using System.Text.Json;

namespace DesktopCTL
{
    internal sealed class ReproductionProgressDocument
    {
        public int SchemaVersion { get; set; } = 15;
        public string ExecutionId { get; set; } = string.Empty;
        public string ProfileName { get; set; } = string.Empty;
        public DateTime StartedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? PreflightCompletedAt { get; set; }
        public string PreflightState { get; set; } = "pending";
        public int PreflightDuplicateGroupCount { get; set; }
        public int PreflightDuplicateEntryCount { get; set; }
        public DateTime? Step1CompletedAt { get; set; }
        public DateTime? Step2CompletedAt { get; set; }
        public DateTime? Step3CompletedAt { get; set; }
        public DateTime? Step4CompletedAt { get; set; }
        public DateTime? Step5CompletedAt { get; set; }
        public string ExecutionState { get; set; } = "running";
        // 実行がどう終わっても（正常終了・失敗・中止・異常終了）一度だけ書き込む終了記録。
        public DateTime? FinalizedAt { get; set; }
        public string? EndReason { get; set; }
        // ステップ5の確認結果としての完了状態。ステップ6（終了処理）の間は実行状態を
        // "step6_running" にするため、完了状態はここへ分けて持ち、終了時に戻す。
        public string? CompletionState { get; set; }
        // Step1の内訳表示用（1=再利用検索中、2=起動中、3=起動後の休止中、
        // 4=全ウインドウ取得中、5=内部管理データ更新中、6=Step2開始前の完了待機中）。
        // 実行中ダイアログの表示専用で、Step2PassNumberと同じ考え方。
        public int Step1PhaseNumber { get; set; }
        public int Step1ConfirmedCount { get; set; }
        public int Step1PendingTotalCount { get; set; }
        // 1.1と1.4の画面の読み取り中に、何件目の窓を調べているかの表示用。
        // 記録の確認件数（上の2項目）とは数える対象が違うため分けて持つ。
        public int Step1ScanCompleted { get; set; }
        public int Step1ScanTotal { get; set; }
        public string? Step1ScanMessage { get; set; }
        // 起動直後の実測時間から一度だけ確定し、以降のStep1待ち時間へ使い回す
        // 基準値（2026-09-10）。実行中ダイアログの表示専用で、確定後は値を保持し続ける。
        public int Step1MeasuredWaitMs { get; set; }
        // 算出済みの静止待ち時間を実際に消化している間だけ表示する残り時間。
        public bool Step1StabilityWaitActive { get; set; }
        public int Step1StabilityWaitRemainingMs { get; set; }
        // Step2開始前の完了待機（Phase 6）専用の経過表示。ミリ秒の値であり、
        // Step1ConfirmedCount/Step1PendingTotalCount（件数）とは意味が異なるため
        // 別のフィールドに分ける（2026-09-09指摘：件数の項目に時間を混在させない）。
        public int Step1CompletionWaitElapsedMs { get; set; }
        public int Step1CompletionWaitTotalMs { get; set; }
        public int Step2PassNumber { get; set; }
        // Step4の小区分（4.1～4.3）を実行中ダイアログへ表示するための番号。
        public int Step4PhaseNumber { get; set; }
        public int Step2UnassignedCount { get; set; }
        public int Step2AssignedNotPlacedCount { get; set; }
        public int Step2PlacedCount { get; set; }
        public int Step2RequiredCount { get; set; }
        public int Step2AssignedCount { get; set; }
        public int Step2ValidUniqueHandleCount { get; set; }
        public int Step2ContentConfirmedCount { get; set; }
        public int Step2ReadyForHandoffCount { get; set; }
        public int Step2RetryRequiredCount { get; set; }
        public int Step2CarriedOverCount { get; set; }
        public int Step2BlockedCount { get; set; }
        public int Step3ReceivedCount { get; set; }
        public int Step3ReadyForChangeCount { get; set; }
        public int Step3RejectedCount { get; set; }
        public int Step3EligibleCount { get; set; }
        public int Step3NotRequiredCount { get; set; }
        public int Step3CompletedCount { get; set; }
        public int Step3ReturnToStep2Count { get; set; }
        public int Step3CarriedOverCount { get; set; }
        public int Step3FailedCount { get; set; }
        public int Step3TabInspectionCount { get; set; }
        public int Step3TabNoStructureCount { get; set; }
        public int Step3TabSingleCount { get; set; }
        public int Step3TabExtraCount { get; set; }
        public int Step3TabInspectionFailedCount { get; set; }
        public List<ReproductionProgressEntry> Entries { get; set; } = new();
    }

    internal sealed class ReproductionProgressEntry
    {
        public int RecordNumber { get; set; }
        /// <summary>プロフィール内での記録位置。編集画面が行と結果を対応付けるために使う。</summary>
        public int ProfileEntryIndex { get; set; } = -1;
        public int? RecordedZOrder { get; set; }
        public string ProcessName { get; set; } = string.Empty;
        public string ProcessPath { get; set; } = string.Empty;
        public string LaunchKind { get; set; } = string.Empty;
        public string? BrowserProfileDirectory { get; set; }
        public string? BrowserAccountName { get; set; }
        public string? BrowserLoginState { get; set; }
        public string[] Targets { get; set; } = Array.Empty<string>();
        public string RecordedWindowTitle { get; set; } = string.Empty;
        public string PreflightState { get; set; } = "pending";
        public DateTime? PreflightUpdatedAt { get; set; }
        public string? PreflightReasonCode { get; set; }
        public string? PreflightSummary { get; set; }
        public string Step1State { get; set; } = "pending";
        public DateTime? Step1UpdatedAt { get; set; }
        public string? CommandFile { get; set; }
        public string? CommandArguments { get; set; }
        public long? ReusedWindowHandle { get; set; }
        public string? FailureReason { get; set; }
        public string ConfirmationState { get; set; } = "not_checked";
        public long? AssignedWindowHandle { get; set; }
        public string? AssignmentSource { get; set; }
        public string DisplayMode { get; set; } = string.Empty;
        public string? DisplayGroupId { get; set; }
        public bool IsDisplayGroupRepresentative { get; set; }
        public string? MatchedTabName { get; set; }
        public DateTime? AssignedAt { get; set; }
        public DateTime? LastIdentityCheckAt { get; set; }
        public string? LastIdentityCheckStage { get; set; }
        public bool? LastIdentityCheckPassed { get; set; }
        public string? LastIdentityCheckReason { get; set; }
        public string Step2State { get; set; } = "pending";
        public DateTime? Step2UpdatedAt { get; set; }
        public int Step2ObservationCount { get; set; }
        public int? Step2LastPassNumber { get; set; }
        public long? Step2WindowHandle { get; set; }
        public string? Step2WindowTitle { get; set; }
        public int? PlacementX { get; set; }
        public int? PlacementY { get; set; }
        public int? PlacementWidth { get; set; }
        public int? PlacementHeight { get; set; }
        public string? PlacementWindowState { get; set; }
        public bool? PlacementCommandAccepted { get; set; }
        public string? Step2Reason { get; set; }
        public string Step2IdentityState { get; set; } = "not_checked";
        public string Step2ContentState { get; set; } = "not_checked";
        public string Step2PlacementState { get; set; } = "pending";
        public DateTime? Step2CompletedAt { get; set; }
        public string Step2HandoffState { get; set; } = "not_ready";
        public string? Step2HandoffReason { get; set; }
        public string? NextStep { get; set; }
        public string? NextAction { get; set; }
        public string TabConsolidationState { get; set; } = "not_checked";
        public int? InitialTabCount { get; set; }
        public int? ClosedTabCount { get; set; }
        public int? FinalTabCount { get; set; }
        public string? TabConsolidationReason { get; set; }
        public string Step3State { get; set; } = "pending";
        public DateTime? Step3UpdatedAt { get; set; }
        public long? Step3WindowHandle { get; set; }
        public string? Step3WindowTitle { get; set; }
        public bool? Step3ContentConfirmed { get; set; }
        public bool? Step3TabsConfirmed { get; set; }
        public bool? Step3PlacementConfirmed { get; set; }
        public int? Step3ActualX { get; set; }
        public int? Step3ActualY { get; set; }
        public int? Step3ActualWidth { get; set; }
        public int? Step3ActualHeight { get; set; }
        public string? Step3ActualWindowState { get; set; }
        public string? Step3Reason { get; set; }
        public string? Step3OperationType { get; set; }
        public int Step3OperationAttemptCount { get; set; }
        public DateTime? Step3OperationStartedAt { get; set; }
        public DateTime? Step3OperationCompletedAt { get; set; }
        public string? Step3TerminalReasonCode { get; set; }
        public int Step3HandleRecoveryAttemptCount { get; set; }
        public long? Step3HandleRecoveryPreviousHandle { get; set; }
        public string Step4State { get; set; } = "pending";
        public DateTime? Step4UpdatedAt { get; set; }
        public string? CarryoverSourceStep { get; set; }
        public string? CarryoverDestinationStep { get; set; }
        public string? CarryoverCategory { get; set; }
        public string? CarryoverReasonCode { get; set; }
        public string? CarryoverSummary { get; set; }
        public string UserActionState { get; set; } = "not_required";
        public string? UserActionReason { get; set; }
        public string? UserActionInstruction { get; set; }
        public string Step5State { get; set; } = "pending";
        public DateTime? Step5UpdatedAt { get; set; }
        // 起動命令を送る直前に、同じ実行ファイル名のプロセスが1つも動いていなかったか。
        // アプリ自身の「前回の続きから開く」復元は、未起動から開いたときだけ起こる。
        public bool LaunchedWithoutRunningProcess { get; set; }
        // 再現自体は完了しているが、利用者へ知らせる事柄（アプリ自身が前回のタブを
        // 復元した等）。最終確認を通っていても、最終結果を「注意」にする。
        public string? NoticeSummary { get; set; }
        // 記録時からタブでまとまっていた対象が、記録どおり同じウィンドウのタブへ
        // 戻った場合。独立したウィンドウは持たないが記録どおりなので、正常とする。
        public bool TabMergedAsRecorded { get; set; }
        // 実行終了時に一度だけ確定する最終結果。工程ごとの状態は後工程の手当てで
        // 正常完了へ戻り得るため、途中で一度引っかかったかではなく、終了時点の
        // 状態だけで決める。normal / attention / failed。
        public string FinalResult { get; set; } = ReproductionFinalResults.Unknown;
        public string? FinalResultSummary { get; set; }
    }

    /// <summary>実行終了時に確定する項目ごとの最終結果。</summary>
    internal static class ReproductionFinalResults
    {
        public const string Unknown = "unknown";
        public const string Normal = "normal";
        public const string Attention = "attention";
        public const string Failed = "failed";
    }

    /// <summary>編集画面が「前回の再生結果」として読む、項目ごとの最終結果1件分。</summary>
    internal sealed record ReproductionEntryResult(
        int ProfileEntryIndex,
        string ProcessName,
        string Result,
        string? Summary);

    internal sealed class ReproductionProgressService
    {
        // 実行中オーバーレイの表示は同一プロセス内から直接この値を参照する
        // （2026-09-13：進行状況のディスク保存を排除したため）。
        public static ReproductionProgressService? Current { get; private set; }

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        private readonly ReproductionProgressDocument _document;
        private readonly Dictionary<ProfileEntry, ReproductionProgressEntry> _entries;
        private readonly string _path;

        private ReproductionProgressService(
            ReproductionProgressDocument document,
            Dictionary<ProfileEntry, ReproductionProgressEntry> entries,
            string path)
        {
            _document = document;
            _entries = entries;
            _path = path;
        }

        /// <summary>新しい実行を始める前に、前回実行分の表示が一瞬残らないようにする。</summary>
        public static void ResetCurrent() => Current = null;

        public static ReproductionProgressService Begin(Profile profile, IReadOnlyList<ProfileEntry> activeEntries)
        {
            var now = DateTime.Now;
            var document = new ReproductionProgressDocument
            {
                ExecutionId = $"{now:yyyyMMdd_HHmmss_fff}_{Environment.ProcessId}",
                ProfileName = profile.ProfileName,
                StartedAt = now,
                UpdatedAt = now
            };
            var entries = new Dictionary<ProfileEntry, ReproductionProgressEntry>();

            for (var index = 0; index < activeEntries.Count; index++)
            {
                var source = activeEntries[index];
                var progress = new ReproductionProgressEntry
                {
                    RecordNumber = index + 1,
                    ProfileEntryIndex = profile.Entries.IndexOf(source),
                    RecordedZOrder = source.ZOrder,
                    ProcessName = source.ProcessName,
                    ProcessPath = source.ProcessPath,
                    LaunchKind = source.LaunchKind,
                    BrowserProfileDirectory = source.ChromeProfileDirectory,
                    BrowserAccountName = source.ChromeProfileName,
                    BrowserLoginState = source.ChromeLoginState,
                    Targets = GetTargets(source),
                    RecordedWindowTitle = source.CapturedWindowTitle ?? string.Empty
                };
                document.Entries.Add(progress);
                entries[source] = progress;
            }

            var service = new ReproductionProgressService(
                document, entries, AppPaths.ReproductionProgressPath(document.ExecutionId));
            Current = service;
            service.Persist("execution_started");
            return service;
        }

        public void CompletePreflight(
            IReadOnlyList<IReadOnlyList<ProfileEntry>> duplicateGroups)
        {
            var now = DateTime.Now;
            var groupByEntry = new Dictionary<ProfileEntry, IReadOnlyList<ProfileEntry>>();
            foreach (var group in duplicateGroups)
            {
                foreach (var entry in group)
                    groupByEntry[entry] = group;
            }

            foreach (var pair in _entries)
            {
                var entry = pair.Key;
                var progress = pair.Value;
                progress.PreflightUpdatedAt = now;

                if (groupByEntry.TryGetValue(entry, out var group))
                {
                    var zOrders = string.Join(", ", group.Select(item =>
                        item.ZOrder.HasValue ? $"Z{item.ZOrder}" : "Z未設定"));
                    progress.PreflightState = "passed_duplicate_target_group";
                    progress.PreflightReasonCode = "equivalent_duplicate_target_group";
                    progress.PreflightSummary =
                        $"同じアプリ・ブラウザープロファイル・対象の有効記録{group.Count}件を、別々のウィンドウへ一対一に割り当てます（{zOrders}）。";
                }
                else
                {
                    progress.PreflightState = "passed";
                    progress.PreflightReasonCode = null;
                    progress.PreflightSummary = null;
                }
            }

            _document.PreflightCompletedAt = now;
            _document.PreflightState = duplicateGroups.Count > 0
                ? "passed_with_duplicate_target_groups"
                : "passed";
            _document.PreflightDuplicateGroupCount = duplicateGroups.Count;
            _document.PreflightDuplicateEntryCount = groupByEntry.Count;
            _document.UpdatedAt = now;
            Save();
            PersistCheckpoint("preflight_completed");
        }

        public void RecordReused(ProfileEntry entry, IntPtr windowHandle)
        {
            Update(entry, progress =>
            {
                progress.Step1State = "existing_window_reused";
                progress.ReusedWindowHandle = windowHandle.ToInt64();
            });
        }

        /// <summary>
        /// 起動命令（Process.Start等）を実行する直前に、これから何をするかを先に記録する。
        /// 起動そのものや直後の待ちで止まった場合でも、内部管理データに最後に試みた
        /// 内容が残るようにするため、結果を待たずここで一度保存する。
        /// </summary>
        public void RecordCommandAttempting(ProfileEntry entry, string commandFile, string commandArguments)
        {
            Update(entry, progress =>
            {
                progress.Step1State = "open_command_attempting";
                progress.CommandFile = commandFile;
                progress.CommandArguments = commandArguments;
            });
        }

        public void RecordCommandSent(ProfileEntry entry, string commandFile, string commandArguments)
        {
            Update(entry, progress =>
            {
                progress.Step1State = "open_command_sent";
                progress.CommandFile = commandFile;
                progress.CommandArguments = commandArguments;
            });
        }

        public void RecordCommandFailed(ProfileEntry entry, string reason)
        {
            Update(entry, progress =>
            {
                progress.Step1State = "open_command_failed";
                progress.FailureReason = reason;
            });
        }

        /// <summary>実行中ダイアログのStep1内訳表示用（1=起動中、2=ウインドウ確認中、3=完了待機中）。</summary>
        public void SetStep1Phase(int phaseNumber)
        {
            _document.Step1PhaseNumber = phaseNumber;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        /// <summary>実行中ダイアログのStep1インジケータ表示用（確認済み件数／対象件数）。</summary>
        public void SetStep1ConfirmationProgress(int confirmedCount, int pendingTotalCount)
        {
            _document.Step1ConfirmedCount = confirmedCount;
            _document.Step1PendingTotalCount = pendingTotalCount;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        /// <summary>実行中ダイアログのStep1画面読み取り表示用（調べた窓の数／全体と、読み取り中の内容）。</summary>
        public void SetStep1ScanProgress(int completed, int total, string? message)
        {
            _document.Step1ScanCompleted = completed;
            _document.Step1ScanTotal = total;
            _document.Step1ScanMessage = message;
        }

        /// <summary>実行中オーバーレイの表示用に、Step1画面読み取りの進み具合を読み取る。</summary>
        public (int Completed, int Total, string? Message) GetStep1ScanSnapshot()
        {
            return (_document.Step1ScanCompleted, _document.Step1ScanTotal, _document.Step1ScanMessage);
        }

        /// <summary>実行中ダイアログのStep1完了待機（Phase 6）インジケータ表示用（経過ms／合計ms）。</summary>
        public void SetStep1CompletionWaitProgress(int elapsedMs, int totalMs)
        {
            _document.Step1CompletionWaitElapsedMs = elapsedMs;
            _document.Step1CompletionWaitTotalMs = totalMs;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        /// <summary>実行中ダイアログの表示用（起動直後の実測から確定したStep1待ち時間の基準値）。</summary>
        public void SetStep1MeasuredWait(TimeSpan measuredWait)
        {
            _document.Step1MeasuredWaitMs = (int)measuredWait.TotalMilliseconds;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        public void SetStep1StabilityWaitRemaining(TimeSpan remaining)
        {
            _document.Step1StabilityWaitActive = true;
            _document.Step1StabilityWaitRemainingMs = Math.Max(0, (int)Math.Ceiling(remaining.TotalMilliseconds));
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        public void ClearStep1StabilityWaitRemaining()
        {
            _document.Step1StabilityWaitActive = false;
            _document.Step1StabilityWaitRemainingMs = 0;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        public void RecordWindowAssigned(ProfileEntry entry, IntPtr windowHandle, string source)
        {
            Update(entry, progress =>
            {
                progress.AssignedWindowHandle = windowHandle.ToInt64();
                progress.AssignmentSource = source;
                progress.AssignedAt = DateTime.Now;
                progress.Step2IdentityState = "not_checked";
                progress.Step2ContentState = "not_checked";
                progress.Step2HandoffState = "not_ready";
                progress.Step2HandoffReason = null;
                progress.NextStep = "step2";
                progress.NextAction = "identity_and_content_check";
            });
        }

        /// <summary>
        /// Step3実行中に、確認済みの割り当てウィンドウを同一エントリの範囲内で別ハンドルへ
        /// 差し替える（例: 重複タブ解消のための閉じて開き直し）。RecordWindowAssignedと異なり
        /// Step2の確認状態はリセットしない。Step2は既にこのエントリで完了済みという前提。
        /// </summary>
        public void RecordWindowHandleReplaced(ProfileEntry entry, IntPtr newWindowHandle, string reason)
        {
            Update(entry, progress =>
            {
                progress.AssignedWindowHandle = newWindowHandle.ToInt64();
                progress.AssignmentSource = reason;
                progress.AssignedAt = DateTime.Now;
            });
        }

        /// <summary>
        /// Step3の入口確認で、Step2確定後にIDが入れ替わっていたことを検出した場合に、
        /// Step2と同じ本人確認・内容確認基準で一意に見つかった掴み直し先へ差し替える。
        /// 回数は項目ごとに上限まで記録し、
        /// 上限超過は呼び出し側がcarried_overとして扱う。
        /// </summary>
        public void RecordStep3HandleRecovered(
            ProfileEntry entry, IntPtr previousWindowHandle, IntPtr newWindowHandle, int attemptNumber)
        {
            RecordWindowHandleReplaced(entry, newWindowHandle, "step3_intake_recovery_reacquired");
            Update(entry, progress =>
            {
                progress.Step3HandleRecoveryAttemptCount = attemptNumber;
                progress.Step3HandleRecoveryPreviousHandle = previousWindowHandle.ToInt64();
            });
        }

        public void RecordWindowAssignmentLost(
            ProfileEntry entry, IntPtr previousWindowHandle, string reason, int passNumber)
        {
            UpdateStep2(entry, progress =>
            {
                progress.AssignedWindowHandle = null;
                progress.AssignmentSource = null;
                progress.AssignedAt = null;
                progress.Step2State = "assignment_lost";
                progress.Step2Reason = reason;
                progress.Step2IdentityState = "invalidated";
                progress.Step2ContentState = "not_checked";
                progress.Step2PlacementState = "pending";
                progress.Step2HandoffState = "not_ready";
                progress.Step2HandoffReason = reason;
                progress.NextStep = "step2";
                progress.NextAction = "window_reassignment_required";
                progress.Step2WindowHandle = previousWindowHandle.ToInt64();
                progress.Step2WindowTitle = null;
                progress.Step2ObservationCount++;
                progress.Step2LastPassNumber = passNumber;
                progress.TabConsolidationState = "not_checked";
                progress.InitialTabCount = null;
                progress.ClosedTabCount = null;
                progress.FinalTabCount = null;
                progress.TabConsolidationReason = null;
                progress.PlacementCommandAccepted = null;
                progress.PlacementX = null;
                progress.PlacementY = null;
                progress.PlacementWidth = null;
                progress.PlacementHeight = null;
                progress.PlacementWindowState = null;
            });
        }

        public bool IsStep2PlacementCompleted(ProfileEntry entry)
        {
            return GetEntry(entry).PlacementCommandAccepted == true;
        }

        public bool IsStep2IdentityConfirmed(ProfileEntry entry)
        {
            return GetEntry(entry).Step2IdentityState == "confirmed" &&
                GetEntry(entry).Step2ContentState == "confirmed";
        }

        public bool IsStep2ReadyForHandoff(ProfileEntry entry)
        {
            return GetEntry(entry).Step2HandoffState == "ready_candidate";
        }

        public void RecordStep2HandoffObservation(
            ProfileEntry entry, IntPtr windowHandle, int passNumber)
        {
            UpdateStep2(entry, progress =>
            {
                bool sameHandle = progress.AssignedWindowHandle == windowHandle.ToInt64() &&
                    progress.Step2WindowHandle == windowHandle.ToInt64();
                bool ready = sameHandle;
                progress.Step2IdentityState = sameHandle ? "confirmed" : "mismatch";
                progress.Step2ContentState = sameHandle ? "confirmed" : "not_checked";
                progress.Step2HandoffState = ready ? "ready_candidate" : "not_ready";
                progress.Step2HandoffReason = ready
                    ? "The assigned ID is valid, unique, and satisfies its content requirement at the exit observation."
                    : "The Step 2 exit facts are incomplete.";
                progress.Step2LastPassNumber = passNumber;
                progress.NextStep = ready ? "step3" : "step2";
                progress.NextAction = ready
                    ? "pre_change_inspection"
                    : "complete_step2_facts";
            });
        }

        public void RecordStep2ExitSnapshot(IReadOnlyList<ProfileEntry> requiredEntries)
        {
            var records = requiredEntries.Select(GetEntry).ToList();
            var assignedHandles = records
                .Where(record => record.AssignedWindowHandle.HasValue)
                .Select(record => record.AssignedWindowHandle!.Value)
                .ToList();
            var uniqueHandles = assignedHandles
                .GroupBy(handle => handle)
                .Where(group => group.Count() == 1)
                .Select(group => group.Key)
                .ToHashSet();

            // 同じウインドウへ複数の記録が割り当てられている場合だけ、複数タブの可能性がある
            // 対象としてマークする。他に同じ対象へ向かう記録がなければ、タブ整理そのものが
            // 意味を持たないため対象にしない（2026-09-15指摘：アプリ名での判定ではなく、
            // 割り当て結果が実際に重複しているかどうかで判定する）。
            foreach (var group in requiredEntries
                .Zip(records, (entry, record) => (entry, record))
                .Where(pair => pair.record.AssignedWindowHandle.HasValue)
                .GroupBy(pair => pair.record.AssignedWindowHandle!.Value)
                .Where(group => group.Count() > 1))
            {
                var members = group.ToList();
                for (int i = 0; i < members.Count; i++)
                {
                    RecordDisplayGroup(
                        members[i].entry,
                        new IntPtr(group.Key),
                        representative: i == 0,
                        tabName: string.Empty);
                }
            }

            var now = DateTime.Now;
            _document.Step2RequiredCount = records.Count;
            _document.Step2AssignedCount = assignedHandles.Count;
            _document.Step2ValidUniqueHandleCount = records.Count(record =>
                record.AssignedWindowHandle.HasValue &&
                uniqueHandles.Contains(record.AssignedWindowHandle.Value) &&
                record.Step2IdentityState == "confirmed");
            _document.Step2ContentConfirmedCount = records.Count(record =>
                record.Step2ContentState == "confirmed");
            _document.Step2ReadyForHandoffCount = records.Count(record =>
                record.Step2HandoffState == "ready_candidate");
            _document.Step2RetryRequiredCount = records.Count - _document.Step2ReadyForHandoffCount;
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordDisplayGroup(ProfileEntry entry, IntPtr hWnd, bool representative, string tabName)
        {
            Update(entry, progress =>
            {
                progress.DisplayMode = nameof(ReproductionProgressEntry.DisplayGroupId);
                progress.DisplayGroupId = Convert.ToString(hWnd.ToInt64(), 16);
                progress.IsDisplayGroupRepresentative = representative;
                progress.MatchedTabName = tabName;
            });
        }

        public bool TryGetAssignedWindowHandle(ProfileEntry entry, out IntPtr windowHandle)
        {
            var value = GetEntry(entry).AssignedWindowHandle;
            windowHandle = value.HasValue ? new IntPtr(value.Value) : IntPtr.Zero;
            return windowHandle != IntPtr.Zero;
        }

        public bool IsDisplayGroupMember(ProfileEntry entry) => GetEntry(entry).DisplayGroupId != null;

        public bool IsDisplayGroupRepresentative(ProfileEntry entry) =>
            !IsDisplayGroupMember(entry) || GetEntry(entry).IsDisplayGroupRepresentative;

        public string? GetDisplayGroupId(ProfileEntry entry) => GetEntry(entry).DisplayGroupId;

        /// <summary>
        /// 除外・失敗した対象を最終結果へ引き継ぐ際に使う、記録済みの理由文字列。
        /// </summary>
        public string? GetFailureReason(ProfileEntry entry) => GetEntry(entry).FailureReason;

        public void RecordLaunchedWithoutRunningProcess(ProfileEntry entry)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                return;
            progress.LaunchedWithoutRunningProcess = true;
            _document.UpdatedAt = DateTime.Now;
        }

        public bool WasLaunchedWithoutRunningProcess(ProfileEntry entry) =>
            _entries.TryGetValue(entry, out var progress) && progress.LaunchedWithoutRunningProcess;

        public void RecordNotice(ProfileEntry entry, string summary)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                return;
            progress.NoticeSummary = summary;
            _document.UpdatedAt = DateTime.Now;
        }

        /// <summary>記録どおりに同じウィンドウのタブへ戻ったことを残す。</summary>
        public void RecordTabMergedAsRecorded(ProfileEntry entry)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                return;
            progress.TabMergedAsRecorded = true;
            _document.UpdatedAt = DateTime.Now;
        }

        public string? GetNoticeSummary(ProfileEntry entry) =>
            _entries.TryGetValue(entry, out var progress) ? progress.NoticeSummary : null;

        /// <summary>ステップ5の最終確認（中身・位置・表示状態）を通過したか。</summary>
        public bool IsStep5Confirmed(ProfileEntry entry) =>
            _entries.TryGetValue(entry, out var progress) && progress.Step5State == "confirmed";

        public bool TryGetStep2TabConsolidation(
            ProfileEntry entry, out TabConsolidationResult result)
        {
            var progress = GetEntry(entry);
            if (progress.TabConsolidationState == "not_checked" ||
                !Enum.TryParse(progress.TabConsolidationState, out TabConsolidationState state))
            {
                result = default!;
                return false;
            }

            result = new TabConsolidationResult(
                state,
                progress.InitialTabCount ?? 0,
                progress.ClosedTabCount ?? 0,
                progress.FinalTabCount ?? 0,
                progress.TabConsolidationReason);
            return true;
        }

        public void RecordWindowIdentityCheck(ProfileEntry entry, IntPtr windowHandle,
            string stage, bool passed, string? reason = null)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                throw new InvalidOperationException("再現進行データに対応する記録項目がありません。");
            var now = DateTime.Now;
            progress.LastIdentityCheckAt = now;
            progress.LastIdentityCheckStage = stage;
            progress.LastIdentityCheckPassed = passed;
            progress.LastIdentityCheckReason = reason;
            if (progress.AssignedWindowHandle.HasValue && progress.AssignedWindowHandle.Value != windowHandle.ToInt64())
            {
                progress.LastIdentityCheckPassed = false;
                progress.LastIdentityCheckReason = "The operation requested a different window than the assigned window.";
            }
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordStep2IdentityConfirmed(
            ProfileEntry entry, IntPtr windowHandle, string windowTitle, int passNumber)
        {
            UpdateStep2(entry, progress =>
            {
                progress.Step2State = "identity_confirmed";
                progress.Step2Reason = null;
                progress.Step2WindowHandle = windowHandle.ToInt64();
                progress.Step2WindowTitle = windowTitle;
                progress.Step2IdentityState = "confirmed";
                progress.Step2ContentState = "confirmed";
                progress.Step2ObservationCount++;
                progress.Step2LastPassNumber = passNumber;
            });
        }

        public void CompleteStep1()
        {
            var now = DateTime.Now;
            _document.Step1CompletedAt = now;
            _document.UpdatedAt = now;
            _document.ExecutionState = "step1_completed"; // 実行中ダイアログの表示「2」＝Step2実行中
            Save();
            PersistCheckpoint("step1_completed");
        }

        public void RecordStep2State(
            ProfileEntry entry,
            string state,
            string? reason = null,
            IntPtr? windowHandle = null,
            string? windowTitle = null,
            int? passNumber = null)
        {
            UpdateStep2(entry, progress =>
            {
                progress.Step2State = state;
                progress.Step2Reason = reason;
                progress.Step2WindowHandle = windowHandle?.ToInt64();
                progress.Step2WindowTitle = windowTitle;
                progress.Step2ObservationCount++;
                if (passNumber.HasValue)
                    progress.Step2LastPassNumber = passNumber.Value;
            });
        }

        public void RecordStep2Pass(
            int passNumber,
            int unassignedCount,
            int assignedNotPlacedCount,
            int placedCount)
        {
            var now = DateTime.Now;
            _document.Step2PassNumber = passNumber; // 実行中ダイアログの表示「2.N」のNに対応
            _document.Step2UnassignedCount = unassignedCount;
            _document.Step2AssignedNotPlacedCount = assignedNotPlacedCount;
            _document.Step2PlacedCount = placedCount;
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordStep2PlacementCommand(
            ProfileEntry entry,
            IntPtr windowHandle,
            string windowTitle,
            Rectangle bounds,
            string windowState,
            bool accepted,
            int? passNumber = null)
        {
            UpdateStep2(entry, progress =>
            {
                progress.Step2State = accepted
                    ? "placement_command_sent"
                    : "placement_command_failed";
                progress.Step2PlacementState = accepted ? "completed" : "failed";
                progress.Step2WindowHandle = windowHandle.ToInt64();
                progress.Step2WindowTitle = windowTitle;
                progress.PlacementX = bounds.X;
                progress.PlacementY = bounds.Y;
                progress.PlacementWidth = bounds.Width;
                progress.PlacementHeight = bounds.Height;
                progress.PlacementWindowState = windowState;
                progress.PlacementCommandAccepted = accepted;
                progress.Step2ObservationCount++;
                if (passNumber.HasValue)
                    progress.Step2LastPassNumber = passNumber.Value;
                progress.Step2Reason = accepted
                    ? null
                    : "The placement command could not be accepted.";
            });
        }

        public void RecordStep2Blocked(ProfileEntry entry)
        {
            UpdateStep2(entry, progress =>
            {
                string reasonCode = progress.Step2State;
                string summary = progress.Step2Reason ??
                    "Step 2 made no further progress during a complete pass.";
                progress.Step2State = "blocked";
                progress.Step2CompletedAt = DateTime.Now;
                progress.Step2HandoffState = "blocked_before_step3";
                progress.Step2HandoffReason = summary;
                progress.NextStep = "step2";
                progress.NextAction = "review_step2_result";
                progress.CarryoverSourceStep = null;
                progress.CarryoverDestinationStep = null;
                progress.CarryoverCategory = null;
                progress.CarryoverReasonCode = reasonCode;
                progress.CarryoverSummary = summary;
            });
        }

        /// <summary>
        /// 独立したウィンドウを持てないと分かり、知らせとして扱うと決めた項目を、
        /// 停止の対象から外す。停止数に残ったままだと、他の項目が揃っていても
        /// 次の工程を始められず、実行が黙って終わってしまう。
        /// </summary>
        public void ReleaseStep2Blocked(ProfileEntry entry, string reason)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                return;
            if (progress.Step2State != "blocked")
                return;

            progress.Step2State = "excluded_before_step3";
            progress.Step2HandoffState = "excluded_before_step3";
            progress.Step2HandoffReason = reason;
            progress.NextStep = null;
            progress.NextAction = null;
            if (_document.Step2BlockedCount > 0)
                _document.Step2BlockedCount--;
            _document.UpdatedAt = DateTime.Now;
        }

        public void CompleteStep2(IReadOnlyList<ProfileEntry> requiredEntries)
        {
            var now = DateTime.Now;
            var uniqueHandles = new HashSet<long>();
            int readyCount = 0;
            int blockedCount = 0;
            foreach (var entry in requiredEntries)
            {
                var progress = GetEntry(entry);
                bool blocked = progress.Step2State == "blocked" &&
                    progress.Step2HandoffState == "blocked_before_step3" &&
                    progress.NextStep == "step2" &&
                    progress.NextAction == "review_step2_result";
                if (blocked)
                {
                    blockedCount++;
                    continue;
                }

                bool ready = progress.AssignedWindowHandle.HasValue &&
                    progress.Step2WindowHandle == progress.AssignedWindowHandle &&
                    progress.LastIdentityCheckPassed == true &&
                    progress.Step2IdentityState == "confirmed" &&
                    progress.Step2ContentState == "confirmed" &&
                    progress.Step2HandoffState == "ready_candidate" &&
                    (uniqueHandles.Add(progress.AssignedWindowHandle.Value) || progress.DisplayGroupId != null);
                if (!ready)
                {
                    throw new InvalidOperationException(
                        "Step 2 handoff invariant failed for record " + progress.RecordNumber + ".");
                }

                progress.Step2State = "completed";
                progress.Step2CompletedAt = now;
                progress.Step2HandoffState = "ready_for_step3";
                progress.Step2HandoffReason =
                    "A unique assigned window passed identity and content checking.";
                progress.NextStep = "step3";
                progress.NextAction = "pre_change_inspection";
                readyCount++;
            }
            _document.Step2ReadyForHandoffCount = readyCount;
            _document.Step2RetryRequiredCount = blockedCount;
            _document.Step2CarriedOverCount = 0;
            _document.Step2BlockedCount = blockedCount;
            _document.Step2CompletedAt = now;
            _document.UpdatedAt = now;
            // 実行中ダイアログの表示「3」＝Step3実行中。この直後にTryBeginStep3が
            // "step3_running"へ上書きするため、どちらの値でも表示は「3」のままになる。
            _document.ExecutionState = blockedCount == 0
                ? "step2_completed"
                : "step2_blocked_before_step3";
            Save();
            PersistCheckpoint("step2_completed");
        }

        public bool TryBeginStep3(
            IReadOnlyList<ProfileEntry> requiredEntries,
            out IReadOnlyList<ProfileEntry> eligibleEntries,
            out string? reason)
        {
            var eligible = requiredEntries.Where(entry =>
            {
                var progress = GetEntry(entry);
                bool confirmed = progress.Step2State == "completed" &&
                    progress.Step2HandoffState == "ready_for_step3" &&
                    progress.NextStep == "step3" &&
                    progress.NextAction == "pre_change_inspection" &&
                    progress.AssignedWindowHandle.HasValue;
                return confirmed;
            }).ToList();
            eligibleEntries = eligible;
            _document.Step3EligibleCount = eligible.Count;
            _document.UpdatedAt = DateTime.Now;
            if (_document.Step2BlockedCount > 0)
            {
                reason = $"step2_blocked unresolved={_document.Step2BlockedCount}";
                _document.ExecutionState = "step2_blocked_before_step3";
                Save();
                return false;
            }

            int expectedCount = _document.Step2ReadyForHandoffCount;
            if (eligible.Count != expectedCount)
            {
                reason = $"management_handoff_count_mismatch expected={expectedCount} actual={eligible.Count}";
                _document.ExecutionState = "step3_management_handoff_count_mismatch";
                Save();
                return false;
            }

            reason = null;
            _document.ExecutionState = "step3_running";
            Save();
            return true;
        }

        public void RecordStep3PreChangeInspection(
            ProfileEntry entry,
            string state,
            string? reason,
            IntPtr? windowHandle,
            string? windowTitle,
            bool contentConfirmed,
            Rectangle? actualBounds,
            string? actualWindowState)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step3State = state;
            progress.Step3UpdatedAt = now;
            progress.Step3WindowHandle = windowHandle?.ToInt64();
            progress.Step3WindowTitle = windowTitle;
            progress.Step3ContentConfirmed = contentConfirmed;
            progress.Step3TabsConfirmed = null;
            progress.Step3PlacementConfirmed = null;
            progress.Step3ActualX = actualBounds?.X;
            progress.Step3ActualY = actualBounds?.Y;
            progress.Step3ActualWidth = actualBounds?.Width;
            progress.Step3ActualHeight = actualBounds?.Height;
            progress.Step3ActualWindowState = actualWindowState;
            progress.Step3Reason = reason;
            if (state == "ready_for_change")
            {
                progress.NextStep = "step3";
                progress.NextAction = "change_processing_not_started";
            }
            else
            {
                progress.NextStep = "step2";
                progress.NextAction = "window_reassignment_required";
            }
            _document.UpdatedAt = now;
            Save();
        }

        public void CompleteStep3PreChangeInspection(
            int receivedCount, int readyForChangeCount, int rejectedCount)
        {
            var now = DateTime.Now;
            _document.Step3ReceivedCount = receivedCount;
            _document.Step3ReadyForChangeCount = readyForChangeCount;
            _document.Step3RejectedCount = rejectedCount;
            _document.Step3CompletedAt = now;
            _document.UpdatedAt = now;
            _document.ExecutionState = rejectedCount == 0
                ? "step3_pre_change_inspection_completed"
                : "step3_pre_change_inspection_completed_with_rejections";
            Save();
        }

        public void RecordStep2TabConsolidation(ProfileEntry entry, TabConsolidationResult result)
        {
            UpdateStep2(entry, progress =>
            {
                progress.TabConsolidationState = result.State.ToString();
                progress.InitialTabCount = result.InitialTabCount;
                progress.ClosedTabCount = result.ClosedTabCount;
                progress.FinalTabCount = result.FinalTabCount;
                progress.TabConsolidationReason = result.Reason;
            });
        }

        public void RecordStep3Normalization(
            ProfileEntry entry,
            IntPtr windowHandle,
            string windowTitle,
            TabConsolidationResult? result,
            string state,
            string? reason)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step3State = state;
            progress.Step3UpdatedAt = now;
            progress.Step3WindowHandle = windowHandle.ToInt64();
            progress.Step3WindowTitle = windowTitle;
            progress.Step3ContentConfirmed = true;
            progress.Step3TabsConfirmed = result?.IsSuccessful;
            progress.Step3Reason = reason;
            if (result != null)
            {
                if (progress.Step3OperationAttemptCount != 0)
                    throw new InvalidOperationException(
                        "Step 3 operation was attempted more than once for record " + progress.RecordNumber + ".");
                progress.Step3OperationType = "inspect_and_close_non_target_tabs";
                progress.Step3OperationAttemptCount = 1;
                progress.Step3OperationStartedAt = now;
                progress.Step3OperationCompletedAt = now;
                progress.TabConsolidationState = result.State.ToString();
                progress.InitialTabCount = result.InitialTabCount;
                progress.ClosedTabCount = result.ClosedTabCount;
                progress.FinalTabCount = result.FinalTabCount;
                progress.TabConsolidationReason = result.Reason;
            }
            progress.Step3TerminalReasonCode = state;
            if (state is "completed" or "not_required")
            {
                progress.NextStep = "step4";
                progress.NextAction = "step3_result_review";
            }
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordStep3Carryover(ProfileEntry entry, string category, string reasonCode, string summary)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step3State = "carried_over";
            progress.Step3TerminalReasonCode = reasonCode;
            progress.Step3UpdatedAt = now;
            progress.CarryoverSourceStep = "step3";
            bool requiresUserAction = category == "user_action";
            progress.CarryoverDestinationStep = requiresUserAction ? "final_notification" : "step4";
            progress.CarryoverCategory = category;
            progress.CarryoverReasonCode = reasonCode;
            progress.CarryoverSummary = summary;
            progress.Step4State = "pending";
            progress.NextStep = requiresUserAction ? "final_notification" : "step4";
            progress.NextAction = requiresUserAction ? "notify_user_action_required" : "handle_step3_carryover";
            if (requiresUserAction)
            {
                progress.UserActionState = "required";
                progress.UserActionReason = reasonCode;
                progress.UserActionInstruction = summary;
            }
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordUserActionRecheck(
            ProfileEntry entry,
            string state,
            string? reason,
            IntPtr? windowHandle = null)
        {
            var progress = GetEntry(entry);
            progress.UserActionState = state;
            progress.UserActionReason = reason;
            if (state == "completed")
            {
                progress.UserActionInstruction = null;
                progress.CarryoverDestinationStep = null;
                progress.CarryoverCategory = null;
                progress.CarryoverReasonCode = null;
                progress.CarryoverSummary = null;
                progress.NextStep = "step4";
                progress.NextAction = "step3_result_review";
            }
            if (windowHandle.HasValue)
                progress.Step3WindowHandle = windowHandle.Value.ToInt64();
            progress.Step3UpdatedAt = DateTime.Now;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        public void RecordStep4State(ProfileEntry entry, string state, string? reason)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step4State = state;
            progress.Step4UpdatedAt = now;
            if (reason != null)
                progress.CarryoverSummary = reason;
            _document.UpdatedAt = now;
            Save();
        }

        /// <summary>実行中ダイアログへ表示するStep4の小区分（1～3）を更新する。</summary>
        public void SetStep4Phase(int phaseNumber)
        {
            _document.Step4PhaseNumber = phaseNumber;
            _document.UpdatedAt = DateTime.Now;
            Save();
        }

        public void RecordStep5State(ProfileEntry entry, string state, string? reason)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step5State = state;
            progress.Step5UpdatedAt = now;
            progress.ConfirmationState = state == "confirmed" ? "confirmed" : "not_confirmed";
            if (reason != null)
                progress.Step3Reason = reason;
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordStep3PlacementTest(
            ProfileEntry entry,
            IntPtr windowHandle,
            string windowTitle,
            Rectangle expectedBounds,
            string expectedState,
            bool commandAccepted,
            Rectangle actualBounds,
            string actualState,
            bool placementConfirmed)
        {
            var progress = GetEntry(entry);
            if (progress.Step3OperationAttemptCount != 0)
                throw new InvalidOperationException(
                    "Step 3 placement was attempted more than once for record " + progress.RecordNumber + ".");

            var now = DateTime.Now;
            progress.Step3State = placementConfirmed
                ? "placement_confirmed"
                : "placement_not_confirmed";
            progress.Step3UpdatedAt = now;
            progress.Step3WindowHandle = windowHandle.ToInt64();
            progress.Step3WindowTitle = windowTitle;
            progress.Step3ContentConfirmed = true;
            progress.Step3TabsConfirmed = null;
            progress.Step3PlacementConfirmed = placementConfirmed;
            progress.PlacementX = expectedBounds.X;
            progress.PlacementY = expectedBounds.Y;
            progress.PlacementWidth = expectedBounds.Width;
            progress.PlacementHeight = expectedBounds.Height;
            progress.PlacementWindowState = expectedState;
            progress.PlacementCommandAccepted = commandAccepted;
            progress.Step3ActualX = actualBounds.X;
            progress.Step3ActualY = actualBounds.Y;
            progress.Step3ActualWidth = actualBounds.Width;
            progress.Step3ActualHeight = actualBounds.Height;
            progress.Step3ActualWindowState = actualState;
            progress.Step3Reason = placementConfirmed
                ? null
                : "The window did not match the saved placement immediately after the single command.";
            progress.Step3OperationType = "apply_saved_placement";
            progress.Step3OperationAttemptCount = 1;
            progress.Step3OperationStartedAt = now;
            progress.Step3OperationCompletedAt = now;
            progress.Step3TerminalReasonCode = progress.Step3State;
            progress.ConfirmationState = placementConfirmed ? "confirmed" : "not_confirmed";
            progress.NextStep = "step3";
            progress.NextAction = placementConfirmed
                ? "tab_normalization_not_started"
                : "review_placement_result";
            _document.UpdatedAt = now;
            Save();
        }

        public void RecordStep3PlacementNotRequired(
            ProfileEntry entry, IntPtr windowHandle, string windowTitle,
            Rectangle actualBounds, string actualState)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            progress.Step3State = "placement_not_required";
            progress.Step3UpdatedAt = now;
            progress.Step3WindowHandle = windowHandle.ToInt64();
            progress.Step3WindowTitle = windowTitle;
            progress.Step3ContentConfirmed = true;
            progress.Step3TabsConfirmed = null;
            progress.Step3PlacementConfirmed = true;
            progress.Step3ActualX = actualBounds.X;
            progress.Step3ActualY = actualBounds.Y;
            progress.Step3ActualWidth = actualBounds.Width;
            progress.Step3ActualHeight = actualBounds.Height;
            progress.Step3ActualWindowState = actualState;
            progress.Step3Reason = "Placement is managed by the display-group representative.";
            progress.Step3TerminalReasonCode = "placement_not_required";
            progress.ConfirmationState = "confirmed";
            progress.NextStep = "step3";
            progress.NextAction = "tab_normalization_not_started";
            _document.UpdatedAt = now;
            Save();
        }

        public void CompleteStep3PlacementTest(
            int receivedCount,
            int readyCount,
            int confirmedCount,
            int notRequiredCount,
            int rejectedCount,
            int failedCount)
        {
            if (readyCount != confirmedCount + notRequiredCount + failedCount ||
                receivedCount != readyCount + rejectedCount)
            {
                throw new InvalidOperationException(
                    $"Step 3 placement test invariant failed received={receivedCount} ready={readyCount} " +
                    $"confirmed={confirmedCount} notRequired={notRequiredCount} " +
                    $"rejected={rejectedCount} failed={failedCount}.");
            }

            var now = DateTime.Now;
            _document.Step3ReceivedCount = receivedCount;
            _document.Step3ReadyForChangeCount = readyCount;
            _document.Step3CompletedCount = confirmedCount;
            _document.Step3NotRequiredCount = notRequiredCount;
            _document.Step3RejectedCount = rejectedCount;
            _document.Step3FailedCount = failedCount;
            _document.Step3CompletedAt = now;
            _document.UpdatedAt = now;
            _document.ExecutionState = failedCount > 0
                ? "step3_placement_test_completed_with_failures"
                : rejectedCount > 0
                    ? "step3_placement_test_completed_with_rejections"
                    : "step3_placement_test_completed";
            Save();
        }

        public void RecordStep3TabInspection(
            ProfileEntry entry,
            IReadOnlyList<string> tabNames,
            bool inspectionSucceeded,
            string? failureReason = null)
        {
            var progress = GetEntry(entry);
            var now = DateTime.Now;
            int tabCount = tabNames.Count;
            progress.Step3UpdatedAt = now;
            progress.Step3TabsConfirmed = inspectionSucceeded;
            progress.TabConsolidationState = !inspectionSucceeded
                ? "inspection_failed"
                : tabCount == 0
                    ? "inspection_no_tab_structure"
                    : tabCount == 1
                        ? "inspection_single_tab"
                        : "inspection_extra_tabs";
            progress.InitialTabCount = tabCount;
            progress.ClosedTabCount = 0;
            progress.FinalTabCount = tabCount;
            progress.TabConsolidationReason = !inspectionSucceeded
                ? failureReason
                : tabCount == 0
                    ? "No document-tab structure was observed."
                    : "Observed tabs: " + string.Join(" | ", tabNames);
            progress.NextStep = "step3";
            progress.NextAction = !inspectionSucceeded
                ? "review_tab_inspection_failure"
                : tabCount <= 1
                    ? "tab_normalization_not_required"
                    : "tab_normalization_not_started";
            _document.UpdatedAt = now;
            Save();
        }

        public void CompleteStep3TabInspection(
            int receivedCount,
            int inspectedCount,
            int noStructureCount,
            int singleCount,
            int extraCount,
            int failedCount)
        {
            if (receivedCount != inspectedCount + failedCount ||
                inspectedCount != noStructureCount + singleCount + extraCount)
            {
                throw new InvalidOperationException(
                    $"Step 3 tab inspection invariant failed received={receivedCount} " +
                    $"inspected={inspectedCount} noStructure={noStructureCount} " +
                    $"single={singleCount} extra={extraCount} failed={failedCount}.");
            }

            var now = DateTime.Now;
            _document.Step3TabInspectionCount = inspectedCount;
            _document.Step3TabNoStructureCount = noStructureCount;
            _document.Step3TabSingleCount = singleCount;
            _document.Step3TabExtraCount = extraCount;
            _document.Step3TabInspectionFailedCount = failedCount;
            _document.Step3CompletedAt = now;
            _document.UpdatedAt = now;
            _document.ExecutionState = failedCount == 0
                ? "step3_tab_inspection_completed"
                : "step3_tab_inspection_completed_with_failures";
            Save();
        }

        public void RecordStep3State(
            ProfileEntry entry,
            string state,
            string? reason,
            IntPtr? windowHandle,
            string? windowTitle,
            bool? contentConfirmed,
            bool? tabsConfirmed,
            bool? placementConfirmed,
            Rectangle? actualBounds,
            string? actualWindowState)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                throw new InvalidOperationException("再現進行データに対応する記録項目がありません。");

            var now = DateTime.Now;
            progress.Step3State = state;
            progress.Step3UpdatedAt = now;
            progress.Step3WindowHandle = windowHandle?.ToInt64();
            progress.Step3WindowTitle = windowTitle;
            progress.Step3ContentConfirmed = contentConfirmed;
            progress.Step3TabsConfirmed = tabsConfirmed;
            progress.Step3PlacementConfirmed = placementConfirmed;
            progress.Step3ActualX = actualBounds?.X;
            progress.Step3ActualY = actualBounds?.Y;
            progress.Step3ActualWidth = actualBounds?.Width;
            progress.Step3ActualHeight = actualBounds?.Height;
            progress.Step3ActualWindowState = actualWindowState;
            progress.Step3Reason = reason;
            progress.ConfirmationState = state == "confirmed" ? "confirmed" : "not_confirmed";
            _document.UpdatedAt = now;
            Save();
        }

        public void CompleteStep3(bool allConfirmed)
        {
            var now = DateTime.Now;
            _document.Step3CompletedAt = now;
            _document.UpdatedAt = now;
            // 実行中ダイアログの表示「4」＝Step4実行中への切り替わり
            _document.ExecutionState = allConfirmed ? "step3_completed" : "step3_carried_over";
            Save();
            PersistCheckpoint("step3_completed");
        }

        public void CompleteStep3Evaluation(IReadOnlyList<ProfileEntry> eligibleEntries)
        {
            var states = eligibleEntries.Select(entry => GetEntry(entry).Step3State).ToList();
            _document.Step3ReceivedCount = eligibleEntries.Count;
            _document.Step3NotRequiredCount = states.Count(state => state == "not_required");
            _document.Step3CompletedCount = states.Count(state => state == "completed");
            _document.Step3ReturnToStep2Count = states.Count(state => state == "return_to_step2");
            _document.Step3CarriedOverCount = states.Count(state => state == "carried_over");
            _document.Step3FailedCount = states.Count(state => state == "failed");
            _document.Step3ReadyForChangeCount =
                _document.Step3NotRequiredCount + _document.Step3CompletedCount;
            _document.Step3RejectedCount = _document.Step3ReturnToStep2Count;
            int terminalCount = _document.Step3NotRequiredCount + _document.Step3CompletedCount +
                _document.Step3ReturnToStep2Count + _document.Step3CarriedOverCount +
                _document.Step3FailedCount;
            if (terminalCount != _document.Step3ReceivedCount)
                throw new InvalidOperationException(
                    $"Step 3 exit invariant failed received={_document.Step3ReceivedCount} terminal={terminalCount}.");

            var now = DateTime.Now;
            _document.Step3CompletedAt = now;
            _document.UpdatedAt = now;
            // 実行中ダイアログの表示「4」＝Step4実行中への切り替わり（"step3_completed"で
            // 始まる値はすべて表示側の前方一致で「4」に変換される）
            _document.ExecutionState = _document.Step3FailedCount > 0
                ? "step3_completed_with_failures"
                : _document.Step3ReturnToStep2Count > 0
                    ? "step3_completed_with_step2_returns"
                    : _document.Step3CarriedOverCount > 0
                        ? "step3_completed_with_carryovers"
                        : "step3_completed";
            Save();
        }

        public void CompleteStep4()
        {
            var now = DateTime.Now;
            _document.Step4CompletedAt = now;
            _document.UpdatedAt = now;
            _document.ExecutionState = "step4_completed"; // 実行中ダイアログの表示「5」＝Step5（最終確認）実行中
            Save();
            PersistCheckpoint("step4_completed");
        }

        public void CompleteStep5(bool allConfirmed)
        {
            var now = DateTime.Now;
            _document.Step5CompletedAt = now;
            _document.UpdatedAt = now;
            _document.CompletionState = allConfirmed ? "completed" : "completed_with_unresolved_items";
            // 実行中ダイアログの表示「6」＝Step6（結果の記録と最後の案内）実行中
            _document.ExecutionState = "step6_running";
            Save();
            PersistCheckpoint("step5_completed");
        }

        /// <summary>実行中オーバーレイの表示用に、現在の実行状態と各Stepの表示内訳を読み取る。</summary>
        public (string? ExecutionState, int Step1PhaseNumber, int Step1ConfirmedCount, int Step1PendingTotalCount, int Step1CompletionWaitElapsedMs, int Step1CompletionWaitTotalMs, int Step1MeasuredWaitMs, bool Step1StabilityWaitActive, int Step1StabilityWaitRemainingMs, int Step2PassNumber, int Step4PhaseNumber) GetExecutionSnapshot()
        {
            return (
                _document.ExecutionState,
                _document.Step1PhaseNumber,
                _document.Step1ConfirmedCount,
                _document.Step1PendingTotalCount,
                _document.Step1CompletionWaitElapsedMs,
                _document.Step1CompletionWaitTotalMs,
                _document.Step1MeasuredWaitMs,
                _document.Step1StabilityWaitActive,
                _document.Step1StabilityWaitRemainingMs,
                _document.Step2PassNumber,
                _document.Step4PhaseNumber);
        }

        public void MarkCancelled()
        {
            _document.ExecutionState = "cancelled";
            _document.UpdatedAt = DateTime.Now;
            PersistCheckpoint("cancel_requested");
        }

        private void Update(ProfileEntry entry, Action<ReproductionProgressEntry> update)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                throw new InvalidOperationException("再現進行データに対応する記録項目がありません。");

            update(progress);
            progress.Step1UpdatedAt = DateTime.Now;
            _document.UpdatedAt = progress.Step1UpdatedAt.Value;
            Save();
        }

        private ReproductionProgressEntry GetEntry(ProfileEntry entry)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                throw new InvalidOperationException("再現進行データに対応する記録項目がありません。");
            return progress;
        }

        private void UpdateStep2(ProfileEntry entry, Action<ReproductionProgressEntry> update)
        {
            if (!_entries.TryGetValue(entry, out var progress))
                throw new InvalidOperationException("再現進行データに対応する記録項目がありません。");

            update(progress);
            progress.Step2UpdatedAt = DateTime.Now;
            _document.UpdatedAt = progress.Step2UpdatedAt.Value;
            Save();
        }

        // 実行中の細かい更新はプロセス内のメモリだけで保持し、ディスクへは書き出さない
        // （2026-09-13：0.5秒間隔の書き込みが実行中オーバーレイの読み取りと衝突し、
        // 再現実行全体を中断させていた）。ファイルへ残すのは工程の区切りと実行終了時
        // だけとし、書き込み自体も失敗しても実行を止めない（Persist）。
        private void Save()
        {
        }

        /// <summary>
        /// 内部管理ファイルへ現在の記録を書き出す。表示や実行の本体ではないため、
        /// 書き込みに失敗しても再現処理は止めず、記録に残すだけにする。
        /// </summary>
        private void Persist(string reason)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.ReproductionProgressDirectory);
                var temporaryPath = _path + ".new";
                File.WriteAllText(temporaryPath, JsonSerializer.Serialize(_document, JsonOptions));
                File.Move(temporaryPath, _path, overwrite: true);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Reproduction progress record write failed reason={reason} path={_path}: {ex.Message}");
            }
        }

        /// <summary>工程の区切りで内部管理ファイルへ書き出す。</summary>
        private void PersistCheckpoint(string stage) => Persist(stage);

        /// <summary>
        /// 実行がどう終わっても（正常終了・失敗・中止・異常終了）一度だけ呼び、
        /// 項目ごとの最終結果を確定して内部管理ファイルへ書き切る。
        /// </summary>
        public void FinalizeExecution(string endReason, bool cancelled)
        {
            var now = DateTime.Now;
            if (cancelled)
                _document.ExecutionState = "cancelled";
            else if (_document.CompletionState != null)
                _document.ExecutionState = _document.CompletionState;
            else if (_document.Step5CompletedAt == null && _document.ExecutionState == "running")
                _document.ExecutionState = "ended_before_final_check";

            _document.EndReason = endReason;
            _document.FinalizedAt = now;
            _document.UpdatedAt = now;

            int normal = 0, attention = 0, failed = 0;
            foreach (var progress in _document.Entries)
            {
                ApplyFinalResult(progress, cancelled);
                if (progress.FinalResult == ReproductionFinalResults.Normal) normal++;
                else if (progress.FinalResult == ReproductionFinalResults.Failed) failed++;
                else attention++;
            }

            ExecutionLogger.Info(
                $"Reproduction final results recorded profile=\"{_document.ProfileName}\" " +
                $"endReason={endReason} cancelled={cancelled} " +
                $"normal={normal} attention={attention} failed={failed}");
            Persist("execution_finalized");
        }

        /// <summary>
        /// 項目ごとの最終結果を、終了時点の状態だけから決める。工程の途中で一度
        /// 引っかかっても、後工程の手当てで最終確認まで通っていれば正常とする。
        /// </summary>
        private static void ApplyFinalResult(ReproductionProgressEntry progress, bool cancelled)
        {
            if (progress.Step5State == "confirmed")
            {
                if (!string.IsNullOrWhiteSpace(progress.NoticeSummary))
                {
                    progress.FinalResult = ReproductionFinalResults.Attention;
                    progress.FinalResultSummary = progress.NoticeSummary;
                    return;
                }
                if (OpenedWithoutFile(progress))
                {
                    progress.FinalResult = ReproductionFinalResults.Attention;
                    progress.FinalResultSummary = "ファイルの場所を記録できていないため、アプリだけが開きました。";
                    return;
                }
                if (AccessDatabaseNotOpened(progress))
                {
                    progress.FinalResult = ReproductionFinalResults.Attention;
                    progress.FinalResultSummary = "データベースがまだ開いていません。Accessの画面にメッセージが出ていないか確認してください。";
                    return;
                }
                progress.FinalResult = ReproductionFinalResults.Normal;
                progress.FinalResultSummary = null;
                return;
            }

            // 記録時からタブでまとまっていた対象が、記録どおり同じウィンドウのタブへ
            // 戻った場合は、独立したウィンドウを持たなくても正常とする。
            if (progress.TabMergedAsRecorded && string.IsNullOrWhiteSpace(progress.FailureReason))
            {
                progress.FinalResult = ReproductionFinalResults.Normal;
                progress.FinalResultSummary = null;
                return;
            }

            // 同じウィンドウのタブとしてまとまった項目のように、独立したウィンドウは
            // 持てないが対象自体は開けている場合は、失敗ではなく知らせとして扱う。
            // 工程の途中では「確認できない」として記録されるため、ここで先に判定する。
            if (!string.IsNullOrWhiteSpace(progress.NoticeSummary))
            {
                progress.FinalResult = ReproductionFinalResults.Attention;
                progress.FinalResultSummary = progress.NoticeSummary;
                return;
            }

            if (!string.IsNullOrWhiteSpace(progress.FailureReason))
            {
                progress.FinalResult = ReproductionFinalResults.Failed;
                progress.FinalResultSummary = progress.FailureReason;
                return;
            }

            if (progress.Step2State == "blocked")
            {
                progress.FinalResult = ReproductionFinalResults.Failed;
                progress.FinalResultSummary = progress.Step2HandoffReason ?? progress.CarryoverSummary
                    ?? "独立した対象ウィンドウを確認できませんでした。";
                return;
            }

            if (cancelled)
            {
                progress.FinalResult = ReproductionFinalResults.Attention;
                progress.FinalResultSummary = "中止したため、最終確認まで進みませんでした。";
                return;
            }

            if (progress.UserActionState == "required")
            {
                progress.FinalResult = ReproductionFinalResults.Attention;
                progress.FinalResultSummary = progress.UserActionInstruction ?? "利用者の操作が必要です。";
                return;
            }

            if (progress.AssignedWindowHandle == null)
            {
                progress.FinalResult = ReproductionFinalResults.Failed;
                progress.FinalResultSummary = progress.CarryoverSummary
                    ?? "対象のウィンドウを確認できませんでした。";
                return;
            }

            progress.FinalResult = ReproductionFinalResults.Attention;
            progress.FinalResultSummary = progress.Step3Reason ?? progress.CarryoverSummary
                ?? "最終確認まで到達しませんでした。";
        }

        /// <summary>
        /// ファイルを開いて使うアプリで、ファイルの場所を記録できておらず、開いた窓の題名も記録と違うもの。
        /// アプリの窓があるだけで「記録どおり」としない（2026-12-29実機：Access がデータベースを開かないまま○になった）。
        /// </summary>
        private static bool OpenedWithoutFile(ReproductionProgressEntry progress)
        {
            if (progress.Targets.Length > 0 ||
                !(MicrosoftOfficeDocumentCapturer.IsSupportedProcess(progress.ProcessName) ||
                  WindowClassifier.IsFileMakerProcess(progress.ProcessName)))
                return false;

            return WindowTitleDiffers(progress);
        }

        /// <summary>
        /// Access で、ファイルの場所は記録できているが、最後の窓の題名が記録と違うもの。
        /// 確認のメッセージで止まり、データベースが開いていない（2026-12-29実機：OK を待つ間に○になった）。
        /// </summary>
        private static bool AccessDatabaseNotOpened(ReproductionProgressEntry progress) =>
            progress.Targets.Length > 0 &&
            progress.ProcessName.Equals("MSACCESS", StringComparison.OrdinalIgnoreCase) &&
            WindowTitleDiffers(progress);

        /// <summary>割り当てた窓の今の題名が、記録した題名と違うか。どちらかが分からないときは違うとしない。</summary>
        private static bool WindowTitleDiffers(ReproductionProgressEntry progress)
        {
            if (progress.RecordedWindowTitle.Length == 0 || progress.AssignedWindowHandle is not { } handle)
                return false;

            var hWnd = new IntPtr(handle);
            var title = new System.Text.StringBuilder(NativeMethods.GetWindowTextLength(hWnd) + 1);
            NativeMethods.GetWindowText(hWnd, title, title.Capacity);
            return title.Length > 0 && !title.ToString().Equals(progress.RecordedWindowTitle, StringComparison.Ordinal);
        }

        /// <summary>
        /// 指定プロフィールの直近の実行記録から、項目ごとの最終結果を読む。
        /// 終了まで書き切った記録だけを使う（途中で終わった記録は結果として扱わない）。
        /// </summary>
        public static IReadOnlyList<ReproductionEntryResult> LoadLatestResults(string profileName)
        {
            return LoadLatestResultsForProfiles(new[] { profileName })
                .TryGetValue(profileName, out var results)
                ? results
                : Array.Empty<ReproductionEntryResult>();
        }

        /// <summary>
        /// 複数プロフィールの直近の実行結果を、記録を新しい順に一度だけ走査して読む
        /// （メイン画面の一覧で全プロフィール分を表示するため）。記録がないプロフィールは
        /// 結果に含めない。
        /// </summary>
        public static Dictionary<string, IReadOnlyList<ReproductionEntryResult>> LoadLatestResultsForProfiles(
            IReadOnlyCollection<string> profileNames)
        {
            var found = new Dictionary<string, IReadOnlyList<ReproductionEntryResult>>(StringComparer.Ordinal);
            var wanted = new HashSet<string>(profileNames, StringComparer.Ordinal);
            try
            {
                if (wanted.Count == 0 || !Directory.Exists(AppPaths.ReproductionProgressDirectory))
                    return found;

                foreach (var file in Directory
                             .EnumerateFiles(AppPaths.ReproductionProgressDirectory, "reproduction_progress_*.json")
                             .Select(path => new FileInfo(path))
                             .OrderByDescending(file => file.LastWriteTimeUtc))
                {
                    ReproductionProgressDocument? document;
                    try
                    {
                        document = JsonSerializer.Deserialize<ReproductionProgressDocument>(
                            File.ReadAllText(file.FullName), JsonOptions);
                    }
                    catch (Exception ex)
                    {
                        ExecutionLogger.Warn(
                            $"Reproduction progress record read failed path={file.FullName}: {ex.Message}");
                        continue;
                    }

                    if (document == null || document.FinalizedAt == null ||
                        !wanted.Contains(document.ProfileName) ||
                        found.ContainsKey(document.ProfileName))
                        continue;

                    found[document.ProfileName] = document.Entries
                        .Where(entry => entry.ProfileEntryIndex >= 0)
                        .Select(entry => new ReproductionEntryResult(
                            entry.ProfileEntryIndex,
                            entry.ProcessName,
                            entry.FinalResult,
                            entry.FinalResultSummary))
                        .ToList();
                    if (found.Count == wanted.Count)
                        break;
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Reproduction progress record scan failed profiles=\"{string.Join(", ", wanted)}\": {ex.Message}");
            }

            return found;
        }

        /// <summary>
        /// 直近の実行結果のうち、注意・失敗だったものを現在のプロフィール項目へ対応付ける。
        /// 記録後にプロフィールが編集され、項目の番号とアプリが食い違うものは使わない。
        /// </summary>
        public static IEnumerable<(ProfileEntry Entry, ReproductionEntryResult Result)> MatchNonNormalResults(
            Profile profile, IReadOnlyList<ReproductionEntryResult> results)
        {
            foreach (var result in results)
            {
                if (result.Result == ReproductionFinalResults.Normal ||
                    result.Result == ReproductionFinalResults.Unknown)
                    continue;
                if (result.ProfileEntryIndex < 0 || result.ProfileEntryIndex >= profile.Entries.Count)
                    continue;

                var entry = profile.Entries[result.ProfileEntryIndex];
                if (!string.Equals(entry.ProcessName, result.ProcessName, StringComparison.OrdinalIgnoreCase))
                    continue;

                yield return (entry, result);
            }
        }

        private static string[] GetTargets(ProfileEntry entry)
        {
            return string.IsNullOrWhiteSpace(entry.FilePath) ? Array.Empty<string>() : [entry.FilePath];
        }
    }
}
