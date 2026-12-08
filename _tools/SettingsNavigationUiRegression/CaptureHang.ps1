#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateRange(1, 2147483647)][int] $TargetProcessId,
    [Parameter(Mandatory)][string] $LogDirectory,
    [ValidateRange(1, 3600)][int] $TimeoutSeconds = 300,
    [switch] $CaptureNow
)

$ErrorActionPreference = 'Stop'
$target = Get-Process -Id $TargetProcessId
if ($target.ProcessName -notin @('Sincerus', 'WinUIMusicPlayer', 'SettingsNavigationUiRegression', 'ManualLocationUiRegression')) {
    throw "PID $TargetProcessId is not a Sincerus or SelectorBar regression process."
}
$directory = (Resolve-Path -LiteralPath $LogDirectory).ProviderPath
Add-Type -TypeDefinition @"
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

public static class LayoutHangCapture
{
    [DllImport("dbghelp.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MiniDumpWriteDump(IntPtr process, int processId, IntPtr file, uint dumpType,
        IntPtr exception, IntPtr userStreams, IntPtr callback);

    public static void Write(IntPtr process, int processId, FileStream stream)
    {
        const uint MiniDumpWithThreadInfo = 0x1000;
        if (!MiniDumpWriteDump(process, processId, stream.SafeFileHandle.DangerousGetHandle(), MiniDumpWithThreadInfo,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
"@

if ($CaptureNow) {
    $stem = "Layout-$(Get-Date -Format yyyyMMdd-HHmmss-fff)-$TargetProcessId-manual-hang"
}
else {
    $timeout = [Diagnostics.Stopwatch]::StartNew()
    $report = $null
    while ($timeout.Elapsed.TotalSeconds -lt $TimeoutSeconds -and -not $target.HasExited) {
        $report = Get-ChildItem -LiteralPath $directory -File -Filter "Layout-*-$TargetProcessId-hang.log" |
            Where-Object LastWriteTime -ge $target.StartTime | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($report) { break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $report) { throw "No watchdog report arrived for PID $TargetProcessId." }
    $stem = $report.BaseName
}

$dumpPath = Join-Path $directory "$stem.dmp"
$temporary = Join-Path $directory "$stem-$([Guid]::NewGuid().ToString('N')).tmp"
try {
    $stream = [IO.File]::Open($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try { [LayoutHangCapture]::Write($target.Handle, $TargetProcessId, $stream) }
    finally { $stream.Dispose() }
    [IO.File]::Move($temporary, $dumpPath)
    Write-Output $dumpPath
}
finally {
    [IO.File]::Delete($temporary)
    $target.Dispose()
}
