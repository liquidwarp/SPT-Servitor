[CmdletBinding()]
param(
    [switch]$Test,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [switch]$Install,
    [string]$InstallPath,
    [switch]$PackageRelease
)
$ErrorActionPreference = 'Stop'

function Move-StagedFile([string]$Source, [string]$Destination) {
    # Windows PowerShell 5.1 lacks File.Move's overwrite overload.
    if ([IO.File]::Exists($Destination)) {
        # Pass a real null backup path. PowerShell converts $null to an empty string.
        [IO.File]::Replace($Source, $Destination, [System.Management.Automation.Language.NullString]::Value)
    } else {
        [IO.File]::Move($Source, $Destination)
    }
}

Push-Location $PSScriptRoot
try {
    if ($Install) {
        if (-not $PSBoundParameters.ContainsKey('InstallPath')) {
            $InstallPath = dotnet msbuild "$PSScriptRoot\Directory.Build.props" -getProperty:SPTPath
            if ($LASTEXITCODE -ne 0) { throw "Could not read SPTPath from MSBuild. $InstallPath" }
        }
        if (-not $InstallPath) { throw 'Pass -InstallPath or define SPTPath in SPT.5.0.local.props above the repository.' }
        if (!(Test-Path -LiteralPath $InstallPath -PathType Container)) {
            throw "Install directory does not exist: '$InstallPath'."
        }
        $installRoot = (Resolve-Path -LiteralPath $InstallPath).Path
    }
    dotnet build Servitor.slnx -c $Configuration '-p:ServitorLocalBuild=true'
    if ($LASTEXITCODE) { throw 'Servitor build failed.' }
    $appOutput = Join-Path $PSScriptRoot "App/bin/$Configuration/publish"
    dotnet publish App/Servitor.csproj -c $Configuration --no-build -o $appOutput '-p:ServitorLocalBuild=true'
    if ($LASTEXITCODE) { throw 'Servitor publish failed.' }
    $appExe = Join-Path $appOutput 'Servitor.exe'
    if ($Test) {
        dotnet test Tests/Servitor.Tests.csproj -c $Configuration --no-build --filter 'Category!=Desktop'
        if ($LASTEXITCODE) { throw 'Core suite failed.' }
        Write-Host 'WinUI desktop suite'
        dotnet test Tests/Servitor.Tests.csproj -c $Configuration --no-build --filter 'Category=Desktop' --environment "SERVITOR_APP=$appExe"
        if ($LASTEXITCODE) { throw 'WinUI desktop suite failed.' }
    }
    if ($PackageRelease) {
        $version = (Get-Item -LiteralPath $appExe).VersionInfo.ProductVersion.Split('+')[0]
        $releaseDir = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'releases')).FullName
        $archive = Join-Path $releaseDir "Servitor-$version.zip"
        $staging = Join-Path $releaseDir ('.Servitor-' + [guid]::NewGuid().ToString('N') + '.zip')
        try {
            Compress-Archive -LiteralPath $appExe -DestinationPath $staging
            Move-StagedFile $staging $archive
        } finally { [IO.File]::Delete($staging) }
        Write-Host "Packaged $archive"
    }
    if ($Install) {
        if (-not $PSBoundParameters.ContainsKey('InstallPath')) {
            $InstallPath = dotnet msbuild "$PSScriptRoot\Directory.Build.props" -getProperty:SPTPath
            if ($LASTEXITCODE -ne 0) { throw "Could not read SPTPath from MSBuild. $InstallPath" }
        }
        if (-not $InstallPath) { throw 'Pass -InstallPath or define SPTPath in SPT.5.0.local.props above the repository.' }
        $destination = Join-Path $installRoot 'Servitor.exe'
        $staging = Join-Path $installRoot ('.Servitor-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($appExe, $staging)
            Move-StagedFile $staging $destination
        } finally { [IO.File]::Delete($staging) }
        Write-Host "Installed $destination"
    }
} finally {
    Pop-Location
}
