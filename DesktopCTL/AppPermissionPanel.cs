namespace DesktopCTL;

/// <summary>
/// 「許可範囲」のページ。上部で起動アカウントを選び、そのアカウントが使ってよいアプリを
/// チェックリストで指定する（起動アカウントの選択は独立したページから移した。2026-12-16利用者合意。
/// 対象のアカウントは1つだけ）。
/// ・候補：記録した画面にあるアプリ（最初からチェック）、スタートメニュー（全ユーザー分と
///   このアカウントの分）のショートカット、Windows標準のシステム機能（設定・コントロールパネル等。
///   スタートメニューのショートカットからは拾えないため固定で加える）、「すべてのアプリ」に並ぶストアアプリ
///   （Snipping Tool・電卓などの Windows の機能を含む）
/// ・カテゴリー別の表示と、列見出しの押下による並べ替え（2026-12-16利用者依頼）
/// ・分け方と最初のチェックは AppCatalog（基本の道具は最初から許可、止めるものは最初は許可しない）
/// 許可リストは、起動の固定中に AppLocker へ書く（AdminPolicy.Save → AppLockerRestriction）。
/// </summary>
internal sealed class AppPermissionPanel : UserControl
{
    private const string SourceRemembered = "remembered";
    private const string SourceStartMenu = "startMenu";
    private const string SourceSystem = "system";
    private const string SourceBasic = "basic";

    private readonly Func<AdminPolicy, Task<bool>> _savePolicy;

    private readonly string _currentAccount;
    private readonly bool _currentIsAdmin;
    private readonly ListView _list;
    private readonly Label _lblCount;
    private readonly CheckBox _chkGroups;
    private int _sortColumn;
    private bool _sortDescending;

    private sealed record Candidate(string Key, string Name, string Source, string DisplayPath, string Category);

    public AppPermissionPanel(Func<AdminPolicy, Task<bool>> savePolicy)
    {
        _savePolicy = savePolicy;
        Dock = DockStyle.Fill;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };

