param(
    [Parameter(Mandatory)][string]$RegressionPath,
    [Parameter(Mandatory)][string]$AudioPlayerPath,
    [Parameter(Mandatory)][string]$Workspace,
    [ValidateSet('webdav', 'jellyfin', 'navidrome', 'feiniu', 'jellyfin-navidrome')]
    [string[]]$Providers = @('webdav', 'jellyfin', 'navidrome', 'feiniu', 'jellyfin-navidrome'),
    [string]$TestServiceRoot = 'D:\code\TestService',
    [string]$WebDavUrl = 'http://127.0.0.1:28746/'
)

$ErrorActionPreference = 'Stop'
$runner = (Resolve-Path -LiteralPath $RegressionPath).Path
$player = (Resolve-Path -LiteralPath $AudioPlayerPath).Path
$variables = 'MIXED_SOURCE_URL', 'MIXED_SOURCE_USER', 'MIXED_SOURCE_PASSWORD',
    'MIXED_SECOND_URL', 'MIXED_SECOND_USER', 'MIXED_SECOND_PASSWORD'
$savedEnvironment = @{}
foreach ($name in $variables) { $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name) }
$failures = [System.Collections.Generic.List[string]]::new()

function Use-TestService([string]$provider, [string]$prefix) {
    $url = if ($provider -eq 'jellyfin') { 'http://127.0.0.1:8096/' } else { 'http://127.0.0.1:4533/' }
    $credential = Import-Clixml -LiteralPath (Join-Path $TestServiceRoot "$provider/playback-credential.clixml")
    [Environment]::SetEnvironmentVariable($prefix + 'URL', $url)
    [Environment]::SetEnvironmentVariable($prefix + 'USER', $credential.UserName)
    [Environment]::SetEnvironmentVariable($prefix + 'PASSWORD', $credential.GetNetworkCredential().Password)
}

try {
    foreach ($provider in $Providers) {
        foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $null) }
        switch ($provider) {
            'webdav' { $env:MIXED_SOURCE_URL = $WebDavUrl }
            { $_ -in 'jellyfin', 'navidrome' } { Use-TestService $_ 'MIXED_SOURCE_' }
            'jellyfin-navidrome' {
                Use-TestService 'jellyfin' 'MIXED_SOURCE_'
                Use-TestService 'navidrome' 'MIXED_SECOND_'
            }
        }
        dotnet $runner mixed $provider $player (Join-Path $Workspace $provider)
        if ($LASTEXITCODE -ne 0) { $failures.Add($provider) }
    }
}
finally {
    foreach ($name in $variables) { [Environment]::SetEnvironmentVariable($name, $savedEnvironment[$name]) }
}

if ($failures.Count) { throw ('Playback checks failed for ' + ($failures -join ', ')) }
