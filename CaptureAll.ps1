<#
.SYNOPSIS
    Builds the dump scenario apps, then captures a hang dump and crash dumps.

.PARAMETER DotnetHost
    Path to dotnet.exe or corerun.exe.  Default: "dotnet"

.PARAMETER OutputDir
    Where to write .dmp files.  Default: .\captured-dumps

.PARAMETER Configuration
    Build configuration.  Default: Debug

.PARAMETER EnableCdac
    Set DOTNET_ENABLE_CDAC=1 so dumps are captured from the cDAC code path.

.PARAMETER SkipBuild
    Skip the build step (use pre-built binaries).

.EXAMPLE
    # Use whatever .NET 11 preview is installed
    .\CaptureAll.ps1

    # Use a locally-built runtime with cDAC enabled
    .\CaptureAll.ps1 -DotnetHost "D:\runtime\artifacts\bin\testhost\net11.0-windows-Debug-x64\dotnet.exe" -EnableCdac

    # Use corerun
    .\CaptureAll.ps1 -DotnetHost "$env:CORE_ROOT\corerun.exe"
#>
param(
    [string]$DotnetHost   = "dotnet",
    [string]$OutputDir    = ".\captured-dumps",
    [string]$Configuration = "Debug",
    [switch]$EnableCdac,
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$scriptDir = $PSScriptRoot

New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

if ($EnableCdac) {
    $env:DOTNET_ENABLE_CDAC = "1"
    Write-Host "cDAC enabled (DOTNET_ENABLE_CDAC=1)" -ForegroundColor Cyan
}

# ── Build ──────────────────────────────────────────────────────────
if (-not $SkipBuild) {
    Write-Host "`n=== Building apps ===" -ForegroundColor Green
    Push-Location $scriptDir
    try {
        dotnet build .\RichHang\RichHang.csproj   -c $Configuration --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "RichHang build failed" }
        dotnet build .\CrashModes\CrashModes.csproj -c $Configuration --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "CrashModes build failed" }
    } finally { Pop-Location }
    Write-Host "Build succeeded.`n" -ForegroundColor Green
}

$tfm = "net11.0"
$richHangDll   = Join-Path $scriptDir "RichHang\bin\$Configuration\$tfm\RichHang.dll"
$crashModesDll = Join-Path $scriptDir "CrashModes\bin\$Configuration\$tfm\CrashModes.dll"

function Get-RunArgs([string]$dll, [string[]]$extra) {
    if ($DotnetHost -match "corerun") { return @($dll) + $extra }
    return @("exec", $dll) + $extra
}

# ── Hang Dump: RichHang ────────────────────────────────────────────
Write-Host "=== Capturing RichHang (hang dump) ===" -ForegroundColor Green

$richArgs = Get-RunArgs $richHangDll
$richProc = Start-Process -FilePath $DotnetHost -ArgumentList $richArgs -PassThru -NoNewWindow
Write-Host "  Waiting for setup (PID $($richProc.Id))..."
Start-Sleep -Seconds 8

$richDump = Join-Path $OutputDir "RichHang.dmp"
$captured = $false

if (Get-Command "dotnet-dump" -ErrorAction SilentlyContinue) {
    Write-Host "  Capturing with dotnet-dump..."
    dotnet-dump collect -p $richProc.Id -o $richDump --type Full 2>$null
    if ($LASTEXITCODE -eq 0) { $captured = $true }
}
if (-not $captured -and (Get-Command "procdump" -ErrorAction SilentlyContinue)) {
    Write-Host "  Capturing with procdump..."
    procdump -ma -accepteula $richProc.Id $richDump 2>$null
    if ($LASTEXITCODE -eq 0) { $captured = $true }
}

if ($captured) {
    $sz = [math]::Round((Get-Item $richDump).Length / 1MB, 1)
    Write-Host "  RichHang captured: $richDump (${sz} MB)" -ForegroundColor Green
} else {
    Write-Host "  WARNING: Install dotnet-dump or procdump to capture hang dumps." -ForegroundColor Yellow
}

Stop-Process -Id $richProc.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

# ── Crash Dumps: CrashModes ───────────────────────────────────────
$crashModes = @("nullref", "divzero", "stackoverflow", "managed", "oom", "av", "aggregate")
if ($IsWindows -or [System.Runtime.InteropServices.RuntimeInformation]::IsOSPlatform(
        [System.Runtime.InteropServices.OSPlatform]::Windows)) {
    $crashModes += @("native", "pinvoke", "stowed")
}

Write-Host "`n=== Capturing CrashModes (crash dumps) ===" -ForegroundColor Green

foreach ($mode in $crashModes) {
    Write-Host "  --- $mode ---" -ForegroundColor Cyan

    $dumpPath = Join-Path $OutputDir "CrashModes_$mode.dmp"

    $env:DOTNET_DbgEnableMiniDump = "1"
    $env:DOTNET_DbgMiniDumpType   = "4"
    $env:DOTNET_DbgMiniDumpName   = $dumpPath

    if ($mode -eq "oom") {
        $env:DOTNET_GCHeapHardLimit = "0xC800000"  # 200 MB
    }

    $crashArgs = Get-RunArgs $crashModesDll @($mode)
    $crashProc = Start-Process -FilePath $DotnetHost -ArgumentList $crashArgs `
                               -PassThru -NoNewWindow
    $crashProc | Wait-Process -Timeout 60 -ErrorAction SilentlyContinue
    if (-not $crashProc.HasExited) {
        Stop-Process -Id $crashProc.Id -Force -ErrorAction SilentlyContinue
    }

    if ($mode -eq "oom") {
        Remove-Item env:\DOTNET_GCHeapHardLimit -ErrorAction SilentlyContinue
    }

    if (Test-Path $dumpPath) {
        $sz = [math]::Round((Get-Item $dumpPath).Length / 1MB, 1)
        Write-Host "    Captured: $dumpPath (${sz} MB)" -ForegroundColor Green
    } else {
        Write-Host "    WARNING: No dump created for '$mode'" -ForegroundColor Yellow
    }
}

# ── Cleanup ────────────────────────────────────────────────────────
@("DOTNET_DbgEnableMiniDump", "DOTNET_DbgMiniDumpType", "DOTNET_DbgMiniDumpName") |
    ForEach-Object { Remove-Item "env:\$_" -ErrorAction SilentlyContinue }
if ($EnableCdac) { Remove-Item env:\DOTNET_ENABLE_CDAC -ErrorAction SilentlyContinue }

Write-Host "`n=== Summary ===" -ForegroundColor Green
$dumps = Get-ChildItem $OutputDir -Filter "*.dmp" | Sort-Object Name
Write-Host "Captured $($dumps.Count) dump(s) in $OutputDir`:"
$dumps | ForEach-Object {
    $sz = [math]::Round($_.Length / 1MB, 1)
    Write-Host "  $($_.Name) (${sz} MB)"
}
