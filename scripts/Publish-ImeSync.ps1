[CmdletBinding()]
param(
    [string] $DotNet = 'dotnet',
    [string] $OutputDirectory,
    [ValidatePattern('^[A-Za-z0-9_.-]{3,128}$')]
    [string] $GitHubAppClientId,
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]{0,99}$')]
    [string] $GitHubAppSlug,
    [switch] $IncludeRuntime,
    [switch] $NoRestore,
    [switch] $SkipArchive
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$guiProject = Join-Path $root 'src/ImeSync/ImeSync.csproj'
$cliProject = Join-Path $root 'src/ImeSync.Cli/ImeSync.Cli.csproj'
# The GUI and the CLI share the single version in Directory.Build.props.
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$assemblyName = ([xml](Get-Content -LiteralPath $guiProject -Raw)).Project.PropertyGroup.AssemblyName
if (!$version -or !$assemblyName) {
    throw 'バージョンまたはアプリ名を読み取れません。'
}
if ($GitHubAppSlug -and !$GitHubAppClientId) {
    throw 'GitHub App のスラッグと一緒に公開 Client ID を指定してください。'
}
$distribution = if ($IncludeRuntime) { 'self-contained' } else { 'lite' }
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root "out/$assemblyName-v$version-win-x64-$distribution"
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$zip = "$output.zip"
$checksumPath = "$zip.sha256"
if ((Test-Path -LiteralPath $output) -or
    (!$SkipArchive -and ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath $checksumPath)))) {
    throw '指定した出力先は既に存在します。未使用の場所を指定してください。'
}

$selfContained = if ($IncludeRuntime) { 'true' } else { 'false' }
$common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', $selfContained, '-p:DebugType=None', '-p:TreatWarningsAsErrors=true', '-o', $output)
# 古い環境変数が残る PC でも Windows に登録された x64 ランタイムを使う。
if (!$IncludeRuntime) { $common += '-p:AppHostDotNetSearch=Global' }
if ($NoRestore) { $common += '--no-restore' }
foreach ($project in $guiProject, $cliProject) {
    & $DotNet publish $project @common
    if ($LASTEXITCODE -ne 0) { throw "発行に失敗しました。$project" }
}

Copy-Item -LiteralPath (Join-Path $root 'src/ImeSync/Integration/KotorinToys-LICENSE') -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'src/ImeSync/Assets/ImeSync.ico') -Destination (Join-Path $output 'ImeDicSync.ico')
Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'docs') -Destination $output -Recurse
if ($GitHubAppClientId) {
    $githubApp = @{ clientId = $GitHubAppClientId }
    if ($GitHubAppSlug) { $githubApp.appSlug = $GitHubAppSlug }
    $githubApp | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'ImeDicSync.GitHubApp.json') -Encoding utf8NoBOM
}
if (!$SkipArchive) {
    [IO.Compression.ZipFile]::CreateFromDirectory($output, $zip, [IO.Compression.CompressionLevel]::Optimal, $true)
    $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $checksumPath -Value "$digest  $([IO.Path]::GetFileName($zip))" -Encoding ascii
    Write-Output $zip, $checksumPath
}
Write-Output $output
