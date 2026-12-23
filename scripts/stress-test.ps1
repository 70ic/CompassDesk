#requires -Version 5.1
param(
    [string]$OutputDir = "",
    [int]$SmokeLoops = 5,
    [int]$GuiLoops = 3,
    [switch]$SkipUnitStress,
    [switch]$SkipGui
)

$ErrorActionPreference = "Stop"

function Resolve-DotNet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $candidates = @(
        (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"),
        "C:\Program Files\dotnet\dotnet.exe",
        "C:\Program Files (x86)\dotnet\dotnet.exe"
    )
    foreach ($c in $candidates) {
        if (Test-Path $c) { return $c }
    }
    throw "dotnet SDK not found."
}

function Test-LogErrors {
    param([string]$LogDir)
    if (-not (Test-Path -LiteralPath $LogDir)) {
        return [pscustomobject]@{ Count = 0; Samples = @() }
    }
    $logFiles = Get-ChildItem -LiteralPath $LogDir -Filter "compassdesk-*.log" -File -ErrorAction SilentlyContinue
    if (-not $logFiles) {
        return [pscustomobject]@{ Count = 0; Samples = @() }
    }
    $hits = @()
    foreach ($lf in $logFiles) {
        $matches = Select-String -LiteralPath $lf.FullName -Pattern '\[(ERR|FTL)\]' -ErrorAction SilentlyContinue
        if ($matches) {
            foreach ($m in $matches) {
                $hits += "$($lf.Name):$($m.LineNumber): $($m.Line)"
            }
        }
    }
    $samples = @($hits | Select-Object -First 5)
    return [pscustomobject]@{ Count = $hits.Count; Samples = $samples }
}

function Count-TempFiles {
    param([string]$Dir)
    if (-not (Test-Path -LiteralPath $Dir)) { return 0 }
    $items = Get-ChildItem -LiteralPath $Dir -Filter "*.tmp" -File -Recurse -ErrorAction SilentlyContinue
    if (-not $items) { return 0 }
    return @($items).Count
}

function Invoke-ZeroDotNetApp {
    param(
        [string]$ExePath,
        [string[]]$Arguments,
        [int]$TimeoutSeconds = 30
    )
    $origPath = $env:PATH
    $origRoot = $env:DOTNET_ROOT
    try {
        $env:PATH = (($origPath -split ';') | Where-Object { $_ -notmatch '\.dotnet' }) -join ';'
        $env:DOTNET_ROOT = ''
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $ExePath
        $psi.UseShellExecute = $false
        $psi.WorkingDirectory = [IO.Path]::GetDirectoryName($ExePath)
        $escaped = foreach ($a in $Arguments) {
            if ($a -match '[\s"]') { '"' + ($a -replace '"', '\"') + '"' } else { $a }
        }
        $psi.Arguments = ($escaped -join ' ')
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $proc = [Diagnostics.Process]::Start($psi)
        $exited = $proc.WaitForExit($TimeoutSeconds * 1000)
        $sw.Stop()
        if (-not $exited) {
            try { $proc.Kill() } catch { }
            return [pscustomobject]@{ ExitCode = -1; ElapsedMs = $sw.ElapsedMilliseconds; TimedOut = $true }
        }
        return [pscustomobject]@{ ExitCode = $proc.ExitCode; ElapsedMs = $sw.ElapsedMilliseconds; TimedOut = $false }
    }
    finally {
        $env:PATH = $origPath
        $env:DOTNET_ROOT = $origRoot
    }
}

