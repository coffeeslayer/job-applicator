$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repoRoot "ResumeTailorBridge\ResumeTailorBridge.csproj"
Write-Host "Starting Job Applicator Resume Tailor Bridge (http://127.0.0.1:17420)..." -ForegroundColor Cyan
dotnet run --project $proj
