<#
.SYNOPSIS
    独立低负载基准 harness：测端到端耗时、峰值工作集与候选吞吐，结果写成 JSON。

.DESCRIPTION
    与 CI 解耦（不进入任何门禁），默认以 APTT_PARALLELISM=1 + NoGpu 低负载运行，
    适合在开发机后台手动对比重构前后的性能变化。

    场景：
      - hit_wordlist：字典首个密码命中（启动 + 打开归档 + 命中确认）
      - miss_wordlist：7 条小字典穷举未命中
      - miss_synthetic：生成的 N 条字典穷举未命中（附带吞吐估算，含进程启动开销）
      - scan：只读扫描归档信息

    每个场景先预热 Warmup 次，再测量 Runs 次；所有命令均禁用 GPU、在线与解压。
    前置条件：已构建 Release 主程序，且 TestData 夹具已由测试生成。

.NOTES
    兼容 PowerShell 5.1 与 7+；本文件按仓库约定以 UTF-8 with BOM 保存。
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$Exe = '',
    [string]$OutFile = '',
    [int]$Runs = 3,
    [int]$Warmup = 1,
    [int]$CandidateCount = 200,
    [int]$Parallelism = 1,
    [int]$TimeoutSeconds = 120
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
if ($Runs -lt 1) { throw 'Runs 必须 >= 1' }
if ($Warmup -lt 0) { throw 'Warmup 必须 >= 0' }
if ($CandidateCount -lt 10 -or $CandidateCount -gt 100000) { throw 'CandidateCount 必须在 10..100000 之间' }
if ($Parallelism -lt 1) { throw 'Parallelism 必须 >= 1' }
if ($TimeoutSeconds -lt 1) { throw 'TimeoutSeconds 必须 >= 1' }

# 保存并覆盖环境变量：低负载档 + 关闭无关副作用；脚本结束无论成败都恢复
$envNames = @(
    'APTT_NO_UPGRADE_CHECK', 'DOTNET_SYSTEM_GLOBALIZATION_INVARIANT', 'NO_COLOR',
    'APTT_GPU', 'APTT_PARALLELISM', 'APTT_WORKERS', 'APTT_EXTRACT'
)
$savedEnv = @{}
foreach ($name in $envNames) {
    $savedEnv[$name] = [Environment]::GetEnvironmentVariable($name)
}
$env:APTT_NO_UPGRADE_CHECK = '1'
$env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = '1'
$env:NO_COLOR = '1'
$env:APTT_GPU = '0'
$env:APTT_PARALLELISM = [string]$Parallelism
$env:APTT_EXTRACT = '0'
Remove-Item Env:\APTT_WORKERS -ErrorAction SilentlyContinue

