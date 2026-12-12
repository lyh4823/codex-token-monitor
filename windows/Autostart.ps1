[CmdletBinding()]
param([ValidateSet('Enable','Disable','Restart','Stop','Status','Check')][string]$Mode = 'Enable')
$ErrorActionPreference = 'Stop'
$pluginRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')).TrimEnd('\')
$version = (Get-Content -LiteralPath (Join-Path $pluginRoot 'plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw '插件版本格式不正确。' }
$exe = Join-Path $PSScriptRoot ('bin\' + $version + '\CodexTokenMeter.exe')
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$name = 'CodexTokenMonitor-' + $sid
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runName = 'CodexTokenMonitor'
$task = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue

function Test-MeterTask($item) {
    return $item -and @($item.Actions).Count -eq 1 -and
        [IO.Path]::GetFileName($item.Actions[0].Execute) -eq 'CodexTokenMeter.exe' -and
        $item.Description -eq 'Codex Token Monitor foreground composer indicator'
}
if ($task -and -not (Test-MeterTask $task)) { throw '同名计划任务已有其他用途。请保留原任务。' }
$oldRun = (Get-ItemProperty -LiteralPath $runKey -ErrorAction SilentlyContinue).$runName
$ours = $oldRun -and $oldRun -match '(?i)^"[^"]*\\CodexTokenMeter\.exe"\s+"[^"]*\\node\.exe"$'
if ($oldRun -and -not $ours) { throw '同名 Windows 启动项已有其他用途。请保留原启动项。' }
if ($Mode -ne 'Status') {
    $registeredPaths = @(
        if ($task) { $task.Actions[0].Execute }
        if ($ours) { $oldRun.Split('"')[1] }
    )
    foreach ($registeredPath in $registeredPaths) {
        if (-not [IO.Path]::GetFullPath($registeredPath).StartsWith($pluginRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw ('已有监测器从其他目录启动：' + $registeredPath + '。请先在原目录运行 关闭常驻监测.cmd，再从新目录安装。')
        }
    }
}
if ($Mode -eq 'Check') { return }

function Get-Meters {
    @(Get-CimInstance Win32_Process -Filter "Name = 'CodexTokenMeter.exe'" |
        Where-Object { $_.SessionId -eq $sessionId -and $_.ExecutablePath -and
            ([IO.Path]::GetFullPath($_.ExecutablePath).StartsWith($pluginRoot + '\',[StringComparison]::OrdinalIgnoreCase) -or
             ($task -and $_.ExecutablePath -eq $task.Actions[0].Execute)) })
}
function Stop-Meter {
    $processes = @(Get-Meters)
    $event = $null
    try {
        $event = [Threading.EventWaitHandle]::OpenExisting('Local\CodexTokenMonitor.Stop.v2.' + $sid)
        [void]$event.Set()
    } catch [Threading.WaitHandleCannotBeOpenedException] {
        if ($processes.Count -gt 0) { throw '监测器没有可用的正常退出入口，保留原进程。' }
    } finally { if ($event) { $event.Dispose() } }
    foreach ($item in $processes) {
        $process = Get-Process -Id $item.ProcessId -ErrorAction SilentlyContinue
        if ($process -and -not $process.WaitForExit(8000)) { throw '旧监测器尚未退出，未启动第二个实例。' }
    }
}
function Wait-Meter {
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        $active = @(Get-Meters | Where-Object { $_.ExecutablePath -eq $exe })
        if ($active.Count -eq 1) { return $active[0] }
        if ($active.Count -gt 1) { throw '存在多个监测器实例，安装未确认完成。' }
        [Threading.Thread]::Sleep(150)
    } while ([DateTime]::UtcNow -lt $deadline)
    return $null
}
if ($Mode -eq 'Status') {
    [pscustomobject]@{ExpectedVersion=$version;Executable=$exe;Processes=@(Get-Meters | ForEach-Object {
        @{Pid=$_.ProcessId;Path=$_.ExecutablePath;Version=[Diagnostics.FileVersionInfo]::GetVersionInfo($_.ExecutablePath).ProductVersion}
    })} | ConvertTo-Json -Depth 4
    return
}
if ($Mode -eq 'Disable' -or $Mode -eq 'Stop') {
    if ($Mode -eq 'Disable') {
        if ($task) { Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false }
        if ($ours) { Remove-ItemProperty -LiteralPath $runKey -Name $runName }
    }
    Stop-Meter
    Write-Output $(if ($Mode -eq 'Disable') { '已关闭 Token 悬浮监测和自动启动。' } else { '监测器已正常退出，自动启动设置保留。' })
    return
}
$node = (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw ('缺少程序 ' + $exe + '。请完整解压 Windows 发行包，或先运行 windows\BuildOverlay.ps1。') }
$exeVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
if ($exeVersion -ne $version) { throw ('程序版本与插件清单不一致：' + $exeVersion + ' / ' + $version) }
$arg = '"' + $node + '"'
$meters = @(Get-Meters)
$needsRestart = $Mode -eq 'Restart' -or @($meters | Where-Object { $_.ExecutablePath -ne $exe }).Count -gt 0
if ($needsRestart) { Stop-Meter }
$sameTask = $task -and $task.Actions[0].Execute -eq $exe -and $task.Actions[0].Arguments -eq $arg -and
    $task.Settings.Enabled -and ($task.Triggers | Where-Object { $_.Enabled -and $_.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' })
$registered = [bool]$sameTask
try {
    if (-not $sameTask) {
        try {
            $action = New-ScheduledTaskAction -Execute $exe -Argument $arg -WorkingDirectory $pluginRoot
            $trigger = New-ScheduledTaskTrigger -AtLogOn -User $sid
            $principal = New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited
            $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
            Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'Codex Token Monitor foreground composer indicator' -Force | Out-Null
            $registered = $true
        } catch {
            if ($task) { throw }
            $newTask = Get-ScheduledTask -TaskName $name -TaskPath '\' -ErrorAction SilentlyContinue
            if (Test-MeterTask $newTask) { Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false }
        }
    }
    if ($registered) {
        if ($ours) { Remove-ItemProperty -LiteralPath $runKey -Name $runName }
        $active = @(Get-Meters | Where-Object { $_.ExecutablePath -eq $exe })
        if (-not $active.Count) { Start-ScheduledTask -TaskName $name -TaskPath '\' }
    } else {
        if (-not (Test-Path -LiteralPath $runKey)) { [void](New-Item -Path $runKey) }
        New-ItemProperty -LiteralPath $runKey -Name $runName -Value ('"' + $exe + '" ' + $arg) -PropertyType String -Force | Out-Null
        Start-Process -FilePath $exe -ArgumentList $arg -WorkingDirectory $pluginRoot -WindowStyle Hidden
    }
    $active = Wait-Meter
    if (-not $active) {
        # Task Scheduler can still be settling after the previous process exits.
        Start-Process -FilePath $exe -ArgumentList $arg -WorkingDirectory $pluginRoot -WindowStyle Hidden
        $active = Wait-Meter
    }
    if (-not $active) { throw '新版监测器未进入运行状态。' }
    Write-Output ('自动启动已启用，监测器已运行：' + $version + '，PID ' + $active.ProcessId)
} catch {
    # Preserve service on a failed upgrade without deleting or reverting source.
    if ($task -and (Test-Path -LiteralPath $task.Actions[0].Execute -PathType Leaf) -and -not @(Get-Meters).Count) {
        Start-Process -FilePath $task.Actions[0].Execute -ArgumentList $arg -WorkingDirectory $pluginRoot -WindowStyle Hidden
        [Console]::Error.WriteLine('新版更新失败，已尝试重新启动原监测程序。')
    }
    throw
}
