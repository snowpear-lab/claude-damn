param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
if (Test-Path -LiteralPath $OutputDir) { throw 'Choose a new OTA output directory.' }

$root = Join-Path $OutputDir 'win-x64'
New-Item -ItemType Directory -Path $root -Force | Out-Null

foreach ($component in @('Helper','Cli','App')) {
    $project = Join-Path $PSScriptRoot "src\claude-damn.$component\claude-damn.$component.csproj"
    dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false "-p:Version=$Version" -o $root
    if ($LASTEXITCODE) { throw "Failed to publish $component" }
    if (-not (Test-Path -LiteralPath (Join-Path $root "claude-damn.$component.exe") -PathType Leaf)) {
        throw "Missing $component executable"
    }
}

$script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'apply-update.ps1'))
$errorsFound = $null
[void][System.Management.Automation.Language.Parser]::ParseInput($script, [ref]$null, [ref]$errorsFound)
if ($errorsFound) { throw $errorsFound }
[IO.File]::WriteAllText((Join-Path $root 'apply-update.ps1'), $script, [Text.UTF8Encoding]::new($true))
foreach ($file in @('install.cmd','install.ps1','install-gateway.ps1','prepare-t3-code.ps1','LICENSE','THIRD_PARTY_NOTICES.md')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $root
}
Set-Content -LiteralPath (Join-Path $root 'VERSION') -Value $Version -Encoding ascii
$verifyPackage = Join-Path $PSScriptRoot 'tests\verify-routing-package.ps1'
if (Test-Path -LiteralPath $verifyPackage) { & $verifyPackage -PublishDir $root }
else { Write-Warning '未找到 tests 目录，已跳过发布包命令检查' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$name = "claude-damn-$Version-windows-x64.zip"
$archive = Join-Path $OutputDir $name
[IO.Compression.ZipFile]::CreateFromDirectory($root, $archive)
$hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath (Join-Path $OutputDir 'SHA256SUMS-release.txt') -Value "$hash  $name" -Encoding ascii
