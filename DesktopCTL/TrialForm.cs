using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 「試して直す」で、試している間だけ出す小さい窓（docs/企画_試して直す/設計企画書.md 3章 02）。
/// いつもの仕事をしてもらい、うまくいかないときは「困った」を押してもらう。詳しいことは、あとで管理者が答える。
/// 止まったものは見守り役と Windows の記録から読み、ここでは新しく窓を開いたアプリと「困った」だけを覚える。
/// </summary>
internal sealed class TrialForm : Form
{
    /// <summary>窓の題名。見守り役の知らせが、この窓の上へ出るための目印にもなる。</summary>
    public const string Caption = "DesktopCTL 試しています";

    public const string ReasonDone = "試し終わる", ReasonReleased = "固定が解除された";

    private readonly TrialRecord _trial;
    private readonly AdminPolicy _policy;
    private readonly Label _state;
    private readonly Label _guide;
    private readonly Button _btnTrouble;
    private readonly Button _btnEnd;
    private readonly ContextMenuStrip _menu = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly HashSet<(IntPtr, uint)> _seen = new();
    private readonly Dictionary<(IntPtr, uint), int> _unresolved = new();
    private readonly DateTime _policyTime = File.GetLastWriteTimeUtc(AdminPolicy.PolicyPath);
    private readonly ToolStripLabel _menuTitle = new("何に困りましたか？") { ForeColor = Color.DimGray };
    private DateTime _noticeTime;
    private int _stopped, _round;
    private uint _lastPid;
    private DateTime _pressedAt, _guideUntil;
    private string _pressedApp = string.Empty;
    private bool _ending;

    /// <summary>試しが終わった（理由）。窓は、呼び出し元が閉じる。</summary>
    public event Action<string>? Ended;

    protected override bool ShowWithoutActivation => true;

    private const string GuideText = "いつもの仕事をしてください。うまくいかないときは「困った」へ。";

    public TrialForm(TrialRecord trial, AdminPolicy policy)
    {
        _trial = trial;
        _policy = policy;
        Text = Caption;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        ShowIcon = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.White;
        Font = new Font("Meiryo UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        _state = new Label { AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4), Text = "試しています" };
        _guide = new Label { AutoSize = true, Margin = new Padding(0, 0, 0, 10), Text = GuideText, MinimumSize = new Size(400, 0), MaximumSize = new Size(400, 0) };
        _btnTrouble = new Button { Text = "困った", Size = new Size(110, 32), Margin = new Padding(0) };
        _btnEnd = new Button { Text = "試し終わる", Size = new Size(130, 32), Margin = new Padding(0), Anchor = AnchorStyles.Right };
        MainForm.Guide(_btnEnd, true);
        var buttons = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, AutoSize = true, Width = 400, MinimumSize = new Size(400, 0), Margin = new Padding(0) };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        buttons.Controls.Add(_btnTrouble, 0, 0);
        buttons.Controls.Add(_btnEnd, 1, 0);
        var page = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(14, 12, 14, 12) };
        page.Controls.Add(_state);
        page.Controls.Add(_guide);
        page.Controls.Add(buttons);
        Controls.Add(page);

