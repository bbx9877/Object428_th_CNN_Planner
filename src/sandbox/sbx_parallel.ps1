param(
    [string]$Tag = "sbx_par",
    [string]$Seeds = "30001,30002,30003,30004,30005,30006,30007,30008,30009,30010,30011,30012",
    [int]$Workers = 4,
    [int]$Difficulty = 3,
    [string]$CfgPath = "C:\touhou\cfg\lunatic.cfg",
    [string]$BotExe = "C:\touhou\BotItems86.exe",
    [string]$GameExe = "G:\th07dev\game_kbd\th07.exe",
    [string]$DllPath = "C:\touhou\sandbox\Th07Sandbox.dll",
    [string]$InjectExe = "C:\touhou\sandbox\SbxInject.exe",
    [string]$FastBootExe = "C:\touhou\FastBoot.exe",
    [int]$Lag = 0,
    [int]$PresentEvery = 600,
    [int]$Pv3Fast = 1,
    [int]$PinMult = 0,
    [int]$Salog = 0,
    [int]$CurveStat = 0,
    [int]$TimeoutSec = 480,
    [string]$ExtraArgs = "",
    [string]$RecDir = "",
    [int]$RecStride = 2
)

$ErrorActionPreference = "Stop"

# Iron Rule 1: verify pristine th07.exe MD5 before touching anything
$wantMd5 = "0126AFCE1E805370D36C3482445E98DA"
$gotMd5 = (Get-FileHash -Algorithm MD5 -Path $GameExe).Hash.ToUpper()
if ($gotMd5 -ne $wantMd5) {
    throw "PRISTINE_MD5_MISMATCH_PRE: expected $wantMd5 got $gotMd5"
}

if (-not (Test-Path $BotExe)) { throw "BOT_NOT_FOUND: $BotExe" }
if (-not (Test-Path $DllPath)) { throw "DLL_NOT_FOUND: $DllPath" }
if (-not (Test-Path $InjectExe)) { throw "INJECT_NOT_FOUND: $InjectExe" }
if (-not (Test-Path $FastBootExe)) { throw "FASTBOOT_NOT_FOUND: $FastBootExe" }

