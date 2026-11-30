$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

Write-Host "Publishing ResMonitor (framework-dependent, single file)..."
dotnet publish -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=none -p:DebugSymbols=false `
    -o dist

# A personal config.private.json (git-ignored) takes precedence over the sample config.json.
$config = if (Test-Path "config.private.json") { "config.private.json" } else { "config.json" }
Copy-Item -Path $config -Destination "dist\config.json" -Force

Write-Host ""
Write-Host "Done -> dist\ResMonitor.exe"
Write-Host "Requires the .NET 10 Desktop Runtime on the target machine."
