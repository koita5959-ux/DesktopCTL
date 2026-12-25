namespace DesktopCTL;

/// <summary>
/// 管理者指定起動のあと最初に出る「テストの準備」（2026-12-26利用者合意）。システムログ記録と調査用の許可をまとめる。
/// 画面の記録や許可範囲の作業から記録に残せるよう、いちばん前に置く。記録の開始は自動にしない。
/// </summary>
public partial class MainForm
{
    private Control BuildTestPage()
    {
        var page = NewPage("テストの準備");
        AddRow(page, Note("テストのときだけ使います。ふだんは何もせず、左の「画面の記録」へ進んでください。\n" +
                          "テストのときは、先に「開始」を押してから進むと、このあとの操作が記録に残ります。", gray: false));
        AddSystemLogRows(page);
        AddInvestigationRows(page);
        return page;
    }

    private void AddInvestigationRows(TableLayoutPanel page)
    {
        var policy = AdminPolicy.Load();
        bool isFixed = policy?.StartupFixed == true;

        AddRow(page, Heading("調査用の許可（テストの間だけ使います。制限が緩みます）"));
        // 固定する前は選んだことを覚えておき、固定と一緒に当てる。固定中は押したときに切り替える。
        var chkInvestigate = new CheckBox
        {
            Text = "固定中も、コマンドの画面・PowerShell・Git を使えるようにする",
            AutoSize = true,
            Checked = isFixed ? policy!.InvestigationMode : InvestigationChoice.IsOn,
            AutoCheck = false,
            Margin = new Padding(0, 0, 0, 8)
        };
        AddRow(page, chkInvestigate);
        var lblBusy = Note(string.Empty, gray: false);
        lblBusy.ForeColor = Color.FromArgb(0xC0, 0x40, 0x00);
        lblBusy.Visible = false;
        AddRow(page, lblBusy);
        AddRow(page, Note("※効くのは、起動の固定をしている間だけです。固定する前に選んだときは、「固定する」を押したときに一緒に入ります。" +
                          "固定中は、押したときに切り替わります。固定を解除するとオフに戻ります。"));

        void SetBusy(string? message)
        {
            bool busy = message != null;
            chkInvestigate.Enabled = !busy;
            _nav.Enabled = !busy;
            UseWaitCursor = busy;
            lblBusy.Text = message ?? string.Empty;
            lblBusy.Visible = busy;
            lblBusy.Refresh();
        }

        chkInvestigate.Click += async (_, _) =>
        {
            if (isFixed)
            {
                await SetInvestigationAsync(!policy!.InvestigationMode, SetBusy);
                return;
            }
            try
            {
                InvestigationChoice.Set(!chkInvestigate.Checked);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("MainForm: 調査用の許可の選択を保存できなかった", ex);
                MessageBox.Show(this, $"調査用の許可の選択を保存できませんでした。\n{ex.Message}", Program.DisplayName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            chkInvestigate.Checked = InvestigationChoice.IsOn;
        };
    }
}

/// <summary>
/// 固定する前に選んだ「調査用の許可」。固定するまでの間（PCの再起動をまたいでも）覚えておくだけで、これだけでは何も緩まない。
/// 利用者も書き換えられる data に置くため、固定の画面と固定前の確認文に必ず出し、管理者が見て決める。
/// </summary>
internal static class InvestigationChoice
{
    private static string FilePath => Path.Combine(AppPaths.DataDirectory, "investigation_choice.txt");

    /// <summary>このアカウントで選んであるか。読めなければ選んでいないものとする（緩めない側）。</summary>
    public static bool IsOn
    {
        get
        {
            try
            {
                return File.Exists(FilePath) &&
                    string.Equals(File.ReadAllText(FilePath).Trim(), AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("InvestigationChoice: 読めなかった", ex);
                return false;
            }
        }
    }

    public static void Set(bool on)
    {
        if (on)
            File.WriteAllText(FilePath, AccountRole.CurrentAccountName);
        else
            File.Delete(FilePath);
        ExecutionLogger.Info($"InvestigationChoice: 固定する前の選択 on={on}");
    }

    /// <summary>固定に使い終わった選択を消す（次の固定へ持ち越さない）。</summary>
    public static void Clear()
    {
        try
        {
            File.Delete(FilePath);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InvestigationChoice: 消せなかった", ex);
        }
    }
}
