param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$PackDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$app = (Get-Item -LiteralPath $AppDirectory).FullName
$packs = (Get-Item -LiteralPath $PackDirectory).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$dotnet = Join-Path $root '.dotnet/dotnet.exe'
$sdk = & $dotnet --version
$ref = Get-ChildItem (Join-Path $root '.dotnet/packs/Microsoft.NETCore.App.Ref') -Directory | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$references = Get-ChildItem (Join-Path $ref.FullName 'ref/net10.0') -Filter '*.dll' | ForEach-Object { '/reference:"{0}"' -f $_.FullName }
$assembly = Join-Path $app ('TV.PackSmoke-' + [Guid]::NewGuid().ToString('N') + '.dll')
Import-Module "$PSScriptRoot/WorkspaceStorage.psm1"
$run = New-CinemaTestRun -Purpose pack-smoke
$oldRoot = $env:TV_DATA_ROOT
try {
    $env:TV_DATA_ROOT = Join-Path $run.Path 'profile'
    $testBuild = Join-Path $run.Path 'TV.PackSmoke.dll'
    $response = Join-Path $run.Path 'compile.rsp'
    @('/nologo','/target:exe','/nullable:enable','/langversion:latest',('/out:"{0}"' -f $testBuild),('/reference:"{0}/TV.dll"' -f $app)) + $references + ('"{0}/pack-import-smoke.cs"' -f $PSScriptRoot) | Set-Content -LiteralPath $response -Encoding UTF8
    & "$PSScriptRoot/Build-RegressionTool.ps1" -Tool pack-smoke -Dotnet $dotnet -Compiler (Join-Path $root ".dotnet/sdk/$sdk/Roslyn/bincore/csc.dll") -ResponseFile $response -OutputFile $testBuild
    [IO.File]::Copy($testBuild,$assembly,$false)
    try { & $dotnet exec --runtimeconfig "$app/TV.runtimeconfig.json" --depsfile "$app/TV.deps.json" $assembly $packs $run.Path; $code = $LASTEXITCODE }
    finally { Remove-Item -LiteralPath $assembly }
    exit $code
} finally {
    $env:TV_DATA_ROOT = $oldRoot
    try {
        $result = Join-Path $run.Path 'pack-import-result.json'
        if (Test-Path -LiteralPath $result) { Copy-Item -LiteralPath $result -Destination $output }
    } finally { Close-CinemaTestRun -Run $run }
}
