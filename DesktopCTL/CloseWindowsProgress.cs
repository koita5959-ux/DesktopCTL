namespace DesktopCTL
{
    /// <summary>
    /// 「選択を閉じる」「すべて閉じる」の進行状況。閉じる処理は裏側のスレッドで動き、
    /// 進行ウインドウは画面側から短い間隔でこの値を読んで表示する。
    /// </summary>
    public sealed class CloseWindowsProgress
    {
        public enum Phases
        {
            Starting,
            ReadingBrowsers,
            Matching,
            Closing,
            WaitingForClose
        }

        private int _phase = (int)Phases.Starting;
        private int _browserReadTotal;
        private int _browserReadDone;
        private int _entryTotal;
        private int _entryChecked;
        private int _windowsFound;
        private int _closeTotal;
        private int _closed;

        public Phases Phase => (Phases)Volatile.Read(ref _phase);
        public int BrowserReadTotal => Volatile.Read(ref _browserReadTotal);
        public int BrowserReadDone => Volatile.Read(ref _browserReadDone);
        public int EntryTotal => Volatile.Read(ref _entryTotal);
        public int EntryChecked => Volatile.Read(ref _entryChecked);
        public int WindowsFound => Volatile.Read(ref _windowsFound);
        public int CloseTotal => Volatile.Read(ref _closeTotal);
        public int Closed => Volatile.Read(ref _closed);

        public void SetPhase(Phases phase) => Volatile.Write(ref _phase, (int)phase);

        public void SetBrowserRead(int done, int total)
        {
            Volatile.Write(ref _browserReadTotal, total);
            Volatile.Write(ref _browserReadDone, done);
        }

        public void SetEntryTotal(int total) => Volatile.Write(ref _entryTotal, total);

        public void SetMatching(int entryChecked, int windowsFound)
        {
            Volatile.Write(ref _entryChecked, entryChecked);
            Volatile.Write(ref _windowsFound, windowsFound);
        }

        public void SetCloseTotal(int total) => Volatile.Write(ref _closeTotal, total);

        public void AddClosed() => Interlocked.Increment(ref _closed);

        public void SetClosed(int closed) => Volatile.Write(ref _closed, closed);
    }
}
