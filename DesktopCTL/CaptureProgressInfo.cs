namespace DesktopCTL
{
    public sealed record CaptureProgressInfo(int Completed, int Total, string ProcessName, string Message);

    /// <summary>
    /// 知らせをその場で受け取り手へ渡す進行通知。Progress&lt;T&gt;は画面の無いスレッドでは
    /// 知らせを後から別スレッドで届けるため、読み取りが終わった後に古い件数で表示を
    /// 上書きすることがある。復元中の表示は画面側が一定間隔で読みに来るので、その場で渡す。
    /// </summary>
    public sealed class InlineProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public InlineProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }
}
