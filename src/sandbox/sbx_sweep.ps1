param(
    [string]$Tag = "sbx84",
    [string]$Seeds = "20261",
    [int]$Difficulty = 3,
    [string]$CfgPath = "C:\touhou\cfg\lunatic.cfg",
    [string]$BotExe = "C:\touhou\BotItems84.exe",
    [string]$GameExe = "G:\th07dev\game_kbd\th07.exe",
    [string]$DllPath = "C:\touhou\sandbox\Th07Sandbox.dll",
    [string]$InjectExe = "C:\touhou\sandbox\SbxInject.exe",
    [string]$FastBootExe = "C:\touhou\FastBoot.exe",
    [int]$Lag = 0,
    [int]$PresentEvery = 600,
    [int]$Pv3Fast = 1,
    [int]$PinMult = 0,
    [int]$Salog = 1,
    [int]$TimeoutSec = 480
)

$ErrorActionPreference = "Stop"

# Iron Rule 1: verify pristine th07.exe MD5 before touching anything
$wantMd5 = "0126AFCE1E805370D36C3482445E98DA"
$gotMd5 = (Get-FileHash -Algorithm MD5 -Path $GameExe).Hash.ToUpper()
if ($gotMd5 -ne $wantMd5) {
    throw "PRISTINE_MD5_MISMATCH: expected $wantMd5 got $gotMd5"
}

function Cleanup-Procs {
    Get-Process th07, Menu, FastBoot, BotItems84, BotItems83, BotItems82, BotItems81, BotItems80 -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
}

$runDir = "C:\touhou\runs"
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
$seedList = $Seeds -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" }
$rows = @()

Write-Host ("=== SBX_SWEEP Tag={0} Seeds={1} Lag={2} Pv3Fast={3} PinMult={4} PresentEvery={5} ===" -f $Tag, $Seeds, $Lag, $Pv3Fast, $PinMult, $PresentEvery)

