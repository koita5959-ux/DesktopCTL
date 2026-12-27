namespace DesktopCTL;

/// <summary>
/// 画面を、ほかの窓より確実に手前へ出す（2026-12-27 利用者の指示）。
/// 前に出すよう Windows に頼むだけでは断られることがあり、ほかの窓の下に隠れる（同日の実機で2回）。
/// 出している間だけ「常に手前」にし、終われば元に戻す。持ち主の画面（本体）も一緒に出し、並びは本体が後ろ、知らせが手前。
/// </summary>
internal static class FrontOrder
{
    // 同じ画面を重ねて手前にしたとき、先に終わったほうが「常に手前」を外したり、外し忘れたりしないように数える。
    private static readonly Dictionary<Form, (int Count, bool Original)> Held = new();

    /// <summary>form とその持ち主を手前に出す。戻り値を Dispose すると、ふつうの窓に戻る（位置は手前のまま）。</summary>
    public static IDisposable Hold(Form form, string context)
    {
        var chain = new List<Form>();
        for (Form? f = form; f != null && !chain.Contains(f); f = f.Owner)
            if (!f.IsDisposed && !f.Disposing) chain.Insert(0, f);
        foreach (var f in chain)
        {
            // 見えない窓（再現の処理など）は最小化を解かない。
            if (f.WindowState == FormWindowState.Minimized && f.ShowInTaskbar)
                f.WindowState = FormWindowState.Normal;
            Held[f] = Held.TryGetValue(f, out var now) ? (now.Count + 1, now.Original) : (1, f.TopMost);
            f.TopMost = true;
        }
        bool foreground = chain.Count > 0 && WindowHelper.TryActivateWindowForInput(chain[^1].Handle);
        ExecutionLogger.Info($"FrontOrder: 手前に出した {context} windows={chain.Count} foreground={foreground}");
        return new Releaser(chain);
    }

    /// <summary>
    /// 開いたままにする画面を手前に出す。5秒だけ「常に手前」にして、遅れて開くアプリの下に隠れないようにし、
    /// そのあとはふつうの窓に戻す（利用者がほかの窓を操作できるように）。
    /// </summary>
    public static void HoldBriefly(Form form, string context)
    {
        var hold = Hold(form, context);
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        void End() { timer.Stop(); timer.Dispose(); hold.Dispose(); }
        timer.Tick += (_, _) => End();
        form.FormClosed += (_, _) => End();
        timer.Start();
    }

    private sealed class Releaser : IDisposable
    {
        private List<Form>? _chain;
        public Releaser(List<Form> chain) => _chain = chain;

        public void Dispose()
        {
            foreach (var f in _chain ?? new())
            {
                if (!Held.TryGetValue(f, out var now)) continue;
                if (now.Count > 1) { Held[f] = (now.Count - 1, now.Original); continue; }
                Held.Remove(f);
                if (!f.IsDisposed && !f.Disposing) f.TopMost = now.Original;
            }
            _chain = null;
        }
    }
}

/// <summary>
/// 知らせの窓。Windows Forms の同じ名前のものより、こちらが使われる。DesktopCTL の中で MessageBox.Show と書けば、
/// どこから出しても、持ち主の画面ごと手前に出て、閉じるまで隠れない（出す場所ごとの付け忘れをなくすため）。
/// </summary>
internal static class MessageBox
{
    public static DialogResult Show(string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon) =>
        Show(null, text, caption, buttons, icon);

    public static DialogResult Show(IWin32Window? owner, string text, string caption, MessageBoxButtons buttons, MessageBoxIcon icon,
        MessageBoxDefaultButton defaultButton = MessageBoxDefaultButton.Button1)
    {
        var form = owner as Form ?? (owner as Control)?.FindForm();
        if (form is { IsDisposed: false, Disposing: false })
        {
            using var hold = FrontOrder.Hold(form, "知らせ");
            return System.Windows.Forms.MessageBox.Show(owner, text, caption, buttons, icon, defaultButton);
        }
        // 持ち主がないとき（画面を開く前など）は、見えない窓を持ち主にして手前に出す。
        using var temporary = new Form
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(1, 1),
            ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None, Opacity = 0, Text = string.Empty
        };
        temporary.Show();
        using var temporaryHold = FrontOrder.Hold(temporary, "知らせ（持ち主なし）");
        return System.Windows.Forms.MessageBox.Show(temporary, text, caption, buttons, icon, defaultButton);
    }
}
