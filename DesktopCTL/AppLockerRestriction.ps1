<#
DesktopCTL の許可範囲を、Windows の実行判定（AppLocker）へ書き込む・取り除く。
管理者の権限で動く補助役（AppLockerRestriction.cs）が、admin\work に置いて実行する。
docs/許可範囲リスト仕様_v0.1.md 6章・6-2 に従う。

・書くのは「実行ファイル」「ストアアプリ」「インストーラー（.msi など）」の3種類。モードは記録だけ（監査）か、実際に止める（mode=enforce）
・管理者（Administrators）の全許可と、起動アカウント以外の標準ユーザー（otherAccounts）の全許可を必ず一緒に書く
・起動アカウントには仮の②（Windows の中・Windows の部品のストアアプリ。windowsExceptions と設定は例外）を書く
・一覧から作るルールは、起動アカウントの SID だけに向ける
・自分のルールには名前の先頭に「DesktopCTL:」をつけ、識別子（GUID）を結果に返す
・既存のルール（名前の目印がなく、前回の識別子にもないもの）には触れない

入力（JSON）: action(apply/remove), mode(audit/enforce), userSid, windowsExceptions[], otherAccounts[{name,sid}], previousIds, rows[{key,name,kind,path,pfn,unsignedRule,companionFolder,companionExceptions[]}],
              denyRows[{key,name,path,rulePaths[]}]（「仕事の範囲」で使えないにしたもの。起動アカウントだけに拒否を書く）,
              appIdServiceOriginalStart, workDir, resetService（インストーラーの初期化のときだけ true）,
              reflectTimeoutSec（Windows の反映を待つ秒数。0 なら待たない）