        _menu.Font = Font;
        _menu.ShowImageMargin = false;
        _menu.Items.Add(_menuTitle);
        _menu.Items.Add(new ToolStripSeparator());
        foreach (var kind in Enum.GetValues<TrialRecord.TroubleKind>())
            _menu.Items.Add(TrialRecord.TroubleText(kind), null, (_, _) => AddTrouble(kind));
        _btnTrouble.Click += (_, _) =>
        {
            // 覚えるのは、押したとき。選んでいる間の時間は数えない。
            _pressedAt = DateTime.Now;
            _pressedApp = _lastPid == 0 ? string.Empty : NameOf(_lastPid);
            _menu.Show(_btnTrouble, new Point(0, 0), ToolStripDropDownDirection.AboveRight);
        };
        _btnEnd.Click += (_, _) => End(ReasonDone);
        _timer.Tick += (_, _) => Poll();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);
        // 始めた時点で開いていた窓は、数えない。
        foreach (var (window, pid, _) in AppWindows()) _seen.Add((window, pid));
        ExecutionLogger.Info($"Trial: 始めた 開いていた窓={_seen.Count}");
        UpdateState();
        _timer.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_ending)
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "試しを終えますか？", Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                End(ReasonDone);
            return;
        }
        _timer.Stop();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }

    private void End(string reason)
    {
        if (_ending) return;
        _ending = true;
        _timer.Stop();
        Observe();
        _trial.EndedAt = _trial.LastSeenAt = DateTime.Now;
        _btnTrouble.Enabled = _btnEnd.Enabled = false;
        _guide.Text = "結果をまとめています…";
        ExecutionLogger.Info($"Trial: 終わる 理由={reason} 分={_trial.Minutes} 困った={_trial.Troubles.Count} 新しい窓=[{string.Join(", ", _trial.Windows.Select(w => $"{w.Name}×{w.Count}"))}]");
        Ended?.Invoke(reason);
    }

    private void AddTrouble(TrialRecord.TroubleKind kind)
    {
        if (_ending) return;
        _trial.Troubles.Add(new TrialRecord.Trouble { At = _pressedAt, Kind = kind, App = _pressedApp });
        _trial.LastSeenAt = DateTime.Now;
        TrialLog.Put(_trial);
        ExecutionLogger.Info($"Trial: 困った {TrialRecord.TroubleText(kind)} 押した時刻={_pressedAt:HH:mm:ss.fff} 使っていたアプリ={_pressedApp}");
        _guide.Text = "受け付けました。そのまま、続けてください。";
        _guideUntil = DateTime.Now.AddSeconds(5);
        UpdateState();
    }

    // ===== 見回り =====

    private void Poll()
    {
        try
        {
            Observe();
            if (++_round % 4 == 0)
            {
                CountStopped();
                if (File.GetLastWriteTimeUtc(AdminPolicy.PolicyPath) != _policyTime && AdminPolicy.Load() is { StartupFixed: false })
                {
                    End(ReasonReleased);
                    return;
                }
            }
            if (_round % 40 == 0)
            {
                _trial.LastSeenAt = DateTime.Now;
                TrialLog.Put(_trial);
            }
            if (_guideUntil != default && DateTime.Now > _guideUntil)
            {
                _guide.Text = GuideText;
                _guideUntil = default;
            }
            UpdateState();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Trial: 見回りに失敗", ex);
        }
    }

    private void UpdateState()
    {
        int minutes = (int)(DateTime.Now - _trial.StartedAt).TotalMinutes;
        string text = $"試しています　{minutes}分　止まったもの {_stopped}件　困った {_trial.Troubles.Count}件";
        if (_state.Text != text) _state.Text = text;
    }

    private void CountStopped()
    {
        var time = File.Exists(NoticeLog.FilePath) ? File.GetLastWriteTimeUtc(NoticeLog.FilePath) : default;
        if (time == _noticeTime) return;
        _noticeTime = time;
        _stopped = NoticeLog.Read().Where(n => n.At >= _trial.StartedAt && n.Kind != NoticeLog.KindScreen && !n.Auto)
            .Select(n => n.Target.Length > 0 ? n.Target : n.WindowTitle).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    }

    /// <summary>手前の窓と、新しく開いた窓を見る。</summary>
    private void Observe()
    {
        var front = NativeMethods.GetForegroundWindow();
        if (front != IntPtr.Zero && !IsShell(ClassOf(front)))
        {
            NativeMethods.GetWindowThreadProcessId(front, out uint pid);
            if (pid != 0 && pid != (uint)Environment.ProcessId && !IsOurs(pid)) _lastPid = pid;
        }
        foreach (var (window, pid, title) in AppWindows())
        {
            if (_seen.Contains((window, pid))) continue;
            string? key = KeyOf(window, pid, title);
            if (key == null)
            {
                // ストアアプリは、枠が先に出て、中身があとから入る。少し待ってから、もう一度見る。
                int tries = _unresolved[(window, pid)] = _unresolved.GetValueOrDefault((window, pid)) + 1;
                if (tries >= 10) _seen.Add((window, pid));
                continue;
            }
            _seen.Add((window, pid));
            if (_trial.Windows.FirstOrDefault(w => w.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } same) same.Count++;
            else
                _trial.Windows.Add(new TrialRecord.Opened { Key = key, Name = NameOf(key), Count = 1, FirstAt = DateTime.Now });
            ExecutionLogger.Detail(() => $"Trial: 窓が開いた {key}「{SystemLogRecorder.OneLine(title, 100)}」");
        }
    }

    // ===== 窓とアプリ =====

    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe", "PickerHost.exe", "OpenWith.exe", "consent.exe" };

    private static bool IsShell(string cls) => cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "Shell_SystemDialogProxy" or "XamlExplorerHostIslandWindow";

    private static bool IsOurs(uint pid) =>
        AppObserver.PathOf((int)pid) is { } path && AppComposition.SamePath(path, Environment.ProcessPath ?? Application.ExecutablePath);

    /// <summary>ふつうのアプリの窓（題名があり、見えていて、ほかの窓の子ではないもの）。</summary>
    private static List<(IntPtr Window, uint Pid, string Title)> AppWindows()
    {
        var result = new List<(IntPtr, uint, string)>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd) || GetWindow(hWnd, 4 /* GW_OWNER */) != IntPtr.Zero || NativeMethods.GetWindowTextLength(hWnd) == 0) return true;
            if (NativeMethods.DwmGetWindowAttribute(hWnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            if ((NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64() & NativeMethods.WS_EX_TOOLWINDOW) != 0 || IsShell(ClassOf(hWnd))) return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId) return true;
            var title = new StringBuilder(256);
            NativeMethods.GetWindowText(hWnd, title, title.Capacity);
            result.Add((hWnd, pid, title.ToString()));
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>窓のアプリを、許可の一覧と同じ形の鍵にする。関係のないものは空、まだ分からなければ null。</summary>
    private static string? KeyOf(IntPtr window, uint pid, string title)
    {
        string? path = AppObserver.PathOf((int)pid);
        if (path == null) return null;
        string file = Path.GetFileName(path);
        if (Skip.Contains(file) || IsOurs(pid)) return path;
        if (WindowsApplicationSupport.ResolveWindowAppUserModelId(window, (int)pid, Path.GetFileNameWithoutExtension(path), title) is { } id && id.Contains('!'))
            return id;
        if (!file.Equals("ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase)) return path;
        // 枠の中の、アプリ自身の窓を探す。
        string? inner = null;
        EnumChildWindows(window, (child, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(child, out uint owner);
            if (owner == pid || owner == 0) return true;
            inner = WindowsApplicationSupport.ResolveWindowAppUserModelId(child, (int)owner, string.Empty, string.Empty);
            return inner == null;
        }, IntPtr.Zero);
        return inner;
    }

    private string NameOf(uint pid) =>
        AppObserver.PathOf((int)pid) is not { } path ? string.Empty
        : Path.GetFileName(path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) ? "エクスプローラー" : NameOf(path);

    private string NameOf(string key) =>
        AppCatalog.FamilyOf(key) is { } family
            ? _policy.Apps.FirstOrDefault(a => family.Equals(AppCatalog.FamilyOf(a.Key), StringComparison.OrdinalIgnoreCase))?.Name ?? family.Split('_')[0]
            : BlockedAppLog.NameOf(key, false, _policy);

    private static string ClassOf(IntPtr hWnd)
    {
        var text = new StringBuilder(256);
        NativeMethods.GetClassName(hWnd, text, text.Capacity);
        return text.ToString();
    }

    /// <summary>この窓が右下に出ていれば、その上の端。見守り役（別のプログラム）が呼ぶ。</summary>
    public static int? TopOnScreen(Rectangle area)
    {
        IntPtr window = FindWindow(null, Caption);
        return window != IntPtr.Zero && NativeMethods.IsWindowVisible(window) && NativeMethods.GetWindowRect(window, out var r) &&
               r.Right > area.Right - 600 && r.Bottom > area.Bottom - 700 && r.Top > area.Top + 200 ? r.Top : null;
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string? className, string windowName);
}
