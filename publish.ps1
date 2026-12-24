# Publish script for Sharptillery
$ErrorActionPreference = "Stop"

# The NuGet key lives outside the repo folder, so it can never be committed or packed:
# first the NUGET_API_KEY environment variable, else a key file under the user profile.
$keyFile = Join-Path $HOME ".config\sharptillery\nuget.key"
$apiKey = [Environment]::GetEnvironmentVariable('NUGET_API_KEY')
if (-not $apiKey -and (Test-Path -LiteralPath $keyFile -PathType Leaf)) {
    $apiKey = [IO.File]::ReadAllText($keyFile).Trim()
}

if (-not $apiKey) {
    Write-Error "Error: no NuGet API key found. Set the NUGET_API_KEY environment variable, or put the key on one line in $keyFile"
    exit 1
}

# Extract version from csproj
$csproj = "src\SharpArtillery\SharpArtillery.csproj"
$versionMatch = Select-String -Path $csproj -Pattern '<Version>(.+)</Version>'
if (-not $versionMatch) {
    Write-Error "Error: Could not extract version from $csproj"
    exit 1
}
$version = $versionMatch.Matches.Groups[1].Value
Write-Host "Building version $version..." -ForegroundColor Cyan

# Pack
dotnet pack -c Release $csproj
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# Push
$nupkg = "src\SharpArtillery\nupkg\nyviken-sharptillery.$version.nupkg"
Write-Host "Pushing $nupkg..." -ForegroundColor Cyan
dotnet nuget push $nupkg --api-key $apiKey --source https://api.nuget.org/v3/index.json

if ($LASTEXITCODE -eq 0) {
    Write-Host "Successfully published version $version!" -ForegroundColor Green
} else {
    exit $LASTEXITCODE
}
