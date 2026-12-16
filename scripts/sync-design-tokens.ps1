[CmdletBinding()]
param([switch]$Write, [switch]$Android)
# Read XAML as data. Do not create controls or load a production profile.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $root 'docs/项目经验/专题/多端设计/tokens.json'
$styles = Join-Path $root 'src/TV/Styles'
function Read-DesignDictionary([string]$File, [string]$Theme) {
    $document = [xml][IO.File]::ReadAllText((Join-Path $styles $File))
    $node = $document.DocumentElement
    if ($Theme) {
        $themes = $node.SelectNodes("*[local-name()='ResourceDictionary.ThemeDictionaries']/*")
        $node = $themes | Where-Object { $_.GetAttribute('x:Key') -ceq $Theme }
    }
    $map = @{}
    foreach ($el in $node.SelectNodes('*')) {
        $key = $el.GetAttribute('x:Key')
        if ($key) { $map[$key] = $el }
    }
    return $map
}
function Read-DesignColor([string]$Value) {
    if ($Value -cmatch '^#[a-fA-F0-9]{6}$') { return '#FF' + $Value.Substring(1).ToUpperInvariant() }
    if ($Value -cmatch '^#[a-fA-F0-9]{8}$') { return $Value.ToUpperInvariant() }
    throw "Literal color expected ($Value)"
}
function Read-DesignStops($Brush) {
    foreach ($stop in $Brush.SelectNodes('*')) {
        [ordered]@{
            offset = [double]::Parse($stop.GetAttribute('Offset'), [cultureinfo]::InvariantCulture)
            color = Read-DesignColor $stop.GetAttribute('Color')
        }
    }
}
function Read-DesignPoint([string]$Point) {
    $parts = $Point.Split(',')
    if ($parts.Count -ne 2) { throw "Missing light coordinate $Point" }
    foreach ($part in $parts) { [double]::Parse($part, [cultureinfo]::InvariantCulture) }
}
function Get-RelativeLuminance([string]$Color, [string]$Under) {
    $alpha = [Convert]::ToByte($Color.Substring(1, 2), 16) / 255.0
    $weights = 0.2126,0.7152,0.0722
    $luma = 0.0
    for ($i = 0; $i -lt 3; $i++) {
        $offset = 3 + 2 * $i
        $channel = [Convert]::ToByte($Color.Substring($offset, 2), 16)
        if ($alpha -lt 1) {
            if (!$Under -or $Under.Substring(0,3) -ne '#FF') { throw 'An alpha color requires an opaque backdrop' }
            $channel = $alpha * $channel + (1-$alpha) * [Convert]::ToByte($Under.Substring($offset, 2), 16)
        }
        $channel /= 255.0
        $linear = if ($channel -le 0.04045) { $channel / 12.92 } else { [Math]::Pow(($channel + 0.055)/1.055, 2.4) }
        $luma += $linear * $weights[$i]
    }
    return $luma
}
function Assert-DesignPair([string]$Label, [string]$Ink, [string]$Background, [string]$Canvas) {
    $a = Get-RelativeLuminance $Ink $Background
    $b = Get-RelativeLuminance $Background $Canvas
    $contrast = ([Math]::Max($a, $b) + 0.05) / ([Math]::Min($a, $b) + 0.05)
    if ($contrast -lt 4.5) { throw "$Label ($Ink on $Background) fails 4.5 with $contrast" }
    return $contrast
}

$base = Read-DesignDictionary 'Tokens.xaml' ''
$tokens = [ordered]@{
    version = 3
    colorFormat = '#AARRGGBB'
    layoutUnit = 'Windows effective pixel'
    themes = [ordered]@{}
    type = [ordered]@{}
    geometry = [ordered]@{}
}
$roles = 'AppBackground','PrimaryText','SecondaryText','TertiaryText','Surface','SurfaceAlt','SurfaceElevated','SurfaceHover',
    'Card','Glass','Divider','Link','LinkSoft','Positive','PositiveSoft','ActionRed','ActionRedHover','Danger','DangerSoft',
    'AccentFill','AccentFillHover','AccentFillPressed','AccentInk','NavChipSelectedBackground','NavChipSelectedForeground','SelectionIndicator'
