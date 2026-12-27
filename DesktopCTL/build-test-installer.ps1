<#
テスト用（署名なし）インストーラー生成の標準フロー。
AGENTS.md「標準生成フロー / テスト用（署名なし）」のうち、
作業ツリー確認とGit保存を除く実処理（publish〜検証〜整理）を1本にまとめたもの。
Windows実機（Sドライブ経由）での実行を前提とする。
ソースを PC 本体の一時フォルダーへ写して作り、完成した3つだけを builds へ置く。
途中のファイルを S: で読み書きすると約4倍の時間がかかるため（2026-12-27 測定）。

このスクリプトが保証するのはビルド・パッケージングが成立することだけであり、
.csのロジックが正しいことは保証しない（構文エラーは拾えるがロジックの誤りは拾えない）。
.csを修正した場合は、必要なロジック確認・個別テストを事前に済ませること。
dotnet publishは内部でReleaseビルドを行うため、生成直前の単独dotnet buildは重複実行しない。

実行例:
  pwsh -File build-test-installer.ps1
  powershell -File build-test-installer.ps1 -IsccPath "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
#>

param(
    [string]$IsccPath = ""
)

$ErrorActionPreference = "Stop"
$source = Split-Path -Parent $MyInvocation.MyCommand.Path
$finalDir = (Get-Item -LiteralPath "$source\..\builds").FullName
$work = Join-Path $env:TEMP "DesktopCTL_build"
$root = "$work\DesktopCTL"
$buildsDir = "$work\builds"

function Write-Step($message) {
    Write-Host "==== $message ====" -ForegroundColor Cyan
}

$swTotal = [System.Diagnostics.Stopwatch]::StartNew()
$sw = [System.Diagnostics.Stopwatch]::StartNew()

# --- 0. ソースを PC 本体へ写す ---
Write-Step "ソースを PC 本体へ写す"
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $root, $buildsDir | Out-Null
Get-ChildItem -LiteralPath $source -Force |
    Where-Object { @("bin", "obj", "publish", "zip_tmp") -notcontains $_.Name } |
    Copy-Item -Destination $root -Recurse -Force
Set-Location $root
Write-Host "所要時間: $($sw.Elapsed)"

# --- バージョン確認 ---
$version = (Select-String -Path "$root\DesktopCTL.csproj" -Pattern "<Version>([\d.]+)</Version>").Matches[0].Groups[1].Value
$setupVersion = (Select-String -Path "$root\setup.iss" -Pattern '^#define MyAppVersion "([\d.]+)"').Matches[0].Groups[1].Value
if ($version -ne $setupVersion) {
    throw "バージョンが一致しません。DesktopCTL.csproj=$version setup.iss=$setupVersion"
}
Write-Host "対象バージョン: $version"

$exeName = "DesktopCTL_v${version}_setup.exe"
$zipName = "DesktopCTL_v${version}_setup.zip"
$shaName = "DesktopCTL_v${version}_setup.SHA256.txt"

if ($IsccPath -eq "") {
    $candidates = @(
        "H:\VSCodium\portable-tools\innosetup\ISCC.exe",
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe"
    )
    $IsccPath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $IsccPath) {
        throw "ISCC.exeが見つかりません。-IsccPathで明示してください。"
    }
}
Write-Host "ISCC: $IsccPath"

# --- 1. Releaseビルド＋publish ---
# dotnet publishは内部でビルドを行うため、単体buildは行わない
# （二重作業。エラー検知はpublish単体でも成立する）。
# このビルドが通ることは構文・型の妥当性を示すだけで、ロジックの正しさは示さない。
Write-Step "1/5 Releaseビルド＋publish (win-x64, self-contained, single-file)"
$sw.Restart()
dotnet publish "$root\DesktopCTL.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o "$root\publish"
if ($LASTEXITCODE -ne 0) { throw "publish失敗" }
Write-Host "所要時間: $($sw.Elapsed)"

# --- 2. 未署名確認 ---
Write-Step "2/5 未署名確認"
$sw.Restart()
$sig = Get-AuthenticodeSignature "$root\publish\DesktopCTL.exe"
if ($sig.Status -ne "NotSigned") {
    throw "DesktopCTL.exeが未署名ではありません（Status=$($sig.Status)）。テスト用フローの前提が崩れています。"
}
Write-Host "未署名を確認: Status=$($sig.Status) 所要時間=$($sw.Elapsed)"

# --- 3. Inno Setup実行（署名定義なし） ---
# 生成直後の未署名exeをアンチウイルスのリアルタイムスキャンが掴み、Inno Setup側の
# EndUpdateResourceが失敗することがある（実機確認：builds/publishをスキャン除外に
# 追加した環境でも発生。除外自体は有効で、2回目以降は成功する一時的な競合）。
# 出力フォルダーの除外設定を都度確認させる代わりに、ここで少数回リトライする。
Write-Step "3/5 Inno Setup（署名なし）"
$sw.Restart()
$isccMaxAttempts = 3
for ($isccAttempt = 1; $isccAttempt -le $isccMaxAttempts; $isccAttempt++) {
    & $IsccPath "$root\setup.iss"
    if ($LASTEXITCODE -eq 0) { break }
    if ($isccAttempt -eq $isccMaxAttempts) { throw "Inno Setupコンパイル失敗（${isccMaxAttempts}回試行）" }
    Write-Host "Inno Setupコンパイル失敗（試行${isccAttempt}/${isccMaxAttempts}）。2秒後に再試行します。" -ForegroundColor Yellow
    Start-Sleep -Seconds 2
}
Write-Host "所要時間: $($sw.Elapsed)"

