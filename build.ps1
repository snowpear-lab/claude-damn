param(
    [string]$Version = '',
    [switch]$Isolated
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

if ([string]::IsNullOrWhiteSpace($Version)) {
    $gitTag = $null
    if (Get-Command git -ErrorAction SilentlyContinue) {
        try {
            $gitTag = (& git -C $root describe --tags --match 'claude-damn-v*' --abbrev=0 2>$null)
            if ($LASTEXITCODE -ne 0) {
                $gitTag = $null
            }
        }
        catch {
            $gitTag = $null
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($gitTag) -and $gitTag.Trim() -match '^claude-damn-v(\d+\.\d+\.\d+)$') {
        $Version = $Matches[1]
    }
    else {
        $Version = '1.0.37'
    }
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "版本号格式无效：$Version（预期 MAJOR.MINOR.PATCH）"
}

dotnet build (Join-Path $root 'src\claude-damn.Core\claude-damn.Core.csproj') -c Release "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "核心项目构建失败，退出码 $LASTEXITCODE"
}

dotnet build (Join-Path $root 'src\claude-damn.Helper\claude-damn.Helper.csproj') -c Release "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "管理员助手构建失败，退出码 $LASTEXITCODE"
}

dotnet build (Join-Path $root 'src\claude-damn.App\claude-damn.App.csproj') -c Release "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "界面项目构建失败，退出码 $LASTEXITCODE"
}

dotnet build (Join-Path $root 'src\claude-damn.Cli\claude-damn.Cli.csproj') -c Release "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) {
    throw "命令行项目构建失败，退出码 $LASTEXITCODE"
}

# tests 只保留在维护者本机，不在仓库中
$testProject = Join-Path $root 'tests\claude-damn.Tests.csproj'
if (Test-Path -LiteralPath $testProject) {
    dotnet run --project $testProject -c Release
    if ($LASTEXITCODE -ne 0) {
        throw "核心测试失败，退出码 $LASTEXITCODE"
    }
} else {
    Write-Warning '未找到 tests 目录，已跳过核心测试'
}

$webrtcJs = Join-Path $root 'src\claude-damn.App\web\webrtc\leak-check.js'
if (Get-Command node -ErrorAction SilentlyContinue) {
    node --check $webrtcJs
    if ($LASTEXITCODE -ne 0) {
        throw "WebRTC 脚本语法检查失败，退出码 $LASTEXITCODE"
    }
}

foreach ($psScript in @(
    (Join-Path $root 'build.ps1'),
    (Join-Path $root 'install.ps1'),
    (Join-Path $root 'prepare-t3-code.ps1'),
    (Join-Path $root 'apply-update.ps1'))) {
    $rawBytes = [System.IO.File]::ReadAllBytes($psScript)
    if ($rawBytes.Length -lt 3 -or $rawBytes[0] -ne 0xEF -or $rawBytes[1] -ne 0xBB -or $rawBytes[2] -ne 0xBF) {
        throw "PowerShell 脚本缺少 UTF-8 BOM：$psScript"
    }
    $parseErrors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($psScript, [ref]$null, [ref]$parseErrors)
    if ($parseErrors -and $parseErrors.Count -gt 0) {
        throw "PowerShell 语法错误（$psScript）：$($parseErrors[0].Message)"
    }
}

