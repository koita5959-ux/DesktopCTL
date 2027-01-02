namespace DesktopCTL;

/// <summary>
/// 「今どこまで済んだか」の1か所（docs/企画_試して直す/設計企画書.md 6-1）。固定する前の確認・左のメニューの印・
/// 「起動テストがまだ」の知らせ・「試して直す」の入口が、同じものを見る。
/// </summary>
internal static class SetupProgress
{
    public const string Record = "画面の記録", LaunchTest = "起動テスト", Apps = "アプリの許可", Range = "仕事の範囲",
        RangeTest = "範囲を効かせた起動テスト", SignIn = "自動で動くもの", Fix = "固定", Trial = "試し";

    public enum State { Done, Yet, Review, Wrong, NotNeeded, Notice }

    /// <summary>確認の1行。Warn＝固定する前に、足りないと知らせるもの。Optional＝まだでも、色を付けて急がせないもの。</summary>
    public sealed record Check(string Name, State State, string Text, bool Warn = false, bool Optional = false)
    {
        public string Word => State switch
        {
            State.Done => "済み", State.Yet => "まだ", State.Review => "見直していません", State.Wrong => "記録と合いません", State.Notice => "お知らせ", _ => "―"
        };
    }

    /// <summary>保存したあとに画面を記録しなおしていて、見直しが要るか。</summary>
    public static bool NeedsReview(AdminPolicy? policy, Profile? record, string title) => title switch
    {
        Apps => policy?.Apps.Count > 0 && record?.UpdatedAt > (policy.AppsSavedAt ?? policy.UpdatedAt),
        Range => policy?.RangeSavedAt != null && record?.UpdatedAt > policy.RangeSavedAt,
        "スタートアップ" => policy?.Startup?.ByHand == true && record?.UpdatedAt > policy.Startup.SavedAt,
        _ => false
    };

    public static bool LaunchTestDone(Profile? record) => LaunchTestRecord.LoadFor(record) is { Done: true };