$checks = [Collections.Generic.List[double]]::new()
foreach ($key in 'classicDark','classicLight','summerLight','summerNight') {
    $pair = $key.StartsWith('summer')
    $mode = if ($key.EndsWith('Light')) { 'Light' } else { 'Default' }
    $source = if ($pair) { 'Summer.xaml' } else { 'Tokens.xaml' }
    $map = Read-DesignDictionary $source $mode
    $controls = if ($pair) { $map } else { Read-DesignDictionary 'Controls.xaml' $mode }
    $colors = [ordered]@{}
    foreach ($role in $roles) {
        $colors[$role] = Read-DesignColor $map[$role + 'Brush'].GetAttribute('Color')
    }
    foreach ($role in 'ToggleButtonForegroundPointerOver','ToggleButtonBackgroundPointerOver','ToggleButtonForegroundCheckedPointerOver','ToggleButtonBackgroundCheckedPointerOver','ListViewItemForegroundPointerOver','ListViewItemBackgroundPointerOver') {
        $colors[$role] = Read-DesignColor $controls[$role].GetAttribute('Color')
    }
    $canvas = @(Read-DesignStops $map.AppCanvasGradientBrush)
    $glows = @(foreach ($name in 'Primary','Secondary','Accent') {
        $brush = $map['BackdropGlow' + $name + 'Brush']
        [ordered]@{
            center = @(Read-DesignPoint $brush.GetAttribute('Center'))
            origin = @(Read-DesignPoint $brush.GetAttribute('GradientOrigin'))
            radius = @(Read-DesignPoint ($brush.GetAttribute('RadiusX') + ',' + $brush.GetAttribute('RadiusY')))
            stops = @(Read-DesignStops $brush)
        }
    })
    $ambient = [ordered]@{
        start = @(Read-DesignPoint $map.AppCanvasGradientBrush.GetAttribute('StartPoint'))
        end = @(Read-DesignPoint $map.AppCanvasGradientBrush.GetAttribute('EndPoint'))
        solarKey = Read-DesignColor $map.SolarCanvasKeyColor.InnerText
        solarMid = Read-DesignColor $map.SolarCanvasMidColor.InnerText
        glows = $glows
        edge = @(Read-DesignStops $map.GlassEdgeBrush)
        caustic = @(Read-DesignStops $map.GlassCausticBrush)
        inner = @(Read-DesignStops $map.GlassInnerBevelBrush)
        chip = @(Read-DesignStops $map.GlassChipBrush)
        rail = Read-DesignColor $map.GlassRailBrush.GetAttribute('FallbackColor')
    }
    if ($ambient.edge.Count -lt 2 -or $ambient.inner.Count -lt 2 -or $ambient.caustic.Count -lt 2 -or
        $ambient.chip.Count -lt 2 -or @($glows | Where-Object { $_.stops.Count -lt 2 }).Count) {
        throw "Review $key glass layers"
    }
    if ($canvas.Count -lt 2) { throw "Missing $key gradient" }
    $tokens.themes[$key] = [ordered]@{ colors = $colors; canvasGradient = $canvas; ambient = $ambient }
    foreach ($ink in 'PrimaryText','SecondaryText','TertiaryText','ActionRed','Link','Positive','Danger') {
        foreach ($panel in 'AppBackground','Surface','SurfaceAlt','SurfaceElevated','SurfaceHover','Card','Glass') {
            $checks.Add((Assert-DesignPair "$key $ink/$panel" $colors[$ink] $colors[$panel] $colors.AppBackground))
        }
        foreach ($stop in $canvas) {
            $checks.Add((Assert-DesignPair "$key $ink/canvas" $colors[$ink] $stop.color))
        }
    }
    foreach ($fill in 'AccentFill','AccentFillHover','AccentFillPressed') {
        $checks.Add((Assert-DesignPair "$key AccentInk/$fill" $colors.AccentInk $colors[$fill]))
    }
    $checks.Add((Assert-DesignPair "$key selected navigation" $colors.NavChipSelectedForeground $colors.NavChipSelectedBackground))
    foreach ($control in 'ToggleButton','ListViewItem') {
        $checks.Add((Assert-DesignPair "$key $control hover" $colors[$control+'ForegroundPointerOver'] $colors[$control+'BackgroundPointerOver'] $colors.AppBackground))
    }
    $checks.Add((Assert-DesignPair "$key toggle on hover" $colors.ToggleButtonForegroundCheckedPointerOver $colors.ToggleButtonBackgroundCheckedPointerOver $colors.AppBackground))
}
foreach ($role in 'Hero','PageTitle','Section','CardTitle','Body','Secondary','Meta') {
    $tokens.type[$role] = [ordered]@{
        size = [int]$base['FontSize'+$role].InnerText
        line = [int]$base['LineHeight'+$role].InnerText
    }
    if ($tokens.type[$role].size -lt 1 -or $tokens.type[$role].line -lt $tokens.type[$role].size) { throw "Bad type role $role" }
}
foreach ($role in 'SpaceTiny','SpaceMini','SpaceSmall','SpaceMedium','SpaceLarge','SpaceXLarge','SpaceHuge',
    'RadiusTag','RadiusControl','RadiusCard','RadiusChip','RadiusPanel','RadiusPill','PrimaryButtonHeight',
    'SecondaryButtonHeight','IconButtonSize','InputHeight','ListRowHeight','PosterColumnGap','PosterRowGap',
    'PagePaddingNarrow','PagePaddingStandard','PagePaddingWide','PlayerDockMaxWidth') {
    $value = @($base[$role].InnerText.Split(',') | ForEach-Object { [int]$_ })
    $tokens.geometry[$role] = if ($value.Count -eq 1) { $value[0] } else { $value }
}
$cover = [IO.File]::ReadAllText((Join-Path $root 'src/TV/Models/CoverLayout.cs'))
$columnGap = [regex]::Match($cover, 'const int ColumnGap\s*=\s*(\d+)').Groups[1].Value
if ([int]$columnGap -ne $tokens.geometry.PosterColumnGap) { throw 'Shelf gap and gallery spacing differ' }
$heights = @('PrimaryButtonHeight','SecondaryButtonHeight','IconButtonSize','InputHeight' |
    ForEach-Object { $tokens.geometry[$_] } | Select-Object -Unique)
