#requires -Version 5.1
param([string]$OutputDir = "")

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) { $OutputDir = Join-Path (Split-Path -Parent $root) "compassdesk compiled" }
$OutputDir = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
$exe = Join-Path $OutputDir "CompassDesk.App.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "Run make publish first: $exe" }
$title = "CompassDesk " + [char]0x03B1 + "1.1"

function Resolve-DotNet {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($c in @((Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"), "C:\Program Files\dotnet\dotnet.exe", "C:\Program Files (x86)\dotnet\dotnet.exe")) {
        if (Test-Path $c) { return $c }
    }
    throw "dotnet SDK not found."
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

public static class CdProbe
{
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLong")] private static extern int GetLong32(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")] private static extern IntPtr GetLong64(IntPtr h, int i);
    private static IntPtr GetLong(IntPtr h, int i) { return IntPtr.Size == 8 ? GetLong64(h, i) : new IntPtr(GetLong32(h, i)); }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr h, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string c, string n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr p, IntPtr a, string c, string n);

    public static List<IntPtr> ZOrder()
    {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => { list.Add(h); return true; }, IntPtr.Zero);
        return list;
    }

    public static List<IntPtr> VisibleOf(uint pid)
    {
        var list = new List<IntPtr>();
        EnumWindows((h, l) => {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h)) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static string Title(IntPtr h) { var sb = new StringBuilder(256); GetWindowTextW(h, sb, 256); return sb.ToString(); }
    public static bool IsTool(IntPtr h) { return (GetLong(h, -20).ToInt64() & 0x80L) != 0; }
    public static bool IsTopmost(IntPtr h) { return (GetLong(h, -20).ToInt64() & 0x8L) != 0; }
    public static bool Visible(IntPtr h) { return IsWindowVisible(h); }
    public static bool Iconic(IntPtr h) { return IsIconic(h); }
    public static void Minimize(IntPtr h) { ShowWindow(h, 6); }
    public static void RestoreWindow(IntPtr h) { ShowWindow(h, 9); SetForegroundWindow(h); }
    public static void Foreground(IntPtr h) { SetForegroundWindow(h); }
    public static void Close(IntPtr h) { PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); }
    public static void SendWinD()
    {
        keybd_event(0x5B, 0, 0, UIntPtr.Zero);
        keybd_event(0x44, 0, 0, UIntPtr.Zero);
        keybd_event(0x44, 0, 2, UIntPtr.Zero);
        keybd_event(0x5B, 0, 2, UIntPtr.Zero);
    }
    public static void ClickHeader(IntPtr h)
    {
        SetForegroundWindow(h);
        IntPtr lp = new IntPtr((16 << 16) | 40);
        PostMessage(h, 0x0201, new IntPtr(1), lp);
        System.Threading.Thread.Sleep(25);
        PostMessage(h, 0x0202, IntPtr.Zero, lp);
    }
    public static void ResizeKeepZ(IntPtr h, int w, int ht) { SetWindowPos(h, IntPtr.Zero, 0, 0, w, ht, 0x2 | 0x4 | 0x10); }
    public static void ResizeTop(IntPtr h, int w, int ht) { SetWindowPos(h, IntPtr.Zero, 0, 0, w, ht, 0x2 | 0x10); }

    public static IntPtr Host()
    {
        IntPtr progman = FindWindowW("Progman", null);
        if (progman != IntPtr.Zero && FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return progman;
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, l) => {
            if (FindWindowExW(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) {
                var sb = new StringBuilder(64); GetClassNameW(h, sb, 64);
                if (sb.ToString() == "WorkerW") { found = h; return false; }
            }
            return true;
        }, IntPtr.Zero);
        return found != IntPtr.Zero ? found : progman;
    }
}
'@

$results = New-Object 'System.Collections.Generic.List[object]'
$allPassed = $true
$tempDirs = New-Object 'System.Collections.Generic.List[string]'
$procs = New-Object 'System.Collections.Generic.List[object]'

function Add-Result([string]$Phase, [bool]$Ok, [string]$Detail) {
    $status = if ($Ok) { "PASS" } else { "FAIL" }
    $results.Add([pscustomobject]@{ Phase = $Phase; Status = $status; Details = $Detail })
    Write-Host "[$status] $Phase - $Detail" -ForegroundColor $(if ($Ok) { "Green" } else { "Red" })
    if (-not $Ok) { $script:allPassed = $false }
}

function New-Temp([string]$prefix) {
    $d = Join-Path $env:TEMP ($prefix + [guid]::NewGuid().ToString("N"))
    [IO.Directory]::CreateDirectory($d) | Out-Null
    $tempDirs.Add($d)
    return $d
}

