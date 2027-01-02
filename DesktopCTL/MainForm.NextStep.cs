namespace DesktopCTL;

/// <summary>
/// 「次にすること」（2027-01-02利用者の決定）。どの画面でも同じ場所に、今の状況で次に行うことを1つだけ出す。
/// 「画面の記録 → 起動テスト」は必須で、そのあとは、起動テストで読んだPCの状況から、要る画面だけを案内する。
/// 案内するだけで、左のメニューからはいつでも自由に開ける。薄青のボタン（Guide）も、ここで決めたものに合わせる。
/// </summary>
public partial class MainForm
{
    /// <summary>判断に使うもの。</summary>
    internal sealed record Situation(AdminPolicy? Policy, Profile? Record, LaunchTestRecord? Test, string? Risk, int NewStartup, int NewNotices, DateTime? FixedAt, DateTime BootedAt, string Share, int Undecided = 0, bool Leftover = false);

    /// <summary>次にすること。Button は薄青にするボタン。CanFix は、決めなければそのまま固定してよいとき。</summary>
    internal sealed record Step(string Text, string Page = "", string Button = "", bool CanFix = false);

    private const string RecordButton = "今の画面を記録する", SaveButton = "保存", FitButton = "記録に合わせる", FixButton = "固定する", RestartButton = "再起動(確認)", ReleaseButton = "解除する", NoticesButton = "お知らせから直す", DecideButton = "順に決める", TrialButton = "試しを始める";

    /// <summary>今の「次にすること」。画面を作る前に決めておく。</summary>
    private Step? _next;

    private bool IsNext(string page, string button) => _next != null && _next.Page == page && _next.Button == button;

    private Situation ReadSituation(AdminPolicy? policy, Profile? record)
    {
        string account = AccountRole.CurrentAccountName;
        var atSignIn = SignInItems.ReadAll().Where(i => !i.Task);
        return new(policy, record, LaunchTestRecord.LoadFor(record), SignInItems.Risk(SignInItems.Stopped(atSignIn, policy), record), _newStartup, _newNotices,
            PcState.Load(account)?.FixedAt, DateTime.Now.AddMilliseconds(-Environment.TickCount64), SharedFolderFixer.ShareName(account),
            CountUndecided(policy, record), AdminPolicy.HasLeftover(AdminPolicy.LoadActive()));
    }

    /// <summary>最後の試しで見つかって、まだ決めていないものの数。「閉じる」を押したあとは数えない。</summary>
    private int CountUndecided(AdminPolicy? policy, Profile? record)
    {
        if (policy == null || !SetupProgress.CanFixHere(policy)) return 0;
        var trials = TrialsHere();
        if (trials.LastOrDefault(t => !t.FromNotices && t.EndedAt != null) is not { } latest || _tryClosed == latest.StartedAt) return 0;
        var items = FixItem.FromTrial(latest, policy, record);
        FixItem.ApplyAnswers(items, trials);
        return items.Count(i => i.Decided == null && !i.Auto);
    }