# Win32 helper for P-core affinity discovery + EcoQoS disable + process priority
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class SbxProcTune {
    const uint PROCESS_SET_INFORMATION = 0x0200;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const int ProcessPowerThrottling = 4;
    const uint EXECUTION_SPEED = 0x1;
    const uint IGNORE_TIMER_RESOLUTION = 0x4;
    const uint HIGH_PRIORITY_CLASS = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    struct POWER_THROTTLING_STATE { public uint Version; public uint ControlMask; public uint StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessInformation(IntPtr h, int cls, ref POWER_THROTTLING_STATE info, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessAffinityMask(IntPtr h, UIntPtr mask);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetPriorityClass(IntPtr h, uint prio);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemCpuSetInformation(IntPtr info, uint bufLen, out uint retLen, IntPtr proc, uint flags);

    public static ulong[] GetPCoreMasks() {
        uint len = 0;
        GetSystemCpuSetInformation(IntPtr.Zero, 0, out len, IntPtr.Zero, 0);
        if (len == 0) return new ulong[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL };
        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try {
            if (!GetSystemCpuSetInformation(buf, len, out len, IntPtr.Zero, 0))
                return new ulong[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL };
            int maxEff = 0;
            var entries = new List<Tuple<int, int, int>>();
            int off = 0;
            while (off < (int)len) {
                int sz = Marshal.ReadInt32(buf, off);
                if (sz <= 0) break;
                int lp = Marshal.ReadByte(buf, off + 14);
                int core = Marshal.ReadByte(buf, off + 15);
                int eff = Marshal.ReadByte(buf, off + 18);
                if (eff > maxEff) maxEff = eff;
                entries.Add(Tuple.Create(lp, core, eff));
                off += sz;
            }
            var coreMasks = new SortedDictionary<int, ulong>();
            foreach (var e in entries) {
                if (e.Item3 == maxEff && e.Item1 < 64) {
                    ulong cur = 0;
                    coreMasks.TryGetValue(e.Item2, out cur);
                    coreMasks[e.Item2] = cur | (1UL << e.Item1);
                }
            }
            if (coreMasks.Count == 0) return new ulong[] { 0x3UL, 0xCUL, 0x30UL, 0xC0UL };
            var res = new ulong[coreMasks.Count];
            int idx = 0;
            foreach (var kv in coreMasks) res[idx++] = kv.Value;
            return res;
        } finally {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static bool TuneProcess(int pid, ulong affinityMask) {
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try {
            var st = new POWER_THROTTLING_STATE();
            st.Version = 1;
            st.ControlMask = EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION;
            st.StateMask = 0;
            SetProcessInformation(h, ProcessPowerThrottling, ref st, Marshal.SizeOf(typeof(POWER_THROTTLING_STATE)));
            SetPriorityClass(h, HIGH_PRIORITY_CLASS);
            if (affinityMask != 0) SetProcessAffinityMask(h, (UIntPtr)affinityMask);
            return true;
        } finally {
            CloseHandle(h);
        }
    }
}
"@

function Cleanup-AllProcs {
    $botNames = @("th07", "Menu", "FastBoot", "BotItems80", "BotItems81", "BotItems82", "BotItems83", "BotItems84", "BotItems85", "BotItems86", "BotItems87", "BotItems88", "BotItems89", "BotItems90")
    Get-Process -Name $botNames -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
}

function Stop-WorkerSlot($slot) {
    if ($null -eq $slot) { return }
    if ($null -ne $slot.BotProc) {
        try { if (-not $slot.BotProc.HasExited) { $slot.BotProc.Kill() } } catch {}
    }
    if ($slot.GamePid -gt 0) {
        try { Stop-Process -Id $slot.GamePid -Force -ErrorAction SilentlyContinue } catch {}
    }
}

function Parse-RunLog($seed, $logPath, $wallSec, $timedOut) {
    $cleared = $false; $stg = "?"; $deaths = "?"; $lives = "?"; $bombs = "?"; $db1 = 0; $db0 = 0
    $score = 0; $graze = 0; $collectPct = "?"; $maxPow = "?"
    $fps = 0; $missed = 0; $frames = 0
    $pv3Ms = "?"; $fastHits = "?"; $rescueWins = "?"
    $c2Err = "-"; $dllCalc = "?"; $dllPack = "?"; $dllWait = "?"; $botRead = "?"; $botWait = "?"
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
                $mStg = [regex]::Match($ln, "stage=(\d+)")
                $mFs  = [regex]::Match($ln, "fs=(\d+)")
                if ($mStg.Success -and $mFs.Success) { $hotspots += ("S{0}:DEATH@{1}" -f $mStg.Groups[1].Value, $mFs.Groups[1].Value) }
            }
            elseif ($ln.StartsWith("DONE ")) {
                if ($ln -match "stage=(\d+)") { $stg = $Matches[1] }
                if ($ln -match "deaths=(\d+)") { $deaths = $Matches[1] }
                if ($ln -match "lives=(\d+)") { $lives = $Matches[1] }
                if ($ln -match "bombsUsed=(\d+)") { $bombs = $Matches[1] }
                if ($ln -match "maxPower=([0-9.]+)") { $maxPow = $Matches[1] }
                if ($ln -match "score=(\d+)") { $score = [int64]$Matches[1] }
                if ($ln -match "graze=(\d+)") { $graze = [int]$Matches[1] }
                if ($ln -match "collect=([0-9.]+%)") { $collectPct = $Matches[1] }
                if ($ln -match "gameFps=(\d+)") { $fps = [int]$Matches[1] }
                if ($ln -match "missedGameFrames=(\d+)") { $missed = [int]$Matches[1] }
                if ($ln -match "decisions=(\d+)") { $frames = [int]$Matches[1] }
            }
            elseif ($ln.StartsWith("PLANNERV3 ")) {
                if ($ln -match "msPerCall=([0-9.]+)") { $pv3Ms = $Matches[1] }
                if ($ln -match "fastHits=(\d+)") { $fastHits = $Matches[1] }
                if ($ln -match "rescueWins=(\d+)") { $rescueWins = $Matches[1] }
            }
            elseif ($ln.StartsWith("C2STAT ")) {
                if ($ln -match "meanErr=([0-9.]+)") { $c2Err = $Matches[1] }
            }
            elseif ($ln.StartsWith("SBXSTAT ")) {
                if ($ln -match "frames=(\d+)") { $frames = [int]$Matches[1] }
                if ($ln -match "dllCalcMs=([0-9.]+)") { $dllCalc = $Matches[1] }
                if ($ln -match "dllPackMs=([0-9.]+)") { $dllPack = $Matches[1] }
                if ($ln -match "dllWaitMs=([0-9.]+)") { $dllWait = $Matches[1] }
                if ($ln -match "botReadMs=([0-9.]+)") { $botRead = $Matches[1] }
                if ($ln -match "botWaitMs=([0-9.]+)") { $botWait = $Matches[1] }
            }
        }
    }
    $res = if ($timedOut) { "TIMEOUT(S$stg)" }
    elseif ($cleared) {
        if ($deaths -eq "0" -and $bombs -eq "0") { "LNN" }
        elseif ($deaths -eq "0") { "0-death 1CC" }
        else { "1CC" }
    } else { "FAIL(S$stg)" }

    $hotStr = if ($hotspots.Count -gt 0) { ($hotspots -join ", ") } else { "-" }
    return [PSCustomObject]@{
        Seed = [int]$seed; Result = $res; Cleared = $cleared; Stg = $stg;
        Deaths = $deaths; Lives = $lives; BombsRaw = $bombs; Db1 = $db1; Db0 = $db0;
        Bombs = "$bombs($db1/$db0)"; Score = $score; Graze = $graze; Collect = $collectPct;
        MaxPow = $maxPow; FPS = $fps; Frames = $frames; Missed = $missed;
        WallS = [Math]::Round($wallSec, 1); PV3ms = $pv3Ms; FastHits = $fastHits; Rescue = $rescueWins;
        CalcMs = $dllCalc; PackMs = $dllPack; ReadMs = $botRead; WaitMs = $botWait; C2Err = $c2Err;
        Hotspots = $hotStr; HotList = $hotspots; Log = (Split-Path $logPath -Leaf)
    }
}

$pCoreMasks = [SbxProcTune]::GetPCoreMasks()
if ($Workers -lt 1) { $Workers = 1 }
if ($Workers -gt $pCoreMasks.Length) { $Workers = $pCoreMasks.Length }

$runDir = "C:\touhou\runs"
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
$seedQueue = New-Object System.Collections.Generic.Queue[string]
foreach ($s in ($Seeds -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })) {
    $seedQueue.Enqueue($s)
}
$totalSeeds = $seedQueue.Count

