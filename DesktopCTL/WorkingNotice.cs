using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 固定・解除の間、今していることと経過時間を画面の中央に出す（2026-12-24利用者報告：タスクバーが戻ったあと、
/// 画面が10〜20秒動かず、フリーズと誤認されやすい）。工程の文は ExplorerRestarter.Stage を読む。
/// 工程が空になったら隠れる（結果のお知らせに重ならないように）。途中でやめるボタンは置かない
/// （エクスプローラーを終わらせたあとは、途中で止めると元に戻せないため）。
/// </summary>
internal sealed class WorkingNotice : Form
{
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private readonly Label _stage;
    private readonly Label _time;

    public WorkingNotice(string title)
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        ShowInTaskbar = false;
        TopMost = true;
        BackColor = Color.FromArgb(0x3F, 0x5F, 0x55);
        ForeColor = Color.White;
        ClientSize = new Size(520, 150);

        Label Line(string text, float size, int top, int height) => new()
        {
            Text = text, Font = new Font("Yu Gothic UI", size), AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter, Bounds = new Rectangle(10, top, 500, height)
        };
        _stage = Line(string.Empty, 11F, 50, 28);
        _time = Line(string.Empty, 10F, 80, 24);
        Controls.Add(Line(title, 14F, 12, 34));
        Controls.Add(_stage);
        Controls.Add(_time);
        Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee, MarqueeAnimationSpeed = 30, Bounds = new Rectangle(40, 116, 440, 12) });
        _timer.Tick += (_, _) => UpdateText();
        _timer.Start();
        UpdateText();
    }

    // 前に出しても、入力の先を奪わない。
    protected override bool ShowWithoutActivation => true;

    private void UpdateText()
    {
        string? stage = ExplorerRestarter.Stage;
        Visible = stage != null;
        _stage.Text = stage ?? string.Empty;
        _time.Text = $"動いています　{_elapsed.Elapsed.TotalSeconds:0} 秒";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
