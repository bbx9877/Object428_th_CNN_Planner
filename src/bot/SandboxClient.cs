using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// ---------------------------------------------------------------------------------------
// SandboxClient: 64-bit C# shared-memory lockstep client for 32-bit Th07Sandbox.dll.
// Eliminates the 3.5 MB/frame ReadProcessMemory copy and D3D8 Present bottleneck while
// executing 100% authentic RunCalcChain() logic in strict 1:1 lockstep with the game.
// Struct layouts match C:\touhou\sandbox\Th07Shm.h (Pack = 4) byte-for-byte.
// ---------------------------------------------------------------------------------------
partial class Bot
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    static extern IntPtr OpenFileMappingA(uint dwDesiredAccess, bool bInheritHandle, string lpName);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
    static extern IntPtr OpenEventA(uint dwDesiredAccess, bool bInheritHandle, string lpName);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEvent(IntPtr hEvent);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessInformation(IntPtr hProcess, int cls, ref SbxPowerThrottlingState info, int size);

    [StructLayout(LayoutKind.Sequential)]
    struct SbxPowerThrottlingState { public uint Version; public uint ControlMask; public uint StateMask; }

    const uint FILE_MAP_ALL_ACCESS = 0xF001Fu;
    const uint EVENT_MODIFY_STATE = 0x0002u;
    const uint SYNCHRONIZE_ACCESS = 0x00100000u;
    const int SBX_SYNC_DLL_WAIT = 0x001;
    const int SBX_SYNC_BOT_WAIT = 0x002;
    const int SBX_SYNC_EVENTS = 0x100;
    const uint SBX_MAGIC = 0x54483037u;
    const uint SBX_VERSION = 1u;
    const int SBX_MAX_BULLETS = 1025;
    const int SBX_MAX_C2 = 1024;
    const int SBX_MAX_ENEMIES = 64;
    const int SBX_MAX_TRAIL_ENEMIES = 32;
    const int SBX_MAX_TRAIL_HIST = 96;
    const int SBX_MAX_LASERS = 64;
    const int SBX_MAX_ITEMS = 1100;

    static bool sandboxMode = false;     // --sandbox
    static int sbxInputLag = 0;          // --sbxlag <0|1>: 0=native 60fps 2-frame parity, 1=+1 extra frame
    static int sbxPresentEvery = 0;      // --sbxpresent <N>: 0=pure headless, >0=OrigRender every N frames
    static int sbxSkipSound = 1;         // --sbxsound 1 -> skipSound=0
    static IntPtr sbxMapHandle = IntPtr.Zero;
    static IntPtr sbxViewPtr = IntPtr.Zero;
    static IntPtr sbxReqEvent = IntPtr.Zero;
    static IntPtr sbxAckEvent = IntPtr.Zero;
    static bool sbxUseEvents = false;
    static int sbxLastSeq = 0;
    static int sbxSeedLogged = 0;
    static long sbxWaitTicks = 0;
    static long sbxReadTicks = 0;

    static void SbxDisableSelfEcoQoS()
    {
        try
        {
            var st = new SbxPowerThrottlingState();
            st.Version = 1;
            st.ControlMask = 0x1u | 0x4u; // EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION
            st.StateMask = 0;
            SetProcessInformation(Process.GetCurrentProcess().Handle, 4, ref st, Marshal.SizeOf(typeof(SbxPowerThrottlingState)));
        }
        catch { }
    }

    static unsafe void SbxAtomicOr(int* ptr, int bit)
    {
        while (true)
        {
            int cur = Thread.VolatileRead(ref *ptr);
            int nxt = cur | bit;
            if (cur == nxt) return;
            if (Interlocked.CompareExchange(ref *ptr, nxt, cur) == cur) return;
        }
    }

    static unsafe void SbxAtomicAnd(int* ptr, int mask)
    {
        while (true)
        {
            int cur = Thread.VolatileRead(ref *ptr);
            int nxt = cur & mask;
            if (cur == nxt) return;
            if (Interlocked.CompareExchange(ref *ptr, nxt, cur) == cur) return;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmBullet
    {
        public int slot;
        public ushort state;
        public ushort exFlags;
        public int sp;
        public int c2Idx;
        public float x, y, vx, vy;
        public float hw, hh, vmul;
        public byte bulletH, grazed, pad0, pad1;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmC2Cmd
    {
        public float spd, ang;
        public int dur, loop;
        public uint type;
        public int flag;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    unsafe struct ShmC2
    {
        public int bulletIdx;
        public float angle, speed;
        public ushort moreFlags, pad0;
        public int curCmdIdx;
        public float sprPx;
        public int u0;
        public int u1, d1;
        public float ax, ay;
        public int u2, d2;
        public float dA, dS;
        public int u3, d3;
        public float a3, s3;
        public int maxT3, m3;
        public float s4;
        public int bCnt4, bMax4;
        public ShmC2Cmd cmd0, cmd1, cmd2, cmd3, cmd4;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmEnemy
    {
        public float x, y, vx, vy, hw, hh;
        public byte moveMode, interpEasing, mirror, disableMove;
        public byte trailFlags, hasEx, enFlags, pad1;
        public float velX, velY;
        public float angle, angleVel;
        public float orbitAngle, orbitAngleVel;
        public float speed, accel;
        public float orbitRadius, orbitRadialVel;
        public float interpX, interpY;
        public float interpStartX, interpStartY;
        public int interpTimer, interpStartTime;
        public float rawHx, rawHy;
        public int trailCount, trailInterval;
        public int histSlot;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmLaser
    {
        public int slot;
        public int state, flags, timer;
        public int startTime, hitboxStartTime, duration, endTime, hitboxEndTime;
        public float speed, posx, posy, angle, startOffset, endOffset, startLength, width;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmItem
    {
        public float x, y, vx, vy;
        public byte type, state, onscreen, pad;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct ShmState
    {
        public float px, py, power, lives, bombs, bombsUsed, deaths;
        public int stage, framesThisStage, retries, score, graze, difficulty;
        public int playerState, respawnTimer;
        public int borderState, borderInvuln;
        public int invulnCur;
        public int isBombingNow;
        public float bombMulX, bombMulY;
        public int bossOk;
        public float bossX, bossY;
        public int bossLife, bossMaxLife;
        public int spellFrames, spellIdx, spellSec, spellActive;
        public uint gmFlags;
        public uint frameCount;
        public float effectiveMult;
        public float pHalfLive, pocY, playerSpeed, focusSpeed, speedDiagonal, speedDiagonalFocus;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    unsafe struct Th07SandboxShmHeader
    {
        public uint magic;
        public uint version;
        public int seq;
        public int ack;
        public int headless;
        public int presentEvery;
        public int botAttached;
        public int shutdown;
        public uint inputMask;
        public int inputLag;
        public int wantSeed;
        public int seedAt;
        public int seedAppliedFs;
        public int pinMult;
        public int skipSound;
        public int itemsEvery;

        public int nBullets;
        public int nC2;
        public int nEnemies;
        public int nTrailSlots;
        public int nLasers;
        public int nItems;
        public int c2TailSkip;
        public int syncFlags;

        public ulong framesHeadless;
        public ulong calcQpcTicks;
        public ulong packQpcTicks;
        public ulong waitQpcTicks;
        public ulong qpcFreq;

        public ShmState st;
    }

    // Byte offsets of the array sections after Th07SandboxShmHeader (computed once at attach)
    static int sbxOffBullets, sbxOffC2, sbxOffEnemies, sbxOffTrailX, sbxOffTrailY, sbxOffLasers, sbxOffItems;

    static unsafe bool SbxAttach(int pid)
    {
        // Runtime ABI guard against Th07Shm.h static_asserts
        if (Marshal.SizeOf(typeof(ShmBullet)) != 48 ||
            Marshal.SizeOf(typeof(ShmC2Cmd))  != 24 ||
            Marshal.SizeOf(typeof(ShmC2))     != 216 ||
            Marshal.SizeOf(typeof(ShmEnemy))  != 116 ||
            Marshal.SizeOf(typeof(ShmLaser))  != 68 ||
            Marshal.SizeOf(typeof(ShmItem))   != 20 ||
            Marshal.SizeOf(typeof(ShmState))  != 156 ||
            Marshal.SizeOf(typeof(Th07SandboxShmHeader)) != 292)
        {
            Console.WriteLine("SBX_ABI_ERROR: struct size mismatch!");
            return false;
        }

        int hdrSz = Marshal.SizeOf(typeof(Th07SandboxShmHeader));
        sbxOffBullets = hdrSz;
        sbxOffC2      = sbxOffBullets + SBX_MAX_BULLETS * 48;
        sbxOffEnemies = sbxOffC2      + SBX_MAX_C2 * 216;
        sbxOffTrailX  = sbxOffEnemies + SBX_MAX_ENEMIES * 116;
        sbxOffTrailY  = sbxOffTrailX  + SBX_MAX_TRAIL_ENEMIES * SBX_MAX_TRAIL_HIST * 4;
        sbxOffLasers  = sbxOffTrailY  + SBX_MAX_TRAIL_ENEMIES * SBX_MAX_TRAIL_HIST * 4;
        sbxOffItems   = sbxOffLasers  + SBX_MAX_LASERS * 68;

        string mapName = "Local\\Th07Sandbox_" + pid;
        sbxMapHandle = OpenFileMappingA(FILE_MAP_ALL_ACCESS, false, mapName);
        if (sbxMapHandle == IntPtr.Zero)
        {
            Console.WriteLine("SBX_OPEN_FAIL: " + mapName + " err=" + Marshal.GetLastWin32Error());
            return false;
        }
        sbxViewPtr = MapViewOfFile(sbxMapHandle, FILE_MAP_ALL_ACCESS, 0, 0, UIntPtr.Zero);
        if (sbxViewPtr == IntPtr.Zero)
        {
            Console.WriteLine("SBX_MAP_FAIL err=" + Marshal.GetLastWin32Error());
            CloseHandle(sbxMapHandle);
            sbxMapHandle = IntPtr.Zero;
            return false;
        }

        Th07SandboxShmHeader* h = (Th07SandboxShmHeader*)sbxViewPtr;
        if (h->magic != SBX_MAGIC || h->version != SBX_VERSION)
        {
            Console.WriteLine("SBX_BAD_MAGIC: 0x" + h->magic.ToString("X8") + " v=" + h->version);
            SbxDetach();
            return false;
        }

        // Prevent Windows 11 Thread Director / EcoQoS from parking headless sandbox bot on E-cores
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        SbxDisableSelfEcoQoS();

        // Open event-driven lockstep wakeup handles (zero SMT spin contention & half laptop TDP)
        sbxReqEvent = OpenEventA(SYNCHRONIZE_ACCESS | EVENT_MODIFY_STATE, false, "Local\\Th07SbxReq_" + pid);
        sbxAckEvent = OpenEventA(SYNCHRONIZE_ACCESS | EVENT_MODIFY_STATE, false, "Local\\Th07SbxAck_" + pid);
        sbxUseEvents = (sbxReqEvent != IntPtr.Zero && sbxAckEvent != IntPtr.Zero);

        // Configure sandbox parameters BEFORE turning on botAttached/headless
        h->botAttached = 0;
        h->headless = 0;
        h->shutdown = 0;
        h->presentEvery = sbxPresentEvery;
        h->inputLag = sbxInputLag;
        h->pinMult = pinMult ? 1 : 0;
        h->skipSound = sbxSkipSound;
        h->itemsEvery = 2;
        h->syncFlags = sbxUseEvents ? SBX_SYNC_EVENTS : 0;
        h->inputMask = 0x0001u; // hold Z initially
        if (fixSeed >= 0)
        {
            h->seedAt = seedAt;
            h->seedAppliedFs = -1;
            h->wantSeed = fixSeed;
        }
        else
        {
            h->wantSeed = -1;
        }
        // Reset DLL telemetry counters
        h->framesHeadless = 0;
        h->calcQpcTicks = 0;
        h->packQpcTicks = 0;
        h->waitQpcTicks = 0;

        sbxLastSeq = h->seq;
        h->ack = sbxLastSeq;
        Thread.MemoryBarrier();
        h->botAttached = 1;
        h->headless = 1;
        Thread.MemoryBarrier();
        return true;
    }

    static unsafe void SbxDetach()
    {
        if (sbxViewPtr != IntPtr.Zero)
        {
            Th07SandboxShmHeader* h = (Th07SandboxShmHeader*)sbxViewPtr;
            h->botAttached = 0;
            h->headless = 0;
            h->syncFlags = 0;
            Thread.MemoryBarrier();
            if (sbxAckEvent != IntPtr.Zero) SetEvent(sbxAckEvent);

            ulong nf = h->framesHeadless;
            double fq = h->qpcFreq > 0 ? (double)h->qpcFreq : (double)Stopwatch.Frequency;
            if (nf > 0)
            {
                double calcMs = h->calcQpcTicks * 1000.0 / fq / nf;
                double packMs = h->packQpcTicks * 1000.0 / fq / nf;
                double waitMs = h->waitQpcTicks * 1000.0 / fq / nf;
                double botReadMs = sbxReadTicks * 1000.0 / Stopwatch.Frequency / nf;
                double botWaitMs = sbxWaitTicks * 1000.0 / Stopwatch.Frequency / nf;
                string stat = string.Format(
                    "SBXSTAT frames={0} dllCalcMs={1:F3} dllPackMs={2:F3} dllWaitMs={3:F3} botReadMs={4:F3} botWaitMs={5:F3} lag={6} presentEvery={7} seedAppliedFs={8}",
                    nf, calcMs, packMs, waitMs, botReadMs, botWaitMs, sbxInputLag, sbxPresentEvery, h->seedAppliedFs);
                if (log != null) log.WriteLine(stat);
                Console.WriteLine(stat);
            }

            UnmapViewOfFile(sbxViewPtr);
            sbxViewPtr = IntPtr.Zero;
        }
        if (sbxReqEvent != IntPtr.Zero) { CloseHandle(sbxReqEvent); sbxReqEvent = IntPtr.Zero; }
        if (sbxAckEvent != IntPtr.Zero) { CloseHandle(sbxAckEvent); sbxAckEvent = IntPtr.Zero; }
        sbxUseEvents = false;
        if (sbxMapHandle != IntPtr.Zero)
        {
            CloseHandle(sbxMapHandle);
            sbxMapHandle = IntPtr.Zero;
        }
    }

    static unsafe bool SbxWaitFrame(out int seqOut)
    {
        long t0 = Stopwatch.GetTimestamp();
        Th07SandboxShmHeader* h = (Th07SandboxShmHeader*)sbxViewPtr;
        int spins = 0;
        long deadline = t0 + Stopwatch.Frequency * 4L;
        while (true)
        {
            int cur = Thread.VolatileRead(ref h->seq);
            if (cur != sbxLastSeq)
            {
                sbxLastSeq = cur;
                seqOut = cur;
                sbxWaitTicks += Stopwatch.GetTimestamp() - t0;
                return true;
            }
            if (sbxUseEvents)
            {
                if (spins < 256) { Thread.SpinWait(4); spins++; }
                else
                {
                    SbxAtomicOr(&h->syncFlags, SBX_SYNC_BOT_WAIT);
                    cur = Thread.VolatileRead(ref h->seq);
                    if (cur != sbxLastSeq)
                    {
                        SbxAtomicAnd(&h->syncFlags, ~SBX_SYNC_BOT_WAIT);
                        sbxLastSeq = cur;
                        seqOut = cur;
                        sbxWaitTicks += Stopwatch.GetTimestamp() - t0;
                        return true;
                    }
                    WaitForSingleObject(sbxReqEvent, 100);
                    SbxAtomicAnd(&h->syncFlags, ~SBX_SYNC_BOT_WAIT);
                    if (Stopwatch.GetTimestamp() > deadline)
                    {
                        seqOut = sbxLastSeq;
                        sbxWaitTicks += Stopwatch.GetTimestamp() - t0;
                        return false;
                    }
                }
            }
            else
            {
                if (spins < 4000) { Thread.SpinWait(8); spins++; }
                else
                {
                    Thread.Yield();
                    spins++;
                    if ((spins & 0x3FF) == 0 && Stopwatch.GetTimestamp() > deadline)
                    {
                        seqOut = sbxLastSeq;
                        sbxWaitTicks += Stopwatch.GetTimestamp() - t0;
                        return false;
                    }
                }
            }
        }
    }

    static unsafe void SbxCommit(int mask, int seq)
    {
        Th07SandboxShmHeader* h = (Th07SandboxShmHeader*)sbxViewPtr;
        h->inputMask = (uint)(mask & 0xFFFF);
        Interlocked.Exchange(ref h->ack, seq); // full memory fence before reading syncFlags
        if (sbxUseEvents && (Thread.VolatileRead(ref h->syncFlags) & SBX_SYNC_DLL_WAIT) != 0)
        {
            SbxAtomicAnd(&h->syncFlags, ~SBX_SYNC_DLL_WAIT);
            SetEvent(sbxAckEvent);
        }
    }

    static unsafe void SbxReadAll(out GameState gs, out uint gmFlags, out int invulnCur)
    {
        long t0 = Stopwatch.GetTimestamp();
        byte* basePtr = (byte*)sbxViewPtr;
        Th07SandboxShmHeader* h = (Th07SandboxShmHeader*)basePtr;

        if (fixSeed >= 0 && sbxSeedLogged == 0 && h->seedAppliedFs >= 0)
        {
            sbxSeedLogged = 1;
            if (log != null) log.WriteLine("SEED_FIXED value=" + fixSeed + " at_fs=" + h->seedAppliedFs);
        }

        // ---- 1. GameState & ShtData ----
        ShmState st = h->st;
        gs = new GameState();
        gs.px = st.px; gs.py = st.py;
        gs.power = st.power; gs.lives = st.lives;
        gs.bombs = st.bombs; gs.bombsUsed = st.bombsUsed; gs.deaths = st.deaths;
        gs.stage = st.stage; gs.framesThisStage = st.framesThisStage;
        gs.retries = st.retries; gs.score = st.score; gs.graze = st.graze; gs.difficulty = st.difficulty;
        gs.playerState = st.playerState; gs.respawnTimer = st.respawnTimer;
        gs.borderState = st.borderState; gs.borderInvuln = st.borderInvuln;
        gs.bossOk = st.bossOk != 0;
        gs.bossX = st.bossX; gs.bossY = st.bossY;
        gs.bossLife = st.bossLife; gs.bossMaxLife = st.bossMaxLife;
        gs.spellFrames = st.spellFrames; gs.spellIdx = st.spellIdx;
        gs.spellSec = st.spellSec; gs.spellActive = st.spellActive != 0;

        isBombingNow = st.isBombingNow != 0;
        bombMulX = st.bombMulX; bombMulY = st.bombMulY;
        if (st.pHalfLive > 0.05f && st.pHalfLive < 8f) pHalfLive = st.pHalfLive;
        pHalf = (playerHalf >= 0f) ? playerHalf : pHalfLive;
        if (st.pocY > 0f && st.pocY < 448f) pocY = st.pocY;
        if (st.playerSpeed > 0.5f && st.playerSpeed < 16f) playerSpeed = st.playerSpeed;
        if (st.focusSpeed > 0.2f && st.focusSpeed < 16f) focusSpeed = st.focusSpeed;
        if (st.speedDiagonal > 0.2f && st.speedDiagonal < 16f) speedDiagonal = st.speedDiagonal;
        if (st.speedDiagonalFocus > 0.1f && st.speedDiagonalFocus < 16f) speedDiagonalFocus = st.speedDiagonalFocus;

        gmFlags = st.gmFlags;
        invulnCur = st.invulnCur;
        curEffectiveMult = (st.effectiveMult >= 0.05f && st.effectiveMult <= 2.0f) ? st.effectiveMult : 1.0f;
        lastPx = gs.px; lastPy = gs.py;

        // ---- 2. Bullets ----
        int nb = h->nBullets;
        if (nb > MAX_BULLETS + 1) nb = MAX_BULLETS + 1;
        ShmBullet* sbPtr = (ShmBullet*)(basePtr + sbxOffBullets);
        nAim = 0; nCurve = 0;
        for (int i = 0; i < nb; i++)
        {
            ShmBullet sb = sbPtr[i];
            Blt b;
            b.x = sb.x; b.y = sb.y; b.vx = sb.vx; b.vy = sb.vy;
            b.hw = sb.hw; b.hh = sb.hh; b.vmul = sb.vmul;
            b.sp = sb.sp; b.ex = sb.exFlags; b.st = sb.state;
            b.slot = sb.slot; b.cid = -1; b.grazed = sb.grazed;
            if ((b.ex & 0x80) != 0) nAim++;
            bullets[i] = b;
        }
        nBullets = nb;

        // ---- 3. Curve2 directly from compact ShmC2 ----
        if (lexCurve2)
        {
            C2BuildFromShm(h, (ShmC2*)(basePtr + sbxOffC2), st.effectiveMult);
        }

        // ---- 4. Enemies + EnmKin + Trail History (split lethal vs visible pending) ----
        int rawNe = h->nEnemies;
        if (rawNe > SBX_MAX_ENEMIES) rawNe = SBX_MAX_ENEMIES;
        ShmEnemy* sePtr = (ShmEnemy*)(basePtr + sbxOffEnemies);
        int ne = 0, nse = 0;
        for (int i = 0; i < rawNe; i++)
        {
            ShmEnemy se = sePtr[i];
            Enm e;
            e.x = se.x; e.y = se.y; e.vx = se.vx; e.vy = se.vy; e.hw = se.hw; e.hh = se.hh;
            if ((se.enFlags & 1) != 0)
            {
                if (nse < softEnemies.Length) softEnemies[nse++] = e;
                continue;
            }
            if (ne >= enemies.Length) continue;
            enemies[ne] = e;
            enIsBoss[ne] = (se.enFlags & 2) != 0;
            enHasEx[ne] = se.hasEx != 0;
            if (se.hasEx != 0)
            {
                EnmKin k;
                k.moveMode = se.moveMode; k.interpEasing = se.interpEasing;
                k.mirror = se.mirror; k.disableMove = se.disableMove; k.trailFlags = se.trailFlags;
                k.velX = se.velX; k.velY = se.velY;
                k.angle = se.angle; k.angleVel = se.angleVel;
                k.orbitAngle = se.orbitAngle; k.orbitAngleVel = se.orbitAngleVel;
                k.speed = se.speed; k.accel = se.accel;
                k.orbitRadius = se.orbitRadius; k.orbitRadialVel = se.orbitRadialVel;
                k.interpX = se.interpX; k.interpY = se.interpY;
                k.interpStartX = se.interpStartX; k.interpStartY = se.interpStartY;
                k.interpTimer = se.interpTimer; k.interpStartTime = se.interpStartTime;
                k.rawHx = se.rawHx; k.rawHy = se.rawHy;
                k.trailCount = (short)se.trailCount; k.trailInterval = (short)se.trailInterval;
                k.histSlot = se.histSlot;
                enKin[ne] = k;
            }
            ne++;
        }
        nEnemies = ne;
        nSoftEnemies = nse;
        int nTr = h->nTrailSlots;
        if (nTr > MAX_TRAIL_ENEMIES) nTr = MAX_TRAIL_ENEMIES;
        if (nTr > 0)
        {
            float* txPtr = (float*)(basePtr + sbxOffTrailX);
            float* tyPtr = (float*)(basePtr + sbxOffTrailY);
            int totalH = nTr * MAX_TRAIL_HIST;
            for (int hi = 0; hi < totalH; hi++)
            {
                enHistX[hi] = txPtr[hi];
                enHistY[hi] = tyPtr[hi];
            }
        }

        // ---- 5. Lasers ----
        SbxReadLasers((ShmLaser*)(basePtr + sbxOffLasers), h->nLasers, gs.stage, gs.framesThisStage);

        // ---- 6. Items ----
        int ni = h->nItems;
        if (ni > MAX_ITEMS) ni = MAX_ITEMS;
        ShmItem* siPtr = (ShmItem*)(basePtr + sbxOffItems);
        for (int i = 0; i < ni; i++)
        {
            ShmItem si = siPtr[i];
            Itm it;
            it.x = si.x; it.y = si.y; it.vx = si.vx; it.vy = si.vy;
            it.type = si.type; it.state = si.state; it.onscreen = si.onscreen != 0;
            items[i] = it;
        }
        nItems = ni;

        long dt = Stopwatch.GetTimestamp() - t0;
        tReadTicks += dt;
        sbxReadTicks += dt;
    }

    static unsafe void C2BuildFromShm(Th07SandboxShmHeader* h, ShmC2* c2Ptr, float rawMult)
    {
        if (curvestat && c2cur >= 0)
        {
            for (int i = 0; i < nBullets; i++)
            {
                int sl = bullets[i].slot;
                if (sl < 0 || sl >= c2prevCid.Length) continue;
                int pc = c2prevCid[sl];
                if (pc < 0) continue;
                int dt = curFrame - c2fs[pc];
                if (dt <= 0) continue;
                float pxs, pys;
                C2PosAt(pc, dt, out pxs, out pys);
                float dx = bullets[i].x - pxs, dy = bullets[i].y - pys;
                float e = (float)Math.Sqrt(dx * dx + dy * dy);
                float lxs = c2prevX[sl] + c2prevVx[sl] * dt, lys = c2prevY[sl] + c2prevVy[sl] * dt;
                float ldx = bullets[i].x - lxs, ldy = bullets[i].y - lys;
                float el = (float)Math.Sqrt(ldx * ldx + ldy * ldy);
                c2chk++; c2sum += e; c2lsum += el;
                if (e > c2max) c2max = e;
                if (el > c2lmax) c2lmax = el;
                if (e > 2f) c2bad++;
            }
        }
        c2cur++;
        c2nBuild++;
        c2tail += h->c2TailSkip;
        if (curvestat)
        {
            for (int q = 0; q < c2prevCid.Length; q++) c2prevCid[q] = -1;
            for (int i = 0; i < nBullets; i++)
            {
                int sl = bullets[i].slot;
                if (sl >= 0 && sl < c2prevCid.Length)
                {
                    c2prevX[sl] = bullets[i].x; c2prevY[sl] = bullets[i].y;
                    c2prevVx[sl] = bullets[i].vx; c2prevVy[sl] = bullets[i].vy;
                }
            }
        }

        // Preserve authentic effectiveFramerateMultiplier (including Youmu slowmo < 1.0!)
        float mult = (rawMult >= 0.05f && rawMult <= 2.0f) ? rawMult : 1f;
        c2multSum += mult;

        int simK = (lexiH > 0 ? lexiH + 4 : C2K);
        if (rgEnabled)
        {
            int rgH = pv3H < 6 ? 6 : (pv3H > PV3_MAXH ? PV3_MAXH : pv3H);
            int rgNeed = rgH + RG_STEPS * 2 + 2;
            if (rgNeed > simK) simK = rgNeed;
        }
        if (simK < 36) simK = 36;
        if (simK > C2K) simK = C2K;

        int nc2 = h->nC2;
        if (nc2 > C2MAX) nc2 = C2MAX;
        for (int cid = 0; cid < nc2; cid++)
        {
            ShmC2* c = c2Ptr + cid;
            int bi = c->bulletIdx;
            if (bi < 0 || bi >= nBullets) continue;
            Blt bb = bullets[bi];

            c2CmdSpd[0] = c->cmd0.spd; c2CmdAng[0] = c->cmd0.ang; c2CmdDur[0] = c->cmd0.dur; c2CmdLoop[0] = c->cmd0.loop; c2CmdType[0] = c->cmd0.type; c2CmdFlag[0] = c->cmd0.flag;
            c2CmdSpd[1] = c->cmd1.spd; c2CmdAng[1] = c->cmd1.ang; c2CmdDur[1] = c->cmd1.dur; c2CmdLoop[1] = c->cmd1.loop; c2CmdType[1] = c->cmd1.type; c2CmdFlag[1] = c->cmd1.flag;
            c2CmdSpd[2] = c->cmd2.spd; c2CmdAng[2] = c->cmd2.ang; c2CmdDur[2] = c->cmd2.dur; c2CmdLoop[2] = c->cmd2.loop; c2CmdType[2] = c->cmd2.type; c2CmdFlag[2] = c->cmd2.flag;
            c2CmdSpd[3] = c->cmd3.spd; c2CmdAng[3] = c->cmd3.ang; c2CmdDur[3] = c->cmd3.dur; c2CmdLoop[3] = c->cmd3.loop; c2CmdType[3] = c->cmd3.type; c2CmdFlag[3] = c->cmd3.flag;
            c2CmdSpd[4] = c->cmd4.spd; c2CmdAng[4] = c->cmd4.ang; c2CmdDur[4] = c->cmd4.dur; c2CmdLoop[4] = c->cmd4.loop; c2CmdType[4] = c->cmd4.type; c2CmdFlag[4] = c->cmd4.flag;

            int baseI = cid * (C2K + 1);
            float tvx, tvy;
            int len = C2SimPath(
                bb.x, bb.y, bb.vx, bb.vy, c->angle, c->speed,
                bb.ex, c->moreFlags, c->curCmdIdx, c->sprPx, mult,
                lastPx, lastPy,
                c->u0,
                c->u1, c->d1, c->ax, c->ay,
                c->u2, c->d2, c->dA, c->dS,
                c->u3, c->d3, c->a3, c->s3, c->maxT3, c->m3,
                c->s4, c->bCnt4, c->bMax4,
                c2CmdSpd, c2CmdAng, c2CmdDur, c2CmdLoop, c2CmdType, c2CmdFlag,
                c2px, c2py, baseI, simK,
                out tvx, out tvy);

            c2fs[cid] = curFrame;
            c2stamp[cid] = c2cur;
            c2len[cid] = len;
            c2tvx[cid] = tvx; c2tvy[cid] = tvy;
            if (curvestat && bb.slot >= 0 && bb.slot < c2prevCid.Length) c2prevCid[bb.slot] = cid;
            bullets[bi].cid = cid;
        }
        if (nc2 > c2nBulMax) c2nBulMax = nc2;
    }

    static bool[] sbxLzSeen = new bool[MAX_LASERS];
    static unsafe void SbxReadLasers(ShmLaser* lPtr, int nl, int gameStage, int gameFs)
    {
        nLaserCells = 0; nLasers = 0; nLzRaw = 0; lzPrepK = 0;
        if (noLasers) return;

        bool canTrack = (gameStage >= 0 && gameFs >= 0);
        bool sameFrame = false;
        int df = 0;
        if (canTrack)
        {
            if (gameStage != lzTrackStage || gameFs < lzTrackFs || gameFs - lzTrackFs > 6)
            {
                for (int i = 0; i < MAX_LASERS; i++)
                {
                    lzPrevValid[i] = false;
                    lzPrevHasVel[i] = false;
                    lzPrevHasOmega[i] = false;
                    lzSlotAngVel[i] = 0f; lzSlotVx[i] = 0f; lzSlotVy[i] = 0f; lzSlotVOmega[i] = 0f;
                }
            }
            else if (gameFs == lzTrackFs) sameFrame = true;
            else df = gameFs - lzTrackFs;
        }

        if (canTrack && !sameFrame)
            for (int i = 0; i < MAX_LASERS; i++) sbxLzSeen[i] = false;

        if (nl > MAX_LASERS) nl = MAX_LASERS;
        for (int li = 0; li < nl; li++)
        {
            ShmLaser sl = lPtr[li];
            int slot = sl.slot;
            if (slot < 0 || slot >= MAX_LASERS) continue;
            if (sl.state < 0 || sl.state > 2) continue;

            if (sl.endOffset > sl.startOffset) nLasers++;
            if (!lexLaser2) continue;
            if (canTrack && !sameFrame) sbxLzSeen[slot] = true;

            float av = 0f, lvx = 0f, lvy = 0f, vom = 0f;
            if (canTrack)
            {
                if (sameFrame)
                {
                    av = lzSlotAngVel[slot]; lvx = lzSlotVx[slot]; lvy = lzSlotVy[slot]; vom = lzSlotVOmega[slot];
                }
                else
                {
                    bool matchedPrev = false;
                    if (df > 0 && lzPrevValid[slot]
                        && sl.startTime == lzPrevStartTime[slot] && sl.duration == lzPrevDur[slot]
                        && sl.flags == lzPrevFlags[slot] && Math.Abs(sl.width - lzPrevWidth[slot]) < 0.5f
                        && ((sl.state == lzPrevState[slot] && sl.timer >= lzPrevTimer[slot] + df - 1 && sl.timer <= lzPrevTimer[slot] + df + 1)
                            || (sl.state == lzPrevState[slot] + 1 && sl.timer <= df + 1)))
                    {
                        matchedPrev = true;
                        float invDf = 1f / (float)df;
                        float dA = LzWrapAngle(sl.angle - lzPrevAng[slot]) * invDf;
                        float dX = (sl.posx - lzPrevPx[slot]) * invDf;
                        float dY = (sl.posy - lzPrevPy[slot]) * invDf;
                        if (Math.Abs(dA) <= 0.35f) av = dA;
                        if (Math.Abs(dX) <= 35f && Math.Abs(dY) <= 35f) { lvx = dX; lvy = dY; }

                        if (lzPrevHasVel[slot])
                        {
                            float pvx = lzSlotVx[slot], pvy = lzSlotVy[slot];
                            float sp0 = (float)Math.Sqrt(pvx * pvx + pvy * pvy);
                            float sp1 = (float)Math.Sqrt(lvx * lvx + lvy * lvy);
                            if (sp0 >= 0.25f && sp1 >= 0.25f && sp1 >= sp0 * 0.65f && sp1 <= sp0 * 1.55f)
                            {
                                float cross = pvx * lvy - pvy * lvx;
                                float dot = pvx * lvx + pvy * lvy;
                                float dTheta = (float)Math.Atan2(cross, dot) * invDf;
                                if (Math.Abs(dTheta) >= 0.002f && Math.Abs(dTheta) <= 0.16f)
                                {
                                    if (lzPrevHasOmega[slot] && (dTheta * lzSlotVOmega[slot] > 0f))
                                        vom = 0.6f * lzSlotVOmega[slot] + 0.4f * dTheta;
                                    else
                                        vom = dTheta;
                                }
                            }
                        }
                    }
                    lzPrevValid[slot] = true;
                    lzPrevHasVel[slot] = matchedPrev && (lvx * lvx + lvy * lvy >= 0.0625f);
                    lzPrevHasOmega[slot] = matchedPrev && (vom != 0f);
                    lzPrevState[slot] = sl.state; lzPrevTimer[slot] = sl.timer;
                    lzPrevStartTime[slot] = sl.startTime; lzPrevDur[slot] = sl.duration;
                    lzPrevFlags[slot] = sl.flags; lzPrevWidth[slot] = sl.width;
                    lzPrevAng[slot] = sl.angle; lzPrevPx[slot] = sl.posx; lzPrevPy[slot] = sl.posy;
                    lzSlotAngVel[slot] = av; lzSlotVx[slot] = lvx; lzSlotVy[slot] = lvy; lzSlotVOmega[slot] = vom;
                    if (Math.Abs(av) > 1e-4f || Math.Abs(lvx) > 0.05f || Math.Abs(lvy) > 0.05f)
                    {
                        lzDynSlots++;
                        if (Math.Abs(av) > lzDynMaxAngVel) lzDynMaxAngVel = Math.Abs(av);
                    }
                }
            }

            LexLzRaw r;
            r.inUse = true;
            r.state = sl.state; r.flags = sl.flags; r.timer = sl.timer;
            r.startTime = sl.startTime; r.hitboxStartTime = sl.hitboxStartTime;
            r.duration = sl.duration; r.endTime = sl.endTime; r.hitboxEndTime = sl.hitboxEndTime;
            r.speed = sl.speed; r.posx = sl.posx; r.posy = sl.posy; r.angle = sl.angle;
            r.startOffset = sl.startOffset; r.endOffset = sl.endOffset;
            r.startLength = sl.startLength; r.width = sl.width;
            r.angVel = av; r.vx = lvx; r.vy = lvy; r.vOmega = vom;
            lzRaw[nLzRaw++] = r;
        }

        if (canTrack && !sameFrame)
        {
            for (int i = 0; i < MAX_LASERS; i++)
            {
                if (!sbxLzSeen[i])
                {
                    lzPrevValid[i] = false;
                    lzPrevHasVel[i] = false;
                    lzPrevHasOmega[i] = false;
                    lzSlotAngVel[i] = 0f; lzSlotVx[i] = 0f; lzSlotVy[i] = 0f; lzSlotVOmega[i] = 0f;
                }
            }
            lzTrackStage = gameStage;
            lzTrackFs = gameFs;
        }
        if (lexLaser2 && nLzRaw > 0)
        {
            LexLaserPrep();
        }
    }
}
