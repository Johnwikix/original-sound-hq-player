param(
    [string]$TestServiceRoot = 'D:\code\TestService',
    [string]$ArtifactsPath
)

$ErrorActionPreference = 'Stop'
$phaseTwoScript = Join-Path (Resolve-Path -LiteralPath $TestServiceRoot).Path 'TestServices.ps1'
$phaseTwoProject = Join-Path $PSScriptRoot 'RemoteCatalogRegression.csproj'
$phaseTwoScratch = if (!$ArtifactsPath) { [IO.Directory]::CreateTempSubdirectory('osp-remote-live-artifacts-').FullName }
$phaseTwoOutput = if ($ArtifactsPath) { $ArtifactsPath } else { $phaseTwoScratch }
$phaseTwoEnvironment = @{}
try {
    pwsh -NoProfile -File $phaseTwoScript -Action Start
    if ($LASTEXITCODE -ne 0) { throw 'TestService start failed.' }
    foreach ($pair in @(@('Jellyfin','playback'), @('Jellyfin','admin'), @('Navidrome','playback'))) {
        $credentialPath = Join-Path $TestServiceRoot "$($pair[0])/$($pair[1])-credential.clixml"
        $credential = Import-Clixml -LiteralPath $credentialPath
        $prefix = "OSP_SYNC_$($pair[0].ToUpperInvariant())_$($pair[1].ToUpperInvariant())"
        foreach ($entry in @{ "${prefix}_USER" = $credential.UserName; "${prefix}_PASSWORD" = $credential.GetNetworkCredential().Password }.GetEnumerator()) {
            $phaseTwoEnvironment[$entry.Key] = [Environment]::GetEnvironmentVariable($entry.Key)
            [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
        }
    }
    dotnet run --project $phaseTwoProject --artifacts-path $phaseTwoOutput -- sync-live
    if ($LASTEXITCODE -ne 0) { throw 'Live remote sync regression failed.' }
}
finally {
    foreach ($entry in $phaseTwoEnvironment.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    try {
        pwsh -NoProfile -File $phaseTwoScript -Action Stop
        if ($LASTEXITCODE -ne 0) { throw 'TestService stop failed.' }
    }
    finally {
        if ($phaseTwoScratch -and (Resolve-Path -LiteralPath $phaseTwoScratch).Path -eq $phaseTwoScratch) {
            Remove-Item -LiteralPath $phaseTwoScratch -Recurse
        }
    }
}
