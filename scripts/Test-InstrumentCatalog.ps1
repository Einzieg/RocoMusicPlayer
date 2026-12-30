$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -lt 7) { throw '请使用 PowerShell 7。' }

$desktopRoot = Split-Path -Parent $PSScriptRoot
$siteRoot = if ($env:ROCOMUSIC_ROOT) { $env:ROCOMUSIC_ROOT } else { Join-Path $desktopRoot '../rocomusic-master' }
$pairs = @(
    @{ Site = 'src/lib/instruments/catalog.json'; Desktop = 'src/RocoPlayer/Assets/instruments.json' },
    @{ Site = 'tests/fixtures/instrument-map.json'; Desktop = 'tests/csharp-music/fixtures/instrument-map.json' }
)
foreach ($pair in $pairs) {
    $site = Get-Content -LiteralPath (Join-Path $siteRoot $pair.Site) -Encoding UTF8 -Raw
    $desktop = Get-Content -LiteralPath (Join-Path $desktopRoot $pair.Desktop) -Encoding UTF8 -Raw
    if (-not [String]::Equals($site.ReplaceLineEndings(), $desktop.ReplaceLineEndings(), [StringComparison]::Ordinal)) {
        throw "主站和 Windows 乐器定义或换谱样例不一致，请核对 $($pair.Desktop)"
    }
    Write-Output "一致  $($pair.Desktop)"
}
