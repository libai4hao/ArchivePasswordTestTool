<#
.SYNOPSIS
    采集 M0 基线：golden fixtures 的 SHA-256 清单，以及主要 CLI 场景的行为快照。

.DESCRIPTION
    输出目录默认 docs/baseline：
      golden-fixtures.sha256.txt        TestData 中夹具文件的 SHA-256 清单
      cli/<scenario>/exit.txt           进程退出码
      cli/<scenario>/stdout.txt         归一化后的标准输出（路径/时间/耗时/进度占位）
      cli/<scenario>/stderr.txt         归一化后的标准错误
      cli/<scenario>/artifacts.txt      该场景产生的文件树（相对路径 + 字节数）
      cli/<scenario>/<生成物>            账本/日志/失败清单等文本产物（同样归一化）

    前置条件：
      · 已用 Release 构建主程序：dotnet build ArchivePasswordTestTool.sln -c Release
      · 已由测试生成 TestData 夹具（先跑一次 dotnet test）

    快照使用 en-US（DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1）与 -NoQuery /
    APTT_NO_UPGRADE_CHECK=1，避免语言、在线查询和自动更新检查带来的漂移。
    7z/ZIP/SFX 等夹具由 7z 每次带随机盐生成，恢复/重建 TestData 后哈希会变化；
    golden-fixtures.sha256.txt 是当前快照的参考记录，不是稳定的 CI 门禁。

.NOTES
    兼容 PowerShell 5.1 与 7+；本文件按仓库约定以 UTF-8 with BOM 保存。
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$Exe = '',
    [string]$OutDir = '',
    [switch]$Verify,
    [string]$ReferenceDir = ''
)

$ErrorActionPreference = 'Stop'

