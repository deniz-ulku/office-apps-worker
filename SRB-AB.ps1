<#
    SRB-AB.ps1  -  A/B two SRBMiner builds. Steady-state, not warm-up.

    v2 changes:
      * default 300 s per build, not 75 - SRBMiner ramps for minutes
      * prints the last samples of each run so you can SEE the plateau
      * warns if the tail is still rising (measurement too short)
      * pins the power limit for both runs so neither is starved differently

    Usage:
      powershell -NoProfile -ExecutionPolicy Bypass -File SRB-AB.ps1
      powershell -NoProfile -ExecutionPolicy Bypass -File SRB-AB.ps1 -Seconds 420
      powershell -NoProfile -ExecutionPolicy Bypass -File SRB-AB.ps1 -PowerLimit 240
#>
param(
    [int]$Seconds = 300,
    [int]$PowerLimit = 0
)

$ErrorActionPreference = 'SilentlyContinue'
$out = Join-Path $env:TEMP 'srb-ab.txt'
Remove-Item $out -Force
function W($s) { Add-Content -LiteralPath $out -Value $s -Encoding UTF8; Write-Host $s }

$wallet = 'prl1p9ua7ny7ggllrq6tmh9ssusktv43tp90ty6359c7qujh5u2mheeesrz5wzx'
$pool   = 'prl-eu.kryptex.network:7048'
$base   = Join-Path $env:TEMP 'srb-ab'