function Invoke-BenchSample {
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

    $peakBytes = 0L
    $timedOut = $false
    while (-not $process.WaitForExit(10)) {
        try {
            $process.Refresh()
            $currentPeak = $process.PeakWorkingSet64
            if ($currentPeak -gt $peakBytes) { $peakBytes = $currentPeak }
        }
        catch {
        }
        if ($watch.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
            $timedOut = $true
            try { $process.Kill() } catch { }
            break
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
    if ($timedOut) {
        try { $process.WaitForExit(5000) | Out-Null } catch { }
        $process.Dispose()
        throw "场景超时（>${TimeoutSeconds}s）：$($Arguments -join ' ')"
    }
    $exitCode = $process.ExitCode
    [void]$stdoutTask.GetAwaiter().GetResult()
    $stderrText = $stderrTask.GetAwaiter().GetResult()
    $process.Dispose()

    if ($exitCode -ne 0) {
        throw "场景执行失败（exit $exitCode）：$($Arguments -join ' '); stderr=$stderrText"
    }
    return [pscustomobject]@{
        Milliseconds = $watch.Elapsed.TotalMilliseconds
        PeakMB       = $peakBytes / 1MB
    }
}

function Get-Percentile {
    param([double[]]$Values, [double]$Percentile)
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count -eq 0) { return 0.0 }
    if ($sorted.Count -eq 1) { return $sorted[0] }
    $rank = ($Percentile / 100.0) * ($sorted.Count - 1)
    $lo = [int][math]::Floor($rank)
    $hi = [int][math]::Ceiling($rank)
    if ($lo -eq $hi) { return $sorted[$lo] }
    return $sorted[$lo] + ($sorted[$hi] - $sorted[$lo]) * ($rank - $lo)
}

$workRoot = Join-Path ([IO.Path]::GetTempPath()) ('aptt-bench-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null
$results = New-Object System.Collections.Generic.List[object]

try {
    $syntheticDir = Join-Path $workRoot 'miss_synthetic'
    New-Item -ItemType Directory -Path $syntheticDir -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $testData 'Secret.7z') -Destination (Join-Path $syntheticDir 'Secret.7z') -Force
    $dictPath = Join-Path $syntheticDir 'BenchDict.txt'
    $writer = New-Object System.IO.StreamWriter($dictPath, $false, (New-Object System.Text.UTF8Encoding($false)))
    try {
        for ($i = 0; $i -lt $CandidateCount; $i++) {
            $writer.WriteLine('aptt-bench-' + $i.ToString('000000'))
        }
    }
    finally {
        $writer.Dispose()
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
            Name            = 'miss_synthetic'
            Args            = @('-D', 'BenchDict.txt', '-F', 'Secret.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
            Inputs          = @()
            PreparedDir     = $syntheticDir
            CandidateCount  = $CandidateCount
        },
        [pscustomobject]@{
            Name   = 'scan'
            Args   = @('-Scan', '-F', 'Secret.7z', '-NoQuery')
            Inputs = @('Secret.7z')
        }
    )

    foreach ($scenario in $scenarios) {
        if ($scenario.PSObject.Properties.Name -contains 'PreparedDir' -and $scenario.PreparedDir) {
            $workDir = $scenario.PreparedDir
        } else {
            $workDir = Join-Path $workRoot $scenario.Name
            New-Item -ItemType Directory -Path $workDir -Force | Out-Null
            foreach ($input in $scenario.Inputs) {
                Copy-Item -LiteralPath (Join-Path $testData $input) -Destination (Join-Path $workDir $input) -Force
            }
        }

        for ($w = 0; $w -lt $Warmup; $w++) {
            [void](Invoke-BenchSample -WorkingDirectory $workDir -Arguments $scenario.Args)
        }
        $times = New-Object System.Collections.Generic.List[double]
        $peaks = New-Object System.Collections.Generic.List[double]
        for ($i = 0; $i -lt $Runs; $i++) {
            $sample = Invoke-BenchSample -WorkingDirectory $workDir -Arguments $scenario.Args
            $times.Add($sample.Milliseconds)
            $peaks.Add($sample.PeakMB)
        }

        $sortedTimes = @($times.ToArray() | Sort-Object)
        $medianMs = [math]::Round((Get-Percentile -Values $times.ToArray() -Percentile 50), 1)
        $record = [ordered]@{
            scenario         = $scenario.Name
            runs             = $Runs
            medianMs         = $medianMs
            p95Ms            = [math]::Round((Get-Percentile -Values $times.ToArray() -Percentile 95), 1)
            minMs            = [math]::Round($sortedTimes[0], 1)
            maxMs            = [math]::Round($sortedTimes[$sortedTimes.Count - 1], 1)
            peakWorkingSetMB = [math]::Round(($peaks | Measure-Object -Maximum).Maximum, 1)
        }
        if ($scenario.PSObject.Properties.Name -contains 'CandidateCount') {
            $record['candidateCount'] = $scenario.CandidateCount
            $record['endToEndCandidatesPerSecond'] = if ($medianMs -gt 0) {
                [math]::Round($scenario.CandidateCount / ($medianMs / 1000.0), 1)
            } else { 0.0 }
        }
        $results.Add($record)
        Write-Host ("{0,-16} median={1,7} ms  p95={2,7} ms  peakWS={3,6} MB" -f $record.scenario, $record.medianMs, $record.p95Ms, $record.peakWorkingSetMB)
    }
}
finally {
    if (Test-Path -LiteralPath $workRoot) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    foreach ($name in $envNames) {
        if ($null -eq $savedEnv[$name]) {
            [Environment]::SetEnvironmentVariable($name, $null)
        } else {
            [Environment]::SetEnvironmentVariable($name, $savedEnv[$name])
        }
    }
}

$report = [ordered]@{
    capturedAtUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    config        = 'Release'
    harness       = 'build/benchmark.ps1'
    lowLoad       = [ordered]@{
        gpu            = 'disabled'
        parallelism    = $Parallelism
        workers        = 'auto-capped-by-parallelism'
        extract        = 'disabled'
        online         = 'disabled'
    }
    runs          = $Runs
    warmup        = $Warmup
    logicalCores  = [Environment]::ProcessorCount
    os            = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    note          = '独立手动基准 harness，非 CI 门禁；耗时受机器负载影响，吞吐为端到端估算（含启动）'
    scenarios     = $results
}
$json = ($report | ConvertTo-Json -Depth 6) + "`n"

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