[CmdletBinding()]
param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
$frameworkDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath (Join-Path $frameworkDir 'csc.exe'))) {
    $frameworkDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319'
}
$compiler = Join-Path $frameworkDir 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw '未找到 .NET Framework C# 编译器。请安装 .NET Framework 4.8，或从 Releases 下载已编译的 Windows ZIP。'
}
$wpf = Join-Path $frameworkDir 'WPF'
$refs = @('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Web.Extensions.dll') |
    ForEach-Object { '/reference:' + (Join-Path $frameworkDir $_) }
$refs += @('UIAutomationClient.dll','UIAutomationTypes.dll','WindowsBase.dll') |
    ForEach-Object { '/reference:' + (Join-Path $wpf $_) }
$source = @('Composer.cs','Metrics.cs','ToolbarSummary.cs','Preferences.cs','Commands.cs','DetailCard.cs','Overlay.cs') |
    ForEach-Object { Join-Path $PSScriptRoot $_ }
foreach ($reference in $refs) {
    $library = $reference.Substring('/reference:'.Length)
    if (-not (Test-Path -LiteralPath $library -PathType Leaf)) {
        throw ("缺少编译组件 " + [IO.Path]::GetFileName($library) + "，请检查 .NET Framework 和 WPF 安装。")
    }
}
foreach ($file in $source) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw ('源码不完整，缺少 ' + [IO.Path]::GetFileName($file)) }
}
if (-not $OutputPath) {
    $buildVersion = (Get-Content -LiteralPath (Join-Path $PSScriptRoot '..\plugin.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
    if ($buildVersion -notmatch '^\d+\.\d+\.\d+$') { throw '插件版本必须是三段数字。' }
    $OutputPath = Join-Path $PSScriptRoot ('bin\' + $buildVersion + '\CodexTokenMeter.exe')
}
[void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputPath)))
$out = '/out:' + [IO.Path]::GetFullPath($OutputPath)
& $compiler /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 $out $refs $source
if ($LASTEXITCODE -ne 0) { throw "常驻监测器编译失败，退出码 $LASTEXITCODE。" }
