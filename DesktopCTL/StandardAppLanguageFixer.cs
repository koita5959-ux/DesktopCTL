using System.Diagnostics;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 標準アプリ（メモ帳・ペイント・Snipping Tool など）が英語で表示される件の手当て（2026-12-24利用者合意）。
/// プロファイルを作りなおしたアカウントでは、初回サインインで Windows がアプリの本体だけを登録し、
/// PCに入っている日本語の表示部品を付けないことがある。固定する予定のアカウントで画面を開いたときに
/// 調べ、足りないアプリだけを、サインイン中のアカウントの権限で登録しなおす。
/// ・言語の一覧・地域・入力方式は変えない（読んで記録に残すだけ）
/// ・開いているアプリは閉じない（使用中で登録できなければ、次に開いたときにまた行う）
/// ・日本語の部品がPCに入っていないアプリは、記録に残すだけ（ストアの更新が要る）
/// ・固定中は行わない（起動の制限が登録しなおしも止める。2026-12-21〜23の Windows の記録で確認）
/// </summary>
internal static class StandardAppLanguageFixer
{
    private const int TimeoutMs = 180000;

    /// <summary>条件に合うときだけ、画面を待たせずに裏で行う。</summary>
    public static void StartIfNeeded(bool isAdminAccount)
    {
        if (isAdminAccount)
            return;
        string account = AccountRole.CurrentAccountName;
        if (!string.Equals(DesignatedAccount.Read(), account, StringComparison.OrdinalIgnoreCase))
        {
            ExecutionLogger.Info($"StandardAppLanguage: 固定する予定のアカウントではない account={account} → 行わない");
            return;
        }
        if (AdminPolicy.Load()?.StartupFixed == true)
        {
            ExecutionLogger.Info("StandardAppLanguage: 固定中 → 行わない");
            return;
        }
        _ = Task.Run(() =>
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

    private static void Run(string account)
    {
        ExecutionLogger.Info($"StandardAppLanguage: 標準アプリの日本語の部品を調べる account={account}");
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
                                    "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(Script)) })
            psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell を起動できない");
        // 1行ずつ記録する（途中で画面を閉じても、そこまでの結果が残るように）。
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                ExecutionLogger.Info("StandardAppLanguage: " + e.Data.Trim());
        };
        process.BeginOutputReadLine();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeoutMs))
        {
            // 登録の途中で止めないよう、終わらせずに記録だけ残す。
            ExecutionLogger.Warn("StandardAppLanguage: 時間内に終わらない（止めずに離れる）");
            return;
        }
        process.WaitForExit();
        string stderr = stderrTask.GetAwaiter().GetResult().Trim();
        ExecutionLogger.Info($"StandardAppLanguage: 終わり exit={process.ExitCode}" +
                             (stderr.Length == 0 ? string.Empty : $" err=[{stderr.Replace("\r", "").Replace("\n", " / ")}]"));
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
}
