[CmdletBinding()]
param(
    [switch]$Test,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [switch]$Install,
    [string]$InstallPath = 'D:\SPT\5.0 BE 48982-0208cf7-20261203',
    [switch]$PackageRelease
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if ($Install) {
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
            [IO.File]::Move($staging, $archive, $true)
        } finally { [IO.File]::Delete($staging) }
        Write-Host "Packaged $archive"
    }
    if ($Install) {
        $destination = Join-Path $installRoot 'Servitor.exe'
        $staging = Join-Path $installRoot ('.Servitor-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($appExe, $staging)
            [IO.File]::Move($staging, $destination, $true)
        } finally { [IO.File]::Delete($staging) }
        Write-Host "Installed $destination"
    }
} finally {
    Pop-Location
}
