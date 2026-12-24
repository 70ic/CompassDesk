#requires -Version 5.1
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$SkipTests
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
$sln = Join-Path $root "CompassDesk.sln"

Write-Host "[CompassDesk rc0.1.0] 使用 dotnet: $dotnet" -ForegroundColor Cyan
Write-Host "[CompassDesk rc0.1.0] 正在构建 $Configuration ..." -ForegroundColor Cyan
& $dotnet build $sln -c $Configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipTests) {
    Write-Host "[CompassDesk rc0.1.0] 正在运行单元测试 ..." -ForegroundColor Cyan
    & $dotnet test $sln -c $Configuration --no-build --verbosity normal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "[CompassDesk rc0.1.0] 构建与测试完成。" -ForegroundColor Green
