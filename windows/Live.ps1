[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$package = Get-AppxPackage -Name 'OpenAI.Codex' | Where-Object { $_.PackageFamilyName -eq 'OpenAI.Codex_2p2nqsd0c76g0' } | Select-Object -First 1
if (-not $package) { throw '找不到 Windows 版 Codex。' }
$app = (Get-AppxPackageManifest -Package $package.PackageFullName).Package.Applications.Application |
    Where-Object Id -eq 'App' | Select-Object -First 1
if (-not $app) { throw '找不到 Codex 的 Windows 应用入口。' }
$path = Join-Path $package.InstallLocation $app.Executable
if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw '找不到 Codex 桌面程序，请确认应用安装完整。' }
& (Join-Path $PSScriptRoot 'Autostart.ps1') -Mode Enable
$open = Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($path)) -ErrorAction SilentlyContinue |
    Where-Object { $_.SessionId -eq [Diagnostics.Process]::GetCurrentProcess().SessionId -and $_.Path -eq $path -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $open) {
    $appId = $package.PackageFamilyName + '!' + $app.Id
    (New-Object -ComObject Shell.Application).ShellExecute('shell:AppsFolder\' + $appId)
}
