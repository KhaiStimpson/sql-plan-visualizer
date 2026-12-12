<#
.SYNOPSIS
    Captures the Sagaro UI consistency screenshots (docs/screenshots/sagaro-ui/) in both themes.

.DESCRIPTION
    Runs the built app on the bundled sample plans (no SQL Server needed) with a throwaway
    settings folder (PLANLENS_DATA_DIR), drives it through UI Automation (no keyboard or mouse
    input, so it works whichever window is in front), and saves each window with PrintWindow.

    The loading shot points the Capture dialog at 192.0.2.1, a reserved test address that
    never answers, so the busy bar shows while the connection attempt waits.

.EXAMPLE
    dotnet build src/SqlPlanViz
    pwsh tools/screenshots/sagaro-ui.ps1
#>
param(
    [string] $Exe = 'src\SqlPlanViz\bin\Debug\net8.0-windows10.0.19041.0\win-x64\PlanLens.exe',
    [string] $Out = 'docs\screenshots\sagaro-ui',
    [string[]] $Themes = @('Dark', 'Light'),
    [int] $Width = 1440,
    [int] $Height = 960
)

$ErrorActionPreference = 'Stop'
Set-Location (Resolve-Path (Join-Path $PSScriptRoot '..\..'))
Import-Module (Join-Path $PSScriptRoot 'Capture.psm1') -Force -WarningAction SilentlyContinue

$storm = 'samples\nested-loop-lookup-storm.sqlplan'
$orders = 'samples\orders-actual.sqlplan'
$before = 'tests\SqlPlanViz.Tests\Samples\sql2019-lookup-actual.sqlplan'
$after = 'tests\SqlPlanViz.Tests\Samples\sql2019-after-fix-actual.sqlplan'

function Shot([string] $Name, [string] $Theme, [string] $Arguments, [scriptblock] $Steps, [int] $W = $Width, [int] $H = $Height) {
    $p = Start-PlanLens -Exe $Exe -Arguments $Arguments -Theme $Theme -Width $W -Height $H -SettleMs 5000
    try {
        if ($Steps) { & $Steps $p }
        Save-Window $p (Join-Path $Out "$Name-$($Theme.ToLowerInvariant()).png")
    }
    finally {
        Stop-PlanLens $p
    }
}

foreach ($theme in $Themes) {
    # The Fix view: the 20/600 verdict headline, one primary, diffs in diff-* colours.
    Shot 'fix' $theme $storm $null

    # Shell (title bar, rail, inspector) on the plan canvas with a finding selected.
    Shot 'plan-canvas' $theme $storm { param($p) Invoke-Element $p -AutomationId 'ShowCause1InPlan' -SettleMs 1500 }

    # Compare: a lookup-storm plan and the plan after its fix.
    Shot 'compare' $theme "$before $after" { param($p) Invoke-Element $p -AutomationId 'CompareButton' -SettleMs 1500 }

    # The SQL editor in syn-* colours (keywords, types, strings, numbers, variables).
    Shot 'sql-editor' $theme $orders { param($p) Invoke-Element $p -AutomationId 'RailTree' -SettleMs 1200 }

    # The command palette, with the Go to group in view.
    Shot 'palette' $theme $storm {
        param($p)
        Invoke-Element $p -AutomationId 'TitleBarSearch' -SettleMs 700
        Set-ElementValue $p -Name 'Command palette: type a command or operator' -Value 'Go to' -SettleMs 900
    }

    Shot 'settings' $theme $storm { param($p) Invoke-Element $p -AutomationId 'RailSettings' -SettleMs 1200 }

    Shot 'about' $theme $storm {
        param($p)
        Invoke-Element $p -AutomationId 'RailSettings' -SettleMs 900
        Invoke-Element $p -AutomationId 'SettingsAbout' -SettleMs 1200
    }

    Shot 'empty' $theme '' $null

    # Below 1200px the inspector is an overlay sheet.
    Shot 'inspector-sheet' $theme $storm {
        param($p)
        Invoke-Element $p -AutomationId 'RailTree' -SettleMs 800
        Invoke-Element $p -AutomationId 'ShowInspector' -SettleMs 1200
    } -W 1150 -H 800

    # The busy overlay's indeterminate bar while a capture waits on an unreachable server.
    Shot 'loading' $theme '' {
        param($p)
        Invoke-Element $p -Name 'Capture from server' -SettleMs 1200
        Set-ElementValue $p -Name 'Server' -Value '192.0.2.1' -SettleMs 200
        Set-ElementValue $p -AutomationId 'QueryBox' -Value 'SELECT 1;' -SettleMs 200
        Invoke-Element $p -AutomationId 'EstimatedModeRadio' -SettleMs 200
        Invoke-Element $p -AutomationId 'PrimaryButton' -SettleMs 2000
    }
}

# The README's own images, in the light theme (they read well on GitHub's light and dark pages).
function ReadmeShot([string] $Path, [scriptblock] $Steps) {
    $p = Start-PlanLens -Exe $Exe -Arguments $storm -Theme 'Light' -Width $Width -Height $Height -SettleMs 5000
    try {
        & $Steps $p
        Save-Window $p $Path
    }
    finally {
        Stop-PlanLens $p
    }
}

if ($Themes -contains 'Light') {
    ReadmeShot 'docs\app-overview.png' { param($p) Invoke-Element $p -AutomationId 'ShowCause1InPlan' -SettleMs 1500 }
    ReadmeShot 'docs\operator-details.png' {
        param($p)
        Invoke-Element $p -AutomationId 'ShowCause1InPlan' -SettleMs 1200
        Invoke-Element $p -AutomationId 'TabOperator' -SettleMs 1000
    }
    ReadmeShot 'docs\index-suggestions.png' {
        param($p)
        Invoke-Element $p -AutomationId 'RailTree' -SettleMs 800
        Invoke-Element $p -AutomationId 'TabIndexes' -SettleMs 1000
    }
}
