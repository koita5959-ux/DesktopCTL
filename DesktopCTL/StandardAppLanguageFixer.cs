using System.Diagnostics;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 標準アプリ（メモ帳・ペイント・Snipping Tool など）が英語で表示される件の手当て（2026-12-24利用者合意）。
/// プロファイルを作りなおしたアカウントでは、初回サインインで Windows がアプリの本体だけを登録し、
/// PCに入っている日本語の表示部品を付けないことがある。固定する予定のアカウントで画面を開いたときに
/// 調べ、足りないアプリと、部品はあるのに英語で表示されるアプリを、サインイン中のアカウントの権限で登録しなおす。
/// ・言語の一覧・地域・入力方式は変えない（読んで記録に残すだけ）
/// ・開いているアプリは閉じない（使用中で登録できなければ、次に開いたときにまた行う）
/// ・日本語の部品がPCに入っていないアプリは、記録に残すだけ（ストアの更新が要る）
/// ・固定中は行わない（起動の制限が登録しなおしも止める。2026-12-21〜23の Windows の記録で確認）
/// </summary>
internal static class StandardAppLanguageFixer
{
    private const int TimeoutMs = 180000;
    private static Task? _running;

    /// <summary>条件に合うときだけ、画面を待たせずに裏で行う。</summary>
    public static void StartIfNeeded(bool isAdminAccount)
    {
        if (!CanRun(isAdminAccount, "StandardAppLanguage"))
            return;
        string account = AccountRole.CurrentAccountName;
        _running = Task.Run(() =>
        {
            try
            {
                Run(account);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("StandardAppLanguage: 途中で失敗", ex);
            }
        });
    }

    /// <summary>登録しなおしてよいアカウントと状態か（固定する予定のアカウントで、固定していないとき）。</summary>
    internal static bool CanRun(bool isAdminAccount, string tag)
    {
        if (isAdminAccount)
            return false;
        string account = AccountRole.CurrentAccountName;
        if (!string.Equals(DesignatedAccount.Read(), account, StringComparison.OrdinalIgnoreCase))
        {
            ExecutionLogger.Info($"{tag}: 固定する予定のアカウントではない account={account} → 行わない");
            return false;
        }
        if (AdminPolicy.Load()?.StartupFixed == true)
        {
            ExecutionLogger.Info($"{tag}: 固定中 → 行わない");
            return false;
        }
        return true;
    }

    /// <summary>動いていれば、終わるまで待つ。</summary>
    internal static void WaitForFinish() => _running?.Wait();

    private static void Run(string account)
    {
        ExecutionLogger.Info($"StandardAppLanguage: 標準アプリの日本語の部品を調べる account={account}");
        if (RunScript(Script) is null)
            return;

        // 部品があっても英語で表示されることがあるため、実際の表示を見て直す。
        // 読み取りは同じプロセスの中では古い結果が残りうるため、確かめるたびに別のプロセスで行う。
        int? before = RunScript("$mode = 'check'\n" + DisplayScript);
        if (before is not (10 or 11))
            return;
        if (RunScript("$mode = 'first'\n" + DisplayScript) is null)
            return;
        int? after = RunScript("$mode = 'check'\n" + DisplayScript);
        if (after is not (0 or 11))
        {
            ExecutionLogger.Warn("StandardAppLanguage: 登録しなおしても英語のまま → ほかのアプリへは広げない");
            return;
        }
        RunScript("$mode = 'rest'\n" + DisplayScript);
    }