function Get-LogIssues([string]$dataDir) {
    $errs = 0
    $logs = Join-Path $dataDir "logs"
    if (Test-Path -LiteralPath $logs) {
        foreach ($f in Get-ChildItem -LiteralPath $logs -Filter "compassdesk-*.log" -File) {
            $errs += @(Select-String -LiteralPath $f.FullName -Pattern '\[(ERR|FTL)\]').Count
        }
    }
    $tmp = @(Get-ChildItem -LiteralPath $dataDir -Filter "*.tmp" -File -Recurse -ErrorAction SilentlyContinue).Count
    return [pscustomobject]@{ Errors = $errs; Tmp = $tmp }
}

function Read-AllLogs([string]$dataDir) {
    $text = ""
    foreach ($f in Get-ChildItem -LiteralPath (Join-Path $dataDir "logs") -Filter "compassdesk-*.log" -File -ErrorAction SilentlyContinue) {
        $text += [IO.File]::ReadAllText($f.FullName)
    }
    return $text
}

function Wait-Until([scriptblock]$Cond, [int]$Ms) {
    $end = [DateTime]::UtcNow.AddMilliseconds($Ms)
    while ([DateTime]::UtcNow -lt $end) {
        if (& $Cond) { return $true }
        Start-Sleep -Milliseconds 100
    }
    return $false
}

function Find-Main([uint32]$procId) {
    foreach ($h in [CdProbe]::VisibleOf($procId)) {
        if ([CdProbe]::Title($h) -eq $title) { return $h }
    }
    return [IntPtr]::Zero
}

function Find-Cards([uint32]$procId) {
    $list = @()
    foreach ($h in [CdProbe]::VisibleOf($procId)) {
        if ([CdProbe]::IsTool($h) -and [CdProbe]::Title($h) -ne $title) { $list += $h }
    }
    return $list
}

function Test-Cards($cards, [IntPtr]$host_, [string]$label) {
    $z = [CdProbe]::ZOrder()
    $zh = $z.IndexOf($host_)
    foreach ($c in $cards) {
        if (-not [CdProbe]::Visible($c)) { return "$label hidden card $c" }
        if ([CdProbe]::Iconic($c)) { return "$label iconic card $c" }
        if (-not [CdProbe]::IsTopmost($c)) {
            $zc = $z.IndexOf($c)
            if ($zc -lt 0 -or $zh -lt 0 -or $zc -gt $zh) { return "$label card $c behind desktop host" }
        }
    }
    return $null
}

