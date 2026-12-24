#requires -Version 5.1
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [string]$OutputDir = ""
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
    throw "未找到 dotnet SDK。请先安装 .NET 8 SDK。"
}

$dotnet = Resolve-DotNet
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path (Split-Path -Parent $root) "compassdesk compiled"
}

$OutputDir = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir))
if ($OutputDir -eq [IO.Path]::GetPathRoot($OutputDir)) { throw "请指定独立的输出目录。" }
$OutputDir = $OutputDir.TrimEnd('\', '/')
$exePath = Join-Path $OutputDir "CompassDesk.App.exe"
if (Get-Process -Name "CompassDesk.App" -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exePath }) {
    throw "请先关闭正在运行的 $exePath"
}

# 在同一卷中暂存，构建失败时不改动旧版本。主项目已引用并部署所有动态包。
[IO.Directory]::CreateDirectory($OutputDir) | Out-Null
$workDir = Join-Path $OutputDir (".compassdesk-publish-" + [guid]::NewGuid().ToString("N"))
$stageDir = Join-Path $workDir "stage"
$backupDir = Join-Path $workDir "backup"
[IO.Directory]::CreateDirectory($backupDir) | Out-Null
$keepBackup = $false
try {
    $appProj = Join-Path $root "src\Shell\CompassDesk.App\CompassDesk.App.csproj"
    Write-Host "  -> 执行精简压缩单文件自包含发布 (win-x64) ..." -ForegroundColor Cyan
    & $dotnet publish $appProj `
        -c $Configuration `
        -r win-x64 `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:IncludeAllContentForSelfExtract=false `
        -p:DebuggerSupport=false `
        -p:SatelliteResourceLanguages=en `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -p:SlimPublish=true `
        -p:PublishReadyToRun=false `
        -o $stageDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $required = @(
        "CompassDesk.App.exe",
        "CompassDesk.Contracts.dll",
        "Serilog.dll",
        "tutorial.html",
        "LICENSE",
        "THIRD-PARTY-NOTICES.txt",
        "translate\zh-CN.json",
        "translate\en-US.json",
        "plugins\CompassDesk.Module.Wayfinder\CompassDesk.Module.Wayfinder.dll",
        "plugins\CompassDesk.Module.Wayfinder\plugin.json",
        "plugins\CompassDesk.Module.Reminders\CompassDesk.Module.Reminders.dll",
        "plugins\CompassDesk.Module.Reminders\plugin.json",
        "plugins\CompassDesk.Module.Focus\CompassDesk.Module.Focus.dll",
        "plugins\CompassDesk.Module.Focus\plugin.json",
        "plugins\CompassDesk.Module.DesktopCards\CompassDesk.Module.DesktopCards.dll",
        "plugins\CompassDesk.Module.DesktopCards\plugin.json",
        "plugins\QuickGuide\CompassDesk.Plugin.QuickGuide.dll",
        "plugins\QuickGuide\plugin.json"
    )
    foreach ($rel in $required) {
        if (-not [IO.File]::Exists((Join-Path $stageDir $rel))) {
            throw "发布完整性校验失败，缺少文件: $rel"
        }
    }
    $files = @(Get-ChildItem -LiteralPath $stageDir -Recurse -File)
    $changed = New-Object 'System.Collections.Generic.Stack[string]'
    try {
        [IO.Directory]::CreateDirectory((Join-Path $OutputDir "data")) | Out-Null
        foreach ($file in $files) {
            $rel = $file.FullName.Substring($stageDir.Length + 1)
            if ($rel -like 'data\*') { throw "发布包中不应包含 data 文件。" }
            $dest = Join-Path $OutputDir $rel
            $backup = Join-Path $backupDir $rel
            $parent = [IO.Path]::GetDirectoryName($dest)
            for ($dir = $parent; $dir -and $dir -ne $OutputDir; $dir = [IO.Path]::GetDirectoryName($dir)) {
                if ([IO.Directory]::Exists($dir) -and ([IO.File]::GetAttributes($dir) -band [IO.FileAttributes]::ReparsePoint)) {
                    throw "目标子目录是链接: $dir"
                }
            }
            [IO.Directory]::CreateDirectory($parent) | Out-Null
            if ([IO.File]::Exists($dest)) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($backup)) | Out-Null
                [IO.File]::Replace($file.FullName, $dest, $backup)
            } else {
                [IO.File]::Move($file.FullName, $dest)
            }
            $changed.Push($rel)
        }

        # 仅移走与本机本次构建一致、已打包到 EXE 中的旧版日志组件。
        $bin = Join-Path $root "src\Shell\CompassDesk.App\bin\$Configuration\net8.0-windows\win-x64"
        foreach ($rel in @("Serilog.Sinks.Debug.dll", "Serilog.Sinks.File.dll", "Serilog.Formatting.Compact.dll", "Serilog.Enrichers.Thread.dll")) {
            $dest = Join-Path $OutputDir $rel
            $known = Join-Path $bin $rel
            if ($files.Name -notcontains $rel -and [IO.File]::Exists($dest) -and [IO.File]::Exists($known) -and
                -not [IO.File]::Exists((Join-Path $backupDir $rel)) -and
                (Get-FileHash -LiteralPath $dest).Hash -eq (Get-FileHash -LiteralPath $known).Hash) {
                [IO.File]::Move($dest, (Join-Path $backupDir $rel))
                $changed.Push($rel)
            }
        }
    }
    catch {
        $keepBackup = $true
        while ($changed.Count) {
            $rel = $changed.Pop()
            $backup = Join-Path $backupDir $rel
            $dest = Join-Path $OutputDir $rel
            if ([IO.File]::Exists($backup)) {
                [IO.File]::Copy($backup, $dest, $true)
            } else {
                [IO.File]::Delete($dest)
            }
        }
        $keepBackup = $false
        throw
    }
    $totalMB = [math]::Round((($files | Measure-Object Length -Sum).Sum / 1MB), 2)
    Write-Host "[CompassDesk rc0.1.0] 发布成功: $OutputDir ($($files.Count) 个程序文件, $totalMB MiB)" -ForegroundColor Green
}
finally {
    if ($keepBackup) {
        Write-Warning "请保留回滚文件: $backupDir"
    } elseif ([IO.Path]::GetDirectoryName($workDir) -eq $OutputDir -and
              [IO.Path]::GetFileName($workDir) -match '^\.compassdesk-publish-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $workDir -Recurse -Force
    }
}
