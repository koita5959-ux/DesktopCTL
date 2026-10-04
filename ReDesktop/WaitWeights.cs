namespace Resume
{
    /// <summary>
    /// 待ち時間の重み（2026-10-02相談）。固定の待ちは「基準の秒数×重み」で決める。
    /// 重みは、わざと縮めて取りこぼしを出し、その待ちの理想の秒数を探るためと、
    /// 直しを1か所で済ませるためのもの。すべて1.0（等倍）から始める。
    /// 全体の重みは個別の重みに掛け合わせて効く。
    /// 何秒ごとに見に行くかという見張りの間隔は待ちではないため、ここに含めない。
    /// 安定重視では、すべての待ちにStableMode（1.2）を掛ける。スピード重視の短い上限などは、
    /// これとは別に従来どおり効く。
    /// 考え方は_works\待ち時間構想.mdを正とする。
    /// </summary>
    internal static class WaitWeights
    {
        // すべての待ちに掛ける重み
        public const double All = 1.0;

        // 安定重視のときに、すべての待ちへさらに掛ける重み（2026-10-02利用者指定）
        public const double StableMode = 1.2;

        private static double ModeWeight =>
            OptionSettings.RestoreMode == RestoreMode.Stable ? StableMode : 1.0;

        // 決め打ちの待ち
        public const double GeckoAddressReadDelay = 1.0;      // Firefox系のアドレス読み取り前 1.0秒
        public const double LibreOfficeTitleReadDelay = 1.0;  // LibreOfficeの見出し読み取り前 0.5秒
        public const double AdobeCommandLineReadDelay = 1.0;  // Adobe製品の起動時指定の読み取り前 1.0秒
        public const double BrowserReopenDelay = 1.0;         // ブラウザーを開き直した後 1.5秒
        public const double LaunchStagger = 1.0;              // 起動命令どうしの間隔 10ミリ秒

        // 打ち切りの上限
        public const double EntryLaunchTimeout = 1.0;         // 1件の起動指示が終わるまで 5秒
        public const double LaunchObservationLimit = 1.0;     // 1件ずつ起動するときの窓の見届け 10秒（スピード重視5秒）
        public const double LaunchedWindowContentWait = 1.0;  // 起動した窓の中身が入るまで 3秒
        public const double UrlReadTimeout = 1.0;             // アドレス読み取り 6秒（スピード重視2秒）
        public const double CaptureReadTimeout = 1.0;         // 状況記録の読み取り全般 4秒

        // 計算する待ち（ステップ1の1.3）
        public const double SettleQuiet = 1.0;                // 出そろった後の見届け 2秒（ブラウザーは窓数×0.1秒を足す）
        public const double SettleStartupTime = 1.0;          // アプリの起動時間（起動待ち時間一覧の値）
        public const double SettleCap = 1.0;                  // アプリごとの打ち切り

        // 閉じる処理
        public const double CloseInterval = 1.0;              // アプリ単位のクールタイム（閉じ終えて次のアプリへ） 起動待ち時間一覧の値×10%
        public const double CloseDatabaseDocumentDelay = 1.0; // データベース文書（.odb）を閉じる前 1.0秒（同じアプリの窓を続けて閉じたとき）

        public static int Ms(int baseMs, double weight) =>
            (int)Math.Round(baseMs * weight * All * ModeWeight);

        public static TimeSpan Span(TimeSpan baseSpan, double weight) =>
            TimeSpan.FromMilliseconds(baseSpan.TotalMilliseconds * weight * All * ModeWeight);

        public static TimeSpan Seconds(double seconds, double weight) =>
            TimeSpan.FromMilliseconds(seconds * 1000 * weight * All * ModeWeight);
    }
}
