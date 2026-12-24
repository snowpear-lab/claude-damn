[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PackagePath,
    [Parameter(Mandatory = $true)]
    [string]$ExpectedSha256,
    [Parameter(Mandatory = $true)]
    [string]$ReadyPath,
    [Parameter(Mandatory = $true)]
    [int]$ParentProcessId,
    [string]$InstallId = ''
)

$ErrorActionPreference = 'Stop'
$installRoot = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
$separator = [string][IO.Path]::DirectorySeparatorChar
$parent = $null
$ownerProfile = $null
$updatesRoot = $null
$packageDirectory = $null
$newRoot = $null
$backupRoot = $null
$failedRoot = $null
$backupMoved = $false
$taskNames = @()
$taskActions = @{}
$taskEnabled = @{}
$packageName = [IO.Path]::GetFileName([IO.Path]::GetFullPath($PackagePath))
if ([string]::IsNullOrWhiteSpace($InstallId)) {
    $identityMatch = [regex]::Match(
        $packageName,
        '^(?<id>claude-damn|ClaudeDesktop[A-Za-z]+)-\d+\.\d+\.\d+-windows-x64\.zip$')
    if ($identityMatch.Success) {
        $InstallId = $identityMatch.Groups['id'].Value
    }
}
if ($InstallId -notmatch '^(claude-damn|ClaudeDesktop[A-Za-z]+)$') {
    throw '更新安装身份无效。'
}
$appFile = "$InstallId.App.exe"
$helperFile = "$InstallId.Helper.exe"
$cliFile = "$InstallId.Cli.exe"
$taskNamesToCheck = @($InstallId, "$InstallId.Helper")

