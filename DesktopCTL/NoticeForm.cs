namespace DesktopCTL;

/// <summary>
/// 固定中の知らせ（2026-12-28利用者合意）。パートさんが撮って管理者へ渡せば、その1枚で管理者が直せるように作る。
/// 閉じるまで残し、作業のじゃまをしないよう、入力中の窓から前面を奪わずに右下へ出す。
/// </summary>
internal sealed class NoticeForm : Form
{
    /// <summary>窓の題名。Program.ShowExistingInstance が、本体の画面と見分けるのにも使う。</summary>
    public const string Caption = "DesktopCTL からのお知らせ";

    private readonly bool _quiet;
    protected override bool ShowWithoutActivation => _quiet;

    /// <summary>OK で閉じたか（右上の × で閉じたときは false）。</summary>
    public bool Accepted { get; private set; }

    private readonly int _step;

    /// <param name="quiet">前面を奪わずに右下へ出す（見守り役）。false なら、画面の中央へふつうに出す（撮りなおし）。</param>
    /// <param name="step">すでに出ている知らせの数。その分だけ、左上へずらして重ねる。</param>
    public NoticeForm(NoticeLog.Entry entry, bool quiet, int step = 0)
    {
        _quiet = quiet;
        _step = step;
        Text = Caption;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowInTaskbar = false;
        BackColor = Color.White;
        Font = new Font("Yu Gothic UI", 10F);
        AutoScaleMode = AutoScaleMode.Dpi;
        TopMost = quiet;
        StartPosition = quiet ? FormStartPosition.Manual : FormStartPosition.CenterParent;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        const int width = 500;
        var page = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(18, 14, 18, 14) };
        Label Line(string text, float size = 10F, FontStyle style = FontStyle.Regular, string color = "#222222", int bottom = 10)
        {
            var font = new Font("Yu Gothic UI", size, style);
            Disposed += (_, _) => font.Dispose();
            var label = new Label
            {
                Text = text, Font = font, ForeColor = ColorTranslator.FromHtml(color), AutoSize = true,
                MaximumSize = new Size(width, 0), Margin = new Padding(0, 0, 0, bottom), UseMnemonic = false
            };
            page.Controls.Add(label);
            return label;
        }

        Line(Heading(entry), 13F, FontStyle.Bold);
        Line(entry.Decided ? "管理者が確認済みです。" : "理由：" + (entry.Opened.Length > 0 ? $"このファイルやアプリが使う「{entry.Name}」が、止まりました。" : "") + entry.Reason +
             (entry.Also.Count > 0 ? "\nほかに止まったもの：" + string.Join("、", entry.Also) : ""));
        string after = quiet ? "OK を押してください。DesktopCTL が開きます。" : "閉じて、作業を続けられます。";
        var ask = Line(entry.Decided
            ? "閉じて、作業を続けてください。\nあなたの操作の間違いではありません。"
            : "この画面を撮って、管理者に渡してください（Windows ＋ Shift ＋ S）。\n撮ったら" + after + "\nあなたの操作の間違いではありません。", bottom: 12);
        ask.BackColor = ColorTranslator.FromHtml("#E3EEEA");
        ask.Padding = new Padding(10, 8, 10, 8);
        ask.MinimumSize = new Size(width, 0);
        if (!entry.Decided)
        {
            Line("管理者の方へ", 9.5F, FontStyle.Bold, bottom: 2);
            Line(entry.Fix, 9.5F, bottom: 8);
        }
        Line($"{entry.At:yyyy/MM/dd HH:mm:ss}　アカウント {entry.Account}　PC {entry.Pc}　{entry.Version}" +
             (entry.Opened.Length > 0 ? "\n開いたもの：" + entry.Opened : "") +
             (entry.Target.Length > 0 ? "\n" + entry.Target : "") +
             (entry.WindowTitle.Length > 0 ? $"\nWindows の表示：「{entry.WindowTitle}」" : ""), 8.5F, color: "#666666");
        var close = new Button { Text = quiet && !entry.Decided ? "OK" : "閉じる", Size = new Size(110, 32), Anchor = AnchorStyles.Right, Margin = new Padding(0) };
        close.Click += (_, _) => { Accepted = true; Close(); };
        page.Controls.Add(close);
        // Esc で DesktopCTL が開いてしまわないよう、見守り役の知らせでは割り当てない。
        if (!quiet) CancelButton = close;
        Controls.Add(page);
    }

    private static string Heading(NoticeLog.Entry entry) => entry.Kind switch
    {
        NoticeLog.KindApp when entry.Opened.Length > 0 && !entry.Decided => Irregularity.Quote(entry.Opened) + (entry.WindowTitle.Length > 0 ? "を開けませんでした" : "を開きましたが、途中で止まったものがあります"),
        NoticeLog.KindApp when entry.Decided => $"「{entry.Name}」は、使わないことに決めてあります",
        NoticeLog.KindApp or NoticeLog.KindBack => $"「{entry.Name}」は、このPCでは止めてあります",
        NoticeLog.KindScreen => $"「{entry.Name}」を開けませんでした",
        _ => "Windows が、アプリを止めた知らせを出しています"
    };

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_quiet) return;
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        // 「試して直す」の小さい窓が出ていれば、その上に置く（重ねない）。
        int bottom = TrialForm.TopOnScreen(area) ?? area.Bottom;
        int shift = _step * 32;
        Location = new Point(Math.Max(area.Left, area.Right - Width - 16 - shift), Math.Max(area.Top, bottom - Height - 16 - shift));
    }
}