# Copy cfg once cleanly before launching any concurrent workers
Cleanup-AllProcs
$dstCfg = Join-Path (Split-Path $GameExe -Parent) "th07.cfg"
if (Test-Path $CfgPath) { Copy-Item -Path $CfgPath -Destination $dstCfg -Force }

$extraTokens = @()
if ($ExtraArgs.Trim() -ne "") {
    $extraTokens = $ExtraArgs.Trim() -split '\s+'
}

$maskDesc = ($pCoreMasks[0..($Workers - 1)] | ForEach-Object { "0x{0:X}" -f $_ }) -join ","
Write-Host ("=== SBX_PARALLEL Tag={0} Bot={1} Workers={2} Masks=[{3}] Seeds={4} Lag={5} Pv3Fast={6} PresentEvery={7} CurveStat={8} Salog={9} ===" -f
    $Tag, (Split-Path $BotExe -Leaf), $Workers, $maskDesc, $totalSeeds, $Lag, $Pv3Fast, $PresentEvery, $CurveStat, $Salog)

$slots = New-Object object[] $Workers
$results = New-Object System.Collections.Generic.List[object]
$swAll = [System.Diagnostics.Stopwatch]::StartNew()
$lastDash = [System.Diagnostics.Stopwatch]::StartNew()

try {
    while ($seedQueue.Count -gt 0 -or @($slots | Where-Object { $null -ne $_ }).Count -gt 0) {
        # 1. Fill any idle worker slot (serialized FastBoot --nokill + SbxInject to keep g_Mutex race-free)
        for ($w = 0; $w -lt $Workers; $w++) {
            if ($null -eq $slots[$w] -and $seedQueue.Count -gt 0) {
                $seed = $seedQueue.Dequeue()
                $mask = $pCoreMasks[$w]
                $ts = Get-Date -Format "MMdd_HHmmss"
                $logPath = Join-Path $runDir ("{0}_s{1}_{2}.log" -f $Tag, $seed, $ts)

                $gpid = -1
                $bootOk = $false
                for ($try = 1; $try -le 2; $try++) {
                    $bootOut = & $FastBootExe --nokill --game $GameExe --difficulty $Difficulty --cfg $CfgPath 2>&1
                    $bootText = ($bootOut | Out-String)
                    $mPid = [regex]::Match($bootText, "FASTBOOT_OK.*pid=(\d+)")
                    if ($mPid.Success) {
                        $gpid = [int]$mPid.Groups[1].Value
                        $injOut = & $InjectExe $gpid $DllPath 2>&1
                        if ($LASTEXITCODE -eq 0) {
                            $bootOk = $true
                            break
                        } else {
                            Write-Host ("  [W{0}] s{1} INJECT_FAIL try={2}: {3}" -f $w, $seed, $try, ($injOut | Out-String).Trim())
                            try { Stop-Process -Id $gpid -Force -ErrorAction SilentlyContinue } catch {}
                            $gpid = -1
                        }
                    } else {
                        Write-Host ("  [W{0}] s{1} FASTBOOT_FAIL try={2}: {3}" -f $w, $seed, $try, $bootText.Trim())
                    }
                    Start-Sleep -Milliseconds 500
                }

                if (-not $bootOk) {
                    $results.Add([PSCustomObject]@{
                        Seed = [int]$seed; Result = "BOOT_FAIL"; Cleared = $false; Stg = "?";
                        Deaths = "?"; Lives = "?"; BombsRaw = "?"; Db1 = 0; Db0 = 0; Bombs = "?(0/0)";
                        Score = 0; Graze = 0; Collect = "?"; MaxPow = "?"; FPS = 0; Frames = 0; Missed = 0;
                        WallS = 0.0; PV3ms = "?"; FastHits = "?"; Rescue = "?";
                        CalcMs = "?"; PackMs = "?"; ReadMs = "?"; WaitMs = "?"; C2Err = "-";
                        Hotspots = "BOOT_FAIL"; HotList = @(); Log = "-"
                    })
                    continue
                }

                # Tune th07.exe: dedicated P-core mask + High priority + EcoQoS off
                [SbxProcTune]::TuneProcess($gpid, $mask) | Out-Null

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
                    "--salog", "$Salog",
                    "--p", "salogDepth=120",
                    "--fixseed", "$seed",
                    "--seedat", "30",
                    "--log", $logPath
                )
                if ($CurveStat -ne 0) { $botArgs += "--curvestat" }
                if ($PinMult -ne 0) { $botArgs += "--pinmult" }
                if ($RecDir.Trim() -ne "") {
                    New-Item -ItemType Directory -Force -Path $RecDir | Out-Null
                    $recFile = Join-Path $RecDir ("{0}_s{1}.trec" -f $Tag, $seed)
                    $botArgs += @("--recbin", $recFile, "--recstride", "$RecStride")
                }
                if ($extraTokens.Count -gt 0) { $botArgs += $extraTokens }

                $swSlot = [System.Diagnostics.Stopwatch]::StartNew()
                $bproc = Start-Process -FilePath $BotExe -ArgumentList $botArgs -PassThru -NoNewWindow
                [SbxProcTune]::TuneProcess($bproc.Id, $mask) | Out-Null

                $slots[$w] = [PSCustomObject]@{
                    SlotIdx = $w; Seed = $seed; GamePid = $gpid; BotProc = $bproc;
                    LogPath = $logPath; Sw = $swSlot; Mask = $mask
                }
                Write-Host ("[{0}] [W{1} mask=0x{2:X}] Started seed={3} gpid={4} bpid={5}" -f
                    (Get-Date -Format "HH:mm:ss"), $w, $mask, $seed, $gpid, $bproc.Id)
            }
        }

        # 2. Poll active worker slots for completion or timeout
        $anyFinished = $false
        for ($w = 0; $w -lt $Workers; $w++) {
            $sl = $slots[$w]
            if ($null -eq $sl) { continue }
            $timedOut = $false
            $done = $false
            if ($sl.BotProc.HasExited) {
                $done = $true
            } elseif ($sl.Sw.Elapsed.TotalSeconds -ge $TimeoutSec) {
                $done = $true
                $timedOut = $true
                Write-Host ("[{0}] [W{1}] TIMEOUT seed={2} after {3}s" -f (Get-Date -Format "HH:mm:ss"), $w, $sl.Seed, $TimeoutSec)
            }
            if ($done) {
                $sl.Sw.Stop()
                Stop-WorkerSlot $sl
                Start-Sleep -Milliseconds 150
                $row = Parse-RunLog $sl.Seed $sl.LogPath $sl.Sw.Elapsed.TotalSeconds $timedOut
                $results.Add($row)
                $slots[$w] = $null
                $anyFinished = $true
                Write-Host ("[{0}] [W{1}] DONE s{2}: {3} stg={4} d={5} L={6} b={7} score={8:N0} grz={9} col={10} fps={11} wall={12}s pv3={13}ms rd={14}ms hot=[{15}]" -f
                    (Get-Date -Format "HH:mm:ss"), $w, $row.Seed, $row.Result, $row.Stg, $row.Deaths, $row.Lives, $row.Bombs,
                    $row.Score, $row.Graze, $row.Collect, $row.FPS, $row.WallS, $row.PV3ms, $row.ReadMs, $row.Hotspots)
            }
        }

        # 3. Periodic live dashboard
        if ($lastDash.Elapsed.TotalSeconds -ge 15) {
            $act = @()
            for ($w = 0; $w -lt $Workers; $w++) {
                if ($null -ne $slots[$w]) {
                    $act += ("W{0}:s{1}({2:F0}s)" -f $w, $slots[$w].Seed, $slots[$w].Sw.Elapsed.TotalSeconds)
                }
            }
            if ($act.Count -gt 0) {
                Write-Host ("[{0}] Progress {1}/{2} | Active: {3}" -f (Get-Date -Format "HH:mm:ss"), $results.Count, $totalSeeds, ($act -join " "))
            }
            $lastDash.Restart()
        }

        if (-not $anyFinished) { Start-Sleep -Milliseconds 500 }
    }
}
finally {
    for ($w = 0; $w -lt $Workers; $w++) { Stop-WorkerSlot $slots[$w] }
    Cleanup-AllProcs
}

