namespace DesktopCTL;

/// <summary>アカウントごとのメモ（AccountNote）。管理者の「利用アカウント」と、利用者のアカウントの「管理者指定起動」で、同じものを読み書きする。</summary>
public partial class MainForm
{
    private const string NotePageTitle = "メモ";
    /// <summary>書きかけのメモ（アカウントごと）。ほかの画面へ移っても残す。</summary>
    private readonly Dictionary<string, (string Title, string Text)> _noteDrafts = new(StringComparer.OrdinalIgnoreCase);

    private Control BuildNotePage()
    {
        var page = NewPage(NotePageTitle);
        AddNoteRows(page, AccountRole.CurrentAccountName);
        return page;
    }

    private void AddNoteRows(TableLayoutPanel page, string account)
    {
        var note = AccountNote.Load(account);
        var saved = (Title: note?.Title ?? string.Empty, Text: note?.Text ?? string.Empty);
        var draft = _noteDrafts.TryGetValue(account, out var kept) ? kept : saved;

        AddRow(page, Heading($"{account} のメモ（管理者用）"));
        var txtTitle = new TextBox { Width = 300, MaxLength = AccountNote.MaxTitle, Text = draft.Title, PlaceholderText = "例：受付・伝票入力" };
        var titleRow = ButtonRow(new Label { Text = "呼び名", AutoSize = true, Margin = new Padding(0, 5, 10, 0) }, txtTitle);
        AddRow(page, titleRow);
        var txtNote = AddRow(page, new TextBox
        {
            Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, Size = new Size(760, 110), MaxLength = AccountNote.MaxText,
            Margin = new Padding(0, 0, 0, 6), Text = draft.Text.Replace("\n", Environment.NewLine),
            PlaceholderText = "何の仕事に使うか、目指す形、今の状態、次にすることなど、自由に書けます。"
        });
        var status = AddRow(page, Note(string.Empty, gray: false));
        var btnSave = PageButton("メモを保存", 130);
        AddRow(page, ButtonRow(btnSave));
        AddRow(page, Note("※オペレーターのふだんの画面には出ませんが、ファイルを探せば読めます。個人的なことやパスワードは書かないでください。"));

        void Update()
        {
            var now = (Title: txtTitle.Text.Trim(), Text: txtNote.Text.Replace("\r\n", "\n").TrimEnd());
            bool changed = now != saved;
            if (changed) _noteDrafts[account] = now;
            else _noteDrafts.Remove(account);
            btnSave.Enabled = changed;
            int since = note?.ChangesSince() ?? 0;
            status.Text = (changed ? "まだ保存していません。\n" : string.Empty) + (note == null ? "メモは、まだありません。"
                : $"{note.SavedAt:yyyy/MM/dd HH:mm} に保存（そのとき：{note.State}）\n" +
                  (since == 0 ? "このメモのあと、設定は変わっていません。" : $"このメモのあとに、設定が {since} 件変わっています（今：{AccountNote.StateOf(account)}）。"));
        }
        txtTitle.TextChanged += (_, _) => Update();
        txtNote.TextChanged += (_, _) => Update();
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = txtTitle.Enabled = txtNote.Enabled = false;
            bool ok = await SaveNoteAsync(new AccountNote { Account = account, Title = txtTitle.Text.Trim(), Text = txtNote.Text.Replace("\r\n", "\n").TrimEnd() });
            if (ok) _noteDrafts.Remove(account);
            if (IsDisposed) return;
            if (ok && !page.IsDisposed) { RefreshPage(); return; }
            if (page.IsDisposed) return;
            txtTitle.Enabled = txtNote.Enabled = true;
            Update();
        };
        Update();
    }

    private async Task<bool> SaveNoteAsync(AccountNote note)
    {
        try
        {
            if (AccountRole.IsElevated())
            {
                note.Save();
                return true;
            }
            if (_isAdminAccount)
            {
                // 管理者のアカウントでは、許可の画面を出さずに書く。置き場所の用意がまだのときだけ、下で許可を求める。
                try { note.Save(); return true; }
                catch (UnauthorizedAccessException) { ExecutionLogger.Info("AccountNote: 直接は書けないため、許可を求める"); }
            }
            var helper = await GetSessionHelperAsync("メモの保存");
            if (helper == null)
            {
                MessageBox.Show(this, "管理者の許可が得られなかったため、メモを保存していません。書いた内容は残っています。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            if (await Task.Run(() => helper.SaveNote(note))) return true;
            MessageBox.Show(this, "メモを保存できませんでした。書いた内容は残っています。もう一度押してください。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AccountNote: 保存に失敗", ex);
            MessageBox.Show(this, "メモを保存できませんでした。\n" + ex.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        return false;
    }

    /// <summary>書きかけのメモがあるまま閉じてよいか。</summary>
    private bool ConfirmLosingNotes() => _noteDrafts.Count == 0 ||
        MessageBox.Show(this, $"{string.Join("、", _noteDrafts.Keys)} のメモは、まだ保存していません。\n\n保存しないで閉じますか？",
            Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
}
