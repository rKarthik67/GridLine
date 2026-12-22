# Starts PreconicAI API 2.0 (MVC controllers) on http://localhost:5081, next to the first API on :5080.
# Same database and settings as the first API: when src\Preconic.Api2 has no
# appsettings.Development.private.json of its own, the one in api\src\Preconic.Api is used.
# Pass -Port 5080 to use it instead of the first API (stop that one first); the web app's dev proxy points at 5080.
param([int]$Port = 5081)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$own = 'src\Preconic.Api2\appsettings.Development.private.json'
$first = '..\api\src\Preconic.Api\appsettings.Development.private.json'
if (-not (Test-Path $own) -and -not (Test-Path $first)) {
    throw "Create $first (copy the .example.json next to it and fill in the password)."
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project src\Preconic.Api2\Preconic.Api2.csproj --no-launch-profile --urls "http://localhost:$Port"
