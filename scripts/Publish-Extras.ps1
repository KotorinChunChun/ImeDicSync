<#
.SYNOPSIS
    付属ツール ImeDicSync.Extras の軽量版を発行し、ZIPとSHA-256を作ります。本体の配布物には含めません。
#>
[CmdletBinding()]
param(
    [string] $DotNet = 'dotnet',
    [string] $OutputDirectory,
    [switch] $SkipArchive
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
if (!$version) { throw 'バージョンを読み取れません。' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $root "out/ImeDicSync-Extras-v$version-win-x64-lite" }
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$zip = "$output.zip"
foreach ($path in $output, $zip, "$zip.sha256") {
    if (Test-Path -LiteralPath $path) { throw "指定した出力先は既に存在します。未使用の場所を指定してください。$path" }
}

& $DotNet publish (Join-Path $root 'tools/Extras/Extras.csproj') -c Release -r win-x64 --self-contained false -o $output
if ($LASTEXITCODE -ne 0) { throw '発行に失敗しました。' }
Copy-Item -LiteralPath (Join-Path $root 'docs/extras.md'), (Join-Path $root 'LICENSE') -Destination $output
if (!$SkipArchive) {
    [IO.Compression.ZipFile]::CreateFromDirectory($output, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$zip.sha256" -Value "$digest  $([IO.Path]::GetFileName($zip))" -Encoding ascii
    Write-Output $zip, "$zip.sha256"
}
Write-Output $output
