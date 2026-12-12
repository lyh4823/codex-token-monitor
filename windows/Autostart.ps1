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
    if (-not $processes.Count) { return }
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
    [pscustomobject]@{ExpectedVersion=$version;Executable=$exe;Triggers=@($task.Triggers | ForEach-Object { $_.CimClass.CimClassName });LegacyRun=[bool]$ours;Processes=@(Get-Meters | ForEach-Object {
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
    Write-Output $(if ($Mode -eq 'Disable') { '已退出监测器并取消跟随 Codex 启动。' } else { '监测器已正常退出，保留跟随 Codex 启动设置。' })
    return
}
$node = (Get-Command node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { throw ('缺少程序 ' + $exe + '。请完整解压 Windows 发行包，或先运行 windows\BuildOverlay.ps1。') }
$exeVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion
if ($exeVersion -ne $version) { throw ('程序版本与插件清单不一致：' + $exeVersion + ' / ' + $version) }
$arg = '"' + $node + '"'
# An AppModel activation carries the actual desktop PID. The monitor checks its session
# and package, then waits for the first real window. No logon or Run fallback.
$channel = 'Microsoft-Windows-AppModel-Runtime/Admin'
$query = "*[System[Provider[@Name='Microsoft-Windows-AppModel-Runtime'] and EventID=201] and EventData[Data[@Name='ApplicationName']='OpenAI.Codex_2p2nqsd0c76g0!App']]"
$subscription = "<QueryList><Query Id='0' Path='$channel'><Select Path='$channel'>$query</Select></Query></QueryList>"
$launchArgs = $arg + ' --launch=$(CodexPid)'
$pidQuery = "Event/EventData/Data[@Name='ProcessID']"
function Test-CodexTrigger($item) {
    if (-not (Test-MeterTask $item) -or @($item.Triggers).Count -ne 1) { return $false }
    $trigger = $item.Triggers[0]
    return $item.Settings.Enabled -and $trigger.Enabled -and
        $trigger.CimClass.CimClassName -eq 'MSFT_TaskEventTrigger' -and
        $trigger.Subscription -eq $subscription -and
        @($trigger.ValueQueries).Count -eq 1 -and $trigger.ValueQueries[0].Name -eq 'CodexPid' -and
        $trigger.ValueQueries[0].Value -eq $pidQuery -and
        $item.Actions[0].Execute -eq $exe -and $item.Actions[0].Arguments -ceq $launchArgs
}

$meters = @(Get-Meters)
if ($Mode -eq 'Restart' -or @($meters | Where-Object { $_.ExecutablePath -ne $exe }).Count -gt 0) { Stop-Meter }

if ($ours) { Remove-ItemProperty -LiteralPath $runKey -Name $runName }
if (-not (Test-CodexTrigger $task)) {
    if ($task -and @($task.Triggers | Where-Object { $_.CimClass.CimClassName -eq 'MSFT_TaskLogonTrigger' }).Count) {
        Unregister-ScheduledTask -TaskName $name -TaskPath '\' -Confirm:$false
    }
    try {
        $log = Get-WinEvent -ListLog $channel -ErrorAction Stop
        if (-not $log.IsEnabled) { throw 'Windows 应用启动事件日志未启用。' }
        $ns = 'root/Microsoft/Windows/TaskScheduler'
        $value = New-CimInstance -Namespace $ns -ClassName MSFT_TaskNamedValue -ClientOnly -Property @{
            Name = 'CodexPid'; Value = $pidQuery
        }
        $trigger = New-CimInstance -Namespace $ns -ClassName MSFT_TaskEventTrigger -ClientOnly -Property @{
            Enabled = $true; Subscription = $subscription
            ValueQueries = [Microsoft.Management.Infrastructure.CimInstance[]]@($value)
        }
        # Client-only instances need the base CIM type for the Windows PowerShell 5.1 binder.
        $trigger.PSObject.TypeNames.Insert(0, 'Microsoft.Management.Infrastructure.CimInstance#MSFT_TaskTrigger')
        $action = New-ScheduledTaskAction -Execute $exe -Argument $launchArgs -WorkingDirectory $pluginRoot
        $principal = New-ScheduledTaskPrincipal -UserId $sid -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances Parallel -ExecutionTimeLimit ([TimeSpan]::Zero)
        Register-ScheduledTask -TaskName $name -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description 'Codex Token Monitor foreground composer indicator' -Force | Out-Null
        $installed = Get-ScheduledTask -TaskName $name -TaskPath '\'
        if (-not (Test-CodexTrigger $installed)) { throw '应用启动事件任务不完整。' }
    } catch {
        throw ('未能注册 Codex 启动事件。不会改为随 Windows 登录启动。' + $_.Exception.Message)
    }
}

# Installing while Codex is closed should leave only the event subscription.
$pkg = Get-AppxPackage -Name 'OpenAI.Codex' | Where-Object { $_.PackageFamilyName -eq 'OpenAI.Codex_2p2nqsd0c76g0' } | Select-Object -First 1
if (-not $pkg) { throw '未找到 Microsoft Store 版 Codex。' }
$app = (Get-AppxPackageManifest -Package $pkg.PackageFullName).Package.Applications.Application | Where-Object Id -eq 'App' | Select-Object -First 1
$appPath = Join-Path $pkg.InstallLocation $app.Executable
$open = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($appPath)) -ErrorAction SilentlyContinue |
    Where-Object { $_.SessionId -eq $sessionId -and $_.Path -eq $appPath -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $open) {
    Write-Output '已启用跟随启动。下次打开 Codex 桌面应用时开始监测。'
    return
}
$active = @(Get-Meters | Where-Object { $_.ExecutablePath -eq $exe })
if (-not $active.Count) {
    Start-Process -FilePath $exe -ArgumentList $arg -WorkingDirectory $pluginRoot -WindowStyle Hidden
}
$meter = Wait-Meter
if (-not $meter) { throw '监测器未能附加到当前 Codex 窗口。' }
Write-Output ('已启用跟随 Codex 启停。当前版本 ' + $version + '，PID ' + $meter.ProcessId)
