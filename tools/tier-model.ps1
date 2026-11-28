# Tier predictor: reads every card from the game, learns from data/tiers.json and writes
#   data/tier-model.json       the model the mod uses for estimated tiers (commit it to publish it)
#   out/tier-model/report.md   accuracy and predictions for unrated cards, plus predictions.csv and features.csv
#   .\tools\tier-model.ps1                                  # finds the game via Steam / asks
#   .\tools\tier-model.ps1 -GameDir "C:\Games\Slay the Spire 2"
#   -NoPrompt: fail instead of asking for the game folder (used by publish-tiers.ps1)
param([string]$GameDir, [switch]$NoPrompt)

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
if (-not $GameDir) {
    if ($NoPrompt) { throw 'Game folder not found. Pass -GameDir or set STS2_GAME_DIR.' }
    $GameDir = (Read-Host 'Slay the Spire 2 folder (contains SlayTheSpire2.exe)').Trim('"')
}

$project = Join-Path $root 'tools\TierModel'
dotnet build $project -c Release "-p:GameDir=$GameDir" -nologo -v q | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

Push-Location $root
try {
    dotnet (Join-Path $project 'bin\Release\net8.0\TierModel.dll') $GameDir --tiers 'data\tiers.json' --out 'out\tier-model' --model 'data\tier-model.json'
    if ($LASTEXITCODE -ne 0) { throw 'TierModel failed' }
} finally { Pop-Location }
