$repo = Split-Path -Parent $MyInvocation.MyCommand.Path
$runners = @(
    @{ Name = "Dice";       Proj = "Dice\DiceJobSearch.csproj" },
    @{ Name = "Greenhouse"; Proj = "Greenhouse\GreenhouseJobSearch.csproj" },
    @{ Name = "Glassdoor";  Proj = "Glassdoor\GlassdoorJobSearch.csproj" },
    @{ Name = "LinkedIn";   Proj = "LinkedIn\LinkedInJobSearch.csproj" }
)

foreach ($r in $runners) {
    $cmd = "`$Host.UI.RawUI.WindowTitle = '$($r.Name) Runner'; dotnet run --no-build --project '$($r.Proj)'"
    Start-Process -FilePath "powershell.exe" -ArgumentList @("-NoExit", "-Command", $cmd) -WorkingDirectory $repo -WindowStyle Normal
}
