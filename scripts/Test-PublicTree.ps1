#Requires -Version 7
<#
.SYNOPSIS
    公開前の検査。追跡中のファイルとコミットメッセージから、公開してはいけない情報を探します。

.DESCRIPTION
    検出するもの
    - プライベートIPアドレス（10.x、172.16〜31.x、192.168.x）
    - メールアドレス（GitHubのnoreply、example.com などの例示用ドメインを除く）
    - ユーザーフォルダーを含む絶対パス（X:\Users\<名前>）
    - トークンや秘密鍵の形式の文字列
    - AIの共同作者行（Co-Authored-By: Claude など）
    - 許可した拡張子以外のバイナリファイル

    特定の社名や個人名はこのスクリプトに書きません。それらは公開前に人が確認します。

.PARAMETER Root
    検査するリポジトリ。既定はこのスクリプトの親フォルダーです。

.PARAMETER AllCommits
    HEAD から辿れるすべてのコミットメッセージを検査します。既定では HEAD だけです。
#>
param(
    [string]$Root = (Split-Path -Parent $PSScriptRoot),
    [switch]$AllCommits
)

$ErrorActionPreference = 'Stop'
$git = @('-c', "safe.directory=$($Root -replace '\\', '/')", '-C', $Root)

$allowedBinary = @('.ico')
$rules = @(
    @{ Name = 'private-ip'; Pattern = '(?<![\d.])(10\.\d{1,3}|172\.(1[6-9]|2\d|3[01])|192\.168)\.\d{1,3}\.\d{1,3}(?![\d.])' }
    @{ Name = 'email'; Pattern = '[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}' }
    @{ Name = 'user-folder'; Pattern = '[A-Za-z]:\\Users\\(?!Public\\|Default\\|<|%|\$|\{)[^\\\s"''<>|`]+' }
    @{ Name = 'token'; Pattern = '\b(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[abpr]-[A-Za-z0-9-]{10,})' }
    @{ Name = 'private-key'; Pattern = '-----BEGIN [A-Z ]*PRIVATE KEY-----' }
    @{ Name = 'ai-coauthor'; Pattern = '(?i)co-authored-by:\s*claude|generated with \[?claude' }
)
$allowedEmail = '(?i)@(users\.noreply\.github\.com|example\.(com|org|net|invalid)|[a-z0-9.-]+\.(example|invalid|test))$'

$findings = [System.Collections.Generic.List[string]]::new()

function Test-Text([string]$Source, [string]$Text) {
    $lineNumber = 0
    foreach ($line in $Text -split "`r?`n") {
        $lineNumber++
        foreach ($rule in $rules) {
            foreach ($match in [regex]::Matches($line, $rule.Pattern)) {
                if ($rule.Name -eq 'email' -and $match.Value -match $allowedEmail) { continue }
                $shown = if ($rule.Name -in 'token', 'private-key') { $match.Value.Substring(0, [Math]::Min(6, $match.Value.Length)) + '…' } else { $match.Value }
                $findings.Add("${Source}:${lineNumber}: [$($rule.Name)] $shown")
            }
        }
    }
}

$files = & git @git ls-files -z
if ($LASTEXITCODE -ne 0) { throw 'git ls-files に失敗しました。' }
foreach ($file in ($files -split "`0" | Where-Object { $_ })) {
    $path = Join-Path $Root $file
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
    if ($file -eq 'scripts/Test-PublicTree.ps1') { continue }
    $bytes = [System.IO.File]::ReadAllBytes($path)
    if ([Array]::IndexOf($bytes, [byte]0) -ge 0) {
        if ([System.IO.Path]::GetExtension($file).ToLowerInvariant() -notin $allowedBinary) {
            $findings.Add("${file}: [binary] 許可していないバイナリファイル")
        }
        continue
    }
    Test-Text $file ([System.Text.Encoding]::UTF8.GetString($bytes))
}

[string[]]$range = if ($AllCommits) { @('HEAD') } else { @('-1', 'HEAD') }
$log = & git @git log --format='%H%n%an <%ae>%n%cn <%ce>%n%B%n--end--' @range
if ($LASTEXITCODE -ne 0) { throw 'git log に失敗しました。' }
$commit = ''
$buffer = [System.Collections.Generic.List[string]]::new()
foreach ($line in $log) {
    if ($line -eq '--end--') {
        Test-Text "commit $($commit.Substring(0, 7))" ($buffer -join "`n")
        $buffer.Clear()
        $commit = ''
        continue
    }
    if (-not $commit) { $commit = $line; continue }
    $buffer.Add($line)
}

if ($findings.Count -gt 0) {
    $findings | ForEach-Object { Write-Output $_ }
    Write-Output "公開前の検査で $($findings.Count) 件見つかりました。"
    exit 1
}
Write-Output '公開前の検査：問題は見つかりませんでした。'
