$ErrorActionPreference = 'Stop'
$overlayProject = Join-Path $PSScriptRoot 'PenAnnotationOverlay.csproj'
& dotnet run --project $overlayProject
exit $LASTEXITCODE