    /// <summary>このアカウントで固定中か（「試しを始める」が使える条件）。</summary>
    public static bool IsFixedHere(AdminPolicy? policy) =>
        policy?.StartupFixed == true && string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 「試して直す」で決めて保存できるか。固定を解除したあとも、残っているお知らせと前の結果から直せる
    /// （2026-12-29利用者合意。困って解除したときこそ直したい）。範囲だけを試している間は、終えてから。
    /// </summary>
    public static bool CanFixHere(AdminPolicy? policy) =>
        IsFixedHere(policy) || policy is { StartupFixed: false, RangeTrial: false } && string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);

    /// <summary>固定する前に見るもの（画面の「固定する前の確認」）。</summary>
    public static List<Check> BeforeFixing(AdminPolicy? policy, Profile? record)
    {
        var list = new List<Check>();
        list.Add(record == null ? new(Record, State.Yet, "先に「画面の記録」で記録してください")
            : new(Record, State.Done, $"{record.UpdatedAt:MM/dd HH:mm}　{(record.Entries.Count > 0 ? $"{record.Entries.Count} 件" : "何も開かない")}"));

        var test = LaunchTestRecord.LoadFor(record);
        if (test is not { Done: true }) list.Add(new(LaunchTest, State.Yet, "今の記録では行っていません（済むまで固定できません）", Warn: true));
        else
        {
            int ok = test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal), all = record!.Entries.Count;
            list.Add(new(LaunchTest, State.Done, all == 0 ? "何も開かないことを確かめました" : ok == all ? $"{all} 件すべて記録どおり" : $"{all} 件のうち {ok} 件が記録どおり"));
        }

        var notAllowed = RecordConsistency.NotAllowed(policy, record).Select(a => a.Name).Distinct().ToList();
        list.Add(policy == null || policy.Apps.Count == 0 ? new(Apps, State.Yet, "先に「アプリの許可」で保存してください", Warn: true)
            : notAllowed.Count > 0 ? new(Apps, State.Wrong, $"記録した画面のアプリを許可していません：{string.Join("、", notAllowed)}", Warn: true)
            : NeedsReview(policy, record, Apps) ? new(Apps, State.Review, "記録のあとに保存していません", Warn: true)
            : new(Apps, State.Done, $"{policy.Apps.Count(a => a.Allowed)} 件を許可"));

        list.Add(policy?.RangeSavedAt == null ? new(Range, State.Yet, "決めていないため、今までどおりです（決めなくても固定できます）", Optional: true)
            : MainForm.DescribeRangeConflicts(policy, record) != null ? new(Range, State.Wrong, "記録した画面のものを、止めるように決めています")
            : NeedsReview(policy, record, Range) ? new(Range, State.Review, "記録のあとに保存していません", Warn: true)
            : new(Range, State.Done, policy.HasRange ? $"{policy.RangeSavedAt:MM/dd HH:mm} に保存" : "止めているものはありません"));

        var rangeTest = LaunchTestRecord.LoadRangeFor(record);
        if (policy == null || record is { Entries.Count: 0 } || !MainForm.CanTestRange(policy)) list.Add(new(RangeTest, State.NotNeeded, "効かせる範囲がないため、要りません"));
        else if (rangeTest == null) list.Add(new(RangeTest, State.Yet, "行わなくても固定できます"));
        else if (rangeTest.RangeSavedAt != policy.RangeSavedAt) list.Add(new(RangeTest, State.Yet, "範囲を変えたあとに行っていません（行わなくても固定できます）"));
        else
        {
            int blocked = MainForm.CountRangeBlocked(record!, test, rangeTest, policy.RangeRows);
            list.Add(blocked == 0 ? new(RangeTest, State.Done, $"{rangeTest.TestedAt:MM/dd HH:mm}　範囲のために開けないものはありません")
                : new(RangeTest, State.Wrong, $"範囲のために開けないものが {blocked} 件あります", Warn: true));
        }
        // 再起動してから気づくのではなく、固定する前に分かるようにする（2027-01-01利用者合意）。許可するかは聞かない。
        var stopped = SignInItems.Stopped(SignInItems.Read(), policy);
        if (MainForm.CountNewStartup(policy) is > 0 and var added)
            list.Add(new("スタートアップ", State.Notice, $"{added} 件が、前に決めたあとに新しく増えています（「スタートアップ」で確かめられます）"));
        if (SignInItems.Risk(stopped, record) != null)
            list.Add(new(SignIn, State.Notice, "固定すると、記録した画面が開けなくなるかもしれません（下の説明）", Warn: true));
        else if (stopped.Count > 0)
            list.Add(new(SignIn, State.Notice, $"{stopped.Count} 件が、固定すると止まります（下の説明。このまま固定できます）"));
        // 判断の材料として知らせるだけ。固定は止めず、権限も変えない（2026-12-28）。
        if (OpenProfiles() is { Count: > 0 } open)
            list.Add(new("ほかの人のフォルダー", State.Notice, $"{string.Join("、", open)} の中を開けます（固定では止まりません）"));
        return list;
    }

    /// <summary>
    /// 今のアカウントが開ける、ほかの人の個人フォルダー（C:\Users の中）。「仕事の範囲」はここを守らない。
    /// アクセス権の決まりを読むだけで、中は見ない。決まりを読めない所は、ふつうの状態（開けない）なので数えない。
    /// </summary>
    private static List<string> OpenProfiles()
    {
        var open = new List<string>();
        try
        {
            string account = AccountRole.CurrentAccountName;
            if (AccountRole.IsAdministratorAccount()) return open;
            string sid = TaskbarLayoutFixer.ResolveSid(account);
            using var machine = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var profiles = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            foreach (var id in (profiles?.GetSubKeyNames() ?? Array.Empty<string>())
                         .Where(s => s.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !s.Equals(sid, StringComparison.OrdinalIgnoreCase)))
            {
                using var key = profiles!.OpenSubKey(id);
                if (key?.GetValue("ProfileImagePath") is not string path) continue;
                path = Environment.ExpandEnvironmentVariables(path);
                try { FolderAcl.Read(path); }
                catch (System.ComponentModel.Win32Exception) { continue; }
                if (FolderAcl.OriginalRights(path, sid) is { } rights && (rights & FolderAcl.ListOnly) != 0) open.Add(Path.GetFileName(path.TrimEnd('\\')));
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Info($"SetupProgress: ほかの人のフォルダーを調べられない error={ex.Message}");
        }
        if (open.Count > 0) ExecutionLogger.Info($"SetupProgress: ほかの人のフォルダーを開ける [{string.Join(", ", open)}]");
        return open.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>固定してからのこと（固定と、固定中の試し）。</summary>
    public static List<Check> AfterFixing(AdminPolicy? policy, List<TrialRecord> trials)
    {
        var last = trials.LastOrDefault(t => !t.FromNotices && t.EndedAt != null);
        return new()
        {
            IsFixedHere(policy) ? new(Fix, State.Done, "固定中") : new(Fix, State.Yet, "固定してから試します。先に「起動の固定」を済ませてください。"),
            last == null ? new(Trial, State.Yet, "まだ試していません") : new(Trial, State.Done, $"{last.StartedAt:MM/dd HH:mm}")
        };
    }
}
