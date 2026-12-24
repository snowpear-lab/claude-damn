[CmdletBinding()]
param(
    # The Claude Code to copy. Its signature is checked below. Empty: look in the usual places.
    [string]$Source
)

# Stage a separate signed image. Do not change PATH, global Claude settings or T3 credentials.
$ErrorActionPreference = 'Stop'
$candidates = @(
    (Join-Path $env:USERPROFILE '.local\bin\claude.exe'),
    (Join-Path $env:USERPROFILE '.claude\local\claude.exe'),
    (Join-Path $env:APPDATA 'npm\node_modules\@anthropic-ai\claude-code\bin\claude.exe')
)
if ($Source) { $candidates = @($Source) }
$source = $candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $source) { throw '未找到本机安装的 Claude Code。可用 -Source 指定 claude.exe 的路径。' }

$id = 'claude-damn'
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'claude-damn.Core.dll') -PathType Leaf) {
    $hostFile = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.Helper.exe' -File |
        Where-Object { $_.Name -match '^(claude-damn|ClaudeDesktop[A-Za-z]+)\.Helper\.exe$' } | Select-Object -First 1
    if ($hostFile) { $id = $hostFile.Name -replace '\.Helper\.exe$', '' }
}
$state = Join-Path $env:LOCALAPPDATA $id
$root = Join-Path $state 'T3Code'
$bin = Join-Path $root 'bin'
$profiles = Join-Path $root 'profiles'
foreach ($folder in @($state, $root, $bin, $profiles)) {
    $dir = [System.IO.Directory]::CreateDirectory($folder)
    if ($dir.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { throw "目录不能是链接：$folder" }
}
$target = Join-Path $bin 'claude.exe'
$staged = Join-Path $bin ([guid]::NewGuid().ToString('N') + '.exe')
try {
    [System.IO.File]::Copy($source, $staged)
    $signature = Get-AuthenticodeSignature -LiteralPath $staged
    if ($signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.GetNameInfo([System.Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -ne 'Anthropic, PBC') {
        throw '无法验证 Anthropic 的有效签名，未安装专用程序。'
    }
    $hash = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash
    if (Test-Path -LiteralPath $target -PathType Leaf) {
        $current = Get-Item -LiteralPath $target -Force
        if ($current.Attributes -band [System.IO.FileAttributes]::ReparsePoint) { throw '拒绝替换链接文件。' }
        if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) {
            if (Get-Process -Name claude -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target }) {
                throw '请先结束正在使用专用程序的 Claude 会话，再更新副本。'
            }
            [System.IO.File]::Replace($staged, $target, [System.Management.Automation.Language.NullString]::Value)
        }
    } else {
        [System.IO.File]::Move($staged, $target)
    }
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $hash) { throw '专用程序校验失败。' }
    Write-Output "T3 Code 专用程序：$target"
    Write-Output "按提供方 ID 设置配置目录，例如：$profiles\claudeAgent"
    Write-Output '请先启用仅 T3 Code 防护，核对网关后再在 T3 Code 中登录。'
} finally {
    if (Test-Path -LiteralPath $staged -PathType Leaf) { Remove-Item -LiteralPath $staged -Force }
}
