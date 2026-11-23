# Copies the loose doc files (README, bat scripts, notes) into release\CADAI.
#
# Why this is a .ps1 and not a handful of COPY lines inside package.cmd:
# package.cmd must stay pure ASCII, because cmd.exe reads .cmd in the OEM
# codepage (GBK on zh-CN) and UTF-8 bytes there corrupt command parsing.
# Some of these files have Chinese names, so the copy lives here: a UTF-8
# .ps1 saved WITH a BOM is read correctly by Windows PowerShell 5.1.
#
# Called from package.cmd, right after the version folders are copied.

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$docs = Join-Path $root 'docs'
$dst  = Join-Path $root 'release\CADAI'

if (-not (Test-Path -LiteralPath $dst)) { throw "release folder missing: $dst" }
New-Item -ItemType Directory -Force -Path (Join-Path $dst 'users') | Out-Null

# From -> To. To may include a subfolder (users\readme.txt).
$map = @(
    @{ From = 'release-README.txt';       To = 'README.txt' },
    @{ From = 'config.example.json';      To = 'config.example.json' },
    @{ From = 'install-autoload.bat';     To = 'install-autoload.bat' },
    @{ From = 'uninstall-autoload.bat';   To = 'uninstall-autoload.bat' },
    @{ From = 'check-install.bat';        To = 'check-install.bat' },
    @{ From = 'package-for-sharing.bat';  To = 'package-for-sharing.bat' },
    @{ From = 'manual-install-steps.txt'; To = 'manual-install-steps.txt' },
    @{ From = 'scripts-readme.txt';       To = '脚本说明.txt' },
    @{ From = 'users-readme.txt';         To = 'users\readme.txt' }
)

foreach ($m in $map) {
    $src = Join-Path $docs $m.From
    if (-not (Test-Path -LiteralPath $src)) { throw "missing doc: $src" }
    $to = Join-Path $dst $m.To
    Copy-Item -LiteralPath $src -Destination $to -Force
    Write-Host ("  [doc] " + $m.To)
}

Write-Host "  [doc] all loose files placed"
