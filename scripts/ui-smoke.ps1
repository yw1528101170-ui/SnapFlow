#Requires -Version 5.1
<#
.SYNOPSIS
    轻量级真机 UI 冒烟检查：启动已构建的 Debug (--dev) 实例，验证设置窗口可正常挂载且进程不崩溃，随后优雅退出。
.EXAMPLE
    .\scripts\ui-smoke.ps1
#>
[CmdletBinding()]
param(
    [int]$TimeoutSeconds = 12
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = Split-Path -Parent $PSScriptRoot
$exe = Get-ChildItem -LiteralPath (Join-Path $root 'src\Jietu\bin') -Recurse -Filter 'SnapFlow.exe' -File -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -match '\\Debug\\' } |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1

if (-not $exe) {
    throw "未找到 Debug 版 SnapFlow.exe，请先执行 dotnet build src/Jietu/Jietu.csproj -c Debug"
}

$proc = Start-Process -FilePath $exe.FullName -ArgumentList '--dev' -PassThru
try {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $found = $false
    while ((Get-Date) -lt $deadline) {
        $proc.Refresh()
        if ($proc.HasExited) {
            throw "SnapFlow 启动后意外退出（ExitCode=$($proc.ExitCode)）"
        }

        $cond = New-Object System.Windows.Automation.PropertyCondition(
            [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $proc.Id)
        $win = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst(
            [System.Windows.Automation.TreeScope]::Children, $cond)
        if ($null -ne $win) {
            Write-Host "PASS 检测到窗口: $($win.Current.Name) (PID=$($proc.Id))" -ForegroundColor Green
            $found = $true
            break
        }

        Start-Sleep -Milliseconds 300
    }

    if (-not $found) {
        throw "超时 ${TimeoutSeconds}s 未检测到 SnapFlow 窗口"
    }
}
finally {
    try {
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', "SnapFlow.Dev.$($proc.Id)", [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(1500)
        $w = New-Object System.IO.StreamWriter($pipe) { AutoFlush = $true }
        $w.WriteLine('exit')
        $pipe.Dispose()
        if (-not $proc.WaitForExit(4000)) { $proc.Kill() }
    }
    catch {
        if (-not $proc.HasExited) { $proc.Kill() }
    }
}
Write-Host "UI 冒烟通过" -ForegroundColor Green
