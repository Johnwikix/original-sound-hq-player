param(
    [switch]$SkipBuild,
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$RunName = 'navigation',
    [switch]$Scroll
)

$ErrorActionPreference = 'Stop'
if (-not $SkipBuild) {
    dotnet build "$PSScriptRoot/ManualLocationUiRegression.csproj" -c Release -p:LibraryCoverCheck=true -v:q -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) { throw 'Cache fixture build failed' }
}

$before = $env:FRAME_CACHE_MEMORY
$beforeScroll = $env:LIBRARY_SCROLL_MEMORY
$beforeCover = $env:LIBRARY_COVER_CHECK
$process = $null
try {
    $env:FRAME_CACHE_MEMORY = '1'
    $env:LIBRARY_SCROLL_MEMORY = if ($Scroll) { '1' } else { $null }
    $env:LIBRARY_COVER_CHECK = $null
    $dir = Join-Path $PSScriptRoot 'bin/Release/net11.0-windows10.0.26100.0/win-x64'
    $exe = Join-Path $dir 'ManualLocationUiRegression.exe'
    $process = Start-Process -FilePath $exe -WorkingDirectory $dir -WindowStyle Hidden -PassThru
    $stateFile = Join-Path $dir 'artifacts/state.json'
    while (-not $process.WaitForExit(500)) {
        if ((Get-Date) -gt $process.StartTime.AddMinutes(4)) { throw 'Cache fixture timeout' }
        if ((Test-Path -LiteralPath $stateFile) -and
            (Get-Item -LiteralPath $stateFile).LastWriteTime -ge $process.StartTime -and
            (Get-Content -LiteralPath $stateFile -Raw) -match '"Status": "FAIL:') {
            throw (Get-Content -LiteralPath (Join-Path $dir 'artifacts/error-ready.txt') -Raw)
        }
    }
    if ($process.ExitCode -ne 0) { throw "Cache fixture exit $($process.ExitCode)" }

    $state = Get-Content -LiteralPath $stateFile -Raw | ConvertFrom-Json
    $log = Join-Path $dir 'artifacts/memory.jsonl'
    $samples = @(Get-Content -LiteralPath $log | ForEach-Object { $_ | ConvertFrom-Json })
    $rounds = if ($Scroll) { 12 } else { 5 }
    if ($state.Status -ne 'PASS' -or $state.ForegroundViolations -ne 0 -or
        $samples.Count -ne $rounds -or $samples[-1].Created -ne 5 * $rounds) {
        throw "Navigation regression failed. $($state.Status) Samples $($samples.Count)"
    }

    # Keep the summary path for existing callers. Natural collection timing can vary.
    $output = Join-Path (Resolve-Path (Join-Path $PSScriptRoot '../..')) "artifacts/frame-cache/$RunName"
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    Copy-Item -LiteralPath $log -Destination (Join-Path $output 'memory.jsonl') -Force
    $summary = $samples[-1] | ConvertTo-Json -Depth 4
    Set-Content -LiteralPath (Join-Path $output 'memory.json') -Value $summary -Encoding utf8
    $summary
}
finally {
    if ($process -and !$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $env:FRAME_CACHE_MEMORY = $before
    $env:LIBRARY_SCROLL_MEMORY = $beforeScroll
    $env:LIBRARY_COVER_CHECK = $beforeCover
}
