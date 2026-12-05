# Carries matchmaking.matchUrl, label and related fields from an earlier install's
# cardserver.json when this build still has the starter (empty) match address.
# Never prints addresses or secrets. Called by copy-data-from-previous.cmd.
param(
  [Parameter(Mandatory = $true)][string]$Here,
  [Parameter(Mandatory = $true)][string]$Old
)

Set-StrictMode -Version 1
$ErrorActionPreference = 'Stop'

function Read-JsonFile([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { return $null }
  $raw = Get-Content -Raw -LiteralPath $path
  # Starter cardserver.json has // comments (not valid in Windows PowerShell 5.1).
  $stripped = ($raw -split "`r?`n" | ForEach-Object { $_ -replace '\s+//.*$', '' }) -join "`n"
  try { return $stripped | ConvertFrom-Json } catch { return $null }
}

function Get-MatchUrl($cfg) {
  if (-not $cfg) { return "" }
  $mm = $cfg.matchmaking
  if (-not $mm) { $mm = $cfg.Matchmaking }
  if (-not $mm) { return "" }
  $u = $mm.matchUrl
  if (-not $u) { $u = $mm.MatchUrl }
  if ($null -eq $u) { return "" }
  return [string]$u
}

function Get-Label($cfg) {
  if (-not $cfg) { return "" }
  $mm = $cfg.matchmaking
  if (-not $mm) { $mm = $cfg.Matchmaking }
  if (-not $mm) { return "" }
  $l = $mm.label
  if (-not $l) { $l = $mm.Label }
  if ($null -eq $l) { return "" }
  return ([string]$l).Trim()
}

$dest = Join-Path $Here "cardserver.json"
$src = Join-Path $Old "cardserver.json"

if (-not (Test-Path -LiteralPath $src)) {
  Write-Output "Earlier build has no cardserver.json; matchmaking was not changed."
  exit 0
}

if (-not (Test-Path -LiteralPath $dest)) {
  Copy-Item -LiteralPath $src -Destination $dest
  Write-Output "Copied cardserver.json from the earlier build (this build did not have one)."
  exit 0
}

$destObj = Read-JsonFile $dest
$srcObj = Read-JsonFile $src
if (-not $destObj) { Write-Output "This build's cardserver.json could not be read; matchmaking was not changed."; exit 0 }
if (-not $srcObj) { Write-Output "Earlier build's cardserver.json could not be read; matchmaking was not changed."; exit 0 }

$destUrl = Get-MatchUrl $destObj
$srcUrl = Get-MatchUrl $srcObj
if (-not [string]::IsNullOrWhiteSpace($destUrl)) {
  Write-Output "This build already has a matchmaking address; left cardserver.json as it is."
  exit 0
}
if ([string]::IsNullOrWhiteSpace($srcUrl)) {
  Write-Output "Earlier build also has no matchmaking address; left cardserver.json as it is."
  exit 0
}

# Copy matchmaking properties from the earlier file; never copy a secret value.
$srcMm = $srcObj.matchmaking; if (-not $srcMm) { $srcMm = $srcObj.Matchmaking }
$destMm = $destObj.matchmaking; if (-not $destMm) { $destMm = $destObj.Matchmaking }
if (-not $destMm) { $destMm = New-Object PSObject; $destObj | Add-Member -NotePropertyName matchmaking -NotePropertyValue $destMm -Force }
$skip = @('tagSecret','secret','tagSecretValue')
$srcMm.PSObject.Properties | ForEach-Object {
  if ($skip -contains $_.Name) { return }
  $destMm | Add-Member -NotePropertyName $_.Name -NotePropertyValue $_.Value -Force
}
$destObj.matchmaking = $destMm

$bak = $dest + ".bak-copy-" + (Get-Date -Format "yyyyMMdd-HHmmss")
Copy-Item -LiteralPath $dest -Destination $bak
# ConvertTo-Json depth enough for listen.extraGame etc.
($destObj | ConvertTo-Json -Depth 12) | Set-Content -LiteralPath $dest -Encoding UTF8

$label = Get-Label $srcObj
if ([string]::IsNullOrWhiteSpace($label)) {
  Write-Output "Carried over the matchmaking server from the earlier build. This build's cardserver.json had no match address set."
} else {
  Write-Output "Carried over the matchmaking server ($label) from the earlier build. This build's cardserver.json had no match address set."
}
