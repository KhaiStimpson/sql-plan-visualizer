<#
.SYNOPSIS
    The Gauge check (Sagaro app standard §12). Exits non-zero if any rule fails.

.DESCRIPTION
    1. Drift: the vendored kit files in docs/design/gauge match the commit in GAUGE_COMMIT, and
       the generated Themes files match a fresh run of tools/gauge/generate_tokens.py.
    2. Contrast: the kit's check-contrast.py against the vendored tokens.json.
    3. Literal colours: no hex, named colour or literal ARGB in app XAML or C#.
    4. Unknown tokens: every Gauge resource the app uses is a kit role, a generated shared
       resource, or a style defined in Themes/GaugeStyles.xaml.
    5. Web surfaces: none in this app.
    6. Old names: no retired product name where a user can see it.
    7. Font sizes (warning only): every size is on the kit's scale.

.PARAMETER KitPath
    A gauge-design-kit checkout, used to compare the vendored files byte for byte.

.PARAMETER SkipKitDrift
    Skip the comparison with the kit checkout (CI without the kit repo). The generated-output
    drift check still runs.

.EXAMPLE
    pwsh tools/gauge/gauge-check.ps1 -KitPath ..\gauge-design-kit
#>
[CmdletBinding()]
param(
    [string] $KitPath = (Join-Path $PSScriptRoot '..\..\..\gauge-design-kit'),
    [switch] $SkipKitDrift
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$gaugeDir = Join-Path $root 'docs\design\gauge'
$themesDir = Join-Path $root 'src\SqlPlanViz\Themes'
$generated = @('GaugeTheme.xaml', 'GaugeTokens.cs', 'GaugeMotion.cs')
$failures = [System.Collections.Generic.List[string]]::new()
$warnings = [System.Collections.Generic.List[string]]::new()

function Fail([string] $message) { $failures.Add($message) }
function Rel([string] $path) { [System.IO.Path]::GetRelativePath($root, $path) }

$python = (Get-Command python -ErrorAction SilentlyContinue) ?? (Get-Command py -ErrorAction SilentlyContinue)
if (-not $python) { throw 'python is required (the generator and the contrast check are Python).' }

# App sources, never obj/bin output or the generated files.
$appFiles = Get-ChildItem (Join-Path $root 'src') -Recurse -File -Include *.xaml, *.cs |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' -and $generated -notcontains $_.Name }

# ---------------------------------------------------------------- 1. Drift
Write-Host '1. Drift'
$commit = (Get-Content (Join-Path $gaugeDir 'GAUGE_COMMIT') -Raw).Trim()
$kitFiles = 'tokens.json', 'theme.css', 'components.css', 'DESIGN.md', 'COMPONENTS.md', 'PLATFORMS.md', 'README.md', 'reference.html', 'check-contrast.py'
if ($SkipKitDrift) {
    Write-Host "   skipped: kit comparison (-SkipKitDrift); pinned to $commit"
}
elseif (-not (Test-Path (Join-Path $KitPath '.git'))) {
    Fail "Drift: no gauge-design-kit checkout at $KitPath (pass -KitPath, or -SkipKitDrift)"
}
else {
    $tmp = New-Item -ItemType Directory -Force (Join-Path ([System.IO.Path]::GetTempPath()) "gauge-check-$PID")
    foreach ($file in $kitFiles) {
        $kitCopy = Join-Path $tmp $file
        # cmd's redirection keeps the blob's bytes exactly; PowerShell's would re-encode them.
        cmd /c "git -C `"$KitPath`" show ${commit}:$file > `"$kitCopy`"" 2>$null
        if ($LASTEXITCODE -ne 0) { Fail "Drift: $file is not in the kit at $commit"; continue }
        $vendored = Join-Path $gaugeDir $file
        if (-not (Test-Path $vendored)) { Fail "Drift: docs/design/gauge/$file is missing"; continue }
        $a = [System.IO.File]::ReadAllBytes($vendored)
        $b = [System.IO.File]::ReadAllBytes($kitCopy)
        if (-not [System.Linq.Enumerable]::SequenceEqual($a, $b)) {
            Fail "Drift: docs/design/gauge/$file differs from gauge-design-kit@$commit"
        }
    }
    Remove-Item -Recurse -Force $tmp
    Write-Host "   kit files compared with gauge-design-kit@$commit"
}

$genOut = New-Item -ItemType Directory -Force (Join-Path ([System.IO.Path]::GetTempPath()) "gauge-check-gen-$PID")
& $python.Source -I (Join-Path $root 'tools\gauge\generate_tokens.py') --out $genOut.FullName | Out-Null
if ($LASTEXITCODE -ne 0) { Fail 'Drift: generate_tokens.py failed' }
else {
    foreach ($file in $generated) {
        # Compare text with line endings normalised: git may check the files out as CRLF.
        $fresh = (Get-Content (Join-Path $genOut $file) -Raw) -replace "`r`n", "`n"
        $checkedIn = (Get-Content (Join-Path $themesDir $file) -Raw) -replace "`r`n", "`n"
        if ($fresh -ne $checkedIn) { Fail "Drift: src/SqlPlanViz/Themes/$file is not what generate_tokens.py produces (re-run it; never hand-edit)" }
    }
}
Remove-Item -Recurse -Force $genOut

# ---------------------------------------------------------------- 2. Contrast
Write-Host '2. Contrast'
$contrast = & $python.Source -I (Join-Path $gaugeDir 'check-contrast.py') 2>&1
if ($LASTEXITCODE -ne 0) { Fail "Contrast: check-contrast.py failed`n$($contrast -join "`n")" }
else { Write-Host "   $($contrast | Select-Object -Last 1)" }

# ---------------------------------------------------------------- 3. Literal colours
Write-Host '3. Literal colours'
# The platform's caption-button red is the one literal the standard allows (Std §1).
$allowedHex = @('#C42B1C')
$namedColour = 'AliceBlue|Aqua|Beige|Black|Blue|Brown|Crimson|Cyan|DarkGray|DarkGrey|Gold|Gray|Grey|Green|Indigo|Ivory|Khaki|Lavender|Lime|Magenta|Maroon|Navy|Olive|Orange|Orchid|Pink|Purple|Red|Salmon|Silver|SkyBlue|Tan|Teal|Tomato|Turquoise|Violet|Wheat|White|WhiteSmoke|Yellow|LightGray|LightGrey|DimGray|DimGrey|SlateGray'
$colourProps = 'Background|Foreground|Fill|Stroke|BorderBrush|Color|BackgroundColor|PlaceholderForeground|SelectionHighlightColor'
foreach ($f in $appFiles) {
    $n = 0
    foreach ($line in [System.IO.File]::ReadAllLines($f.FullName)) {
        $n++
        $at = "$(Rel $f.FullName):$n"
        if ($line -match 'gauge-check:\s*allow-literal') { continue }
        foreach ($m in [regex]::Matches($line, '#[0-9A-Fa-f]{3,8}\b')) {
            if ($f.Extension -eq '.cs' -and $line -notmatch '"[^"]*#[0-9A-Fa-f]{3,8}') { continue }
            if ($allowedHex -notcontains $m.Value.ToUpperInvariant()) { Fail "Literal colour $($m.Value) at $at" }
        }
        if ($f.Extension -eq '.xaml') {
            if ($line -match "\b($colourProps)=`"($namedColour)`"") { Fail "Literal colour $($Matches[0]) at $at" }
            if ($line -match "Property=`"($colourProps)`"\s+Value=`"($namedColour)`"") { Fail "Literal colour $($Matches[0]) at $at" }
        }
        else {
            if ($line -match '\bColors\.(?!Transparent\b)[A-Z]\w+') { Fail "Literal colour $($Matches[0]) at $at" }
            if ($line -match 'FromArgb\(\s*(0x[0-9A-Fa-f]+|\d+)\s*,\s*(0x[0-9A-Fa-f]+|\d+)\s*,\s*(0x[0-9A-Fa-f]+|\d+)\s*,\s*(0x[0-9A-Fa-f]+|\d+)\s*\)') { Fail "Literal colour $($Matches[0]) at $at" }
        }
    }
}

