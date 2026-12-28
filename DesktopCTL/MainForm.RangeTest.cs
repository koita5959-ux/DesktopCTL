using Level = DesktopCTL.ProhibitionJudge.Level;

namespace DesktopCTL;

/// <summary>
/// 「範囲を効かせて起動テスト」（docs/企画_仕事の範囲/設計企画書.md 3章）。固定する前に、仕事の範囲だけを本当に効かせ、
/// 記録した画面を開きなおして、先の起動テストと1件ずつ比べる。「試しを終える」まで効かせておき、ふだんの操作を試してもらう。
/// アプリの許可の制限（AppLocker）はかけない。途中で終わったときは、次に開いたときに外す（OfferEndRangeTrialAsync）。
/// </summary>
public partial class MainForm
{
    private const string RangeTestPurpose = "範囲を効かせて起動テスト";
    private bool _offeringEnd;

    /// <summary>試しで効くものがあるか（アプリの「使えない」は、固定したときだけ効く）。</summary>
    internal static bool CanTestRange(AdminPolicy policy) =>
        policy.RangeSavedAt != null && (policy.HasPlaceRows || !policy.Range.CanSeeOtherSites || !policy.Range.CanDownload || !policy.Range.CanUseUsb);

    private async Task RunRangeTestAsync()
    {
        if (_isBusy || StopWhileRestoring()) return;
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        var baseline = LaunchTestRecord.LoadFor(record);
        if (policy == null || record == null || baseline is not { Entries.Count: > 0 } || policy.StartupFixed || !CanTestRange(policy)) return;
        if (!string.Equals(DesignatedAccount.Read(), AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "範囲を試せるのは、インストール時に指定した、固定する予定のアカウントだけです。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (MessageBox.Show(this,
                "保存した「仕事の範囲」を本当に効かせて、記録した画面を開きなおします。\n\n" +
                "・開いているウィンドウをすべて閉じます。保存の確認が出たら、内容を確かめて答えてください。\n" +
                "・開きなおしたあと、「試しを終える」を押すまで範囲が効いています。ふだんの操作を試してください。\n" +
                "・固定はしません。終えると、範囲は外れます。\n\n始めますか？",
                Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        _isBusy = true;
        _content.Enabled = _nav.Enabled = false;
        ExecutionLogger.Info($"{RangeTestPurpose}: 開始 entries={record.Entries.Count} rangeSavedAt={policy.RangeSavedAt:yyyy-MM-dd HH:mm:ss}");
        string? message = null;
        var icon = MessageBoxIcon.Information;
        bool applied = false;
        try
        {
            var before = OpenWindows();
            var processIds = before.Select(w => w.ProcessId).Distinct().ToList();
            // 先に閉じる。範囲を効かせてからでは、見るだけになった場所のファイルを保存できない。
            if (!await CloseEverythingAsync(RangeTestPurpose, "範囲は効かせていません", "\n\n「キャンセル」でやめると、閉じたウィンドウを記録した画面から開きなおします。"))
            {
                var open = OpenWindows().Select(w => w.Handle).ToHashSet();
                if (before.All(w => open.Contains(w.Handle))) return;
                WindowState = FormWindowState.Minimized;
                await RunRestoreAsync(DateTime.Now);
                message = "途中でやめました。範囲は効かせていません。\n閉じたウィンドウは、記録した画面から開きなおしました。";
                return;
            }
            await WaitForExitAsync(processIds, RangeTestPurpose);

            applied = await SetRangeTrialAsync(true, "範囲を効かせています");
            if (!applied)
            {
                WindowState = FormWindowState.Minimized;
                await RunRestoreAsync(DateTime.Now);
                message = "範囲を効かせられなかったため、試していません。\n閉じたウィンドウは、記録した画面から開きなおしました。";
                icon = MessageBoxIcon.Warning;
                return;
            }
            var active = AdminPolicy.Load()!;

            var startedAt = DateTime.Now;
            WindowState = FormWindowState.Minimized;
            await RunRestoreAsync(startedAt);
            var test = new LaunchTestRecord
            {
                StartedAt = startedAt, TestedAt = DateTime.Now, RecordedAt = record.UpdatedAt, RangeSavedAt = policy.RangeSavedAt,
                Entries = !HasNewReproductionResult(startedAt) ? new() : ReproductionProgressService.LoadLatestResults(RestoreStateStore.SnapshotProfileName)
                    .Select(r => new LaunchTestRecord.EntryResult { Index = r.ProfileEntryIndex, Result = r.Result, Summary = r.Summary }).ToList()
            };
            if (test.Entries.Count > 0) test.Save();
            else ExecutionLogger.Warn($"{RangeTestPurpose}: 再現の結果がない → 結果を残さない");
            var rows = test.Entries.Count > 0 ? CompareRangeTest(record, baseline, test, active.RangeRows) : new();
            foreach (var r in rows)
                ExecutionLogger.Info($"{RangeTestPurpose}: 比べた {r.Name} 範囲なし={r.Before} 範囲あり={r.After} {r.Text}");

            var done = new TaskCompletionSource();
            using (var form = new RangeTrialForm(rows, active.RangeMessages, !active.Range.CanUseUsb, active.Range.DeniedApps.Count > 0) { Font = Font, Icon = Icon })
            {
                form.FormClosed += (_, _) => done.TrySetResult();
                // 本体を後ろに、結果の画面をその手前に出す（2026-12-27利用者の指示）。
                WindowState = FormWindowState.Normal;
                form.Show(this);
                FrontOrder.HoldBriefly(form, RangeTestPurpose);
                await done.Task;
            }
            ExecutionLogger.Info($"{RangeTestPurpose}: 試しを終える sec={(DateTime.Now - startedAt).TotalSeconds:F0}");
            LogBlockedSince(startedAt, RangeTestPurpose);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{RangeTestPurpose}: 失敗", ex);
            message = "範囲を効かせた起動テストを続けられませんでした。\n" + ex.Message;
            icon = MessageBoxIcon.Error;
        }
        finally
        {
            if (!IsDisposed)
            {
                WindowState = FormWindowState.Normal;
                Activate();
                // 効かせかけて失敗したときも含め、印が残っていれば必ず外す。
                if (applied || AdminPolicy.Load()?.RangeTrial == true)
                {
                    bool removed = await SetRangeTrialAsync(false, "範囲を外しています");
                    message = (message == null ? "" : message + "\n\n") + (removed
                        ? "試しを終えました。範囲は外れています。\n\n直すところがなければ、左の「起動の固定」へ進んでください。"
                        : "範囲を外しきれていません。\nDesktopCTL を開きなおすと、もう一度外せます。");
                    if (!removed) icon = MessageBoxIcon.Warning;
                }
                _isBusy = false;
                _content.Enabled = _nav.Enabled = true;
                RefreshPage();
                if (message != null)
                    ShowInFront(message, MessageBoxButtons.OK, icon, RangeTestPurpose);
            }
            else
            {
                _isBusy = false;
            }
        }
    }

    /// <summary>試しの範囲を効かせる・外す。外すときは、印が残っていないことまで確かめる。</summary>
    private async Task<bool> SetRangeTrialAsync(bool on, string title)
    {
        var policy = AdminPolicy.Load();
        if (policy == null) return !on;
        using var notice = new WorkingNotice(title);
        ExplorerRestarter.Stage = on ? RangeStage : "範囲を外しています（ファイルが多いと、数分かかることがあります）";
        notice.Show();
        try
        {
            if (on) policy.ManagedAccount = AccountRole.CurrentAccountName;
            policy.RangeTrial = on;
            policy.RangeOnly = true;
            bool ok = await SavePolicyCoreAsync(policy, RangeTestPurpose + (on ? "（始め）" : "（終わり）"));
            var saved = AdminPolicy.Load();
            ExecutionLogger.Info($"{RangeTestPurpose}: 範囲 {(on ? "効かせた" : "外した")} ok={ok} [{string.Join(" / ", saved?.RangeMessages ?? new())}]");
            return ok && saved?.RangeTrial == on && (on || (WorkRangeFixer.ReadMarks().Count == 0 && UserRangeFixer.ReadMarks().Count == 0));
        }
        finally
        {
            ExplorerRestarter.Stage = null;
        }
    }

    /// <summary>前の試しが途中で終わり、範囲が残っていれば、許可を得て外す。</summary>
    private async Task OfferEndRangeTrialAsync()
    {
        if (_offeringEnd || _isBusy || IsDisposed || AdminPolicy.Load() is not { RangeTrial: true, StartupFixed: false } policy) return;
        if (!_isAdminAccount && !string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)) return;
        _offeringEnd = true;
        try
        {
            ExecutionLogger.Irregular("試しの範囲が残っている", "試しは「試しを終える」で外れている", "残っている", "利用者に知らせて外す");
            if (MessageBox.Show(this, "「範囲を効かせて起動テスト」が途中で終わったため、試しの範囲が残っています。\n\n" +
                    "外すには、管理者の許可が要ります。今、外しますか？\n（外すまで、画面の記録や起動の固定は始められません）",
                    Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
                return;
            _isBusy = true;
            bool removed;
            try { removed = await SetRangeTrialAsync(false, "範囲を外しています"); }
            finally { _isBusy = false; }
            MessageBox.Show(this, removed ? "試しの範囲を外しました。" : "外しきれていません。もう一度 DesktopCTL を開いて、やりなおしてください。",
                Program.DisplayName, MessageBoxButtons.OK, removed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            if (_currentPage >= 0) RefreshPage();
        }
        finally
        {
            _offeringEnd = false;
        }
    }

    /// <summary>比べた結果の1行。Blocked＝範囲のために開けなくなったもの。</summary>
    private sealed record RangeResult(string Name, string Before, string After, string Text, Color Color, bool Blocked);

    internal static int CountRangeBlocked(Profile record, LaunchTestRecord? baseline, LaunchTestRecord test, List<AdminPolicy.Prohibition> rows) =>
        CompareRangeTest(record, baseline, test, rows).Count(r => r.Blocked);

    /// <summary>先の起動テストと比べ、範囲なしでは開いて、範囲ありで開かなかったものだけを「範囲のため」とする。</summary>
    private static List<RangeResult> CompareRangeTest(Profile record, LaunchTestRecord? baseline, LaunchTestRecord test, List<AdminPolicy.Prohibition> rows)
    {
        static int Rank(string? result) => result switch { ReproductionFinalResults.Normal => 2, ReproductionFinalResults.Attention => 1, _ => 0 };
        var list = new List<RangeResult>();
        for (int i = 0; i < record.Entries.Count; i++)
        {
            var entry = record.Entries[i];
            string? before = baseline?.Entries.FirstOrDefault(e => e.Index == i)?.Result, after = test.Entries.FirstOrDefault(e => e.Index == i)?.Result;
            string app = string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ProcessName : entry.ApplicationName;
            bool blocked = Rank(after) < Rank(before);
            var (text, color) = blocked
                    ? ("範囲のために開けません。" + (RecordConsistency.Site(entry) != null ? "「見てよいサイト」を確かめてください" : "「仕事で使う場所」を確かめてください"), ForbidColor)
                : Rank(after) == 2
                    ? RecordConsistency.LevelOf(entry, rows) == Level.ReadOnly ? ("見るだけで開いた", ReadOnlyColor) : (string.Empty, UndecidedColor)
                : (Rank(before) == 0 ? "範囲とは関係ありません（もともと開いていません）" : "範囲とは関係ありません（範囲なしでも同じ結果です）", UndecidedColor);
            list.Add(new RangeResult($"{RecordConsistency.ScreenName(entry)}（{app}）", DescribeTestResult(before), DescribeTestResult(after), text, color, blocked));
        }
        return list;
    }

    /// <summary>試している間の画面。ほかの窓を操作できるよう、小さくもできる。閉じると試しが終わる。</summary>
    private sealed class RangeTrialForm : Form
    {
        public RangeTrialForm(List<RangeResult> rows, List<string> messages, bool usb, bool denied)
        {
            Text = Program.DisplayName + " - " + RangeTestPurpose;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(960, 520);
            MinimumSize = new Size(700, 400);
            var notice = NoticeLabel();
            notice.Text = "今、範囲が効いています。ふだんの仕事の操作を試してください。\n" +
                          "保存・印刷・ファイルを開くなど、いつもの操作ができるかを確かめ、終わったら「試しを終える」を押します。";
            notice.Visible = true;
            var list = new ListView { View = View.Details, FullRowSelect = true, Margin = new Padding(0, 0, 0, 8) };
            list.Columns.Add("記録した画面", 300);
            list.Columns.Add("範囲なし", 110);
            list.Columns.Add("範囲あり", 110);
            list.Columns.Add("分かったこと", 380);
            static Color ResultColor(string text) => text.StartsWith('○') ? UsableColor : text.StartsWith('△') ? ReadOnlyColor : ForbidColor;
            foreach (var r in rows)
            {
                var item = new ListViewItem(r.Name) { UseItemStyleForSubItems = false };
                item.SubItems.Add(r.Before).ForeColor = ResultColor(r.Before);
                item.SubItems.Add(r.After).ForeColor = ResultColor(r.After);
                item.SubItems.Add(r.Text).ForeColor = r.Color;
                list.Items.Add(item);
            }
            if (rows.Count == 0)
                list.Items.Add("開きなおす処理が最後まで終わらなかったため、比べられませんでした。");
            var trouble = messages.Where(m => m.StartsWith('×') || m.StartsWith("※")).ToList();
            var notes = new List<string>(trouble);
            if (denied) notes.Add("※アプリの「使えない」は、このテストでは効きません。固定したあとに効きます。");
            if (usb && !trouble.Any(t => t.Contains("USB"))) notes.Add("※USBメモリーなどは、PCを再起動してから効くため、このテストでは確かめられません。");
            var note = Note(string.Join("\n", notes));
            note.MaximumSize = new Size(900, 0);
            var btnEnd = PageButton("試しを終える", 150);
            btnEnd.Click += (_, _) => Close();
            SubPage(this, (notice, false), (Heading("記録した画面（範囲なしのテストと比べた結果）"), false), (list, true), (note, false), (ButtonRow(btnEnd), false));
        }
    }
}
