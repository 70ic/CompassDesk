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

Write-Host "[CompassDesk α0.6] 精简便携版发布 -> $OutputDir" -ForegroundColor Cyan

# 若正在运行则先退出，避免文件锁
$running = Get-Process -Name "CompassDesk.App" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "  -> 停止正在运行的 CompassDesk.App 进程 ..." -ForegroundColor Yellow
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}

# 保留现有 data\ 用户数据
$dataDir = Join-Path $OutputDir "data"
$backupDir = Join-Path $env:TEMP ("compassdesk-data-backup-" + [guid]::NewGuid().ToString("N"))
$hadData = Test-Path $dataDir
if ($hadData) {
    Write-Host "  -> 备份现有 data\ 用户数据 ..." -ForegroundColor Gray
    Copy-Item -Path $dataDir -Destination $backupDir -Recurse -Force
}

try {
    # 仅编译运行时所需的 4 个动态模块/插件（不编译测试项目、不输出 Release PDB）
    $pluginProjects = @(
        "src\Modules\CompassDesk.Module.Wayfinder\CompassDesk.Module.Wayfinder.csproj",
        "src\Modules\CompassDesk.Module.Reminders\CompassDesk.Module.Reminders.csproj",
        "src\Modules\CompassDesk.Module.Focus\CompassDesk.Module.Focus.csproj",
        "plugins\CompassDesk.Plugin.QuickGuide\CompassDesk.Plugin.QuickGuide.csproj"
    )
    foreach ($proj in $pluginProjects) {
        $fullProj = Join-Path $root $proj
        Write-Host "  -> 编译动态模块/插件: $proj" -ForegroundColor Gray
        & $dotnet build $fullProj -c $Configuration -p:DebugType=none -p:DebugSymbols=false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    if (Test-Path $OutputDir) {
        Remove-Item -Path $OutputDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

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
        -o $OutputDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    # 清理根目录意外残留（模块 DLL 仅在 plugins\ 中，Release 不保留 PDB）
    Get-ChildItem $OutputDir -File | Where-Object {
        $_.Name -like "CompassDesk.Module.*" -or
        $_.Name -like "CompassDesk.Plugin.*" -or
        $_.Extension -eq ".pdb"
    } | Remove-Item -Force

    if ($Configuration -eq "Release") {
        Get-ChildItem (Join-Path $OutputDir "plugins") -Recurse -File -Filter "*.pdb" -ErrorAction SilentlyContinue | Remove-Item -Force
    }

    # 拷贝 tutorial.html 与 translate\
    Copy-Item (Join-Path $root "docs\tutorial.html") (Join-Path $OutputDir "tutorial.html") -Force
    $translateOut = Join-Path $OutputDir "translate"
    New-Item -ItemType Directory -Force -Path $translateOut | Out-Null
    Copy-Item (Join-Path $root "translate\*.json") $translateOut -Force
}
finally {
    if ($hadData -and (Test-Path $backupDir)) {
        Write-Host "  -> 恢复 data\ 用户数据 ..." -ForegroundColor Gray
        if (Test-Path $dataDir) { Remove-Item -Path $dataDir -Recurse -Force }
        Copy-Item -Path $backupDir -Destination $dataDir -Recurse -Force
        Remove-Item -Path $backupDir -Recurse -Force
    } else {
        New-Item -ItemType Directory -Force -Path $dataDir | Out-Null
    }
}

# 完整性校验（CompassDesk.Core/Diagnostics 已压缩进 CompassDesk.App.exe，Contracts 与 Serilog 保留于根目录供插件引用）
$required = @(
    "CompassDesk.App.exe",
    "CompassDesk.Contracts.dll",
    "Serilog.dll",
    "tutorial.html",
    "translate\zh-CN.json",
    "translate\en-US.json",
    "plugins\CompassDesk.Module.Wayfinder\CompassDesk.Module.Wayfinder.dll",
    "plugins\CompassDesk.Module.Wayfinder\plugin.json",
    "plugins\CompassDesk.Module.Reminders\CompassDesk.Module.Reminders.dll",
    "plugins\CompassDesk.Module.Reminders\plugin.json",
    "plugins\CompassDesk.Module.Focus\CompassDesk.Module.Focus.dll",
    "plugins\CompassDesk.Module.Focus\plugin.json",
    "plugins\QuickGuide\CompassDesk.Plugin.QuickGuide.dll",
    "plugins\QuickGuide\plugin.json"
)
foreach ($rel in $required) {
    $full = Join-Path $OutputDir $rel
    if (-not (Test-Path $full)) {
        throw "发布完整性校验失败，缺少文件: $full"
    }
}

$allFiles = Get-ChildItem -Path $OutputDir -Recurse -File
$totalMB = [math]::Round((($allFiles | Measure-Object Length -Sum).Sum / 1MB), 2)
Write-Host "[CompassDesk α0.6] 发布成功: $OutputDir ($($allFiles.Count) 个文件, $totalMB MB)" -ForegroundColor Green
