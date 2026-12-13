[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$AowuResource = $env:TV_AOWU_RESOURCE,
    [string]$ReferenceRoot = $env:TV_REPO_REFERENCE_ROOT,
    [string]$JavaHome = $env:JAVA_HOME,
    [string]$EngineJar = 'engine/catvod/target/catvod-engine-1.0.0.jar'
)

$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
$hasReferenceInputs = [bool]$ReferenceRoot -or [bool]$AowuResource
if ($hasReferenceInputs -and (-not $ReferenceRoot -or -not $AowuResource)) {
    throw 'ReferenceRoot and AowuResource must be supplied together for the complete native/resource regression run.'
}
if (-not $JavaHome) { throw 'Specify -JavaHome or JAVA_HOME with a JDK containing java.exe and javac.exe.' }
$java = (Get-Item -LiteralPath (Join-Path $JavaHome 'bin/java.exe')).FullName
$javac = (Get-Item -LiteralPath (Join-Path $JavaHome 'bin/javac.exe')).FullName
$engine = (Get-Item -LiteralPath $EngineJar).FullName
$output = (New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$classes = (New-Item -ItemType Directory -Force -Path (Join-Path $output 'classes')).FullName
$classPath = $classes + [IO.Path]::PathSeparator + $engine
$sourceFiles = @(Get-ChildItem (Join-Path $PSScriptRoot 'java/tv/engine') -Filter '*.java' -File | ForEach-Object FullName)
$inputs = [ordered]@{ engine = $engine }
if ($hasReferenceInputs) {
    $resource = (Get-Item -LiteralPath $AowuResource).FullName
    $reference = (Get-Item -LiteralPath $ReferenceRoot).FullName
    $inputs.aowuResource = $resource
    foreach ($name in @('小虎斑','饭太硬','王二小','潇洒','嗷呜')) {
        $inputs[$name] = (Get-Item -LiteralPath (Join-Path $reference "$name/spider.jar")).FullName
    }
}
$identity = @($inputs.GetEnumerator() | ForEach-Object {
    [ordered]@{ name = $_.Key; path = $_.Value; sha256 = (Get-FileHash -LiteralPath $_.Value -Algorithm SHA256).Hash.ToLowerInvariant() }
})
$identity | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output 'inputs.json') -Encoding utf8
& $javac -encoding UTF-8 -cp $engine -d $classes @sourceFiles *> (Join-Path $output 'compile.log')
if ($LASTEXITCODE -ne 0) { throw 'Java regression compilation failed; see compile.log.' }
$fixture = { param($name) Join-Path $output $name }
$suites = @(
    @{ Name='PublicHttpRegression'; Args=@() },
    @{ Name='DrawableHostRegression'; Args=@() },
    @{ Name='JarPolicyRegression'; Args=@((& $fixture 'jar-policy')) },
    @{ Name='AdapterExecutionRegression'; Args=@((& $fixture 'execution-policy')) },
    @{ Name='SQLiteHostRegression'; Args=@((& $fixture 'database')) },
    @{ Name='HostIdentityRegression'; Args=@((& $fixture 'identity')) },
    @{ Name='BridgeLifecycleRegression'; Args=@((& $fixture 'lifecycle')) },
    @{ Name='BridgePreparationRegression'; Args=@('scripts/fixtures/bridge-preparation.json', (& $fixture 'preparation')) },
    @{ Name='SearchDispatchRegression'; Args=@((& $fixture 'search-dispatch')) },
    @{ Name='AssetAccessRegression'; Args=@((& $fixture 'assets')) }
)
if ($hasReferenceInputs) {
    $suites += @(
        @{ Name='PortableDexRegression'; Args=@((& $fixture 'host'), $inputs['小虎斑']) },
        @{ Name='PortableZipRegression'; Args=@((& $fixture 'zip'), $inputs['饭太硬'], $inputs['王二小'], $resource) },
        @{ Name='JvmConversionRegression'; Args=@((& $fixture 'conversion'), $inputs['潇洒'], $inputs['王二小']) },
        @{ Name='NativeCryptoRegression'; Args=@('scripts/fixtures/amns-ext-native-vectors.json', (& $fixture 'native-config'), $resource) },
        @{ Name='NativeDigestRegression'; Args=@('scripts/fixtures/amns-digest-native-vectors.json', (& $fixture 'native-bytes'), $resource, 'scripts/fixtures/amns-byte-native-vectors.json') },
        @{ Name='NativeChallengeRegression'; Args=@('scripts/fixtures/amns-challenge-native-vectors.json', (& $fixture 'native-challenge'), $resource) },
        @{ Name='NativeCipherRegression'; Args=@((& $fixture 'native-cipher'), $resource, 'scripts/fixtures/amns-current-native-observations.json') },
        @{ Name='PortableResourceRegression'; Args=@($inputs['嗷呜'], $resource, (& $fixture 'resources')) },
        @{ Name='RuntimeCacheRegression'; Args=@($inputs['小虎斑'], (& $fixture 'cache')) },
        @{ Name='ProxyPortRegression'; Args=@($inputs['饭太硬'], (& $fixture 'proxy')) }
    )
}
$results = [Collections.Generic.List[object]]::new()
$failedSuites = [Collections.Generic.List[string]]::new()
foreach ($suite in $suites) {
    $log = Join-Path $output ($suite.Name + '.log')
    & $java '-Dtv.engine.allowLocalJars=true' -Xmx512m -cp $classPath ('tv.engine.' + $suite.Name) @($suite.Args) *> $log
    $result = $LASTEXITCODE
    $results.Add([ordered]@{ name = $suite.Name; exitCode = $result; log = $log })
    $results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $output 'results.json') -Encoding utf8
    if ($result -ne 0) {
        $failedSuites.Add($suite.Name)
        Write-Warning "Java regression $($suite.Name) failed; see $log. Continuing independent suites."
        if ($suite.Name -eq 'SQLiteHostRegression' -and $env:GITHUB_ACTIONS -eq 'true') {
            # Only the synthetic SQLite fixture has no external inputs or request data.
            Get-Content -LiteralPath $log -Tail 18
            Get-ChildItem -LiteralPath (Join-Path $output 'database') -Filter 'child-read.log' -File -Recurse -ErrorAction SilentlyContinue |
                ForEach-Object { Get-Content -LiteralPath $_.FullName -Tail 10 }
        }
        continue
    }
    Write-Host (Get-Content -LiteralPath $log -Tail 1)
}
# Reference resources and the runtime must stay identical throughout the run.
foreach ($inputFile in $identity) {
    if ((Get-FileHash -LiteralPath $inputFile.path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $inputFile.sha256) {
        throw "Regression input changed while checks were running: $($inputFile.name)."
    }
}
if ($failedSuites.Count -gt 0) {
    throw "$($failedSuites.Count) of $($results.Count) Java suites failed: $($failedSuites -join ', '). Inputs and per-suite logs: $output."
}
Write-Host "$($results.Count) Java regression suites passed. Inputs and per-suite logs are recorded in $output."