$swAll.Stop()
$sorted = $results | Sort-Object Seed

# Aggregate statistics
$nTotal = $sorted.Count
$nLnn = @($sorted | Where-Object { $_.Result -eq "LNN" }).Count
$nZeroDeath = @($sorted | Where-Object { $_.Cleared -and $_.Deaths -eq "0" }).Count
$nClear = @($sorted | Where-Object { $_.Cleared }).Count
$totDb1 = ($sorted | Measure-Object -Property Db1 -Sum).Sum
$totDb0 = ($sorted | Measure-Object -Property Db0 -Sum).Sum
$totBombs = $totDb1 + $totDb0
$totFrames = ($sorted | Measure-Object -Property Frames -Sum).Sum
$effFps = if ($swAll.Elapsed.TotalSeconds -gt 0) { [Math]::Round($totFrames / $swAll.Elapsed.TotalSeconds, 0) } else { 0 }
$validScores = @($sorted | Where-Object { $_.Score -gt 0 } | Select-Object -ExpandProperty Score | Sort-Object)
$meanScore = if ($validScores.Count -gt 0) { [Math]::Round(($validScores | Measure-Object -Average).Average, 0) } else { 0 }
$medScore = if ($validScores.Count -gt 0) { $validScores[[int]($validScores.Count / 2)] } else { 0 }
$minScore = if ($validScores.Count -gt 0) { $validScores[0] } else { 0 }
$maxScore = if ($validScores.Count -gt 0) { $validScores[$validScores.Count - 1] } else { 0 }
$validGraze = @($sorted | Where-Object { $_.Graze -gt 0 } | Select-Object -ExpandProperty Graze | Sort-Object)
$meanGraze = if ($validGraze.Count -gt 0) { [Math]::Round(($validGraze | Measure-Object -Average).Average, 0) } else { 0 }
$medGraze = if ($validGraze.Count -gt 0) { $validGraze[[int]($validGraze.Count / 2)] } else { 0 }
$meanFps = if ($nTotal -gt 0) { [Math]::Round(($sorted | Measure-Object -Property FPS -Average).Average, 0) } else { 0 }

