[CmdletBinding()]
param(
    [string]$OutputDir = '',
    [switch]$SelfContained,
    [switch]$CreateDesktopShortcut
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot 'publish\win-x64'
}

$modeLabel = if ($SelfContained) { 'self-contained' } else { 'framework-dependent' }
$projectPath = Join-Path $repoRoot 'src\Lumen2.App\Lumen2.App.csproj'
Write-Host "[PUBLISH] Publishing Lumen2 ($modeLabel win-x64) -> $OutputDir"

$publishArgs = @(
    'publish',
    $projectPath,
    '-c', 'Release',
    '-r', 'win-x64',
    '-o', $OutputDir,
    '/p:PublishSingleFile=false'
)
if ($SelfContained) {
    $publishArgs += '--self-contained'
    $publishArgs += 'true'
}
else {
    $publishArgs += '--no-self-contained'
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$exePath = Join-Path $OutputDir 'Lumen2.App.exe'
if (-not (Test-Path -LiteralPath $exePath)) {
    throw "Expected published executable not found: $exePath"
}

if ($CreateDesktopShortcut) {
    $desktop = [Environment]::GetFolderPath('Desktop')
    $shortcutPath = Join-Path $desktop 'Lumen2.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $exePath
    $shortcut.WorkingDirectory = $OutputDir
    $shortcut.IconLocation = "$exePath,0"
    $shortcut.Description = 'Lumen2 Media Player'
    $shortcut.Save()
    Write-Host "[PUBLISH] Desktop shortcut created: $shortcutPath"
}

Write-Host "[PUBLISH PASSED] Ready: $exePath"
