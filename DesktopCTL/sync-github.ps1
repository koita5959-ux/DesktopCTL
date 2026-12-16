<#
ローカルGit（Linuxサーバー上の実体）をGitHubへ同期する標準フロー。
AGENTS.md第4章「Linuxサーバー上の実体を正とする」に従い、送る向きはローカル→GitHubの一方向だけ。
GitHub側の変更を取り込むことはしない（Claude.aiの資料はdocs/へ写してからGit保存する）。

前提:
  - 作業ツリーに未保存の変更がないこと（Git保存の後に実行する）
  - GitHubへの認証は、このPCのGitの資格情報管理に任せる（スクリプトに認証情報を書かない）

実行例:
  powershell -File sync-github.ps1            ふだんの同期（GitHubがローカルの過去の状態のときだけ送る）
  powershell -File sync-github.ps1 -Replace   GitHubの履歴がローカルとつながっていないとき、ローカルで置き換える
#>

param(
    [switch]$Replace
)

$ErrorActionPreference = "Stop"
$root = (Get-Item -LiteralPath (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) "..")).FullName
$remoteName = "github"
$remoteUrl = "https://github.com/koita5959-ux/DesktopCTL.git"
$localBranch = "main"
$remoteBranch = "main"

function Invoke-Git {
    # gitは正常時の経過もエラー出力へ出すため、実行中はPowerShellのエラー扱いを止め、終了コードだけで判定する
    $saved = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $output = & git -C $root @args 2>&1 | ForEach-Object { "$_" }
    $ErrorActionPreference = $saved
    if ($LASTEXITCODE -ne 0) {
        throw "git $($args -join ' ') が失敗しました。`n$output"
    }
    return $output
}

Write-Host "Gitルート: $root"

# --- 1. 未保存の変更がないことを確かめる ---
$dirty = Invoke-Git status --porcelain
if ($dirty) {
    throw "未保存の変更があります。Git保存してから実行してください。`n$($dirty -join "`n")"
}
$current = (Invoke-Git rev-parse --abbrev-ref HEAD).Trim()
if ($current -ne $localBranch) {
    throw "現在のブランチが $current です。$localBranch で実行してください。"
}

# --- 2. 送り先（ローカル設定のみ）を確かめる ---
$remotes = @(Invoke-Git remote)
if ($remotes -notcontains $remoteName) {
    Invoke-Git remote add $remoteName $remoteUrl | Out-Null
    Write-Host "送り先を登録しました: $remoteUrl"
} else {
    # 送り先が以前のもの（ReDesktop時代のリポジトリー等）なら、このスクリプトの送り先へ揃える。
    $registeredUrl = (Invoke-Git remote get-url $remoteName).Trim()
    if ($registeredUrl -ne $remoteUrl) {
        Invoke-Git remote set-url $remoteName $remoteUrl | Out-Null
        Write-Host "送り先を変更しました: $registeredUrl -> $remoteUrl"
    }
}

# --- 3. GitHubの現状を取得し、ローカルの過去の状態か確かめる ---
# 作ったばかりの空のリポジトリーには送り先のブランチがないため、そのまま最初の送信をする。
$remoteRefs = @(Invoke-Git ls-remote --heads $remoteName $remoteBranch)
if (-not ($remoteRefs | Where-Object { $_ })) {
    Write-Host "GitHubに $remoteBranch がないため、最初の送信をします。" -ForegroundColor Yellow
    Invoke-Git push $remoteName "${localBranch}:${remoteBranch}" | Out-Null
    Invoke-Git fetch $remoteName $remoteBranch | Out-Null
    $first = (Invoke-Git rev-parse "$remoteName/$remoteBranch").Trim()
    $localFirst = (Invoke-Git rev-parse HEAD).Trim()
    if ($first -ne $localFirst) {
        throw "送信後のGitHubがローカルと一致しません。GitHub=$first ローカル=$localFirst"
    }
    Write-Host "GitHubへ同期しました: $first" -ForegroundColor Green
    exit 0
}

Invoke-Git fetch $remoteName $remoteBranch | Out-Null
$localHead = (Invoke-Git rev-parse HEAD).Trim()
$remoteHead = (Invoke-Git rev-parse "$remoteName/$remoteBranch").Trim()
Write-Host "ローカル: $localHead"
Write-Host "GitHub  : $remoteHead"

if ($localHead -eq $remoteHead) {
    Write-Host "GitHubは最新です。送るものはありません。" -ForegroundColor Green
    exit 0
}

& git -C $root merge-base --is-ancestor $remoteHead $localHead
$isAncestor = ($LASTEXITCODE -eq 0)

# --- 4. 送る ---
if ($isAncestor) {
    Invoke-Git push $remoteName "${localBranch}:${remoteBranch}" | Out-Null
} elseif ($Replace) {
    Write-Host "GitHubの履歴はローカルとつながっていないため、ローカルで置き換えます。" -ForegroundColor Yellow
    Invoke-Git push "--force-with-lease=${remoteBranch}:${remoteHead}" $remoteName "${localBranch}:${remoteBranch}" | Out-Null
} else {
    throw "GitHubの履歴がローカルとつながっていません。Linux上の実体で置き換えてよい場合は -Replace を付けて実行してください。"
}

# --- 5. 結果を確かめる ---
Invoke-Git fetch $remoteName $remoteBranch | Out-Null
$after = (Invoke-Git rev-parse "$remoteName/$remoteBranch").Trim()
if ($after -ne $localHead) {
    throw "送信後のGitHubがローカルと一致しません。GitHub=$after ローカル=$localHead"
}
Write-Host "GitHubへ同期しました: $after" -ForegroundColor Green
