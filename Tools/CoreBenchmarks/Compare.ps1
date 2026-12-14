param(
    [Parameter(Mandatory)][string]$BaseRef,
    [string]$OutputRoot = 'artifacts/core-performance/comparison',
    [ValidateRange(3, 100)][int]$Iterations = 12,
    [ValidateRange(1, 10)][int]$Launches = 2
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$output = [IO.Path]::GetFullPath((Join-Path $repo $OutputRoot))
if (Test-Path -LiteralPath $output) { throw 'Choose a fresh output directory; previous measurements are never deleted.' }
New-Item -ItemType Directory -Path $output -Force | Out-Null
Push-Location $repo
try {
    $base = (git rev-parse --verify "$($BaseRef)^{commit}").Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the baseline commit.' }
    $head = (git rev-parse HEAD).Trim()
    $roots = @('GB.Emulator.Core', 'GB.Emulator.Hosting', 'GB.Roms/SPRITE.GB')
    $optional = @('Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json', 'NuGet.Config')
    $baselineInputs = @($roots) + @(git ls-tree --name-only $base -- @optional)
    git archive --format=zip "--output=$output/before-source.zip" $base -- @baselineInputs
    if ($LASTEXITCODE -ne 0) { throw 'Could not export the baseline source.' }
    Expand-Archive -LiteralPath "$output/before-source.zip" -DestinationPath "$output/before-src"
    $workingFiles = @(git ls-files --cached --others --exclude-standard -- @roots @optional)
    foreach ($file in $workingFiles) {
        $target = Join-Path "$output/after-src" $file
        New-Item -ItemType Directory -Path (Split-Path $target) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $target
    }
    foreach ($phase in @('before', 'after')) {
        $harness = "$output/$phase-src/Tools/CoreBenchmarks"
        New-Item -ItemType Directory -Path $harness -Force | Out-Null
        foreach ($file in @('Program.cs', 'CoreBenchmarks.csproj')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $harness
        }
        if ($phase -eq 'before') {
            # BDN builds a fresh executable; put the feature flag in its copied project
            # rather than relying on an MSBuild property from the outer dotnet process.
            [xml]$projectXml = Get-Content -LiteralPath "$harness/CoreBenchmarks.csproj"
            $projectXml.SelectSingleNode('/Project/PropertyGroup/CoreSpanExperiment').InnerText = 'false'
            $projectXml.Save("$harness/CoreBenchmarks.csproj")
        }
    }
    [ordered]@{
        BaselineCommit = $base; WorkingHead = $head; WorkingChanges = @(git status --short)
        CapturedUtc = [DateTime]::UtcNow.ToString('O'); Iterations = $Iterations; Launches = $Launches
        HarnessSha256 = (Get-FileHash "$PSScriptRoot/Program.cs" -Algorithm SHA256).Hash
        DotnetInfo = @(dotnet --info)
    } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$output/provenance.json" -Encoding utf8
    foreach ($phase in @('before', 'after')) {
        $projectPath = "$output/$phase-src/Tools/CoreBenchmarks/CoreBenchmarks.csproj"
        Write-Host "Benchmarking $phase; log: $output/$phase.log"
        dotnet run --project $projectPath -c Release -- --filter '*' --job short --iterationCount $Iterations --launchCount $Launches --warmupCount 3 --iterationTime 250 --exporters FullJSON Markdown --artifacts "$output/$phase" > "$output/$phase.log" 2>&1
        if ($LASTEXITCODE -ne 0) { Get-Content "$output/$phase.log" -Tail 30; throw "$phase benchmark run failed." }
        # BDN can return exit code zero for an unsuccessful individual benchmark.
        $reports = @(Get-ChildItem "$output/$phase/results/*-report-full.json")
        if ($reports.Count -ne 6) { throw "Expected six benchmark reports for $phase." }
        $cases = @($reports | ForEach-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).Benchmarks })
        $expected = if ($phase -eq 'before') { 9 } else { 13 }
        if ($cases.Count -ne $expected -or @($cases | Where-Object { $null -eq $_.Statistics }).Count) {
            throw "Missing or unsuccessful benchmark cases for $phase."
        }
    }
    Write-Host "Comparison complete: $output"
} finally { Pop-Location }
