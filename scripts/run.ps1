#requires -Version 5.1
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$SmokeTest,
    [switch]$NoBuild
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
$appProj = Join-Path $root "src\Shell\CompassDesk.App\CompassDesk.App.csproj"

if (-not $NoBuild) {
    Write-Host "[CompassDesk rc0.1.0] 正在构建应用 ($Configuration) ..." -ForegroundColor Cyan
    & $dotnet build $appProj -c $Configuration
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$binDir = Join-Path $root "src\Shell\CompassDesk.App\bin\$Configuration\net8.0-windows"
$dll = Join-Path $binDir "CompassDesk.App.dll"
$exe = Join-Path $binDir "CompassDesk.App.exe"
if (-not (Test-Path $dll)) {
    throw "未找到程序集: $dll"
}

if ($SmokeTest) {
    Write-Host "[CompassDesk rc0.1.0] 正在执行启动自检 (--smoke-test) ..." -ForegroundColor Cyan
    Push-Location $binDir
    try {
        & $dotnet $dll --smoke-test
        exit $LASTEXITCODE
    } finally {
        Pop-Location
    }
}

Write-Host "[CompassDesk rc0.1.0] 正在启动 $exe ..." -ForegroundColor Green
Start-Process -FilePath $exe -WorkingDirectory $binDir
