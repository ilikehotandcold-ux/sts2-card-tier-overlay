# Tier predictor prototype: reads every card from the game, learns from data/tiers.json and writes
# out/tier-model/report.md (accuracy + predictions for unrated cards), predictions.csv, features.csv, model.json.
#   .\tools\tier-model.ps1                                  # finds the game via Steam / asks
#   .\tools\tier-model.ps1 -GameDir "C:\Games\Slay the Spire 2"
param([string]$GameDir)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent

if (-not $GameDir) { $GameDir = $env:STS2_GAME_DIR }
if (-not $GameDir) {
    foreach ($key in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam') {
        try {
            $steam = (Get-ItemProperty -Path $key -ErrorAction Stop)
            $steamRoot = if ($steam.SteamPath) { $steam.SteamPath } else { $steam.InstallPath }
            $c = Join-Path $steamRoot 'steamapps\common\Slay the Spire 2'
            if (Test-Path -LiteralPath (Join-Path $c 'SlayTheSpire2.exe')) { $GameDir = $c; break }
        } catch { }
    }
}
if (-not $GameDir) { $GameDir = (Read-Host 'Slay the Spire 2 folder (contains SlayTheSpire2.exe)').Trim('"') }

$project = Join-Path $root 'tools\TierModel'
dotnet build $project -c Release "-p:GameDir=$GameDir" -nologo -v q | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

Push-Location $root
try {
    dotnet (Join-Path $project 'bin\Release\net8.0\TierModel.dll') $GameDir --tiers 'data\tiers.json' --out 'out\tier-model'
    if ($LASTEXITCODE -ne 0) { throw 'TierModel failed' }
} finally { Pop-Location }
