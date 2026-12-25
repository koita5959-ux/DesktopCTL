namespace DesktopCTL;

/// <summary>
/// プロファイルを削除したあとの、標準アプリ（ストアアプリ）用のデータの片付け（2026-12-25利用者合意）。
/// Windows の正式な削除（DeleteProfile）は、C:\ProgramData\Packages\（アプリ）\（アカウントの識別子）を残す。
/// 残ったデータは、作りなおしたアカウントの最初のサインインで Windows が拾う（実機で33個のアプリ分を確認）。
/// ・対象は、名前がアカウントの識別子と完全に一致するフォルダーと、前にここでよけたもの（識別子.old、.old2…）だけ。
/// ・先に名前を変えてよけ、それから消す。消しきれなくても、Windows が古いデータを拾わないようにするため。
/// ・呼び出し元が、サインアウト済みで、プロファイルの登録とフォルダーがないことを確かめてから呼ぶ。
/// </summary>
internal static class AppDataLeftovers
{
    private const string OldSuffix = ".old";
    private const int Attempts = 5;
    private const int RetryWaitMs = 1000;

    public static string DefaultRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Packages");

    /// <summary>片付けて、残った問題を返す（空なら残りなし）。例外は投げない。</summary>
    public static List<string> Clean(string root, string sid)
    {
        var problems = new List<string>();
        // 個別のアカウントの識別子でなければ、何も触らない。
        if (!sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("アカウントの識別子を確かめられないため、標準アプリ用のデータは片付けていません");
            return problems;
        }
        try
        {
            if (!Directory.Exists(root))
            {
                ExecutionLogger.Info($"AppDataLeftovers: 置き場所がない root={root}");
                return problems;
            }

            int found = 0;
            List<string> current = new(), old = new();
            int unreadable = 0;
            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                (current, old, unreadable) = Find(root, sid);
                if (attempt == 1)
                    found = current.Count + old.Count;
                if (current.Count + old.Count == 0)
                    break;
                if (attempt > 1)
                    Thread.Sleep(RetryWaitMs);
                foreach (string dir in current)
                {
                    if (SetAside(dir, attempt) is { } moved)
                        old.Add(moved);
                }
                foreach (string dir in old)
                    TryDelete(dir, attempt);
            }

            (current, old, unreadable) = Find(root, sid);
            ExecutionLogger.Info(
                $"AppDataLeftovers: 結果 見つけた={found} 残り={current.Count} よけたが消せない={old.Count} 読めない={unreadable}");
            foreach (string dir in current.Concat(old))
                ExecutionLogger.Warn($"AppDataLeftovers: 残っている path={dir}");
            if (current.Count > 0)
                problems.Add($"標準アプリ用のデータが {current.Count} 個残っています");
            if (old.Count > 0)
                problems.Add($"標準アプリ用の古いデータが {old.Count} 個消しきれていません（使われないように名前は変えてあります）");
            if (unreadable > 0)
                problems.Add($"標準アプリ用のデータの置き場所に、確かめられないところが {unreadable} 個あります");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppDataLeftovers: 片付けに失敗", ex);
            problems.Add("標準アプリ用のデータを片付けられませんでした：" + ex.Message);
        }
        return problems;
    }

    private static (List<string> Current, List<string> Old, int Unreadable) Find(string root, string sid)
    {
        var current = new List<string>();
        var old = new List<string>();
        int unreadable = 0;
        foreach (var package in new DirectoryInfo(root).GetDirectories())
        {
            // つなぎ先（ジャンクション）はたどらない
            if ((package.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            try
            {
                foreach (var dir in package.GetDirectories())
                {
                    if (dir.Name.Equals(sid, StringComparison.OrdinalIgnoreCase))
                        current.Add(dir.FullName);
                    else if (IsSetAsideName(dir.Name, sid))
                        old.Add(dir.FullName);
                }
            }
            catch (Exception ex)
            {
                unreadable++;
                ExecutionLogger.Warn($"AppDataLeftovers: 読めない path={package.FullName} error={ex.Message}");
            }
        }
        return (current, old, unreadable);
    }

    private static bool IsSetAsideName(string name, string sid) =>
        name.StartsWith(sid + OldSuffix, StringComparison.OrdinalIgnoreCase) &&
        name[(sid.Length + OldSuffix.Length)..].All(char.IsAsciiDigit);

    private static string? SetAside(string dir, int attempt)
    {
        try
        {
            string target = dir + OldSuffix;
            for (int n = 2; Directory.Exists(target); n++)
                target = dir + OldSuffix + n;
            Directory.Move(dir, target);
            return target;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"AppDataLeftovers: よけられない attempt={attempt} path={dir} error={ex.Message}");
            return null;
        }
    }

    private static void TryDelete(string dir, int attempt)
    {
        try
        {
            ClearReadOnly(new DirectoryInfo(dir));
            // つなぎ先の中身は消えない（つなぎだけが消える）。
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"AppDataLeftovers: 消せない attempt={attempt} path={dir} error={ex.Message}");
        }
    }

    /// <summary>読み取り専用の印があると消せないため、外す。つなぎ先はたどらない。</summary>
    private static void ClearReadOnly(DirectoryInfo dir)
    {
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            return;
        if ((dir.Attributes & FileAttributes.ReadOnly) != 0)
            dir.Attributes &= ~FileAttributes.ReadOnly;
        foreach (var file in dir.GetFiles())
        {
            if ((file.Attributes & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) == FileAttributes.ReadOnly)
                file.Attributes &= ~FileAttributes.ReadOnly;
        }
        foreach (var sub in dir.GetDirectories())
            ClearReadOnly(sub);
    }
}
