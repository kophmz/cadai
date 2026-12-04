# Build the shareable zip WITHOUT live user data.
# release\CADAI\users is the portable data root: config.json holds the API key,
# runtime.json holds the access token, memory.md holds long-term memory.
# Those must never ship. Skills templates and readme DO ship.
#
# Keep this file ASCII-only + CRLF: PowerShell 5.1 reads BOM-less .ps1 as ANSI.

param(
    [string]$Root = 'release\CADAI',
    [string]$Zip  = 'release\CADAI.zip'
)

$stash = Join-Path $env:TEMP 'cadai_zip_private'
if (Test-Path $stash) { Remove-Item $stash -Recurse -Force }
New-Item -ItemType Directory -Path $stash | Out-Null

$names = @('config.json', 'runtime.json', 'memory.md', 'vision.json', 'baseline')
$moved = @()

foreach ($n in $names) {
    $p = Join-Path $Root (Join-Path 'users' $n)
    if (Test-Path -LiteralPath $p) {
        Move-Item -LiteralPath $p -Destination (Join-Path $stash $n) -Force
        $moved += $n
    }
}

try {
    $hit = Get-ChildItem -Path $Root -Recurse -File -ErrorAction SilentlyContinue |
           Select-String -Pattern 'sk-[A-Za-z0-9]{24,}' -List
    if ($hit) {
        throw ("API key still present: " + (($hit | ForEach-Object { $_.Path }) -join '; '))
    }

    if (Test-Path $Zip) { Remove-Item $Zip -Force }
    Compress-Archive -Path $Root -DestinationPath $Zip -Force

    $size = [math]::Round((Get-Item $Zip).Length / 1MB, 2)
    Write-Host ("[OK] zip {0} MB, user data excluded: {1}" -f $size, ($(if ($moved) { $moved -join ', ' } else { 'none' })))
}
finally {
    foreach ($n in $moved) {
        $src = Join-Path $stash $n
        $dst = Join-Path $Root (Join-Path 'users' $n)
        if (Test-Path -LiteralPath $src) {
            Move-Item -LiteralPath $src -Destination $dst -Force
        }
    }
    Remove-Item $stash -Recurse -Force -ErrorAction SilentlyContinue
}
