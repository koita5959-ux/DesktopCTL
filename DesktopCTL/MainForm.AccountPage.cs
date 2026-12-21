using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 管理者のアカウントで開いたときの画面「利用アカウント」（2026-12-18利用者合意）。
/// 画面の記録・許可範囲・固定は、利用アカウントでサインインし「管理者指定起動」して行う。
/// 管理者のアカウントでは、固定する予定のアカウント（インストーラーで指定）の状況を見て、
/// 固定の解除と、プロファイルの初期化（Windows の正式な削除。新しいアカウントと同じ状態に戻す）を行う。
/// 運用では、ここを利用アカウントの管理（複数アカウント）へ発展させる。
/// </summary>
public partial class MainForm
{
    private Control BuildAccountPage()
    {
        var page = NewPage("利用アカウント");
        AddRow(page, Note("画面の記録・許可範囲・起動の固定は、利用アカウントでサインインし、" +
                          "DesktopCTL の「管理者指定起動」から行います。" +
                          "管理者のアカウントでは、利用アカウントの状況を見て、固定の解除とプロファイルの初期化を行えます。", gray: false));

        string? designated = DesignatedAccount.Read();
        var policy = AdminPolicy.Load();
        bool isFixed = policy?.StartupFixed == true;
        string? fixedAccount = isFixed ? policy!.ManagedAccount : null;

        if (designated == null)
        {
            AddRow(page, Heading("固定する予定のアカウント：未指定"));
            AddRow(page, Note("インストーラーを実行し、「固定する予定のアカウント」を指定してください。", gray: false));
        }
        else
        {
            bool signedIn = IsSignedIn(designated);
            bool hasProfile = HasProfile(designated);
            AddRow(page, Heading($"固定する予定のアカウント：{designated}"));
            AddRow(page, Note(string.Join("\n", new[]
            {
                "起動の固定：" + (isFixed ? $"固定中（{fixedAccount}）" : "解除中"),
                "サインイン：" + (signedIn ? "サインイン中" : "サインインしていない"),
                "プロファイル：" + (hasProfile ? "あり" : "なし（次のサインインで、新しいアカウントと同じ状態から始まります）"),
                "記録した画面：" + (LoadRecord() is { } record ? $"{record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件" : "なし"),
                "Windowsの制限：" + AppLockerRestriction.ModeLabel(policy)
            }), gray: false));
        }

        // 固定の解除・初期化の間は「処理中」と出し、ボタンを止める。
        var lblBusy = Note(string.Empty, gray: false);
        lblBusy.ForeColor = Color.FromArgb(0xC0, 0x40, 0x00);
        lblBusy.Visible = false;

        var btnRelease = PageButton("固定を解除する", 170);
        btnRelease.Enabled = isFixed;
        var btnInit = PageButton("プロファイルを初期化する", 200);
        btnInit.Enabled = designated != null && !isFixed && HasProfile(designated);

        void SetBusy(string? message)
        {
            bool busy = message != null;
            btnRelease.Enabled = !busy && isFixed;
            btnInit.Enabled = !busy && designated != null && !isFixed && HasProfile(designated);
            UseWaitCursor = busy;
            lblBusy.Text = message ?? string.Empty;
            lblBusy.Visible = busy;
            lblBusy.Refresh();
        }

        btnRelease.Click += async (s, e) =>
        {
            if (MessageBox.Show(this,
                    $"{fixedAccount} の起動の固定を解除します。\n\n" +
                    "自動サインイン・起動するOS・ユーザーの切り替え・サインアウト等の非表示・タスクバーの固定・Windows の制限を外します" +
                    "（タスクバーの見た目は固定したときのまま残ります）。\n\n続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            await SetStartupFixedAsync(false, SetBusy);
        };

        btnInit.Click += async (s, e) =>
        {
            if (designated == null)
                return;
            bool signedIn = IsSignedIn(designated);
            if (MessageBox.Show(this,
                    $"{designated} のプロファイルを初期化します。\n\n" +
                    "Windows の正式な仕組みでプロファイルを削除し、次のサインインで、新しいアカウントと同じ状態から始めます。\n" +
                    "このアカウントのファイル（デスクトップ・ドキュメントなど）、ブラウザーのデータ、設定はすべて消え、元に戻せません" +
                    "（アカウント自体とパスワードは残ります）。\n\n" +
                    (signedIn ? $"{designated} はサインイン中です。続けると、サインアウトさせてから削除します（保存していない作業は失われます）。\n\n" : string.Empty) +
                    "初期化してよろしいですか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            SetBusy("プロファイルを初期化しています。しばらくお待ちください（大きさによっては数分かかります）。");
            (int Code, string Text) result;
            try
            {
                result = await RunElevatedToolAsync(InstallerAccounts.DeleteArgument, designated, "signout");
            }
            finally
            {
                SetBusy(null);
            }
            ExecutionLogger.Info($"AccountPage: プロファイルの初期化 account={designated} exit={result.Code} [{result.Text.Replace("\n", " / ")}]");
            MessageBox.Show(this, result.Text, Program.DisplayName, MessageBoxButtons.OK,
                result.Code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            RefreshPage();
        };

        AddRow(page, ButtonRow(btnRelease, btnInit));
        AddRow(page, lblBusy);
        AddRow(page, Note("※プロファイルの初期化は、固定を解除してから行えます。" +
                          "固定する予定のアカウントを変えるときは、インストーラーを実行してください。"));

        // 共有フォルダーと共有用のアカウント（2026-12-20利用者合意）。
        AddRow(page, Heading("共有"));
        AddRow(page, Note(SharedFolderFixer.Describe(policy), gray: false));
        var btnShared = PageButton("共有用のアカウントを変える", 230);
        btnShared.Enabled = policy != null;
        btnShared.Click += async (s, e) =>
        {
            var input = AskSharedAccount(SharedFolderFixer.AccountNameOf(policy), SharedFolderFixer.PasswordOf(policy));
            if (input == null)
                return;
            SetBusy("共有用のアカウントを変えています。しばらくお待ちください。");
            btnShared.Enabled = false;
            (int Code, string Text) result;
            try
            {
                result = await RunElevatedToolAsync(SharedFolderFixer.ChangeArgument, input.Value.Name, input.Value.Password);
            }
            finally
            {
                SetBusy(null);
            }
            ExecutionLogger.Info($"AccountPage: 共有用のアカウントの変更 name={input.Value.Name} exit={result.Code} [{result.Text.Replace("\n", " / ")}]");
            MessageBox.Show(this, result.Text, Program.DisplayName, MessageBoxButtons.OK,
                result.Code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            RefreshPage();
        };
        AddRow(page, ButtonRow(btnShared));
        AddRow(page, Note("※つなぐ側のパソコンでは、最初の1回だけ「" + Environment.MachineName + "\\共有用のアカウント名」とパスワードを入れ、" +
                          "「資格情報を記憶する」にチェックを入れてもらってください。名前やパスワードを変えたときは、入れ直しが要ります。"));
        return page;
    }

    /// <summary>共有用のアカウントの名前とパスワードを聞く。やめたら null。</summary>
    private (string Name, string Password)? AskSharedAccount(string currentName, string currentPassword)
    {
        using var dialog = new Form
        {
            Text = "共有用のアカウントを変える",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Font = Font,
            Padding = new Padding(12)
        };
        var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
        var txtName = new TextBox { Text = currentName, Width = 220 };
        var txtPassword = new TextBox { Text = currentPassword, Width = 220 };
        layout.Controls.Add(new Label { Text = "名前", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        layout.Controls.Add(txtName, 1, 0);
        layout.Controls.Add(new Label { Text = "パスワード", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 1);
        layout.Controls.Add(txtPassword, 1, 1);
        var lblNote = new Label
        {
            Text = "覚えやすいものにしてください（このパソコンへのサインインには使えません）。",
            AutoSize = true,
            MaximumSize = new Size(360, 0)
        };
        layout.Controls.Add(lblNote, 0, 2);
        layout.SetColumnSpan(lblNote, 2);
        var btnOk = new Button { Text = "変える", DialogResult = DialogResult.OK, AutoSize = true };
        var btnCancel = new Button { Text = "やめる", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.Add(btnCancel);
        buttons.Controls.Add(btnOk);
        layout.Controls.Add(buttons, 0, 3);
        layout.SetColumnSpan(buttons, 2);
        dialog.Controls.Add(layout);
        dialog.AcceptButton = btnOk;
        dialog.CancelButton = btnCancel;

        while (dialog.ShowDialog(this) == DialogResult.OK)
        {
            string name = txtName.Text.Trim();
            string password = txtPassword.Text;
            // 引数で渡すため、" と \ は使えないことにする（引数の区切りを崩さないため）。
            string? problem = string.IsNullOrEmpty(password)
                ? "パスワードを入れてください。"
                : password.IndexOfAny(new[] { '"', '\\' }) >= 0
                    ? "パスワードに \" と \\ は使えません。"
                    : SharedFolderFixer.CheckAccountName(name, AdminPolicy.Load());
            if (problem == null)
                return (name, password);
            MessageBox.Show(dialog, problem, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        return null;
    }

    private static bool IsSignedIn(string name)
    {
        try
        {
            return InstallerCleanup.SignedInUserNamesForInstaller().Contains(name, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"AccountPage: サインインを確かめられない error={ex.Message}");
            return false;
        }
    }

    /// <summary>プロファイルがあるか（Windows の登録で見る。管理者の権限なしでも読める）。</summary>
    private static bool HasProfile(string name)
    {
        try
        {
            string sid = new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value;
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// DesktopCTL.exe を管理者の権限で（許可の画面を出して）呼び、結果の行を受け取る。許可しなければ -1。
    /// </summary>
    private async Task<(int Code, string Text)> RunElevatedToolAsync(string option, params string[] arguments)
    {
        string resultFile = Path.Combine(Path.GetTempPath(), $"DesktopCTL_tool_{Guid.NewGuid():N}.txt");
        var psi = new ProcessStartInfo(Environment.ProcessPath ?? Application.ExecutablePath)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
            Arguments = string.Join(" ", new[] { option, resultFile }.Concat(arguments).Select(a => "\"" + a.Replace("\"", string.Empty) + "\""))
        };
        try
        {
            using var process = Process.Start(psi);
            if (process == null)
                return (-1, "管理者の権限で動かせませんでした。");
            await process.WaitForExitAsync();
            string text = File.Exists(resultFile) ? File.ReadAllText(resultFile).Trim() : "結果を読めませんでした。";
            return (process.ExitCode, text);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return (-1, "管理者の許可が得られなかったため、何も変えていません。");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AccountPage: 管理者の権限での実行に失敗 option={option}", ex);
            return (-1, "実行できませんでした：" + ex.Message);
        }
        finally
        {
            try { File.Delete(resultFile); } catch { }
        }
    }
}
