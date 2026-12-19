#requires -Version 7.4
# Rehearse a signed upgrade entirely inside a temporary, empty emulator overlay.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Apk,
    [Parameter(Mandatory)][ValidateSet('phone','tv')][string]$Profile,
    [string]$UpgradeFrom = (Join-Path $PSScriptRoot '../artifacts/installers/Android-3.0.3/Liuguang-Cinema-Android-3.0.3.apk'),
    [ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+$')][string]$Tag = 'v3.0.6'
)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/Use-Workspace.ps1" -AndroidBuild
$oldApk = (Resolve-Path -LiteralPath $UpgradeFrom).Path
$newApk = (Resolve-Path -LiteralPath $Apk).Path
$previousHash = 'f9e80ce513c4f0e6539d2f27a8e02f38c368ff855a1bdc81ef84d6b62c7a0781'
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $oldApk).Hash -ne $previousHash) { throw 'Expected the original signed 3.0.3 APK.' }
$signer = 'ec4cfb37ef3e86e0470b4790c6e044832dd37929c41bf2c9a5d625aa7695e429'
& "$PSScriptRoot/../Android/scripts/Test-ReleaseApk.ps1" -Tag $Tag -Signed -UpgradeFrom $oldApk -Apk $newApk -ExpectedCertificate $signer
$expected = [version]$Tag.TrimStart('v')
$code = 10000*$expected.Major + 100*$expected.Minor + $expected.Build
& "$PSScriptRoot/Invoke-AndroidTest.ps1" -Profile $Profile -Gpu host -Fixtures catalog,media -Test {
    param($serial,$scratch)
    $package='cn.liuguang.cinema'
    if ($serial -notmatch '^emulator-55(80|86)$' -or (& $adb -s $serial shell getprop ro.kernel.qemu) -ne '1') { throw 'Disposable emulator required' }
    if ((& $adb -s $serial shell pm path $package 2>$null) -match '^package:') { throw 'Not an empty device image' }
    function Invoke-UpgradeDevice {
      $out=& $adb -s $serial @args
      if ($LASTEXITCODE) { throw "adb command failed $LASTEXITCODE" }
      $out
    }
    function Get-UpgradeNodes {
      for ($i=0; $i -lt 4; $i++) {
        $content = (Invoke-UpgradeDevice exec-out uiautomator dump /dev/tty) -join ' '
        if ($content -match '(?s)(<hierarchy\b.*</hierarchy>)') {
            $tree=[xml]$Matches[1]
            # AOSP's first immersive screen has a system-owned one-time tutorial.
            # Match both tutorial strings and its exact owner. Do not accept permission prompts.
            if ($tree.SelectSingleNode("//node[(@package='com.android.systemui' or @package='android') and contains(@text,'Viewing full screen')]")) {
                $accept=$tree.SelectSingleNode("//node[(@package='com.android.systemui' or @package='android') and @clickable='true' and translate(@text,'GOTI','goti')='got it']")
                if ($null -ne $accept -and $accept.bounds -match '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$'){
                    $x=[int](([int]$Matches[1]+[int]$Matches[3])/2)
                    $y=[int](([int]$Matches[2]+[int]$Matches[4])/2)
                    $null=Invoke-UpgradeDevice shell input tap $x $y
                    Start-Sleep -Milliseconds 650
                    continue
                }
            }
            $nodes=@($tree.SelectNodes("//node[@package='$package']"))
            if ($nodes.Count) {return $nodes}
        }
        Start-Sleep -Milliseconds 300
      }
      throw 'No application window available'
    }
    function Start-UpgradeApp {
      $null=Invoke-UpgradeDevice shell am start -W -n "$package/.MainActivity" -a android.intent.action.MAIN -c android.intent.category.LAUNCHER
      Start-Sleep -Milliseconds 1300
    }
    function Import-UpgradeFixture {
      $null=Invoke-UpgradeDevice shell am start -W -n "$package/.MainActivity" -a android.intent.action.SEND -t text/plain --es android.intent.extra.TEXT 'http://10.0.2.2:41792/box.json'
      Start-Sleep -Milliseconds 500
    }

    function Find-UpgradeControl([string]$Pattern,[int]$Scrolls=0) {
      for($i=0;$i -le $Scrolls;$i++){
        $nodes=@(Get-UpgradeNodes)
        $chosen=$nodes|Where-Object {($_.text -match $Pattern -or $_.'content-desc' -match $Pattern) -and $_.bounds -match '^\[\d+,\d+\]\[\d+,\d+\]$'} |Select-Object -First 1
        if ($chosen) { return $chosen }
        if ($i -lt $Scrolls) {
            $screen = (& $adb -s $serial shell wm size) -join ' '
            if ($screen -notmatch '(\d+)x(\d+)(?!.*\d+x\d+)'){throw 'Missing resolution'}
            $x=[int]([int]$Matches[1]*0.53)
            $bottom=[int]([int]$Matches[2]*0.77)
            $top=[int]([int]$Matches[2]*0.31)
            $null=Invoke-UpgradeDevice shell input swipe $x $bottom $x $top 440
            Start-Sleep -Milliseconds 400
        }
      }
      throw "Expected $Pattern"
    }
    function Select-UpgradeControl([string]$Pattern,[int]$Scrolls=0){
      $target=Find-UpgradeControl $Pattern $Scrolls
      if ($target.bounds -notmatch '^\[(\d+),(\d+)\]\[(\d+),(\d+)\]$') { throw "No bounds for $Pattern" }
      $x=[int](([int]$Matches[1]+[int]$Matches[3])/2)
      $y=[int](([int]$Matches[2]+[int]$Matches[4])/2)
      $null=Invoke-UpgradeDevice shell input tap $x $y
      Start-Sleep -Milliseconds 920
    }
    function Open-UpgradeSettings {
      $null=Invoke-UpgradeDevice shell am force-stop $package
      Start-UpgradeApp
      Select-UpgradeControl '^我的$'
      Select-UpgradeControl '^外观与偏好$' 4
    }

    function Get-UpgradeIdentity {
      $details = (Invoke-UpgradeDevice shell dumpsys package $package) -join "`n"
      if($details -notmatch '(?m)^\s*(?:userId|appId)=(\d+)'){throw 'Missing uid'}
      $uid=$matches[1]
      if ($details -notmatch '(?m)^\s*firstInstallTime=(\d+-\d+-\d+ \d+:\d+:\d+)'){throw 'Missing install time'}
      $installed=$matches[1]
      if ($details -notmatch 'versionCode=(\d+)'){ throw 'Missing version' }
      [pscustomobject]@{ uid=$uid; installed=$installed; version=$Matches[1] }
    }

    $null=Invoke-UpgradeDevice install $oldApk
    Start-UpgradeApp

    Import-UpgradeFixture

    Select-UpgradeControl '^导入$'
    Start-Sleep -Seconds 2

    $null=Invoke-UpgradeDevice shell input keyevent BACK
    Start-Sleep -Milliseconds 750

    if ($Profile -eq 'tv') {
        Open-UpgradeSettings

        Select-UpgradeControl '^大屏电视$' 5
        $null=Find-UpgradeControl '遥控器焦点'

        $null=Invoke-UpgradeDevice shell am force-stop $package
        Start-UpgradeApp

        $null=Find-UpgradeControl '^精选推荐$'
        Select-UpgradeControl '^详情$'
        Select-UpgradeControl '^收藏$'
        $null=Find-UpgradeControl '^已收藏$'
        Select-UpgradeControl '^立即播放'
        Start-Sleep -Seconds 14
        $null=Invoke-UpgradeDevice shell input keyevent BACK
        Start-Sleep -Milliseconds 900
    } else {
        Select-UpgradeControl '^收藏$'
        $null=Find-UpgradeControl '^取消收藏$'
        Select-UpgradeControl '^立即播放$'
        Start-Sleep -Seconds 14
        $null=Invoke-UpgradeDevice shell input keyevent BACK
        Start-Sleep -Milliseconds 900
        $null=Find-UpgradeControl '^继续观看|^续看'
        Open-UpgradeSettings
        Select-UpgradeControl '^经典深色$'
    }

    $before=Get-UpgradeIdentity
    if ($before.version -ne 30003){throw 'Expected 3.0.3'}
    $null=Invoke-UpgradeDevice shell am force-stop $package
    $res=Invoke-UpgradeDevice install -r $newApk
    if ($res -notcontains 'Success'){throw 'Upgrade install failed'}
    $after=Get-UpgradeIdentity
    if ([int]$after.version -ne $code -or $after.uid -ne $before.uid -or $after.installed -ne $before.installed){throw 'Upgrade identity mismatch'}
    "PASS 30003=>$code, identical UID and firstInstallTime"
    Start-UpgradeApp
    Start-Sleep -Milliseconds 1400

    if ($Profile -eq 'tv') {
        $null=Find-UpgradeControl '^精选推荐$'
        Select-UpgradeControl '^详情$'

        $null=Find-UpgradeControl '^已收藏$'
        $null=Find-UpgradeControl '^续看'
        "PASS TV repository, layout, favorite, resume"
        $null=Invoke-UpgradeDevice shell input keyevent BACK
        Start-Sleep -Milliseconds 800
        Select-UpgradeControl '^搜索$'

        $null=Find-UpgradeControl '^ABC$'
        $null=Find-UpgradeControl '^WXYZ$'
        "PASS TV keyboard after upgrade"
    } else {
        Select-UpgradeControl '^我的$'

        $null=Find-UpgradeControl '^看过\s*1\s*部.*收藏\s*1\s*部'
        $null=Find-UpgradeControl '^经典深色$' 2
        $null=Find-UpgradeControl '^1 个仓库.*6 个站点' 2
        "PASS Phone repository, theme, favorite and history"
        Select-UpgradeControl '^观看记录$'

        $null=Find-UpgradeControl '^海的尽头是灯塔$'
        $null=Find-UpgradeControl '第1集.*星海片库'
        "PASS Phone history card after upgrade"
    }
}
