# GPU Detection Diagnostic Script for AMD Workstation
# Run this on the AMD machine to check what's available

Write-Host "=== GPU DETECTION DIAGNOSTIC ===" -ForegroundColor Cyan
Write-Host ""

Write-Host "--- 1. WMI Video Controllers ---" -ForegroundColor Yellow
Get-CimInstance -ClassName Win32_VideoController | Select-Object Name, Manufacturer, AdapterRAM | Format-Table -AutoSize

Write-Host ""
Write-Host "--- 2. ROCm/CUDA CLI Tools ---" -ForegroundColor Yellow
$tools = @("nvidia-smi", "nvcc", "rocminfo", "rocm-smi")
foreach ($tool in $tools) {
    $cmd = Get-Command $tool -ErrorAction SilentlyContinue
    if ($cmd) {
        Write-Host "✓ $tool found at: $($cmd.Source)" -ForegroundColor Green
    } else {
        Write-Host "✗ $tool not found" -ForegroundColor Red
    }
}

Write-Host ""
Write-Host "--- 3. AMD ROCm Runtime DLLs ---" -ForegroundColor Yellow
$dllPaths = @(
    "C:\Windows\System32\amdhip64.dll",
    "C:\Windows\System32\rocblas.dll",
    "C:\Program Files\AMD\ROCm\bin\amdhip64.dll"
)
foreach ($dll in $dllPaths) {
    if (Test-Path $dll) {
        Write-Host "✓ Found: $dll" -ForegroundColor Green
    }
}

Write-Host ""
Write-Host "--- 4. Current PATH ---" -ForegroundColor Yellow
$env:PATH -split ';' | Where-Object { $_ -match "rocm|cuda|amd|nvidia" } | ForEach-Object {
    Write-Host "  $_" -ForegroundColor Cyan
}

Write-Host ""
Write-Host "--- 5. llama-server Process ---" -ForegroundColor Yellow
$llamaProc = Get-Process -Name "llama-server" -ErrorAction SilentlyContinue
if ($llamaProc) {
    Write-Host "✓ llama-server running (PID: $($llamaProc.Id))" -ForegroundColor Green
    Write-Host "  Path: $($llamaProc.Path)" -ForegroundColor Cyan
} else {
    Write-Host "✗ llama-server not running" -ForegroundColor Red
}

Write-Host ""
Write-Host "=== DIAGNOSTIC COMPLETE ===" -ForegroundColor Cyan