        // 起動アカウント（候補はサインイン画面に出るアカウント）。
        var accountRow = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 8)
        };
        accountRow.Controls.Add(new Label
        {
            Text = "起動アカウント",
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 6, 10, 0)
        });
        // 起動アカウントは選ばず、いま操作しているアカウントにする（2026-12-16利用者合意。設定は
        // 利用者のアカウントで画面を準備し、その場で管理者指定起動して行うため）。
        _currentAccount = AccountRole.CurrentAccountName;
        _currentIsAdmin = AccountRole.IsAdministratorMember(_currentAccount);
        accountRow.Controls.Add(new Label
        {
            Text = _currentIsAdmin
                ? $"{_currentAccount}（管理者）　※管理者のアカウントは起動アカウントにできません。利用者のアカウントで「管理者指定起動」して行ってください。"
                : _currentAccount,
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0)
        });

        var guide = new Label
        {
            Text = "このアカウントが使ってよいアプリをチェックして保存します。業務アプリを許可すると、その補助部品も一緒に使えます。\n" +
                   "※起動を固定している間は、許可していないアプリは止まります。Windowsの中の部品は、チェックがなくても動きます。",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 0, 0, 8)
        };

        _chkGroups = new CheckBox
        {
            Text = "カテゴリー別に表示する",
            AutoSize = true,
            Checked = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        _chkGroups.CheckedChanged += (s, e) => _list!.ShowGroups = _chkGroups.Checked;

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            ShowGroups = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        _list.Columns.Add("アプリ", 230);
        _list.Columns.Add("カテゴリー", 150);
        _list.Columns.Add("見つけた場所", 110);
        _list.Columns.Add("実行ファイル", 380);
        _list.ColumnClick += (s, e) => SortBy(e.Column);
        _list.ItemChecked += (s, e) => UpdateCount();

        _lblCount = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 4) };

        var btnSave = new Button
        {
            Text = "保存",
            Size = new Size(120, 32),
            Anchor = AnchorStyles.Right
        };
        btnSave.Click += async (s, e) =>
        {
            btnSave.Enabled = false;
            try { await SaveAsync(); }
            finally { btnSave.Enabled = true; }
        };

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoSize = true, Margin = new Padding(0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_lblCount, 0, 0);
        bottom.Controls.Add(btnSave, 1, 0);

        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(accountRow, 0, 0);
        layout.Controls.Add(guide, 0, 1);
        layout.Controls.Add(_chkGroups, 0, 2);
        layout.Controls.Add(_list, 0, 3);
        layout.Controls.Add(bottom, 0, 4);
        Controls.Add(layout);

        LoadApps();
    }

    private void LoadApps()
    {
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        var candidates = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        // 許可範囲を保存したあとに画面を記録しなおしていれば、保存した値を使わず標準の状態
        // （今の記録にあるアプリだけ許可）で出す。保存するまで実際の設定は変わらない（2026-12-16利用者合意）。
        DateTime? recordedAt = null;

        // 1. 記録した画面にあるアプリ。これが最初からチェックの入る側。
        foreach (var (path, name) in new[]
                 {
                     (AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName)
                 })
        {
            var profile = RestoreStateStore.Load(path, name);
            if (profile == null) continue;
            recordedAt = profile.UpdatedAt;
            foreach (var entry in profile.Entries)
            {
                string key = KeyOf(entry);
                if (string.IsNullOrEmpty(key) || candidates.ContainsKey(key)) continue;
                string label = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
                candidates[key] = new Candidate(key, label, SourceRemembered, entry.ProcessPath, AppCatalog.CategoryOf(key));
            }
        }
        int rememberedCount = candidates.Count;

        // 2. Windows標準のシステム機能（スタートメニューのショートカットからは拾えないものを含む）。
        foreach (var (target, name) in SystemFunctions())
        {
            if (!candidates.ContainsKey(target))
                candidates[target] = new Candidate(target, name, SourceSystem, target, AppCatalog.CategoryOf(target));
        }

        // 3. スタートメニュー（全ユーザー分とこのアカウントの分）のショートカット。
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs)
                 })
        {
            foreach (var (target, name) in EnumerateShortcuts(folder))
            {
                string key = Normalize(target);
                if (!candidates.ContainsKey(key))
                    candidates[key] = new Candidate(key, name, SourceStartMenu, key, AppCatalog.CategoryOf(target));
            }
        }

        // 3b. ストアアプリ（「すべてのアプリ」に並ぶもの）。スタートメニューのショートカットを持たないため、
        //     Snipping Tool・電卓・フォトなどの Windows の機能もここで拾う（2026-12-21利用者指示：
        //     一覧には Windows の機能が全部いる）。
        foreach (var (aumid, name) in EnumerateStoreApps())
        {
            if (!candidates.ContainsKey(aumid))
                candidates[aumid] = new Candidate(aumid, name, SourceStartMenu, aumid, AppCatalog.CategoryOf(aumid));
        }

        // 3c. 基本の道具のうち、「すべてのアプリ」に並ばないもの（フォト・文字入力の部品など）。
        foreach (var (key, name) in AppCatalog.InstalledBasicTools())
        {
            if (!candidates.ContainsKey(key))
                candidates[key] = new Candidate(key, name, SourceBasic, key, AppCatalog.CategoryOf(key));
        }

        // 4. 保存済みの許可にあって、今は見つからないもの（アンインストール等）も残して見せる。
        foreach (var app in policy.Apps)
        {
            if (!candidates.ContainsKey(app.Key))
                candidates[app.Key] = new Candidate(app.Key, app.Name, app.Source, app.Key, AppCatalog.CategoryOf(app.Key));
        }

        // 以前の版で保存したもの（保存日時なし）は、設定全体の更新日時で比べる。
        DateTime? appsSavedAt = policy.AppsSavedAt ?? (policy.Apps.Count > 0 ? policy.UpdatedAt : null);
        bool resetToStandard = recordedAt != null && appsSavedAt != null && recordedAt > appsSavedAt;
        var saved = resetToStandard
            ? new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
            : policy.Apps.ToDictionary(a => a.Key, a => a.Allowed, StringComparer.OrdinalIgnoreCase);
        var remembered = candidates.Values.Where(c => c.Source == SourceRemembered).ToList();
        var groups = AppCatalog.CategoryOrder.ToDictionary(c => c, c => new ListViewGroup(c, c));

        _list.BeginUpdate();
        foreach (var group in groups.Values)
            _list.Groups.Add(group);
        foreach (var c in candidates.Values)
        {
            var item = new ListViewItem(c.Name)
            {
                Tag = c,
                Group = groups[c.Category],
                // 保存済みならその値、なければ基本の道具と記録にあるものを許可し、止めるものは記録にあっても許可しない
                // （2026-12-21利用者合意）。以前の保存になかった基本の道具にも、最初からチェックが入る。
                Checked = saved.TryGetValue(c.Key, out bool allowed)
                    ? allowed
                    : AppCatalog.IsBasicTool(c.Key) ||
                      (!AppCatalog.IsRestrictedTool(c.Key) &&
                       remembered.Any(r => r.Key == c.Key || AppCatalog.IsSameProgram(r.Key, c.Key)))
            };
            item.SubItems.Add(c.Category);
            item.SubItems.Add(DescribeSource(c.Source));
            item.SubItems.Add(c.DisplayPath);
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        SortBy(0, keepDirection: true);
        UpdateCount();

        ExecutionLogger.Info(
            $"AppPermission: アプリ一覧 remembered={rememberedCount} total={candidates.Count} savedPolicy={policy.Apps.Count} " +
            $"recordedAt={recordedAt:yyyy-MM-dd HH:mm:ss} appsSavedAt={appsSavedAt:yyyy-MM-dd HH:mm:ss} resetToStandard={resetToStandard}");
    }

    private static string DescribeSource(string source) => source switch
    {
        SourceRemembered => "記録した画面",
        SourceSystem => "Windows標準",
        SourceBasic => "基本の道具",
        _ => "スタートメニュー"
    };

    /// <summary>
    /// Windows標準のシステム機能。「設定」はスタートメニューのショートカットを持たないため、
    /// 一覧に出すには固定で加える必要がある。実在するものだけを返す。
    /// </summary>
    private static IEnumerable<(string Target, string Name)> SystemFunctions()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.SystemDirectory;
        var list = new[]
        {
            (Path.Combine(windows, "ImmersiveControlPanel", "SystemSettings.exe"), "Windowsの設定"),
            (Path.Combine(system, "control.exe"), "コントロール パネル"),
            (Path.Combine(system, "cmd.exe"), "コマンド プロンプト"),
            (Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"), "Windows PowerShell"),
            (Path.Combine(system, "Taskmgr.exe"), "タスク マネージャー"),
            (Path.Combine(windows, "regedit.exe"), "レジストリ エディター"),
            (Path.Combine(system, "mmc.exe"), "管理コンソール（コンピューターの管理など）")
        };
        foreach (var (target, name) in list)
        {
            if (File.Exists(target))
                yield return (target, name);
        }
    }

    private static string KeyOf(ProfileEntry entry)
    {
        if (string.Equals(entry.LaunchKind, LaunchKinds.WindowsApp, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entry.AppUserModelId))
            return entry.AppUserModelId;
        return entry.ProcessPath ?? string.Empty;
    }

    /// <summary>記録（ScreenCapturer）と同じ置き換えを、このアカウントのフォルダーで行う。</summary>
    private static string Normalize(string path)
    {
        foreach (var (folder, token) in new[]
                 {
                     (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%")
                 })
        {
            if (string.IsNullOrEmpty(folder)) continue;
            if (path.Equals(folder, StringComparison.OrdinalIgnoreCase)) return token;
            if (path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return token + path.Substring(folder.Length);
        }
        return path;
    }

    /// <summary>フォルダー以下のショートカットのうち、実行ファイルを指すもの。アンインストーラーは除く。</summary>
    private static IEnumerable<(string Target, string Name)> EnumerateShortcuts(string folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            yield break;

        dynamic? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type != null) shell = Activator.CreateInstance(type);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppPermission: ショートカットを読む部品を使えなかった", ex);
        }
        if (shell == null)
            yield break;

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, "*.lnk", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AppPermission: スタートメニューを読めなかった folder={folder}", ex);
            yield break;
        }

        foreach (var file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || name.Contains("アンインストール"))
                continue;

            string target = string.Empty;
            try
            {
                target = (string)shell.CreateShortcut(file).TargetPath;
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(target) &&
                target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(target).Contains("unins", StringComparison.OrdinalIgnoreCase))
            {
                yield return (target, name);
            }
        }
    }

    /// <summary>
    /// 「すべてのアプリ」（shell:AppsFolder）のうち、ストアアプリ（パッケージファミリー名!アプリID）だけを返す。
    /// 従来型のアプリはスタートメニューのショートカットから拾っているため、ここでは扱わない。
    /// </summary>
    private static List<(string Aumid, string Name)> EnumerateStoreApps()
    {
        var result = new List<(string, string)>();
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return result;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder == null) return result;
            dynamic items = folder.Items();
            int count = items.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic item = items.Item(i);
                    string path = (string)item.Path;
                    string name = (string)item.Name;
                    if (!string.IsNullOrWhiteSpace(path) && !path.Contains('\\') && path.Contains('!') &&
                        !string.IsNullOrWhiteSpace(name))
                        result.Add((path, name));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppPermission: すべてのアプリの一覧を読めなかった", ex);
        }
        ExecutionLogger.Info($"AppPermission: ストアアプリ count={result.Count}");
        return result;
    }

    // ===== 並べ替え =====

    private void SortBy(int column, bool keepDirection = false)
    {
        if (!keepDirection)
        {
            _sortDescending = column == _sortColumn && !_sortDescending;
            _sortColumn = column;
        }
        _list.ListViewItemSorter = new ItemComparer(_sortColumn, _sortDescending);
        _list.Sort();
        for (int i = 0; i < _list.Columns.Count; i++)
        {
            string text = _list.Columns[i].Text.TrimEnd(' ', '▲', '▼');
            _list.Columns[i].Text = i == _sortColumn ? text + (_sortDescending ? " ▼" : " ▲") : text;
        }
    }

    private sealed class ItemComparer : System.Collections.IComparer
    {
        private readonly int _column;
        private readonly bool _descending;

        public ItemComparer(int column, bool descending)
        {
            _column = column;
            _descending = descending;
        }

        public int Compare(object? x, object? y)
        {
            var a = (ListViewItem)x!;
            var b = (ListViewItem)y!;
            int result = string.Compare(Text(a, _column), Text(b, _column), StringComparison.CurrentCultureIgnoreCase);
            if (result == 0 && _column != 0)
                result = string.Compare(a.Text, b.Text, StringComparison.CurrentCultureIgnoreCase);
            return _descending ? -result : result;
        }

        private static string Text(ListViewItem item, int column) =>
            column < item.SubItems.Count ? item.SubItems[column].Text : string.Empty;
    }

    private void UpdateCount()
    {
        _lblCount.Text = $"許可 {_list.CheckedItems.Count} 件 ／ 全 {_list.Items.Count} 件";
    }

    private async Task SaveAsync()
    {
        if (_currentIsAdmin)
        {
            MessageBox.Show(FindForm(),
                "管理者のアカウントは起動アカウントにできません。\n利用者のアカウントで「管理者指定起動」して行ってください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // 許可範囲を保存できるのは、インストーラーで指定した固定する予定のアカウントだけ（2026-12-18利用者合意。
        // ほかのアカウントで保存すると、固定の対象が書き換わってしまうため）。
        string? designated = DesignatedAccount.Read();
        if (!string.Equals(designated, _currentAccount, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(FindForm(),
                designated == null
                    ? "固定する予定のアカウントが指定されていません。\n管理者のアカウントで DesktopCTL のインストーラーを実行し、固定する予定のアカウントを指定してください。"
                    : $"このアカウント（{_currentAccount}）は、固定する予定のアカウントではありません。\n許可範囲を保存できるのは、インストール時に指定した {designated} だけです。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        policy.ManagedAccount = _currentAccount;
        policy.Apps = _list.Items.Cast<ListViewItem>()
            .Select(i => (Item: i, App: (Candidate)i.Tag!))
            .Select(x => new AdminPolicy.AllowedApp
            {
                Key = x.App.Key,
                Name = x.App.Name,
                Source = x.App.Source,
                Allowed = x.Item.Checked
            })
            .ToList();
        policy.AppsSavedAt = DateTime.Now;

        if (await _savePolicy(policy))
        {
            ExecutionLogger.Info($"AppPermission: 保存 managed={policy.ManagedAccount} allowed={policy.Apps.Count(a => a.Allowed)}/{policy.Apps.Count}");
            // 許可しても固定中は使えないアプリは、この時点で理由を知らせる（2026-12-22利用者合意）。
            var saved = AdminPolicy.Load();
            var refused = policy.Apps.Where(a => a.Allowed)
                .Select(a => (a.Name, Reason: AppLockerRestriction.CannotAllowReason(a.Key)))
                .Where(x => x.Reason != null)
                .ToList();
            string text = "保存しました。\n\n" + AppLockerRestriction.Describe(saved);
            if (refused.Count > 0 && saved?.StartupFixed != true)
            {
                ExecutionLogger.Info($"AppPermission: 許可しても使えない [{string.Join(", ", refused.Select(x => x.Name + "=" + x.Reason))}]");
                text = text.TrimEnd() + "\n\n次のアプリは、許可しても固定中は使えません。\n" +
                       string.Join("\n", refused.Select(x => $"・{x.Name}（{x.Reason}）")) +
                       "\n\n署名がないためのものは、テストの間だけなら「起動の固定」の「調査用の許可」で使えます。";
            }
            MessageBox.Show(FindForm(), text.TrimEnd(), Program.DisplayName, MessageBoxButtons.OK,
                refused.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
    }
}
