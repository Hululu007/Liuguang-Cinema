#requires -Version 7.2
# Deliver only test fixtures to the guest's private directory. A host UTF-8
# preamble can invalidate a URI even after the Android client trims whitespace.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^emulator-[0-9]+$')][string]$Serial,
    [Parameter(Mandatory)][ValidateSet('cn.liuguang.cinema.debug','cn.liuguang.cinema.qa.debug')][string]$Package,
    [Parameter(Mandatory)][ValidateSet('pair.cast','invite.tmp','preferences-v2.txt')][string]$Name,
    [Parameter(Mandatory)][byte[]]$Bytes
)
$ErrorActionPreference = 'Stop'
if ($Bytes.Length -lt 1 -or $Bytes.Length -gt 64KB) { throw 'Invalid guest fixture size.' }
$isEmulator = & adb -s $Serial shell getprop ro.kernel.qemu
if ($LASTEXITCODE -ne 0 -or $isEmulator -cne '1') { throw 'Requires an isolated emulator.' }

# This variable is local to the script. The payload never appears on a command
# line, in a clipboard, on shared storage or in the test report.
$OutputEncoding = [Text.UTF8Encoding]::new($false)
[Convert]::ToBase64String($Bytes) | & adb -s $Serial shell -T "run-as $Package sh -c 'umask 077; base64 -d > files/$Name'"
if ($LASTEXITCODE -ne 0) { throw 'Guest test file transfer failed.' }
$receipt = & adb -s $Serial shell "run-as $Package sha256sum files/$Name"
if ($LASTEXITCODE -ne 0 -or ($receipt -split '\s+')[0] -ne [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Bytes))) {
    throw 'Guest file differs from the source.'
}
