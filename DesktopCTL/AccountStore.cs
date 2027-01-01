namespace DesktopCTL;

/// <summary>
/// 画面の記録と起動テストの結果を、アカウントごとに分けて置く（2027-01-01利用者の依頼。パートさんごとにアカウントを切り替えて使うため、
/// 前の人の分を見たり、書きかえたりしないようにする）。場所は data\accounts\{アカウント名}。
/// 以前の版は data の直下に1組だけ置いていた。その分は持ち主のものとして引き継ぎ（TakeOver）、ほかの人には見せない。
/// 管理者の設定（アプリの許可・仕事の範囲など）の分け方は AdminPolicy の Load を参照。
/// </summary>
internal static class AccountStore
{
    public const string FolderName = "accounts";
    public const string RecordFile = "snapshot.json", TestFile = "launch_test.json", RangeTestFile = "launch_test_range.json";
    private static readonly string[] Files = { RecordFile, TestFile, RangeTestFile };

    /// <summary>ファイルやフォルダーの名前に使える形のアカウント名。</summary>
    public static string SafeName(string account)
    {
        string name = string.Concat(account.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).TrimEnd('.', ' ');
        return name.Length == 0 ? "_" : name;
    }

    /// <summary>そのアカウントの分を書く場所。</summary>
    public static string PathFor(string account, string file, string? dataDirectory = null) =>
        Path.Combine(dataDirectory ?? AppPaths.DataDirectory, FolderName, SafeName(account), file);

    /// <summary>そのアカウントの分を読む場所。引き継ぎがまだのときだけ、持ち主の分として以前の場所を読む。</summary>
    public static string ReadPath(string account, string file, string? dataDirectory = null)
    {
        string own = PathFor(account, file, dataDirectory);
        string old = Path.Combine(dataDirectory ?? AppPaths.DataDirectory, file);
        return !File.Exists(own) && File.Exists(old) && string.Equals(OldOwner(), account, StringComparison.OrdinalIgnoreCase) ? old : own;
    }

    /// <summary>以前の場所にある1組の持ち主。最後に設定を保存した人、なければインストーラーで選んだアカウント（どちらも、その人しか記録できなかった）。</summary>
    private static string? OldOwner() => AdminPolicy.LoadActive()?.ManagedAccount is { Length: > 0 } managed ? managed : DesignatedAccount.Read();

    /// <summary>
    /// 以前の場所の1組を、持ち主の場所へ移す。写して中身が同じことを確かめてから、もとの分は data\legacy_backup へよけて残す。
    /// 何度呼んでもよい。途中で失敗したときは、もとの分をそのまま残し、次の機会にやりなおす。戻り値は、残っているものがないか。
    /// </summary>
    public static bool TakeOver(string? dataDirectory = null)
    {
        string data = dataDirectory ?? AppPaths.DataDirectory;
        var left = Files.Where(f => File.Exists(Path.Combine(data, f))).ToList();
        if (left.Count == 0) return true;
        if (OldOwner() is not { Length: > 0 } owner)
        {
            ExecutionLogger.Warn($"AccountStore: 以前の記録の持ち主が分からないため、そのまま残す [{string.Join(", ", left)}]");
            return false;
        }
        bool done = true;
        foreach (string file in left)
        {
            string old = Path.Combine(data, file), own = PathFor(owner, file, data);
            try
            {
                if (!File.Exists(own))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(own)!);
                    string temp = $"{own}.{Guid.NewGuid():N}.tmp";
                    File.Copy(old, temp);
                    if (!File.ReadAllBytes(old).AsSpan().SequenceEqual(File.ReadAllBytes(temp)))
                    {
                        File.Delete(temp);
                        throw new IOException("写した中身が、もとと違います。");
                    }
                    File.Move(temp, own);
                }
                string backup = Path.Combine(data, "legacy_backup", "before_accounts");
                Directory.CreateDirectory(backup);
                string kept = Path.Combine(backup, file);
                if (File.Exists(kept)) kept = Path.Combine(backup, $"{DateTime.Now:yyyyMMdd_HHmmss}_{file}");
                File.Move(old, kept);
                ExecutionLogger.Info($"AccountStore: 引き継いだ file={file} account={owner} to={own} もとの分={kept}");
            }
            catch (Exception ex)
            {
                done = false;
                ExecutionLogger.Error($"AccountStore: 引き継げない（もとの分は残っている） file={file} account={owner}", ex);
            }
        }
        return done;
    }
}
