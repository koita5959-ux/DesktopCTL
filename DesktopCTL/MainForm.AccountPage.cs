using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 管理者のアカウントで開いたときの画面「利用アカウント」（2026-12-18利用者合意）。
/// 画面の記録・許可範囲・固定は、利用アカウントでサインインし「管理者指定起動」して行う。
/// 管理者のアカウントでは、固定する予定のアカウントを決め（はじめはインストーラーで指定）、その状況を見て、
/// プロファイルの初期化（Windows の正式な削除。新しいアカウントと同じ状態に戻す）を行う。
/// 状況は、このパソコンの利用者のアカウントを切り替えて見られる（2026-12-26利用者指示）。
/// 固定の解除は、利用アカウントの「管理者指定起動」から行う。固定中は自動で利用アカウントに入り、ユーザーの切り替えも
/// 隠れるため、ふつうはこの画面に来られない（同日の利用者の指摘）。来られたときだけ、解除のボタンを出す。
/// 運用では、ここを利用アカウントの管理（複数アカウント）へ発展させる。
/// </summary>
public partial class MainForm
{
    /// <summary>「利用アカウント」で状況を見ているアカウント。選ぶまでは固定する予定のアカウント。</summary>
    private string? _viewedAccount;

    /// <summary>
    /// 状況を見るアカウントの切り替え（「利用アカウント」と「設定状況」で共通。片方で選ぶと、もう片方も同じ人になる）。
    /// 見るだけで、固定する予定のアカウントは変わらない。返すのは今見ているアカウント。
    /// </summary>
    private string? AddAccountPicker(TableLayoutPanel page, string? designated, string? fixedAccount, out ComboBox picker)
    {
        static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        var accounts = AccountRole.ListSignInAccounts().Where(a => !a.IsAdmin).Select(a => a.Name).ToList();
        foreach (string? known in new[] { designated, fixedAccount })
            if (known != null && !accounts.Any(a => Same(a, known)))
                accounts.Add(known);
        string? viewed = accounts.FirstOrDefault(a => Same(a, _viewedAccount))
            ?? accounts.FirstOrDefault(a => Same(a, designated))
            ?? accounts.FirstOrDefault();

        var cmbAccount = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400, Margin = new Padding(0, 0, 0, 0) };
        foreach (string name in accounts)
            cmbAccount.Items.Add(AccountNote.Load(name)?.Title is { Length: > 0 } title ? $"{name}（{title}）" : name);
        cmbAccount.SelectedIndex = viewed == null ? -1 : accounts.IndexOf(viewed);
        cmbAccount.Enabled = accounts.Count > 0;
        cmbAccount.SelectedIndexChanged += (s, e) =>
        {
            _viewedAccount = cmbAccount.SelectedIndex >= 0 ? accounts[cmbAccount.SelectedIndex] : null;
            ExecutionLogger.Info($"MainForm: 状況を見るアカウントを切り替え account={_viewedAccount}");
            // 画面を作り直すとこの一覧も作り直されるため、選び終わってから行う。
            BeginInvoke(RefreshPage);
        };
        var accountRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        accountRow.Controls.Add(new Label { Text = "状況を見るアカウント", AutoSize = true, Margin = new Padding(0, 5, 10, 0) });
        accountRow.Controls.Add(cmbAccount);
        AddRow(page, accountRow);
        picker = cmbAccount;
        return viewed;
    }

    private Control BuildAccountPage()
    {
        var page = NewPage("利用アカウント");
        AddRow(page, Note("画面の記録・アプリの許可・起動の固定は、利用アカウントでサインインし、" +
                          "DesktopCTL の「管理者指定起動」から行います。" +
                          "固定の解除も同じです。この画面では、アカウントごとの状況を見て、固定する予定のアカウントを変えたり、プロファイルを初期化したりできます。\n" +
                          "画面の記録・アプリの許可・仕事の範囲は、アカウントごとに残ります。", gray: false));

        string? designated = DesignatedAccount.Read();
        var policy = AdminPolicy.Load();
        bool isFixed = policy?.StartupFixed == true;
        string? fixedAccount = isFixed ? policy!.ManagedAccount : null;

        static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        if (designated == null)
            AddRow(page, Note("「状況を見るアカウント」で選び、「固定する予定のアカウントにする」を押してください。", gray: false));

        string? viewed = AddAccountPicker(page, designated, fixedAccount, out var cmbAccount);
        var folder = SharedFolderFixer.ReadyFolders(policy).FirstOrDefault(f => Same(f.Account, viewed));

        if (viewed == null)
        {
            AddRow(page, Note("利用者用のローカルアカウントがありません。Windows の設定で追加してください。", gray: false));
        }
        else
        {
            bool isTarget = Same(viewed, fixedAccount ?? designated);
            string target = isFixed ? $"（固定しているのは {fixedAccount}）" : designated != null ? $"（固定する予定は {designated}）" : string.Empty;
            var own = AdminPolicy.LoadFor(viewed);
            int allowed = own?.Apps.Count(a => a.Allowed) ?? 0;
            AddRow(page, Heading($"{viewed} の状況"));
            AddRow(page, Note(string.Join("\n", new[]
            {
                "起動の固定：" + (isTarget ? (isFixed ? "固定中" : "解除中（固定する予定のアカウントです）") : "対象ではありません" + target),
                "サインイン：" + (IsSignedIn(viewed) ? "サインイン中" : "サインインしていない"),
                "プロファイル：" + (HasProfile(viewed) ? "あり" : "なし（次のサインインで、新しいアカウントと同じ状態から始まります）"),
                "記録した画面：" + (LoadRecord(viewed) is { } record ? $"{record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件" : "まだありません"),
                "アプリの許可：" + (own?.AppsSavedAt is { } appsAt ? $"{appsAt:yyyy/MM/dd HH:mm:ss} に保存　{allowed} 件を許可" : "まだありません"),
                "仕事の範囲：" + (own?.RangeSavedAt is { } rangeAt ? $"{rangeAt:yyyy/MM/dd HH:mm:ss} に保存" : "決めていません"),
                "Windowsの制限：" + (isTarget ? AppLockerRestriction.ModeLabel(policy) : "制限なし"),
                "共有フォルダー：" + (folder?.Path ?? "なし（固定したときに作ります）")
            }), gray: false));
        }
        // 初期化できるのは、固定する予定のアカウントだけ（ほかのアカウントを間違って消さないため）。
        bool CanInitialize() => designated != null && !isFixed && Same(viewed, designated) && HasProfile(designated);

        // 固定の解除・初期化の間は「処理中」と出し、ボタンを止める。
        var lblBusy = Note(string.Empty, gray: false);
        lblBusy.ForeColor = Color.FromArgb(0xC0, 0x40, 0x00);
        lblBusy.Visible = false;

        var btnRelease = PageButton("固定を解除する", 170);
        // 固定する予定のアカウントを、見ているアカウントに変える（記録と設定は、前の人の分も残る）。
        bool CanDesignate() => viewed != null && !Same(viewed, designated) && DesignatedAccount.WhyNotChange(policy) == null;
        var btnDesignate = PageButton("固定する予定のアカウントにする", 240);
        btnDesignate.Enabled = CanDesignate();
        btnDesignate.Visible = viewed != null && !Same(viewed, designated);
        var btnInit = PageButton("プロファイルを初期化する", 200);
        btnInit.Enabled = CanInitialize();
        Button? btnOpen = null;
        if (folder != null)
        {
            string text = $"「{Path.GetFileName(folder.Path)}」を開く";
            btnOpen = PageButton(text, Math.Max(170, TextRenderer.MeasureText(text, Font).Width + 40));
            btnOpen.Click += (s, e) => OpenSharedFolder(folder.Path);
        }

        void SetBusy(string? message)
        {
            bool busy = message != null;
            btnRelease.Enabled = !busy;
            btnInit.Enabled = !busy && CanInitialize();
            btnDesignate.Enabled = !busy && CanDesignate();
            cmbAccount.Enabled = !busy && cmbAccount.Items.Count > 0;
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

        btnDesignate.Click += async (s, e) =>
        {
            if (viewed == null || MessageBox.Show(this,
                    $"固定する予定のアカウントを、{designated ?? "未指定"} から {viewed} に変えます。\n\n" +
                    (designated != null ? $"{designated} の画面の記録・アプリの許可・仕事の範囲は、そのまま残ります。\n" : string.Empty) +
                    $"変えたあとは、{viewed} でだけ、画面の記録・保存・固定ができます。\n\n変えますか？",
                    Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
                return;
            SetBusy("固定する予定のアカウントを変えています。");
            (int Code, string Text) result;
            try
            {
                result = await RunElevatedToolAsync(DesignatedAccount.ChangeArgument, viewed);
            }
            finally
            {
                SetBusy(null);
            }
            ExecutionLogger.Info($"AccountPage: 固定する予定のアカウントの変更 {designated ?? "未指定"} → {viewed} exit={result.Code} [{result.Text.Replace("\n", " / ")}]");
            MessageBox.Show(this, result.Text, Program.DisplayName, MessageBoxButtons.OK,
                result.Code == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            RefreshPage();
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

        AddRow(page, ButtonRow(new[] { isFixed ? btnRelease : null, btnDesignate, btnOpen, btnInit }.OfType<Button>().ToArray()));
        AddRow(page, lblBusy);
        AddRow(page, Note("※プロファイルの初期化は、固定する予定のアカウントだけに、固定を解除してから行えます。" +
                          "固定する予定のアカウントを変えるのも、固定を解除してから行えます。"));

        if (viewed != null) AddNoteRows(page, viewed);

        // 共有フォルダーと共有用のアカウント（2026-12-20利用者合意）。
        AddRow(page, Heading(viewed == null ? "共有" : $"{viewed} の共有"));
        AddRow(page, Note((folder == null
                ? (viewed == null || policy?.SharedFolder == null ? string.Empty : $"・{viewed} の共有フォルダーは、まだありません（固定したときに作ります）。\n")
                : $"・このパソコンの中では、{folder.Path} をそのまま開いて受け渡しできます（{folder.Account} がサインアウト中でも使えます）。\n") +
            SharedFolderFixer.Describe(policy, heading: false, account: viewed), gray: false));
        var btnShared = PageButton("共有用の名前とパスワードを変える", 260);
        btnShared.Enabled = policy != null;
        btnShared.Click += async (s, e) =>
        {
            var input = AskSharedAccount(SharedFolderFixer.AccountNameOf(policy), SharedFolderFixer.PasswordOf(policy));
            if (input == null)
                return;
            SetBusy("共有用の名前とパスワードを変えています。しばらくお待ちください。");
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
        AddRow(page, Note("※ほかのパソコンからつなぐときは、最初の1回だけ「" + Environment.MachineName + "\\共有用のアカウント名」とパスワードを入れ、" +
                          "「資格情報を記憶する」にチェックを入れてもらってください。名前やパスワードを変えたときは、入れ直しが要ります。"));
        return page;
    }

    private void OpenSharedFolder(string path)
    {
        ExecutionLogger.Info($"AccountPage: 共有フォルダーを開く path={path} exists={Directory.Exists(path)}");
        try
        {
            if (!Directory.Exists(path))
                throw new DirectoryNotFoundException("フォルダーが見つかりません。もう一度固定すると作り直します。");
            using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"AccountPage: 共有フォルダーを開けない error={ex.Message}");
            MessageBox.Show(this, $"{path} を開けませんでした。\n{ex.Message}", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    /// <summary>共有用のアカウントの名前とパスワードを聞く。やめたら null。</summary>
    private (string Name, string Password)? AskSharedAccount(string currentName, string currentPassword)
    {
        using var dialog = new Form
        {
            Text = "共有用の名前とパスワードを変える",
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