try {
    # Phase A: build samples from docs/tutorial.html and load them for real
    $sw = [Diagnostics.Stopwatch]::StartNew()
    try {
        $docs = Join-Path $root "docs\tutorial.html"
        $same = (Get-FileHash $docs).Hash -eq (Get-FileHash (Join-Path $OutputDir "tutorial.html")).Hash
        if (-not $same) { throw "tutorial.html in output differs from docs" }
        $html = [IO.File]::ReadAllText($docs, [Text.Encoding]::UTF8)
        $kit = New-Temp "cd-kit-"
        Copy-Item (Join-Path $OutputDir "CompassDesk.Contracts.dll") $kit
        Copy-Item (Join-Path $OutputDir "Serilog.dll") $kit
        $count = 0
        foreach ($m in [regex]::Matches($html, '(?s)<code[^>]*data-file="([^"]+)"[^>]*>(.*?)</code>')) {
            $dest = Join-Path $kit ($m.Groups[1].Value -replace '/', '\')
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
            [IO.File]::WriteAllText($dest, ([Net.WebUtility]::HtmlDecode($m.Groups[2].Value) + "`n"), (New-Object Text.UTF8Encoding($false)))
            $count++
        }
        if ($count -lt 6) { throw "expected 6 sample files, found $count" }
        $dotnet = Resolve-DotNet
        Push-Location $kit
        try {
            foreach ($p in @("FocusToday", "WorkspacePaths")) {
                $out = & $dotnet build ".\$p\$p.csproj" -c Release -o ".\plugins\$p" -nologo -v q 2>&1
                if ($LASTEXITCODE -ne 0) { throw "build $p failed: $($out | Select-Object -Last 8 | Out-String)" }
            }
        } finally { Pop-Location }
        $data = New-Temp "cd-docs-data-"
        $cfg = [ordered]@{ Theme = "Dark"; ExtraPluginDirectories = @((Join-Path $kit "plugins")) }
        [IO.File]::WriteAllText((Join-Path $data "config.json"), ($cfg | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        $p = Start-Process -FilePath $exe -ArgumentList @("--smoke-test", "--data-dir", "`"$data`"") -Wait -PassThru
        $log = Read-AllLogs $data
        $issues = Get-LogIssues $data
        $loaded = [regex]::IsMatch($log, 'UserPlugin"\] example\.focus-today')
        $card = [regex]::IsMatch($log, 'card\.example\.focus-today \(Owner=example\.focus-today\)')
        $mod = [regex]::IsMatch($log, [regex]::Unescape('\u6a21\u5757\u5df2\u542f\u52a8: module\.example\.paths'))
        $ok = ($p.ExitCode -eq 0) -and $loaded -and $card -and $mod -and ($issues.Errors -eq 0) -and ($issues.Tmp -eq 0)
        Add-Result "A. tutorial samples build+load" $ok ("Exit=$($p.ExitCode) Plugin=$loaded Card=$card Module=$mod LogErr=$($issues.Errors) Tmp=$($issues.Tmp)")
    } catch { Add-Result "A. tutorial samples build+load" $false $_.Exception.Message }

    # Phase B: 8 live cards under minimize / focus / resize torture, then hide-to-tray
    try {
        $data = New-Temp "cd-cards-data-"
        $cards = @(
            [ordered]@{ Id = "card.reminders"; Title = "R"; Kind = "Reminders"; IsVisible = $true; Left = 60; Top = 60; Width = 280; Height = 220; GlassOpacity = 0.55; Order = 0 },
            [ordered]@{ Id = "card.wayfinder"; Title = "W"; Kind = "Wayfinder"; IsVisible = $true; Left = 360; Top = 60; Width = 280; Height = 220; GlassOpacity = 0.55; Order = 1 }
        )
        for ($i = 1; $i -le 6; $i++) {
            $cards += [ordered]@{ Id = "card.note.n$i"; Title = "N$i"; Kind = "Note"; IsCustomTitle = $true; IsVisible = $true; IsTopmost = ($i -ge 5); Left = 60 + 90 * $i; Top = 320 + 20 * $i; Width = 260; Height = 180; GlassOpacity = 0.55; Order = 10 + $i }
        }
        [IO.File]::WriteAllText((Join-Path $data "desktop-cards.json"), ($cards | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        $proc = Start-Process -FilePath $exe -ArgumentList @("--data-dir", "`"$data`"") -PassThru
        $procs.Add($proc)
        $procId = [uint32]$proc.Id
        $ready = Wait-Until { (Find-Cards $procId).Count -ge 8 -and (Find-Main $procId) -ne [IntPtr]::Zero } 20000
        if (-not $ready) { throw "8 cards and main window did not appear (cards=$((Find-Cards $procId).Count))" }
        $host_ = [CdProbe]::Host()
        $main = Find-Main $procId
        $fail = $null
        for ($cycle = 1; $cycle -le 15 -and -not $fail; $cycle++) {
            $cs = Find-Cards $procId
            foreach ($c in $cs) { if (-not [CdProbe]::IsTopmost($c)) { [CdProbe]::Minimize($c) } }
            Start-Sleep -Milliseconds 500
            $fail = Test-Cards (Find-Cards $procId) $host_ "cycle $cycle minimize"
            if ($fail) { break }
            [CdProbe]::Foreground($cs[0]); Start-Sleep -Milliseconds 120
            [CdProbe]::Foreground($host_); Start-Sleep -Milliseconds 120
            [CdProbe]::Foreground($main); Start-Sleep -Milliseconds 250
            $fail = Test-Cards (Find-Cards $procId) $host_ "cycle $cycle focus"
            if ($fail) { break }
            $i = 0
            foreach ($c in $cs) {
                $i++
                if ($cycle % 2) { [CdProbe]::ResizeKeepZ($c, 240 + 4 * $i + $cycle, 170 + 3 * $i) } else { [CdProbe]::ResizeTop($c, 250 + 5 * $i, 180 + 2 * $cycle) }
            }
            Start-Sleep -Milliseconds 300
            $fail = Test-Cards (Find-Cards $procId) $host_ "cycle $cycle resize"
        }
        if ($fail) { throw $fail }
        $beforeClose = (Find-Cards $procId).Count
        [CdProbe]::Close($main)
        $hidden = Wait-Until { -not [CdProbe]::Visible($main) } 4000
        Start-Sleep -Milliseconds 400
        $afterClose = Find-Cards $procId
        $alive = -not $proc.HasExited
        $tail = Test-Cards $afterClose $host_ "after hide-to-tray"
        $proc.Kill(); $proc.WaitForExit(3000) | Out-Null
        $issues = Get-LogIssues $data
        $ok = $hidden -and $alive -and ($afterClose.Count -eq $beforeClose) -and (-not $tail) -and ($issues.Errors -eq 0) -and ($issues.Tmp -eq 0)
        Add-Result "B. 8-card torture + hide-to-tray" $ok ("Cards=$beforeClose/$($afterClose.Count) MainHidden=$hidden Alive=$alive $tail LogErr=$($issues.Errors) Tmp=$($issues.Tmp)")
    } catch { Add-Result "B. 8-card torture + hide-to-tray" $false $_.Exception.Message }

    # Phase C: close right after fade-in starts must always exit cleanly
    try {
        $delays = @(150, 60, 260, 100, 450)
        $bad = @()
        $data = New-Temp "cd-exit-data-"
        foreach ($d in $delays) {
            $proc = Start-Process -FilePath $exe -ArgumentList @("--data-dir", "`"$data`"") -PassThru
            $procs.Add($proc)
            $procId = [uint32]$proc.Id
            if (-not (Wait-Until { (Find-Main $procId) -ne [IntPtr]::Zero } 15000)) { $bad += "no window ($d ms)"; $proc.Kill(); continue }
            Start-Sleep -Milliseconds $d
            [CdProbe]::Close((Find-Main $procId))
            if (-not $proc.WaitForExit(8000)) { $bad += "hang ($d ms)"; $proc.Kill(); continue }
            if ($proc.ExitCode -ne 0) { $bad += "exit $($proc.ExitCode) ($d ms)" }
        }
        $issues = Get-LogIssues $data
        $ok = ($bad.Count -eq 0) -and ($issues.Errors -eq 0) -and ($issues.Tmp -eq 0)
        Add-Result "C. fade-in vs close race x5" $ok ("Bad=[$($bad -join '; ')] LogErr=$($issues.Errors) Tmp=$($issues.Tmp)")
    } catch { Add-Result "C. fade-in vs close race x5" $false $_.Exception.Message }

    # Phase D: real Win+D multi-card click + direct app restore torture
    $prevFg = [CdProbe]::GetForegroundWindow()
    $winDToggled = $false
    try {
        $data = New-Temp "cd-wind-data-"
        $cards = @(
            [ordered]@{ Id = "card.reminders"; Title = "R"; Kind = "Provider"; ProviderId = "card.reminders"; IsVisible = $true; IsTopmost = $false; Left = 1100; Top = 100; Width = 280; Height = 220; GlassOpacity = 0.45; Order = 0 },
            [ordered]@{ Id = "card.wayfinder"; Title = "W"; Kind = "Provider"; ProviderId = "card.wayfinder"; IsVisible = $true; IsTopmost = $false; Left = 1160; Top = 260; Width = 280; Height = 220; GlassOpacity = 0.45; Order = 1 },
            [ordered]@{ Id = "card.note.w1"; Title = "N1"; Kind = "Note"; IsCustomTitle = $true; IsVisible = $true; IsTopmost = $false; Left = 1220; Top = 420; Width = 260; Height = 180; GlassOpacity = 0.45; Order = 2 },
            [ordered]@{ Id = "card.note.top1"; Title = "TOP"; Kind = "Note"; IsCustomTitle = $true; IsVisible = $true; IsTopmost = $true; Left = 1480; Top = 100; Width = 240; Height = 160; GlassOpacity = 0.45; Order = 3 }
        )
        [IO.File]::WriteAllText((Join-Path $data "desktop-cards.json"), ($cards | ConvertTo-Json -Depth 4), (New-Object Text.UTF8Encoding($false)))
        $proc = Start-Process -FilePath $exe -ArgumentList @("--data-dir", "`"$data`"") -PassThru
        $procs.Add($proc)
        $procId = [uint32]$proc.Id
        $ready = Wait-Until { (Find-Cards $procId).Count -ge 4 -and (Find-Main $procId) -ne [IntPtr]::Zero } 20000
        if (-not $ready) { throw "4 cards and main window did not appear (cards=$((Find-Cards $procId).Count))" }
        Start-Sleep -Milliseconds 600
        $host_ = [CdProbe]::Host()
        $main = Find-Main $procId
        [CdProbe]::Foreground($main)
        Start-Sleep -Milliseconds 250

        function Assert-Layer([string]$step, [bool]$expectMainAboveNonTop) {
            $cs = Find-Cards $procId
            if ($cs.Count -lt 4) { throw "$step expected 4 visible cards, got $($cs.Count)" }
            $z = [CdProbe]::ZOrder()
            $zh = $z.IndexOf($host_)
            $zm = $z.IndexOf($main)
            foreach ($c in $cs) {
                if (-not [CdProbe]::Visible($c)) { throw "$step hidden card $c" }
                if ([CdProbe]::Iconic($c)) { throw "$step iconic card $c" }
                $zc = $z.IndexOf($c)
                if ([CdProbe]::IsTopmost($c)) {
                    if ($expectMainAboveNonTop -and ($zc -lt 0 -or ($zm -ge 0 -and $zc -gt $zm))) {
                        throw "$step topmost card $c below MainWindow"
                    }
                } else {
                    if ($zc -lt 0 -or $zh -lt 0 -or $zc -gt $zh) {
                        throw "$step non-topmost card $c behind desktop host (zc=$zc zh=$zh)"
                    }
                    if ($expectMainAboveNonTop -and $zm -ge 0 -and -not [CdProbe]::Iconic($main) -and $zc -lt $zm) {
                        throw "$step non-topmost card $c rose above MainWindow (zc=$zc zm=$zm)"
                    }
                }
            }
        }

        Assert-Layer "before-WinD" $true
        $nonTop = @(Find-Cards $procId | Where-Object { -not [CdProbe]::IsTopmost($_) })
        foreach ($c in $nonTop) {
            [CdProbe]::ClickHeader($c)
            Start-Sleep -Milliseconds 180
            Assert-Layer "before-WinD-click" $true
        }

        # Press real Win+D
        [CdProbe]::Foreground($main)
        Start-Sleep -Milliseconds 150
        [CdProbe]::SendWinD()
        $winDToggled = $true
        Start-Sleep -Milliseconds 500
        Assert-Layer "after-WinD" $false

        # Multi-card click torture inside Win+D (exact scenario from user video)
        for ($round = 1; $round -le 6; $round++) {
            $nonTop = @(Find-Cards $procId | Where-Object { -not [CdProbe]::IsTopmost($_) })
            foreach ($c in $nonTop) {
                [CdProbe]::ClickHeader($c)
                Start-Sleep -Milliseconds 180
                Assert-Layer "WinD-r$round-click" $false
            }
            [CdProbe]::Foreground($host_)
            Start-Sleep -Milliseconds 180
            Assert-Layer "WinD-r$round-desktop" $false
        }

        # Direct restore of MainWindow WITHOUT pressing Win+D again
        [CdProbe]::RestoreWindow($main)
        $winDToggled = $false
        Start-Sleep -Milliseconds 500
        Assert-Layer "direct-restore" $true

        # Rapid Win+D toggle x2
        [CdProbe]::SendWinD(); $winDToggled = $true; Start-Sleep -Milliseconds 350
        Assert-Layer "rapid-WinD-1" $false
        [CdProbe]::SendWinD(); $winDToggled = $false; Start-Sleep -Milliseconds 400
        Assert-Layer "rapid-WinD-2" $true

        $proc.Kill(); $proc.WaitForExit(3000) | Out-Null
        $issues = Get-LogIssues $data
        $ok = ($issues.Errors -eq 0) -and ($issues.Tmp -eq 0)
        Add-Result "D. real Win+D multi-card click+restore" $ok ("6 rounds x 3 cards + direct restore + rapid toggle | LogErr=$($issues.Errors) Tmp=$($issues.Tmp)")
    }
    catch {
        Add-Result "D. real Win+D multi-card click+restore" $false $_.Exception.Message
    }
    finally {
        if ($winDToggled) {
            [CdProbe]::SendWinD()
            Start-Sleep -Milliseconds 300
        }
        if ($prevFg -ne [IntPtr]::Zero) {
            [CdProbe]::Foreground($prevFg) | Out-Null
        }
    }
}
finally {
    foreach ($p in $procs) { try { if (-not $p.HasExited) { $p.Kill() } } catch { } }
    Start-Sleep -Milliseconds 300
    foreach ($d in $tempDirs) { if (Test-Path -LiteralPath $d) { Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue } }
}

Write-Host "`n=== Desktop Cards Stress Summary ===" -ForegroundColor Cyan
$results | Format-Table -AutoSize -Wrap
if (-not $allPassed) { Write-Host "Desktop cards stress FAILED." -ForegroundColor Red; exit 1 }
Write-Host "All desktop cards stress phases PASSED." -ForegroundColor Green
exit 0
