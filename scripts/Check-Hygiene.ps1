[CmdletBinding()]
param(
    [string]$RepoRoot = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepoRoot)) {
    $RepoRoot = Split-Path -Parent $PSScriptRoot
}

function Get-ShannonEntropy {
    param([string]$InputText)

    if ([string]::IsNullOrEmpty($InputText)) {
        return 0.0
    }

    $frequencies = @{}
    foreach ($ch in $InputText.ToCharArray()) {
        if ($frequencies.ContainsKey($ch)) {
            $frequencies[$ch]++
        }
        else {
            $frequencies[$ch] = 1
        }
    }

    [double]$entropy = 0.0
    [double]$len = $InputText.Length
    foreach ($count in $frequencies.Values) {
        [double]$p = $count / $len
        $entropy -= $p * [Math]::Log($p, 2)
    }

    return $entropy
}

function Test-IsExcludedPath {
    param([string]$FullPath)
    return $FullPath -match '[\\/](bin|obj|\.git|\.vs|TestResults|packages|publish)[\\/]'
}

$secretPatterns = @(
    @{ Name = 'AWS Access Key ID'; Pattern = ('AKIA' + '[0-9A-Z]{16}') },
    @{ Name = 'Private Key Header'; Pattern = ('-----BEGIN ' + '[A-Z ]*PRIVATE KEY-----') },
    @{ Name = 'JWT Token'; Pattern = ('eyJ' + '[A-Za-z0-9\-_=]+\.[A-Za-z0-9\-_=]+\.?[A-Za-z0-9\-_.+/=]*') }
)

# Constructed dynamically so this hygiene script does not trigger literal static grep scans on itself.
$antiPatterns = @(
    @{ Name = 'WinForms Namespace'; Pattern = ('\b' + (('System', 'Windows', 'Forms') -join '\.') + '\b') },
    @{ Name = 'UseWindowsForms Property'; Pattern = ('\b' + (('Use', 'WindowsForms') -join '') + '\b') },
    @{ Name = 'WPF-UI Dependency'; Pattern = ('\b' + (('Wpf', 'Ui') -join '\.') + '\b') },
    @{ Name = 'NAudio Dependency'; Pattern = ('\b' + (('N', 'Audio') -join '') + '\b') },
    @{ Name = 'Dropped DuplicateDetector'; Pattern = ('\b' + (('Duplicate', 'Detector') -join '') + '\b') },
    @{ Name = 'Dropped FindSubtitlesOnline'; Pattern = ('\b' + (('FindSubtitles', 'Online') -join '') + '\b') },
    @{ Name = 'Dropped EnableAutoVolume'; Pattern = ('\b' + (('EnableAuto', 'Volume') -join '') + '\b') },
    @{ Name = 'Dropped AutoVolumeTarget'; Pattern = ('\b' + (('AutoVolume', 'Target') -join '') + '\b') },
    @{ Name = 'Forbidden WaveParser'; Pattern = ('\b' + (('Wave', 'Parser') -join '') + '\b') },
    @{ Name = 'Forbidden FFmpeg Clipping Gain'; Pattern = (('volume=', '1\.75') -join '') },
    @{ Name = 'Forbidden LargeV3Turbo Model'; Pattern = ('\b' + (('LargeV3', 'Turbo') -join '') + '\b') },
    @{ Name = 'Forbidden SRT Export Extension'; Pattern = ((('\.en', '\.srt') -join '') + '\b') },
    @{ Name = 'Forbidden ExportSrt Symbol'; Pattern = ('\b' + (('Export', 'Srt') -join '') + '\b') }
)

$violations = [System.Collections.Generic.List[string]]::new()

Write-Host '[HYGIENE] 1/3 Checking JSON contract schema...'
$schemaPath = Join-Path $RepoRoot 'contracts\structured-log-event.schema.json'
if (-not (Test-Path -LiteralPath $schemaPath)) {
    $violations.Add("Missing contract schema: $schemaPath")
}
else {
    try {
        $schema = Get-Content -LiteralPath $schemaPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $requiredFields = @('id', 'timestamp', 'source', 'level', 'message', 'traceability', 'evidence_references')
        foreach ($field in $requiredFields) {
            if ($schema.required -notcontains $field) {
                $violations.Add("Contract schema missing required field '$field': $schemaPath")
            }
        }
    }
    catch {
        $violations.Add("Invalid JSON in contract schema '$schemaPath': $($_.Exception.Message)")
    }
}

Write-Host '[HYGIENE] 2/3 Scanning repository for hardcoded secrets...'
$textExtensions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ext in @('.cs', '.csproj', '.xaml', '.props', '.targets', '.json', '.xml', '.sln', '.ps1', '.sh', '.md', '.txt', '.yml', '.yaml', '.config')) {
    [void]$textExtensions.Add($ext)
}

$allFiles = Get-ChildItem -LiteralPath $RepoRoot -Recurse -File | Where-Object {
    -not (Test-IsExcludedPath $_.FullName)
}

$scannedSecretsCount = 0
foreach ($file in $allFiles) {
    if (-not $textExtensions.Contains($file.Extension) -and $file.Name -ne 'pre-commit') {
        continue
    }

    $scannedSecretsCount++
    $content = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
    if ([string]::IsNullOrEmpty($content)) {
        continue
    }

    foreach ($sp in $secretPatterns) {
        if ([regex]::IsMatch($content, $sp.Pattern)) {
            $violations.Add("Secret pattern '$($sp.Name)' matched in $($file.FullName)")
        }
    }

    $assignmentMatches = [regex]::Matches(
        $content,
        '(?i)\b(?:api[_-]?key|client[_-]?secret|access[_-]?token|password|secret)\b\s*[:=]\s*["'']([^"''\r\n]{24,})["'']'
    )
    foreach ($m in $assignmentMatches) {
        $candidate = $m.Groups[1].Value.Trim()
        if ($candidate -match '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$') { continue }
        if ($candidate -match '^(http://|https://|file://)') { continue }
        $entropy = Get-ShannonEntropy $candidate
        if ($entropy -gt 4.5) {
            $violations.Add("High-entropy credential assignment (entropy=$([Math]::Round($entropy, 2))) in $($file.FullName)")
        }
    }
}

Write-Host '[HYGIENE] 3/3 Scanning source and project files for Lumen2 forbidden anti-patterns...'
$codeExtensions = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ext in @('.cs', '.csproj', '.xaml', '.props', '.targets', '.json', '.xml', '.sln', '.config')) {
    [void]$codeExtensions.Add($ext)
}

$scannedCodeCount = 0
foreach ($file in $allFiles) {
    if (-not $codeExtensions.Contains($file.Extension)) {
        continue
    }

    $scannedCodeCount++
    $content = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
    if ([string]::IsNullOrEmpty($content)) {
        continue
    }

    foreach ($ap in $antiPatterns) {
        if ([regex]::IsMatch($content, $ap.Pattern, [System.Text.RegularExpressions.RegexOptions]::IgnoreCase)) {
            $violations.Add("Forbidden anti-pattern '$($ap.Name)' matched in $($file.FullName)")
        }
    }
}

if ($violations.Count -gt 0) {
    Write-Host "[HYGIENE FAILED] Found $($violations.Count) violation(s):" -ForegroundColor Red
    foreach ($v in $violations) {
        Write-Host "  - $v" -ForegroundColor Red
    }
    exit 1
}

Write-Host "[HYGIENE PASSED] Contract valid; $scannedSecretsCount text file(s) and $scannedCodeCount code/project file(s) clean (0 violations)."
exit 0
