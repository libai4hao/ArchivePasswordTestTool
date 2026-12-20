<#
.SYNOPSIS
    轻量性能烟测：测量主要 CLI 场景的端到端耗时与峰值工作集，用于重构前后对比。

.DESCRIPTION
    不是 CI 阻塞门禁（耗时受机器负载影响），只输出可复现的参考基线 JSON：
      - hit_wordlist：命中字典第一个密码（启动 + 打开归档 + 命中确认）
      - miss_wordlist：7 条字典全部测完未命中（启动 + 打开归档 + 穷举小字典）
      - scan：只读扫描归档信息

    每个场景先预热 1 次，再测量 Iterations 次，记录中位数/最小值与最大峰值工作集。
    前置条件：已构建 Release 主程序，且 TestData 夹具已由测试生成。

.NOTES
    兼容 PowerShell 5.1 与 7+；本文件按仓库约定以 UTF-8 with BOM 保存。
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$Exe = '',
    [string]$OutFile = '',
    [int]$Iterations = 5
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrEmpty($RepoRoot)) {
    $scriptPath = $PSCommandPath
    if ([string]::IsNullOrEmpty($scriptPath)) {
        $scriptPath = $MyInvocation.MyCommand.Path
    }
    if ([string]::IsNullOrEmpty($scriptPath)) {
        throw '无法确定脚本路径，请显式传入 -RepoRoot'
    }
    $RepoRoot = Split-Path -Parent (Split-Path -Parent $scriptPath)
}
if ([string]::IsNullOrEmpty($Exe)) {
    $Exe = Join-Path $RepoRoot 'ArchivePasswordTestTool\bin\Release\net10.0\ArchivePasswordTestTool.exe'
}
if (-not (Test-Path -LiteralPath $Exe)) {
    throw "未找到主程序：$Exe（先执行 dotnet build ArchivePasswordTestTool.sln -c Release）"
}
$testData = Join-Path $RepoRoot 'TestData'
if (-not (Test-Path -LiteralPath (Join-Path $testData 'Secret.7z'))) {
    throw "未找到 TestData 夹具：$testData（先跑一次 dotnet test 生成）"
}
if ($Iterations -lt 1) {
    throw 'Iterations 必须 >= 1'
}

$env:APTT_NO_UPGRADE_CHECK = '1'
$env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = '1'
$env:NO_COLOR = '1'

function Invoke-Measure {
    param([string]$WorkingDirectory, [string[]]$Arguments)

    $quoted = foreach ($argument in $Arguments) {
        if ($argument -match '[\s"]') { '"' + ($argument -replace '"', '\"') + '"' } else { $argument }
    }
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = $Exe
    $startInfo.Arguments = ($quoted -join ' ')
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.StandardOutputEncoding = [System.Text.Encoding]::UTF8
    $startInfo.StandardErrorEncoding = [System.Text.Encoding]::UTF8

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    [void]$process.Start()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()

    # 进程退出后 PeakWorkingSet64 可能已归零，运行期间轮询取最大峰值
    $peakBytes = 0L
    while (-not $process.WaitForExit(10)) {
        try {
            $process.Refresh()
            $currentPeak = $process.PeakWorkingSet64
            if ($currentPeak -gt $peakBytes) { $peakBytes = $currentPeak }
        }
        catch {
            # 进程可能刚好退出
        }
    }
    try {
        $process.Refresh()
        $finalPeak = $process.PeakWorkingSet64
        if ($finalPeak -gt $peakBytes) { $peakBytes = $finalPeak }
    }
    catch {
    }
    $watch.Stop()
    $exitCode = $process.ExitCode
    [void]$stdoutTask.GetAwaiter().GetResult()
    [void]$stderrTask.GetAwaiter().GetResult()
    $process.Dispose()

    if ($exitCode -ne 0) {
        throw "场景执行失败（exit $exitCode）：$($Arguments -join ' ')"
    }
    return [pscustomobject]@{
        Milliseconds = [math]::Round($watch.Elapsed.TotalMilliseconds, 1)
        PeakMB       = [math]::Round($peakBytes / 1MB, 1)
    }
}

function Get-Median {
    param([double[]]$Values)
    $sorted = @($Values | Sort-Object)
    $mid = [int][math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2 -eq 1) { return $sorted[$mid] }
    return [math]::Round(($sorted[$mid - 1] + $sorted[$mid]) / 2.0, 1)
}

$scenarios = @(
    [pscustomobject]@{
        Name   = 'hit_wordlist'
        Args   = @('-D', 'DictOK.txt', '-F', 'Secret.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
        Inputs = @('Secret.7z', 'DictOK.txt')
    },
    [pscustomobject]@{
        Name   = 'miss_wordlist'
        Args   = @('-D', 'Dict7.txt', '-F', 'Secret.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
        Inputs = @('Secret.7z', 'Dict7.txt')
    },
    [pscustomobject]@{
        Name   = 'scan'
        Args   = @('-Scan', '-F', 'Secret.7z', '-NoQuery')
        Inputs = @('Secret.7z')
    }
)

$workRoot = Join-Path ([IO.Path]::GetTempPath()) ('aptt-perf-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null
$results = New-Object System.Collections.Generic.List[object]

try {
    foreach ($scenario in $scenarios) {
        $workDir = Join-Path $workRoot $scenario.Name
        New-Item -ItemType Directory -Path $workDir -Force | Out-Null
        foreach ($input in $scenario.Inputs) {
            Copy-Item -LiteralPath (Join-Path $testData $input) -Destination (Join-Path $workDir $input) -Force
        }

        [void](Invoke-Measure -WorkingDirectory $workDir -Arguments $scenario.Args)
        $times = New-Object System.Collections.Generic.List[double]
        $peaks = New-Object System.Collections.Generic.List[double]
        for ($i = 0; $i -lt $Iterations; $i++) {
            $sample = Invoke-Measure -WorkingDirectory $workDir -Arguments $scenario.Args
            $times.Add($sample.Milliseconds)
            $peaks.Add($sample.PeakMB)
        }

        $record = [ordered]@{
            scenario          = $scenario.Name
            iterations        = $Iterations
            medianMs          = Get-Median -Values $times.ToArray()
            minMs             = ($times | Measure-Object -Minimum).Minimum
            maxMs             = ($times | Measure-Object -Maximum).Maximum
            peakWorkingSetMB  = ($peaks | Measure-Object -Maximum).Maximum
        }
        $results.Add($record)
        Write-Host ("{0,-14} median={1,7} ms  min={2,7} ms  peakWS={3,6} MB" -f $record.scenario, $record.medianMs, $record.minMs, $record.peakWorkingSetMB)
    }
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    Remove-Item Env:\APTT_NO_UPGRADE_CHECK -ErrorAction SilentlyContinue
    Remove-Item Env:\DOTNET_SYSTEM_GLOBALIZATION_INVARIANT -ErrorAction SilentlyContinue
    Remove-Item Env:\NO_COLOR -ErrorAction SilentlyContinue
}

$report = [ordered]@{
    capturedAtUtc  = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    config         = 'Release'
    iterations     = $Iterations
    logicalCores   = [Environment]::ProcessorCount
    os             = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    note           = '轻量参考基线，非 CI 门禁；耗时受机器负载影响'
    scenarios      = $results
}
$json = ($report | ConvertTo-Json -Depth 5) + "`n"

if ([string]::IsNullOrEmpty($OutFile)) {
    Write-Output $json
}
else {
    $parent = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [IO.File]::WriteAllText($OutFile, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "已写入 $OutFile"
}