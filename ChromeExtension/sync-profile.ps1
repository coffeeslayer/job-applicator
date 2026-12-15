param(
    [string]$PersonalMdPath = (Join-Path (Split-Path -Parent $PSScriptRoot) "personal.md"),
    [string]$OutputPath = (Join-Path $PSScriptRoot "default-profile.json")
)

if (-not (Test-Path -LiteralPath $PersonalMdPath)) {
    Write-Error "personal.md not found at: $PersonalMdPath"
    exit 1
}

$lines = Get-Content -LiteralPath $PersonalMdPath -Encoding UTF8
$entries = [ordered]@{}
$workHistory = @()
$inWorkHistory = $false

foreach ($rawLine in $lines) {
    $line = $rawLine.Trim()
    if ($line -match '^##\s+Detailed Work History') {
        $inWorkHistory = $true
        continue
    }
    if ($line -match '^##\s+') {
        $inWorkHistory = $false
        continue
    }
    if (-not $line.StartsWith('- ')) {
        continue
    }

    if ($inWorkHistory) {
        # Parse structured work history bullets:
        # - **Company** (Dates): Address `...` | Supervisor: `Name` (`Title`) | Phone: `...` | May We Contact: `Yes/No` | Reason for leaving: `...`
        $item = [ordered]@{}
        if ($line -match '^\-\s+\*\*(.+?)\*\*\s*\(([^)]+)\):\s*(.+)$') {
            $item.company = $Matches[1].Trim()
            $item.dates = $Matches[2].Trim()
            $rest = $Matches[3]
            if ($rest -match 'Address\s+`([^`]+)`') { $item.fullAddress = $Matches[1].Trim() }
            if ($rest -match 'Supervisor:\s*`([^`]+)`(?:\s*\(`([^`]+)`\))?') {
                $item.supervisorName = $Matches[1].Trim()
                if ($Matches[2]) { $item.supervisorTitle = $Matches[2].Trim() }
            }
            if ($rest -match 'Phone:\s*`([^`]+)`') { $item.phone = $Matches[1].Trim() }
            if ($rest -match 'May We Contact:\s*`([^`]+)`') { $item.mayContact = $Matches[1].Trim() }
            if ($rest -match 'Reason for leaving:\s*`([^`]+)`') { $item.reasonForLeaving = $Matches[1].Trim() }

            if ($item.fullAddress) {
                # Split "street, city, ST zip"
                if ($item.fullAddress -match '^(?<street>.+),\s*(?<city>[^,]+),\s*(?<state>[A-Z]{2})\s+(?<zip>\d{5}(?:-\d{4})?)$') {
                    $item.street = $Matches['street'].Trim()
                    $item.city = $Matches['city'].Trim()
                    $item.stateAbbr = $Matches['state'].Trim()
                    $item.zip = $Matches['zip'].Trim()
                }
            }
            $workHistory += $item
            continue
        }
        $inWorkHistory = $false
    }

    $body = $line.Substring(2)
    $colonIdx = $body.IndexOf(':')
    if ($colonIdx -le 0) {
        continue
    }
    $key = $body.Substring(0, $colonIdx).Trim()
    $val = $body.Substring($colonIdx + 1).Trim()
    if (-not [string]::IsNullOrWhiteSpace($key)) {
        $entries[$key] = $val
    }
}

$profile = [ordered]@{
    generatedAt = (Get-Date).ToString("o")
    sourceFile  = (Split-Path -Leaf $PersonalMdPath)
    entries     = $entries
    workHistory = $workHistory
}

$json = $profile | ConvertTo-Json -Depth 6
[System.IO.File]::WriteAllText($OutputPath, $json, [System.Text.UTF8Encoding]::new($false))
Write-Host "Synced $($entries.Count) profile entries and $($workHistory.Count) work history records to $OutputPath"