$publish = Join-Path $root 'publish\win-x64'
if ($Isolated) {
    $publish = Join-Path $root ('build\verify-' + [guid]::NewGuid().ToString('N') + '\win-x64')
}
else {
    $publishRootPrefix = (Join-Path $root 'publish') + '\'
    $lockingProcesses = Get-Process -Name 'claude-damn.App', 'claude-damn.Helper', 'claude-damn.Cli' -ErrorAction SilentlyContinue |
        Where-Object {
            $procPath = try { $_.Path } catch { $null }
            -not [string]::IsNullOrWhiteSpace($procPath) -and $procPath.StartsWith($publishRootPrefix, [System.StringComparison]::OrdinalIgnoreCase)
        }
    if ($lockingProcesses) {
        $names = $lockingProcesses.ProcessName -join ', '
        throw "请先退出占用 publish 目录的 claude-damn 进程后再构建：$names"
    }

    foreach ($dir in @($publish, (Join-Path $root 'publish\helper-win-x64'), (Join-Path $root 'publish\cli-win-x64'))) {
        if (Test-Path -LiteralPath $dir) {
            $resolved = (Resolve-Path -LiteralPath $dir).ProviderPath
            if (-not $resolved.StartsWith($publishRootPrefix, [System.StringComparison]::OrdinalIgnoreCase) -or
                ((Get-Item -LiteralPath $publishRootPrefix).Attributes -band [System.IO.FileAttributes]::ReparsePoint) -or
                ((Get-Item -LiteralPath $dir).Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
                throw "拒绝清理发布目录以外的路径或链接"
            }
            Remove-Item -LiteralPath $dir -Recurse -Force
        }
    }
}

# Shared-runtime single-directory publish: Helper + Cli + App share one self-contained .NET 8 runtime
dotnet publish (Join-Path $root 'src\claude-damn.Helper\claude-damn.Helper.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false "-p:Version=$Version" -o $publish
if ($LASTEXITCODE -ne 0) {
    throw "管理员助手发布失败，退出码 $LASTEXITCODE"
}

dotnet publish (Join-Path $root 'src\claude-damn.Cli\claude-damn.Cli.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false "-p:Version=$Version" -o $publish
if ($LASTEXITCODE -ne 0) {
    throw "命令行工具发布失败，退出码 $LASTEXITCODE"
}

dotnet publish (Join-Path $root 'src\claude-damn.App\claude-damn.App.csproj') `
    -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false "-p:Version=$Version" -o $publish
if ($LASTEXITCODE -ne 0) {
    throw "界面发布失败，退出码 $LASTEXITCODE"
}

Copy-Item -LiteralPath (Join-Path $root 'apply-update.ps1') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'install.cmd') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'install.ps1') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'install-gateway.ps1') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'prepare-t3-code.ps1') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination $publish
Copy-Item -LiteralPath (Join-Path $root 'THIRD_PARTY_NOTICES.md') -Destination $publish
Set-Content -LiteralPath (Join-Path $publish 'VERSION') -Value $Version -Encoding ascii

foreach ($rel in @(
    'claude-damn.App.exe',
    'claude-damn.Helper.exe',
    'claude-damn.Cli.exe',
    'apply-update.ps1',
    'install.cmd',
    'install.ps1',
    'install-gateway.ps1',
    'prepare-t3-code.ps1',
    'LICENSE',
    'THIRD_PARTY_NOTICES.md',
    'VERSION',
    'Microsoft.Web.WebView2.Wpf.dll',
    'Microsoft.Web.WebView2.Core.dll',
    'WebView2Loader.dll',
    'web\webrtc\index.html',
    'web\webrtc\leak-check.js')) {
    $full = Join-Path $publish $rel
    if (-not (Test-Path -LiteralPath $full)) {
        throw "发布目录缺少必需文件：$rel"
    }
}

$totalBytes = (Get-ChildItem -LiteralPath $publish -Recurse -File | Measure-Object -Property Length -Sum).Sum
$totalMb = [math]::Round($totalBytes / 1MB, 1)
if ($totalMb -ge 195) {
    throw "共享运行时发布目录体积异常偏大：$totalMb MB（预期 < 195 MB）"
}

if ($Isolated) {
    $verifyPackage = Join-Path $root 'tests\verify-routing-package.ps1'
    if (Test-Path -LiteralPath $verifyPackage) { & $verifyPackage -PublishDir $publish }
    else { Write-Warning '未找到 tests 目录，已跳过发布包命令检查' }
}

Write-Host "构建完成：$publish（共享单目录运行时，总体积 $totalMb MB）" -ForegroundColor Green
