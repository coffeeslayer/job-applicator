param(
    [switch]$Restart
)

$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$runners = @(
    @{ Name = "Dice";           Proc = "DiceJobSearch";           Proj = "Dice\DiceJobSearch.csproj" },
    # @{ Name = "Greenhouse";     Proc = "GreenhouseJobSearch";     Proj = "Greenhouse\GreenhouseJobSearch.csproj" },
    @{ Name = "LinkedIn";       Proc = "LinkedInJobSearch";       Proj = "LinkedIn\LinkedInJobSearch.csproj" },
    # @{ Name = "WorkAtAStartup"; Proc = "WorkAtAStartupJobSearch"; Proj = "WorkAtAStartup\WorkAtAStartupJobSearch.csproj" },
    @{ Name = "RemoteSource";   Proc = "RemoteSourceJobSearch";   Proj = "RemoteSource\RemoteSourceJobSearch.csproj" },
    # @{ Name = "ZipRecruiter";   Proc = "ZipRecruiterJobSearch";   Proj = "ZipRecruiter\ZipRecruiterJobSearch.csproj" },
    # @{ Name = "Workday";        Proc = "WorkdayJobSearch";        Proj = "Workday\WorkdayJobSearch.csproj" },
    # @{ Name = "Icims";          Proc = "IcimsJobSearch";          Proj = "Icims\IcimsJobSearch.csproj" }
)

if ($Restart) {
    foreach ($r in $runners) {
        $existing = Get-Process -Name $r.Proc -ErrorAction SilentlyContinue
        if ($existing) {
            Write-Host "Stopping existing $($r.Name) runner (PID: $(($existing.Id) -join ', '))..." -ForegroundColor Yellow
            $existing | Stop-Process -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Sleep -Milliseconds 800
}

$toLaunch = @()
foreach ($r in $runners) {
    $running = Get-Process -Name $r.Proc -ErrorAction SilentlyContinue
    if ($running) {
        Write-Host "Skipping $($r.Name): already running (PID: $(($running.Id) -join ', ')). Re-run with -Restart to rebuild & restart it." -ForegroundColor Yellow
        continue
    }

    Write-Host "Building $($r.Name)..." -ForegroundColor Cyan
    & dotnet build (Join-Path $repo $r.Proj) -v minimal
    if ($LASTEXITCODE -ne 0) {
        Write-Host "Build failed for $($r.Name); skipping launch." -ForegroundColor Red
        continue
    }
    $toLaunch += $r
}

foreach ($r in $toLaunch) {
    Write-Host "Launching $($r.Name)..." -ForegroundColor Green
    $cmd = "`$Host.UI.RawUI.WindowTitle = '$($r.Name) Runner'; dotnet run --no-build --project '$($r.Proj)'"
    Start-Process -FilePath "powershell.exe" -ArgumentList @("-NoExit", "-Command", $cmd) -WorkingDirectory $repo -WindowStyle Normal
    Start-Sleep -Milliseconds 400
}
