#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Source', 'RepeatScan', 'Publish')]
    [string] $Check = 'All',
    [string] $CsWinRTSource,
    [string] $ScratchRoot,
    [switch] $DownloadCsWinRT,
    [switch] $Offline
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'Library migration checks require Windows x64 PowerShell and the .NET 11 x64 SDK.'
}
if ($DownloadCsWinRT -and ($CsWinRTSource -or $Offline)) { throw 'The download requires online mode and no local package source.' }

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$dotnet = (Get-Command dotnet -CommandType Application -TotalCount 1).Source
$caller = (Get-Location).ProviderPath
if (-not $ScratchRoot) { $ScratchRoot = Join-Path $repo 'artifacts' }
$artifactParent = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ScratchRoot, $caller)).FullName
$scratch = [IO.Directory]::CreateDirectory((Join-Path $artifactParent ("lm-" + [Guid]::NewGuid().ToString('N').Substring(0, 12)))).FullName
$build = Join-Path $scratch 'build'
$restore = @()
$buildOptions = @('-m:1', '-nr:false', '-p:UseSharedCompilation=false', '-v:minimal', '-clp:ErrorsOnly')
if ($Offline) { $restore += @('-p:NuGetAudit=false', '-p:RestoreIgnoreFailedSources=true') }
$previousNuGetScratch = $env:NUGET_SCRATCH
$previousTemp = $env:TEMP
$previousTmp = $env:TMP

