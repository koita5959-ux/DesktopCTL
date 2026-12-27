using System.Drawing.Drawing2D;

namespace DesktopCTL;

/// <summary>「仕事の範囲」のサブ画面（アプリごとに決める・見てよいサイト）と、共通の部品。</summary>
public partial class MainForm
{
    private static readonly Color NoticeColor = ColorTranslator.FromHtml("#FFF6E6");

    /// <summary>🔒 の絵。絵文字はPCによって形が変わり、色も付かないため、自分で描く。</summary>
    private static Bitmap LockImage(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float u = size / 16F;
        using (var pen = new Pen(ColorTranslator.FromHtml("#666666"), 1.8F * u))
        {
            g.DrawArc(pen, 4.6F * u, 1.6F * u, 6.8F * u, 7F * u, 180, 180);
            g.DrawLine(pen, 4.6F * u, 5F * u, 4.6F * u, 8F * u);
            g.DrawLine(pen, 11.4F * u, 5F * u, 11.4F * u, 8F * u);
        }
        using (var body = new SolidBrush(ColorTranslator.FromHtml("#D9A128")))
            g.FillRectangle(body, 2.6F * u, 7F * u, 10.8F * u, 7.6F * u);
        using (var hole = new SolidBrush(ColorTranslator.FromHtml("#5A4210")))
            g.FillEllipse(hole, 6.8F * u, 9.4F * u, 2.4F * u, 2.8F * u);
        return bmp;
    }

    /// <summary>知らせの枠。</summary>
    private static Label NoticeLabel() => new()
    {
        UseMnemonic = false, AutoSize = true, MaximumSize = new Size(760, 0), Padding = new Padding(10, 8, 10, 8), Margin = new Padding(0, 0, 0, 8),
        BackColor = NoticeColor, BorderStyle = BorderStyle.FixedSingle, Visible = false
    };

    private static Form SubForm(string title, Size size) => new()
    {
        Text = title, StartPosition = FormStartPosition.CenterParent, Size = size, MinimumSize = new Size(620, 380), MinimizeBox = false, ShowInTaskbar = false
    };