W ('=== SRBMiner A/B (steady state)  ' + (Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + ' ===')
W ('  duration per build : ' + $Seconds + ' s')

$running = @(Get-Process SRBMiner-MULTI -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    W ('  a miner is already running (pids ' + (($running | ForEach-Object { $_.Id }) -join ',') + ') - stop it first')
    exit 1
}

$origPl = 0
if ($PowerLimit -gt 0) {
    $origPl = [double]((nvidia-smi --query-gpu=power.limit --format=csv,noheader,nounits) -join '')
    nvidia-smi -i 0 -rgc | Out-Null
    nvidia-smi -i 0 -pl $PowerLimit | Out-Null
    W ('  power limit pinned to ' + $PowerLimit + ' W (was ' + $origPl + ')')
} else {
    W ('  power limit left at ' + ((nvidia-smi --query-gpu=power.limit --format=csv,noheader) -join ''))
}

$builds = @(
    @{ Tag = '3.8.0'; Dir = 'SRBMiner-Multi-3-8-0'; Md5 = 'ca9f61fad66d1b4c7b9daf867baaa4c5' },
    @{ Tag = '3.9.4'; Dir = 'SRBMiner-Multi-3-9-4'; Md5 = '7791ec2daa5d8e6f1ba3dd76dba80dbe' }
)

foreach ($b in $builds) {
    $exe = Join-Path $base ($b.Dir + '\SRBMiner-MULTI.exe')
    if (Test-Path $exe) { W ('  ' + $b.Tag + ' already unpacked'); continue }
    $v   = $b.Tag -replace '\.', '-'
    $url = 'https://github.com/doktor83/SRBMiner-Multi/releases/download/' + $b.Tag + '/SRBMiner-Multi-' + $v + '-win64.zip'
    $zip = Join-Path $base ($b.Tag + '.zip')
    New-Item -ItemType Directory -Force -Path $base | Out-Null
    W ('  downloading ' + $b.Tag + ' ...')
    try {
        $wc = New-Object System.Net.WebClient
        $wc.Headers.Add('User-Agent', 'ab')
        $wc.DownloadFile($url, $zip)
        $wc.Dispose()
    } catch { W ('    FAILED: ' + $_.Exception.Message); exit 1 }
    $md5 = (Get-FileHash -LiteralPath $zip -Algorithm MD5).Hash.ToLower()
    W ('    md5 ' + $md5 + '   match=' + ($md5 -eq $b.Md5))
    if ($md5 -ne $b.Md5) { W '    fingerprint mismatch - aborting'; exit 1 }
    try {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($zip, $base)
    } catch { W ('    extract failed: ' + $_.Exception.Message); exit 1 }
    Remove-Item $zip -Force
}

function Measure-Build([string]$tag, [string]$dir) {
    $exe = Join-Path $base ($dir + '\SRBMiner-MULTI.exe')
    $log = Join-Path $base ('run-' + $tag + '.log')
    Remove-Item $log -Force

    $a = @('--algorithm-gpu', 'pearlhash', '--pool', $pool, '--wallet', $wallet,
           '--worker', 'ABTEST', '--password', 'x', '--disable-cpu',
           '--log-file', $log, '--log-file-mode', '0')

    $p = Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory (Split-Path $exe) -PassThru -WindowStyle Hidden
    W ('  running ' + $tag + ' for ' + $Seconds + ' s ...')
    Start-Sleep -Seconds $Seconds

    $samples = @()
    if (Test-Path $log) {
        $txt = Get-Content -LiteralPath $log -Raw
        foreach ($m in [regex]::Matches($txt, '\[(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)\]\s+Total:\s+([\d\.]+)\s+([KMGTP])H/s\s+\[P:([\d\.]+)W')) {
            $v = [double]::Parse($m.Groups[2].Value, [Globalization.CultureInfo]::InvariantCulture)
            $mult = switch ($m.Groups[3].Value) { 'K' { 1e3 } 'M' { 1e6 } 'G' { 1e9 } 'T' { 1e12 } 'P' { 1e15 } default { 1 } }
            $samples += [pscustomobject]@{
                Time = $m.Groups[1].Value.Substring(11)
                TH   = [math]::Round(($v * $mult) / 1e12, 2)
                Watt = [double]::Parse($m.Groups[4].Value, [Globalization.CultureInfo]::InvariantCulture)
            }
        }
    }

    Stop-Process -Id $p.Id -Force
    Get-Process SRBMiner-MULTI | Stop-Process -Force
    Start-Sleep -Seconds 5

    if ($samples.Count -eq 0) { W ('  ' + $tag + ' : NO SAMPLES'); return $null }

    # ramp trace - last 10 points
    W ('  ' + $tag + ' ramp (last 10 samples):')
    foreach ($s in ($samples | Select-Object -Last 10)) { W ('     ' + $s.Time + '  ' + $s.TH + ' TH/s  ' + [math]::Round($s.Watt,0) + ' W') }

    # steady state = median of the final third, which kills single-sample spikes
    $tailCount = [Math]::Max(3, [int]($samples.Count / 3))
    $tail = $samples | Select-Object -Last $tailCount
    $median = ($tail | Sort-Object TH | Select-Object -Index ([int]($tailCount / 2))).TH
    $last   = $samples[-1].TH
    $rising = if ($samples.Count -ge 3) {
        ($samples[-1].TH -gt $samples[-3].TH * 1.02)
    } else { $false }

    W ('  {0} : steady {1} TH/s   last {2} TH/s   at {3} W   samples {4}' -f $tag, $median, $last, [math]::Round($samples[-1].Watt,0), $samples.Count)
    if ($rising) { W ('  WARNING: ' + $tag + ' was STILL RISING at the end - re-run with a larger -Seconds') }
    return $median
}

W ''
$a = Measure-Build '3.8.0' 'SRBMiner-Multi-3-8-0'
W ''
$b = Measure-Build '3.9.4' 'SRBMiner-Multi-3-9-4'

W ''
if ($a -and $b -and $a -gt 0) {
    $pct = [math]::Round((($b - $a) / $a) * 100, 1)
    W ('  delta : ' + $(if ($pct -ge 0) { '+' } else { '' }) + $pct + '%   (steady-state medians)')
    if ($b -gt $a * 1.02)      { W '  VERDICT: 3.8.0 clearly wins' }
    elseif ($a -gt $b * 1.02)  { W '  VERDICT: 3.7.6 clearly wins - stay' }
    else                       { W '  VERDICT: within noise - no reason to switch' }
} else {
    W '  VERDICT: inconclusive - check the run logs in %TEMP%\srb-ab\'
}

if ($PowerLimit -gt 0 -and $origPl -gt 0) {
    nvidia-smi -i 0 -pl ([int]$origPl) | Out-Null
    W ('  power limit restored to ' + $origPl)
}
W ('  nothing left running: ' + (@(Get-Process SRBMiner-MULTI -ErrorAction SilentlyContinue).Count -eq 0))
W '=== done ==='