# Hotspot census
$hotCounts = @{}
foreach ($r in $sorted) {
    foreach ($h in $r.HotList) {
        if ($hotCounts.ContainsKey($h)) { $hotCounts[$h]++ } else { $hotCounts[$h] = 1 }
    }
}
$hotSummary = if ($hotCounts.Count -gt 0) {
    ($hotCounts.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { "{0}x{1}" -f $_.Key, $_.Value }) -join ", "
} else { "NONE" }

$repPath = Join-Path $runDir ("{0}_summary.md" -f $Tag)
$md = @()
$md += "# Parallel Sandbox Sweep Report: $Tag"
$md += ""
$md += "- Bot: ``$(Split-Path $BotExe -Leaf)`` | Workers: $Workers (Masks: ``$maskDesc``) | Seeds: $nTotal"
$md += "- Config: Lag=$Lag, Pv3Fast=$Pv3Fast, PinMult=$PinMult, PresentEvery=$PresentEvery, CurveStat=$CurveStat, Salog=$Salog"
if ($ExtraArgs.Trim() -ne "") { $md += "- ExtraArgs: ``$ExtraArgs``" }
$md += ("- **Aggregate**: LNN=**{0}/{1} ({2:P1})** | 0-Death 1CC={3}/{1} | Clear={4}/{1} | Bombs=**{5}** (db1={6}, db0={7})" -f
    $nLnn, $nTotal, ($(if ($nTotal -gt 0) { $nLnn / $nTotal } else { 0 })), $nZeroDeath, $nClear, $totBombs, $totDb1, $totDb0)
