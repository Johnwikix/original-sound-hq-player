param(
    [string]$ScratchRoot = $PSScriptRoot,
    [int]$TimeoutSeconds = 45,
    [int]$ScalePercent
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'

$parent = (Resolve-Path -LiteralPath $ScratchRoot).Path
$scratch = Join-Path $parent ('artifacts\cover-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch -Force | Out-Null
$previousTemp = $env:TEMP
$previousTmp = $env:TMP
$previousMode = $env:LIBRARY_COVER_CHECK
$previousScale = $env:LIBRARY_COVER_SCALE_PERCENT
$fixture = Join-Path $PSScriptRoot 'ManualLocationUiRegression.csproj'
$process = $null

try {
    # The Windows App SDK PRI tool moves files from TEMP to the build output.
    $env:TEMP = $scratch
    $env:TMP = $scratch
    dotnet build $fixture -c Release -p:Platform=x64 -p:LibraryCoverCheck=true --artifacts-path $scratch -p:UseSharedCompilation=false -v:q -clp:ErrorsOnly
    if ($LASTEXITCODE -ne 0) { throw 'Library cover fixture build failed' }

    $entry = Get-ChildItem -LiteralPath (Join-Path $scratch 'bin') -Filter ManualLocationUiRegression.exe -File -Recurse |
        Select-Object -First 1
    if (!$entry) { throw 'Library cover fixture executable missing' }

    $env:LIBRARY_COVER_CHECK = '1'
    $env:LIBRARY_COVER_SCALE_PERCENT = if ($ScalePercent) { [string]$ScalePercent } else { $null }
    $process = Start-Process -FilePath $entry.FullName -WorkingDirectory $entry.DirectoryName -WindowStyle Hidden -PassThru
    if (!$process.WaitForExit($TimeoutSeconds * 1000)) { throw 'Library cover fixture did not exit' }
    $resultPath = Join-Path $entry.DirectoryName 'artifacts/state.json'
    $result = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
    $result.Measurements | Format-Table Stage, CoverMs, Scale, Pixels
    if ($result.Status -ne 'PASS' -or $result.ForegroundViolations -ne 0 -or $process.ExitCode -ne 0) {
        $failure = Join-Path $entry.DirectoryName 'artifacts/error-ready.txt'
        if (Test-Path -LiteralPath $failure) { Get-Content -LiteralPath $failure }
        throw "Library cover regression failed. $($result.Status) Foreground violations $($result.ForegroundViolations)"
    }
    Write-Output "Library cover regression passed ($($result.Checks.Count) checks)."
}
finally {
    if ($process -and !$process.HasExited) {
        Stop-Process -Id $process.Id
        $process.WaitForExit(5000) | Out-Null
    }
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    $env:LIBRARY_COVER_CHECK = $previousMode
    $env:LIBRARY_COVER_SCALE_PERCENT = $previousScale
    $resolved = (Resolve-Path -LiteralPath $scratch).Path
    if ($resolved -eq [IO.Path]::GetFullPath($scratch)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