foreach ($seed in $seedList) {
    Cleanup-Procs
    $ts = Get-Date -Format "MMdd_HHmmss"
    $logPath = Join-Path $runDir ("{0}_s{1}_{2}.log" -f $Tag, $seed, $ts)

    Write-Host ("[{0}] Booting seed={1} ..." -f (Get-Date -Format "HH:mm:ss"), $seed)
    $bootOut = & $FastBootExe --game $GameExe --difficulty $Difficulty --cfg $CfgPath 2>&1
    $bootText = ($bootOut | Out-String)
    $mPid = [regex]::Match($bootText, "FASTBOOT_OK.*pid=(\d+)")
    if (-not $mPid.Success) {
        Write-Host "FASTBOOT_FAIL:"
        Write-Host $bootText
        Cleanup-Procs
        continue
    }
    $gpid = [int]$mPid.Groups[1].Value

    $injOut = & $InjectExe $gpid $DllPath 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Host "INJECT_FAIL: $($injOut | Out-String)"
        Cleanup-Procs
        continue
    }

    $botArgs = @(
        "--sandbox",
        "--sbxlag", "$Lag",
        "--sbxpresent", "$PresentEvery",
        "--pv3fast", "$Pv3Fast",
        "--pid", "$gpid",
        "--frames", "900000",
        "--stopwhenfrozen", "2500",
        "--p", "spawnVel=2",
        "--p", "wallClamp=1",
        "--p", "bottomMargin=90",
        "--p", "aimW=80",
        "--skip", "1",
        "--curvestat",
        "--salog", "$Salog",
        "--p", "salogDepth=120",
        "--fixseed", "$seed",
        "--seedat", "30",
        "--log", $logPath
    )
    if ($PinMult -ne 0) { $botArgs += "--pinmult" }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $BotExe -ArgumentList $botArgs -PassThru -NoNewWindow
    $exited = $proc.WaitForExit($TimeoutSec * 1000)
    $sw.Stop()
    if (-not $exited) {
        Write-Host ("  TIMEOUT after {0}s, killing bot" -f $TimeoutSec)
        try { $proc.Kill() } catch {}
    }
    Cleanup-Procs

    # Parse key telemetry from log
    $cleared = $false; $stg = "?"; $deaths = "?"; $lives = "?"; $bombs = "?"; $db1 = 0; $db0 = 0
    $fps = "?"; $missed = "?"; $pv3Ms = "?"; $c2Err = "?"; $dllCalc = "?"; $dllPack = "?"; $botRead = "?"; $fastHits = "?"
    $hotspots = @()
    if (Test-Path $logPath) {
        $lines = Get-Content $logPath
        foreach ($ln in $lines) {
            if ($ln.StartsWith("CLEARED_STOP ")) { $cleared = $true }
            elseif ($ln.StartsWith("BOMB ")) {
                $mb = [regex]::Match($ln, "db=(\d+).*stage=(\d+)\s+spell=(-?\d+)")
                if ($mb.Success) {
                    $isDb = [int]$mb.Groups[1].Value
                    if ($isDb -eq 1) { $db1++ } else { $db0++ }
                    $spStr = if ($mb.Groups[3].Value -eq "-1") { "stg" } else { "sp$($mb.Groups[3].Value)" }
                    $hotspots += ("S{0}:{1}:db{2}" -f $mb.Groups[2].Value, $spStr, $isDb)
                }
            }
            elseif ($ln.StartsWith("DEATH ")) {
                $md = [regex]::Match($ln, "stage=(\d+).*fs=(\d+)")
                if ($md.Success) { $hotspots += ("S{0}:DEATH@{1}" -f $md.Groups[1].Value, $md.Groups[2].Value) }
            }
            elseif ($ln.StartsWith("DONE ")) {
                if ($ln -match "stage=(\d+)") { $stg = $Matches[1] }
                if ($ln -match "deaths=(\d+)") { $deaths = $Matches[1] }
                if ($ln -match "lives=(\d+)") { $lives = $Matches[1] }
                if ($ln -match "bombsUsed=(\d+)") { $bombs = $Matches[1] }
                if ($ln -match "gameFps=(\d+)") { $fps = $Matches[1] }
                if ($ln -match "missedGameFrames=(\d+)") { $missed = $Matches[1] }
            }
            elseif ($ln.StartsWith("PLANNERV3 ")) {
                if ($ln -match "msPerCall=([0-9.]+)") { $pv3Ms = $Matches[1] }
                if ($ln -match "fastHits=(\d+)") { $fastHits = $Matches[1] }
            }
            elseif ($ln.StartsWith("C2STAT ")) {
                if ($ln -match "meanErr=([0-9.]+)") { $c2Err = $Matches[1] }
            }
            elseif ($ln.StartsWith("SBXSTAT ")) {
                if ($ln -match "dllCalcMs=([0-9.]+)") { $dllCalc = $Matches[1] }
                if ($ln -match "dllPackMs=([0-9.]+)") { $dllPack = $Matches[1] }
                if ($ln -match "botReadMs=([0-9.]+)") { $botRead = $Matches[1] }
            }
        }
    }
    $res = if ($cleared) {
        if ($deaths -eq "0" -and $bombs -eq "0") { "LNN" }
        elseif ($deaths -eq "0") { "0-death 1CC" }
        else { "1CC" }
    } else { "FAIL(S$stg)" }

    $hotStr = if ($hotspots.Count -gt 0) { ($hotspots -join ", ") } else { "-" }
    $row = [PSCustomObject]@{
        Seed = $seed; Result = $res; Stg = $stg; Deaths = $deaths; Lives = $lives;
        Bombs = "$bombs($db1/$db0)"; FPS = $fps; Missed = $missed; WallS = [Math]::Round($sw.Elapsed.TotalSeconds, 1);
        PV3ms = $pv3Ms; FastHits = $fastHits; CalcMs = $dllCalc; PackMs = $dllPack; ReadMs = $botRead; C2Err = $c2Err;
        Hotspots = $hotStr; Log = (Split-Path $logPath -Leaf)
    }
    $rows += $row
    Write-Host ("  => seed={0} {1} stg={2} deaths={3} lives={4} bombs={5}({6}/{7}) fps={8} missed={9} wall={10}s pv3={11}ms calc={12}ms pack={13}ms read={14}ms c2={15}px hot=[{16}]" -f
        $seed, $res, $stg, $deaths, $lives, $bombs, $db1, $db0, $fps, $missed, $row.WallS, $pv3Ms, $dllCalc, $dllPack, $botRead, $c2Err, $hotStr)
}

$repPath = Join-Path $runDir ("{0}_summary.md" -f $Tag)
$md = @()
$md += "# Sandbox Sweep Report: $Tag"
$md += ""
$md += "- Config: Lag=$Lag, Pv3Fast=$Pv3Fast, PinMult=$PinMult, PresentEvery=$PresentEvery, Salog=$Salog"
$md += ""
$md += "| Seed | Result | Stg | Deaths | Lives | Bombs(db1/db0) | FPS | Missed | Wall(s) | PV3(ms) | Calc(ms) | Pack(ms) | Read(ms) | C2Err | Hotspots |"
$md += "|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---|"
foreach ($r in $rows) {
    $md += ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} | {10} | {11} | {12} | {13} | {14} |" -f
        $r.Seed, $r.Result, $r.Stg, $r.Deaths, $r.Lives, $r.Bombs, $r.FPS, $r.Missed, $r.WallS, $r.PV3ms, $r.CalcMs, $r.PackMs, $r.ReadMs, $r.C2Err, $r.Hotspots)
}
$md -join "`r`n" | Set-Content -Path $repPath -Encoding UTF8
Write-Host ("REPORT_WRITTEN: {0}" -f $repPath)
$left = @(Get-Process th07, Menu, FastBoot, BotItems82 -ErrorAction SilentlyContinue).Count
Write-Host ("LEFTOVER_PROCS={0}" -f $left)
