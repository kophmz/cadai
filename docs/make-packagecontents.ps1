# Generates PackageContents.xml from the version folders that actually exist in dist.
# Keep this file ASCII-only: PowerShell 5.1 reads BOM-less .ps1 as ANSI and mangles UTF-8.
#
# Folder names map to a Series RANGE, not a single year:
#   net472-acad2015-2024 = net472 binary built against the AutoCAD 2015 API (R20.0)
#   net8-acad2025-2027   = net8   binary built against the AutoCAD 2026 API (R25.1)
# Folder names carry the CAD range so nobody has to guess which one to NETLOAD.
# Autodesk assemblies are not strong-named, so the CLR ignores the version when
# binding; one old-API binary therefore serves every newer release in the range.
param(
    [string]$Dist = 'dist',
    [string]$Out  = 'release\CADAI\PackageContents.xml'
)

$ranges = @{
    'net472-acad2015-2024' = @('R20.0', 'R24.3', 'AutoCAD 2015-2024')
    'net8-acad2025-2027'   = @('R25.0', 'R26.0', 'AutoCAD 2025-2027')

    # single-year folders, kept for older layouts / archived builds
    '2013' = @('R19.0', 'R19.0', 'AutoCAD 2013')
    '2014' = @('R19.1', 'R19.1', 'AutoCAD 2014')
    '2015' = @('R20.0', 'R20.0', 'AutoCAD 2015')
    '2016' = @('R20.1', 'R20.1', 'AutoCAD 2016')
    '2017' = @('R21.0', 'R21.0', 'AutoCAD 2017')
    '2018' = @('R22.0', 'R22.0', 'AutoCAD 2018')
    '2019' = @('R23.0', 'R23.0', 'AutoCAD 2019')
    '2020' = @('R23.1', 'R23.1', 'AutoCAD 2020')
    '2021' = @('R24.0', 'R24.0', 'AutoCAD 2021')
    '2022' = @('R24.1', 'R24.1', 'AutoCAD 2022')
    '2023' = @('R24.2', 'R24.2', 'AutoCAD 2023')
    '2024' = @('R24.3', 'R24.3', 'AutoCAD 2024')
    '2025' = @('R25.0', 'R25.0', 'AutoCAD 2025')
    '2026' = @('R25.1', 'R25.1', 'AutoCAD 2026')
    '2027' = @('R26.0', 'R26.0', 'AutoCAD 2027')
}

$versions = @()
if (Test-Path $Dist) {
    $versions = Get-ChildItem -Path $Dist -Directory |
        Where-Object { Test-Path (Join-Path $_.FullName 'CadAi.Acad.dll') } |
        ForEach-Object { $_.Name } |
        Sort-Object
}

if ($versions.Count -eq 0) {
    Write-Host '[WARN] no built version folder under dist'
    exit 1
}

$sb = New-Object System.Text.StringBuilder

[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<ApplicationPackage SchemaVersion="1.0" AppVersion="1.0.0"')
[void]$sb.AppendLine('                  ProductCode="{8E1C2A4B-7F3D-4B6E-9C1A-5D2E8F0A7B31}"')
[void]$sb.AppendLine('                  Name="CadAi"')
[void]$sb.AppendLine('                  Description="AutoCAD AI assistant"')
[void]$sb.AppendLine('                  Author="CadAi">')
[void]$sb.AppendLine('')
[void]$sb.AppendLine('  <CompanyDetails Name="CadAi" />')

$declared = @()
$spans = @()

foreach ($v in $versions) {
    $r = $ranges[$v]
    if (-not $r) {
        Write-Host "[WARN] $v has no known series range, skipped"
        continue
    }

    $min = $r[0]
    $max = $r[1]
    $desc = $r[2]

    # Detect overlapping claims: two components covering the same Series makes
    # AutoCAD load two assemblies and fail with a duplicate-command error.
    foreach ($s in $spans) {
        if (($min -le $s[1]) -and ($max -ge $s[0])) {
            Write-Host ("[WARN] {0} ({1}..{2}) overlaps {3} ({4}..{5})" -f $v, $min, $max, $s[2], $s[0], $s[1])
        }
    }
    $spans += ,@($min, $max, $v)

    $declared += $v

    [void]$sb.AppendLine('')
    [void]$sb.AppendLine("  <!-- $desc -->")
    [void]$sb.AppendLine("  <Components Description=""$desc"">")
    [void]$sb.AppendLine("    <RuntimeRequirements OS=""Win64"" Platform=""AutoCAD*"" SeriesMin=""$min"" SeriesMax=""$max"" />")
    [void]$sb.AppendLine('    <ComponentEntry AppName="CadAi" Version="1.0.0"')
    [void]$sb.AppendLine("                    ModuleName=""./$v/CadAi.Acad.dll""")
    [void]$sb.AppendLine("                    AppDescription=""CadAi for $desc""")
    [void]$sb.AppendLine('                    LoadOnAutoCADStartup="True"')
    [void]$sb.AppendLine('                    LoadOnCommandInvocation="False" />')
    [void]$sb.AppendLine('  </Components>')
}

[void]$sb.AppendLine('')
[void]$sb.AppendLine('</ApplicationPackage>')

$dir = Split-Path -Parent $Out
if ($dir -and -not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }

$full = Join-Path (Get-Location) $Out
[IO.File]::WriteAllText($full, $sb.ToString(), (New-Object System.Text.UTF8Encoding $false))

Write-Host ("[OK] PackageContents.xml covers: " + ($declared -join ', '))
