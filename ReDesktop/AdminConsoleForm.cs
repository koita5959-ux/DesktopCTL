using System.Diagnostics;
using System.ComponentModel;

namespace Resume;

/// <summary>
/// 管理画面。トレイの「管理画面」から ReDesktop.exe 自身を --admin-console 付きで管理者として開く
/// （利用者がサインインしたまま、管理者の名前とパスワードで開ける。2026-12-15利用者合意）。
/// 管理者として動くため、利用者のフォルダー（スタートメニュー等）は本体から引数で受け取る。
/// 今の段階で扱うのは、アプリ許可のチェックリストの保存と「次回の起動では再現しない」予約だけ。
/// 許可リストはまだアプリを止める仕組みにつないでいない（docs/管理強化仕様 の Step 4 で行う）。
/// </summary>
public class AdminConsoleForm : Form
{
    public const string Argument = "--admin-console";

    private readonly UserFolders _user;
    private readonly AdminPolicy _policy;
    private readonly ListView _list;
    private readonly CheckBox _chkSkipNextRestore;
    private readonly Label _lblSkipStatus;
    private readonly Label _lblCount;

    /// <summary>本体（利用者の権限）から渡す、利用者のフォルダー。</summary>
    internal sealed record UserFolders(string LocalAppData, string AppData, string UserProfile, string StartMenuPrograms)
    {
        public static UserFolders Current() => new(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs));

        /// <summary>記録（ScreenCapturer）と同じ置き換えを、利用者のフォルダーで行う。</summary>
        public string Normalize(string path)
        {
            foreach (var (folder, token) in new[]
                     { (LocalAppData, "%LOCALAPPDATA%"), (AppData, "%APPDATA%"), (UserProfile, "%USERPROFILE%") })
            {
                if (string.IsNullOrEmpty(folder)) continue;
                if (path.Equals(folder, StringComparison.OrdinalIgnoreCase)) return token;
                if (path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return token + path.Substring(folder.Length);
            }
            return path;
        }
    }

    // ===== 本体側：管理画面を管理者として開く =====

    /// <summary>
    /// 管理者の許可を求めて管理画面を開く。許可がなければfalse。開いた後は待たない
    /// （管理画面は別のプロセスで、本体の常駐はそのまま続く）。
    /// </summary>
    internal static bool Launch(IntPtr owner)
    {
        var user = UserFolders.Current();
        string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = string.Join(" ", new[]
            {
                Argument, ExecutionLogger.LogFilePath,
                user.LocalAppData, user.AppData, user.UserProfile, user.StartMenuPrograms
            }.Select(a => a == Argument ? a : $"\"{a}\"")),
            UseShellExecute = true,
            Verb = "runas",
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            ErrorDialogParentHandle = owner
        };