function Invoke-DotNet {
    & $dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

function Get-RegressionProjects {
    $projectFiles = & git -C $repo ls-files --cached --others --exclude-standard -- '*.csproj'
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate the migration regression projects.' }

    foreach ($relative in $projectFiles | Sort-Object -Unique) {
        $path = Join-Path $repo $relative
        if (-not (Test-Path -LiteralPath $path)) { continue }
        [xml] $project = Get-Content -LiteralPath $path -Raw
        $includes = @($project.SelectNodes("//Compile[@Include]") | ForEach-Object {
            $_.GetAttribute('Include').Replace('\', '/') -split ';' | ForEach-Object { $_.Trim() }
        } | Where-Object { $_ -match '(^|/)Services/LibraryDatabaseMigration[^/]*\.cs$' })
        if ($includes.Count -eq 0) { continue }
        if ($includes.Count -ne 1 -or $includes[0] -notmatch '/LibraryDatabaseMigration\*\.cs$') {
            throw "$relative must include Services/LibraryDatabaseMigration*.cs so future partials also compile."
        }
        $path
    }
}

function Build-Regression([string] $project, [string[]] $properties = @()) {
    Write-Host "Build $([IO.Path]::GetFileNameWithoutExtension($project))"
    Invoke-DotNet build $project -c Release '-p:Platform=x64' --artifacts-path $build @buildOptions @restore @properties
}

function Run-Regression([string] $project, [string[]] $arguments, [string] $recordPrefix) {
    Write-Host "Run $([IO.Path]::GetFileNameWithoutExtension($project)) $($arguments -join ' ')"
    $runArgs = @('run', '--project', $project, '-c', 'Release', '-p:Platform=x64',
        '--artifacts-path', $build, '--no-build', '--no-restore', '--') + $arguments
    if (-not $recordPrefix) {
        Invoke-DotNet @runArgs
        return
    }

    $records = @(Invoke-DotNet @runArgs | ForEach-Object {
        Write-Host $_
        if ($_.StartsWith($recordPrefix, [StringComparison]::Ordinal)) { $_.Substring($recordPrefix.Length) }
    })
    if ($records.Count -ne 1 -or ($records[0] | ConvertFrom-Json).SchemaVersion -ne 1) {
        throw "Expected one version 1 report with prefix $recordPrefix."
    }
}

function Run-PublishedMigration {
    $publish = Join-Path $scratch 'published'
    $packages = Join-Path $scratch 'packages'
    Write-Host "Publish a fresh Release/x64 build to $publish"
    Invoke-DotNet publish (Join-Path $repo 'WinUIMusicPlayer.csproj') -c Release -r win-x64 '-p:Platform=x64' `
        '-p:PublishTrimmed=true' '-p:PublishReadyToRun=true' '-p:AppxSymbolPackageEnabled=false' `
        '-p:GenerateTemporaryStoreCertificate=false' "-p:AppxPackageDir=$packages/" `
        --artifacts-path $build -o $publish @buildOptions @restore

    $application = Join-Path $publish 'Sincerus.dll'
    $fingerprint = Get-FileHash -LiteralPath $application -Algorithm SHA256
    Write-Host "Published DLL $($fingerprint.Path) (SHA256 $($fingerprint.Hash))"
    $stream = [IO.File]::OpenRead($application)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            if ($pe.PEHeaders.CorHeader.ManagedNativeHeaderDirectory.Size -eq 0) {
                throw 'Expected a ReadyToRun image for the published product.'
            }
        }
        finally { $pe.Dispose() }
    }
    finally { $stream.Dispose() }
    $songVersion = Join-Path $repo '_tools/SongVersionRegression/SongVersionRegression.csproj'
    if ($Check -eq 'Publish') { Build-Regression $songVersion }
    Run-Regression $songVersion @('--verify-publish', $application)

    $sdk = (& $dotnet --version | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the .NET SDK version.' }
    $compiler = Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $probe = Join-Path $publish 'PublishedLibraryMigration.dll'
    $compilerArgs = @('/nologo', '/noconfig', '/nostdlib+', '/nullable:enable', '/target:exe', "/out:$probe")
    # Compile the independent probe against the publish's own dependencies.
    foreach ($binary in Get-ChildItem -LiteralPath $publish -File -Filter '*.dll') {
        if ($binary.Name -notmatch '^(System.*|SQLite-net)\.dll$') { continue }
        try { [void][Reflection.AssemblyName]::GetAssemblyName($binary.FullName) }
        catch [BadImageFormatException] { continue }
        $compilerArgs += "/reference:$($binary.FullName)"
    }
    $compilerArgs += Join-Path $PSScriptRoot 'PublishedLibraryMigration.cs'
    Invoke-DotNet $compiler @compilerArgs

    $migrationSource = Get-Content -LiteralPath (Join-Path $repo 'Services/LibraryDatabaseMigration.cs') -Raw
    if ($migrationSource -notmatch '(?m)^\s*internal\s+const\s+int\s+CurrentVersion\s*=\s*(\d+)\s*;') { throw 'Could not read the production database generation.' }
    $generation = $Matches[1]
    Invoke-DotNet exec --runtimeconfig (Join-Path $publish 'Sincerus.runtimeconfig.json') `
        --depsfile (Join-Path $publish 'Sincerus.deps.json') $probe (Join-Path $scratch 'fixture') $generation
}

Push-Location -LiteralPath $scratch
try {
    $env:NUGET_SCRATCH = (Join-Path $scratch 'nuget-scratch')
    $env:TEMP = [IO.Directory]::CreateDirectory((Join-Path $scratch 'temp')).FullName
    $env:TMP = $env:TEMP
    if ($DownloadCsWinRT -and $Check -ne 'RepeatScan') {
        $CsWinRTSource = [IO.Directory]::CreateDirectory((Join-Path $scratch 'nuget')).FullName
        $fileName = 'Microsoft.Windows.CsWinRT.2.3.2-prerelease.261026.1-nogcpressure.nupkg'
        $asset = Join-Path $CsWinRTSource $fileName
        Invoke-WebRequest -Uri "https://github.com/Johnwikix/CsWinRT/releases/download/2.3.2-prerelease.261026.1/$fileName" -OutFile $asset -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash -ne '94C0F8B16224D2964B243630DE00221B70ABF38F570AAB687AB58C4EEF950B05') {
            throw "SHA256 mismatch for $fileName."
        }
    }
    if ($CsWinRTSource) {
        # A relative source is relative to the caller, as for ordinary PowerShell arguments.
        $source = [IO.Path]::GetFullPath($CsWinRTSource, $caller)
        $restore += "-p:RestoreAdditionalProjectSources=$((Resolve-Path -LiteralPath $source).ProviderPath)"
    }

    if ($Check -in 'All', 'Source') {
        $projects = @(Get-RegressionProjects)
        if ($projects.Count -eq 0) { throw 'No migration regression projects discovered.' }
        # FolderScanRegression seeks these checked-in native test inputs relative to its isolated working directory.
        $native = [IO.Directory]::CreateDirectory((Join-Path $scratch 'Libraries/FFmpeg/x64')).FullName
        Get-ChildItem -LiteralPath (Join-Path $repo 'Libraries/FFmpeg/x64') -File -Filter '*.dll' |
            Copy-Item -Destination $native
        $fixtures = [IO.Directory]::CreateDirectory((Join-Path $scratch '_tools')).FullName
        Copy-Item -LiteralPath (Join-Path $repo '_tools/test_tone.wav') -Destination $fixtures
        foreach ($project in $projects) {
            switch ([IO.Path]::GetFileNameWithoutExtension($project)) {
                'WebDavSaveUiRegression' {
                    # This mode compiles the linked migration sources. Running it needs a desktop and credential vault.
                    Build-Regression $project @('-p:LiveCatalogService=true')
                }
                'FeiNiuSyncRegression' {
                    Build-Regression $project
                    Run-Regression $project @($scratch)
                    Run-Regression $project @('--favorite-m3u8', $scratch)
                }
                default {
                    Build-Regression $project
                    Run-Regression $project
                }
            }
        }
    }

    if ($Check -in 'All', 'RepeatScan') {
        $folderScan = Join-Path $repo '_tools/FolderScanRegression/FolderScanRegression.csproj'
        $catalog = Join-Path $repo '_tools/RemoteCatalogRegression/RemoteCatalogRegression.csproj'
        if ($Check -eq 'RepeatScan') {
            Build-Regression $folderScan
            Build-Regression $catalog
        }
        Run-Regression $folderScan @('--library-storage-gate') 'LIBRARY_STORAGE_GATE_JSON '
        Run-Regression $catalog @('catalog-storage-gate') 'REMOTE_CATALOG_STORAGE_GATE_JSON '
    }

    if ($Check -in 'All', 'Publish') { Run-PublishedMigration }
}
finally {
    $env:NUGET_SCRATCH = $previousNuGetScratch
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolved -ne $scratch -or [IO.Path]::GetDirectoryName($resolved) -ne $artifactParent -or
        (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe migration scratch directory $resolved."
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