# ---------------------------------------------------------------- 4. Unknown tokens
Write-Host '4. Unknown tokens'
$tokens = Get-Content (Join-Path $gaugeDir 'tokens.json') -Raw | ConvertFrom-Json
function Pascal([string] $role) { -join ($role -split '-' | ForEach-Object { $_.Substring(0, 1).ToUpperInvariant() + $_.Substring(1) }) }
$known = [System.Collections.Generic.HashSet[string]]::new()
foreach ($role in $tokens.themes.dark.PSObject.Properties.Name) {
    [void]$known.Add("Gauge$(Pascal $role)"); [void]$known.Add("Gauge$(Pascal $role)Brush")
}
foreach ($key in $tokens.shared.PSObject.Properties.Name | Where-Object { $_ -match '^r-\d+$' }) { [void]$known.Add("Gauge$(Pascal $key)") }
foreach ($key in 'GaugeSans', 'GaugeMono') { [void]$known.Add($key) }
# Motion resources the generator emits from the motion group: durations, key times, easings.
foreach ($m in [regex]::Matches((Get-Content (Join-Path $themesDir 'GaugeTheme.xaml') -Raw), 'x:Key="(Gauge(?:Motion|Ease)\w+)"')) { [void]$known.Add($m.Groups[1].Value) }
# Component styles and templates: defined in GaugeStyles.xaml.
$styles = Get-Content (Join-Path $themesDir 'GaugeStyles.xaml') -Raw
foreach ($m in [regex]::Matches($styles, 'x:Key="(Gauge\w+)"')) { [void]$known.Add($m.Groups[1].Value) }
foreach ($f in $appFiles) {
    $text = [System.IO.File]::ReadAllText($f.FullName)
    $pattern = if ($f.Extension -eq '.xaml') { '\{(?:Theme|Static)Resource\s+(Gauge\w+)\s*\}' } else { '(?<!cref=)"(Gauge\w+)"' }
    foreach ($m in [regex]::Matches($text, $pattern)) {
        $key = $m.Groups[1].Value
        if (-not $known.Contains($key)) {
            $line = ($text.Substring(0, $m.Index) -split "`n").Count
            Fail "Unknown Gauge resource $key at $(Rel $f.FullName):$line"
        }
    }
}

