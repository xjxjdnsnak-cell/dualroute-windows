# Run from a clean Windows x64 build of the smoke client. Loopback HTTP only.
# The CSV paths must be new. Output remains under bin for local review.
param([ValidateSet("all","core","old","sha","long","idle","mirror")][string]$Group = "all")
$ErrorActionPreference = "Stop"
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    if (!(Test-Path -LiteralPath bin/DualRoute.Smoke.exe)) { throw "Build with ./build.ps1 -Smoke first" }
    $out = (New-Item -ItemType Directory -Path ("bin/fast-" + [guid]::NewGuid().ToString("N"))).FullName
    Write-Output $out

    function Invoke-TransferSeries($name, $seeds, $length, $arms, $reuse, $scenes, $extra) {
        if ($Group -ne "all" -and $Group -ne $name) { return }
        $plan = @("--split", "holdout", "--scenario", $scenes, "--count", $length) + $extra
        $analyze = @("--count", $length, "--scenario", $scenes, "--arms", $arms, "--reuse", $reuse)
        if ($name -eq "old") {
            $plan = @("--legacy-pair")
            $analyze += "--legacy-pair"
        }
        $files = @()
        foreach ($seed in $seeds) {
            $file = Join-Path $out "$name-$seed.csv"
            ./bin/DualRoute.Smoke.exe --adaptive-lab --host-context --arm $arms --reuse $reuse --seed $seed --csv $file @plan
            if ($LASTEXITCODE -ne 0) { throw "Smoke failed $name $seed" }
            Get-Content bin/checks/adaptive-lab.txt | Where-Object { $_ -notmatch '^CSV ' } |
                Set-Content (Join-Path $out "$name-$seed.txt") -Encoding utf8
            $files += $file
        }
        python -I -B checks/AnalyzeAdaptive.py @files @analyze --out (Join-Path $out "$name-report")
        if ($LASTEXITCODE -ne 0) { throw "Analysis failed $name" }
    }

    $primary = @(2341,2473,2557,2687,2797,2887)
    Invoke-TransferSeries core $primary 20 AWGIJKN 1 "healthy,small,pair,fast4,fast6,reverse,drift,intermittent,noexplore,network" @()
    Invoke-TransferSeries old @(3067,3181,3253,3391) 18 AWGIJKN 1 pair @()
    Invoke-TransferSeries sha @(3547,3677,3797) 10 AWGIN both "healthy,pair,sizes" @("--sha")
    Invoke-TransferSeries long @(4127,4261,4373) 60 GJKN 1 "healthy,fast6,reverse,subtle,silent" @()
    Invoke-TransferSeries idle @(5003,5021,5101) 3 AWGN 1 healthy @("--idle-ms",5200)
    Invoke-TransferSeries mirror $primary 5 AWIJKN 1 "healthy,pair,fast4,fast6,noexplore" @("--v4-first")
    $subset = @()
    if ($Group -ne "all") { $subset += $Group }
    python -I -B checks/VerifyFast.py $out @subset | Tee-Object (Join-Path $out "audit.txt")
    if ($LASTEXITCODE -ne 0) { throw "Independent verification failed" }
}
finally { Pop-Location }