        try
        {
            ExecutionLogger.Info("AdminConsole: 管理者の許可を求めて管理画面を開く");
            using var process = Process.Start(psi);
            ExecutionLogger.Info($"AdminConsole: 管理画面を起動 pid={process?.Id}");
            return process != null;
        }
        catch (Win32Exception ex)
        {
            ExecutionLogger.Warn($"AdminConsole: 管理者の許可が得られなかった code={ex.NativeErrorCode} {ex.Message}");
            return false;
        }
    }

    // ===== 管理者側：入口 =====

    internal static void Run(string[] args)
    {
        // args: [exe, --admin-console, ログ, LOCALAPPDATA, APPDATA, USERPROFILE, スタートメニュー]
        if (args.Length >= 3 && !string.IsNullOrEmpty(args[2]))
            ExecutionLogger.Attach(args[2]);

        var user = args.Length >= 7
            ? new UserFolders(args[3], args[4], args[5], args[6])
            : UserFolders.Current();
        ExecutionLogger.Info($"AdminConsole: 管理画面を開始 admin={System.Security.Principal.WindowsIdentity.GetCurrent().Name} userProfile={user.UserProfile}");
        Application.Run(new AdminConsoleForm(user));
        ExecutionLogger.Info("AdminConsole: 管理画面を終了");
    }

    private AdminConsoleForm(UserFolders user)
    {
        _user = user;
        _policy = AdminPolicy.Load() ?? new AdminPolicy();

        Text = Program.DisplayName + " - 管理画面";
        Size = new Size(760, 620);
        MinimumSize = new Size(600, 480);
        StartPosition = FormStartPosition.CenterScreen;
        try
        {
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("app.ico");
            if (stream != null) Icon = new Icon(stream);
        }
        catch { }

        var lblApps = new Label
        {
            Text = "アプリ許可",
            Location = new Point(16, 14),
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold)
        };
        var lblAppsGuide = new Label
        {
            Text = "チェックしたアプリを、利用者が使ってよいアプリとして保存します。\n" +
                   "※今の段階では保存だけで、チェックのないアプリを止める仕組みはまだ働きません。",
            Location = new Point(16, 36),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };

        _list = new ListView
        {
            Location = new Point(16, 74),
            Size = new Size(712, 330),
            Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true
        };
        _list.Columns.Add("アプリ", 220);
        _list.Columns.Add("見つけた場所", 110);
        _list.Columns.Add("実行ファイル", 360);
        _list.ItemChecked += (s, e) => UpdateCount();

        _lblCount = new Label
        {
            Location = new Point(16, 410),
            AutoSize = true,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left
        };

        var separator = new Label
        {
            BorderStyle = BorderStyle.Fixed3D,
            Location = new Point(16, 436),
            Size = new Size(712, 2),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right
        };

        var lblMaintenance = new Label
        {
            Text = "メンテナンス",
            Location = new Point(16, 448),
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left
        };
        _chkSkipNextRestore = new CheckBox
        {
            Text = "次回の起動では再現しない（1回限り。その起動が終われば自動で元に戻ります）",
            Location = new Point(16, 472),
            AutoSize = true,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left
        };
        _lblSkipStatus = new Label
        {
            Location = new Point(34, 496),
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Anchor = AnchorStyles.Bottom | AnchorStyles.Left
        };

        var btnSave = new Button
        {
            Text = "保存",
            Size = new Size(110, 30),
            Location = new Point(500, 530),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right
        };
        btnSave.Click += (s, e) => SavePolicy();
        var btnClose = new Button
        {
            Text = "閉じる",
            Size = new Size(110, 30),
            Location = new Point(618, 530),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            DialogResult = DialogResult.Cancel
        };
        btnClose.Click += (s, e) => Close();
        CancelButton = btnClose;

        Controls.AddRange(new Control[]
        {
            lblApps, lblAppsGuide, _list, _lblCount, separator,
            lblMaintenance, _chkSkipNextRestore, _lblSkipStatus, btnSave, btnClose
        });

        LoadApps();
        LoadMaintenance();
    }

    // ===== アプリ許可 =====

    private sealed record Candidate(string Key, string Name, string Source, string DisplayPath);

    private void LoadApps()
    {
        var candidates = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);

        // 1. 再現の記録（定例状態・PC終了時の記録）にあるアプリ。これが最初からチェックの入る側。
        foreach (var (path, name) in new[]
                 {
                     (AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName),
                     (AppPaths.StatePath, RestoreStateStore.ShutdownProfileName)
                 })
        {
            var profile = RestoreStateStore.Load(path, name);
            if (profile == null) continue;
            foreach (var entry in profile.Entries)
            {
                string key = KeyOf(entry);
                if (string.IsNullOrEmpty(key) || candidates.ContainsKey(key)) continue;
                string label = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
                candidates[key] = new Candidate(key, label, "remembered", entry.ProcessPath);
            }
        }
        int rememberedCount = candidates.Count;

        // 2. スタートメニュー（全ユーザー分と利用者分）のショートカット。
        foreach (var folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), _user.StartMenuPrograms })
        {
            foreach (var (target, name) in EnumerateShortcuts(folder))
            {
                string key = _user.Normalize(target);
                if (!candidates.ContainsKey(key))
                    candidates[key] = new Candidate(key, name, "startMenu", key);
            }
        }

        // 3. 保存済みの許可にあって、今は見つからないもの（アンインストール等）も残して見せる。
        foreach (var app in _policy.Apps)
        {
            if (!candidates.ContainsKey(app.Key))
                candidates[app.Key] = new Candidate(app.Key, app.Name, app.Source, app.Key);
        }

        var saved = _policy.Apps.ToDictionary(a => a.Key, a => a.Allowed, StringComparer.OrdinalIgnoreCase);
        _list.BeginUpdate();
        foreach (var c in candidates.Values
                     .OrderBy(c => c.Source == "remembered" ? 0 : 1)
                     .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new ListViewItem(c.Name)
            {
                Tag = c,
                // 保存済みならその値、未保存なら「記録にあるものだけ許可」（最初は覚えた起動以外OFF）。
                Checked = saved.TryGetValue(c.Key, out bool allowed) ? allowed : c.Source == "remembered"
            };
            item.SubItems.Add(c.Source == "remembered" ? "再現の記録" : "スタートメニュー");
            item.SubItems.Add(c.DisplayPath);
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        UpdateCount();

        ExecutionLogger.Info(
            $"AdminConsole: アプリ一覧 remembered={rememberedCount} total={candidates.Count} savedPolicy={_policy.Apps.Count}");
    }

    private static string KeyOf(ProfileEntry entry)
    {
        if (string.Equals(entry.LaunchKind, LaunchKinds.WindowsApp, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entry.AppUserModelId))
            return entry.AppUserModelId;
        return entry.ProcessPath ?? string.Empty;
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
            ExecutionLogger.Error("AdminConsole: ショートカットを読む部品を使えなかった", ex);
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
            ExecutionLogger.Error($"AdminConsole: スタートメニューを読めなかった folder={folder}", ex);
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

    private void UpdateCount()
    {
        int checkedCount = _list.CheckedItems.Count;
        _lblCount.Text = $"許可 {checkedCount} 件 ／ 全 {_list.Items.Count} 件";
    }

    // ===== メンテナンス =====

    private void LoadMaintenance()
    {
        var reservation = _policy.SkipNextRestore;
        string? consumedId = AdminPolicy.ReadConsumedReservationId();
        bool active = reservation != null &&
                      !string.Equals(consumedId, reservation.Id, StringComparison.OrdinalIgnoreCase);

        _chkSkipNextRestore.Checked = active;
        _lblSkipStatus.Text = reservation == null
            ? "予約はありません。"
            : active
                ? $"予約中（{reservation.RequestedAtUtc.ToLocalTime():yyyy/MM/dd HH:mm} に予約）"
                : $"前回の予約（{reservation.RequestedAtUtc.ToLocalTime():yyyy/MM/dd HH:mm}）は使用済みです。";
    }

    private void SavePolicy()
    {
        _policy.Apps = _list.Items.Cast<ListViewItem>()
            .Select(i => (Item: i, App: (Candidate)i.Tag!))
            .Select(x => new AdminPolicy.AllowedApp
            {
                Key = x.App.Key,
                Name = x.App.Name,
                Source = x.App.Source,
                Allowed = x.Item.Checked
            })
            .ToList();

        var reservation = _policy.SkipNextRestore;
        bool active = reservation != null &&
                      !string.Equals(AdminPolicy.ReadConsumedReservationId(), reservation.Id, StringComparison.OrdinalIgnoreCase);
        if (_chkSkipNextRestore.Checked && !active)
        {
            _policy.SkipNextRestore = new AdminPolicy.MaintenanceReservation
            {
                RequestedAtUtc = DateTime.UtcNow,
                RequestedBy = System.Security.Principal.WindowsIdentity.GetCurrent().Name
            };
        }
        else if (!_chkSkipNextRestore.Checked && active)
        {
            _policy.SkipNextRestore = null;
        }

        try
        {
            _policy.Save();
            ExecutionLogger.Info(
                $"AdminConsole: 保存 allowed={_policy.Apps.Count(a => a.Allowed)}/{_policy.Apps.Count} " +
                $"skipNextRestore={(_policy.SkipNextRestore == null ? "なし" : _policy.SkipNextRestore.Id)} by={_policy.UpdatedBy}");
            LoadMaintenance();
            MessageBox.Show(this, "保存しました。", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AdminConsole: 保存に失敗", ex);
            MessageBox.Show(this, $"保存できませんでした。\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
