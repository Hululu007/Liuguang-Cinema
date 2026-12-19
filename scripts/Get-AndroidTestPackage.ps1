#requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ApkDirectory)
$ErrorActionPreference = 'Stop'
# The dedicated login test app may hold account material. Never use it for a
# desktop fixture, even on a simulator that also has a debug build installed.
$app = Get-Content -LiteralPath "$ApkDirectory/debug/output-metadata.json" -Raw | ConvertFrom-Json
$test = Get-Content -LiteralPath "$ApkDirectory/androidTest/debug/output-metadata.json" -Raw | ConvertFrom-Json
if ($app.applicationId -cnotin 'cn.liuguang.cinema.debug','cn.liuguang.cinema.qa.debug' -or
    $test.applicationId -cne "$($app.applicationId).test" -or
    @($app.elements).Count -ne 1 -or $app.elements[0].outputFile -cne 'app-debug.apk' -or
    @($test.elements).Count -ne 1 -or $test.elements[0].outputFile -cne 'app-debug-androidTest.apk') {
    throw 'Expected a matching standard or isolated guest debug APK and its test APK.'
}
$app.applicationId
