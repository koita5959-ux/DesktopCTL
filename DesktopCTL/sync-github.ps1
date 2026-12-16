<#
ローカルGit（Linuxサーバー上の実体）をGitHubへ同期する標準フロー。
AGENTS.md第4章「Linuxサーバー上の実体を正とする」に従い、送る向きは原則ローカル→GitHubの一方向。
例外として、GitHub側の保存が docs/ の中だけを変えている場合に限り、取り込んでから送る（Claude.aiがGitHubのdocs/へ直接保存した資料）。
docs/ 以外に触れるGitHub側の保存があれば、取り込まずに止めて報告する。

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

# --- 3b. ローカルにないGitHub側の保存が docs/ の中だけなら取り込む ---
if (-not $isAncestor) {
    & git -C $root merge-base $localHead $remoteHead *> $null
    if ($LASTEXITCODE -eq 0) {
        $remoteOnly = @(Invoke-Git rev-list "$localHead..$remoteHead" | Where-Object { $_ })
        # 保存ごとに変えたファイルを調べる（名前の変更は元と先の両方を数える）
        # NUL区切りで受け取り、日本語名などが引用符付きの記号に置き換えられないようにする
        $touched = @(((Invoke-Git log --format= --name-only --no-renames -m -z "$localHead..$remoteHead") -join "`n") -split "`0" | Where-Object { $_ } | Sort-Object -Unique)
        $outside = @($touched | Where-Object { -not $_.StartsWith("docs/") })
        if ($outside.Count -gt 0) {
            Write-Host "GitHub側に、docs/ 以外に触れる保存があります（$($remoteOnly.Count)件）。取り込みません。" -ForegroundColor Yellow
            Write-Host "docs/ 以外のファイル:`n  $($outside -join "`n  ")"
        } else {
            Write-Host "GitHub側の docs/ の保存を取り込みます（$($remoteOnly.Count)件）:" -ForegroundColor Yellow
            Write-Host "  $($touched -join "`n  ")"
            & git -C $root merge-base --is-ancestor $localHead $remoteHead
            if ($LASTEXITCODE -eq 0) {
                Invoke-Git merge --ff-only "$remoteName/$remoteBranch" | Out-Null
            } else {
                $saved = $ErrorActionPreference
                $ErrorActionPreference = "Continue"
                $mergeOut = & git -C $root merge --no-ff --no-edit "$remoteName/$remoteBranch" 2>&1 | ForEach-Object { "$_" }
                $mergeCode = $LASTEXITCODE
                $ErrorActionPreference = $saved
                if ($mergeCode -ne 0) {
                    & git -C $root merge --abort 2>&1 | Out-Null
                    throw "docs/ の取り込みで食い違いが起きたため、取り込みを取り消して止めました。`n$mergeOut"
                }
            }
            $localHead = (Invoke-Git rev-parse HEAD).Trim()
            Write-Host "取り込み後のローカル: $localHead"
            if ($localHead -eq $remoteHead) {
                Write-Host "GitHubは最新です。送るものはありません。" -ForegroundColor Green
                exit 0
            }
            $isAncestor = $true
        }
    }
}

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
