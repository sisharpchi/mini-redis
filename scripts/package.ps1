param([string]$Version = '0.1.0')

$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^[0-9]+[.][0-9]+[.][0-9]+$') {
    throw 'Use a version such as 0.1.0'
}

$repo = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repo 'artifacts'
$destination = Join-Path $artifacts "MiniRedis-$Version.zip"
if (Test-Path -LiteralPath $destination) {
    throw "Archive already exists at $destination"
}

$stage = [IO.Directory]::CreateTempSubdirectory('miniredis-package-').FullName
$relativeStage = [IO.Path]::GetRelativePath([IO.Path]::GetTempPath(), $stage)
if ($relativeStage -notmatch '^miniredis-package-[^/\\]+$') {
    throw "Unexpected staging directory $stage"
}
try {
    foreach ($component in @('Server', 'Cli')) {
        $project = Join-Path $repo "src/MiniRedis.$component"
        dotnet publish $project -c Release -p:UseAppHost=false "-p:Version=$Version" -o (Join-Path $stage $component.ToLowerInvariant())
        if ($LASTEXITCODE -ne 0) {
            throw "Publishing $component failed with exit code $LASTEXITCODE"
        }
    }

    Copy-Item -LiteralPath (Join-Path $repo 'LICENSE'), (Join-Path $repo 'CHANGELOG.md') -Destination $stage
    @'
Requires the .NET 10 runtime. Open two terminals in this directory.

Server with local persistence
  dotnet server/MiniRedis.Server.dll --data-dir ./data

Client
  dotnet cli/MiniRedis.Cli.dll PING

For supported server options
  dotnet server/MiniRedis.Server.dll --help
'@ | Set-Content -LiteralPath (Join-Path $stage 'RUN.txt') -Encoding utf8

    New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $destination
    Write-Output $destination
}
finally {
    [IO.Directory]::Delete($stage, $true)
}
