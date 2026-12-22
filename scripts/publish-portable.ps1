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

Write-Host "[CompassDesk α0.5] 发布便携自包含版本 -> $OutputDir" -ForegroundColor Cyan

# 确保先以无 RID 模式编译所有 plugins/ 模块与示例插件，避免便携目录出现冗余运行时
$pluginProjects = @(
    "src\Modules\CompassDesk.Module.Wayfinder\CompassDesk.Module.Wayfinder.csproj",
    "src\Modules\CompassDesk.Module.Reminders\CompassDesk.Module.Reminders.csproj",
    "src\Modules\CompassDesk.Module.Focus\CompassDesk.Module.Focus.csproj",
    "plugins\CompassDesk.Plugin.QuickGuide\CompassDesk.Plugin.QuickGuide.csproj"
)
foreach ($proj in $pluginProjects) {
    $fullProj = Join-Path $root $proj
    Write-Host "  -> 编译动态模块/插件: $proj" -ForegroundColor Gray
    & $dotnet build $fullProj -c $Configuration
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null

$appProj = Join-Path $root "src\Shell\CompassDesk.App\CompassDesk.App.csproj"
Write-Host "  -> 执行自包含发布 (win-x64, self-contained) ..." -ForegroundColor Cyan
& $dotnet publish $appProj `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:PublishReadyToRun=false `
    -o $OutputDir
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 确保根目录干净（模块 DLL 只存在于 plugins\ 中），并创建空 data\ 便于移动至其他设备
$leaked = Get-ChildItem $OutputDir -File | Where-Object { $_.Name -like "CompassDesk.Module.*" -or $_.Name -like "CompassDesk.Plugin.*" }
foreach ($f in $leaked) {
    Remove-Item $f.FullName -Force
}
New-Item -ItemType Directory -Force -Path (Join-Path $OutputDir "data") | Out-Null

# 拷贝 tutorial.html（确保始终最新）
Copy-Item (Join-Path $root "docs\tutorial.html") (Join-Path $OutputDir "tutorial.html") -Force

# 拷贝 translate/ 语言包
$translateOut = Join-Path $OutputDir "translate"
New-Item -ItemType Directory -Force -Path $translateOut | Out-Null
Copy-Item (Join-Path $root "translate\*.json") $translateOut -Force

# 最终校验
$required = @(
    "CompassDesk.App.exe",
    "CompassDesk.Contracts.dll",
    "CompassDesk.Core.dll",
    "CompassDesk.Diagnostics.dll",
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

Write-Host "[CompassDesk α0.5] 便携版发布成功: $OutputDir" -ForegroundColor Green
