param(
    [switch]$Uninstall,
    [switch]$SkipBuild,
    [string]$InstallDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
# The gateway profile lives next to it in claude-damn\Gateway. Updates replace the whole App folder.
$productRoot = Join-Path $env:ProgramW6432 'claude-damn'
$defaultRoot = Join-Path $productRoot 'App'
if ($PSBoundParameters.ContainsKey('InstallDir') -and [string]::IsNullOrWhiteSpace($InstallDir)) {
    throw 'InstallDir 不能为空。'
}
$userState = Join-Path $env:LOCALAPPDATA 'claude-damn'
$shortcutPath = Join-Path ([Environment]::GetFolderPath('Desktop')) 'claude-damn.lnk'

if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '安装与卸载均需要管理员 PowerShell。'
}

# The logon task records where the current copy was installed.
$registeredRoot = $null
$helperTask = Get-ScheduledTask -TaskName 'claude-damn.Helper' -TaskPath '\' -ErrorAction SilentlyContinue
if ($helperTask -and $helperTask.Actions.Count -eq 1 -and $helperTask.Actions[0].Execute) {
    $registeredRoot = Split-Path -Parent $helperTask.Actions[0].Execute.Trim('"')
}
$installRoot = if ($InstallDir) { $InstallDir.Trim() }
    elseif ($Uninstall -and $registeredRoot) { $registeredRoot }
    else { $defaultRoot }
$installRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($installRoot)
if ($installRoot.Length -gt 3) { $installRoot = $installRoot.TrimEnd('\') }
# In a release package this script sits next to the programs, so there is nothing to build.
$packaged = Test-Path -LiteralPath (Join-Path $root 'claude-damn.App.exe') -PathType Leaf
$publishDir = if ($packaged) { $root } else { Join-Path $root 'publish\win-x64' }

# Installing mirrors the folder and uninstalling deletes it, so list whatever is not ours first.
function Get-ForeignItems([string]$Directory, [string]$Previous) {
    if (-not (Test-Path -LiteralPath $Directory)) { return }
    $items = @(Get-ChildItem -LiteralPath $Directory -Force)
    if (-not $items.Count) { return }
    $id = if ($Previous) { $Previous } else { 'claude-damn' }
    # Without the app in it, nothing in the folder is known to be ours.
    if ("$id.App.exe" -notin $items.Name) { return $items.Name }
    $published = if ($Directory -ne $publishDir) {
        @(Get-ChildItem -LiteralPath $publishDir -Force -ErrorAction SilentlyContinue).Name
    }
    $folders = 'Assets', 'web', 'runtimes', 'helper'
    $files = 'VERSION', 'LICENSE', 'THIRD_PARTY_NOTICES.md', 'createdump.exe', 'install.cmd', 'install.ps1',
        'apply-update.ps1', 'install-gateway.ps1', 'prepare-t3-code.ps1'
    foreach ($item in $items) {
        $known = if ($item.PSIsContainer) {
            $item.Name -in $folders -or $item.Name -match '^[a-z]{2}(-(BR|Hans|Hant))?$'
        }
        else {
            $item.Name -in $files -or $item.Extension -eq '.dll' -or $item.Name -like 'Microsoft.Web.WebView2.*.xml' -or
                $item.Name -match ('^(claude-damn|' + [regex]::Escape($id) + ')\.(App|Helper|Cli|Core)\.')
        }
        if (-not $known -and $item.Name -notin $published) { $item.Name }
    }
}

# Discover the previous product identity only from the selected installation.
function Find-PreviousProductName([string]$Directory) {
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { return }
    $names = @(Get-ChildItem -LiteralPath $Directory -Filter 'ClaudeDesktop*.App.exe' -File | ForEach-Object {
        if ($_.Name -match '^(ClaudeDesktop[A-Za-z]+)\.App\.exe$') {
            $prefix = $Matches[1]
            if (((Test-Path -LiteralPath (Join-Path $Directory "$prefix.Core.dll") -PathType Leaf) -or
                 (Test-Path -LiteralPath (Join-Path $Directory 'claude-damn.Core.dll') -PathType Leaf)) -and
                (Test-Path -LiteralPath (Join-Path $Directory "$prefix.Helper.exe") -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $Directory "$prefix.Cli.exe") -PathType Leaf) -and
                (Test-Path -LiteralPath (Join-Path $Directory 'web\webrtc\leak-check.js') -PathType Leaf)) { $prefix }
            else { throw '旧安装目录不完整或无法识别，已停止镜像同步。' }
        }
    })
    if ($names.Count -gt 1) { throw '发现多套旧版文件，无法确定要迁移的版本。' }
    if ($names.Count -eq 1) { return $names[0] }
}

$previous = Find-PreviousProductName $installRoot
if ($Uninstall) {
    if ($previous) {
        throw '该目录仍为旧版。请用对应版本的安装脚本卸载，以清理原有规则和计划任务。'
    }
    Get-Process -Name 'claude-damn.App', 'claude-damn.Helper', 'claude-damn.Cli' -ErrorAction SilentlyContinue |
        Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 400

    $helperCandidates = @(
        (Join-Path $installRoot 'claude-damn.Helper.exe'),
        (Join-Path $installRoot 'helper\claude-damn.Helper.exe')
    )
    $installedHelper = $helperCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    $stateFile = Join-Path $userState 'state.json'
    if ($installedHelper) {
        & $installedHelper --cleanup-all --state-path $stateFile
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "管理员助手清理返回非零退出码：$LASTEXITCODE，将继续移除计划任务与安装文件。"
        }
    }

    Unregister-ScheduledTask -TaskName 'claude-damn' -Confirm:$false -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'claude-damn.Helper' -Confirm:$false -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'ClaudeBodyguard' -Confirm:$false -ErrorAction SilentlyContinue

    if (Test-Path -LiteralPath $shortcutPath) {
        Remove-Item -LiteralPath $shortcutPath -Force -ErrorAction SilentlyContinue
    }
    $foreign = @(Get-ForeignItems $installRoot)
    if ($foreign.Count) {
        Write-Warning "$installRoot 中有不属于 claude-damn 的内容，已保留整个目录，请自行清理：$(($foreign | Select-Object -First 10) -join '、')"
    }
    elseif (Test-Path -LiteralPath $installRoot) {
        Remove-Item -LiteralPath $installRoot -Recurse -Force
    }
    Write-Host '已清理 WFP 策略、本程序防火墙规则、浏览器代理脚本、ssh 配置中的 claude-damn 几行、临时时区、快捷方式与启动任务；用户状态与账号存档保留在：' $userState
    exit 0
}