function Test-PathWithin([string]$Root, [string]$Candidate) {
    $fullRoot = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    $fullCandidate = [IO.Path]::GetFullPath($Candidate)
    return $fullCandidate.StartsWith($fullRoot + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Get-InstalledClaudeDamnProcesses {
    $names = @(
        $appFile,
        $helperFile,
        $cliFile
    )
    return @(Get-CimInstance Win32_Process | Where-Object {
        $_.Name -in $names -and
        -not [string]::IsNullOrWhiteSpace($_.ExecutablePath) -and
        (Test-PathWithin $installRoot $_.ExecutablePath)
    })
}

# One previous version is enough to go back to. Folders of earlier updates only take up space.
function Remove-OldVersions([string]$Root, [string]$Keep) {
    $pattern = '^' + [regex]::Escape([IO.Path]::GetFileName($Root)) + '\.(rollback|failed)\.[0-9a-f]{32}$'
    foreach ($folder in @(Get-ChildItem -LiteralPath ([IO.Path]::GetDirectoryName($Root)) -Directory -ErrorAction SilentlyContinue)) {
        if ($folder.Name -notmatch $pattern -or $folder.FullName -eq $Keep -or
            ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        # A folder that is still in use stays until the next update.
        try { [IO.Directory]::Delete($folder.FullName, $true) } catch { }
    }
}

function Start-PreviousTasks {
    foreach ($taskName in $taskNamesToCheck) {
        if ($taskNames -contains $taskName -and $taskEnabled[$taskName]) {
            Start-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        }
    }
}

function New-UpdateFailureWindow([string]$Message, [bool]$Light) {
    # The app and its resources may be unavailable during rollback. Only parse
    # fixed markup from this script. Error text is assigned as plain text.
    Add-Type -AssemblyName PresentationFramework
    $window = [Windows.Markup.XamlReader]::Parse(@'
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="claude-damn 更新安装失败" Width="464" SizeToContent="Height"
        WindowStartupLocation="CenterScreen" ResizeMode="NoResize" UseLayoutRounding="True"
        AllowsTransparency="True" WindowStyle="None" Background="Transparent"
        FontFamily="Microsoft YaHei UI, Segoe UI" FontSize="14" TextOptions.TextFormattingMode="Display">
    <Grid Margin="16,12,16,20">
        <Border Background="{DynamicResource Card}" BorderBrush="{DynamicResource Outline}" BorderThickness="1" CornerRadius="12">
            <Border.Effect><DropShadowEffect BlurRadius="16" ShadowDepth="4" Direction="270" Opacity="0.3"/></Border.Effect>
        </Border>
        <Grid Margin="23,20,23,21">
            <Grid.RowDefinitions>
                <RowDefinition Height="Auto"/><RowDefinition Height="*"/><RowDefinition Height="Auto"/>
            </Grid.RowDefinitions>
            <StackPanel Orientation="Horizontal">
                <Border Width="36" Height="36" CornerRadius="10" Background="{DynamicResource WarnSoft}">
                    <Path Width="24" Height="24" Stroke="{DynamicResource Warn}" StrokeThickness="1.8"
                          StrokeStartLineCap="Round" StrokeEndLineCap="Round" StrokeLineJoin="Round"
                          Data="M12,3 L22,20 H2 Z M12,9 V13 M12,16.4 V16.6"/>
                </Border>
                <TextBlock VerticalAlignment="Center" Margin="12,0,0,0" FontSize="18" FontWeight="SemiBold"
                           Foreground="{DynamicResource Heading}" Text="更新安装失败"/>
            </StackPanel>
            <TextBox Name="Body" Grid.Row="1" IsReadOnly="True" TextWrapping="Wrap" Margin="0,15,0,0"
                     Foreground="{DynamicResource Secondary}" Background="Transparent" BorderThickness="0"
                     TextBlock.LineHeight="23" VerticalScrollBarVisibility="Auto" AutomationProperties.Name="错误详情"/>
            <Button Name="Dismiss" Grid.Row="2" HorizontalAlignment="Right" MinWidth="84" Margin="0,22,0,0"
                    IsDefault="True" IsCancel="True" Cursor="Hand" FontWeight="SemiBold" Content="关闭"
                    Background="{DynamicResource Primary}" Foreground="{DynamicResource OnPrimary}">
                <Button.Template>
                    <ControlTemplate TargetType="Button">
                        <Border Name="Chrome" Padding="17,9" CornerRadius="8" Background="{TemplateBinding Background}">
                            <ContentPresenter HorizontalAlignment="Center"/>
                        </Border>
                        <ControlTemplate.Triggers>
                            <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="Chrome" Property="Background" Value="{DynamicResource Hover}"/>
                            </Trigger>
                            <Trigger Property="IsPressed" Value="True">
                                <Setter TargetName="Chrome" Property="Opacity" Value="0.76"/>
                            </Trigger>
                        </ControlTemplate.Triggers>
                    </ControlTemplate>
                </Button.Template>
            </Button>
        </Grid>
    </Grid>
</Window>
'@)
    $palette = @{
        Card = '#1A1F28','#FFFFFF'; Outline = '#303743','#DDE3EC'; Heading = '#F1F4FA','#172235'
        Secondary = '#C0C9D7','#46566B'; Warn = '#F1BD79','#8D500B'; WarnSoft = '#402F21','#FCECD6'
        Primary = '#FFA477','#BA4515'; OnPrimary = '#2B160D','#FFFFFF'; Hover = '#FFB891','#9F350F'
    }
    foreach ($key in $palette.Keys) {
        $window.Resources[$key] = [Windows.Media.Brush]$palette[$key][[int]$Light]
    }
    $window.MaxHeight = [Math]::Min(540.0, [Windows.SystemParameters]::WorkArea.Height)
    $window.MaxWidth = [Windows.SystemParameters]::WorkArea.Width
    $window.FindName('Body').Text = $Message
    [Windows.Input.FocusManager]::SetFocusedElement($window, $window.FindName('Dismiss'))
    return $window
}

function Show-UpdateFailure([string]$Message) {
    try {
        $light = $false
        try {
            $appearance = Join-Path $env:LOCALAPPDATA 'claude-damn\appearance.txt'
            $light = [IO.File]::ReadAllText($appearance).Trim() -eq 'light'
        } catch { }
        $window = New-UpdateFailureWindow $Message $light
        [void]$window.ShowDialog()
    }
    catch {
        Write-Error $Message
    }
}

try {
    if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw '应用更新需要管理员权限。'
    }

    $parent = Get-CimInstance Win32_Process -Filter "ProcessId = $ParentProcessId"
    $expectedAppPath = Join-Path $installRoot $appFile
    if (-not $parent -or [string]::IsNullOrWhiteSpace($parent.ExecutablePath) -or
        -not [StringComparer]::OrdinalIgnoreCase.Equals(
            [IO.Path]::GetFullPath($parent.ExecutablePath), $expectedAppPath)) {
        throw '更新请求的 claude-damn 进程无效。'
    }

    $ownerSidResult = Invoke-CimMethod -InputObject $parent -MethodName GetOwnerSid
    $ownerProfile = Get-CimInstance Win32_UserProfile -Filter "SID = '$($ownerSidResult.Sid)'"
    if (-not $ownerProfile -or [string]::IsNullOrWhiteSpace($ownerProfile.LocalPath)) {
        throw '无法确认 claude-damn 用户的更新目录。'
    }

    $updatesRoot = [IO.Path]::GetFullPath((Join-Path $ownerProfile.LocalPath "AppData\Local\$InstallId\updates")).TrimEnd('\')
    $packagePath = [IO.Path]::GetFullPath($PackagePath)
    $packageDirectory = [IO.Path]::GetDirectoryName($packagePath).TrimEnd('\')
    if (-not (Test-PathWithin $updatesRoot $packageDirectory) -or
        [IO.Path]::GetFileName($packageDirectory) -notmatch '^[0-9a-fA-F]{32}$' -or
        $packageName -notmatch ("^{0}-\d+\.\d+\.\d+-windows-x64\.zip$" -f [regex]::Escape($InstallId))) {
        throw '更新包不在 claude-damn 的专属暂存目录中。'
    }

    $readyPath = [IO.Path]::GetFullPath($ReadyPath)
    if (-not [StringComparer]::OrdinalIgnoreCase.Equals(
        $readyPath,
        (Join-Path $packageDirectory 'updater-ready.txt'))) {
        throw '更新器就绪标记路径无效。'
    }
    if ($ExpectedSha256 -notmatch '^[0-9a-fA-F]{64}$' -or
        -not (Test-Path -LiteralPath $packagePath -PathType Leaf) -or
        (Get-Item -LiteralPath $packagePath).Length -gt 536870912) {
        throw '更新包缺失、过大或 SHA-256 参数无效。'
    }

    $actualHash = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash
    if (-not [StringComparer]::OrdinalIgnoreCase.Equals($actualHash, $ExpectedSha256)) {
        throw '更新包 SHA-256 复核失败。'
    }
    [IO.File]::WriteAllText($readyPath, 'ready', [Text.Encoding]::ASCII)

    try {
        Wait-Process -Id $ParentProcessId -Timeout 180 -ErrorAction SilentlyContinue
    }
    catch {
    }
    if (Get-Process -Id $ParentProcessId -ErrorAction SilentlyContinue) {
        throw 'claude-damn 尚未安全退出，更新已取消。'
    }

    foreach ($taskName in $taskNamesToCheck) {
        $task = Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        if ($task) {
            $taskNames += $taskName
            $taskActions[$taskName] = @($task.Actions)
            $taskEnabled[$taskName] = $task.State -ne 'Disabled'
            Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
        }
    }

    $activeProcesses = Get-InstalledClaudeDamnProcesses
    if ($activeProcesses | Where-Object { $_.Name -in @($appFile, $cliFile) }) {
        throw '其他 claude-damn 界面或 CLI 进程仍在运行，更新已取消。'
    }
    foreach ($helper in @($activeProcesses | Where-Object { $_.Name -eq $helperFile })) {
        Stop-Process -Id $helper.ProcessId -Force -ErrorAction SilentlyContinue
        Wait-Process -Id $helper.ProcessId -Timeout 10 -ErrorAction SilentlyContinue
    }
    Start-Sleep -Milliseconds 500
    if (Get-InstalledClaudeDamnProcesses) {
        throw 'claude-damn 助手仍在运行，更新已取消。'
    }

    $actualHash = (Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash
    if (-not [StringComparer]::OrdinalIgnoreCase.Equals($actualHash, $ExpectedSha256)) {
        throw 'claude-damn 退出后更新包已变化，SHA-256 复核失败。'
    }

    $transactionId = [Guid]::NewGuid().ToString('N')
    $newRoot = "$installRoot.new.$transactionId"
    $backupRoot = "$installRoot.rollback.$transactionId"
    $failedRoot = "$installRoot.failed.$transactionId"
    New-Item -ItemType Directory -Path $newRoot | Out-Null

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($packagePath)
    try {
        if ($archive.Entries.Count -gt 10000) {
            throw '更新包文件数量超过允许限制。'
        }

        $expandedBytes = 0L
        foreach ($entry in $archive.Entries) {
            $expandedBytes += $entry.Length
            if ([IO.Path]::IsPathRooted($entry.FullName) -or $entry.FullName.Contains(':') -or
                ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000)) {
                throw '更新包包含绝对路径、备用数据流或符号链接。'
            }

            $entryPath = [IO.Path]::GetFullPath([IO.Path]::Combine($newRoot, $entry.FullName.Replace('/', $separator)))
            if (-not $entryPath.StartsWith($newRoot + $separator, [StringComparison]::OrdinalIgnoreCase) -or
                $expandedBytes -gt 1073741824) {
                throw '更新包路径越界或解压后体积超过限制。'
            }
        }
    }
    finally {
        $archive.Dispose()
    }

    [IO.Compression.ZipFile]::ExtractToDirectory($packagePath, $newRoot)
    foreach ($requiredFile in @(
        $appFile,
        $helperFile,
        $cliFile,
        'apply-update.ps1',
        'VERSION')) {
        if (-not (Test-Path -LiteralPath (Join-Path $newRoot $requiredFile) -PathType Leaf)) {
            throw "更新包缺少必需文件：$requiredFile"
        }
    }

    $version = (Get-Content -LiteralPath (Join-Path $newRoot 'VERSION') -Raw).Trim()
    if ($version -notmatch '^\d+\.\d+\.\d+$' -or
        $packageName -ne "$InstallId-$version-windows-x64.zip") {
        throw '更新包版本号与资产名称不一致。'
    }

    Move-Item -LiteralPath $installRoot -Destination $backupRoot
    $backupMoved = $true
    Move-Item -LiteralPath $newRoot -Destination $installRoot

    if ($taskNames -contains "$InstallId.Helper") {
        Set-ScheduledTask -TaskName "$InstallId.Helper" -Action (
            New-ScheduledTaskAction -Execute (Join-Path $installRoot $helperFile)) | Out-Null
    }
    if ($taskNames -contains $InstallId) {
        Set-ScheduledTask -TaskName $InstallId -Action (
            New-ScheduledTaskAction -Execute (Join-Path $installRoot $appFile)) | Out-Null
    }

    foreach ($taskName in $taskNamesToCheck) {
        if ($taskNames -contains $taskName -and $taskEnabled[$taskName]) {
            Start-ScheduledTask -TaskName $taskName
        }
    }

    $startupDeadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
    while ([DateTimeOffset]::UtcNow -lt $startupDeadline) {
        $activeProcesses = Get-InstalledClaudeDamnProcesses
        $helperReady = -not ($taskNames -contains "$InstallId.Helper") -or
            -not $taskEnabled["$InstallId.Helper"] -or
            [bool]($activeProcesses | Where-Object { $_.Name -eq $helperFile })
        $appReady = -not ($taskNames -contains $InstallId) -or
            -not $taskEnabled[$InstallId] -or
            [bool]($activeProcesses | Where-Object { $_.Name -eq $appFile })
        if ($helperReady -and $appReady) {
            break
        }
        Start-Sleep -Milliseconds 500
    }
    if (-not $helperReady -or -not $appReady) {
        throw '更新后的 claude-damn 启动验证失败。'
    }

    Remove-Item -LiteralPath $packageDirectory -Recurse -Force -ErrorAction SilentlyContinue
    Remove-OldVersions $installRoot $backupRoot
    Write-Output "claude-damn v$version 更新完成；回滚版本保留在 $backupRoot。"
}
catch {
    $failure = $_.Exception.Message
    if ($backupMoved -and (Test-Path -LiteralPath $backupRoot -PathType Container)) {
        try {
            foreach ($taskName in $taskNamesToCheck) {
                if ($taskNames -contains $taskName) {
                    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
                }
            }
            foreach ($process in (Get-InstalledClaudeDamnProcesses)) {
                Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
                Wait-Process -Id $process.ProcessId -Timeout 10 -ErrorAction SilentlyContinue
            }
            if (Test-Path -LiteralPath $installRoot -PathType Container) {
                Move-Item -LiteralPath $installRoot -Destination $failedRoot
            }
            Move-Item -LiteralPath $backupRoot -Destination $installRoot
            foreach ($taskName in $taskNames) {
                if ($taskActions.ContainsKey($taskName) -and $taskActions[$taskName].Count -gt 0) {
                    Set-ScheduledTask -TaskName $taskName -Action $taskActions[$taskName] | Out-Null
                }
            }
        }
        catch {
            $failure = "$failure`n自动回滚失败：$($_.Exception.Message)`n旧版本位置：$backupRoot"
        }
    }

    if ($newRoot -and (Test-Path -LiteralPath $newRoot -PathType Container)) {
        Remove-Item -LiteralPath $newRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Start-PreviousTasks
    Show-UpdateFailure $failure
    exit 1
}
