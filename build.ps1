[CmdletBinding()]
param(
    [switch]$Test,
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [switch]$Install,
    [string]$InstallPath = 'D:\SPT\5.0 BE 48982-0208cf7-20261203'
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
    if ($Install -or $Test) {
        $appOutput = dotnet msbuild App/Servitor.csproj "-p:Configuration=$Configuration" '-getProperty:TargetDir'
        if ($LASTEXITCODE) { throw 'Could not resolve the Servitor build output.' }
        $appExe = Join-Path $appOutput 'Servitor.exe'
    }
    if ($Test) {
        $env:SERVITOR_APP = $appExe
        dotnet test Tests/Servitor.Tests.csproj -c $Configuration --no-build --filter 'Category!=Desktop'
        if ($LASTEXITCODE) { throw 'Core suite failed.' }
        Write-Host 'WinUI desktop suite'
        dotnet test Tests/Servitor.Tests.csproj -c $Configuration --no-build --filter 'Category=Desktop'
        if ($LASTEXITCODE) { throw 'WinUI desktop suite failed.' }
    }
    if ($Install) {
        $destination = Join-Path $installRoot 'Servitor.exe'
        $staging = Join-Path $installRoot ('.Servitor-' + [guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::Copy($appExe, $staging)
            Get-ChildItem -LiteralPath $appOutput -Force | Where-Object Name -ne 'Servitor.exe' | ForEach-Object {
                Copy-Item -LiteralPath $_.FullName -Destination $installRoot -Recurse -Force
            }
            [IO.File]::Move($staging, $destination, $true)
        } finally { [IO.File]::Delete($staging) }
        Write-Host "Installed $destination"
    }
} finally {
    Remove-Item Env:SERVITOR_APP -ErrorAction SilentlyContinue
    Pop-Location
}