if ($installRoot -eq $productRoot) {
    throw "$productRoot 用于存放网关配置，请改用 $defaultRoot 或其他专用目录。"
}

# The helper, its token and the data folder belong to the account that installs. The app of another account cannot reach them.
$session = (Get-Process -Id $PID).SessionId
$desktop = Get-CimInstance Win32_Process -Filter "Name = 'explorer.exe' AND SessionId = $session" | Select-Object -First 1
if ($desktop) {
    $owner = Invoke-CimMethod -InputObject $desktop -MethodName GetOwnerSid
    $me = [Security.Principal.WindowsIdentity]::GetCurrent()
    if ($owner.Sid -and $owner.Sid -ne $me.User.Value) {
        throw "当前登录 Windows 的账号与授权用的管理员账号（$($me.Name)）不同，装好后主程序会连不上管理员助手。请先把登录账号设为管理员，或直接登录管理员账号，再安装。"
    }
}
if ($packaged) {
    # Everything next to the script gets copied. Stop if the package was unpacked into a folder with other files.
    $foreign = @(Get-ForeignItems $root)
    if ($foreign.Count) {
        throw "安装包所在目录混有其他内容：$(($foreign | Select-Object -First 10) -join '、')。请把 ZIP 解压到一个新文件夹后再安装。"
    }
}
elseif (-not $SkipBuild -or -not (Test-Path -LiteralPath (Join-Path $publishDir 'claude-damn.App.exe'))) {
    & (Join-Path $root 'build.ps1')
}

$foreign = @(Get-ForeignItems $installRoot $previous)
if ($foreign.Count) {
    throw "安装会清除目标目录中的其他内容，已停止，未改动任何文件。$installRoot 中有：$(($foreign | Select-Object -First 10) -join '、')。请用 -InstallDir 指定空目录或 claude-damn 的专用目录。"
}

function Update-ManagedRuleNames([string]$Previous, [string]$Sid, $Rules) {
    $oldGroup = "$Previous.$Sid"
    foreach ($rule in @($Rules)) {
        $group = [string]$rule.Grouping
        if ($group -notin @($oldGroup, "$oldGroup.TcpOnly")) { continue }
        $suffix = if ($group -eq $oldGroup) { '\.[0-9A-F]{16}$' } else { '\.Managed\.Udp\.[0-9A-F]{16}$' }
        if ($rule.Name -notmatch ('^' + [regex]::Escape($group) + $suffix)) { continue }
        $oldName = $rule.Name
        $rule.Name = 'claude-damn' + $oldName.Substring($Previous.Length)
        try { $rule.Grouping = 'claude-damn' + $group.Substring($Previous.Length) }
        catch { $rule.Name = $oldName; throw }
        if ($rule.Description -like "$Previous managed *") {
            $rule.Description = 'claude-damn' + $rule.Description.Substring($Previous.Length)
        }
    }
}

