namespace DesktopCTL
{
    public class Profile
    {
        public string ProfileName { get; set; } = string.Empty;    // プロファイル名（利用者が呼ぶ名前）
        public DateTime CreatedAt { get; set; } = DateTime.Now;     // 作成日時
        public DateTime UpdatedAt { get; set; } = DateTime.Now;     // 最終更新日時
        public List<ProfileEntry> Entries { get; set; } = new();    // アプリ一覧

        /// <summary>
        /// 状況抽出をしたときの画面環境（モニターごとの位置・実際の解像度・拡大率）。
        /// 復元の前に今の環境と比べ、違えば続けるかを利用者に聞く。null は未記録
        /// （この項目を入れる前のプロフィール）で、比べない（2026-10-04利用者要望）。
        /// </summary>
        public List<DisplayMonitorRecord>? DisplayEnvironment { get; set; }
    }

    public class DisplayMonitorRecord
    {
        public int Left { get; set; }
        public int Top { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int ScalePercent { get; set; }
    }

    public class ProfileEntry
    {
        /// <summary>
        /// 同じウィンドウの別タブなど、1つのウィンドウから複数の項目を記録するときに使う複製。
        /// </summary>
        public ProfileEntry Clone() => (ProfileEntry)MemberwiseClone();

        // 起動するかどうか
        public bool IsActive { get; set; } = true;

        /// <summary>
        /// 記録時、本アプリより高い権限（管理者）で動いていた。本アプリからは位置の変更も
        /// 閉じる指示も受け付けられないため、再現と選択を閉じるの対象外とし、起動のチェックを
        /// 外した固定の行として残す（2026-09-29利用者判断：タスク マネージャーで実機確認）。
        /// </summary>
        public bool RunsElevated { get; set; }

        // アプリ識別
        public string ApplicationKind { get; set; } = string.Empty;
        public string ApplicationName { get; set; } = string.Empty;
        public string ProcessPath { get; set; } = string.Empty;
        public string ProcessName { get; set; } = string.Empty;
        public string LaunchKind { get; set; } = LaunchKinds.Executable;
        public string? AppUserModelId { get; set; }
        public string? PackageFamilyName { get; set; }
        public string? FileAssociationProgId { get; set; }

        // ファイル指定
        public string? FilePath { get; set; }

        // ブラウザ拡張情報
        /// <summary>ブラウザーのプロファイルフォルダ名（例: "Default", "Profile 1"）</summary>
        public string? ChromeProfileDirectory { get; set; }
        /// <summary>ブラウザーのプロファイル表示名（例: "仕事用", "個人"）。ユーザーへの表示用。</summary>
        public string? ChromeProfileName { get; set; }
        /// <summary>ブラウザーで確認した実ログインメールアドレス。アカウント照合に使う。</summary>
        public string? ChromeLoginEmail { get; set; }
        /// <summary>ブラウザーアカウントのログイン状態。signed-in / signed-out / unknown。</summary>
        public string? ChromeLoginState { get; set; }

        // 配置指定
        public int? Monitor { get; set; }                          // 配置先モニター番号（1始まり、nullは配置指定なし）
        public string PositionMode { get; set; } = "none";          // "none" / "minimize"

        // 抽出時の内部データ（そのまま再現用）
        public int? CapturedX { get; set; }
        public int? CapturedY { get; set; }
        public int? CapturedWidth { get; set; }
        public int? CapturedHeight { get; set; }
        public string? CapturedMonitorDeviceName { get; set; }
        public int? CapturedMonitorLeft { get; set; }
        public int? CapturedMonitorTop { get; set; }
        public int? CapturedMonitorWidth { get; set; }
        public int? CapturedMonitorHeight { get; set; }
        public string? CapturedWindowTitle { get; set; }
        public string? CapturedWindowClassName { get; set; }
        public int? ZOrder { get; set; }
        public bool IsVisible { get; set; } = true;
        public string WindowState { get; set; } = "Normal";       // Normal / Maximized / Minimized

        // タブの扱い
        /// <summary>
        /// 記録時にそのウィンドウがタブでまとまっていたかどうか。
        /// 値を持たない従来の記録は Unknown となり、これまでと同じ扱いになる。
        /// </summary>
        public string TabHandling { get; set; } = TabHandlings.Unknown;
    }

    /// <summary>ProfileEntry.TabHandling が取る値。</summary>
    public static class TabHandlings
    {
        /// <summary>タブの扱いを記録していない（従来の記録、または確認できなかった場合）。</summary>
        public const string Unknown = "unknown";
        /// <summary>記録時、そのウィンドウは単独で開いていた。</summary>
        public const string Separate = "separate";
        /// <summary>記録時、そのウィンドウは複数のタブでまとまっていた。</summary>
        public const string Merged = "merged";

        public static bool IsMerged(ProfileEntry entry) =>
            string.Equals(entry.TabHandling, Merged, StringComparison.OrdinalIgnoreCase);

        /// <summary>編集画面などで見せる呼び名。</summary>
        public static string Describe(string? value) => value?.ToLowerInvariant() switch
        {
            Separate => "単独",
            Merged => "タブ",
            _ => string.Empty
        };
    }

    public class LastPosition
    {
        public string ProcessName { get; set; } = string.Empty;
        public string ProcessPath { get; set; } = string.Empty;
        public int PosX { get; set; }
        public int PosY { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public string WindowState { get; set; } = "Normal";        // Normal / Maximized / Minimized
    }
}
