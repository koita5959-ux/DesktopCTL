namespace DesktopCTL
{
    /// <summary>実行中、デスクトップ全体を覆う半透明の背景オーバーレイ。</summary>
    internal sealed class ExecutionOverlayForm : Form
    {
        public ExecutionOverlayForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            Opacity = 0.68;
            Bounds = SystemInformation.VirtualScreen;
        }
    }

    internal sealed class ExecutionOverlayStatusForm : Form
    {
        private readonly Button _cancelButton;
        private readonly Label _titleLabel;
        private readonly Label _measuredWaitLabel;
        private readonly Label _stabilityWaitRemainingLabel;
        private readonly Label _stepLabel;
        private readonly Label _progressLabel;
        private readonly ProgressBar _progressBar;
        private readonly Label _detailLabel;

        public event EventHandler? CancelRequested;

        public ExecutionOverlayStatusForm(string title = "復元中")
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.FromArgb(24, 24, 24);
            Size = new Size(280, 174);

            _titleLabel = new Label
            {
                AutoSize = true,
                Text = title,
                ForeColor = Color.White,
                Font = new Font("メイリオ", 18f, FontStyle.Bold),
                BackColor = Color.Transparent
            };

            // Step1のウインドウ安定待ちで決定した静止待ち時間（バッチ全体の目標値）の
            // 表示。「復元中」の右に小さい文字で添える（2026-09-12改訂）。
            // 決定するまでは空欄、決定後は実行完了まで表示し続ける（途中で延長された
            // 場合は延長後の値に更新される）。
            _measuredWaitLabel = new Label
            {
                AutoSize = true,
                Text = string.Empty,
                ForeColor = Color.FromArgb(180, 180, 180),
                Font = new Font("メイリオ", 8f),
                BackColor = Color.Transparent
            };

            int titleGroupWidth = _titleLabel.PreferredSize.Width + 4 + _measuredWaitLabel.PreferredSize.Width;
            _titleLabel.Location = new Point(30 + Math.Max(0, (220 - titleGroupWidth) / 2), 12);
            _measuredWaitLabel.Location = new Point(
                _titleLabel.Right + 4,
                _titleLabel.Top + _titleLabel.Height - _measuredWaitLabel.Height);

            // 算出値を実際に静止待ちへ使っている間だけ、その残り秒数を直下へ表示する。
            // 表示は数値だけとし、待機していない間は隠す。
            _stabilityWaitRemainingLabel = new Label
            {
                AutoSize = true,
                Text = string.Empty,
                Visible = false,
                ForeColor = Color.FromArgb(180, 180, 180),
                Font = new Font("メイリオ", 8f),
                BackColor = Color.Transparent,
                Location = new Point(_measuredWaitLabel.Left, _measuredWaitLabel.Bottom - 1)
            };

            // ステップ表記は_titleLabelの約半分のフォントサイズ。
            // ステップ番号はテスト用の暫定表示であり、細かな内訳(例：2.3)は
            // 開発中の観測目的で今だけ表示するもの。
            _stepLabel = new Label
            {
                AutoSize = false,
                Text = string.Empty,
                ForeColor = Color.FromArgb(200, 200, 200),
                Font = new Font("メイリオ", 9f),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent,
                Size = new Size(220, 18),
                Location = new Point(30, 46)
            };

            // 状況抽出の進捗インジケータ（マーキー→本数カウント表示に切り替わる進捗バー）
            // と同じ部品を、実行中ダイアログでも使えるようにしたもの。既定では非表示。
            _progressLabel = new Label
            {
                AutoSize = false,
                Text = string.Empty,
                Visible = false,
                ForeColor = Color.FromArgb(200, 200, 200),
                Font = new Font("メイリオ", 8f),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent,
                Size = new Size(220, 16),
                Location = new Point(30, 64)
            };

            _progressBar = new ProgressBar
            {
                Visible = false,
                Style = ProgressBarStyle.Continuous,
                Size = new Size(220, 10),
                Location = new Point(30, 82)
            };

            // 閉じる処理で、見つかったウインドウ数や現在のウインドウ数を添える行。既定では非表示。
            _detailLabel = new Label
            {
                AutoSize = false,
                Text = string.Empty,
                Visible = false,
                ForeColor = Color.FromArgb(200, 200, 200),
                Font = new Font("メイリオ", 8f),
                TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.Transparent,
                Size = new Size(240, 16),
                Location = new Point(20, 97)
            };

            _cancelButton = new Button
            {
                Text = "中断",
                Size = new Size(132, 40),
                Font = new Font("メイリオ", 9f),
                BackColor = Color.FromArgb(244, 244, 244),
                ForeColor = Color.Black,
                UseVisualStyleBackColor = false,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(74, 120)
            };
            _cancelButton.FlatAppearance.BorderSize = 0;
            _cancelButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(225, 225, 225);
            _cancelButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 235, 235);
            _cancelButton.Click += (_, _) =>
            {
                // ExecutionLoggerは全呼び出し元で単一ロックを共有する（実行本体の
                // バックグラウンドスレッドも同じロックで書き込む）。実機で実行側の
                // ログ書き込みが一時的に詰まった際、ここのログ呼び出しを先に置いていたため
                // 中止の実処理(CancelRequested)自体が呼ばれず、中止が一切効かなくなる
                // 不具合が発生した（2026-09-12指摘）。中止の実処理を必ず最初に行う。
                SetCancelingState();
                CancelRequested?.Invoke(this, EventArgs.Empty);
                // ログのロック待ちでUIスレッドと中断表示を止めない。
                _ = Task.Run(() => ExecutionLogger.Warn("Execution cancel requested by user"));
            };

            Controls.Add(_cancelButton);
            Controls.Add(_titleLabel);
            Controls.Add(_measuredWaitLabel);
            Controls.Add(_stabilityWaitRemainingLabel);
            Controls.Add(_stepLabel);
            Controls.Add(_progressLabel);
            Controls.Add(_progressBar);
            Controls.Add(_detailLabel);

            // 「中断」ボタンをEscapeキーでも押せるようにする。UIスレッド自体が
            // 応答を止めている間はメッセージループが動かないため効かないが、
            // バックグラウンド待機中など応答可能な状態では中断手段になる。
            CancelButton = _cancelButton;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            CenterToVirtualScreen();
            Activate();
        }

        /// <summary>
        /// 実機テストでの観測用に常時最前面へ置き直す。新しく起動したアプリのウインドウに
        /// 一時的に隠れることがあるため、フォーカスは奪わずZ順序だけを最前面へ戻す
        /// （SWP_NOACTIVATE。フォーカスを奪うとStep3・Step4の配置操作やUAC・保存確認等の
        /// ダイアログ操作を妨げるおそれがあるため、ここでは最小限のZ順序変更だけに留める。
        /// 2026-09-10指摘）。
        /// </summary>
        public void ReassertTopMost()
        {
            if (InvokeRequired)
            {
                BeginInvoke(ReassertTopMost);
                return;
            }

            if (!IsHandleCreated || IsDisposed || !Visible)
                return;

            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_TOPMOST,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        }

        public void SetCancelingState()
        {
            if (InvokeRequired)
            {
                BeginInvoke(SetCancelingState);
                return;
            }

            _titleLabel.Text = "中断中";
            _cancelButton.Enabled = false;
        }

        public void SetMeasuredWaitText(string measuredWaitText)
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetMeasuredWaitText(measuredWaitText));
                return;
            }

            _measuredWaitLabel.Text = measuredWaitText;
        }

        public void SetStabilityWaitRemainingText(string remainingText)
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetStabilityWaitRemainingText(remainingText));
                return;
            }

            _stabilityWaitRemainingLabel.Text = remainingText;
            _stabilityWaitRemainingLabel.Visible = true;
        }

        public void HideStabilityWaitRemaining()
        {
            if (InvokeRequired)
            {
                BeginInvoke(HideStabilityWaitRemaining);
                return;
            }

            _stabilityWaitRemainingLabel.Visible = false;
        }

        public void SetStepText(string stepText)
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetStepText(stepText));
                return;
            }

            _stepLabel.Text = $"Step {stepText}";
        }

        /// <summary>段階の表示を、先頭に「Step」を付けずにそのまま出す。</summary>
        public void SetStatusText(string statusText)
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetStatusText(statusText));
                return;
            }

            _stepLabel.Text = statusText;
        }

        public void SetDetailText(string detailText)
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetDetailText(detailText));
                return;
            }

            _detailLabel.Text = detailText;
            _detailLabel.Visible = !string.IsNullOrEmpty(detailText);
        }

        public void SetProgress(int completed, int total, string label = "")
        {
            if (InvokeRequired)
            {
                BeginInvoke(() => SetProgress(completed, total, label));
                return;
            }

            _progressLabel.Visible = true;
            _progressBar.Visible = true;
            _progressLabel.Text = $"{label}{completed} / {total}";
            _progressBar.Maximum = total;
            _progressBar.Value = Math.Min(Math.Max(completed, 0), total);
        }

        public void HideProgress()
        {
            if (InvokeRequired)
            {
                BeginInvoke(HideProgress);
                return;
            }

            _progressLabel.Visible = false;
            _progressBar.Visible = false;
        }

        private void CenterToVirtualScreen()
        {
            var bounds = SystemInformation.VirtualScreen;
            Location = new Point(
                bounds.Left + (bounds.Width - Width) / 2,
                bounds.Top + (bounds.Height - Height) / 2);
        }
    }
}
