#Requires -Version 7
param(
    [Parameter(Mandatory)][string]$KotorinToysRoot,
    [Parameter(Mandatory)][string]$GitHubAppClientId,
    [Parameter(Mandatory)][string]$GitHubAppSlug
)
$ErrorActionPreference = 'Stop'
$hostRoot = (Resolve-Path -LiteralPath $KotorinToysRoot).Path
$root = Split-Path $PSScriptRoot
. "$hostRoot/dev/scripts/distribution-products.ps1"
$def = Get-Content "$root/tool.json" -Raw | ConvertFrom-Json
$v = ([xml](Get-Content "$root/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if (!(Test-ToolReleaseVersion $v) -or $def.version -cne $v -or $def.name -cne 'ImeDicSync' -or
    $def.id -cne 'ime-dic-sync' -or $def.installedExecutable -cne 'ImeDicSync.exe' -or
    $def.appId -cne 'KotorinToys.ImeDicSync' -or $def.distributionStatus -cne 'published' -or
    $def.repositoryUrl -cne 'https://github.com/KotorinChunChun/ImeDicSync') { throw '製品定義の不一致です。' }
$compiler = "$hostRoot/artifacts/dependencies/inno-7.1.0/ISCC.exe"
if (!(Test-Path $compiler)) { & "$hostRoot/dev/scripts/prepare-inno.ps1" }
if ((Get-FileHash $compiler).Hash -ne 'D06EBD38F38E3CEE60A3C50CC45BD449D77E0BC6A5CABC607EA9886808E4DE1A') {
    throw 'Inno Setup 7.1.0 を照合できません。'
}
$id = 'ime-' + [guid]::NewGuid().ToString('N').Substring(0,10)
$work = "$root/dev/history/v$v/logs/$id"
$output = "$work/assets"
$payload = "$work/ImeDicSync-v$v-win-x64-lite"
New-Item -ItemType Directory -Path $output | Out-Null
& "$PSScriptRoot/Publish-ImeSync.ps1" -OutputDirectory $payload -GitHubAppClientId $GitHubAppClientId -GitHubAppSlug $GitHubAppSlug | Out-Host
$zip = "ImeDicSync-v$v-win-x64-lite.zip"
Copy-Item "$payload.zip","$payload.zip.sha256" -Destination $output
$reports = "$hostRoot/dev/history/v$v/logs/$id"
& "$hostRoot/dev/scripts/test-public-payload-security.ps1" -Payload $payload -ReportDirectory "$reports/zip"
Copy-Item "$root/tool.json" -Destination $payload
dotnet publish "$hostRoot/src/KotorinToys.Maintenance" -c Release -r win-x64 --self-contained false -p:DebugType=None -p:AppHostDotNetSearch=Global -warnaserror -o "$payload/maintenance"
if ($LASTEXITCODE) { throw '保守補助の発行失敗' }
$info = (Get-Item "$payload/ImeDicSync.exe").VersionInfo
if ($info.ProductName -cne $def.name -or (Get-ToolFileVersionText $info) -cne $v -or
    (Get-ChildItem -Path $payload -Recurse -Include coreclr.dll,hostfxr.dll,hostpolicy.dll)) { throw '製品名・版または軽量構成の不一致' }
& "$hostRoot/dev/scripts/test-public-payload-security.ps1" -Payload $payload -ReportDirectory "$reports/setup"
$iss = "$work/managed.iss"
@"
#include "$hostRoot\installers\product.iss"
[Setup]
VersionInfoVersion={#ProductVersion}
VersionInfoProductVersion={#ProductVersion}
SetupIconFile=$payload\ImeDicSync.ico
"@ | Set-Content $iss -Encoding utf8BOM
& $compiler '--quiet-progress' '--define=RestoreStoppedApp=1' '--define=ProductName=ImeDicSync' "--define=ProductAppId=$($def.appId)" "--define=ProductVersion=$v" "--define=Payload=$payload" "--define=OutputDirectory=$output" $iss
if ($LASTEXITCODE) { throw 'インストーラーの生成失敗' }
$file = "ImeDicSync-$v-setup.exe"
& "$hostRoot/dev/scripts/test-installer-names.ps1" -Product ImeDicSync -Version $v -Managed "$output/$file"
if ((Get-ToolFileVersionText (Get-Item "$output/$file").VersionInfo) -cne $v -or
    (Get-AuthenticodeSignature "$output/$file").Status -ne 'NotSigned') { throw 'セットアップの版または署名状態が想定外です。' }
$package = [ordered]@{id=$def.id;name=$def.name;version=$v;appId=$def.appId;file=$file
    sha256=(Get-FileHash "$output/$file").Hash.ToLowerInvariant();signature='unsigned-public-build'}
[ordered]@{schemaVersion=1;distributionStatus='published';packages=@($package)} |
    ConvertTo-Json -Depth 5 | Set-Content "$output/ImeDicSync-packages.json" -Encoding utf8NoBOM
Get-ChildItem $output -File | Sort-Object Name | ForEach-Object {
    (Get-FileHash $_.FullName).Hash.ToLowerInvariant() + '  ' + $_.Name
} | Set-Content "$output/SHA256SUMS" -Encoding ascii
Write-Output $output
