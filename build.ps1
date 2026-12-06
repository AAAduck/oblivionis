[CmdletBinding()]
param([switch]$SyncDesktop)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try {
    $outputDir = Join-Path $PSScriptRoot 'publish/framework-dependent'
    $project = Join-Path $PSScriptRoot 'Oblivionis.csproj'
    & dotnet publish $project -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o $outputDir
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $exe = Join-Path $outputDir 'Oblivionis.exe'
    Copy-Item -LiteralPath $exe -Destination (Join-Path $PSScriptRoot 'Oblivionis.exe') -Force
    if ($SyncDesktop) {
        $desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
        if (-not $desktop -or -not (Test-Path -LiteralPath $desktop -PathType Container)) { throw 'Windows Desktop directory not found.' }
        Copy-Item -LiteralPath $exe -Destination (Join-Path $desktop 'Oblivionis.exe') -Force
    }
    Write-Host "Published: $exe"
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