    /// <summary>次にすること。範囲だけを試している間は、その画面の案内にまかせるため null。</summary>
    internal static Step? NextStep(Situation s)
    {
        var (policy, record, test) = (s.Policy, s.Record, s.Test);
        if (policy?.RangeTrial == true) return null;
        bool isFixed = SetupProgress.IsFixedHere(policy);
        if (s.Leftover) return new("前の制限がまだ残っています。「起動の固定」で「解除する」を押してください。", "起動の固定", ReleaseButton);
        if (record == null) return new("「画面の記録」で、起動時に出したい画面を記録してください。何も開かない状態も記録できます。", SetupProgress.Record, RecordButton);
        if (test is not { Done: true }) return new("「画面の記録」で「起動テスト」を押してください。" + (isFixed ? "" : "済むまで、固定できません。"), SetupProgress.Record, LaunchTestPurpose);

        // 起動テストのあとに「アプリの許可」を保存していれば、結果を見たうえで先へ進んだものと見る。
        bool movedOn = policy?.Apps.Count > 0 && policy.AppsSavedAt > test.TestedAt;
        if (!movedOn && test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal) < record.Entries.Count)
            return new("記録どおりに開かないものがあります。画面を整えて、記録しなおしてください。問題なければ「アプリの許可」へ進んでください。", SetupProgress.Record, RecordButton);
        if (!movedOn && s.Risk != null)
            return new($"仕事のファイルを「{s.Share}」へ置いて、画面を記録しなおしてください。", SetupProgress.Record, RecordButton);
        // 固定中は、起きていることを先に。固定する前（困って解除したときも）は、許可と範囲を合わせてから、固定の前に確かめる。
        Step? trouble = s.Undecided > 0 ? new($"「試して直す」で、試しで見つかった {s.Undecided} 件を決めてください。", TryFixTitle, DecideButton)
            : s.NewNotices > 0 ? new($"「試して直す」で、新しいお知らせ {s.NewNotices} 件を確かめてください。", TryFixTitle, NoticesButton) : null;
        if (isFixed && trouble != null) return trouble;
        if (s.NewStartup > 0) return new($"「スタートアップ」で、新しく増えた {s.NewStartup} 件を確かめて、「保存」を押してください。", StartupTitle, SaveButton);
        if (SetupProgress.NeedsReview(policy, record, StartupTitle)) return new("「スタートアップ」を見直して、「保存」を押してください。", StartupTitle, SaveButton);
        if (policy == null || policy.Apps.Count == 0) return new("「アプリの許可」で、使ってよいアプリを決めて保存してください。", SetupProgress.Apps, SaveButton);
        if (SetupProgress.NeedsReview(policy, record, SetupProgress.Apps) || RecordConsistency.NotAllowed(policy, record).Any())
            return new("「アプリの許可」を見直して、保存してください。", SetupProgress.Apps, SaveButton);
        if (DescribeRangeConflicts(policy, record) != null)
            return new("「仕事の範囲」が記録と合いません。「記録に合わせる」を押してください。", SetupProgress.Range, FitButton);
        if (SetupProgress.NeedsReview(policy, record, SetupProgress.Range))
            return new("「仕事の範囲」を見直して、保存してください。", SetupProgress.Range, SaveButton);
        if (isFixed)
            return s.FixedAt > s.BootedAt ? new("「起動の固定」で「再起動(確認)」を押し、記録したとおりに起動するかを確かめてください。", "起動の固定", RestartButton)
                : new("固定中です。ふだんの操作を確かめるときは、「試して直す」で「試しを始める」を押してください。", TryFixTitle, TrialButton);
        if (trouble != null) return trouble;
        return policy.RangeSavedAt == null
            ? new("「仕事の範囲」で作業する場所を決めてください。決めないときは「起動の固定」へ進んでください。", SetupProgress.Range, SaveButton, CanFix: true)
            : new("「起動の固定」で「固定する」を押してください。", "起動の固定", FixButton, CanFix: true);
    }

    private void UpdateNextStep(AdminPolicy? policy, Profile? record)
    {
        bool others = AdminPolicy.WhyBlocked(AccountRole.CurrentAccountName, AdminPolicy.LoadActive()) != null;
        _next = others ? null : NextStep(ReadSituation(policy, record));
        string? text = _next?.Text;
        string shown = text == null ? string.Empty : "次にすること：" + text;
        if (_lblNext.Text != shown) ExecutionLogger.Info($"MainForm: {(shown.Length > 0 ? shown : "次にすること：（出さない）")}");
        _lblNext.Text = shown;
        _lblNext.Visible = text != null;
    }

    /// <summary>保存したあとの知らせに付ける、次にすること。</summary>
    private string NextNote()
    {
        UpdateReviewMarks();
        return _next == null ? string.Empty : "\n\n次にすること：\n" + _next.Text;
    }

    /// <summary>起動テストの終わりに知らせる文。読んだPCの状況から、次にすることまでを1つにつなげる。</summary>
    private string DescribeLaunchTest(Profile record, LaunchTestRecord test, bool stateRead)
    {
        var policy = AdminPolicy.Load();
        int all = record.Entries.Count, normal = test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal);
        _newStartup = CountNewStartup(policy);
        var s = ReadSituation(policy, record);
        string state = stateRead ? "PCの状況も確かめました。" : "PCの状況は読み取れませんでした。もう一度「起動テスト」を行うと、読みなおします。";
        string head = all == 0 ? "何も開かない状態を確かめました。" + state
            : normal == all ? $"{all} 件すべて、記録したとおりに開きました。{state}"
            : $"{all} 件のうち {normal} 件が、記録したとおりに開きました。\n残りは、一覧の「起動テスト」の欄で確かめてください。{state}";
        if (s.Risk != null) head += "\n\n" + s.Risk;
        else if (SignInItems.Read().Where(i => !KeepsRunning(policy ?? new AdminPolicy(), record, i.Program)).ToList() is { Count: > 0 } stops)
        {
            var letters = StartupCheck.NetworkDrives();
            var names = stops.Select(i => SignInItems.DrivesOf(i, letters) is { Count: > 0 } drives ? $"{i.Label}：{string.Join("・", drives)} ドライブをつなぐ" : i.Label).Distinct().ToList();
            head += $"\n\n起動のときに動くもののうち、{stops.Count} 件は固定すると止まります（{string.Join("、", names.Take(3))}{(names.Count > 3 ? " など" : "")}）。" +
                    (all > 0 ? "記録した画面との関わりは、見つかりませんでした。" : "");
        }
        ExecutionLogger.Info($"{LaunchTestPurpose}: 知らせ 関わり={(s.Risk != null ? "あり" : "なし")} 状況={stateRead}");
        return head + (NextStep(s) is { } next ? "\n\n次にすること：\n" + next.Text : string.Empty);
    }
}