    private static TableLayoutPanel SubPage(Form form, params (Control Control, bool Fill)[] rows)
    {
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = rows.Length, Padding = new Padding(16) };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows.Length; i++)
        {
            page.RowStyles.Add(rows[i].Fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
            if (rows[i].Fill) rows[i].Control.Dock = DockStyle.Fill;
            page.Controls.Add(rows[i].Control, 0, i);
        }
        form.Controls.Add(page);
        return page;
    }

    /// <summary>サブ画面「アプリごとに決める」。change は、できなければ理由の文を返す。</summary>
    private Form AppDecideForm(Func<List<WorkRangeApps.Row>> rows, Func<string, bool, string?> change, bool tested)
    {
        var form = SubForm("アプリごとに決める", new Size(860, 620));
        form.Font = Font;
        var list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, ShowGroups = true, Margin = new Padding(0, 0, 0, 8) };
        list.Columns.Add("アプリ", 280);
        list.Columns.Add("扱い", 110);
        list.Columns.Add("どこから", 390);
        var images = new ImageList { ImageSize = new Size(16, 16), ColorDepth = ColorDepth.Depth32Bit };
        images.Images.Add(LockImage(16));
        list.SmallImageList = images;
        form.Disposed += (_, _) => images.Dispose();
        var bold = new Font(Font, FontStyle.Bold);
        form.Disposed += (_, _) => bold.Dispose();
        var btnUse = PageButton("使える", 90);
        var btnStop = PageButton("使えない", 90);
        var btnClose = PageButton("閉じる", 100);
        btnClose.DialogResult = DialogResult.OK;
        form.CancelButton = btnClose;
        var note = Note("錠の絵が付いたアプリは、記録した画面で使っているため「使えない」にできません。" +
            (tested ? "" : "\n※起動テストをしていないため、分かるのは記録した画面のアプリそのものだけです。") +
            "\n設定・コマンドなど、制限を外せるものはここには出しません（変えるのは「アプリの許可」です）。");
        SubPage(form, (note, false), (list, true),
            (ButtonRow(new Label { Text = "選んだアプリを", AutoSize = true, Margin = new Padding(0, 8, 8, 0) }, btnUse, btnStop, btnClose), false));

        List<WorkRangeApps.Row> Selected() => list.SelectedItems.Cast<ListViewItem>().Select(i => (WorkRangeApps.Row)i.Tag!).ToList();
        void UpdateButtons()
        {
            var selected = Selected();
            btnUse.Enabled = selected.Any(r => !r.Usable && r.CanChange);
            btnStop.Enabled = selected.Any(r => r.Usable && r.CanChange);
        }
        void Fill()
        {
            var keep = Selected().Select(r => r.Key).ToHashSet();
            int top = list.TopItem?.Index ?? 0;
            list.BeginUpdate();
            list.Items.Clear();
            list.Groups.Clear();
            var groups = WorkRangeApps.Bundles.Select(b => b.Title).Append(WorkRangeApps.WindowsTitle).Append(WorkRangeApps.RemoteTitle)
                .ToDictionary(t => t, t => new ListViewGroup(t, t));
            list.Groups.AddRange(groups.Values.ToArray());
            foreach (var row in rows().OrderBy(r => Array.FindIndex(WorkRangeApps.Bundles, b => b.Title == r.Title) is >= 0 and var i ? i : 9)
                         .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var item = new ListViewItem(row.Name, row.Locked ? 0 : -1) { Tag = row, UseItemStyleForSubItems = false, Group = groups[row.Title] };
                item.SubItems.Add(row.Usable ? "使える" : "使えない", !row.CanChange ? UndecidedColor : row.Usable ? UsableColor : ForbidColor, list.BackColor, bold);
                item.SubItems.Add(row.From, UndecidedColor, list.BackColor, Font);
                item.Selected = keep.Contains(row.Key);
                list.Items.Add(item);
            }
            list.EndUpdate();
            if (top > 0 && top < list.Items.Count) list.EnsureVisible(Math.Min(top + 10, list.Items.Count - 1));
            UpdateButtons();
        }
        void Set(bool usable)
        {
            foreach (var row in Selected().Where(r => r.Usable != usable && r.CanChange))
                if (change(row.Key, usable) is { } why)
                {
                    MessageBox.Show(form, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    break;
                }
            Fill();
        }
        list.SelectedIndexChanged += (_, _) => UpdateButtons();
        btnUse.Click += (_, _) => Set(true);
        btnStop.Click += (_, _) => Set(false);
        form.Load += (_, _) => Fill();
        return form;
    }

    /// <summary>サブ画面「見てよいサイト」。</summary>
    private Form SitesForm(IReadOnlyList<WorkRangePlan.RecordedSite> recorded, Func<List<string>> added, Action<string, bool> change, bool limited)
    {
        var form = SubForm("見てよいサイト", new Size(720, 480));
        form.Font = Font;
        var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, Margin = new Padding(0, 0, 0, 8) };
        list.Columns.Add("サイト", 280);
        list.Columns.Add("どこから", 370);
        var text = new TextBox { Width = 330, PlaceholderText = "example.co.jp　または　https://… を貼り付け", Margin = new Padding(0, 5, 8, 0) };
        var btnAdd = PageButton("足す", 80);
        var btnRemove = PageButton("外す", 80);
        var btnClose = PageButton("閉じる", 100);
        btnClose.DialogResult = DialogResult.OK;
        form.CancelButton = btnClose;
        SubPage(form,
            (Note((limited ? "「記録した画面にないサイトを見る」のチェックを外してあるため、次のサイトだけが見られます。"
                    : "「記録した画面にないサイトを見る」のチェックを外したときに、見られるサイトです（今は、どのサイトも見られます）。") +
                  "\n同じ名前で終わるサイトも含みます（example.co.jp を足すと、mail.example.co.jp も見られます）。" +
                  "\nサインインの途中で別のサイトへ移るものは、そこで止まります。止まったサイトの名前を、ここへ足してください。", gray: false), false),
            (list, true), (ButtonRow(text, btnAdd), false), (ButtonRow(btnRemove, btnClose), false));

        void Fill()
        {
            list.Items.Clear();
            foreach (var g in recorded.GroupBy(s => s.Host, StringComparer.OrdinalIgnoreCase))
                list.Items.Add(new ListViewItem(new[] { g.Key, $"記録した画面（{string.Join("、", g.Select(s => s.Name).Distinct())}）" }));
            foreach (var host in added().Where(h => !recorded.Any(s => s.Host.Equals(h, StringComparison.OrdinalIgnoreCase))))
                list.Items.Add(new ListViewItem(new[] { host, "足したサイト" }) { Tag = host });
            btnRemove.Enabled = false;
        }
        list.SelectedIndexChanged += (_, _) => btnRemove.Enabled = list.SelectedItems.Count == 1 && list.SelectedItems[0].Tag != null;
        btnAdd.Click += (_, _) =>
        {
            if (WorkRangeApps.SiteOf(text.Text) is not { } host)
            {
                MessageBox.Show(form, "サイトの名前として読めません。\n\n例：example.co.jp　または、ブラウザーの上に出ている https:// で始まる文字を貼り付けてください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            change(host, true);
            text.Clear();
            Fill();
        };
        text.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            btnAdd.PerformClick();
        };
        btnRemove.Click += (_, _) =>
        {
            if (list.SelectedItems.Count != 1 || list.SelectedItems[0].Tag is not string host) return;
            change(host, false);
            Fill();
        };
        form.Load += (_, _) => Fill();
        return form;
    }
}