出力（JSON）: 下の $out
#>
param(
    [Parameter(Mandatory = $true)][string]$InputPath,
    [Parameter(Mandatory = $true)][string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$prefix = 'DesktopCTL:'
$adminSid = 'S-1-5-32-544'
$anyVersion = '<BinaryVersionRange LowSection="0.0.0.0" HighSection="*" />'

$in = Get-Content -LiteralPath $InputPath -Raw -Encoding UTF8 | ConvertFrom-Json
$out = [ordered]@{
    status                   = 'ok'
    message                  = ''
    rules                    = @()
    adminRuleIds             = @()
    removedIds               = @()
    skipped                  = @()
    warnings                 = @()
    collections              = [ordered]@{}
    appIdServiceOriginalStart = $in.appIdServiceOriginalStart
    appIdServiceStartNow     = ''
    verified                 = $false
    reflected                = $null
    reflectMs                = 0
}

function Esc([string]$s) { [System.Security.SecurityElement]::Escape($s) }

function Get-RuleElements($collection) {
    @($collection.ChildNodes | Where-Object { $_.NodeType -eq 'Element' -and $_.LocalName -like '*Rule' })
}

function Get-Collection($root, [string]$type) {
    $c = $root.SelectSingleNode("RuleCollection[@Type='$type']")
    if (-not $c) {
        $c = $root.OwnerDocument.CreateElement('RuleCollection')
        $c.SetAttribute('Type', $type)
        $c.SetAttribute('EnforcementMode', 'NotConfigured')
        [void]$root.AppendChild($c)
    }
    return $c
}

function Add-Rule($collection, [string]$kind, [string]$name, [string]$sid, [string]$conditionXml, [string]$exceptionsXml = '', [string]$action = 'Allow') {
    $id = [guid]::NewGuid().ToString()
    $frag = $collection.OwnerDocument.CreateDocumentFragment()
    $exceptions = if ($exceptionsXml) { "<Exceptions>$exceptionsXml</Exceptions>" } else { '' }
    $frag.InnerXml = "<$kind Id=""$id"" Name=""$(Esc $name)"" Description=""DesktopCTL"" UserOrGroupSid=""$sid"" Action=""$action""><Conditions>$conditionXml</Conditions>$exceptions</$kind>"
    # 拡張情報（RuleCollectionExtensions）があれば、その前に置く
    $ext = $collection.SelectSingleNode('RuleCollectionExtensions')
    if ($ext) { [void]$collection.InsertBefore($frag, $ext) } else { [void]$collection.AppendChild($frag) }
    return $id
}

function Skip($row, [string]$reason) {
    $script:out.skipped += [ordered]@{ key = $row.key; name = $row.name; reason = $reason }
}

try {
    Import-Module AppLocker

    # --- 1. いまのルールを読み、DesktopCTL のルールだけを取り除く ---
    $current = Get-AppLockerPolicy -Local -Xml
    [xml]$doc = if ($current) { $current } else { '<AppLockerPolicy Version="1" />' }
    $root = $doc.DocumentElement
    $previousIds = @($in.previousIds)
    foreach ($col in @($root.SelectNodes('RuleCollection'))) {
        foreach ($rule in (Get-RuleElements $col)) {
            $id = $rule.GetAttribute('Id')
            $name = $rule.GetAttribute('Name')
            if (($previousIds -contains $id) -or $name.StartsWith($prefix)) {
                [void]$col.RemoveChild($rule)
                $out.removedIds += $id
            }
        }
    }

    $exe = Get-Collection $root 'Exe'
    $appx = Get-Collection $root 'Appx'
    $msi = Get-Collection $root 'Msi'
    # 取り除いた後に残っているのは、DesktopCTL 以外のルール
    $foreign = [ordered]@{ Exe = (Get-RuleElements $exe).Count; Appx = (Get-RuleElements $appx).Count; Msi = (Get-RuleElements $msi).Count }
    foreach ($type in $foreign.Keys) {
        if ($foreign[$type] -gt 0) {
            $out.warnings += "このPCには、DesktopCTL 以外の AppLocker のルールがあります（$type に $($foreign[$type]) 本）。それには触れず、モードも変えません。"
        }
    }

    if ($in.action -eq 'apply') {
        # --- 2. 管理者の全許可（最初に書く） ---
        $out.adminRuleIds += Add-Rule $exe 'FilePathRule' "$prefix 管理者の全許可（実行ファイル）" $adminSid '<FilePathCondition Path="*" />'
        $out.adminRuleIds += Add-Rule $appx 'FilePublisherRule' "$prefix 管理者の全許可（ストアアプリ）" $adminSid `
            "<FilePublisherCondition PublisherName=""*"" ProductName=""*"" BinaryName=""*"">$anyVersion</FilePublisherCondition>"

        # --- 2b. 起動アカウント以外の標準ユーザーの全許可（止めるモードで画面が真っ暗にならないように） ---
        foreach ($other in @($in.otherAccounts)) {
            $out.adminRuleIds += Add-Rule $exe 'FilePathRule' "$prefix 全許可 $($other.name)（実行ファイル）" $other.sid '<FilePathCondition Path="*" />'
            $out.adminRuleIds += Add-Rule $appx 'FilePublisherRule' "$prefix 全許可 $($other.name)（ストアアプリ）" $other.sid `
                "<FilePublisherCondition PublisherName=""*"" ProductName=""*"" BinaryName=""*"">$anyVersion</FilePublisherCondition>"
        }

        # --- 2b-2. Windows 自身が動かすものの全許可（2026-12-17 実機：止めるモードでユーザーの切り替えをすると、
        #     新しい画面の dwm.exe（DWM-N、S-1-5-90-0-N）・fontdrvhost.exe（UMFD-N、S-1-5-96-0-N）が止められ、
        #     サインインのやり直しが続いてフリーズした。管理者の許可の画面などを動かす SYSTEM でも止められていた） ---
        foreach ($sys in @(
                @{ name = 'SYSTEM'; sid = 'S-1-5-18' },
                @{ name = 'LOCAL SERVICE'; sid = 'S-1-5-19' },
                @{ name = 'NETWORK SERVICE'; sid = 'S-1-5-20' })) {
            $out.adminRuleIds += Add-Rule $exe 'FilePathRule' "$prefix 全許可 Windows 自身 $($sys.name)（実行ファイル）" $sys.sid '<FilePathCondition Path="*" />'
        }
        # DWM-N・UMFD-N は番号が画面ごとに変わるため、その2つの実行ファイルだけを全員に通す（利用者が動かしても害はない）
        foreach ($p in @('%SYSTEM32%\dwm.exe', '%SYSTEM32%\fontdrvhost.exe')) {
            $out.adminRuleIds += Add-Rule $exe 'FilePathRule' "$prefix 全許可 Windows 自身 $p" 'S-1-1-0' "<FilePathCondition Path=""$p"" />"
        }

        # --- 2b-3. インストーラー（.msi など）。起動アカウントには入れさせない（2027-01-02利用者合意：インストールと更新は管理者が行う）。
        #     ほかの人と Windows 自身は今までどおり。入れ終えたアプリの修復に使う、Windows の控えの場所だけは全員に通す（利用者は書けない） ---
        foreach ($who in @(@{ name = '管理者'; sid = $adminSid }, @{ name = 'SYSTEM'; sid = 'S-1-5-18' }, @{ name = 'LOCAL SERVICE'; sid = 'S-1-5-19' }, @{ name = 'NETWORK SERVICE'; sid = 'S-1-5-20' }) + @($in.otherAccounts | Where-Object { $_ })) {
            $out.adminRuleIds += Add-Rule $msi 'FilePathRule' "$prefix 全許可 $($who.name)（インストーラー）" $who.sid '<FilePathCondition Path="*" />'
        }
        $out.adminRuleIds += Add-Rule $msi 'FilePathRule' "$prefix 入れ終えたアプリの修復" 'S-1-1-0' '<FilePathCondition Path="%WINDIR%\Installer\*" />'

        # --- 2c. 仮の②：Windows の中（起動アカウント）。制限を外せる道具・利用者が書ける場所は例外で止める ---
        $sid = $in.userSid
        $winExceptions = (@($in.windowsExceptions) | ForEach-Object { "<FilePathCondition Path=""$(Esc $_)"" />" }) -join ''
        $id = Add-Rule $exe 'FilePathRule' "$prefix Windows の中（仮）" $sid '<FilePathCondition Path="%WINDIR%\*" />' $winExceptions
        $out.rules += [ordered]@{ appKey = '%WINDIR%\*'; appName = 'Windows の中（仮）'; ruleId = $id; ruleName = "$prefix Windows の中（仮）"; collection = 'Exe'; kind = 'path'; condition = "%WINDIR%\* 例外 $(@($in.windowsExceptions).Count) 件" }
        $winPublisher = 'CN=Microsoft Windows, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
        $appxException = "<FilePublisherCondition PublisherName=""$(Esc $winPublisher)"" ProductName=""windows.immersivecontrolpanel"" BinaryName=""*"">$anyVersion</FilePublisherCondition>"
        $id = Add-Rule $appx 'FilePublisherRule' "$prefix Windows の部品（仮）" $sid `
            "<FilePublisherCondition PublisherName=""$(Esc $winPublisher)"" ProductName=""*"" BinaryName=""*"">$anyVersion</FilePublisherCondition>" $appxException
        $out.rules += [ordered]@{ appKey = $winPublisher; appName = 'Windows の部品（仮）'; ruleId = $id; ruleName = "$prefix Windows の部品（仮）"; collection = 'Appx'; kind = 'publisher'; condition = "$winPublisher 例外 windows.immersivecontrolpanel" }

        # --- 2d. 仕事の範囲で「使えない」にしたもの（拒否。許可より先に見られる）。拒否は打ち消せないため、起動アカウントのほかには書かない ---
        foreach ($row in @($in.denyRows | Where-Object { $_ })) {
            try {
                if (-not $sid -or -not $sid.StartsWith('S-1-5-21-')) { throw '相手が起動アカウントではない' }
                foreach ($path in @($row.rulePaths)) {
                    $id = Add-Rule $exe 'FilePathRule' "$prefix $($row.name)" $sid "<FilePathCondition Path=""$(Esc $path)"" />" '' 'Deny'
                    $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Exe'; kind = 'path'; condition = "拒否 $path" }
                }
                # 別のフォルダーへ写したものも止める
                if (Test-Path -LiteralPath $row.path -PathType Leaf) {
                    $pub = (Get-AppLockerFileInformation -Path $row.path).Publisher
                    if ($pub -and $pub.PublisherName -and $pub.BinaryName -and $pub.BinaryName -ne '*') {
                        $cond = "<FilePublisherCondition PublisherName=""$(Esc $pub.PublisherName)"" ProductName=""$(Esc $pub.ProductName)"" BinaryName=""$(Esc $pub.BinaryName)"">$anyVersion</FilePublisherCondition>"
                        $id = Add-Rule $exe 'FilePublisherRule' "$prefix $($row.name)" $sid $cond '' 'Deny'
                        $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Exe'; kind = 'publisher'; condition = "拒否 $($pub.PublisherName) / $($pub.ProductName) / $($pub.BinaryName)" }
                    }
                }
            } catch {
                Skip $row "止めるルールを作れない: $($_.Exception.Message)"
            }
        }

        # --- 3. 一覧の1行ごとのルール（起動アカウントの SID だけ） ---
        $packages = $null
        $companions = @{}
        foreach ($row in @($in.rows)) {
            try {
                if ($row.kind -eq 'skip') {
                    Skip $row $row.unsignedRule
                    continue
                }
                if ($row.kind -eq 'folder') {
                    # アプリの構成のフォルダー（2026-12-22利用者合意。案）：中をまとめて通す。一覧にあって許可していないアプリは例外
                    if (-not (Test-Path -LiteralPath $row.path -PathType Container)) { Skip $row 'フォルダーが見つからない'; continue }
                    $path = $row.path.TrimEnd('\') + '\*'
                    $denied = @($row.companionExceptions | Where-Object { $_ })
                    $exceptions = ($denied | ForEach-Object { "<FilePathCondition Path=""$(Esc $_)"" />" }) -join ''
                    $id = Add-Rule $exe 'FilePathRule' "$prefix $($row.name)" $sid "<FilePathCondition Path=""$(Esc $path)"" />" $exceptions
                    $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Exe'; kind = 'path'; condition = "$path 例外 $($denied.Count) 件" }
                    continue
                }
                if ($row.kind -eq 'appx') {
                    if ($null -eq $packages) { $packages = @(Get-AppxPackage -AllUsers) }
                    $pkg = $packages | Where-Object { $_.PackageFamilyName -eq $row.pfn } | Select-Object -First 1
                    if (-not $pkg) { Skip $row 'ストアアプリのパッケージが見つからない'; continue }
                    $info = Get-AppLockerFileInformation -Packages $pkg
                    $pub = $info.Publisher
                    if (-not $pub -or -not $pub.PublisherName) { Skip $row 'パッケージの発行元を読めない'; continue }
                    $cond = "<FilePublisherCondition PublisherName=""$(Esc $pub.PublisherName)"" ProductName=""$(Esc $pub.ProductName)"" BinaryName=""*"">$anyVersion</FilePublisherCondition>"
                    $id = Add-Rule $appx 'FilePublisherRule' "$prefix $($row.name)" $sid $cond
                    $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Appx'; kind = 'publisher'; condition = "$($pub.PublisherName) / $($pub.ProductName)" }
                    # 中身が普通のプログラムのストアアプリ（Snipping Tool・メモ帳など）は、実行ファイルとしても判定されうるため、
                    # そのパッケージのフォルダーも通す（WindowsApps は利用者が書けない。版は問わない）
                    if (-not $companions.ContainsKey($row.pfn)) {
                        $companions[$row.pfn] = $true
                        $path = '%PROGRAMFILES%\WindowsApps\' + $row.pfn.Substring(0, $row.pfn.LastIndexOf('_')) + '_*'
                        $id = Add-Rule $exe 'FilePathRule' "$prefix $($row.name) の中身" $sid "<FilePathCondition Path=""$(Esc $path)"" />"
                        $out.rules += [ordered]@{ appKey = $row.key; appName = "$($row.name) の中身"; ruleId = $id; ruleName = "$prefix $($row.name) の中身"; collection = 'Exe'; kind = 'path'; condition = $path }
                    }
                    continue
                }

                if (-not (Test-Path -LiteralPath $row.path -PathType Leaf)) { Skip $row '実行ファイルが見つからない'; continue }
                $info = Get-AppLockerFileInformation -Path $row.path
                $pub = $info.Publisher
                if ($pub -and $pub.PublisherName) {
                    # 署名あり：発行元＋製品名＋ファイル名。版は問わない（更新しても外れない）
                    $cond = "<FilePublisherCondition PublisherName=""$(Esc $pub.PublisherName)"" ProductName=""$(Esc $pub.ProductName)"" BinaryName=""$(Esc $pub.BinaryName)"">$anyVersion</FilePublisherCondition>"
                    $id = Add-Rule $exe 'FilePublisherRule' "$prefix $($row.name)" $sid $cond
                    $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Exe'; kind = 'publisher'; condition = "$($pub.PublisherName) / $($pub.ProductName) / $($pub.BinaryName)" }
                } elseif ($row.unsignedRule -eq 'folder' -or $row.unsignedRule -eq 'file') {
                    # 署名なし：そのファイルを場所で通す（アプリのフォルダーは下の補助部品のルールで通す）
                    $path = if ($row.unsignedRule -eq 'folder') { (Split-Path -Parent $row.path) + '\*' } else { $row.path }
                    $id = Add-Rule $exe 'FilePathRule' "$prefix $($row.name)" $sid "<FilePathCondition Path=""$(Esc $path)"" />"
                    $out.rules += [ordered]@{ appKey = $row.key; appName = $row.name; ruleId = $id; ruleName = "$prefix $($row.name)"; collection = 'Exe'; kind = 'path'; condition = $path }
                } else {
                    Skip $row '署名がなく、利用者が書ける場所にあるため許可できない'
                }
                # 補助部品：同じインストール先をまとめて通す（一覧にあって許可していないアプリは例外）。フォルダーごとに1本
                if ($row.companionFolder -and -not $companions.ContainsKey($row.companionFolder)) {
                    $companions[$row.companionFolder] = $true
                    $path = $row.companionFolder + '\*'
                    $denied = @($row.companionExceptions | Where-Object { $_ })
                    $exceptions = ($denied | ForEach-Object { "<FilePathCondition Path=""$(Esc $_)"" />" }) -join ''
                    $id = Add-Rule $exe 'FilePathRule' "$prefix $($row.name) の補助部品" $sid "<FilePathCondition Path=""$(Esc $path)"" />" $exceptions
                    $out.rules += [ordered]@{ appKey = $row.key; appName = "$($row.name) の補助部品"; ruleId = $id; ruleName = "$prefix $($row.name) の補助部品"; collection = 'Exe'; kind = 'path'; condition = "$path 例外 $($denied.Count) 件" }
                }
            } catch {
                Skip $row "ルールを作れない: $($_.Exception.Message)"
            }
        }
    }

    # --- 4. モード（DesktopCTL 以外のルールがない種類だけ決める） ---
    foreach ($pair in @(@('Exe', $exe), @('Appx', $appx), @('Msi', $msi))) {
        $type = $pair[0]; $col = $pair[1]
        if ($foreign[$type] -eq 0) {
            $mode = if ($in.action -ne 'apply') { 'NotConfigured' } elseif ($in.mode -eq 'enforce') { 'Enabled' } else { 'AuditOnly' }
            $col.SetAttribute('EnforcementMode', $mode)
        }
        $out.collections[$type] = $col.GetAttribute('EnforcementMode')
    }

    # --- 5. 書き込み、読み戻して確かめる ---
    $policyPath = Join-Path $in.workDir 'applocker-policy.xml'
    $doc.Save($policyPath)
    $writtenAt = Get-Date
    Set-AppLockerPolicy -XmlPolicy $policyPath
    [xml]$check = Get-AppLockerPolicy -Local -Xml
    $present = @($check.SelectNodes('//*[@Id]') | ForEach-Object { $_.GetAttribute('Id') })
    $ours = @($check.SelectNodes('//*[@Name]') | Where-Object { $_.GetAttribute('Name').StartsWith($prefix) })
    if ($in.action -eq 'apply') {
        $expected = @($out.adminRuleIds) + @($out.rules | ForEach-Object { $_.ruleId })
        $missing = @($expected | Where-Object { $present -notcontains $_ })
        $out.verified = ($missing.Count -eq 0 -and $ours.Count -eq $expected.Count)
        if (-not $out.verified) { $out.warnings += "読み戻しで一致しない: 見つからない識別子 $($missing.Count) 件、DesktopCTL のルール $($ours.Count) 本（期待 $($expected.Count) 本）" }
    } else {
        $out.verified = ($ours.Count -eq 0)
        if (-not $out.verified) { $out.warnings += "読み戻しで DesktopCTL のルールが $($ours.Count) 本残っている" }
    }

    # --- 6. Application Identity サービス（AppLocker が働くのに必要） ---
    $svc = Get-Service -Name AppIDSvc
    if ($in.action -eq 'apply') {
        if (-not $out.appIdServiceOriginalStart) { $out.appIdServiceOriginalStart = "$($svc.StartType)" }
        $sc = & sc.exe config AppIDSvc start= auto 2>&1
        if ($LASTEXITCODE -ne 0) { $out.warnings += "Application Identity を自動起動にできない: $sc" }
        try { Start-Service -Name AppIDSvc } catch { $out.warnings += "Application Identity を開始できない: $($_.Exception.Message)" }
        if ($in.mode -eq 'enforce') {
            $svc = Get-Service -Name AppIDSvc
            if ($svc.Status -ne 'Running') { $out.warnings += "Windows の制限を働かせるサービス（Application Identity）が動いていないため、まだ止まりません（今の状態: $($svc.Status)）。" }
        }
    } elseif ($in.resetService) {
        # インストーラーの初期化：DesktopCTL 以外のルールがなく、自動起動になっているときだけ Windows 標準（手動）に戻す
        if (($foreign.Exe + $foreign.Appx + $foreign.Msi) -eq 0 -and "$($svc.StartType)" -eq 'Automatic') {
            $sc = & sc.exe config AppIDSvc start= demand 2>&1
            if ($LASTEXITCODE -ne 0) { $out.warnings += "Application Identity を Windows 標準（手動）に戻せない: $sc" }
        }
    } elseif (-not $in.restoreService) {
        # 解除：ルールを取り除くだけにし、サービスの起動方法には触れない（ルールがなければ何も止めない）
        $out.appIdServiceOriginalStart = $null
    } elseif ($out.appIdServiceOriginalStart) {
        $map = @{ Manual = 'demand'; Automatic = 'auto'; Disabled = 'disabled' }
        $back = $map["$($out.appIdServiceOriginalStart)"]
        if ($back) {
            $sc = & sc.exe config AppIDSvc start= $back 2>&1
            if ($LASTEXITCODE -ne 0) { $out.warnings += "Application Identity を元の起動方法（$($out.appIdServiceOriginalStart)）に戻せない: $sc" }
            else { $out.appIdServiceOriginalStart = $null }
        }
    }
    $svc = Get-Service -Name AppIDSvc
    $out.appIdServiceStartNow = "$($svc.StartType) / $($svc.Status)"

    # --- 7. Windows が実際に反映するまで待つ ---
    # 書き込みと読み戻しが済んでも、Windows が読み直すまでは前のルールで止まり続ける。ふだんは一瞬だが、
    # PCの起動から2分あまりの間は、起動後の最初の読み直しまで待たされた（2026-12-22 実機：解除から24秒、
    # 標準_A の設定とコマンドが止まった）。すぐ反映されなければ、Windows 自身の読み直しの作業を促す。
    $timeout = [int]$in.reflectTimeoutSec
    $changed = ($in.action -eq 'apply') -or ($out.removedIds.Count -gt 0)
    if ($timeout -gt 0 -and $changed) {
        $logName = 'Microsoft-Windows-AppLocker/EXE and DLL'
        $compiled = Join-Path $env:windir 'System32\AppLocker\Exe.AppLocker'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        $nudgeAt = 3
        $out.reflected = $false
        while ($true) {
            $file = Get-Item -LiteralPath $compiled -Force -ErrorAction SilentlyContinue
            $applied = Get-WinEvent -FilterHashtable @{ LogName = $logName; Id = 8001; StartTime = $writtenAt } -MaxEvents 1 -ErrorAction SilentlyContinue
            if ($applied -and $file -and $file.LastWriteTime -ge $writtenAt) { $out.reflected = $true; break }
            if ($watch.Elapsed.TotalSeconds -ge $timeout) { break }
            if ($watch.Elapsed.TotalSeconds -ge $nudgeAt) {
                try { Start-ScheduledTask -TaskPath '\Microsoft\Windows\AppID\' -TaskName 'PolicyConverter' }
                catch { $out.warnings += "Windows に反映を促せない: $($_.Exception.Message)"; $nudgeAt = [double]::MaxValue; continue }
                $nudgeAt += 30
            }
            Start-Sleep -Milliseconds 500
        }
        $out.reflectMs = [int]$watch.ElapsedMilliseconds
    }
} catch {
    $out.status = 'failed'
    $out.message = $_.Exception.Message
}

$out | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutputPath -Encoding UTF8
