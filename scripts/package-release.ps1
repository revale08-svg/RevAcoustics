[CmdletBinding()] param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    [xml]$v = Get-Content "Version.Build.props"
    $ver = $v.Project.PropertyGroup.Version.Trim()
    $dist = Join-Path $root "dist"
    New-Item -ItemType Directory -Force -Path $dist | Out-Null
    dotnet build "RevAcoustics.csproj" -c Release --no-incremental -v minimal
    if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
    $stage = Join-Path $dist "_stage"
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Force -Path "$stage\assets\Audio" | Out-Null
    Copy-Item "bin\client\net48\RevAcoustics.dll" $stage -Force
    Copy-Item "PluginHub\RevAcoustics.xml" $stage -Force
    Copy-Item "README.md" $stage -Force
    Copy-Item "assets\Audio\*" "$stage\assets\Audio\" -Force
    $zip = Join-Path $dist "RevAcoustics-Pulsar-v$ver.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -CompressionLevel Optimal
    Remove-Item $stage -Recurse -Force
    Write-Host "Created: $zip" -ForegroundColor Green
}
finally { Pop-Location }