$installerExe = "$buildsDir\$exeName"
$sw.Restart()
$sig2 = Get-AuthenticodeSignature $installerExe
if ($sig2.Status -ne "NotSigned") {
    throw "生成されたインストーラーが未署名ではありません（Status=$($sig2.Status)）。"
}
Write-Host "インストーラー未署名を確認: Status=$($sig2.Status) 所要時間=$($sw.Elapsed)"

# --- 4. zip・SHA-256生成 ---
Write-Step "4/5 zip・SHA-256生成"
$sw.Restart()
$zipTmp = "$root\zip_tmp"
Remove-Item $zipTmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $zipTmp | Out-Null
Copy-Item $installerExe "$zipTmp\"
Copy-Item "$root\ご利用にあたって.txt" "$zipTmp\"

$hash = (Get-FileHash $installerExe -Algorithm SHA256).Hash.ToLower()
$shaPath = Join-Path $buildsDir $shaName
"$hash  $exeName" | Out-File -FilePath $shaPath -Encoding ascii -NoNewline
Copy-Item $shaPath $zipTmp

$zipPath = Join-Path $buildsDir $zipName
Compress-Archive -Path "$zipTmp\*" -DestinationPath $zipPath -Force

Write-Host "所要時間: $($sw.Elapsed)"

# --- 5. 検証 ---
Write-Step "5/5 成果物検証"
$sw.Restart()
$writtenHash = (Get-Content "$buildsDir\$shaName").Split(" ")[0]
if ($writtenHash -ne $hash) {
    throw "SHA256.txtの書き込み内容が計算値と一致しません。written=$writtenHash computed=$hash"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
$entryNames = $zip.Entries | ForEach-Object { $_.Name }
$zip.Dispose()
$expectedEntries = @($exeName, "ご利用にあたって.txt", $shaName)
foreach ($e in $expectedEntries) {
    if ($entryNames -notcontains $e) {
        throw "zip内に想定ファイルがありません: $e"
    }
}
Write-Host "SHA-256=$hash zip構成=$($entryNames -join ', ') 所要時間=$($sw.Elapsed)"

# --- 完成品を builds へ置く ---
$sw.Restart()
foreach ($f in @($exeName, $zipName, $shaName)) {
    Copy-Item "$buildsDir\$f" $finalDir -Force
    if ((Get-FileHash "$buildsDir\$f").Hash -ne (Get-FileHash "$finalDir\$f").Hash) {
        throw "builds へ置いたファイルが、作ったものと一致しません: $f"
    }
}
Write-Host "builds へ置いて一致を確認 所要時間=$($sw.Elapsed)"

# --- 実行の許可 ---
# Linux への SMB 接続のエクスプローラーからダブルクリックでインストールできる状態を標準にする（2026-12-16利用者指示）。
# Linux 側で新しく作られたファイルには実行の許可が付かないため、全員（S-1-1-0）に読み取りと実行を付ける。
foreach ($f in @($exeName, $zipName, $shaName)) {
    $target = Join-Path $finalDir $f
    & icacls.exe $target /grant "*S-1-1-0:(RX)" | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "実行の許可を付けられませんでした: $target（icacls 終了コード $LASTEXITCODE）"
    }
}
Write-Host "実行の許可（全員に読み取りと実行）を付与: $exeName, $zipName, $shaName"

# --- 旧バージョンの削除 ---
# 新しい版の生成と検証が済んだあとで、builds に残る旧バージョンの生成物を消す（2026-12-16利用者指示）。
$keep = @($exeName, $zipName, $shaName)
Get-ChildItem $finalDir -File -Filter "DesktopCTL_v*_setup*" |
    Where-Object { $keep -notcontains $_.Name } |
    ForEach-Object {
        Remove-Item $_.FullName -Force
        Write-Host "旧バージョンを削除: $($_.Name)"
    }

# --- 一時生成物の整理 ---
$sw.Restart()
Set-Location $env:TEMP
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
Write-Host "一時生成物削除 所要時間=$($sw.Elapsed)"

Write-Host ""
Write-Host "完了（合計 $($swTotal.Elapsed)）" -ForegroundColor Green
Write-Host "  $finalDir\$exeName"
Write-Host "  $finalDir\$zipName"
Write-Host "  $finalDir\$shaName"
Write-Host ""
Write-Host "Gitへのcommitは別途手動で行ってください（AGENTS.mdの方針によりスクリプトでは自動commitしない）。"
