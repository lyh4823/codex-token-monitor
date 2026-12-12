[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
try {
    # Check the release payload before registering a marketplace or stopping an MCP service.
    $manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $version = $manifest.version
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw '插件版本格式不正确。' }
    $meter = Join-Path $PSScriptRoot ('windows\bin\' + $version + '\CodexTokenMeter.exe')
    if (-not (Test-Path -LiteralPath $meter -PathType Leaf)) {
        throw ("缺少监测程序。请从 GitHub Releases 下载 Codex-Token-Monitor-$version-Windows.zip 并完整解压，或先运行 windows\BuildOverlay.ps1 编译源码。")
    }
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($meter).ProductVersion -ne $version) {
        throw "监测程序与插件版本不一致，请使用完整的 $version 发行包。"
    }
    foreach ($required in @('.codex-plugin\plugin.json','.mcp.json','mcp.json','lib\server.mjs','lib\desktop-usage.mjs',
            'lib\usage.mjs','lib\stats.mjs','lib\insights.mjs','lib\reasoning.mjs','lib\rollout.mjs','lib\live.mjs',
            'panel\index.html','panel\panel.js','assets\meter.png','windows\Autostart.ps1')) {
        if (-not (Test-Path -LiteralPath (Join-Path $PSScriptRoot $required) -PathType Leaf)) {
            throw "缺少文件 $required，请完整解压发行包后重试。"
        }
    }
    $compat = Get-Content -LiteralPath (Join-Path $PSScriptRoot '.codex-plugin\plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($compat.version -ne $version -or $compat.name -ne $manifest.name) { throw '两份插件清单不一致，请重新解压同一版本。' }
    $pkg = Get-AppxPackage -Name 'OpenAI.Codex' | Where-Object { $_.PackageFamilyName -eq 'OpenAI.Codex_2p2nqsd0c76g0' } | Select-Object -First 1
    if (-not $pkg) { throw '常显条需要 Microsoft Store 版 Codex。请安装并打开该版本后重试。' }
    $runtime = Get-Command -Name node.exe -CommandType Application -ErrorAction Stop | Select-Object -First 1
    $versionText = (& $runtime.Source --version).Trim()
    if ($versionText -notmatch '^v(\d+)\.' -or [int]$Matches[1] -lt 24) {
        throw '需要 Node.js 24 或更新版本。安装 Node.js 后请重新打开 Codex。'
    }
    $localCli = Get-Command -Name codex.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($localCli) { $cli = $localCli.Source }
    else {
        $cli = Join-Path $pkg.InstallLocation 'app\resources\codex.exe'
    }
    if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw '未找到 Codex CLI。请更新 Codex 或将 codex.exe 加入 PATH。' }
    & (Join-Path $PSScriptRoot 'windows\Autostart.ps1') -Mode Check
    $catalog = Join-Path $PSScriptRoot '.agents\plugins\marketplace.json'
    if (Test-Path -LiteralPath $catalog) {
        $existing = Get-Content -LiteralPath $catalog -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($existing.name -ne 'local-codex-meters' -or -not ($existing.plugins | Where-Object { $_.name -eq 'codex-token-monitor' -and $_.source.path -eq './' })) {
            throw '当前目录包含另一个插件来源。请把整个本插件解压到独立目录。'
        }
    } else {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($catalog))
        $listing = [ordered]@{
            name = 'local-codex-meters'; interface = @{displayName = '本地 Codex 监测工具'}
            plugins = @(@{name = 'codex-token-monitor'; source = @{source='local'; path='./'}
                policy = @{installation='AVAILABLE'; authentication='ON_INSTALL'}; category='Productivity'})
        }
        [IO.File]::WriteAllText($catalog, ($listing | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
    }
    $markets = (& $cli plugin marketplace list --json | Out-String | ConvertFrom-Json).marketplaces
    if ($LASTEXITCODE -ne 0) { throw '无法读取 Codex 本地插件来源。' }
    $found = $markets | Where-Object name -eq 'local-codex-meters' | Select-Object -First 1
    if ($found -and [IO.Path]::GetFullPath($found.root).TrimEnd('\') -ne $PSScriptRoot.TrimEnd('\')) {
        throw ('此插件已从其他目录注册：' + $found.root + '。请在原目录解压更新。若要迁移，先在原目录关闭常驻监测，再从 Codex 卸载插件并移除旧的本地来源。')
    }
    if (-not $found) {
        & $cli plugin marketplace add $PSScriptRoot
        if ($LASTEXITCODE -ne 0) { throw 'Codex 未能注册本地插件来源。' }
    }
    # A running local MCP service can hold its cache directory open on Windows.
    # Release only this plugin's Node service, then let the native installer
    # update its own cache. Never rewrite or remove the cache ourselves.
    $codexHome = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
    $cacheRoot = Join-Path $codexHome 'plugins\cache\local-codex-meters\codex-token-monitor'
    $serverPaths = @(if (Test-Path -LiteralPath $cacheRoot -PathType Container) {
        Get-ChildItem -LiteralPath $cacheRoot -Directory | Where-Object { -not ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) } |
            ForEach-Object { [IO.Path]::GetFullPath((Join-Path $_.FullName 'lib\server.mjs')) }
    })
    $interactiveSession = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $services = @(Get-CimInstance Win32_Process -Filter "Name = 'node.exe'" | Where-Object {
        $candidate = $_
        if ($candidate.SessionId -ne $interactiveSession -or $candidate.ExecutablePath -ne $runtime.Source -or -not $candidate.CommandLine) { return $false }
        $command = $candidate.CommandLine.Replace('/','\')
        return @($serverPaths | Where-Object { $command -match ('(?i)(?:^|\s)"?' + [regex]::Escape($_) + '"?(?:\s|$)') }).Count -gt 0
    })
    foreach ($service in $services) {
        $serviceProcess = Get-Process -Id $service.ProcessId -ErrorAction SilentlyContinue
        if ($serviceProcess) {
            Stop-Process -Id $service.ProcessId -ErrorAction Stop
            if (-not $serviceProcess.WaitForExit(5000)) { throw '监测插件服务尚未释放缓存占用。' }
        }
    }
    & $cli plugin add 'codex-token-monitor@local-codex-meters'
    if ($LASTEXITCODE -ne 0) { throw 'Codex 未能启用 Token 监测。' }
    & (Join-Path $PSScriptRoot 'windows\Autostart.ps1') -Mode Restart
    Write-Output '安装完成。监测器会随 Codex 桌面应用启停。右键托盘图标或常显条可设置或退出监测器。'
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