# ---------------------------------------------------------------- 5. Web surfaces
Write-Host '5. Web surfaces'
Write-Host '   skipped: no web surfaces'

# ---------------------------------------------------------------- 6. Old names
Write-Host '6. Old names'
$oldNames = 'SQL Plan Visualizer|SqlPlanViz\.exe|Kelpie|PlanSense|Lumen|Dump Debugger|SqlLense|Swamee'
$nameFiles = @($appFiles) + @(Get-Item (Join-Path $root 'README.md'))
foreach ($f in $nameFiles) {
    $n = 0
    foreach ($line in [System.IO.File]::ReadAllLines($f.FullName)) {
        $n++
        if ($line -match 'gauge-check:\s*allow-old-name') { continue }
        if ($f.Extension -eq '.cs') {
            # Only string literals reach the user.
            foreach ($s in [regex]::Matches($line, '"(?:[^"\\]|\\.)*"')) {
                if ($s.Value -match $oldNames) { Fail "Old name '$($Matches[0])' at $(Rel $f.FullName):$n" }
            }
        }
        elseif ($line -match $oldNames) { Fail "Old name '$($Matches[0])' at $(Rel $f.FullName):$n" }
    }
}

# ---------------------------------------------------------------- 7. Font sizes (warning)
Write-Host '7. Font sizes (warning only)'
$sizes = '11', '11.5', '12', '12.5', '13', '14', '15', '20'
foreach ($f in $appFiles | Where-Object Extension -eq '.xaml') {
    $n = 0
    $element = ''
    foreach ($line in [System.IO.File]::ReadAllLines($f.FullName)) {
        $n++
        if ($line -match '^\s*<([A-Za-z:]+)') { $element = $Matches[1] }
        # Icon glyphs are sized as icons, not text.
        if ($element -eq 'FontIcon') { continue }
        foreach ($m in [regex]::Matches($line, '(?:FontSize="|Property="FontSize"\s+Value=")([\d.]+)"')) {
            $size = $m.Groups[1].Value
            if ($sizes -notcontains $size) { $warnings.Add("Font size $size at $(Rel $f.FullName):$n") }
            elseif ($size -eq '20' -and $f.Name -notin 'AboutView.xaml', 'MainPage.xaml') { $warnings.Add("Font size 20 outside the verdict headline and About title at $(Rel $f.FullName):$n") }
        }
    }
}

# ---------------------------------------------------------------- Result
foreach ($w in $warnings) { Write-Host "   warning: $w" -ForegroundColor Yellow }
if ($failures.Count -gt 0) {
    Write-Host ''
    foreach ($f in $failures) { Write-Host "FAIL $f" -ForegroundColor Red }
    Write-Host "gauge-check: $($failures.Count) failure(s)" -ForegroundColor Red
    exit 1
}
Write-Host "gauge-check: passed ($($warnings.Count) warning(s))"
exit 0
