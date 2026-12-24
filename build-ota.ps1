param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$OutputDir = [IO.Path]::GetFullPath($OutputDir)
if (Test-Path -LiteralPath $OutputDir) { throw 'Choose a new OTA output directory.' }

# Read only the published 1.0.9 identity, never execute historical scripts.
$installer = git -C $PSScriptRoot show '4c2844fe1574795d65c81e9ded9c8cef27d0c914:install.ps1'
if ($LASTEXITCODE) { throw 'Fetch the release history before building OTA packages.' }
$match = [regex]::Match(($installer -join "`n"), '(?m)^\$userState = Join-Path \$env:LOCALAPPDATA ''(ClaudeDesktop([A-Za-z]+))''')
if (-not $match.Success) { throw 'Missing previous installation identity.' }
$previous = $match.Groups[1].Value
$oldTag = $match.Groups[2].Value.ToLowerInvariant() + "-v$Version"

Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($id in @('claude-damn', $previous)) {
    $legacy = $id -eq $previous
    $channel = if ($legacy) { 'compat' } else { 'standard' }
    $dir = Join-Path $OutputDir $channel
    $root = Join-Path $dir 'win-x64'
    New-Item -ItemType Directory -Path $root -Force | Out-Null
    $properties = @("-p:Version=$Version")
    if ($legacy) { $properties += "-p:OtaInstallId=$id" }

    foreach ($component in @('Helper','Cli','App')) {
        $project = Join-Path $PSScriptRoot "src\claude-damn.$component\claude-damn.$component.csproj"
        dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false @properties -o $root
        if ($LASTEXITCODE) { throw "Failed to publish $component" }
    }

    # App hosts embed the managed DLL path. Only their external names change.
    foreach ($component in @('Helper','Cli','App')) {
        $hostPath = Join-Path $root "claude-damn.$component.exe"
        if ($legacy) { Rename-Item -LiteralPath $hostPath -NewName "$id.$component.exe" }
        if (-not (Test-Path -LiteralPath (Join-Path $root "$id.$component.exe") -PathType Leaf)) {
            throw "Missing $component executable"
        }
    }
    $script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'apply-update.ps1'))
    $errorsFound = $null
    [void][System.Management.Automation.Language.Parser]::ParseInput($script, [ref]$null, [ref]$errorsFound)
    if ($errorsFound) { throw $errorsFound }
    [IO.File]::WriteAllText((Join-Path $root 'apply-update.ps1'), $script, [Text.UTF8Encoding]::new($true))
    # The compatibility package only updates old installations. New ones start from the standard package.
    if (-not $legacy) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.cmd') -Destination $root
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install.ps1') -Destination $root
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'install-gateway.ps1') -Destination $root
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'prepare-t3-code.ps1') -Destination $root
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'LICENSE') -Destination $root
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'THIRD_PARTY_NOTICES.md') -Destination $root
    Set-Content -LiteralPath (Join-Path $root 'VERSION') -Value $Version -Encoding ascii
    $verifyPackage = Join-Path $PSScriptRoot 'tests\verify-routing-package.ps1'
    if (Test-Path -LiteralPath $verifyPackage) { & $verifyPackage -PublishDir $root -InstallId $id }
    else { Write-Warning '未找到 tests 目录，已跳过发布包命令检查' }

    $name = "$id-$Version-windows-x64.zip"
    $archive = Join-Path $dir $name
    [IO.Compression.ZipFile]::CreateFromDirectory($root, $archive)
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath (Join-Path $dir 'SHA256SUMS-release.txt') -Value "$hash  $name" -Encoding ascii
    $tag = if ($legacy) { $oldTag } else { "claude-damn-v$Version" }
    Set-Content -LiteralPath (Join-Path $dir 'tag.txt') -Value $tag -Encoding ascii
}