if ($heights.Count -ne 1 -or $heights[0] -lt 44) { throw 'Misaligned desktop action controls' }
# Windows is the source of the optical profiles. Fail on reordered/missing stops.
$engine = [IO.File]::ReadAllText((Join-Path $root 'src/TV/Controls/GlassOpticsEngine.cs'))
$optics = [ordered]@{ light = [ordered]@{}; cinema = [ordered]@{}; dark = [ordered]@{}; profiles = [ordered]@{} }
$brushes = [ordered]@{solarFill=4; solarBevel=4; transmission=5; lensCore=4; rim=5; caustic=3; bottomBounce=3}
foreach ($brush in $brushes.Keys) {
    $pattern = '_' + $brush + 'Brush\.ColorStops\.Add\(_compositor\.CreateColorGradientStop\((\d\.\d+)f, Color\.FromArgb\((?:(?:Amb|Scale)A\()?(\d+)\)?, (\d+), (\d+), (\d+)\)'
    $stops = [regex]::Matches($engine,$pattern)
    $modes = if ($brushes[$brush] -eq 3) { 'light','dark' } else { 'light','cinema','dark' }
    if ($stops.Count -ne $brushes[$brush] * $modes.Count) { throw "Review $brush in GlassOpticsEngine" }
    $offset = 0
    foreach ($name in $modes) {
        $ramp = foreach ($i in 1..$brushes[$brush]) {
            $g = $stops[$offset++].Groups
            $color = '#{0:X2}{1:X2}{2:X2}{3:X2}' -f [byte]$g[2].Value,[byte]$g[3].Value,[byte]$g[4].Value,[byte]$g[5].Value
            $g[1].Value + ' ' + $color
        }
        if (!$ramp[0].StartsWith('0.00 ') -or !$ramp[-1].StartsWith('1.00 ')) { throw "Bad $name/$brush ramp" }
        $optics[$name][$brush] = $ramp
    }
    if ($modes.Count -eq 2) { $optics.cinema[$brush] = $optics.dark[$brush] }
}
$profiles = [regex]::Matches($engine,'(?:GlassOpticsProfile\.(\w+)|_) => \((\d\.\d+)f, (\d\.\d+)f, (\d\.\d+)f, (\d+), (\d+)\)')
if ($profiles.Count -ne 5) { throw 'Review optical gesture profiles' }
foreach ($profile in $profiles) {
    $g = $profile.Groups
    $name = if ($g[1].Value) { $g[1].Value } else { 'Standard' }
    $optics.profiles[$name] = [ordered]@{ hover = [double]$g[2].Value; bend = [double]$g[3].Value; ripple = [double]$g[4].Value; enterMs = [int]$g[5].Value; exitMs = [int]$g[6].Value }
}
$tokens.optics = $optics
$json = ($tokens | ConvertTo-Json -Depth 12).Replace([Environment]::NewLine,"`n") + "`n"
if ($Write) { [IO.File]::WriteAllText($destination, $json, [Text.UTF8Encoding]::new($false)) }
if (![IO.File]::Exists($destination) -or [IO.File]::ReadAllText($destination).Replace("`r`n","`n") -cne $json) {
    throw "Run pwsh -File scripts/sync-design-tokens.ps1 -Write and review the palette diff."
}
if ($Android) {
    $asset = Join-Path $root 'Android/app/src/main/assets/tokens.json'
    if ($Write) { [IO.File]::WriteAllText($asset, $json, [Text.UTF8Encoding]::new($false)) }
    if ([IO.File]::ReadAllText($asset).Replace("`r`n","`n") -cne $json) { throw 'Android optical data is out of sync' }
}
$minimum = ($checks | Measure-Object -Minimum).Minimum
"PASS 4 themes, $($checks.Count) ink/background pairs, minimum $([Math]::Round($minimum, 3)), aligned controls, synchronized design data"
