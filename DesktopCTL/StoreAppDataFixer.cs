namespace DesktopCTL;

/// <summary>
/// ストアアプリの「自分用の置き場所」が作られず、開けない件の手当て（2026-12-26利用者合意）。
/// プロファイルを作りなおしたアカウントでは、Windows が「登録済み・正常」としたまま、アプリのデータの置き場所を
/// 作らないことがある（12-26 標準_A のフォト。起動すると 0x80070002 で失敗し、画面には「ネットワーク エラー」と出た。
/// 登録しなおすと置き場所ができ、開けた）。固定する予定のアカウントで、足りないアプリをサインイン中の権限で登録しなおす。
/// ・対象は、「すべてのアプリ」に並ぶストアアプリと、基本の道具（フォトは並ばない）
/// ・置き場所も登録の情報もないものだけを直す。開いているアプリは閉じない
/// ・Windows の登録はサインインのあと遅れて終わることがあるため（同日は16分後）、画面を開いたときと
///   「アプリの許可」を開いたときの両方で見る
/// ・固定中は行わない（起動の制限が登録しなおしも止める）
/// </summary>
internal static class StoreAppDataFixer
{
    private const string UnreadyMark = "使えないまま family=";
    private static readonly object Gate = new();
    private static HashSet<string> _unready = new(StringComparer.OrdinalIgnoreCase);
    private static int _waiting;

    /// <summary>調べ終わったとき（裏のスレッドから呼ばれる）。</summary>
    public static event Action? Checked;

    /// <summary>直せなかったアプリか。まだ調べていない・固定中のときは false。</summary>
    public static bool IsUnready(string key) =>
        AppCatalog.FamilyOf(key) is { } family && Volatile.Read(ref _unready).Contains(family);

    /// <summary>条件に合うときだけ、画面を待たせずに裏で行う。順番待ちがあれば重ねない。</summary>
    public static void StartIfNeeded(bool isAdminAccount)
    {
        if (!StandardAppLanguageFixer.CanRun(isAdminAccount, "StoreAppData") || Interlocked.Exchange(ref _waiting, 1) == 1)
            return;
        _ = Task.Run(() =>
        {
            try
            {
                lock (Gate)
                {
                    Interlocked.Exchange(ref _waiting, 0);
                    Run();
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("StoreAppData: 途中で失敗", ex);
            }
        });
    }

    private static void Run()
    {
        // 日本語の表示の手当ても同じアプリを登録しなおすため、終わるのを待つ。
        StandardAppLanguageFixer.WaitForFinish();
        var unready = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string basics = "$basics = " + string.Join(", ", AppCatalog.BasicStoreFamilies.Select(f => $"'{f}'")) + "\n";
        int? exit = StandardAppLanguageFixer.RunScript(basics + Script, "StoreAppData", line =>
        {
            if (line.StartsWith(UnreadyMark, StringComparison.Ordinal))
                lock (unready)
                    unready.Add(line[UnreadyMark.Length..].Split(' ')[0]);
        });
        if (exit != 0)
            return;
        Volatile.Write(ref _unready, unready);
        Checked?.Invoke();
    }

    // Windows PowerShell 5.1 で動く（Windows 10・11 共通）。先頭に $basics（基本の道具のパッケージファミリー名）を付けて実行する。
    private const string Script = """
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        $information = 'HKCU:\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData'
        function Test-Data($family) { Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA "Packages\$family\Settings\settings.dat") }

        $ok = 0; $fixed = 0; $failed = 0
        $packages = @(Get-AppxPackage -PackageTypeFilter Main | Where-Object { -not $_.IsFramework -and $_.SignatureKind -eq 'Store' })
        foreach ($family in $basics) {
            if (@($packages | Where-Object { $_.PackageFamilyName -eq $family }).Count) { continue }
            # 消したアプリは対象にしない。PCに入っているのに、このアカウントへの登録がまだ終わっていないものだけを知らせる
            $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            $name = $family.Substring(0, $family.LastIndexOf('_'))
            $store = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\$sid"
            if (@(Get-ChildItem -LiteralPath $store -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like "${name}_*" }).Count) {
                $failed++
                "使えないまま family=$family 理由=[Windows の登録がまだ終わっていない]"
            }
        }
        foreach ($main in $packages) {
            $family = $main.PackageFamilyName
            try {
                if ((Test-Data $family) -or (Test-Path -LiteralPath "$information\$family")) { $ok++; continue }
                if ($basics -notcontains $family) {
                    $xml = New-Object Xml.XmlDocument
                    $xml.Load((Join-Path $main.InstallLocation 'AppxManifest.xml'))
                    $visible = @($xml.SelectNodes("//*[local-name()='Application']/*[local-name()='VisualElements']") |
                        Where-Object { $_.GetAttribute('AppListEntry') -ne 'none' })
                    if (-not $visible.Count) { continue }
                }
                $errors = @()
                try { Add-AppxPackage -Register -MainPackage $main.PackageFullName } catch { $errors += $_.Exception.Message }
                if (-not (Test-Data $family)) {
                    $bundle = Get-AppxPackage -Name $main.Name -PackageTypeFilter Bundle | Select-Object -First 1
                    if ($bundle) {
                        try { Add-AppxPackage -Register (Join-Path $bundle.InstallLocation 'AppxMetadata\AppxBundleManifest.xml') -DisableDevelopmentMode } catch { $errors += $_.Exception.Message }
                    }
                }
                if (Test-Data $family) { $fixed++; "置き場所がないため登録しなおした family=$family" }
                else {
                    if (-not $errors) { $errors += '登録は通ったが、置き場所ができない' }
                    $failed++
                    "使えないまま family=$family 理由=[$(($errors -join ' | ') -replace '\s+', ' ')]"
                }
            } catch {
                $failed++
                "調べられない family=$family 理由=[$($_.Exception.Message -replace '\s+', ' ')]"
            }
        }
        "結果 もとから使える=$ok 登録しなおした=$fixed 使えないまま=$failed"
        exit 0
        """;
}