# Windows PowerShell 5.1 在 param 默认值中可能取不到 $PSScriptRoot，这里显式兜底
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
if ([string]::IsNullOrEmpty($OutDir)) {
    if ($Verify) {
        # 校验模式把本次采集写到临时目录，不覆盖仓库里的参考快照
        $OutDir = Join-Path ([IO.Path]::GetTempPath()) ('aptt-baseline-verify-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
    }
    else {
        $OutDir = Join-Path $RepoRoot 'docs\baseline'
    }
}
if ($Verify -and [string]::IsNullOrEmpty($ReferenceDir)) {
    $ReferenceDir = Join-Path $RepoRoot 'docs\baseline'
}
if ($Verify -and -not (Test-Path -LiteralPath (Join-Path $ReferenceDir 'cli'))) {
    throw "未找到 CLI 行为参考快照：$ReferenceDir\cli"
}
if (-not (Test-Path -LiteralPath $Exe)) {
    throw "未找到主程序：$Exe（先执行 dotnet build ArchivePasswordTestTool.sln -c Release）"
}

$testData = Join-Path $RepoRoot 'TestData'
if (-not (Test-Path -LiteralPath (Join-Path $testData 'Secret.7z'))) {
    throw "未找到 TestData 夹具：$testData（先跑一次 dotnet test 生成）"
}

$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Write-Utf8File {
    param([string]$Path, [string]$Text)
    $parent = Split-Path -Parent $Path
    if (-not [string]::IsNullOrEmpty($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [IO.File]::WriteAllText($Path, $Text, $utf8NoBom)
}

function Get-TextHash {
    param([string]$Path)
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Invoke-Tool {
    param([string]$WorkingDirectory, [string[]]$Arguments)

    $quoted = foreach ($argument in $Arguments) {
        if ($argument -match '[\s"]') {
            '"' + ($argument -replace '"', '\"') + '"'
        }
        else {
            $argument
        }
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
    [void]$process.Start()
    $stdoutTask = $process.StandardOutput.ReadToEndAsync()
    $stderrTask = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $stdout = $stdoutTask.GetAwaiter().GetResult()
    $stderr = $stderrTask.GetAwaiter().GetResult()
    $exitCode = $process.ExitCode
    $process.Dispose()

    return [pscustomobject]@{
        ExitCode = $exitCode
        Stdout   = $stdout
        Stderr   = $stderr
    }
}

function ConvertTo-CommonNormalizedText {
    param([string]$Text, [string]$WorkDir, [string]$Repo)

    if ($null -eq $Text) {
        return ''
    }

    $result = $Text -replace "`r`n", "`n"
    $result = $result -replace "`r", "`n"

    # 部分 CI 宿主会让 Spectre 输出 ANSI 样式控制码，快照只比较语义文本
    $result = [regex]::Replace($result, '\x1B\[[0-9;?]*[ -/]*[@-~]', '')
    $result = [regex]::Replace($result, '\x1B\][^\x07]*(?:\x07|\x1B\\)', '')

    # 先替换工作目录与仓库根（同时覆盖 JSON 中反斜杠被转义的形式）
    $result = $result.Replace($WorkDir, '<WORK>')
    $result = $result.Replace(($WorkDir -replace '\\', '/'), '<WORK>')
    $result = $result.Replace(($WorkDir -replace '\\', '\\'), '<WORK>')
    $result = $result.Replace('<WORK>\\', '<WORK>/')
    $result = $result.Replace($Repo, '<REPO>')
    $result = $result.Replace(($Repo -replace '\\', '/'), '<REPO>')

    # 其余绝对路径（例如 7z.dll / hashcat.exe）统一成占位符；排除 URL 中的 s:/
    # 先处理含空格的路径（如 C:\Program Files\7-Zip\7z.dll），按可执行文件后缀收口
    $result = [regex]::Replace($result, '(?<![A-Za-z])[A-Za-z]:\\[^\r\n"''│|]*?\.(?:exe|dll)\b', '<PATH>')
    $result = [regex]::Replace($result, '(?<![A-Za-z])[A-Za-z]:\\[^\s"''│|]+', '<PATH>')
    $result = [regex]::Replace($result, '(?<![A-Za-z])[A-Za-z]:/(?!/)[^\s"''│|]+', '<PATH>')

    # 时间与耗时
    $result = [regex]::Replace($result, '\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?Z', '<TIMESTAMP>')
    $result = [regex]::Replace($result, '\d{2}:\d{2}:\d{2}\.\d+', '<ELAPSED>')
    $result = [regex]::Replace($result, '\b\d+ (passwords/s|个/秒)', '<N> $1')

    # 任务级 runId（随机生成）归一化，避免每次采集漂移
    $result = [regex]::Replace($result, '\brunId=[A-Za-z0-9_-]+', 'runId=<RUNID>')

    # 版本号由构建注入（开发版 0.0.0 / 发布版 x.y.z），快照只比较语义文本，
    # 否则 Release 流水线（tag 注入版本）会与开发版基线整体不一致
    $result = [regex]::Replace($result, '(?m)^(\[check\] Version: )[^\r\n]+', '${1}<VERSION>')
    $result = [regex]::Replace($result, '(─+\s+v)\d+\.\d+\.\d+(?=\s+·)', '${1}<VERSION>')
    $result = [regex]::Replace($result, '("version":\s*")[^"]*(")', '${1}<VERSION>${2}')
    $result = [regex]::Replace($result, '(?m)^(# ArchivePasswordTestTool[ \t]+)[^\t\r\n]+', '${1}<VERSION>')

    # 进度行属于交互渲染噪音，快照中剔除
    $result = [regex]::Replace($result, '(?m)^\s*Testing password: \d+%\s*$', '')

    # -Check 报告包含本机环境细节：hashcat 是否安装/版本、CPU 核数，跨机器必然不同；
    # 只保留「自检能正常完成」的结构，不比较这些环境值
    $result = [regex]::Replace($result, '(?s)\[check\] hashcat:.*?(?=\n\[check\] CPU:)', '[check] hashcat: <ENV>')
    $result = [regex]::Replace($result, '(?m)^\[check\] CPU: \d+ logical cores, parallelism cap \d+\s*$', '[check] CPU: <N> logical cores, parallelism cap <N>')

    return $result
}

function ConvertTo-NormalizedOutput {
    param([string]$Text, [string]$WorkDir, [string]$Repo)

    $result = ConvertTo-CommonNormalizedText -Text $Text -WorkDir $WorkDir -Repo $Repo

    # 表格边框宽度随路径长度变化：折叠连续空格与横线，避免无意义 diff
    $lines = $result -split "`n"
    $normalized = foreach ($line in $lines) {
        $current = $line.TrimEnd()
        $current = $current -replace ' {2,}', ' '
        $current = $current -replace '─{2,}', '─'
        $current = $current -replace '═{2,}', '═'
        $current
    }

    $joined = ($normalized -join "`n").TrimEnd()
    if ($joined.Length -gt 0) {
        $joined += "`n"
    }
    return $joined
}

function ConvertTo-NormalizedJson {
    param([string]$Text, [string]$WorkDir, [string]$Repo)

    $result = ConvertTo-CommonNormalizedText -Text $Text -WorkDir $WorkDir -Repo $Repo
    $result = [regex]::Replace($result, '("elapsedSeconds":\s*)-?[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?', '$1<SECONDS>')
    $result = [regex]::Replace($result, '("Elapsed":\s*)-?[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?', '$1<SECONDS>')
    $result = [regex]::Replace($result, '("targetIdentity":\s*")[^"]*(")', '$1<SHA256>$2')
    $result = [regex]::Replace($result, '("dictionaryFingerprint":\s*")[^"]*(")', '$1<FINGERPRINT>$2')
    $result = [regex]::Replace($result, '("runId":\s*")[^"]*(")', '$1<RUNID>$2')
    return $result
}

function ConvertTo-NormalizedRunLog {
    param([string]$Text, [string]$WorkDir, [string]$Repo)

    $common = ConvertTo-CommonNormalizedText -Text $Text -WorkDir $WorkDir -Repo $Repo
    $lines = $common -split "`n"
    $normalized = foreach ($line in $lines) {
        if ($line.StartsWith('#')) {
            $line
            continue
        }
        $fields = $line.Split("`t")
        if ($fields.Length -ge 5) {
            $fields[4] = '<SECONDS>'
            ($fields -join "`t")
        }
        else {
            $line
        }
    }
    return ($normalized -join "`n").TrimEnd() + "`n"
}

# ---------- 1. golden fixtures SHA-256 ----------

if (-not $Verify) {
    $goldenLines = New-Object System.Collections.Generic.List[string]
    $topLevelFiles = Get-ChildItem -LiteralPath $testData -File |
        Where-Object { $_.Name -ne 'aptt-failures.jsonl' } |
        Sort-Object Name
    foreach ($file in $topLevelFiles) {
        $relative = $file.Name
        $goldenLines.Add((Get-TextHash -Path $file.FullName) + '  ' + $relative)
    }
    $multiPayload = Join-Path $testData 'MultiPayload'
    if (Test-Path -LiteralPath $multiPayload) {
        foreach ($file in (Get-ChildItem -LiteralPath $multiPayload -File | Sort-Object Name)) {
            $relative = 'MultiPayload/' + $file.Name
            $goldenLines.Add((Get-TextHash -Path $file.FullName) + '  ' + $relative)
        }
    }

    Write-Utf8File -Path (Join-Path $OutDir 'golden-fixtures.sha256.txt') -Text (($goldenLines -join "`n") + "`n")
}
else {
    $goldenLines = @()
}

# ---------- 2. CLI 行为快照 ----------

$env:APTT_NO_UPGRADE_CHECK = '1'
$env:DOTNET_SYSTEM_GLOBALIZATION_INVARIANT = '1'
$env:NO_COLOR = '1'

$workRoot = Join-Path ([IO.Path]::GetTempPath()) ('aptt-' + [Guid]::NewGuid().ToString('N').Substring(0, 6))
New-Item -ItemType Directory -Path $workRoot -Force | Out-Null

$scenarios = @(
    [pscustomobject]@{
        Name     = 'check'
        WorkName = 'chk'
        Args     = @('-Check')
        Inputs   = @()
    },
    [pscustomobject]@{
        Name     = 'hit_wordlist'
        WorkName = 'hit'
        Args     = @('-D', 'DictOK.txt', '-F', 'Secret.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
        Inputs   = @('Secret.7z', 'DictOK.txt')
    },
    [pscustomobject]@{
        Name     = 'miss_wordlist'
        WorkName = 'mis'
        Args     = @('-D', 'Dict7.txt', '-F', 'Secret.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
        Inputs   = @('Secret.7z', 'Dict7.txt')
    },
    [pscustomobject]@{
        Name     = 'truncated_archive'
        WorkName = 'trn'
        Args     = @('-D', 'DictOK.txt', '-F', 'broken.7z', '-NoGpu', '-NoQuery', '-NoFallback', '-NoExtract', '-NoReport')
        Inputs   = @('broken.7z', 'DictOK.txt')
    },
    [pscustomobject]@{
        Name     = 'ledger_extract'
        WorkName = 'led'
        Args     = @('-D', 'DictOK.txt', '-F', 'Secret.7z', '-Json', 'ledger.json', '-Log', 'run.log', '-X', 'out', '-NoGpu', '-NoQuery', '-NoFallback', '-NoReport')
        Inputs   = @('Secret.7z', 'DictOK.txt')
    },
    [pscustomobject]@{
        Name     = 'scan'
        WorkName = 'scn'
        Args     = @('-Scan', '-F', 'Secret.7z', '-NoQuery', '-Json', 'scan.json', '-Log', 'scan.log')
        Inputs   = @('Secret.7z')
    }
)

try {
    foreach ($scenario in $scenarios) {
        $workDir = Join-Path $workRoot $scenario.WorkName
        New-Item -ItemType Directory -Path $workDir -Force | Out-Null

        foreach ($input in $scenario.Inputs) {
            if ($input -eq 'broken.7z') {
                $target = Join-Path $workDir 'broken.7z'
                Copy-Item -LiteralPath (Join-Path $testData 'Secret.7z') -Destination $target -Force
                $stream = [IO.File]::Open($target, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite)
                try {
                    $stream.SetLength($stream.Length - 1000)
                }
                finally {
                    $stream.Dispose()
                }
            }
            else {
                Copy-Item -LiteralPath (Join-Path $testData $input) -Destination (Join-Path $workDir $input) -Force
            }
        }

        $run = Invoke-Tool -WorkingDirectory $workDir -Arguments $scenario.Args
        $outScenario = Join-Path $OutDir ('cli\' + $scenario.Name)

        Write-Utf8File -Path (Join-Path $outScenario 'exit.txt') -Text ([string]$run.ExitCode + "`n")
        Write-Utf8File -Path (Join-Path $outScenario 'stdout.txt') -Text (ConvertTo-NormalizedOutput -Text $run.Stdout -WorkDir $workDir -Repo $RepoRoot)
        Write-Utf8File -Path (Join-Path $outScenario 'stderr.txt') -Text (ConvertTo-NormalizedOutput -Text $run.Stderr -WorkDir $workDir -Repo $RepoRoot)

        $inputNames = @($scenario.Inputs)
        $generated = @(Get-ChildItem -LiteralPath $workDir -Recurse -File |
            Where-Object { $inputNames -notcontains $_.Name } |
            Sort-Object FullName)

        $artifactLines = New-Object System.Collections.Generic.List[string]
        foreach ($file in $generated) {
            $relative = $file.FullName.Substring($workDir.Length).TrimStart('\').Replace('\', '/')

            $normalizedText = $null
            if ($file.Name -in @('ledger.json', 'scan.json', 'aptt-failures.jsonl')) {
                $raw = [IO.File]::ReadAllText($file.FullName, [System.Text.Encoding]::UTF8)
                $normalizedText = ConvertTo-NormalizedJson -Text $raw -WorkDir $workDir -Repo $RepoRoot
            }
            elseif ($file.Name -in @('run.log', 'scan.log')) {
                $raw = [IO.File]::ReadAllText($file.FullName, [System.Text.Encoding]::UTF8)
                $normalizedText = ConvertTo-NormalizedRunLog -Text $raw -WorkDir $workDir -Repo $RepoRoot
            }

            if ($null -ne $normalizedText) {
                Write-Utf8File -Path (Join-Path $outScenario $file.Name) -Text $normalizedText
                # 文本产物记录归一化后的字节数，避免时间/耗时位数不同导致 artifacts.txt 漂移
                $artifactLines.Add($relative + "`t" + $utf8NoBom.GetByteCount($normalizedText))
            }
            else {
                $artifactLines.Add($relative + "`t" + $file.Length)
            }
        }

        if ($artifactLines.Count -eq 0) {
            $artifactLines.Add('(none)')
        }
        Write-Utf8File -Path (Join-Path $outScenario 'artifacts.txt') -Text (($artifactLines -join "`n") + "`n")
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

if ($Verify) {
    $referenceCli = Join-Path $ReferenceDir 'cli'
    $actualCli = Join-Path $OutDir 'cli'
    $referenceFiles = @(Get-ChildItem -LiteralPath $referenceCli -Recurse -File | Sort-Object FullName)
    $actualFiles = @(Get-ChildItem -LiteralPath $actualCli -Recurse -File | Sort-Object FullName)

    $referenceRel = @{}
    foreach ($file in $referenceFiles) {
        $referenceRel[$file.FullName.Substring($referenceCli.Length).TrimStart('\').Replace('\', '/')] = $file.FullName
    }
    $actualRel = @{}
    foreach ($file in $actualFiles) {
        $actualRel[$file.FullName.Substring($actualCli.Length).TrimStart('\').Replace('\', '/')] = $file.FullName
    }

    $mismatches = New-Object System.Collections.Generic.List[string]
    foreach ($rel in ($referenceRel.Keys | Sort-Object)) {
        if (-not $actualRel.ContainsKey($rel)) {
            $mismatches.Add("缺少产物：$rel")
            continue
        }
        # 参考快照在 Windows 检出时可能被 git 转成 CRLF，比较前统一为 LF，避免误报内容差异
        $expectedText = [IO.File]::ReadAllText($referenceRel[$rel], [System.Text.Encoding]::UTF8).Replace("`r`n", "`n").Replace("`r", "`n")
        $actualText = [IO.File]::ReadAllText($actualRel[$rel], [System.Text.Encoding]::UTF8).Replace("`r`n", "`n").Replace("`r", "`n")
        if ($expectedText -cne $actualText) {
            $mismatches.Add("内容不一致：$rel")
            $diff = @(Compare-Object ($expectedText -split "`n") ($actualText -split "`n") -SyncWindow 3)
            foreach ($line in ($diff | Select-Object -First 12)) {
                $sign = if ($line.SideIndicator -eq '<=') { '  参考' } else { '  实际' }
                $mismatches.Add($sign + ' | ' + $line.InputObject)
            }
            if ($diff.Count -gt 12) {
                $mismatches.Add("  ... 其余 $($diff.Count - 12) 行差异省略")
            }
        }
    }
    foreach ($rel in ($actualRel.Keys | Sort-Object)) {
        if (-not $referenceRel.ContainsKey($rel)) {
            $mismatches.Add("多出产物：$rel")
        }
    }

    if ($mismatches.Count -gt 0) {
        Write-Host "CLI 行为快照校验失败：$($mismatches.Count) 处差异（参考：$referenceCli）"
        foreach ($item in $mismatches) { Write-Host $item }
        throw "CLI 行为快照校验失败"
    }

    $verifiedCount = $referenceFiles.Count
    if (Test-Path -LiteralPath $OutDir) {
        Remove-Item -LiteralPath $OutDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host ("CLI 行为快照校验通过：{0} 个场景、{1} 个快照文件与参考一致" -f $scenarios.Count, $verifiedCount)
}
else {
    Write-Host ("已采集 golden 夹具 {0} 项，CLI 场景 {1} 个 -> {2}" -f $goldenLines.Count, $scenarios.Count, $OutDir)
}