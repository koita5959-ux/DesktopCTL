namespace DesktopCTL
{
    internal sealed class UserActionRequiredDialog : Form
    {
        private UserActionRequiredDialog(IReadOnlyList<ExecutionNotice> notices)
        {
            Text = Program.DisplayName;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(720, 430);
            MinimumSize = new Size(600, 340);
            ShowInTaskbar = true;
            TopMost = true;

            var explanation = new Label
            {
                Dock = DockStyle.Top,
                Height = 72,
                Padding = new Padding(12, 12, 12, 4),
                Text = "次の項目は、対象アプリ内で利用者の判断が必要です。\r\n" +
                       "必要な操作を行った後に［再確認］を押してください。自動確認は一度だけ行います。"
            };

            var details = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Font = new Font("Yu Gothic UI", 10F),
                Text = string.Join(
                    Environment.NewLine + Environment.NewLine,
                    notices.Select(notice =>
                        $"Z順{notice.RecordedZOrder?.ToString() ?? "-"}  {notice.ApplicationName}" +
                        Environment.NewLine +
                        $"対象: {notice.Target}" + Environment.NewLine +
                        $"必要な操作: {notice.Reason}"))
            };

            var recheckButton = new Button
            {
                Text = "再確認",
                DialogResult = DialogResult.Retry,
                Size = new Size(110, 34)
            };
            var finishButton = new Button
            {
                Text = "このまま終了",
                DialogResult = DialogResult.Cancel,
                Size = new Size(110, 34)
            };
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 54,
                Padding = new Padding(8),
                FlowDirection = FlowDirection.RightToLeft
            };
            buttons.Controls.Add(finishButton);
            buttons.Controls.Add(recheckButton);

            Controls.Add(details);
            Controls.Add(explanation);
            Controls.Add(buttons);
            AcceptButton = recheckButton;
            CancelButton = finishButton;

            // 表示直前まで対象アプリのウインドウがアクティブなため、通常表示では
            // フォアグラウンド制限に阻まれ背面に隠れることがある（2026-09-14指摘）。
            Shown += (_, _) => WindowHelper.TryActivateWindowForInput(Handle);
        }

        public static bool RequestRecheck(IReadOnlyList<ExecutionNotice> notices)
        {
            var executionOverlays = Application.OpenForms
                .Cast<Form>()
                .Where(form => form is ExecutionOverlayForm or ExecutionOverlayStatusForm)
                .Where(form => form.Visible)
                .ToList();

            foreach (var overlay in executionOverlays)
                overlay.Hide();

            try
            {
                using var dialog = new UserActionRequiredDialog(notices);
                return dialog.ShowDialog() == DialogResult.Retry;
            }
            finally
            {
                foreach (var overlay in executionOverlays.Where(form => !form.IsDisposed))
                    overlay.Show();

                executionOverlays
                    .OfType<ExecutionOverlayStatusForm>()
                    .FirstOrDefault()
                    ?.BringToFront();
            }
        }
    }
}