$md += ("- **Scoring**: MeanScore=**{0:N0}** | Median={1:N0} | Min={2:N0} | Max={3:N0} | MeanGraze=**{4:N0}** (Median={5:N0})" -f
    $meanScore, $medScore, $minScore, $maxScore, $meanGraze, $medGraze)
$md += ("- **Throughput**: Wall=**{0:F1}s** | TotalFrames={1:N0} | AggregateEffectiveFPS=**{2:N0}** | MeanWorkerFPS={3:N0}" -f
    $swAll.Elapsed.TotalSeconds, $totFrames, $effFps, $meanFps)
$md += ("- **Hotspots**: {0}" -f $hotSummary)
$md += ""
$md += "| Seed | Result | Stg | Deaths | Lives | Bombs(db1/db0) | Score | Graze | Collect | FPS | Wall(s) | PV3(ms) | Calc(ms) | Read(ms) | Rescue | Hotspots |"
$md += "|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|"
foreach ($r in $sorted) {
    $md += ("| {0} | {1} | {2} | {3} | {4} | {5} | {6:N0} | {7:N0} | {8} | {9} | {10} | {11} | {12} | {13} | {14} | {15} |" -f
        $r.Seed, $r.Result, $r.Stg, $r.Deaths, $r.Lives, $r.Bombs, $r.Score, $r.Graze, $r.Collect,
        $r.FPS, $r.WallS, $r.PV3ms, $r.CalcMs, $r.ReadMs, $r.Rescue, $r.Hotspots)
}
$md -join "`r`n" | Set-Content -Path $repPath -Encoding UTF8

# Post-sweep integrity & hygiene verification
$postMd5 = (Get-FileHash -Algorithm MD5 -Path $GameExe).Hash.ToUpper()
$left = @(Get-Process -Name th07, Menu, FastBoot, BotItems84, BotItems85, BotItems86 -ErrorAction SilentlyContinue).Count

Write-Host ""
Write-Host ("=== SUMMARY {0}: LNN={1}/{2} | 0-Death={3}/{2} | Bombs={4}({5}/{6}) | MeanScore={7:N0} | MeanGraze={8:N0} | EffFPS={9} | Wall={10:F1}s ===" -f
    $Tag, $nLnn, $nTotal, $nZeroDeath, $totBombs, $totDb1, $totDb0, $meanScore, $meanGraze, $effFps, $swAll.Elapsed.TotalSeconds)
Write-Host ("HOTSPOTS: {0}" -f $hotSummary)
Write-Host ("REPORT_WRITTEN: {0}" -f $repPath)
Write-Host ("POST_MD5={0} MATCH={1} LEFTOVER_PROCS={2}" -f $postMd5, ($postMd5 -eq $wantMd5), $left)
if ($postMd5 -ne $wantMd5) { throw "PRISTINE_MD5_MISMATCH_POST!" }