function Invoke-ZeroDotNetGuiCycle {
    param(
        [string]$ExePath,
        [string]$DataDir,
        [int]$HoldMs = 1000,
        [string]$ExpectedTitle = ""
    )
    $origPath = $env:PATH
    $origRoot = $env:DOTNET_ROOT
    $proc = $null
    try {
        $env:PATH = (($origPath -split ';') | Where-Object { $_ -notmatch '\.dotnet' }) -join ';'
        $env:DOTNET_ROOT = ''
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $ExePath
        $psi.UseShellExecute = $false
        $psi.WorkingDirectory = [IO.Path]::GetDirectoryName($ExePath)
        $psi.Arguments = "--data-dir `"$DataDir`""
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $proc = [Diagnostics.Process]::Start($psi)
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        while ([DateTime]::UtcNow -lt $deadline) {
            if ($proc.HasExited) {
                throw "GUI exited prematurely with ExitCode=$($proc.ExitCode)"
            }
            $proc.Refresh()
            if ($proc.MainWindowHandle -ne [IntPtr]::Zero) { break }
            Start-Sleep -Milliseconds 100
        }
        $proc.Refresh()
        if ($proc.MainWindowHandle -eq [IntPtr]::Zero) {
            throw "MainWindowHandle did not appear within 15s"
        }
        $startupMs = $sw.ElapsedMilliseconds
        $title = $proc.MainWindowTitle
        if ($ExpectedTitle -and $title -ne $ExpectedTitle) {
            throw "Unexpected MainWindowTitle: '$title' (expected '$ExpectedTitle')"
        }
        Start-Sleep -Milliseconds $HoldMs
        $proc.Refresh()
        $wsMb = [math]::Round($proc.WorkingSet64 / 1MB, 2)
        $closed = $proc.CloseMainWindow()
        if (-not $closed) {
            throw "CloseMainWindow returned false"
        }
        $exited = $proc.WaitForExit(10000)
        if (-not $exited) {
            try { $proc.Kill() } catch { }
            throw "GUI process did not exit within 10s after CloseMainWindow"
        }
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StartupMs = $startupMs
            WorkingSetMb = $wsMb
            Title = $title
        }
    }
    finally {
        if ($proc -and -not $proc.HasExited) {
            try { $proc.Kill() } catch { }
        }
        $env:PATH = $origPath
        $env:DOTNET_ROOT = $origRoot
    }
}

$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path (Split-Path -Parent $root) "compassdesk compiled"
}
$OutputDir = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
$exePath = Join-Path $OutputDir "CompassDesk.App.exe"
$expectedTitle = "CompassDesk " + [char]0x03B1 + "1.0"

$results = New-Object 'System.Collections.Generic.List[object]'
$allPassed = $true
$tempDirs = New-Object 'System.Collections.Generic.List[string]'

function Add-PhaseResult {
    param([string]$Phase, [bool]$Passed, [long]$DurationMs, [string]$Details)
    $status = if ($Passed) { "PASS" } else { "FAIL" }
    $results.Add([pscustomobject]@{
        Phase = $Phase
        Status = $status
        DurationMs = $DurationMs
        Details = $Details
    })
    $color = if ($Passed) { "Green" } else { "Red" }
    Write-Host "[$status] $Phase (${DurationMs}ms) - $Details" -ForegroundColor $color
    if (-not $Passed) { $script:allPassed = $false }
}

try {
    # Phase 1: xUnit Stress & Concurrency Suite
    if (-not $SkipUnitStress) {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        try {
            $dotnet = Resolve-DotNet
            $testProj = Join-Path $root "tests\CompassDesk.Tests\CompassDesk.Tests.csproj"
            Write-Host "`n=== Phase 1: xUnit Stress & Concurrency Suite ===" -ForegroundColor Cyan
            & $dotnet test $testProj -c Debug --filter "Category=Stress" --verbosity minimal
            $exit = $LASTEXITCODE
            $sw.Stop()
            Add-PhaseResult -Phase "1. xUnit Stress" -Passed ($exit -eq 0) -DurationMs $sw.ElapsedMilliseconds -Details "ExitCode=$exit"
        }
        catch {
            $sw.Stop()
            Add-PhaseResult -Phase "1. xUnit Stress" -Passed $false -DurationMs $sw.ElapsedMilliseconds -Details $_.Exception.Message
        }
    }

    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "Published executable not found: $exePath. Run make publish first."
    }

    # Phase 2: Heavy-Data Cold Boot & Real GUI Stress
    Write-Host "`n=== Phase 2: Heavy-Data Cold Boot & GUI Stress ===" -ForegroundColor Cyan
    $heavyRoot = Join-Path $env:TEMP ("compassdesk-stress-heavy-" + [guid]::NewGuid().ToString("N"))
    $tempDirs.Add($heavyRoot)
    $heavyData = Join-Path $heavyRoot "data"
    $scanTree = Join-Path $heavyRoot "scan-tree"
    [IO.Directory]::CreateDirectory($heavyData) | Out-Null
    [IO.Directory]::CreateDirectory($scanTree) | Out-Null

    # Create 2,500 files across 50 subdirs x 50 files
    for ($d = 0; $d -lt 50; $d++) {
        $sub = Join-Path $scanTree ("dir_{0:D2}" -f $d)
        [IO.Directory]::CreateDirectory($sub) | Out-Null
        for ($f = 0; $f -lt 50; $f++) {
            $fp = Join-Path $sub ("item_{0:D2}_{1:D2}.txt" -f $d, $f)
            [IO.File]::WriteAllText($fp, "stress")
        }
    }

    # Seed 1,000 reminders
    $nowStr = (Get-Date).AddHours(2).ToString("o")
    $reminders = New-Object 'System.Collections.Generic.List[object]'
    for ($i = 0; $i -lt 1000; $i++) {
        $reminders.Add([ordered]@{
            Id = "rem-$i"
            Title = "Stress Reminder $i"
            Description = "Payload description $i"
            DueAt = $nowStr
            RepeatRule = "None"
            Priority = "Normal"
            Tags = @("stress", "batch")
            IsCompleted = ($i % 5 -eq 0)
            CreatedAt = $nowStr
        })
    }
    [IO.File]::WriteAllText((Join-Path $heavyData "reminders.json"), ($reminders | ConvertTo-Json -Depth 4 -Compress), [Text.Encoding]::UTF8)

    # Seed 500 focus history records
    $focusHist = New-Object 'System.Collections.Generic.List[object]'
    for ($i = 0; $i -lt 500; $i++) {
        $focusHist.Add([ordered]@{
            Id = "foc-$i"
            PresetName = "Pomodoro"
            TaskTitle = "Focus Task $i"
            StartedAt = $nowStr
            EndedAt = $nowStr
            PlannedMinutes = 25
            ActualMinutes = 25
            Completed = $true
        })
    }
    [IO.File]::WriteAllText((Join-Path $heavyData "focus-history.json"), ($focusHist | ConvertTo-Json -Depth 4 -Compress), [Text.Encoding]::UTF8)

    # Seed 200 custom waypoints
    $wps = New-Object 'System.Collections.Generic.List[object]'
    for ($i = 0; $i -lt 200; $i++) {
        $wps.Add([ordered]@{
            Id = "wp-$i"
            Title = "Waypoint $i"
            TargetPath = $scanTree
            Category = "Stress"
            GuideNote = "Note $i"
            Keywords = @("wp", "stress$i")
            PinnedToOverview = ($i -lt 10)
            CreatedAt = $nowStr
        })
    }
    [IO.File]::WriteAllText((Join-Path $heavyData "waypoints.json"), ($wps | ConvertTo-Json -Depth 4 -Compress), [Text.Encoding]::UTF8)

    # Seed config.json pointing WayfinderRoots at scan-tree
    $heavyCfg = [ordered]@{
        Theme = "Dark"
        AccentHex = "#5B8AF0"
        DefaultModuleId = "module.overview"
        Language = "zh-CN"
        ReminderCheckIntervalSeconds = 5
        MinimumLogLevel = "Information"
        WayfinderRoots = @(
            [ordered]@{
                Id = "root.stress"
                DisplayName = "StressTree"
                RootPath = $scanTree
                MaxDepth = 2
                Enabled = $true
            }
        )
    }
    [IO.File]::WriteAllText((Join-Path $heavyData "config.json"), ($heavyCfg | ConvertTo-Json -Depth 6), [Text.Encoding]::UTF8)

    # 2a: Heavy-data smoke test
    $sw2a = [Diagnostics.Stopwatch]::StartNew()
    try {
        $r = Invoke-ZeroDotNetApp -ExePath $exePath -Arguments @("--smoke-test", "--data-dir", $heavyData) -TimeoutSeconds 30
        $sw2a.Stop()
        $errs = Test-LogErrors -LogDir (Join-Path $heavyData "logs")
        $tmps = Count-TempFiles -Dir $heavyData
        $ok = ($r.ExitCode -eq 0) -and (-not $r.TimedOut) -and ($errs.Count -eq 0) -and ($tmps -eq 0)
        $detail = "Exit=$($r.ExitCode) SmokeMs=$($r.ElapsedMs) LogErr=$($errs.Count) Tmp=$tmps"
        if ($errs.Count -gt 0) { $detail += " Sample=$($errs.Samples[0])" }
        Add-PhaseResult -Phase "2a. Heavy Smoke" -Passed $ok -DurationMs $sw2a.ElapsedMilliseconds -Details $detail
    }
    catch {
        $sw2a.Stop()
        Add-PhaseResult -Phase "2a. Heavy Smoke" -Passed $false -DurationMs $sw2a.ElapsedMilliseconds -Details $_.Exception.Message
    }

    # 2b: Heavy-data real WPF GUI boot + background 2,500-file index + clean close
    if (-not $SkipGui) {
        $sw2b = [Diagnostics.Stopwatch]::StartNew()
        try {
            $g = Invoke-ZeroDotNetGuiCycle -ExePath $exePath -DataDir $heavyData -HoldMs 2500 -ExpectedTitle $expectedTitle
            $sw2b.Stop()
            $idxPath = Join-Path $heavyData "wayfinder-index.json"
            $hasIdx = (Test-Path -LiteralPath $idxPath) -and ((Get-Item -LiteralPath $idxPath).Length -gt 0)
            $errs = Test-LogErrors -LogDir (Join-Path $heavyData "logs")
            $tmps = Count-TempFiles -Dir $heavyData
            $ok = ($g.ExitCode -eq 0) -and $hasIdx -and ($errs.Count -eq 0) -and ($tmps -eq 0)
            $detail = "Exit=$($g.ExitCode) StartupMs=$($g.StartupMs) WS=$($g.WorkingSetMb)MB Idx=$hasIdx LogErr=$($errs.Count) Tmp=$tmps"
            if ($errs.Count -gt 0) { $detail += " Sample=$($errs.Samples[0])" }
            Add-PhaseResult -Phase "2b. Heavy GUI" -Passed $ok -DurationMs $sw2b.ElapsedMilliseconds -Details $detail
        }
        catch {
            $sw2b.Stop()
            Add-PhaseResult -Phase "2b. Heavy GUI" -Passed $false -DurationMs $sw2b.ElapsedMilliseconds -Details $_.Exception.Message
        }
    }

    # Phase 3: Repeated Startup/Shutdown Stability Loop
    Write-Host "`n=== Phase 3: Repeated Startup/Shutdown Stability Loop ===" -ForegroundColor Cyan
    $loopData = Join-Path $env:TEMP ("compassdesk-stress-loop-" + [guid]::NewGuid().ToString("N"))
    $tempDirs.Add($loopData)
    [IO.Directory]::CreateDirectory($loopData) | Out-Null

    $sw3a = [Diagnostics.Stopwatch]::StartNew()
    try {
        $smokeTimes = @()
        $smokeOk = $true
        $failDetail = ""
        for ($i = 1; $i -le $SmokeLoops; $i++) {
            $r = Invoke-ZeroDotNetApp -ExePath $exePath -Arguments @("--smoke-test", "--data-dir", $loopData) -TimeoutSeconds 30
            $smokeTimes += $r.ElapsedMs
            if ($r.ExitCode -ne 0 -or $r.TimedOut) {
                $smokeOk = $false
                $failDetail = "Loop $i failed Exit=$($r.ExitCode) TimedOut=$($r.TimedOut)"
                break
            }
        }
        $errs = Test-LogErrors -LogDir (Join-Path $loopData "logs")
        $tmps = Count-TempFiles -Dir $loopData
        if ($errs.Count -gt 0 -or $tmps -gt 0) { $smokeOk = $false }
        $sw3a.Stop()
        $avgMs = if ($smokeTimes.Count -gt 0) { [math]::Round(($smokeTimes | Measure-Object -Average).Average, 0) } else { 0 }
        $detail = "Loops=$($smokeTimes.Count)/$SmokeLoops AvgMs=$avgMs LogErr=$($errs.Count) Tmp=$tmps"
        if ($failDetail) { $detail += " $failDetail" }
        Add-PhaseResult -Phase "3a. Smoke Loops" -Passed $smokeOk -DurationMs $sw3a.ElapsedMilliseconds -Details $detail
    }
    catch {
        $sw3a.Stop()
        Add-PhaseResult -Phase "3a. Smoke Loops" -Passed $false -DurationMs $sw3a.ElapsedMilliseconds -Details $_.Exception.Message
    }

    if (-not $SkipGui) {
        $sw3b = [Diagnostics.Stopwatch]::StartNew()
        try {
            $wsList = @()
            $guiTimes = @()
            $guiOk = $true
            $failDetail = ""
            for ($i = 1; $i -le $GuiLoops; $i++) {
                $g = Invoke-ZeroDotNetGuiCycle -ExePath $exePath -DataDir $loopData -HoldMs 1000 -ExpectedTitle $expectedTitle
                $wsList += $g.WorkingSetMb
                $guiTimes += $g.StartupMs
                if ($g.ExitCode -ne 0) {
                    $guiOk = $false
                    $failDetail = "Loop $i Exit=$($g.ExitCode)"
                    break
                }
            }
            $errs = Test-LogErrors -LogDir (Join-Path $loopData "logs")
            $tmps = Count-TempFiles -Dir $loopData
            if ($errs.Count -gt 0 -or $tmps -gt 0) { $guiOk = $false }
            $sw3b.Stop()
            $avgStart = if ($guiTimes.Count -gt 0) { [math]::Round(($guiTimes | Measure-Object -Average).Average, 0) } else { 0 }
            $wsSummary = ($wsList | ForEach-Object { "${_}MB" }) -join ","
            $detail = "Loops=$($guiTimes.Count)/$GuiLoops AvgStart=${avgStart}ms WS=[$wsSummary] LogErr=$($errs.Count) Tmp=$tmps"
            if ($failDetail) { $detail += " $failDetail" }
            Add-PhaseResult -Phase "3b. GUI Loops" -Passed $guiOk -DurationMs $sw3b.ElapsedMilliseconds -Details $detail
        }
        catch {
            $sw3b.Stop()
            Add-PhaseResult -Phase "3b. GUI Loops" -Passed $false -DurationMs $sw3b.ElapsedMilliseconds -Details $_.Exception.Message
        }
    }

    # Phase 4: Corrupted Data & Broken Plugin Fault-Isolation Stress
    Write-Host "`n=== Phase 4: Corrupted Data & Broken Plugin Isolation ===" -ForegroundColor Cyan
    $corruptData = Join-Path $env:TEMP ("compassdesk-stress-corrupt-" + [guid]::NewGuid().ToString("N"))
    $tempDirs.Add($corruptData)
    [IO.Directory]::CreateDirectory($corruptData) | Out-Null

    foreach ($fn in @("config.json", "reminders.json", "focus-history.json", "waypoints.json", "wayfinder-index.json")) {
        [IO.File]::WriteAllText((Join-Path $corruptData $fn), "{ truncated invalid json [[[", [Text.Encoding]::UTF8)
    }

    $sw4a = [Diagnostics.Stopwatch]::StartNew()
    try {
        $r = Invoke-ZeroDotNetApp -ExePath $exePath -Arguments @("--smoke-test", "--data-dir", $corruptData) -TimeoutSeconds 30
        $sw4a.Stop()
        $tmps = Count-TempFiles -Dir $corruptData
        $ok = ($r.ExitCode -eq 0) -and (-not $r.TimedOut) -and ($tmps -eq 0)
        Add-PhaseResult -Phase "4a. Corrupt Data" -Passed $ok -DurationMs $sw4a.ElapsedMilliseconds -Details "Exit=$($r.ExitCode) SmokeMs=$($r.ElapsedMs) Tmp=$tmps (expected fault recovery)"
    }
    catch {
        $sw4a.Stop()
        Add-PhaseResult -Phase "4a. Corrupt Data" -Passed $false -DurationMs $sw4a.ElapsedMilliseconds -Details $_.Exception.Message
    }

    $brokenRoot = Join-Path $env:TEMP ("compassdesk-stress-badplug-" + [guid]::NewGuid().ToString("N"))
    $tempDirs.Add($brokenRoot)
    $brokenData = Join-Path $brokenRoot "data"
    $brokenPlugins = Join-Path $brokenRoot "bad-plugins"
    [IO.Directory]::CreateDirectory($brokenData) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $brokenPlugins "CorruptJson")) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $brokenPlugins "MissingDll")) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $brokenPlugins "Traversal")) | Out-Null

    [IO.File]::WriteAllText((Join-Path $brokenPlugins "CorruptJson\plugin.json"), "{ invalid json", [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText((Join-Path $brokenPlugins "MissingDll\plugin.json"), '{"id":"bad.missing","name":"Missing","entryAssembly":"DoesNotExist.dll","tier":"UserPlugin"}', [Text.Encoding]::UTF8)
    [IO.File]::WriteAllText((Join-Path $brokenPlugins "Traversal\plugin.json"), '{"id":"bad.traversal","name":"Traversal","entryAssembly":"..\\escape.dll","tier":"UserPlugin"}', [Text.Encoding]::UTF8)

    $bpCfg = [ordered]@{
        Theme = "Dark"
        ExtraPluginDirectories = @($brokenPlugins)
    }
    [IO.File]::WriteAllText((Join-Path $brokenData "config.json"), ($bpCfg | ConvertTo-Json -Depth 4), [Text.Encoding]::UTF8)

    $sw4b = [Diagnostics.Stopwatch]::StartNew()
    try {
        $r = Invoke-ZeroDotNetApp -ExePath $exePath -Arguments @("--smoke-test", "--data-dir", $brokenData) -TimeoutSeconds 30
        $sw4b.Stop()
        $tmps = Count-TempFiles -Dir $brokenData
        $ok = ($r.ExitCode -eq 0) -and (-not $r.TimedOut) -and ($tmps -eq 0)
        Add-PhaseResult -Phase "4b. Broken Plugins" -Passed $ok -DurationMs $sw4b.ElapsedMilliseconds -Details "Exit=$($r.ExitCode) SmokeMs=$($r.ElapsedMs) Tmp=$tmps (expected fault isolation)"
    }
    catch {
        $sw4b.Stop()
        Add-PhaseResult -Phase "4b. Broken Plugins" -Passed $false -DurationMs $sw4b.ElapsedMilliseconds -Details $_.Exception.Message
    }
}
finally {
    foreach ($td in $tempDirs) {
        if (Test-Path -LiteralPath $td) {
            try { Remove-Item -LiteralPath $td -Recurse -Force -ErrorAction SilentlyContinue } catch { }
        }
    }
}

Write-Host "`n=== Stress Test Summary ===" -ForegroundColor Cyan
$results | Format-Table -AutoSize

if (-not $allPassed) {
    Write-Host "Stress test suite FAILED." -ForegroundColor Red
    exit 1
}
Write-Host "All stress test phases PASSED." -ForegroundColor Green
exit 0