$processNames = @('claude-damn.App', 'claude-damn.Helper', 'claude-damn.Cli')
if ($previous) {
    $oldState = Join-Path $env:LOCALAPPDATA $previous
    if (Test-Path -LiteralPath $oldState) {
        if (-not (Test-Path -LiteralPath $oldState -PathType Container)) { throw '旧数据路径不是目录。' }
        if ((Get-Item -LiteralPath $oldState).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw '旧数据目录为链接，请先检查数据路径。'
        }
        if (Test-Path -LiteralPath $userState) {
            throw "新旧数据目录同时存在，已暂停升级以避免覆盖配置和账号。请先备份并核对 $oldState 和 $userState。"
        }
    }
    $processNames += @("$previous.App", "$previous.Helper", "$previous.Cli")
}

# Stop running claude-damn processes before updating the installation.
$existingProcs = Get-Process -Name $processNames -ErrorAction SilentlyContinue
if ($existingProcs) {
    $existingProcs | Stop-Process -Force -ErrorAction SilentlyContinue
    for ($i = 0; $i -lt 25; $i++) {
        Start-Sleep -Milliseconds 200
        if (-not (Get-Process -Name $processNames -ErrorAction SilentlyContinue)) {
            break
        }
    }
}

if (Get-Process -Name $processNames -ErrorAction SilentlyContinue) {
    throw '程序仍在运行，安装已取消。'
}
if ($previous) {
    # Preserve block/UDP policy in place. The persistent WFP sublayer keeps its existing GUID.
    $firewall = New-Object -ComObject HNetCfg.FwPolicy2
    Update-ManagedRuleNames $previous ([Security.Principal.WindowsIdentity]::GetCurrent().User.Value) $firewall.Rules
    if (Test-Path -LiteralPath $oldState -PathType Container) {
        Rename-Item -LiteralPath $oldState -NewName 'claude-damn'
    }
}

New-Item -ItemType Directory -Force -Path $installRoot | Out-Null
if ($publishDir -ne $installRoot) {
    & robocopy $publishDir $installRoot /MIR /R:3 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "复制安装文件到 $installRoot 失败（robocopy 退出码 $LASTEXITCODE），请确认没有其他程序占用该目录。"
    }
}

$app = Join-Path $installRoot 'claude-damn.App.exe'
$helper = Join-Path $installRoot 'claude-damn.Helper.exe'
$appAction = New-ScheduledTaskAction -Execute $app
$helperAction = New-ScheduledTaskAction -Execute $helper
$trigger = New-ScheduledTaskTrigger -AtLogOn
# The default priority (7) starves the helper on a busy PC until it counts as offline.
$taskSettings = New-ScheduledTaskSettingsSet `
    -Priority 4 `
    -ExecutionTimeLimit ([TimeSpan]::Zero) `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries
Unregister-ScheduledTask -TaskName 'ClaudeBodyguard' -Confirm:$false -ErrorAction SilentlyContinue
Register-ScheduledTask -TaskName 'claude-damn' -Action $appAction -Trigger $trigger -Settings $taskSettings -Force | Out-Null
Register-ScheduledTask -TaskName 'claude-damn.Helper' -Action $helperAction -Trigger $trigger -Settings $taskSettings -RunLevel Highest -Force | Out-Null
if ($previous) {
    foreach ($oldTask in @($previous, "$previous.Helper")) {
        $task = Get-ScheduledTask -TaskName $oldTask -TaskPath '\' -ErrorAction SilentlyContinue
        if ($task -and $task.Actions.Count -eq 1 -and
            $task.Actions[0].Execute -in @((Join-Path $installRoot "$previous.App.exe"), (Join-Path $installRoot "$previous.Helper.exe"))) {
            Unregister-ScheduledTask -TaskName $oldTask -TaskPath '\' -Confirm:$false
        }
    }
}
Start-ScheduledTask -TaskName 'claude-damn.Helper'
Start-ScheduledTask -TaskName 'claude-damn'

$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $app
$shortcut.WorkingDirectory = $installRoot
$shortcut.IconLocation = "$app,0"
$shortcut.Description = 'claude-damn 网络守护'
$shortcut.Save()

Write-Host "安装完成：claude-damn（$installRoot）" -ForegroundColor Green
if ($registeredRoot -and $registeredRoot -ne $installRoot -and (Test-Path -LiteralPath $registeredRoot)) {
    Write-Warning "旧安装目录仍在 $registeredRoot，启动任务和快捷方式已改用新目录。确认新版正常后，可手动删除旧目录及同级的 rollback 备份。"
}