    /// <summary>PowerShell を1回動かし、出力を記録する。戻り値は終了コード（時間内に終わらなければ null）。</summary>
    internal static int? RunScript(string script, string tag = "StandardAppLanguage", Action<string>? onLine = null)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                    "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell を起動できない");
        // 1行ずつ記録する（途中で画面を閉じても、そこまでの結果が残るように）。
        process.OutputDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;
            ExecutionLogger.Info($"{tag}: " + e.Data.Trim());
            onLine?.Invoke(e.Data.Trim());
        };
        process.BeginOutputReadLine();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeoutMs))
        {
            // 登録の途中で止めないよう、終わらせずに記録だけ残す。
            ExecutionLogger.Warn($"{tag}: 時間内に終わらない（止めずに離れる）");
            return null;
        }
        process.WaitForExit();
        string stderr = stderrTask.GetAwaiter().GetResult().Trim();
        ExecutionLogger.Info($"{tag}: 終わり exit={process.ExitCode}" +
                             (stderr.Length == 0 ? string.Empty : $" err=[{stderr.Replace("\r", "").Replace("\n", " / ")}]"));
        return process.ExitCode;
    }

    // Windows PowerShell 5.1 で動く（Windows 10・11 共通）。
    private const string Script = """
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        $languages = @((Get-WinUserLanguageList).LanguageTag)
        "環境 os=$([Environment]::OSVersion.Version) powershell=$($PSVersionTable.PSVersion) sid=$sid 言語=[$($languages -join ', ')] Windows本体=$([Globalization.CultureInfo]::InstalledUICulture.Name)"
        if (-not ($languages[0] -like 'ja*')) {
            '結果 一番目の言語が日本語ではないため、何もしない'
            return
        }

        function Test-Registered($app, $fullName) {
            @(Get-AppxPackage -Name $app -PackageTypeFilter Resource | Where-Object { $_.PackageFullName -eq $fullName }).Count -gt 0
        }

        $ok = 0; $fixed = 0; $failed = 0; $absent = 0
        # Microsoft の標準アプリのうち、言語ごとに部品が分かれているものだけを見る
        foreach ($bundle in @(Get-AppxPackage -PackageTypeFilter Bundle | Where-Object { $_.PublisherId -eq '8wekyb3d8bbwe' })) {
            $app = $bundle.Name
            try {
                $main = Get-AppxPackage -Name $app -PackageTypeFilter Main | Select-Object -First 1
                if (-not $main) { continue }
                $manifest = Join-Path $bundle.InstallLocation 'AppxMetadata\AppxBundleManifest.xml'
                $xml = New-Object Xml.XmlDocument
                $xml.Load($manifest)
                $part = $xml.SelectNodes("//*[local-name()='Package'][@Type='resource']") | Where-Object {
                    # 1つのまとまりに新旧の版が入っていることがあるため、使っている本体と同じ版だけを見る
                    $_.GetAttribute('Version') -eq [string]$main.Version -and
                    @($_.SelectNodes("*[local-name()='Resources']/*[local-name()='Resource']/@Language") | Where-Object { $_.Value -match '^ja(-|$)' }).Count -gt 0
                } | Select-Object -First 1
                if (-not $part) { continue }

                $partName = '{0}_{1}_neutral_{2}_{3}' -f $app, $part.GetAttribute('Version'), $part.GetAttribute('ResourceId'), $bundle.PublisherId
                if (Test-Registered $app $partName) { $ok++; continue }
                if (-not (Test-Path -LiteralPath (Join-Path (Split-Path $bundle.InstallLocation) $partName))) {
                    $absent++
                    "日本語の部品がPCにない app=$app part=$partName（ストアの更新が要る）"
                    continue
                }

                "日本語の部品が付いていない app=$app → 登録しなおす"
                $how = ''
                $errors = @()
                try {
                    Add-AppxPackage -Register -MainPackage $main.PackageFullName
                    if (Test-Registered $app $partName) { $how = '本体の名前' }
                } catch { $errors += $_.Exception.Message }
                if (-not $how) {
                    try {
                        Add-AppxPackage -Register $manifest -DisableDevelopmentMode
                        if (Test-Registered $app $partName) { $how = 'まとまりの一覧' }
                    } catch { $errors += $_.Exception.Message }
                }
                if (-not $how -and -not $errors) { $errors += '登録は通ったが、日本語の部品が付かない' }
                if ($how) { $fixed++; "登録しなおした app=$app 方法=$how" }
                else { $failed++; "登録しなおせない app=$app 理由=[$(($errors -join ' | ') -replace '\s+', ' ')]" }
            } catch {
                $failed++
                "調べられない app=$app 理由=[$($_.Exception.Message -replace '\s+', ' ')]"
            }
        }
        "結果 もとから日本語あり=$ok 登録しなおした=$fixed 失敗=$failed 部品がPCにない=$absent"
        """;

    // 表示の判定と登録しなおし。先頭に $mode（check / first / rest）を付けて実行する。
    // 日本語の部品が登録されていても英語で表示されることがあるため（2026-12-24 標準_A の実機）、Windows が返す文言で見る。
    // check の終了コード：0=英語なし 10=すべて英語 11=一部が英語 12=調べられるアプリがない
    private const string DisplayScript = """
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false
        if (-not (@((Get-WinUserLanguageList).LanguageTag)[0] -like 'ja*')) { exit 0 }
        Add-Type @'
        using System; using System.Text; using System.Runtime.InteropServices;
        public static class IndirectText {
            [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
            static extern int SHLoadIndirectString(string source, StringBuilder buffer, int size, IntPtr reserved);
            public static string Load(string source) {
                var buffer = new StringBuilder(2048);
                return SHLoadIndirectString(source, buffer, 2048, IntPtr.Zero) == 0 ? buffer.ToString() : "";
            }
        }
        '@

        # 日本語の名前が英語と必ず違うアプリ。Snipping Tool などは日本語でも同じ名前のため、判定には使えない
        $probes = 'Microsoft.WindowsNotepad', 'Microsoft.Paint', 'Microsoft.WindowsCalculator', 'Microsoft.WindowsAlarms', 'Microsoft.WindowsCamera'

        function Get-Texts($main) {
            $xml = [IO.File]::ReadAllText((Join-Path $main.InstallLocation 'AppxManifest.xml'))
            foreach ($key in @([regex]::Matches($xml, 'ms-resource:([^"<]+)') | ForEach-Object { $_.Groups[1].Value } | Select-Object -Unique)) {
                if ($key.StartsWith('//')) { $uris = @("ms-resource:$key") }
                else {
                    $name = $key.TrimStart('/')
                    $uris = @("ms-resource://$($main.Name)/Resources/$name", "ms-resource://$($main.Name)/$name")
                }
                foreach ($uri in $uris) {
                    $text = [IndirectText]::Load("@{$($main.PackageFullName)?$uri}")
                    if ($text) { $text; break }
                }
            }
        }

        $english = 0; $japanese = 0
        foreach ($bundle in @(Get-AppxPackage -PackageTypeFilter Bundle | Where-Object { $_.PublisherId -eq '8wekyb3d8bbwe' })) {
            $app = $bundle.Name
            $isProbe = $probes -contains $app
            if ($mode -ne 'rest' -and -not $isProbe) { continue }
            try {
                $main = Get-AppxPackage -Name $app -PackageTypeFilter Main | Select-Object -First 1
                if (-not $main) { continue }
                if (-not @(Get-AppxPackage -Name $app -PackageTypeFilter Resource | Where-Object { $_.ResourceId -match 'language-ja' })) { continue }
                $texts = @(Get-Texts $main)
                if (-not $texts) { continue }
                if (@($texts | Where-Object { $_ -match '[\u3040-\u30ff\u4e00-\u9fff]' })) { $japanese++; continue }
                $english++
                if ($mode -eq 'check') { "英語で表示される app=$app 名前=[$($texts[0])]"; continue }

                $errors = @()
                try { Add-AppxPackage -Register -MainPackage $main.PackageFullName } catch { $errors += $_.Exception.Message }
                try { Add-AppxPackage -Register (Join-Path $bundle.InstallLocation 'AppxMetadata\AppxBundleManifest.xml') -DisableDevelopmentMode } catch { $errors += $_.Exception.Message }
                "登録しなおした app=$app 失敗=$($errors.Count)" + $(if ($errors) { " 理由=[$(($errors -join ' | ') -replace '\s+', ' ')]" })
            } catch {
                "調べられない app=$app 理由=[$($_.Exception.Message -replace '\s+', ' ')]"
            }
        }
        "表示の確認 段階=$mode 日本語=$japanese 英語=$english"
        if ($mode -eq 'check') {
            if ($english -eq 0 -and $japanese -eq 0) { exit 12 }
            if ($english -eq 0) { exit 0 }
            if ($japanese -eq 0) { exit 10 }
            exit 11
        }
        exit 0
        """;
}
