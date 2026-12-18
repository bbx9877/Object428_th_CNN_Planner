using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Touhou 7 (Perfect Cherry Blossom 1.00b) automated player, second generation.
//
// Differences from the first generation (Bot.cs):
//
//  * Power / lives / bombs / deaths / continues / stage are read straight out of the
//    process instead of being counted from HUD pixels, so the numbers are exact and the
//    per-frame GDI blit disappears from the hot path.
//  * The item array is read too, and the bot now goes and COLLECTS items. This was the
//    actual reason Easy stage 1 never finished: a normal game starts at Power 0 (only
//    Practice from stage 2 is handed 128 by GameManager.cpp:717), small power items are
//    worth +1 and the power meter tops out at 128 (ItemManager.cpp:22), so a bot that
//    stands at the bottom shooting never leaves the weakest shot level and the boss fight
//    drags until the run times out.
//  * Direction choice is now strictly lexicographic: the survival tier is maximised
//    first, and only inside that tier does collection / spacing / hysteresis decide. The
//    old code added those together, which let a spacing bonus outvote a real threat.
//
// Every address below was verified against a live process with Probe.cs.
partial class Bot
{
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO bmi, uint usage, out IntPtr bits, IntPtr sec, uint off);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint a, bool inh, int pid);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int size, out IntPtr read);
    // Without this, Thread.Sleep(1) really sleeps up to ~15.6 ms, which silently made every
    // "1 ms" wait in this program 15x longer than intended.
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int size, out IntPtr written);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint ms);
    // ---- pacer (doc 82): freeze/resume the game process to impose a frame rate ----
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr h);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr h);
    const uint PROCESS_SUSPEND_RESUME = 0x0800;

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth; public int biHeight; public ushort biPlanes; public ushort biBitCount;
        public uint biCompression; public uint biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
        public uint biClrUsed; public uint biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] struct BITMAPINFO { public BITMAPINFOHEADER h; public uint c; }

    // ---- globals (decompilation: Global.hpp / Player.hpp / GameManager.hpp / ItemManager.hpp) ----
    const uint G_PLAYER = 0x004BDAD8;          // sizeof(Player)      = 0xB7E78
    const uint G_ITEMMANAGER = 0x00575C70;     // sizeof(Item)        = 0x288, MAX_ITEMS = 1100
    const uint G_GAMEMANAGER = 0x00626270;     // sizeof(GameManager) = 0x9644

    const int OFF_PLAYER_POS = 0x930;          // g_Player.pos (Float3)
    const int OFF_SHOOTER = 0xB7E70;           // g_Player.shooterData (ShtData*)
    // PlayerState enum: 0 ALIVE, 1 SPAWNING, 2 DEAD, 3 INVULNERABLE, 4 BORDER.
    // Offsets summed from Player.hpp (validated against the decomp's own "unused_9d4" name).
    const int OFF_PL_RESPAWN = 0x23F8;         // i32 respawnTimer == the deathbomb countdown (MEASURED, not derived)
    const int OFF_PL_STATE = 0x2408;           // i8  playerState
    const int PSTATE_ALIVE = 0, PSTATE_SPAWNING = 1, PSTATE_DEAD = 2, PSTATE_INVULNERABLE = 3, PSTATE_BORDER = 4;
    // doc142 (Stage1 P0-3): thprac_th07.h:1278-1337 static_assert(offsetof(Player, playerState) == 0x2408)
    // + the field order that follows pins invulnerabilityTimer at +0x16A00; ZunTimer is
    // {i32 previous, f32 subFrame, i32 current} (Supervisor.hpp:229), so the remaining invulnerable
    // frames are current == G_PLAYER + 0x16A08. Player.cpp:1918 decrements it once per frame and
    // Player.cpp:1919 flips the state back to ALIVE when it hits 0.
    const int OFF_PL_INVULN_CUR = 0x16A08;     // i32 invulnerabilityTimer.current (derived offset, doc142)
    // ---- 妫綏缁撶晫 (Neatherworld Border) ----
    // THBWIKI 娓告垙鏀荤暐/涓滄柟濡栧姊?绯荤粺: 妯辩偣Plus 杈?50000 鑷姩杩涘叆缁撶晫, 鎸佺画 7 绉? 鏈熼棿鑷姩鍥炴敹
    // 閬撳叿銆佹摝寮瑰緱妯辩偣; 涓脊鎴栨寜 Bomb 閲婃斁鐏靛嚮 = 缁撴潫缁撶晫 + 鍏ㄥ睆瀛愬脊杞垚灏忔ū鐐? 缁撴潫鍚?0.67 绉掓棤鏁?
    // 鍙嶇紪璇戜晶涓€鑷? CheckGraze 鐨?PLAYER_STATE_BORDER 鍒嗘敮鍙皟 BreakBorder(0) 灏?return 鍛戒腑,
    // 鍗炽€愮粨鐣屽唴涓脊涓嶄細姝汇€? 鎵€浠ョ粨鐣屾湡璧?B 鏄函娴垂, 搴旇鐣欑粰鐪熸鐨勪腑寮?
    const int OFF_PL_BORDER_INVULN = 0x23FC;   // i32 borderInvulnerabilityTime (0.67s = 40 frames)
    const int OFF_PL_BORDER_STATE = 0x240D;    // i8  borderState: 0 NONE, 1 ACTIVE, 2 READY
    // ---- bomb state / movement multipliers (PlannerV2 physics base) ----
    // Player.hpp: isBombing at +0x23DC, bombMoveMultiplier (h/v) at +0x23F0/+0x23F4.
    // While a bomb is active the engine multiplies the player's per-axis displacement by these
    // factors (typically < 1). The planner used to model full speed during a bomb, i.e. it
    // over-estimated its own escape distance in exactly the frames where B was just pressed.
    const int OFF_PL_BOMBING = 0x23DC;         // u8/i32 != 0 while a bomb is running
    const int OFF_PL_BOMB_HMUL = 0x23F0;       // f32 horizontal movement multiplier
    const int OFF_PL_BOMB_VMUL = 0x23F4;       // f32 vertical movement multiplier
    static float bombMulX = 1f, bombMulY = 1f;
    static bool isBombingNow = false;
    const int BSTATE_NONE = 0, BSTATE_ACTIVE = 1, BSTATE_READY = 2;
    static long borderFrames = 0, borderSuppressed = 0;
    static bool lastBorderActive = false;
    static int borderStartF = 0;
    static bool borderActive = true;   // A/B switch: suppress bombs while the border protects us
    const int OFF_SHT_POCY = 0x20;             // ShtData.pocY  (128.0 in this build)
    const int OFF_SHT_HITR = 0x0C;             // ShtData.hitboxRadius (1.65)

    const int OFF_GM_GLOBALS = 0x08;           // GameManager.globals (ZunGlobals*)
    const int OFF_GM_FRAMES = 0x95E8;          // GameManager.framesThisStage
    const int OFF_GM_STAGE = 0x95EC;           // GameManager.currentStage (1-based)
    const int OFF_GM_DIFFICULTY = 0x10;        // 0=Easy 1=Normal 2=Hard 3=Lunatic

    // ---- P2 (doc 108): boss / spellcard state ----
    // Offsets are from C:\touhou\reports\_P2_field_archaeology.md, which closes every
    // offset against (a) the matching decompilation's field order + C_ASSERT(sizeof) and
    // (b) thprac's static_assert(offsetof). Nothing here is guessed.
    // The bot never read the boss slot before: it had no idea where the boss was, so its
    // shots (it holds Z forever) only ever hit by accident. G_ENEMYMANAGER and OFF_EN_POS
    // already existed for the enemy-list reader; bosses[] is a separate slot.
    const uint G_GUI = 0x0049FBF0;             // static object, sizeof = 0x94
    const int OFF_EM_BOSS0 = 0x954598;         // EnemyManager.bosses[0], Enemy* (may be NULL)
    const int OFF_EN_LIFE = 0x2BB8;            // i32 life
    const int OFF_EN_MAXLIFE = 0x2BBC;         // i32 maxLife
    const int OFF_EN_TMR_CUR = 0x2BCC;         // Enemy.timer.current (frames)
    const int OFF_EN_TMR_THRESH = 0x2EDC;      // timerCallbackThreshold (frames)
    const int OFF_EM_SPELL_IDX = 0x9545D8;     // spellcardInfo.spellcardIdx, 0..140
    const int OFF_EM_SPELL_ACTIVE = 0x9545C8;  // isActive (u8)
    const int OFF_GUI_SPELL_SEC = 0x1C;        // spellcardSecondsRemaining (i32, boss 0 only)
    static float aimW = 0f;                    // score per 100 px of x-distance to the boss
    static int bossLogEvery = 600;             // BOSS log period in bot iterations, 0 = off
    static int lastSpellIdx = -1;

    const int OFF_ZG_SCORE = 0x04;             // ZunGlobals, sizeof = 0xC8
    const int OFF_ZG_GRAZE = 0x14;
    const int OFF_ZG_RETRIES = 0x20;           // u8
    const int OFF_ZG_DEATHS = 0x50;            // f32
    const int OFF_ZG_LIVES = 0x5C;             // f32
    const int OFF_ZG_BOMBS = 0x68;             // f32
    const int OFF_ZG_BOMBS_USED = 0x6C;        // f32
    const int OFF_ZG_POWER = 0x7C;             // f32, 128 == 1.00, max 128

    const int ITEM_STRIDE = 0x288;
    const int MAX_ITEMS = 1100;
    const int OFF_ITEM_POS = 0x24C;
    const int OFF_ITEM_VEL = 0x258;
    const int OFF_ITEM_TYPE = 0x27C;
    const int OFF_ITEM_INUSE = 0x27D;
    const int OFF_ITEM_ONSCREEN = 0x27E;
    const int OFF_ITEM_STATE = 0x27F;
    const int OFF_ITEM_AUTO = 0x280;

    const int ITEM_PWR_S = 0, ITEM_POINT = 1, ITEM_PWR_BIG = 2, ITEM_BOMB = 3,
              ITEM_FULLPWR = 4, ITEM_LIFE = 5, ITEM_PT_BULLET = 6, ITEM_CHERRY = 7,
              ITEM_CHERRY_S = 8, ITEM_STAR = 9;
    const int STATE_AUTOCOLLECT = 1, STATE_AUTOCOLLECT2 = 3;

    const uint ADDR_BULLETS = 0x0063B218;      // g_BulletManager + 16*0xB8C
    const int BULLET_STRIDE = 0xD68;
    const int MAX_BULLETS = 1024;
    const int OFF_GRAZE = 0xB7C;
    const int OFF_POS = 0xB8C;
    const int OFF_VEL = 0xB98;
    const int OFF_STATE = 0xBFC;
    const int OFF_GRAZED = 0xC01;              // Bullet.grazed (BulletManager.hpp:243)
    const int OFF_EXFLAGS = 0xBF4;
    const int OFF_SPEED = 0xBB0, OFF_ANGLE = 0xBBC;   // Bullet.speed / Bullet.angle

    // ---- enemies ----
    // g_EnemyManager.enemies[MAX_ENEMIES+1] lives at +0x4F50 with sizeof(Enemy) == 0x4F48,
    // which is 9.7 MB, so the pool is never read wholesale. EnemyManager.cpp:1098 instead
    // chains every active, colliding enemy into enemyHead[4] (one list per zLayer), and
    // that list is walked here.
    const uint G_ENEMYMANAGER = 0x009A9B00;    // sizeof(EnemyManager) = 0x954710
    const uint ENEMY_ARRAY_BASE = G_ENEMYMANAGER + 0x4F50;
    const int ENEMY_STRIDE = 0x4F48;
    const int ENEMY_COUNT = 481;
    const int OFF_EM_ENEMYHEAD = 0x954700;     // Enemy *enemyHead[4]
    const int OFF_EN_SPRITE = 0x1E4;           // primaryVm.sprite (NULL for invisible ECL helper enemies)
    const int OFF_EN_POS = 0x2B0C;             // Float3 pos
    const int OFF_EN_VEL = 0x2B18;             // Float3 velocity
    const int OFF_EN_DELTA = 0x2B30;           // Float3 deltaPos == pos - prevPos
    const int OFF_EN_HITBOX = 0x2B3C;          // Float3 hitboxSize
    const int OFF_EN_ANGLE = 0x2B54;           // f32 angle
    const int OFF_EN_ANGLEVEL = 0x2B58;        // f32 angleVel
    const int OFF_EN_ORBITANG = 0x2B5C;        // f32 orbitAngle
    const int OFF_EN_ORBITANGVEL = 0x2B60;     // f32 orbitAngleVel
    const int OFF_EN_SPEED = 0x2B64;           // f32 speed
    const int OFF_EN_ACCEL = 0x2B68;           // f32 accel
    const int OFF_EN_ORBITRAD = 0x2B6C;        // f32 orbitRadius
    const int OFF_EN_ORBITRADVEL = 0x2B70;     // f32 orbitRadialVel
    const int OFF_EN_INTERP = 0x2B80;          // Float3 moveInterp
    const int OFF_EN_INTERP_START = 0x2B8C;    // Float3 moveInterpStartPos
    const int OFF_EN_INTERP_TMR_CUR = 0x2BA0;  // ZunTimer moveInterpTimer.current (+8)
    const int OFF_EN_INTERP_STARTTIME = 0x2BA4;// i32 moveInterpStartTime
    const int OFF_EN_FLAGS1 = 0x2E28;          // moveMode:2 | interpEasing:3 | disableBullets:1 | mirror:1 | active:1
    const int OFF_EN_FLAGS2 = 0x2E29;          // canDie | hasContactHitbox | hasNoCollision | isBoss
    const int OFF_EN_FLAGS4 = 0x2E2B;          // disableMovement:1 | customSpecialEffectPos:1 | invisibleOnBomb:1
    const int OFF_EN_HIST = 0x2F78;            // EnemyHistory enemyHistory[96] (stride 0x1C)
    const int EN_HIST_STRIDE = 0x1C;
    const int OFF_EN_TRAIL_FLAGS = 0x4F30;     // u8 trailFlags
    const int OFF_EN_TRAIL_COUNT = 0x4F32;     // i16 trailCount
    const int OFF_EN_TRAIL_INTERVAL = 0x4F34;  // i16 trailInterval
    const int OFF_EN_NEXT = 0x4F44;            // Enemy *next
    const int EN_BLOCK = ENEMY_STRIDE - OFF_EN_POS;   // one read covers the whole tail
    const int MAX_ENEMY_READ = 64;
    const byte F2_CANDIE = 0x01, F2_CONTACT = 0x02, F2_NOCOLL = 0x08, F2_ISBOSS = 0x40;
    // Enemy::CheckBulletPlayerCollision() shrinks the box by 1.5 before testing the player
    // killbox, so the lethal half-extent is hitboxSize / 3.
    const float ENEMY_BOX_DIV = 3.0f;

    const int PW = 384, PH = 448;
    const int FIELD_CX = 32, FIELD_CY = 16;

    const byte VK_LEFT = 0x25, VK_UP = 0x26, VK_RIGHT = 0x27, VK_DOWN = 0x28;
    const byte VK_SHIFT = 0x10, VK_Z = 0x5A, VK_X = 0x58;
    const uint KEYUP = 0x0002, EXT = 0x0001;

    static float playerHalf = -1.0f;           // 默认 -1 = 用内存真值；>=0 才是覆盖值（A/B 用）
    static float pHalfLive = 0.825f;           // 从 ShtData.hitboxRadius/2 读到的真值
    static float pHalf = 0.825f;               // 实际生效的半宽，ReadShtData 每帧刷新
    static int stopAtFs = 0;                   // >0: framesThisStage 到达该值就停（A/B 用同一帧窗口）
    static float minX = 8f, maxX = 376f, minY = 16f, maxY = 432f;
    static float horizon = 900f;
    const float DEATHBOMB_TICKS = 4.0f;   // superseded by deathbombTicks
    static float homeX = 192f, homeY = 402f;
    const float MAX_POWER = 128f;              // g_PowerLevels[] tops out at 128

    // How far ahead (in frames) the predicted position is when comparing directions.
    static float lookahead = 10f;

    static float playerSpeed = 4.167f;         // overwritten from ShtData at startup
    static float focusSpeed = 1.6f;
    static float speedDiagonal = 2.828f;       // ShtData.speedDiagonal,  = speed / sqrt(2)
    static float speedDiagonalFocus = 1.131f;  // ShtData.speedDiagonalFocus
    static float pocY = 128f;
    // The deathbomb was previously armed only when the best direction collided within 2
    // frames, which proved too late to actually register the X press. The wider window
    // spends a bomb slightly earlier instead of losing a life.
    static float deathbombTicks = 4.0f;
    static int collectGate = 2;                // minimum survival tier before chasing items
    // Deliberately fly up to the POC line so every item auto-collects. Off by default so it can
    // be A/B tested; the stage-6 baseline collects on only 9.1% of frames without it.
    static bool pocChase = true;    // MEASURED better: stage-6 collect 9.1%->12.8%, bombs 20->16, miss 5->4
    // Held at 130 on purpose. 60 makes the measured focus/moving split match the Easy
    // replay statistics more closely (44% / 36% vs the human 36% / 38%), but it also
    // doubles bomb consumption (0.8 -> 1.67 per stage-1 clear over 11 runs). The replay
    // figure is a reference for how humans play, not the objective; spending fewer bombs
    // is what a no-miss-no-bomb clear actually needs, so the safer threshold wins.
    static float focusDist = 130f;             // hold FOCUS when a hazard is closer than this
    // focusPolicy: 0 = 旧的人类式直觉（危险靠近就减速）
    //              1 = 机器式：默认【不按 Shift 吃 4.0 全速】，只在确有需要时减速。
    // 依据：focus 把速度从 4.0 压到 1.6（对角 focus 仅 1.131），可达集合缩小 2.5~3.5 倍；
    // 而 PCB 的 focus 并不改变判定点（hitboxRadius/2 = 0.825 与 focus 无关），
    // 所以"危险时减速"对避弹是纯亏，只有自机狙/道具收集才值得。
    static int focusPolicy = 0;
    // ---- 步长（focus）作为【搜索变量】----
    // 动作空间实际是 8 方向 × 2 步长 = 16 种移动。这里对【另一种步长】把 9 个方向全算一遍，
    // 主判据 = 该步长能提供多少个「可行方向」(#tick >= speedWinW)，并列判据 = 最大存活帧数。
    // 为什么不用原来的 `altTick > tick[bestDir]*1.5`：原始 tick 对【快】有系统偏差
    // （射线更长 ⇒ 首次命中更晚），而且会饱和到 horizon，所以那个判据几乎永不成立
    // （实测 focusOverrides 长期为 0，且那段代码还被默认关闭的 speedSearch 挡着）。
    static int speedWinW = 16;                 // 「可行方向」的判定窗口（帧）
    static readonly float[] altTickBuf = new float[9];
    static long speedCntCur = 0, speedCntAlt = 0, speedSwitched = 0;
    // ---- 折线逃逸（第 1 步）----
    // 把「1 段恒定方向 × horizon 帧直线」换成「polySegs 段 × polyLen 帧」的分段恒定方向
    // beam search，并把【速度(focus/不 focus)】与方向放进同一个搜索里联合评估。
    // 目标量 absTick = 沿该折线第一次被命中的绝对帧数 —— 它天然表达"这条路线能撑多久"，
    // 正是"存在安全路线"的第一近似（第 2 步会换成真正的时空可达性）。
    static int polySegs = 0;        // 0 = 关闭（沿用单段直线基线）
    static int polyLen = 8;         // 每段帧数
    static int polyBeam = 12;       // beam 宽度
    static int polySeal = 0;        // 1 = 折线内封印低速（只用全速）
    static int polyRobust = 0;      // 0 = 只做"修复"（仅当折线严格更安全才覆盖基线）
                                    // 1 = 折线自选策略：全程可生存的路线里按【沿程最小净空】选首段
    // polyFilter: 折线【硬筛选】——先用精确段扫掠丢掉"沿该方向走 polyLen 帧内必被命中"的
    // 方向，其余【仍按原综合打分排序】。与 polyRobust 的关键区别：不夺走打分权。
    // 动机：polyRobust=1 用单薄的"最长存活"取代了原本多因素的打分，实测 arm1 首局
    // 只跑 9285 帧就崩（基线同 rep 65355 帧），形态与 focusPolicy=1 的早期崩盘一致。
    // 代价：9 次段扫掠（polyRobust 的 beam 要 288 次），几乎免费。
    static int polyFilter = 0;
    static long polyFiltered = 0;

    // ---- sel17: 复现 twinject（Netdex/twinject，声称 1CC 风神录 Normal）的选择器 ----
    // 候选 = 不动 + 8 方向 × {普通速度, 低速} = 17 个；分数 = min(首次命中帧, 出界帧) 取最大；
    // 有威胁时不许"不动"；追道具要求"先吃到再谈危险"。详见选择器处的注释。
    static int sel17 = 0;
    static long sel17Diff = 0, sel17Hold = 0, sel17SpeedSw = 0, sel17Tie = 0;

    // ============ 预测精度记录器（doc 79）============
    // 动机：第 6 面 63% 的死亡发生在模型自称 tick=900（"未来 15 秒内没有任何东西会打到我"）
    // 的那一帧 —— 主因是"模型没看见那一击"，不是"时域不够长"。
    // 做法：每次读弹时给所有存活槽位拍照（x,y,vx,vy,st,ex,sp,vmul + 当时自机位置）；k 次读取
    // 之后按【与规划器完全相同的外推规则】预测位置，与实际位置比较，**按弹种分类**累计误差。
    // 分类：0=普通(ex 里既非自机狙也非曲线) 1=自机狙(0x80) 2=曲线/命令(0x10,0x20) 3=两者都有
    // 另记「沿速度方向的投影误差」：>0 表示**实际跑在预测前面**（模型滞后）。
    // 开启：--p predK=6   （注意默认配置下子弹每 2 帧才读一次 ⇒ 6 次读取 ≈ 12 帧时域）
    // ---- 第 3 条：自机狙的纯追踪模型（doc 79 §2）----
    static int aimPursuit = 0;
    static int predK = 0;
    static int psN = 0, psRing = 0, psSlot = 0;
    static int lastSlots = MAX_BULLETS + 1;   // 本帧真正读进来的槽位数（窗口读时 < MAX_BULLETS+1）
    static float[] psX, psY, psVX, psVY, psVM, psPPX, psPPY;
    static byte[] psAlive, psEx;
    static int[] psSt, psSp, psFrame;
    // 统计按【真实帧差 df】归档（不是按"读取次数"）—— 第一版就是在这里搞错了单位，
    // 把 lag=1（=2 帧）当成 1 帧预测，于是测出来的"误差"恰好等于一帧位移（2.9px），
    // 看起来像"模型系统性滞后"，其实是我自己的错。
    static long[,] predCnt = new long[8, 32];   // [弹种×生成状态, 帧差 df]
    static double[,] predSum = new double[8, 32], predSumSq = new double[8, 32], predMax = new double[8, 32], predProj = new double[8, 32], predSpd = new double[8, 32];
    static long predGone = 0, predReuse = 0, predNew = 0;
    static int curFrame = 0;                     // 主循环的帧号，供记录器算真实帧差
    static float lastPx = 192f, lastPy = 402f;   // 供 aim 类重定向用（规划器用的自机位置）
    static long polyUsed = 0;       // 采纳折线结果的帧数
    static long polyDeadFrames = 0; // 最佳折线在第一段内就被命中的帧数（= 无可行逃逸的直接证据）
    static float polyAliveSum = 0f; // 每帧最佳折线的 absTick 之和
    static long polyAliveN = 0;
    static float polyMinSum = 0f;   // 每帧最佳折线的沿程最小净空之和
    static long polyMinN = 0;
    static float bottomMargin = 46f;           // keep this much room below before the bottom edge
    // Weight of the bottom-edge penalty. 1.2 was too weak: bullets leave the screen at the
    // bottom, so the clearance term rewards standing there and 3 of 4 remaining stage-6 deaths
    // were at y~430. Tunable so stronger values can be measured.
    static float edgeW = 1.2f;
    // ---- P6a: deterministic hotspot windows (doc 106) ----
    // Four different parameter sets (ctrl/homey/bm/room) each lost a life at the same
    // stage + framesThisStage, so the wave there is scripted: the death is not a search
    // failure but "standing on a wall while the wave sweeps". These windows let the planner
    // be told about it without disturbing the proven defaults: hotW=0 and hotMode=0 give
    // exactly the old behaviour.
    //   kind 1 = class A (dense bullets + wall hugging) -> penalty applies
    //   kind 2 = class B/C (mid-field slack, sparse sneak attack) -> observe only
    static float hotW = 0f;            // penalty per px of missing edge distance
    static float hotMin = 24f;         // edge distance we want inside a class-A window
    static int hotMode = 0;            // 0 = soft penalty, 1 = also veto directions that gain no room
    static int hotHalfFrames = 240;    // half width of a window, in game frames
    static int curHot = -1;            // hotspot id of the current frame, -1 = none
    // ---- doc 110: two policy knobs earned by the six-arm aimW sweep ----
    // noBombK: F5/F6 showed every single death of every arm happened with bombs==0, and
    //   that "time spent without a bomb" is the best single predictor of death. So when
    //   the stock is empty the bot should buy safety rather than score: the bottom margin
    //   is multiplied by this factor. 1.0 = off (old behaviour exactly).
    // aimSkipStage: S4 is the only stage that gets WORSE as aimW grows (+3% frames at
    //   w=60, and its two hot cards H1/H2 sit there). Skipping the aim pull on one stage
    //   is the cheapest way to keep the boss-to-boss gain without that side effect.
    static float noBombK = 1f;         // bottomMargin multiplier while bombs == 0
    static int aimSkipStage = 0;       // stage on which aimW is ignored, 0 = never
    static readonly int[] HOT_STAGE = { 4, 4, 6, 6, 5, 6, 6, 6 };
    static readonly int[] HOT_FS = { 6587, 30521, 26249, 34352, 2143, 29356, 36470, 46060 };
    static readonly int[] HOT_KIND = { 2, 1, 1, 2, 2, 1, 2, 1 };

    static int HotIdFor(int stage, int fs)
    {
        if (hotW <= 0f && hotMode <= 0) return -1;
        for (int i = 0; i < HOT_FS.Length; i++)
        {
            if (HOT_STAGE[i] != stage) continue;
            if (fs >= HOT_FS[i] - hotHalfFrames && fs <= HOT_FS[i] + hotHalfFrames) return i;
        }
        return -1;
    }

    // Distance to the nearest playfield edge, the quantity a hotspot cares about.
    static float EdgeDist(float x, float y)
    {
        float dx = Math.Min(x - minX, maxX - x);
        float dy = Math.Min(y - minY, maxY - y);
        return Math.Min(dx, dy);
    }

    // Score delta for standing at (x,y) while hotspot 'hot' is open. Monotone in the edge
    // distance and exactly 0 outside hotMin, so it can only ever pull the bot inward.
    static float HotPenalty(int hot, float x, float y)
    {
        if (hot < 0 || hotW <= 0f) return 0f;
        if (HOT_KIND[hot] != 1) return 0f;
        float ed = EdgeDist(x, y);
        if (ed >= hotMin) return 0f;
        return -hotW * (hotMin - ed);
    }

    // ---- P2: boss read layer ----
    // A plausible Enemy*: user-space, non-null, 4-byte aligned. A stale/dangling pointer is
    // the one real failure mode of reading a static object's pointer slot, so every read is
    // gated on this and on the coordinates afterwards.
    static bool BossPtrPlausible(uint p)
    {
        return p >= 0x00010000u && p < 0x7FFF0000u && (p & 3u) == 0u;
    }

    static bool BossCoordOk(float x, float y)
    {
        if (float.IsNaN(x) || float.IsNaN(y)) return false;
        if (float.IsInfinity(x) || float.IsInfinity(y)) return false;
        // Bosses fly in from outside the field, so allow a generous box, not the playfield.
        return x > -400f && x < 800f && y > -200f && y < 900f;
    }

    // Reward for being under the boss. Defined per 100 px so the weight is readable:
    // aimW=10 means "200 px off costs 20 points", which is the same order as 3 frames of
    // survival (ttW=0.08) or 28 px of clearance (0.7/px). Only ever applied inside the
    // safest tier, so it can reorder equally-safe directions but never outvote safety.
    static float AimPenalty(float w, float tx, float bossX)
    {
        if (w <= 0f) return 0f;
        return -w * Math.Abs(tx - bossX) * 0.01f;
    }

    // Bottom margin actually in force this frame. Every death of every arm in doc 110
    // happened with bombs == 0, so the moment the stock is empty the bot should widen its
    // safety band instead of optimising the goal. noBombK=1 (default) reproduces the old
    // number exactly, so the feature is invisible unless asked for.
    static float BmEffective(float bombs)
    {
        if (noBombK <= 1f || bombs > 0f) return bottomMargin;
        return bottomMargin * noBombK;
    }

    // Exact remaining time of the current spellcard, in frames. g_Gui's version is an i32
    // second count that only boss 0 updates, so it is a UI value, not the truth.
    static int SpellFrames(int thresh, int cur) { return thresh - cur; }
    // Anti-cornering experiment. Measured on practice Easy stage 6: 6 deaths with roomW=0.65 vs 5
    // with it off - no improvement (within noise) and closeCall got WORSE (21363 vs 17855). It
    // cannot work at the bottom edge: 5 of the 6 deaths were at y~430 (maxY=432), where the
    // bottom wall bounds `room` equally for every horizontal direction, so the term adds no
    // discrimination exactly where it was needed. OFF by default; kept only as a tunable.
    // 0x80 = UpdateBulletDirChangeAimAtPlayer 的建模方式。
    // 真机制（BulletManager.cpp:843-873）是**周期性**的：只在 commandStates[3].timer>=duration
    // 时才朝玩家重瞄一次，timer 归零；两次重瞄之间**角度固定、走直线、速度线性衰减到 0**。
    //   0 = 旧模型：每帧朝玩家重瞄、速度恒定（高估追击性 + 高估行进距离）
    //   1 = 直线外推：直接用当前 vx/vy（角度固定走直线这点是对的；忽略速度衰减 -> 保守高估距离）
    static int aimMode = 0;
    // 方向一致性权重。原本硬编码 +5，而同一 tier 内 tick 的差距可达 (600-240)*ttW ≈ 29 分，
    // 所以一致性比"多活几十帧"弱 6 倍 -> bot 会在几个"各自都安全"的方向间横跳，
    // 而振荡路径从未被评估过。这正是 doc 34 那个矛盾的成因：
    // 死亡时被选中的方向仍是 tier 4（预言 >=240 帧），实际 30 帧内就死。
    static float persistW = 5f;
    // 反向惩罚：明确惩罚"掉头"（与上一帧方向完全相反）
    static float reverseW = 0f;
    // 生成中子弹的真实速度倍数（BulletManager.cpp:1067-1092）：
    //   BULLET_SPAWNING_FAST(2)   -> pos += velocity / 2.0f
    //   BULLET_SPAWNING_NORMAL(3) -> pos += velocity / 2.5f
    //   BULLET_SPAWNING_SLOW(4)   -> pos += velocity / 3.0f
    // 而且动画播完之前它 goto update_timers，根本不参与 do_collision。
    // bot 原来一律用全速 velocity 扫掠 -> 对这些弹的空间预言是错的。
    //   0 = 旧行为（全速）   1 = 只按状态减速   2 = 两段式（前 n 帧减速且不可致命，之后全速）
    static int spawnVel = 0;
    // 边界夹紧：游戏把自机位置夹在 [minX,maxX]x[minY,maxY] 里，所以指向墙外的那个
    // 速度分量实际位移是 0。bot 原来按完整速度做扫掠 -> 会以为自己"往左下让开了"，
    // 而实际在底边上并没有向下位移，于是被普通直线弹直接命中。
    // 实测（doc 47）：82% 的普通弹死亡是"弹在逼近 + 扫掠却报 tick>=90"。
    //   0 = 旧行为（不夹紧）   1 = 按边界把越界轴置 0
    static int wallClamp = 0;
    static float ttW = 0.08f;      // 存活时间 tick[d] 的权重（原来硬编码 0.08）
    static bool speedSearch = false;     // MEASURED no gain: deaths 10.0 vs 9.5 and bombs 33.0 vs 31.5 with it
                                     // ON (n=2 each) - slightly worse, within noise. Code kept behind the
                                     // switch for a future full 8x2 search.
    static long focusOverrides = 0;
    static float landW = 0.35f;     // weight of the 2nd-order landing-spot survival term
    static float landCap = 90f;    // cap, so it cannot outvote the tier or the goal
    static float roomW = 0f;
    static float roomCap = 48f;
    // ---- M1' 字典序 rollout 内核（doc 119/120/121）----
    // 病根不是信息而是目标函数：doc119 里 bot 56/80 合成场、字典序(lin) 79/80；A3/A4 的
    // 后悔分析里 bot 在致死那一步的实选动作在「存活帧」这一维上恒为 0（一步就踩进致命盒）。
    // 这里把「加权和打分」换成「字典序先验」：(H 帧存活计数, 1px 量化后的轨迹最小净空)，
    // 并列时仍用原来的加权 score 决定（保留目标/扎营/边距等旧偏好，避免新内核乱跑）。
    // 内核语义与 p7_a1.py 的 lin rollout、p7_m1e.py 的 vq 逐字一致：曲线弹不可预测 -> 不进模型；
    // 生成中的弹（sp>0）在 k<sp 帧不可致命；撞墙重分配与 A1.step 相同。
    static int lexiRoll = 0;        // 0 = off（旧行为逐字节不变） 1 = 字典序内核
    static int lexiH = 8;           // rollout 时域（帧）。vq9H8 = 真实 7 场 7/7
    static int lexiQuant = 1;       // 第二关键字量化步长（px），压掉 float 抖动造成的等价抖动
    static long lexMsTicks = 0;     // 内核耗时（只统计 rollout 本身）
    static long lexCalls = 0;
static int lexiM2 = 0;          // 1 = M2': lex may override the planner only on strictly longer survival
static int lexiFocus = 0;       // 1 = 18 候选（9 方向 × {普通,低速}，动作空间与 twinject 一致）
static bool usePlannerV2 = false;   // --plannerv2: 两段折线 + 移位缓存 + 时间衰减危险场（默认关，便于与 78 同口径 AB）
static int lexFocusSw = 0;      // 统计：内核把步长换掉的次数
    static int stopAtStage = 0;                // 0 = never; otherwise end the run on this stage
    // Practice mode never changes stage, so the end of the run is detected as framesThisStage
    // going frozen. That timer keeps advancing through the stage and the boss dialogue (proven
    // by the round-2 logs) and only stops once the stage chain is torn down and the result
    // screen takes over.
    static int frozenLimit = 0;                // 0 = off
    // ---- reproducibility tooling ----
    // g_Rng = 0x0049FE20, Rng { u16 seed; u16 seedBackup; u32 generationCount; } (8 bytes).
    // ReplayManager.cpp:413 does exactly this when playing a replay, so forcing `seed` here
    // is the same operation the game itself performs - just with a value of our choosing.
    const uint G_RNG = 0x0049FE20;
    static int fixSeed = -1;                   // 0..65535, -1 = off
    static int seedAt = 200;                   // write the seed ONCE, at this exact game frame
    static int seedUntil = 300;                // (legacy: re-write while below this)
    static string logPath = @"C:\touhou\bot.log";   // per-instance so two bots can run at once
    static bool frameLock = false;              // one decision per GAME frame, input held in between
    static bool bmSync = false;                 // --bmsync: zero-invasion end-of-calc-chain 60fps sync (g_BulletManager.updateCount)
    // readEvery>0 = 子弹/敌机表【每帧】重读（默认每 2 帧）。动机：奇数帧的决策用的是落后
    // 1 帧（约 2.9px）且看不到该帧新生成弹的世界模型 —— doc 79 的实测发现。
    static int readEvery = 0;
    // ---- 子弹表按窗口读（doc 79 第 2 条）----
    // readMs 是循环体工作量的一半（0.25/0.486ms），大头是那次 3.5MB/1025 槽位的全表读。
    // 旧失败优化用的是"活弹【数量】+余量"——数量 != 最大槽位索引，所以会漏掉高位的弹。
    // 这里改成"最大活弹【索引】+余量"：窗口只增不减，并每 fullReadEvery 轮做一次全读兜底。
    // bulletWin=0（默认）= 保持原来的全表读，行为完全不变。
    static int bulletWin = 0;
    static int fullReadEvery = 60;
    static int bulletReadTop = 0;      // 当前窗口（槽位数）；0/大于上限 = 全读
    static int bulletMaxIdx = 0;       // 全读时观测到的最大活弹索引
    static long fullReads = 0, readCalls = 0, maxSeenEver = 0;   // 诊断：窗口为什么长不大
    static int lastDecisionFs = -1;
    const uint G_SUPERVISOR = 0x00575950;
    // P0-fix (PlannerV2): the old 0x0B0 pointed into the middle of the structure, so --pinmult
    // was writing a float where the supervisor keeps unrelated data. 0x178 is the field
    // that every Enemy/Bullet velocity is actually scaled by (Curve2.C2Build reads the same one).
    const int OFF_FRAMERATE_MULT = 0x178;
    const uint ADDR_USERELPATH = 0x00575C3C;   // g_GameWindow.usesRelativePath: bypasses the 60fps limiter
    // ---- focus-loss immunity (doc 98) ----
    // th07 HARD-STOPS when the window loses activation. WindowProc sets g_GameWindow.isAppActive
    // = wParam on WM_ACTIVATEAPP (main.cpp:259-269), and GameWindow::Render() returns immediately
    // when it is 0 (main.cpp:338-349) - i.e. BEFORE g_Chain.RunCalcChain() (main.cpp:373) and
    // BEFORE g_FrameCount++ (main.cpp:458). The game produces ZERO frames while unfocused; it does
    // not merely slow down. Field evidence: one 764.6 s run logged 21530 frames = 28 fps average,
    // which is ~150 s at full rate followed by ~615 s of nothing (pacedFps=28, paceTimeout=2501).
    // There is no config switch for this (every isAppActive/isAppInactive/SetWindowActive site in
    // the decompile is inside main.cpp; th07.cfg cannot express it).
    // Writing 1 into isAppActive each frame keeps the game simulating while we are in the
    // background, WITHOUT stealing focus - stealing it would fight whatever the user is doing on
    // the same desktop. Struct: GameWindow @0x00575C20 (main.cpp:65), isAppActive at +0x08,
    // C_ASSERT(sizeof(GameWindow) == 0x2C) at main.cpp:63. Independent cross-check: the
    // long-working ADDR_USERELPATH above is +0x1C, exactly where that same layout puts it.
    const uint ADDR_ISAPPACTIVE = 0x00575C28;  // g_GameWindow.isAppActive (i32, 1 = active)
    static int keepActiveAddr = 0;             // 0 = off (default); see --keepactive
    static long kaWrites = 0, kaFixes = 0;     // writes issued / frames found deactivated
    static readonly byte[] kaBuf = new byte[4];
    static readonly byte[] kaRead = new byte[4];
    static bool unthrottle = false;
    // ---- game-side frame-rate pacer (doc 82) ----
    // 0 = off. >0 = target frames per second imposed on the GAME by freezing its process
    // between scheduled frame slots. This is the only way to an intermediate rate: th07's
    // limiter has no adjustable knob (main.cpp:388-443 hardcodes 1.0/60.0; main.cpp:572-573
    // hardcodes a 60 Hz fullscreen mode), and --unthrottle short-circuits both, which leaves
    // the game faster (0.45 ms/frame) than the bot's own work (~0.5 ms).
    static int fpsTarget = 0;
    static IntPtr hPace = IntPtr.Zero;   // PROCESS_SUSPEND_RESUME handle, only when pacing
    // Pacer wait mode: 0 = pure spin to the slot deadline (default; measured to hit the deadline
    // exactly), 1 = hybrid Thread.Sleep + spin (gentler on the CPU but Thread.Sleep overshoots the
    // deadline, which cost 11% of the frame rate in-game: pacedFps=129 vs target 144).
    static int paceSleep = 0;
    static bool paceDebug = false;   // dump the first 15 pacer slots to the log
    static string pacerNote = null;      // recorded before the log exists, flushed after it opens
    static bool pinMult = false;               // force effectiveFramerateMultiplier to exactly 1.0
    // ---- death forensics ----
    // A rolling snapshot of the last frames before each death, so a death can be attributed
    // to an actual object instead of a guess. Each frame records the NEAREST hazard's
    // position relative to the player, its box size and its exFlags - over a dozen frames
    // the convergence of that hazard shows what actually killed the bot.
    struct Snap
    {
        public int f, fs, nb, ne, dir, pdir; public float px, py, tick, gap, hx, hy, hw, hh, power; public ushort ex;
        public float bvx, bvy, pvx, pvy;   // 致命弹速度 / 自机真实速度
        // 决定性二分测试：用自机【真实速度 pv】对全部弹求最小命中 tick
        //   actTick 小 而 tick 大  => 扫掠用的速度不是游戏会产生的速度（模型-执行不一致）
        //   actTick 也大            => 模型对凶手根本是瞎的（看不见/算错轨迹）
        public float actTick;
        public float knx, kny, kbvx, kbvy;  // actTick 最小的那颗弹（推定凶手）
        public ushort kex; public int ksp;  // 它的 exFlags 与生成计时器 timer2
        // 决定 tick[bestDir] 的那颗弹（= 真正定义 s.tick 的威胁）。tick=0 时就是它把
        // 所有候选方向都判成"已死"的元凶，所以要连 state / vmul / sp 一起记下来。
        public float tht, thx, thy, thbvm;
        public ushort thex; public int thsp, thst;
        // doc126 仪器化：把决策层的内部量留在环里，死亡现场才能回看"在线到底选了什么、为什么"
        public int ldir, plandir, lsurv, bsurv, over;
    }
    const int RING = 120;   // doc126：14 -> 120，死亡前 2 秒的逐帧决策都能回看
    static Snap[] ring = new Snap[RING];
    static int ringIdx = 0;
    // doc126：决策层当前帧的关键内部量（-1 = 本帧未用 / 未计算），由环快照抄进 Snap
    static int dbgLexDir = -1, dbgPlanDir = -1, dbgLexSurv = -1, dbgBaseSurv = -1, dbgOver = -1;
    static float lastDeaths = 0f;
    // 把 SNAP 环的转储抽出来：DEATH 和 BOMB 都要用。
    // 理由：炸弹的触发条件只有 `rawTick < deathbombTicks(4) || dbState`，也就是
    // 【每一次放 B 都是最后一刻的决死B】——所以每一次放 B 都是一次"差点死"，
    // 必须和死亡一样接受同样的审视（tag 用 BSNAP 以便区分）。
    static void DumpRing(string tag)
    {
        if (log == null) return;
        for (int k = 0; k < RING; k++)
        {
            Snap s = ring[(ringIdx + k) % RING];
            if (s.f == 0 && s.fs == 0 && s.nb == 0) continue;
            log.WriteLine(string.Format(
                "  {0} f={1} fs={2} near=({3:F1},{4:F1}) box=({5:F1},{6:F1}) ex=0x{7:X4} gap={8:F1} tick={9:F1} tier_dir={10} nb={11} ne={12} pow={13:F0}",
                tag, s.f, s.fs, s.hx, s.hy, s.hw, s.hh, s.ex, s.gap, s.tick, s.dir, s.nb, s.ne, s.power)
                + string.Format(" bv=({0:F2},{1:F2}) pv=({2:F2},{3:F2}) pdir={4}", s.bvx, s.bvy, s.pvx, s.pvy, s.pdir)
                + string.Format(" actTick={0:F1} K=({1:F1},{2:F1}) Kbv=({3:F2},{4:F2}) Kex=0x{5:X4} Ksp={6}", s.actTick, s.knx, s.kny, s.kbvx, s.kbvy, s.kex, s.ksp)
                + string.Format(" THt={0:F1} TH=({1:F1},{2:F1}) THex=0x{3:X4} THst={4} THsp={5} THvm={6:F3}", s.tht, s.thx, s.thy, s.thex, s.thst, s.thsp, s.thbvm)
                + string.Format(" LEX ldir={0} plandir={1} lsurv={2} bsurv={3} over={4}", s.ldir, s.plandir, s.lsurv, s.bsurv, s.over));
        }
    }
    // ---- lasers ----
    // PCB keeps lasers in their own array inside g_BulletManager, right after bullets[]:
    //     bullets[0] = 0x63B218, 1025 * 0xD68  =>  lasers[0] = 0x995F80
    // and sizeof(Laser) == 0x4EC (verified by summing the fields against the C_ASSERT).
    // They are NOT AABBs - Player::CalcLaserHitbox tests a rotated segment plus a width - so
    // each laser is approximated here as a chain of small boxes along its segment, which lets
    // the existing SweptBox planner handle it with no other changes.
    const uint ADDR_LASERS = 0x995F80;
    const uint ADDR_BM_UPDATE_COUNT = 0x009A9A94; // g_BulletManager.updateCount (Priority 12 end-of-calc-chain)
    const int LASER_STRIDE = 0x4EC;
    const int MAX_LASERS = 64;
    const int OFF_L_POS = 0x498, OFF_L_ANGLE = 0x4A4, OFF_L_START = 0x4A8, OFF_L_END = 0x4AC;
    const int OFF_L_WIDTH = 0x4B4, OFF_L_HITSTART = 0x4C4, OFF_L_HITEND = 0x4D0;
    const int OFF_L_INUSE = 0x4D4, OFF_L_FLAGS = 0x4E4, OFF_L_STATE = 0x4E8;
    const int LASER_CELL_SPACING = 10;   // px between sample boxes along the beam
    const int LASER_MAX_CELLS = 28;      // per laser
    static byte[] laserBuf = new byte[MAX_LASERS * LASER_STRIDE];
    static Enm[] laserCells = new Enm[512];
    static int nLaserCells = 0, nLasers = 0;
    // ---- command-driven bullets (exFlags 0x20 / 0x10) ----
    // BulletCommandState commandStates[5] sits at 0xC8C inside Bullet (each 0x2C):
    //   timer(ZunTimer, current @+8) speed @+0xC  angle @+0x10  vec3 @+0x14  duration @+0x20
    // Which is right because 0xC14 + 5*0x18 (commands) + 5*0x2C = 0xD68 == sizeof(Bullet).
    //   0x20 -> UpdateBulletTargetAngle:   angle += cmd2.angle ; speed += cmd2.speed  (an arc)
    //   0x10 -> UpdateBulletTargetVelocity: velocity += cmd1.vec3                     (a ramp)
    // Both stop when timer reaches duration. With those numbers the future position of such a
    // bullet is fully determined, so it is predicted exactly instead of being extrapolated
    // linearly with a 3px pad.
    const int OFF_CS1 = 0xCB8, OFF_CS2 = 0xCE4;
    // Bullet.timer2.current：生成动画剩余帧数（BulletManager.cpp:1068 `bullet->timer2--`）。
    // 偏移由结构序推出并经 commandStates[0]=0xC8C（= OFF_CS1 - 0x2C）交叉验证：
    //   spawnDelay 0xBF0, unused_be0[4] 0xBE0..0xBF0, timer2 0xBD4..0xBE0, ZunTimer.current = +0x08
    const int OFF_SPAWN_T2CUR = 0xBDC;
    const int CS_TIMER_CUR = 0x08, CS_SPEED = 0x0C, CS_ANGLE = 0x10, CS_VEC3 = 0x14, CS_DURATION = 0x20;
    const int CURVE_MAXK = 10, CURVE_STRIDE = 3, CURVE_MAX = 320;
    static float[] curvePts = new float[CURVE_MAX * CURVE_MAXK * 2];
    static float[] curveHW = new float[CURVE_MAX], curveHH = new float[CURVE_MAX];
    static int[] curveN = new int[CURVE_MAX];
    static int nCurve = 0;
    static int exHistEvery = 0;                // if >0, log an exFlags histogram every N frames
    static bool noLasers = false;              // A/B switch: ignore the laser array entirely
    // Measured on stage-4 practice n=5/arm: curve path modelling gave 5.2 deaths vs 3.4 with
    // the plain linear+3px pad, so the model is OFF by default. Keep it behind --curve until
    // the command-state semantics are actually verified against live bullets.
    static bool noCurve = true;
    // M5: 判决器是否把曲线弹（ex&0x30）也当线性危险物纳入模型。
    // 默认 false = 与 A1 一致地整类跳过；true = 用当前速度线性外推（不建模转向）。
    // 动机：2026-11-21 b1b2 在线局 3 次死亡中 2 次的凶手弹 ex=0x0020，正被这个跳过吃掉。
    // Stage1 P0-1 (doc142): default ON. 2026-11-27 battery: salog_all25 19/25 -> 23/25,
    // real32 26/32 -> 30/32 (+4 on both sets); doc128 already showed 2 of 3 modern death
    // scenes were killed by an ex&0x30 curve bullet. --lexcurveoff restores the old behavior.
    static bool lexCurve = true;
    // doc136：净空饱和 + 射击对齐奖励（默认关；先在 --lexreplay18 里验证，不动现役行为）
    static int lexSat = 0;        // >0：最小净空饱和到这个像素数（安全余量边际收益归零）
    static int lexAim = 0;        // >0：落点与目标 x 对齐的奖励权重（像素当量，满额对齐=+lexAim）
    static int lexBot = 0;        // >0：落点贴底(py>402)的惩罚权重（像素当量，贴底=扣 lexBot）
    static float lexEndX = 0f;    // LexRoll 最后一次 roll 的落点（供 LexQ 使用）
    static float lexEndY = 0f;
    static int gAlN, gAlTot, gBotN, gBotTot, gFocN, gFocTot, gSwN;   // replay18 对齐/贴底/focus 聚合 + focus 切换次数
    static double gGap;
    // M6: 离线回放里仿真"命令 -> 位移"的 K 帧作动延迟（0 = 关闭，与旧口径一致）。
    // 依据 doc129：实测 dp(f) = dir(pdir(f-3))，三窗 lag3 命中 1.00/0.95/1.00。
    static int lexLag = 0;
    // M8（doc132）：前缀感知。回放/在线都用 --lexlag 模拟「命令 K 帧后才生效」，但选择器
    // 一直假设本帧命令立刻生效，于是把「未来 K-1 帧已被历史命令锁死」这段当成自由变量。
    // lexPre = 前缀帧数（=lexLag-1）；lexPreD[i] = 第 i 个已提交帧的方向（-1=未知，退回候选）。
    static int lexPre = 0;
    static int[] lexPreD = new int[4] { -1, -1, -1, -1 };
    static int[] lexPreF = new int[4] { 0, 0, 0, 0 };
    // ---- Stage1 (doc142): switches and counters for the three P0 patches ----
    // P0-2: online decision prefix. doc129 measured dp(f) = dir(pdir(f-3)); the beam branch
    // already fed the two committed commands in as a prefix, the 18-candidate path never did.
    static int lexPreOnline = 2;
    static bool lexPreOnlineExplicit = false;
    // P0-3: invulnerability model. lexSafe = leading rollout frames where a bullet cannot kill
    // (only state==ALIVE can die); pressing B while invulnerable just burns a bomb.
    static int lexSafe = 0;
    static int invMaxSeen = 0;
    static long invSafeFrames = 0, bombSuppInv = 0;
    static bool noInvModel = false;    // --lexnoinv: switch P0-3 off for A/B
    static float lexPad = 0f;    // --lexpad: extra px on LexRoll/LexRollSeq death checks (delay robustness)
    // ---- M9（doc141）：MPC + 束搜索 ----
    // 依据 doc129 的实测：命令写出的第 t 帧在第 t+3 帧才生效 ⇒ 决策周期物理上就是 3 帧，
    // 于是「每 3 帧决策一次、一次提交整段计划」既更正确（前缀 2 帧锁死）又摊薄成本。
    // 结构与离线原型 p9_beam.py 的 beam 模式同构：宽度 lexBeamW、深度 lexBeamD 段、
    // 每段 lexBeamSeg 帧恒定方向；节点主键 = (存活帧, LexQ 净空, 首段是否移动)。
    // 默认 lexBeamW = 0 ⇒ 完全走原来的 18 候选路径，行为不变。
    static int lexBeamW = 0;
    static int lexBeamD = 3;
    static int lexBeamSeg = 3;
    static int[] lexQd = new int[24];          // 已提交但尚未执行的命令队列（方向）
    static bool[] lexQf = new bool[24];        // 同上的 focus 标记
    static int lexQn = 0;
    static int[] lexWrD = new int[8];          // 每帧真正写出的命令（环形，8 足够）
    static bool[] lexWrF = new bool[8];
    static int lexWrN = 0;
    static int lexBeamCalls = 0, lexBeamDec = 0;
    static bool noDeathbomb = false;           // A/B switch: disable the real PLAYER_STATE_DEAD deathbomb
    static bool noFocus = false;               // --nofocus: challenge switch (forbid Shift focus in planner & input)
    static bool noFire = false;                // --nofire: challenge switch (forbid Z shot; pacifist/timeout probe)
    static bool noBomb = false;                // --nobomb: challenge switch (forbid all bombs, both predictive & db)
    static int memInputAddr = 0;             // if set, drive the game through its input mailbox
    static int targetPid = 0;                  // 0 = first th07 process
    static int bombHold = 0;                   // frames left to keep the BOMB bit asserted
    // doc144: the mailbox only reaches the player through ReplayManager's prio-16 record
    // pass (after Player::OnUpdate), which costs a full frame. Writing g_CurFrameGameInput
    // directly during the pacer freeze lands before Player::OnUpdate in the SAME frame.
    static int gameInputAddr = 0;              // --gameinput [hex]: mirror the mask here too
    static bool giLive = false;                // mirror only during gameplay
    static long giWrites = 0;
    static bool still = false;                  // isolate game determinism from bot input timing
    static int hashEvery = 0;                  // 0 = off; otherwise log a state fingerprint every N frames
    // ---- replay injection mode ----
    // 用录像解出来的逐帧按键直接驱动 mailbox，绕过搜索。用于验证"录像能不能复现"。
    // 录像的 replayInputs[] 就是按每面帧号索引的，所以索引取 gs.framesThisStage。
    static bool repMode = false;
    static ushort[] repKeys = null;
    static int repSeed = -1, repSeedMode = -1, repStage = 1;
    static int repLastFs = -1, repMissed = 0, repFrames = 0, repChanges = 0, repLastKey = -1, repSeedWrites = 0, repMenuPress = 0;

    static void LoadReplayKeys(string path)
    {
        var list = new List<ushort>();
        foreach (var ln in File.ReadAllLines(path))
        {
            if (ln.Length == 0 || ln[0] == 'f') continue;          // 表头 frame,key,unk
            int c = ln.IndexOf(',');
            if (c < 0) continue;
            int c2 = ln.IndexOf(',', c + 1);
            string ks = (c2 < 0) ? ln.Substring(c + 1) : ln.Substring(c + 1, c2 - c - 1);
            ushort v; if (ushort.TryParse(ks, out v)) list.Add(v);
        }
        repKeys = list.ToArray();
        Console.WriteLine("REP_KEYS loaded=" + repKeys.Length + " from " + path);
    }
    struct Blt { public float x, y, hw, hh, vx, vy; public float vmul; public int sp; public ushort ex; public int st; public int slot, cid; public byte grazed; }
    struct Itm { public float x, y, vx, vy; public byte type, state; public bool onscreen; }
    struct Enm { public float x, y, hw, hh, vx, vy; }
    struct EnmKin
    {
        public byte moveMode, interpEasing, mirror, disableMove, trailFlags;
        public float velX, velY, angle, angleVel, speed, accel;
        public float orbitAngle, orbitAngleVel, orbitRadius, orbitRadialVel;
        public float interpX, interpY, interpStartX, interpStartY;
        public int interpTimer, interpStartTime;
        public float rawHx, rawHy;
        public short trailCount, trailInterval;
        public int histSlot;
    }
    const int MAX_TRAIL_ENEMIES = 32;
    const int MAX_TRAIL_HIST = 96;
    static EnmKin[] enKin = new EnmKin[MAX_ENEMY_READ * 4];
    static bool[] enHasEx = new bool[MAX_ENEMY_READ * 4];
    static bool[] enIsBoss = new bool[MAX_ENEMY_READ * 4];
    static Enm[] softEnemies = new Enm[MAX_ENEMY_READ * 2];
    static int nSoftEnemies = 0;
    static float curEffectiveMult = 1.0f;
    static float[] enHistX = new float[MAX_TRAIL_ENEMIES * MAX_TRAIL_HIST];
    static float[] enHistY = new float[MAX_TRAIL_ENEMIES * MAX_TRAIL_HIST];

    static IntPtr hwnd, hProc;
    static IntPtr screenDC, memDC, dib, dibBits;
    static byte[] bulletBuf = new byte[(MAX_BULLETS + 1) * BULLET_STRIDE];
    static byte[] itemBuf = new byte[MAX_ITEMS * ITEM_STRIDE];
    static byte[] enBuf = new byte[EN_BLOCK];
    static byte[] headBuf = new byte[16];
    static byte[] statBuf = new byte[0x100];
    static byte[] frame = new byte[PW * PH * 4];
    static Blt[] bullets = new Blt[MAX_BULLETS + 1];
    static Enm[] enemies = new Enm[MAX_ENEMY_READ * 4];
    static Itm[] items = new Itm[MAX_ITEMS];
    static int nBullets = 0, nItems = 0, nEnemies = 0;
    static int fieldScreenX, fieldScreenY;
    static StreamWriter log;
    static bool kLeft, kRight, kUp, kDown, kShift, kZ;
    // Ctrl(SKIP=0x100) 自动跳过对话：只在 stage>=1 且本帧无弹幕时按住。缺省 skipOn=0 => 逐位旧行为。
    static int skipOn = 0;
    static bool kSkip = false;
    static long skipHold = 0;

    // With memory input the real keyboard must stay completely untouched: keybd_event is
    // global, so it would also drive any OTHER th07 instance sharing the desktop.
    static void KeyEvent(byte vk, byte scan, bool down, bool ext)
    { if (memInputAddr != 0) return; uint f = down ? 0u : KEYUP; if (ext) f |= EXT; keybd_event(vk, scan, f, IntPtr.Zero); }

    static int lastMask = 0;
    static long pushCount = 0;
    // 输入洞察仪器：区分"bot 自己没按 Z"和"游戏侧把输入吃掉"
    static long zOffPush = 0;      // 推出去的 mask 里 Z(0x001) 为 0 的次数
    static long zeroPush = 0;      // 推出去的 mask 整个为 0 的次数
    static long mbMismatch = 0;    // 写完立刻读回、内容不一致的次数
    static void PushInput()
    {
        if (!sandboxMode && memInputAddr == 0) return;
        int m = 0;
        if (kZ) m |= 0x001;
        if (bombHold > 0) m |= 0x002;
        if (kShift) m |= 0x004;
        if (kUp) m |= 0x010;
        if (kDown) m |= 0x020;
        if (kLeft) m |= 0x040;
        if (kRight) m |= 0x080;
        if (kSkip) m |= 0x100;
        lastMask = m; pushCount++;
        if ((m & 0x001) == 0) zOffPush++;
        if (m == 0) zeroPush++;
        if (!sandboxMode)
        {
            byte[] b = new byte[2]; b[0] = (byte)(m & 0xFF); b[1] = (byte)((m >> 8) & 0xFF);
            IntPtr w; WriteProcessMemory(hProc, (IntPtr)memInputAddr, b, 2, out w);
            if (gameInputAddr != 0 && giLive) { WriteProcessMemory(hProc, (IntPtr)gameInputAddr, b, 2, out w); giWrites++; }
            // 写完立刻读回：如果不一致，说明这个地址游戏自己也在写（竞态）
            uint rb = ReadU32((uint)memInputAddr);
            if ((rb & 0xFFFFu) != (uint)(m & 0xFFFF)) mbMismatch++;
        }
        if (bombHold > 0) bombHold--;
    }
    static void SetDir(bool left, bool right, bool up, bool down)
    {
        if (left != kLeft) { KeyEvent(VK_LEFT, 0x4B, left, true); kLeft = left; }
        if (right != kRight) { KeyEvent(VK_RIGHT, 0x4D, right, true); kRight = right; }
        if (up != kUp) { KeyEvent(VK_UP, 0x48, up, true); kUp = up; }
        if (down != kDown) { KeyEvent(VK_DOWN, 0x50, down, true); kDown = down; }
    }
    static void SetShift(bool v) { if (v != kShift) { KeyEvent(VK_SHIFT, 0x2A, v, false); kShift = v; } }
    static void SetZ(bool v) { if (v != kZ) { KeyEvent(VK_Z, 0x2C, v, false); kZ = v; } }
    static void TapX() { if (sandboxMode || memInputAddr != 0) { bombHold = 5; return; } KeyEvent(VK_X, 0x2D, true, false); Thread.Sleep(18); KeyEvent(VK_X, 0x2D, false, false); }

    // ---------- focus-loss immunity (doc 98) ----------
    // Called once per frame from the main loop. See ADDR_ISAPPACTIVE for why this exists.
    static void KeepActiveTick()
    {
        if (keepActiveAddr == 0) return;
        IntPtr rd;
        // Count the frames the OS had marked us inactive: without the write below those are frames
        // the game did not simulate at all. This counter is the evidence that the fix was
        // load-bearing, and it measures how often the desktop was being used for something else.
        // Dedicated buffer: ReadU32() shares statBuf with the decision path, do not disturb it.
        if (ReadProcessMemory(hProc, (IntPtr)keepActiveAddr, kaRead, 4, out rd) && (int)rd == 4
            && BitConverter.ToInt32(kaRead, 0) == 0) kaFixes++;
        kaBuf[0] = 1; kaBuf[1] = 0; kaBuf[2] = 0; kaBuf[3] = 0;   // little-endian i32 = 1
        IntPtr w;
        WriteProcessMemory(hProc, (IntPtr)keepActiveAddr, kaBuf, 4, out w);
        kaWrites++;
    }
    // --keepactivetest: logic-only. There is no game process offline, so this checks the two things
    // that can be checked without one - the struct arithmetic that produced the address, and the
    // little-endian encoding written into it. It does NOT prove the game keeps running; only an
    // in-game run can (watch kaFixes > 0 in the DONE line while the game is in the background).
    static void KeepActiveSelfTest()
    {
        int pass = 0, fail = 0;
        Action<bool, string> chk = (ok, name) =>
        {
            if (ok) { pass++; Console.WriteLine("PASS " + name); }
            else { fail++; Console.WriteLine("FAIL " + name); }
        };
        chk(ADDR_ISAPPACTIVE == 0x00575C28u, "isAppActive == GameWindow(0x575C20) + 0x08");
        chk(ADDR_USERELPATH - ADDR_ISAPPACTIVE == 0x14u, "usesRelativePath(+0x1C) - isAppActive(+0x08) == 0x14");
        chk(ADDR_USERELPATH < 0x00575C20u + 0x2Cu, "usesRelativePath sits inside sizeof(GameWindow)==0x2C");
        chk(BitConverter.ToInt32(new byte[] { 1, 0, 0, 0 }, 0) == 1, "written bytes decode as i32 1");
        chk(BitConverter.ToInt32(new byte[] { 0, 0, 0, 0 }, 0) == 0, "an all-zero word reads back as the deactivated value");
        // The counter must treat 0 (deactivated) as a fix and 1 (active) as nothing to do.
        Action<byte[], bool> counts = (v, want) => chk(BitConverter.ToInt32(v, 0) == 0 == want, "counter: value " +
            (want ? "0 counts as deactivated" : "1 does not count"));
        counts(new byte[] { 0, 0, 0, 0 }, true);
        counts(new byte[] { 1, 0, 0, 0 }, false);
        Console.WriteLine("KEEPTST PASS=" + pass + " FAIL=" + fail);
    }

    // ---------- process memory helpers ----------
    static bool ReadBytes(uint addr, byte[] buf, int n)
    {
        IntPtr rd;
        return ReadProcessMemory(hProc, (IntPtr)(int)addr, buf, n, out rd) && (int)rd == n;
    }
    static float ReadF32(uint addr)
    {
        if (!ReadBytes(addr, statBuf, 4)) return float.NaN;
        return BitConverter.ToSingle(statBuf, 0);
    }
    static uint ReadU32(uint addr)
    {
        if (!ReadBytes(addr, statBuf, 4)) return 0;
        return BitConverter.ToUInt32(statBuf, 0);
    }
    static byte ReadU8(uint addr)
    {
        if (!ReadBytes(addr, statBuf, 1)) return 0;
        return statBuf[0];
    }

    // All the run-state numbers worth logging, straight from the process.
    struct GameState
    {
        public float px, py, power, lives, bombs, bombsUsed, deaths;
        public int stage, framesThisStage, retries, score, graze, difficulty;
        public int playerState, respawnTimer;   // Player+0xB408 / +0xB3F8
        public int borderState, borderInvuln;   // Player+0x240D / +0x23FC
        public bool bossOk;                     // boss pointer resolved and coordinates sane
        public float bossX, bossY;              // Enemy.pos
        public int bossLife, bossMaxLife;       // Enemy.life / maxLife
        public int spellFrames;                 // thresh - cur, exact remaining spell frames
        public int spellIdx;                    // spellcardInfo.spellcardIdx, -1 = none
        public int spellSec;                    // g_Gui seconds, UI only
        public bool spellActive;
    }

    static GameState ReadState()
    {
        GameState s = new GameState();
        s.px = ReadF32(G_PLAYER + OFF_PLAYER_POS);
        s.py = ReadF32(G_PLAYER + OFF_PLAYER_POS + 4);
        uint globals = ReadU32(G_GAMEMANAGER + OFF_GM_GLOBALS);
        s.stage = (int)ReadU32(G_GAMEMANAGER + OFF_GM_STAGE);
        s.framesThisStage = (int)ReadU32(G_GAMEMANAGER + OFF_GM_FRAMES);
        s.difficulty = (int)ReadU32(G_GAMEMANAGER + OFF_GM_DIFFICULTY);
        // Player state machine. Die() only flags PLAYER_STATE_DEAD(2); the life is actually
        // lost when UpdateDeath() counts respawnTimer down to 0, and UpdateBorderAndBombState()
        // runs earlier in the same OnUpdate -> pressing B while state==DEAD cancels the death.
        s.playerState = (sbyte)ReadU8(G_PLAYER + OFF_PL_STATE);
        s.respawnTimer = (int)ReadU32(G_PLAYER + OFF_PL_RESPAWN);
        // Bomb movement multipliers: read every frame so the rollout models the actual
        // displacement while B is held. ReadF32 can return garbage if the field is not what the
        // decomp says, so only accept values in a physically plausible band; anything else -> 1.
        isBombingNow = ReadU32(G_PLAYER + OFF_PL_BOMBING) != 0;
        if (isBombingNow)
        {
            float bmx = ReadF32(G_PLAYER + OFF_PL_BOMB_HMUL);
            float bmy = ReadF32(G_PLAYER + OFF_PL_BOMB_VMUL);
            bombMulX = (bmx >= 0.05f && bmx <= 4.0f) ? bmx : 1f;
            bombMulY = (bmy >= 0.05f && bmy <= 4.0f) ? bmy : 1f;
        }
        else { bombMulX = 1f; bombMulY = 1f; }
        s.borderState = (sbyte)ReadU8(G_PLAYER + OFF_PL_BORDER_STATE);
        s.borderInvuln = (int)ReadU32(G_PLAYER + OFF_PL_BORDER_INVULN);
        if (globals != 0)
        {
            // score and graze are integers in ZunGlobals, not floats - reading them as
            // f32 gives denormals that print as 0
            s.score = (int)ReadU32(globals + OFF_ZG_SCORE);
            s.graze = (int)ReadU32(globals + OFF_ZG_GRAZE);
            s.retries = ReadU8(globals + OFF_ZG_RETRIES);
            s.deaths = ReadF32(globals + OFF_ZG_DEATHS);
            s.lives = ReadF32(globals + OFF_ZG_LIVES);
            s.bombs = ReadF32(globals + OFF_ZG_BOMBS);
            s.bombsUsed = ReadF32(globals + OFF_ZG_BOMBS_USED);
            s.power = ReadF32(globals + OFF_ZG_POWER);
        }
        // ---- P2: boss + spellcard (doc 108) ----
        s.spellIdx = (int)ReadU32(G_ENEMYMANAGER + OFF_EM_SPELL_IDX);
        s.spellSec = (int)ReadU32(G_GUI + OFF_GUI_SPELL_SEC);
        s.spellActive = ReadU8(G_ENEMYMANAGER + OFF_EM_SPELL_ACTIVE) != 0;
        uint boss = ReadU32(G_ENEMYMANAGER + OFF_EM_BOSS0);
        if (BossPtrPlausible(boss))
        {
            float bx = ReadF32(boss + OFF_EN_POS);
            float by = ReadF32(boss + OFF_EN_POS + 4);
            if (BossCoordOk(bx, by))
            {
                s.bossOk = true;
                s.bossX = bx; s.bossY = by;
                s.bossLife = (int)ReadU32(boss + OFF_EN_LIFE);
                s.bossMaxLife = (int)ReadU32(boss + OFF_EN_MAXLIFE);
                s.spellFrames = SpellFrames((int)ReadU32(boss + OFF_EN_TMR_THRESH),
                                            (int)ReadU32(boss + OFF_EN_TMR_CUR));
            }
        }
        return s;
    }

    static void ReadShtData()
    {
        uint sht = ReadU32(G_PLAYER + OFF_SHOOTER);
        if (sht == 0) return;
        float v = ReadF32(sht + OFF_SHT_HITR);
        // 真机制：Player.cpp:2433 用 hitboxRadius/2 当【半宽】建方框（不是半径！）
        if (!float.IsNaN(v) && v > 0.1f && v < 16f) pHalfLive = v * 0.5f;
        pHalf = (playerHalf >= 0f) ? playerHalf : pHalfLive;

        v = ReadF32(sht + OFF_SHT_POCY);
        if (!float.IsNaN(v) && v > 0f && v < 448f) pocY = v;
        v = ReadF32(sht + 0x24);
        if (!float.IsNaN(v) && v > 0.5f && v < 16f) playerSpeed = v;
        v = ReadF32(sht + 0x28);
        if (!float.IsNaN(v) && v > 0.2f && v < 16f) focusSpeed = v;
        v = ReadF32(sht + 0x2C);
        if (!float.IsNaN(v) && v > 0.2f && v < 16f) speedDiagonal = v;
        v = ReadF32(sht + 0x30);
        if (!float.IsNaN(v) && v > 0.1f && v < 16f) speedDiagonalFocus = v;
    }

    // Re-reading the 3.5 MB bullet array costs ~14 ms, so refresh it every other tick and
    // extrapolate in between using the exact velocities we already have.
    static void Extrapolate()
    {
        for (int i = 0; i < nBullets; i++)
        {
            // --spawnVel 2: the two-stage spawn velocity. While timer2 (sp) is running the bullet
            // moves at v*vmul; when sp hits 0 the engine switches it to the full velocity. The old
            // extrapolation always used the full velocity, so odd frames (the ones between two full
            // reads) predicted spawn-animation bullets 1-3 px too far and the 1-frame-stale model
            // drifted. Keep the legacy one-step form when spawnVel < 2 so nothing else changes.
            if (spawnVel >= 2)
            {
                bullets[i].x += bullets[i].vx * bullets[i].vmul;
                bullets[i].y += bullets[i].vy * bullets[i].vmul;
                if (bullets[i].sp > 0)
                {
                    bullets[i].sp--;
                    if (bullets[i].sp == 0) bullets[i].vmul = 1.0f;
                }
            }
            else
            {
                bullets[i].x += bullets[i].vx;
                bullets[i].y += bullets[i].vy;
            }
        }
        for (int i = 0; i < nItems; i++)
        {
            items[i].x += items[i].vx;
            items[i].y += items[i].vy;
        }
        for (int i = 0; i < nEnemies; i++)
        {
            enemies[i].x += enemies[i].vx;
            enemies[i].y += enemies[i].vy;
        }
    }

    // The bullet array is 1025 slots x 0xD68 bytes = 3.5 MB, and the loop below reads ALL of it
    // with one ReadProcessMemory on every pass - but only ~90-240 slots are ever live, and live
    // bullets occupy a contiguous prefix of the array. Copying 3.5 MB per pass is by far the
    // largest cost in the main loop and it also locks the target's pages, which steals time
    // from the game itself (that is why the game dropped to 37 fps while the bot ran).
    // Read only (liveCount + margin) slots, and rescan the whole array every RESCAN_EVERY
    // passes so a wave that grows quickly is still caught immediately afterwards.
    const int READ_MARGIN = 48;
    const int RESCAN_EVERY = 32;
    static int bulletReadSlots = MAX_BULLETS + 1;
    static int passesSinceRescan = 0;
    static long tReadTicks = 0, tDecideTicks = 0;
    // ---- 每轮预算（doc 79 第 2 条）：把"循环体工作量 vs 一个游戏帧"量清楚 ----
    // workTicks = 循环体（不含末尾自旋等帧）; loopTicks = 含自旋的整轮
    static long tWorkTicks = 0, tLoopTicks = 0, loopN = 0;
    static long tInputTicks = 0, inputN = 0;
    // decMs 的拆分（doc 80 第 2 条：先量再改）
    static long tStateTicks = 0, tTickTicks = 0, tScoreTicks = 0;
    static long tEnemyTicks = 0, tLaserTicks = 0, tRingTicks = 0, tSpeedOvTicks = 0;

    // ---- 预测精度记录器（doc 79）：三个函数 ----
    static int PredClass(int ex, int st)
    {
        bool aim = (ex & 0x80) != 0, curve = (ex & 0x30) != 0;
        int c = 0;
        if (aim && curve) c = 3; else if (curve) c = 2; else if (aim) c = 1;
        // 生成动画期间（st=2/3/4）单独一档 —— 用来判断"速度缺额"是不是 vmul 模型造成的
        return c * 2 + ((st >= 2 && st <= 4) ? 1 : 0);
    }
    static void PredSnap()
    {
        if (psRing != predK + 1)
        {
            psRing = predK + 1; psN = MAX_BULLETS + 1; psSlot = 0;
            int sz = psRing * psN;
            psX = new float[sz]; psY = new float[sz]; psVX = new float[sz]; psVY = new float[sz];
            psVM = new float[sz]; psPPX = new float[sz]; psPPY = new float[sz];
            psAlive = new byte[sz]; psEx = new byte[sz]; psSt = new int[sz]; psSp = new int[sz]; psFrame = new int[sz];
        }
        int limit0 = Math.Min(psN, lastSlots);
        int baseOff = psSlot * psN;
        // 本帧新出现的弹（上一次读取时不存在）⇒ 奇数帧决策会完全看不到它们
        {
            int prevSlot = (psSlot - 1 + psRing) % psRing, prevOff = prevSlot * psN;
            if (psFrame[prevOff] > 0 && psFrame[prevOff] < curFrame)
            {
                for (int i = 0; i < limit0; i++)
                {
                    int o = i * BULLET_STRIDE;
                    ushort st = (i <= MAX_BULLETS) ? BitConverter.ToUInt16(bulletBuf, o + OFF_STATE) : (ushort)0;
                    if (st >= 1 && st < 6 && psAlive[prevOff + i] == 0) predNew++;
                }
            }
            psFrame[baseOff] = curFrame;   // 环槽位共用一个帧号（写在 0 号位）
        }
        for (int i = 0; i < limit0; i++)
        {
            int o = i * BULLET_STRIDE;
            ushort st = (i <= MAX_BULLETS) ? BitConverter.ToUInt16(bulletBuf, o + OFF_STATE) : (ushort)0;
            byte alive = (byte)((st >= 1 && st < 6) ? 1 : 0);
            psAlive[baseOff + i] = alive;
            if (alive == 0) continue;
            psX[baseOff + i] = BitConverter.ToSingle(bulletBuf, o + OFF_POS);
            psY[baseOff + i] = BitConverter.ToSingle(bulletBuf, o + OFF_POS + 4);
            psVX[baseOff + i] = BitConverter.ToSingle(bulletBuf, o + OFF_VEL);
            psVY[baseOff + i] = BitConverter.ToSingle(bulletBuf, o + OFF_VEL + 4);
            psEx[baseOff + i] = (byte)(BitConverter.ToUInt16(bulletBuf, o + OFF_EXFLAGS) & 0xFF);
            psSt[baseOff + i] = st; psSp[baseOff + i] = 0; psVM[baseOff + i] = 1f;
            if (spawnVel >= 1 && (st == 2 || st == 3 || st == 4))
            {
                psVM[baseOff + i] = (st == 2) ? 0.5f : (st == 3) ? 0.4f : 0.3333f;
                if (spawnVel >= 2)
                {
                    int t2 = BitConverter.ToInt32(bulletBuf, o + OFF_SPAWN_T2CUR);
                    if (t2 > 0 && t2 < 600) psSp[baseOff + i] = t2;
                }
            }
        }
        psPPX[baseOff + 0] = lastPx; psPPY[baseOff + 0] = lastPy;   // 每个槽位共用（放在 0 号位）
        psSlot = (psSlot + 1) % psRing;
    }
    static void PredCmp()
    {
        if (psRing == 0 || psK == 0) return;
        // 同时对 1..predK 个「读取间隔」做比较，但统计按**真实帧差 df** 归档
        for (int lag = 1; lag <= predK && lag < psRing; lag++)
        {
            int oldSlot = (psSlot - lag + psRing) % psRing;
            int off = oldSlot * psN;
            int df = curFrame - psFrame[off];
            if (df <= 0 || df > 31) continue;
            float spx = psPPX[off], spy = psPPY[off];
            int limit1 = Math.Min(psN, lastSlots);
            for (int i = 0; i < limit1; i++)
            {
                if (psAlive[off + i] == 0) continue;
                int o = i * BULLET_STRIDE;
                ushort st = (i <= MAX_BULLETS) ? BitConverter.ToUInt16(bulletBuf, o + OFF_STATE) : (ushort)0;
                if (st == 0 || st >= 6) { if (lag == 1) predGone++; continue; }
                float ax = BitConverter.ToSingle(bulletBuf, o + OFF_POS);
                float ay = BitConverter.ToSingle(bulletBuf, o + OFF_POS + 4);
                int ex = psEx[off + i];
                float vx = psVX[off + i], vy = psVY[off + i];
                float vmag0 = (float)Math.Sqrt(vx * vx + vy * vy) * psVM[off + i];
                // 与规划器完全同一条外推规则（时域用真实帧差 df）
                if (aimMode == 0 && (ex & 0x80) != 0)
                {
                    float dx = spx - psX[off + i], dy = spy - psY[off + i];
                    float dd = (float)Math.Sqrt(dx * dx + dy * dy);
                    float mag = (float)Math.Sqrt(vx * vx + vy * vy);
                    if (dd > 1e-3f) { vx = dx / dd * mag; vy = dy / dd * mag; }
                }
                float px2, py2;
                if (psSp[off + i] > 0)
                {
                    float n2 = psSp[off + i];
                    if (df <= n2) { px2 = psX[off + i] + vx * psVM[off + i] * df; py2 = psY[off + i] + vy * psVM[off + i] * df; }
                    else
                    {
                        px2 = psX[off + i] + vx * psVM[off + i] * n2 + vx * (df - n2);
                        py2 = psY[off + i] + vy * psVM[off + i] * n2 + vy * (df - n2);
                    }
                }
                else { px2 = psX[off + i] + vx * psVM[off + i] * df; py2 = psY[off + i] + vy * psVM[off + i] * df; }
                float ex2 = ax - px2, ey2 = ay - py2;
                float err = (float)Math.Sqrt(ex2 * ex2 + ey2 * ey2);
                if (err > vmag0 * df * 1.6f + 25f) { if (lag == 1) predReuse++; continue; }   // 物理上不可能 ⇒ 槽位复用
                int c = PredClass(ex, st);
                float mag2 = (float)Math.Sqrt(vx * vx + vy * vy);
                double proj = mag2 > 1e-4f ? (ex2 * vx + ey2 * vy) / mag2 : 0.0;
                predCnt[c, df]++; predSum[c, df] += err; predSumSq[c, df] += (double)err * err; predSpd[c, df] += vmag0;
                predProj[c, df] += proj;
                if (err > predMax[c, df]) predMax[c, df] = err;
            }
        }
    }
    static int psK = 0;   // 与 predK 同步（用于守卫，避免未初始化就比）

    static int ReadBullets()
    {
        IntPtr rd;
        long t0 = Stopwatch.GetTimestamp();
        // FULL read, always. An earlier "optimisation" read only (nBullets + margin) slots on the
        // theory that live bullets occupy a contiguous prefix - they do NOT, because new bullets
        // reuse freed low slots while old ones sit high in the array. That made the bot blind to
        // most bullets (avgBullets collapsed 88.5 -> 2.8) and it died twice on stage 1 in 15 s.
        // Measured cost of the full 3.5 MB read: 0.31 ms. There was never anything to save.
        int slots = MAX_BULLETS + 1;
        if (bulletWin != 0)
        {
            bool full = (bulletReadTop <= 0) || (curFrame % fullReadEvery == 0);
            if (full) slots = MAX_BULLETS + 1; else slots = bulletReadTop;
            if (slots < 32) slots = 32;
            if (slots > MAX_BULLETS + 1) slots = MAX_BULLETS + 1;
        }
        readCalls++;
        lastSlots = slots;
        int wantBytes = slots * BULLET_STRIDE;
        if (wantBytes > bulletBuf.Length) { wantBytes = bulletBuf.Length; slots = bulletBuf.Length / BULLET_STRIDE; }
        if (!ReadProcessMemory(hProc, (IntPtr)(int)ADDR_BULLETS, bulletBuf, wantBytes, out rd))
        { nBullets = 0; return 0; }
        int n = 0;
        nAim = 0;
        nCurve = 0;
        int maxSeen = 0;
        // 【必须用 slots 而不是 MAX_BULLETS】：窗口读时，窗口外的槽位还留着上一次全读的旧字节，
        // 用旧数据当活弹 => bot 会看到"幽灵子弹"（陈旧位置+陈旧速度，且会被继续外推）。
        // 这就是 aimp 那一批对照组自己崩到 ~3,000 帧的原因（我引入的 bug）。
        for (int i = 0; i < slots; i++)
        {
            int o = i * BULLET_STRIDE;
            ushort st = BitConverter.ToUInt16(bulletBuf, o + OFF_STATE);
            // BulletManager.cpp:1094-1101: state==5 (BULLET_DESPAWN) is the harmless dissolve
            // animation and skips all collision checks; never treat it as a live hazard.
            if (st == 0 || st >= 5) continue;              // inactive / despawn / END_ARRAY sentinel
            float x = BitConverter.ToSingle(bulletBuf, o + OFF_POS);
            float y = BitConverter.ToSingle(bulletBuf, o + OFF_POS + 4);
            if (float.IsNaN(x) || float.IsNaN(y)) continue;
            Blt b;
            b.x = x; b.y = y;
            b.vx = BitConverter.ToSingle(bulletBuf, o + OFF_VEL);
            b.vy = BitConverter.ToSingle(bulletBuf, o + OFF_VEL + 4);
            float gx = BitConverter.ToSingle(bulletBuf, o + OFF_GRAZE);
            float gy = BitConverter.ToSingle(bulletBuf, o + OFF_GRAZE + 4);
            if (float.IsNaN(gx) || gx <= 0f || gx > 128f) gx = 8f;
            if (float.IsNaN(gy) || gy <= 0f || gy > 128f) gy = gx;
            b.hw = gx * 0.5f; b.hh = gy * 0.5f;
            // 生成中子弹按真机制减速（state 2/3/4）；其余状态为 1
            // BulletManager.cpp:1067-1109: timer2 is decremented then incremented back to 0 every
            // spawn frame, so OFF_SPAWN_T2CUR (0xBDC) is always 0. The real remaining frames come
            // from the active spawn AnmVm's currentTimeInScript.current (+0x38 inside each 0x24C VM).
            b.vmul = 1f; b.sp = 0;
            if (spawnVel >= 1 && (st == 2 || st == 3 || st == 4))
            {
                b.vmul = (st == 2) ? 0.5f : (st == 3) ? 0.4f : 0.3333f;
                if (spawnVel >= 2)
                {
                    int vmOff = (st == 2) ? 0x24C : (st == 3) ? 0x498 : 0x6E4;
                    int elapsed = BitConverter.ToInt32(bulletBuf, o + vmOff + 0x38);
                    byte bh = bulletBuf[o + OFF_BULLET_H];
                    int totalDur = (bh >= 32) ? 16 : ((st == 2) ? 8 : (st == 3) ? 10 : 12);
                    int rem = totalDur - elapsed;
                    if (rem < 1) rem = 1;
                    if (rem > totalDur) rem = totalDur;
                    b.sp = rem;
                }
            }
            b.ex = BitConverter.ToUInt16(bulletBuf, o + OFF_EXFLAGS);
            b.st = st;   // 弹状态（1=NORMAL, 2/3/4=生成中 FAST/NORMAL/SLOW）
            b.slot = i; b.cid = -1;
            b.grazed = bulletBuf[o + OFF_GRAZED];
            if ((b.ex & 0x80) != 0) nAim++;
            // command-driven curving/ramping bullets: precompute their real path
            if ((b.ex & 0x30) != 0 && !noCurve && nCurve < CURVE_MAX)
            {
                bool arc = (b.ex & 0x20) != 0, ramp = (b.ex & 0x10) != 0;
                float dA = 0f, dS = 0f, ax = 0f, ay = 0f;
                int remain = int.MaxValue;
                if (arc)
                {
                    dA = BitConverter.ToSingle(bulletBuf, o + OFF_CS2 + CS_ANGLE);
                    dS = BitConverter.ToSingle(bulletBuf, o + OFF_CS2 + CS_SPEED);
                    remain = BitConverter.ToInt32(bulletBuf, o + OFF_CS2 + CS_DURATION)
                           - BitConverter.ToInt32(bulletBuf, o + OFF_CS2 + CS_TIMER_CUR);
                }
                if (ramp)
                {
                    ax = BitConverter.ToSingle(bulletBuf, o + OFF_CS1 + CS_VEC3);
                    ay = BitConverter.ToSingle(bulletBuf, o + OFF_CS1 + CS_VEC3 + 4);
                    int r1 = BitConverter.ToInt32(bulletBuf, o + OFF_CS1 + CS_DURATION)
                           - BitConverter.ToInt32(bulletBuf, o + OFF_CS1 + CS_TIMER_CUR);
                    if (r1 < remain) remain = r1;
                }
                if (remain > 240) remain = 240;
                if (remain > 0 && (dA != 0f || dS != 0f || ax != 0f || ay != 0f))
                {
                    float a = BitConverter.ToSingle(bulletBuf, o + OFF_ANGLE);
                    float sp = BitConverter.ToSingle(bulletBuf, o + OFF_SPEED);
                    float vx = b.vx, vy = b.vy, cxp = b.x, cyp = b.y;
                    int baseIdx = nCurve * CURVE_MAXK * 2, np = 0;
                    for (int k = 1; k <= remain && np < CURVE_MAXK; k++)
                    {
                        if (arc) { a += dA; sp += dS; vx = (float)Math.Cos(a) * sp; vy = (float)Math.Sin(a) * sp; }
                        if (ramp) { vx += ax; vy += ay; }
                        cxp += vx; cyp += vy;
                        if (k % CURVE_STRIDE == 0)
                        {
                            curvePts[baseIdx + np * 2] = cxp;
                            curvePts[baseIdx + np * 2 + 1] = cyp;
                            np++;
                        }
                    }
                    if (np > 0) { curveN[nCurve] = np; curveHW[nCurve] = b.hw; curveHH[nCurve] = b.hh; nCurve++; }
                }
            }
            // any other command-driven behaviour we do not model: pad the box so the planner keeps its distance
            bool c2ok = lexCurve2 && (b.ex & C2MASK) != 0 && (b.ex & ~C2MASK) == 0;
            if (b.ex != 0 && !c2ok) { b.hw += 3f; b.hh += 3f; }
            bullets[n++] = b;
            if (i > maxSeen) maxSeen = i;
        }
        nBullets = n;
        if (lexCurve2) C2Build();
        if (bulletWin != 0)
        {
            bool wasFull = (bulletReadTop <= 0) || (curFrame % fullReadEvery == 0);
            if (wasFull)
            {
                fullReads++;
                if (maxSeen > maxSeenEver) maxSeenEver = maxSeen;
                bulletMaxIdx = maxSeen;
                bulletReadTop = maxSeen + 32;                       // 只增不减（全读后才重设）
                if (bulletReadTop > MAX_BULLETS + 1) bulletReadTop = MAX_BULLETS + 1;
            }
            else if (maxSeen >= slots - 8)                          // 贴近窗口顶 => 下次翻倍
            {
                bulletReadTop = slots * 2;
                if (bulletReadTop > MAX_BULLETS + 1) bulletReadTop = MAX_BULLETS + 1;
            }
        }
        if (predK > 0) { psK = predK; PredCmp(); PredSnap(); }
        tReadTicks += Stopwatch.GetTimestamp() - t0;
        return n;
    }

    // Items drift slowly (<= 3 px/frame), so one read every 4th frame is plenty.
    // Same waste as the bullet array: 1100 slots x 0x288 = 713 KB copied to use a handful of
    // live items, which also occupy a low prefix of the array. Read a prefix sized from the
    // highest slot seen in use, with a periodic full rescan.
    const int ITEM_MARGIN = 64;
    const int ITEM_RESCAN_EVERY = 16;
    static int itemHigh = MAX_ITEMS;
    static int itemPasses = 0;
    static int ReadItems()
    {
        IntPtr rd;
        long t0 = Stopwatch.GetTimestamp();
        // Full read - same lesson as ReadBullets: a live item can sit in any slot, so a prefix
        // read silently hides items. The full 713 KB costs ~0.07 ms.
        if (!ReadProcessMemory(hProc, (IntPtr)(int)G_ITEMMANAGER, itemBuf, itemBuf.Length, out rd))
        { nItems = 0; return 0; }
        int n = 0;
        for (int i = 0; i < MAX_ITEMS; i++)
        {
            int o = i * ITEM_STRIDE;
            if (itemBuf[o + OFF_ITEM_INUSE] == 0) continue;
            Itm it;
            it.x = BitConverter.ToSingle(itemBuf, o + OFF_ITEM_POS);
            it.y = BitConverter.ToSingle(itemBuf, o + OFF_ITEM_POS + 4);
            it.vx = BitConverter.ToSingle(itemBuf, o + OFF_ITEM_VEL);
            it.vy = BitConverter.ToSingle(itemBuf, o + OFF_ITEM_VEL + 4);
            it.type = itemBuf[o + OFF_ITEM_TYPE];
            it.state = itemBuf[o + OFF_ITEM_STATE];
            it.onscreen = itemBuf[o + OFF_ITEM_ONSCREEN] != 0;
            if (float.IsNaN(it.x) || float.IsNaN(it.y)) continue;
            if (it.x < -80f || it.x > 464f || it.y < -200f || it.y > 600f) continue;
            items[n++] = it;
        }
        nItems = n;
        tReadTicks += Stopwatch.GetTimestamp() - t0;
        return n;
    }

    // Exact Enemy trajectory simulator: port of EclManager.cpp:1994-2092 + Enemy::Move (EnemyManager.hpp:75-93).
    static void EnmSimPath(ref Enm e, ref EnmKin kin, int Kmax, float[] outX, float[] outY)
    {
        float x = e.x, y = e.y;
        outX[0] = x; outY[0] = y;
        if (kin.disableMove != 0)
        {
            for (int k = 1; k <= Kmax; k++) { outX[k] = x; outY[k] = y; }
            return;
        }
        int mode = kin.moveMode;
        bool mir = kin.mirror != 0;
        float vx = kin.velX, vy = kin.velY;
        float ang = kin.angle, av = kin.angleVel, spd = kin.speed, acc = kin.accel;
        float oAng = kin.orbitAngle, oAv = kin.orbitAngleVel, oRad = kin.orbitRadius, oRv = kin.orbitRadialVel;
        float ix = kin.interpX, iy = kin.interpY, isx = kin.interpStartX, isy = kin.interpStartY;
        int itmr = kin.interpTimer, ist = kin.interpStartTime;
        int ease = kin.interpEasing;

        for (int k = 1; k <= Kmax; k++)
        {
            float dx = 0f, dy = 0f;
            if (mode == 0) // ENEMY_MOVE_AXIS
            {
                dx = mir ? -vx : vx;
                dy = vy;
            }
            else if (mode == 1) // ENEMY_MOVE_POLAR
            {
                ang = LzWrapAngle(ang + av);
                spd += acc;
                vx = (float)Math.Cos(ang) * spd;
                vy = (float)Math.Sin(ang) * spd;
                dx = mir ? -vx : vx;
                dy = vy;
                if (ist > 0) { itmr--; if (itmr <= 0) mode = 0; }
            }
            else if (mode == 2) // ENEMY_MOVE_INTERP
            {
                itmr--;
                if (ist <= 0 || itmr <= 0)
                {
                    x = isx + ix; y = isy + iy;
                    vx = 0f; vy = 0f; mode = 0;
                    outX[k] = x; outY[k] = y;
                    continue;
                }
                float t1 = 1f - (float)itmr / (float)ist;
                if (t1 < 0f) t1 = 0f;
                else if (t1 > 1f) t1 = 1f;
                switch (ease)
                {
                    case 1: t1 = t1 * t1; break;
                    case 2: t1 = t1 * t1 * t1; break;
                    case 3: t1 = t1 * t1 * t1 * t1; break;
                    case 4: { float u = 1f - t1; t1 = 1f - u * u; break; }
                    case 5: { float u = 1f - t1; t1 = 1f - u * u * u; break; }
                    case 6: { float u = 1f - t1; t1 = 1f - u * u * u * u; break; }
                }
                float tx = t1 * ix + isx;
                float ty = t1 * iy + isy;
                dx = tx - x;
                dy = ty - y;
            }
            else if (mode == 3) // ENEMY_MOVE_ORBIT
            {
                oAng = LzWrapAngle(oAng + oAv);
                oRad += oRv;
                float tx = isx + (float)Math.Cos(oAng) * oRad;
                float ty = isy + (float)Math.Sin(oAng) * oRad;
                vx = tx - x;
                vy = ty - y;
                dx = mir ? -vx : vx;
                dy = vy;
                if (ist > 0) { itmr--; if (itmr <= 0) mode = 0; }
            }
            x += dx; y += dy;
            outX[k] = x; outY[k] = y;
        }
    }

    // Walk the four per-zLayer active-enemy lists out of g_EnemyManager. Only the enemies
    // whose body can actually kill the player are kept: EnemyManager.cpp:750 requires
    // !hasNoCollision, and EnemyManager.cpp:752 requires canDie && hasContactHitbox.
    static byte[] enFlagsBuf = new byte[4];
    static int ReadEnemies()
    {
        nEnemies = 0;
        nSoftEnemies = 0;
        if (!ReadBytes(G_ENEMYMANAGER + OFF_EM_ENEMYHEAD, headBuf, 16)) return 0;
        int n = 0;
        int nse = 0;
        int nextHistSlot = 0;
        for (int layer = 0; layer < 4; layer++)
        {
            uint ptr = BitConverter.ToUInt32(headBuf, layer * 4);
            int guard = 0;
            while (guard++ < MAX_ENEMY_READ &&
                   ptr >= ENEMY_ARRAY_BASE &&
                   ptr < ENEMY_ARRAY_BASE + (uint)(ENEMY_COUNT * ENEMY_STRIDE) &&
                   n < enemies.Length)
            {
                if (!ReadBytes(ptr + OFF_EN_POS, enBuf, EN_BLOCK)) break;
                byte f1 = enBuf[OFF_EN_FLAGS1 - OFF_EN_POS];
                byte f2 = enBuf[OFF_EN_FLAGS2 - OFF_EN_POS];
                byte f4 = enBuf[OFF_EN_FLAGS4 - OFF_EN_POS];   // EnemyManager.hpp:226 bit 2 (0x04) = invisibleOnBomb
                uint next = BitConverter.ToUInt32(enBuf, OFF_EN_NEXT - OFF_EN_POS);
                bool isLethal = ((f2 & F2_NOCOLL) == 0 && (f4 & 0x04) == 0 && (f2 & F2_CANDIE) != 0 && (f2 & F2_CONTACT) != 0);
                bool isPending = false;
                if (!isLethal && (f4 & 0x04) == 0 && nse < softEnemies.Length)
                {
                    if (ReadU32(ptr + OFF_EN_SPRITE) != 0u) isPending = true;
                }
                if (isLethal || isPending)
                {
                    float hx = BitConverter.ToSingle(enBuf, OFF_EN_HITBOX - OFF_EN_POS);
                    float hy = BitConverter.ToSingle(enBuf, OFF_EN_HITBOX - OFF_EN_POS + 4);
                    if (!(hx <= 0f) && !(hy <= 0f) && hx < 512f && hy < 512f)
                    {
                        Enm e;
                        e.x = BitConverter.ToSingle(enBuf, 0);
                        e.y = BitConverter.ToSingle(enBuf, 4);
                        float rawVx = BitConverter.ToSingle(enBuf, OFF_EN_VEL - OFF_EN_POS);
                        float rawVy = BitConverter.ToSingle(enBuf, OFF_EN_VEL - OFF_EN_POS + 4);
                        if (float.IsNaN(rawVx) || Math.Abs(rawVx) > 120f) rawVx = 0f;
                        if (float.IsNaN(rawVy) || Math.Abs(rawVy) > 120f) rawVy = 0f;
                        e.vx = BitConverter.ToSingle(enBuf, OFF_EN_DELTA - OFF_EN_POS);
                        e.vy = BitConverter.ToSingle(enBuf, OFF_EN_DELTA - OFF_EN_POS + 4);
                        if (float.IsNaN(e.vx) || Math.Abs(e.vx) > 120f || float.IsNaN(e.vy) || Math.Abs(e.vy) > 120f)
                        {
                            e.vx = rawVx;
                            e.vy = rawVy;
                        }
                        e.hw = hx / ENEMY_BOX_DIV + 1f;
                        e.hh = hy / ENEMY_BOX_DIV + 1f;

                        bool headOn = !float.IsNaN(e.x) && !float.IsNaN(e.y) && e.y > -120f && e.y < 560f;
                        if (isPending)
                        {
                            if (headOn && nse < softEnemies.Length) softEnemies[nse++] = e;
                        }
                        else
                        {
                            byte tFlags = enBuf[OFF_EN_TRAIL_FLAGS - OFF_EN_POS];
                            short tCount = BitConverter.ToInt16(enBuf, OFF_EN_TRAIL_COUNT - OFF_EN_POS);
                            short tInt = BitConverter.ToInt16(enBuf, OFF_EN_TRAIL_INTERVAL - OFF_EN_POS);
                            if (tCount < 0) tCount = 0; else if (tCount > MAX_TRAIL_HIST) tCount = MAX_TRAIL_HIST;
                            if (tInt < 0) tInt = 0; else if (tInt > MAX_TRAIL_HIST) tInt = MAX_TRAIL_HIST;

                            bool trailOn = false;
                            if (!headOn && tFlags != 0 && tInt > 1)
                            {
                                int hOff0 = OFF_EN_HIST - OFF_EN_POS;
                                for (int tj = 1; tj < tInt; tj += 6)
                                {
                                    float tx = BitConverter.ToSingle(enBuf, hOff0 + tj * EN_HIST_STRIDE);
                                    float ty = BitConverter.ToSingle(enBuf, hOff0 + tj * EN_HIST_STRIDE + 4);
                                    if (!float.IsNaN(tx) && !float.IsNaN(ty) && tx > -120f && tx < 520f && ty > -120f && ty < 560f)
                                    { trailOn = true; break; }
                                }
                            }

                            if (!float.IsNaN(e.x) && !float.IsNaN(e.y) && (headOn || trailOn))
                            {
                                EnmKin kin;
                                kin.moveMode = (byte)(f1 & 3);
                                kin.interpEasing = (byte)((f1 >> 2) & 7);
                                kin.mirror = (byte)((f1 >> 6) & 1);
                                kin.disableMove = (byte)(f4 & 1);
                                kin.trailFlags = tFlags;
                                kin.velX = rawVx;
                                kin.velY = rawVy;
                                kin.angle = BitConverter.ToSingle(enBuf, OFF_EN_ANGLE - OFF_EN_POS);
                                kin.angleVel = BitConverter.ToSingle(enBuf, OFF_EN_ANGLEVEL - OFF_EN_POS);
                                kin.orbitAngle = BitConverter.ToSingle(enBuf, OFF_EN_ORBITANG - OFF_EN_POS);
                                kin.orbitAngleVel = BitConverter.ToSingle(enBuf, OFF_EN_ORBITANGVEL - OFF_EN_POS);
                                kin.speed = BitConverter.ToSingle(enBuf, OFF_EN_SPEED - OFF_EN_POS);
                                kin.accel = BitConverter.ToSingle(enBuf, OFF_EN_ACCEL - OFF_EN_POS);
                                kin.orbitRadius = BitConverter.ToSingle(enBuf, OFF_EN_ORBITRAD - OFF_EN_POS);
                                kin.orbitRadialVel = BitConverter.ToSingle(enBuf, OFF_EN_ORBITRADVEL - OFF_EN_POS);
                                kin.interpX = BitConverter.ToSingle(enBuf, OFF_EN_INTERP - OFF_EN_POS);
                                kin.interpY = BitConverter.ToSingle(enBuf, OFF_EN_INTERP - OFF_EN_POS + 4);
                                kin.interpStartX = BitConverter.ToSingle(enBuf, OFF_EN_INTERP_START - OFF_EN_POS);
                                kin.interpStartY = BitConverter.ToSingle(enBuf, OFF_EN_INTERP_START - OFF_EN_POS + 4);
                                kin.interpTimer = BitConverter.ToInt32(enBuf, OFF_EN_INTERP_TMR_CUR - OFF_EN_POS);
                                kin.interpStartTime = BitConverter.ToInt32(enBuf, OFF_EN_INTERP_STARTTIME - OFF_EN_POS);
                                kin.rawHx = hx;
                                kin.rawHy = hy;
                                kin.trailCount = tCount;
                                kin.trailInterval = tInt;
                                kin.histSlot = -1;
                                if (tFlags != 0 && tInt > 1 && nextHistSlot < MAX_TRAIL_ENEMIES)
                                {
                                    int slot = nextHistSlot++;
                                    int hDst = slot * MAX_TRAIL_HIST;
                                    int hOff0 = OFF_EN_HIST - OFF_EN_POS;
                                    for (int hj = 0; hj < tInt; hj++)
                                    {
                                        float tx = BitConverter.ToSingle(enBuf, hOff0 + hj * EN_HIST_STRIDE);
                                        float ty = BitConverter.ToSingle(enBuf, hOff0 + hj * EN_HIST_STRIDE + 4);
                                        if (float.IsNaN(tx) || float.IsNaN(ty)) { tx = -999f; ty = -999f; }
                                        enHistX[hDst + hj] = tx;
                                        enHistY[hDst + hj] = ty;
                                    }
                                    kin.histSlot = slot;
                                }
                                if (float.IsNaN(kin.angle) || float.IsNaN(kin.angleVel) || float.IsNaN(kin.speed) || float.IsNaN(kin.accel)
                                    || float.IsNaN(kin.orbitAngle) || float.IsNaN(kin.orbitAngleVel) || float.IsNaN(kin.orbitRadius) || float.IsNaN(kin.orbitRadialVel)
                                    || float.IsNaN(kin.interpX) || float.IsNaN(kin.interpY) || float.IsNaN(kin.interpStartX) || float.IsNaN(kin.interpStartY))
                                {
                                    enHasEx[n] = false;
                                }
                                else
                                {
                                    enKin[n] = kin;
                                    enHasEx[n] = true;
                                }
                                enIsBoss[n] = (f2 & F2_ISBOSS) != 0;
                                enemies[n++] = e;
                            }
                        }
                    }
                }
                if (next == ptr) break;
                ptr = next;
            }
        }
        nEnemies = n;
        nSoftEnemies = nse;
        return n;
    }

    static int ReadLasers() { return ReadLasers(-1, -1); }

    // One 50 KB read covers every laser, so this is far cheaper than the bullet array.
    static int ReadLasers(int gameStage, int gameFs)
    {
        nLaserCells = 0; nLasers = 0;
        if (noLasers) return 0;
        IntPtr rd;
        if (!ReadProcessMemory(hProc, (IntPtr)(int)ADDR_LASERS, laserBuf, laserBuf.Length, out rd))
            return 0;
        for (int i = 0; i < MAX_LASERS; i++)
        {
            int o = i * LASER_STRIDE;
            if (BitConverter.ToInt32(laserBuf, o + OFF_L_INUSE) == 0) continue;
            float px = BitConverter.ToSingle(laserBuf, o + OFF_L_POS);
            float py = BitConverter.ToSingle(laserBuf, o + OFF_L_POS + 4);
            float ang = BitConverter.ToSingle(laserBuf, o + OFF_L_ANGLE);
            float s0 = BitConverter.ToSingle(laserBuf, o + OFF_L_START);
            float s1 = BitConverter.ToSingle(laserBuf, o + OFF_L_END);
            float w = BitConverter.ToSingle(laserBuf, o + OFF_L_WIDTH);
            if (float.IsNaN(px) || float.IsNaN(py) || float.IsNaN(ang) || float.IsNaN(w)) continue;
            if (float.IsNaN(s0) || float.IsNaN(s1)) continue;
            if (w <= 0f || w > 512f) continue;
            if (!(s1 > s0)) continue;
            nLasers++;
            float dx = (float)Math.Cos(ang), dy = (float)Math.Sin(ang);
            float half = w * 0.5f;
            int cells = (int)((s1 - s0) / LASER_CELL_SPACING) + 1;
            if (cells > LASER_MAX_CELLS) cells = LASER_MAX_CELLS;
            for (int k = 0; k < cells && nLaserCells < laserCells.Length; k++)
            {
                float off = s0 + (s1 - s0) * (cells == 1 ? 0f : (float)k / (cells - 1));
                Enm e;
                e.x = px + dx * off; e.y = py + dy * off;
                e.vx = 0f; e.vy = 0f;
                e.hw = half + 1.5f; e.hh = half + 1.5f;
                if (e.y < -160f || e.y > 600f) continue;
                laserCells[nLaserCells++] = e;
            }
        }
        if (lexLaser2) ReadLaserRaw2(gameStage, gameFs);
        else { nLzRaw = 0; lzPrepK = 0; }
        return nLasers;
    }

    static void Capture()    {
        BitBlt(memDC, 0, 0, PW, PH, screenDC, fieldScreenX, fieldScreenY, 0x00CC0020);
        Marshal.Copy(dibBits, frame, 0, frame.Length);
    }

    // first frame the moving player box meets the moving hazard box, else horizon
    static float SweptBox(float px, float py, float pvx, float pvy,
                          float bx, float by, float bhw, float bhh, float bvx, float bvy)
    {
        float rvx = pvx - bvx, rvy = pvy - bvy;
        float ex0 = bx - bhw - pHalf, ex1 = bx + bhw + pHalf;
        float ey0 = by - bhh - pHalf, ey1 = by + bhh + pHalf;
        float tmin = 0f, tmax = horizon;
        if (Math.Abs(rvx) < 1e-6f)
        {
            if (px < ex0 || px > ex1) return horizon;
        }
        else
        {
            float t1 = (ex0 - px) / rvx, t2 = (ex1 - px) / rvx;
            if (t1 > t2) { float t = t1; t1 = t2; t2 = t; }
            if (t1 > tmin) tmin = t1;
            if (t2 < tmax) tmax = t2;
            if (tmin > tmax) return horizon;
        }
        if (Math.Abs(rvy) < 1e-6f)
        {
            if (py < ey0 || py > ey1) return horizon;
        }
        else
        {
            float t1 = (ey0 - py) / rvy, t2 = (ey1 - py) / rvy;
            if (t1 > t2) { float t = t1; t1 = t2; t2 = t; }
            if (t1 > tmin) tmin = t1;
            if (t2 < tmax) tmax = t2;
            if (tmin > tmax) return horizon;
        }
        return tmin;
    }

    // bvx/bvy is the bullet velocity actually used for prediction (may be substituted).
    static float SweptHit(float px, float py, float pvx, float pvy, ref Blt b, float bvx, float bvy)
    {
        return SweptBox(px, py, pvx, pvy, b.x, b.y, b.hw, b.hh, bvx, bvy);
    }

    // ---- 折线逃逸用：单段线性扫掠 ----
    // 自机从 (px,py) 以 (vx,vy) 走 len 帧；时间轴整体偏移 t0（子弹先自己前进 t0 帧）。
    // 返回【相对本段起点】的最早命中时间：>= len 表示整段安全；horizon(900) 表示永不命中。
    // 生成中弹（sp>0）按真机制处理：sp 帧内不可致命且按 v*vmul 漂移，之后才全速可致命。
    static float PolySegTick(float px, float py, float vx, float vy, float t0, float len)
    { return PolySegTickIdx(px, py, vx, vy, t0, len, null, 0); }

    // idx/cnt = 可选的子弹子集（预筛）。仅用于降低【精确可达】的开销；
    // 预筛判据必须可证充分，见 PlanAliveExact 中的半径条件。
    static float PolySegTickIdx(float px, float py, float vx, float vy, float t0, float len, int[] idx, int cnt)
    {
        float best = horizon;
        float tend = t0 + len;
        int lim = (idx == null) ? nBullets : cnt;
        for (int ii = 0; ii < lim; ii++)
        {
            int i = (idx == null) ? ii : idx[ii];
            float bvx = bullets[i].vx, bvy = bullets[i].vy;
            int sp = bullets[i].sp;
            float ts = t0, bx, by;
            if (sp > 0)
            {
                float spf = (float)sp;
                if (spf > t0)
                {
                    // 生成结束之前不可致命，且这段时间按减速速度漂移
                    ts = spf;
                    bx = bullets[i].x + bullets[i].vx * bullets[i].vmul * spf;
                    by = bullets[i].y + bullets[i].vy * bullets[i].vmul * spf;
                }
                else
                {
                    bx = bullets[i].x + bullets[i].vx * bullets[i].vmul * spf
                       + bullets[i].vx * (t0 - spf);
                    by = bullets[i].y + bullets[i].vy * bullets[i].vmul * spf
                       + bullets[i].vy * (t0 - spf);
                }
            }
            else
            {
                bx = bullets[i].x + bvx * t0;
                by = bullets[i].y + bvy * t0;
            }
            if (ts >= tend) continue;                       // 本段内它根本还没变成致命
            float lead = ts - t0;                           // 自机也要先走到 ts
            float ht = SweptBox(px + vx * lead, py + vy * lead, vx, vy,
                                bx, by, bullets[i].hw, bullets[i].hh, bvx, bvy);
            float tAbs = lead + ht;
            if (tAbs < best) best = tAbs;
        }
        return best;
    }

    // 段末到最近威胁的净空（用于 beam 的次要排序项）
    static float PolyGap(float px, float py)
    {
        float bg = 99999f;
        for (int i = 0; i < nBullets; i++)
        {
            float dgx = Math.Max(Math.Abs(bullets[i].x - px) - (bullets[i].hw + pHalf), 0f);
            float dgy = Math.Max(Math.Abs(bullets[i].y - py) - (bullets[i].hh + pHalf), 0f);
            float dg = (float)Math.Sqrt(dgx * dgx + dgy * dgy);
            if (dg < bg) bg = dg;
        }
        return bg;
    }

    // ================= 第 2 步：时空可达性（先测量）=================
    // 定义（用户给定）：安全 = 存在一条路线，使自机沿该路线时时刻刻都不撞弹；
    // 约束施加在 (位置,时间) 上——某个点在被子弹扫过的时刻只要自机不在那里就不算违反。
    //
    // 本函数算【前向可达集合】：
    //     S_0 = { 当前位置 }
    //     S_{t+1} = { q : ∃p∈S_t, ∃u∈U, q = p + u 且 q 在 t+1 帧不被任何弹覆盖 }
    // 返回 S_t 保持非空的最长帧数 = 从当前位置【保证能活多久】。
    // 一旦某一帧 S_t 为空 => 那一刻起不存在任何安全路线 => deadAt（真正的死局证据）。
    //
    // 关键的性能取舍：用【保守膨胀】把"一帧内的扫掠"折进"格是否被覆盖"里
    // （膨胀量 = 自机半宽 + 半帧最大位移），这样转移测试退化成一次格查询，
    // 不必对每条边做扫掠 —— 否则 |S|×18×nb 会直接爆预算。
    static int planH = 0;            // 0 = 关闭；否则规划时域（帧）
    static float planG = 4f;         // 网格步长（px）—— 精确版用 4 才跑得动
    static long planCalls = 0, planDeadFrames = 0, planAliveSum = 0;
    static int planMinAlive = 9999;
    static bool[] planBlk = null;
    static int[] planStamp = null;
    static int planGW = 0, planGH = 0, planGen = 0;
    static List<int> planCur = new List<int>(8192);
    static List<int> planNxt = new List<int>(8192);

    static int[] planNear = null;
    static bool planNoFilter = false;   // 自检用：关掉预筛，验证预筛不改结论

    static void PlanInit()
    {
        planGW = (int)((maxX - minX) / planG) + 4;
        planGH = (int)((maxY - minY) / planG) + 4;
        planBlk = new bool[planGW * planGH];
        planStamp = new int[planGW * planGH];
        if (planNear == null) planNear = new int[bullets.Length];
        planGen = 0;
        planCur.Clear(); planNxt.Clear();
    }

    // 预筛：一枚弹能在 H 帧内影响到自机 <=> 它到自机的距离不超过
    //   自机可达半径(4H) + 弹自己在这 H 帧内能走的距离(|v|*H) + 双方半宽
    // 这是【充分】条件（保守地把"可能相关"的都留下），因此不会改变判定结果。
    static int PlanPrefilter(float px, float py, int H)
    {
        if (planNear == null) planNear = new int[bullets.Length];
        int k = 0;
        if (planNoFilter)                                   // 仅用于自检对照
        {
            for (int i = 0; i < nBullets; i++) { planNear[k] = i; k++; }
            return k;
        }
        for (int i = 0; i < nBullets; i++)
        {
            float dx = bullets[i].x - px, dy = bullets[i].y - py;
            float dist = (float)Math.Sqrt(dx * dx + dy * dy);
            float spd = (float)Math.Sqrt(bullets[i].vx * bullets[i].vx + bullets[i].vy * bullets[i].vy);
            float reach = 4.0f * (float)H + spd * (float)H + bullets[i].hw + pHalf + 4f;
            if (dist <= reach) { planNear[k] = i; k++; }
        }
        return k;
    }
    static int PlanCX(float x) { int i = (int)((x - minX) / planG) + 1; if (i < 0) i = 0; if (i >= planGW) i = planGW - 1; return i; }
    static int PlanCY(float y) { int i = (int)((y - minY) / planG) + 1; if (i < 0) i = 0; if (i >= planGH) i = planGH - 1; return i; }

    // 标记第 t 帧的禁行格（膨胀 infl；生成中弹在该帧仍不可致命）
    static void PlanMark(int t, float infl)
    {
        for (int i = 0; i < planBlk.Length; i++) planBlk[i] = false;
        float tt = (float)t;
        for (int i = 0; i < nBullets; i++)
        {
            float sp = (float)bullets[i].sp;
            if (sp > 0f && tt < sp) continue;                 // 生成期内不可致命
            float bx, by;
            if (sp > 0f)
            {
                bx = bullets[i].x + bullets[i].vx * bullets[i].vmul * sp + bullets[i].vx * (tt - sp);
                by = bullets[i].y + bullets[i].vy * bullets[i].vmul * sp + bullets[i].vy * (tt - sp);
            }
            else
            {
                bx = bullets[i].x + bullets[i].vx * tt;
                by = bullets[i].y + bullets[i].vy * tt;
            }
            float ex = bullets[i].hw + infl, ey = bullets[i].hh + infl;
            int x0 = PlanCX(bx - ex), x1 = PlanCX(bx + ex);
            int y0 = PlanCY(by - ey), y1 = PlanCY(by + ey);
            for (int yy = y0; yy <= y1; yy++)
            {
                int row = yy * planGW;
                for (int xx = x0; xx <= x1; xx++) planBlk[row + xx] = true;
            }
        }
    }

    static int PlanAlive(float px, float py, int H, out int deadAt)
    {
        deadAt = -1;
        if (planBlk == null || planGW <= 0) PlanInit();
        float infl = pHalf + 2.1f;          // 自机半宽 + 半帧最大位移(4.0/2)
        planCur.Clear(); planNxt.Clear();
        int start = PlanCY(py) * planGW + PlanCX(px);
        planCur.Add(start);
        planGen = 0;
        planStamp[start] = 0;
        int alive = 0;
        for (int t = 0; t < H; t++)
        {
            PlanMark(t + 1, infl);
            planGen++;
            planNxt.Clear();
            for (int ci = 0; ci < planCur.Count; ci++)
            {
                int c = planCur[ci];
                int cy = c / planGW, cx = c - cy * planGW;
                float wx = minX + (cx - 1) * planG + planG * 0.5f;
                float wy = minY + (cy - 1) * planG + planG * 0.5f;
                for (int d = 0; d <= 8; d++)
                {
                    for (int fi = 0; fi <= 1; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx, vy;
                        if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                        else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                        float qx = wx + vx, qy = wy + vy;
                        // 位置夹紧（游戏对自机位置就是夹紧的），与 PlanViable 保持一致
                        if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                        if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                        int nx = PlanCX(qx), ny = PlanCY(qy);
                        int nc = ny * planGW + nx;
                        if (planStamp[nc] == planGen) continue;
                        if (planBlk[nc]) continue;
                        planStamp[nc] = planGen;
                        planNxt.Add(nc);
                    }
                }
            }
            if (planNxt.Count == 0) { deadAt = t + 1; break; }
            List<int> sw = planCur; planCur = planNxt; planNxt = sw;
            alive = t + 1;
        }
        return alive;
    }

    // ---- 后向 viability：把"存在安全路线"做成硬约束 ----
    //   Safe_H(c) = 第 H 帧 c 不被覆盖
    //   Safe_t(c) = c 在第 t 帧不被覆盖 ∧ ∃u∈U: c+u ∈ Safe_{t+1}
    // 只算到 t=1，因为本帧要回答的正是"这一步走出去之后还回不回得来"。
    // 位置夹紧到场地内（游戏对自机位置就是夹紧的；若不夹紧，贴着底边/侧边的方向
    // 会被误判为不安全，而死因统计里 73% 的死亡发生在边界，正好是最不能误判的地方）。
    static int planMode = 0;         // 0=关闭, 1=只测量(planH), 2=硬约束(层守卫+不动守卫), 3=硬约束(只有层守卫)
    static int planExact = 1;        // 硬约束用的 viability 判据：1=精确（默认，无假阳性） 0=膨胀（已证会误杀）
    static long planFiltered = 0, planNoRoute = 0;
    // 只有「不动」(d=0) 可行、没有任何移动方向可行的帧数。
    static long planStayOnly = 0;
    // ---- 分离 planFiltered 的成因（否则一个总数无法判读）----
    // planBestUnsafe : 基线自己选的方向 bestDir 被 viability 否掉 ⇒ 重排必须换方向（本意）
    // planForcedMove : 基线选了 d=0（不动），守卫强制改成一个移动方向（守卫生效的指纹）
    // planTierDemoted: 【旧实现】会选到"最优生存层之外"的方向的帧数 —— 即 dirScore 未赋值
    //                  项为 0.0f 的 bug 指纹（见重排处注释）。修好后这个计数只会记录历史。
    // planInertTier  : 有移动方向可行，但都不在最优生存层 ⇒ 不接管，回退基线
    static long planBestUnsafe = 0, planForcedMove = 0, planTierDemoted = 0, planInertTier = 0;
    // 每 planEvery 帧重算一次 viability 并复用（1=每帧，默认）。依据：子弹每帧只移动约 2px，
    // 可行方向集合在数帧内基本稳定；而 PlanHardFilter 的成本随 H 约 H^4 增长（H=6/8/12 → 0.090/0.297/2.009ms），
    // 采样是唯一能把它压回 0.8ms 预算的廉价手段。
    static int planEvery = 1;
    static bool planFresh = false;
    static int[] planSt1 = null, planSt2 = null;
    static int planVGen = 0;
    static bool[] planSafeDir = new bool[9];

    static void PlanViable(float px, float py, int H, bool[] safeOut)
    {
        for (int d = 0; d <= 8; d++) safeOut[d] = false;
        if (planBlk == null || planGW <= 0) PlanInit();
        if (planSt1 == null) { planSt1 = new int[planGW * planGH]; planSt2 = new int[planGW * planGH]; }
        float R = 4.2f * (float)H + 10f;
        int bx0 = PlanCX(px - R), bx1 = PlanCX(px + R);
        int by0 = PlanCY(py - R), by1 = PlanCY(py + R);
        float infl = pHalf + 2.1f;

        // t = H
        PlanMark(H, infl);
        planVGen++;
        int gNow = planVGen;
        for (int cy = by0; cy <= by1; cy++)
        {
            int row = cy * planGW;
            for (int cx = bx0; cx <= bx1; cx++)
            {
                int c = row + cx;
                if (!planBlk[c]) planSt1[c] = gNow;
            }
        }
        // 后向 t = H-1 .. 1
        for (int t = H - 1; t >= 1; t--)
        {
            PlanMark(t, infl);
            planVGen++;
            int gNew = planVGen;
            for (int cy = by0; cy <= by1; cy++)
            {
                int row = cy * planGW;
                for (int cx = bx0; cx <= bx1; cx++)
                {
                    int c = row + cx;
                    if (planBlk[c]) continue;
                    float wx = minX + (cx - 1) * planG + planG * 0.5f;
                    float wy = minY + (cy - 1) * planG + planG * 0.5f;
                    bool ok = false;
                    for (int d = 0; d <= 8 && !ok; d++)
                    {
                        for (int fi = 0; fi <= 1; fi++)
                        {
                            float spd = (fi == 1) ? focusSpeed : playerSpeed;
                            float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                            float vx, vy;
                            if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                            else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                            float qx = wx + vx, qy = wy + vy;
                            if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                            if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                            int q = PlanCY(qy) * planGW + PlanCX(qx);
                            if (planSt1[q] == gNow) { ok = true; break; }
                        }
                    }
                    if (ok) planSt2[c] = gNew;
                }
            }
            int[] swp = planSt1; planSt1 = planSt2; planSt2 = swp;
            gNow = gNew;
        }
        // planSt1 现在装的是 Safe_1（代号 gNow）。本帧方向 d 可用 <=> 存在 focus 使 p+u ∈ Safe_1
        for (int d = 0; d <= 8; d++)
        {
            for (int fi = 0; fi <= 1; fi++)
            {
                float spd = (fi == 1) ? focusSpeed : playerSpeed;
                float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                float vx, vy;
                if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                float qx = px + vx, qy = py + vy;
                if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                if (planSt1[PlanCY(qy) * planGW + PlanCX(qx)] == gNow) { safeOut[d] = true; break; }
            }
        }
    }

    static int[] planF = null;      // 前向可达格的并集（按 t 分块存）
    static int[] planFCnt = null;
    static int planFCap = 0;

    static void PlanStoreInit(int H)
    {
        int cap = planGW * planGH;
        if (planF == null || planFCap != cap || planFCnt == null || planFCnt.Length < H + 2)
        {
            planFCap = cap;
            planF = new int[(H + 2) * cap];
            planFCnt = new int[H + 2];
        }
    }

    // ---- 快速精确硬约束：前向可达 + 只在 F[t] 上做的后向 viability ----
    // 动机：PlanViableExact 遍历【整个窗口】，而窗口格数远多于可达格数
    // （H=8/G=6：窗口约 272 格 vs 可达约 89 格），实测 0.715 ms/帧太贵。
    // 决策只需要「从起点能到达的格」，所以把后向限制在 F[t] 上既正确又便宜。
    static void PlanHardFilter(float px, float py, int H, bool[] safeOut)
    {
        for (int d = 0; d <= 8; d++) safeOut[d] = false;
        if (planBlk == null || planGW <= 0) PlanInit();
        if (planSt1 == null) { planSt1 = new int[planGW * planGH]; planSt2 = new int[planGW * planGH]; }
        PlanStoreInit(H);
        int nNear = PlanPrefilter(px, py, H);
        int cap = planFCap;
        // ---- 前向：存下每一帧的 F[t] ----
        planCur.Clear(); planNxt.Clear();
        int start = PlanCY(py) * planGW + PlanCX(px);
        planCur.Add(start);
        planGen++;
        planStamp[start] = planGen;
        planFCnt[0] = planCur.Count;
        for (int k = 0; k < planCur.Count; k++) planF[k] = planCur[k];
        int alive = 0;
        for (int t = 0; t < H; t++)
        {
            planGen++;
            planNxt.Clear();
            for (int ci = 0; ci < planCur.Count; ci++)
            {
                int c = planCur[ci];
                int cy = c / planGW, cx = c - cy * planGW;
                float wx = minX + (cx - 1) * planG + planG * 0.5f;
                float wy = minY + (cy - 1) * planG + planG * 0.5f;
                for (int d = 0; d <= 8; d++)
                {
                    for (int fi = 0; fi <= 1; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx, vy;
                        if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                        else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                        float qx = wx + vx, qy = wy + vy;
                        if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                        if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                        int nx = PlanCX(qx), ny = PlanCY(qy);
                        int nc = ny * planGW + nx;
                        if (planStamp[nc] == planGen) continue;
                        if (PolySegTickIdx(wx, wy, vx, vy, (float)t, 1f, planNear, nNear) < 1f) continue;
                        planStamp[nc] = planGen;
                        planNxt.Add(nc);
                    }
                }
            }
            if (planNxt.Count == 0) break;
            List<int> sw = planCur; planCur = planNxt; planNxt = sw;
            alive = t + 1;
            planFCnt[alive] = planCur.Count;
            int baseOff = alive * cap;
            for (int k = 0; k < planCur.Count; k++) planF[baseOff + k] = planCur[k];
        }
        if (alive < 1) return;      // 一步都活不过去 => 无安全方向（调用方回退）
        // ---- 后向：只在 F[t] 上迭代 ----
        planVGen++;
        int gNow = planVGen;
        int baseA = alive * cap;
        for (int k = 0; k < planFCnt[alive]; k++)
        {
            int c = planF[baseA + k];
            int cy = c / planGW, cx = c - cy * planGW;
            float wx = minX + (cx - 1) * planG + planG * 0.5f;
            float wy = minY + (cy - 1) * planG + planG * 0.5f;
            if (PolySegTickIdx(wx, wy, 0f, 0f, (float)alive, 1f, planNear, nNear) >= 1f) planSt1[c] = gNow;
        }
        for (int t = alive - 1; t >= 1; t--)
        {
            planVGen++;
            int gNew = planVGen;
            int baseT = t * cap;
            for (int k = 0; k < planFCnt[t]; k++)
            {
                int c = planF[baseT + k];
                int cy = c / planGW, cx = c - cy * planGW;
                float wx = minX + (cx - 1) * planG + planG * 0.5f;
                float wy = minY + (cy - 1) * planG + planG * 0.5f;
                bool ok = false;
                for (int d = 0; d <= 8 && !ok; d++)
                {
                    for (int fi = 0; fi <= 1; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx, vy;
                        if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                        else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                        float qx = wx + vx, qy = wy + vy;
                        if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                        if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                        int q = PlanCY(qy) * planGW + PlanCX(qx);
                        if (planSt1[q] != gNow) continue;
                        if (PolySegTickIdx(wx, wy, vx, vy, (float)t, 1f, planNear, nNear) < 1f) continue;
                        ok = true; break;
                    }
                }
                if (ok) planSt2[c] = gNew;
            }
            int[] swp = planSt1; planSt1 = planSt2; planSt2 = swp;
            gNow = gNew;
        }
        for (int d = 0; d <= 8; d++)
        {
            for (int fi = 0; fi <= 1; fi++)
            {
                float spd = (fi == 1) ? focusSpeed : playerSpeed;
                float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                float vx, vy;
                if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                float qx = px + vx, qy = py + vy;
                if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                if (planSt1[PlanCY(qy) * planGW + PlanCX(qx)] != gNow) continue;
                if (PolySegTickIdx(px, py, vx, vy, 0f, 1f, planNear, nNear) < 1f) continue;
                safeOut[d] = true; break;
            }
        }
    }

    // ---- 长时域存活长度（软加分用）----
    // 动机（doc 71）：8 帧时域的精确可达只覆盖 0.4% 的帧，而 planDead 比死亡多 26 倍
    // ⇒ 注定要输的局面在 8 帧内看不出来。折线 beam 的成本随时域【线性】（每段一次扫掠），
    // 所以用 4 段 × 8 帧 = 32 帧的贪心 look-ahead 给出"沿该方向出发最长能活多久"。
    //
    // 反退化守卫：**不给 d=0（不动）加分**。doc 64 的教训是"最长存活 + 最大净空"这类目标
    // 存在平凡最优解（不动净空永不缩小），会让 bot 原地扎营（实测 moving 14% / focus 5%）。
    static int polyAliveW = 0;       // 加分权重（分/帧），0=关闭
    static int polyAliveSegs = 4;    // 段数
    static int polyAliveSegLen = 8;  // 每段帧数
    // 只取最近 K 颗弹参与长时域打分。
    // 关键区别：polyAliveW 是【软加分】而非硬约束，所以允许近似 —— 不像精确可达必须
    // "可证充分"（那里用 PlanPrefilter 的充分半径）。而长时域的充分半径会大到几乎等于
    // 全场（T=32 帧、|v|=8 时半径 384px），因此这里只能按"最近 K 颗"做启发式截断。
    // 实测依据：全弹表时 segs=4 要 1.366 ms/帧（预算约 0.8），会拖慢游戏并让两臂成本不对等。
    static int polyAliveNear = 40;
    static int[] aliveNear = null;
    static float[] aliveDist = null;
    static bool[] aliveUsed = null;
    static int aliveNearN = 0;

    static void PolyAliveNearInit(float px, float py)
    {
        if (aliveNear == null)
        {
            aliveNear = new int[bullets.Length];
            aliveDist = new float[bullets.Length];
            aliveUsed = new bool[bullets.Length];
        }
        int K = polyAliveNear < 1 ? 1 : polyAliveNear;
        if (K >= nBullets)
        {
            for (int i = 0; i < nBullets; i++) aliveNear[i] = i;
            aliveNearN = nBullets;
            return;
        }
        for (int i = 0; i < nBullets; i++)
        {
            float dx = bullets[i].x - px, dy = bullets[i].y - py;
            aliveDist[i] = dx * dx + dy * dy;
            aliveUsed[i] = false;
        }
        int k = 0;
        for (int pick = 0; pick < K; pick++)
        {
            int bi = -1; float bd = float.MaxValue;
            for (int i = 0; i < nBullets; i++)
            {
                if (aliveUsed[i]) continue;
                if (aliveDist[i] < bd) { bd = aliveDist[i]; bi = i; }
            }
            if (bi < 0) break;
            aliveUsed[bi] = true;
            aliveNear[k] = bi; k++;
        }
        aliveNearN = k;
    }

    static void PolyDirAlive(float px, float py, int segs, int segLen, float[] outAlive)
    {
        for (int d = 0; d <= 8; d++) outAlive[d] = 0f;
        for (int d0 = 0; d0 <= 8; d0++)
        {
            float bestAlive = 0f;
            for (int f0 = 0; f0 <= 1; f0++)
            {
                float cx = px, cy = py, alive = 0f;
                int cd = d0, cf = f0;
                for (int seg = 0; seg < segs; seg++)
                {
                    float spd = (cf == 1) ? focusSpeed : playerSpeed;
                    float sdg = (cf == 1) ? speedDiagonalFocus : speedDiagonal;
                    float vx, vy;
                    if (DDIA[cd]) { vx = DSIGNX[cd] * sdg; vy = DSIGNY[cd] * sdg; }
                    else { vx = DIRX[cd] * spd; vy = DIRY[cd] * spd; }
                    // 段内撞墙：按夹紧后的实际位移取平均速度
                    float hx = cx + vx, hy = cy + vy;
                    float qx = hx, qy = hy;
                    if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                    if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                    float ax = (qx - cx) / (float)segLen, ay = (qy - cy) / (float)segLen;
                    float t = PolySegTickIdx(cx, cy, ax, ay, alive, (float)segLen, aliveNear, aliveNearN);
                    if (t < (float)segLen) break;              // 本段内被命中
                    cx += ax * (float)segLen; cy += ay * (float)segLen;
                    alive += (float)segLen;
                    if (alive >= (float)(segs * segLen)) break;
                    // 选下一段的最佳子方向（贪心）
                    float bestT = -1f; int bd = cd, bf = cf;
                    for (int d2 = 0; d2 <= 8; d2++)
                    {
                        for (int f2 = 0; f2 <= 1; f2++)
                        {
                            float spd2 = (f2 == 1) ? focusSpeed : playerSpeed;
                            float sdg2 = (f2 == 1) ? speedDiagonalFocus : speedDiagonal;
                            float vx2, vy2;
                            if (DDIA[d2]) { vx2 = DSIGNX[d2] * sdg2; vy2 = DSIGNY[d2] * sdg2; }
                            else { vx2 = DIRX[d2] * spd2; vy2 = DIRY[d2] * spd2; }
                            float qx2 = cx + vx2, qy2 = cy + vy2;
                            if (qx2 < minX) qx2 = minX; if (qx2 > maxX) qx2 = maxX;
                            if (qy2 < minY) qy2 = minY; if (qy2 > maxY) qy2 = maxY;
                            float ax2 = (qx2 - cx) / (float)segLen, ay2 = (qy2 - cy) / (float)segLen;
                            float t2 = PolySegTickIdx(cx, cy, ax2, ay2, alive, (float)segLen, aliveNear, aliveNearN);
                            if (t2 > bestT) { bestT = t2; bd = d2; bf = f2; }
                        }
                    }
                    cd = bd; cf = bf;
                }
                if (alive > bestAlive) bestAlive = alive;
            }
            outAlive[d0] = bestAlive;
        }
    }

    // ---- 精确版后向 viability ----
    // 动机：膨胀版的后向 viability 会把大量真正安全的方向判成不安全（doc 61 实测其
    // "无路线"判定 3/3 全为假阳性），所以 planMode=2 一直禁用。这里把转移判据换成
    // 【精确的一帧扫掠】：Safe_t(c) = ∃u: 边 c→c+u 在 [t,t+1] 不命中 ∧ c+u ∈ Safe_{t+1}。
    // 代价由 PlanPrefilter（可证充分的子弹子集）压下来。
    static void PlanViableExact(float px, float py, int H, bool[] safeOut)
    {
        for (int d = 0; d <= 8; d++) safeOut[d] = false;
        if (planBlk == null || planGW <= 0) PlanInit();
        if (planSt1 == null) { planSt1 = new int[planGW * planGH]; planSt2 = new int[planGW * planGH]; }
        int nNear = PlanPrefilter(px, py, H);
        float R = 4.2f * (float)H + 10f;
        int bx0 = PlanCX(px - R), bx1 = PlanCX(px + R);
        int by0 = PlanCY(py - R), by1 = PlanCY(py + R);

        // t = H：静止一帧不命中
        planVGen++;
        int gNow = planVGen;
        for (int cy = by0; cy <= by1; cy++)
        {
            int row = cy * planGW;
            for (int cx = bx0; cx <= bx1; cx++)
            {
                int c = row + cx;
                float wx = minX + (cx - 1) * planG + planG * 0.5f;
                float wy = minY + (cy - 1) * planG + planG * 0.5f;
                if (PolySegTickIdx(wx, wy, 0f, 0f, (float)H, 1f, planNear, nNear) >= 1f) planSt1[c] = gNow;
            }
        }
        for (int t = H - 1; t >= 1; t--)
        {
            planVGen++;
            int gNew = planVGen;
            for (int cy = by0; cy <= by1; cy++)
            {
                int row = cy * planGW;
                for (int cx = bx0; cx <= bx1; cx++)
                {
                    int c = row + cx;
                    float wx = minX + (cx - 1) * planG + planG * 0.5f;
                    float wy = minY + (cy - 1) * planG + planG * 0.5f;
                    bool ok = false;
                    for (int d = 0; d <= 8 && !ok; d++)
                    {
                        for (int fi = 0; fi <= 1; fi++)
                        {
                            float spd = (fi == 1) ? focusSpeed : playerSpeed;
                            float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                            float vx, vy;
                            if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                            else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                            float qx = wx + vx, qy = wy + vy;
                            if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                            if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                            int q = PlanCY(qy) * planGW + PlanCX(qx);
                            if (planSt1[q] != gNow) continue;                       // 目的地必须仍在 Safe_{t+1}
                            if (PolySegTickIdx(wx, wy, vx, vy, (float)t, 1f, planNear, nNear) < 1f) continue;
                            ok = true; break;
                        }
                    }
                    if (ok) planSt2[c] = gNew;
                }
            }
            int[] swp = planSt1; planSt1 = planSt2; planSt2 = swp;
            gNow = gNew;
        }
        for (int d = 0; d <= 8; d++)
        {
            for (int fi = 0; fi <= 1; fi++)
            {
                float spd = (fi == 1) ? focusSpeed : playerSpeed;
                float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                float vx, vy;
                if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                float qx = px + vx, qy = py + vy;
                if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                if (planSt1[PlanCY(qy) * planGW + PlanCX(qx)] != gNow) continue;
                if (PolySegTickIdx(px, py, vx, vy, 0f, 1f, planNear, nNear) < 1f) continue;
                safeOut[d] = true; break;
            }
        }
    }

    // ---- 精确版前向可达（不用膨胀，逐边做真正的 1 帧扫掠）----
    // 存在意义：膨胀版为了让"一帧内的扫掠"退化成一次格查询，把禁行区放大了
    // （pHalf + 半帧位移）。这会让"可达集合变空"被高估。本函数用 PolySegTick(...,len=1)
    // 对每条边做精确扫掠，用来量化膨胀版到底悲观多少 —— 从而判断 planDead 是真死局
    // 还是膨胀假象。
    static int PlanAliveExact(float px, float py, int H, out int deadAt)
    {
        deadAt = -1;
        if (planBlk == null || planGW <= 0) PlanInit();
        int nNear = PlanPrefilter(px, py, H);   // 只留可能相关的弹；判据充分，不改结论
        planCur.Clear(); planNxt.Clear();
        int start = PlanCY(py) * planGW + PlanCX(px);
        planCur.Add(start);
        planGen = 0;
        planStamp[start] = 0;
        int alive = 0;
        for (int t = 0; t < H; t++)
        {
            planGen++;
            planNxt.Clear();
            for (int ci = 0; ci < planCur.Count; ci++)
            {
                int c = planCur[ci];
                int cy = c / planGW, cx = c - cy * planGW;
                float wx = minX + (cx - 1) * planG + planG * 0.5f;
                float wy = minY + (cy - 1) * planG + planG * 0.5f;
                for (int d = 0; d <= 8; d++)
                {
                    for (int fi = 0; fi <= 1; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx, vy;
                        if (DDIA[d]) { vx = DSIGNX[d] * sdg; vy = DSIGNY[d] * sdg; }
                        else { vx = DIRX[d] * spd; vy = DIRY[d] * spd; }
                        float qx = wx + vx, qy = wy + vy;
                        if (qx < minX) qx = minX; if (qx > maxX) qx = maxX;
                        if (qy < minY) qy = minY; if (qy > maxY) qy = maxY;
                        int nx = PlanCX(qx), ny = PlanCY(qy);
                        int nc = ny * planGW + nx;
                        if (planStamp[nc] == planGen) continue;
                        // 精确判据：从时间 t 起这一帧的扫掠不得命中任何弹
                        if (PolySegTickIdx(wx, wy, vx, vy, (float)t, 1f, planNear, nNear) < 1f) continue;
                        planStamp[nc] = planGen;
                        planNxt.Add(nc);
                    }
                }
            }
            if (planNxt.Count == 0) { deadAt = t + 1; break; }
            List<int> sw = planCur; planCur = planNxt; planNxt = sw;
            alive = t + 1;
        }
        return alive;
    }

    // ---- 膨胀版 vs 精确版：随机合成弹幕对照 ----
    // 输出"膨胀版更悲观/更乐观/一致"的次数，以及最关键的：膨胀版报 0（即无路线）时
    // 精确版是否也报 0 —— 这正是 planDead 是否为真的判据。
    static void PlanCompareTest()
    {
        float savedG = planG;
        int savedH = planH;
        planG = 4f; planH = 10;
        int NT = 16, seed = 20260927;
        Random rnd = new Random(seed);
        int nLess = 0, nMore = 0, nEq = 0, nInflZero = 0, nInflZeroExactZero = 0, nFilterMismatch = 0;
        int sumInfl = 0, sumExact = 0;
        Console.WriteLine("== PlanCompareTest  planH=" + planH + " planG=" + planG + "  trials=" + NT + " ==");
        for (int tr = 0; tr < NT; tr++)
        {
            // 自机先定，弹【堆在自机周围】——否则在 368x416 的场地里随机撒弹几乎
            // 从不形成有区分度的局面（初版 12 局全是 alive=10，毫无检验力）
            float px = (float)(minX + 20 + rnd.NextDouble() * (maxX - minX - 40));
            float py = (float)(minY + 20 + rnd.NextDouble() * (maxY - minY - 40));
            int k = rnd.Next(8, 41);
            for (int i = 0; i < k; i++)
            {
                double ang = rnd.NextDouble() * Math.PI * 2.0;
                double rad = 8.0 + rnd.NextDouble() * 70.0;
                float bx = (float)(px + Math.Cos(ang) * rad);
                float by = (float)(py + Math.Sin(ang) * rad);
                if (bx < minX) bx = minX; if (bx > maxX) bx = maxX;
                if (by < minY) by = minY; if (by > maxY) by = maxY;
                float vx = (float)((rnd.NextDouble() - 0.5) * 10.0);
                float vy = (float)((rnd.NextDouble() - 0.5) * 10.0);
                float hw = (float)(1.0 + rnd.NextDouble() * 2.5);
                SetB(i, bx, by, vx, vy, hw, hw);
            }
            nBullets = k;
            int dA, dB, dC;
            int a1 = PlanAlive(px, py, planH, out dA);
            int a2 = PlanAliveExact(px, py, planH, out dB);
            planNoFilter = true;
            int a3 = PlanAliveExact(px, py, planH, out dC);
            planNoFilter = false;
            sumInfl += a1; sumExact += a2;
            if(a2 != a3) nFilterMismatch++;
            if (a1 < a2) nLess++;
            else if (a1 > a2) nMore++;
            else nEq++;
            if(a1 == 0)
            {
                nInflZero++;
                if(a2 == 0) nInflZeroExactZero++;
            }
            Console.WriteLine(string.Format("  trial{0,2} nb={1,2}  膨胀={2,2} 精确={3,2}  {4}",
                tr, k, a1, a2, a1 < a2 ? "膨胀更悲观" : (a1 > a2 ? "膨胀更乐观!!" : "一致")));
        }
        Console.WriteLine("---- 汇总 ----");
        Console.WriteLine("  一致 " + nEq + " / 膨胀更悲观 " + nLess + " / 膨胀更乐观 " + nMore);
        Console.WriteLine("  均值: 膨胀 " + ((float)sumInfl / NT).ToString("F2") + "  精确 " + ((float)sumExact / NT).ToString("F2"));
        Console.WriteLine("  膨胀版报【无路线(alive=0)】的局数 = " + nInflZero + "，其中精确版也报 0 的 = " + nInflZeroExactZero);
        Console.WriteLine("  预筛 vs 不预筛 结论不一致的局数 = " + nFilterMismatch + "  (必须为 0)");
        Console.WriteLine("  => 若【膨胀更乐观】=0 且上面两者相等，说明膨胀只会悲观、不会制造假的死局");
        planG = savedG; planH = savedH;
    }

    // ---- 硬约束一致性对照（doc 76 §7 的待办）----
    // 触发条件：planMode=2 若【加了反退化守卫仍崩塌】，就要查快速版 PlanHardFilter 的假阳性
    // —— "快速版说这个方向可行、窗口精确版 PlanViableExact 说不安全"。假阳性会让重排把
    // bot 送进死路，是与"重排选错候选"完全不同的另一类失效，必须能分辨。
    // 做法：与 PlanCompareTest 相同的随机场景（自机先定、弹【堆在自机周围】—— 否则在
    // 368x416 的场地里随机撒弹几乎不形成有区分度的局面，doc 61 已踩过），逐方向同时跑
    // 两版并比对。这是【离线对照】：假阳性只说明两版判据不一致。
    static void PlanConsistTest(int NT, int H, float G, int seed)
    {
        float savedG = planG; int savedH = planH;
        planG = G; planH = H;
        PlanInit();
        Random rnd = new Random(seed);
        int[] fpDir = new int[9], fnDir = new int[9];
        int fp = 0, fn = 0, ident = 0;
        int hardNoRoute = 0, exactNoRoute = 0, noRouteDisagree = 0;
        int worstFp = -1, worstFpTr = -1, worstK = 0; float worstPx = 0f, worstPy = 0f;
        Console.WriteLine("== PlanConsistTest  快速版 PlanHardFilter  vs  窗口精确版 PlanViableExact ==");
        Console.WriteLine("   planH=" + H + " planG=" + G + "  trials=" + NT + "  seed=" + seed);
        for (int tr = 0; tr < NT; tr++)
        {
            float px = (float)(minX + 20 + rnd.NextDouble() * (maxX - minX - 40));
            float py = (float)(minY + 20 + rnd.NextDouble() * (maxY - minY - 40));
            int k = rnd.Next(8, 41);
            for (int i = 0; i < k; i++)
            {
                double ang = rnd.NextDouble() * Math.PI * 2.0;
                double rad = 8.0 + rnd.NextDouble() * 70.0;
                float bx = (float)(px + Math.Cos(ang) * rad);
                float by = (float)(py + Math.Sin(ang) * rad);
                if (bx < minX) bx = minX; if (bx > maxX) bx = maxX;
                if (by < minY) by = minY; if (by > maxY) by = maxY;
                float vx = (float)((rnd.NextDouble() - 0.5) * 10.0);
                float vy = (float)((rnd.NextDouble() - 0.5) * 10.0);
                float hw = (float)(1.0 + rnd.NextDouble() * 2.5);
                SetB(i, bx, by, vx, vy, hw, hw);
            }
            nBullets = k;
            bool[] sF = new bool[9], sE = new bool[9];
            PlanHardFilter(px, py, H, sF);
            PlanViableExact(px, py, H, sE);
            int nF = 0, nE = 0, fpt = 0, fnt = 0;
            for (int d = 0; d <= 8; d++)
            {
                if (sF[d]) nF++;
                if (sE[d]) nE++;
                if (sF[d] && !sE[d]) { fp++; fpDir[d]++; fpt++; }
                else if (!sF[d] && sE[d]) { fn++; fnDir[d]++; fnt++; }
            }
            if (nF == 0) hardNoRoute++;
            if (nE == 0) exactNoRoute++;
            if ((nF == 0) != (nE == 0)) noRouteDisagree++;
            if (fpt == 0 && fnt == 0) ident++;
            if (fpt > worstFp) { worstFp = fpt; worstFpTr = tr; worstPx = px; worstPy = py; worstK = k; }
        }
        Console.WriteLine("---- 逐方向（0=不动, 1..8 同 DIRX/DIRY）----");
        for (int d = 0; d <= 8; d++)
            if (fpDir[d] > 0 || fnDir[d] > 0)
                Console.WriteLine("   d=" + d + "  假阳性(快=安全∧精确=不安全)=" + fpDir[d] + "   假阴性=" + fnDir[d]);
        Console.WriteLine("---- 汇总 ----");
        Console.WriteLine("   方向级：假阳性 " + fp + "   假阴性 " + fn + "   (总判定数 " + (NT * 9) + ")");
        Console.WriteLine("   逐帧完全一致 " + ident + "/" + NT + "   快速版报无路线 " + hardNoRoute +
                          "   精确版报无路线 " + exactNoRoute + "   两者有无路线不一致 " + noRouteDisagree);
        Console.WriteLine("   假阳性最多的场景：trial=" + worstFpTr + " 假阳性方向数=" + worstFp +
                          " nBullets=" + worstK + " 自机=(" + worstPx.ToString("F1") + "," + worstPy.ToString("F1") + ")");
        Console.WriteLine("   判读：假阳性 >> 0 ⇒ 重排会把 bot 送进精确版认为必死的方向（机制性风险）");
        Console.WriteLine("         假阳性 ≈ 0 而假阴性多 ⇒ 快速版只是偏保守（少给选项），不是崩塌主因");
        planG = savedG; planH = savedH;
    }

    // ---- 精确可达的开销实测（决定它能否塞进正常批次）----
    // 关键问题：doc 60 里 planMode=1 用【膨胀版】时 avgMs 0.17→0.76、游戏帧率减半；
    // 换成【精确版 + 充分预筛】后到底要多少？用真实弹量（300 颗）离线量。
    static void PlanCostTest()
    {
        Console.WriteLine("== PlanCostTest  (弹 300 颗，随机位置/速度，自机 (192,380)) ==");
        int[] hs = { 8, 12, 16, 20 };
        float[] gs = { 4f, 6f, 8f };
        float px = 192f, py = 380f;
        foreach (float g in gs)
        {
            foreach (int h in hs)
            {
                planG = g;
                planH = h;
                PlanInit();
                Random rnd = new Random(12345);
                for (int i = 0; i < 300; i++)
                {
                    float bx = (float)(minX + rnd.NextDouble() * (maxX - minX));
                    float by = (float)(minY + rnd.NextDouble() * (maxY - minY));
                    float vx = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    float vy = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    SetB(i, bx, by, vx, vy, 2f, 2f);
                }
                nBullets = 300;
                int dd;
                for (int w = 0; w < 3; w++) PlanAliveExact(px, py, h, out dd);
                Stopwatch swc = Stopwatch.StartNew();
                int N = 40;
                int last = 0;
                for (int k = 0; k < N; k++) last = PlanAliveExact(px, py, h, out dd);
                swc.Stop();
                int nNear = PlanPrefilter(px, py, h);
                Console.WriteLine(string.Format("  planH={0,2} planG={1}   {2,6:F3} ms/帧   预筛后弹数 {3,3}/300   alive={4}",
                    h, g, swc.Elapsed.TotalMilliseconds / N, nNear, last));
            }
        }
        // 精确版后向 viability（planMode=2 的硬约束）开销
        Console.WriteLine("---- PlanViableExact（硬约束用）----");
        foreach (float g in new float[] { 4f, 6f })
        {
            foreach (int h in new int[] { 6, 8 })
            {
                planG = g; planH = h; PlanInit();
                Random rnd = new Random(12345);
                for (int i = 0; i < 300; i++)
                {
                    float bx = (float)(minX + rnd.NextDouble() * (maxX - minX));
                    float by = (float)(minY + rnd.NextDouble() * (maxY - minY));
                    float vx = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    float vy = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    SetB(i, bx, by, vx, vy, 2f, 2f);
                }
                nBullets = 300;
                bool[] so = new bool[9];
                for (int w = 0; w < 2; w++) PlanViableExact(px, py, h, so);
                Stopwatch swv = Stopwatch.StartNew();
                int M = 20;
                for (int k = 0; k < M; k++) PlanViableExact(px, py, h, so);
                swv.Stop();
                int nSafe = 0; for (int d = 0; d <= 8; d++) if (so[d]) nSafe++;
                Console.WriteLine(string.Format("  planH={0,2} planG={1}   {2,6:F3} ms/帧   预筛后弹数 {3,3}/300   安全方向={4}/9",
                    h, g, swv.Elapsed.TotalMilliseconds / M, PlanPrefilter(px, py, h), nSafe));
            }
        }
        Console.WriteLine("---- PlanHardFilter（快速精确硬约束）----");
        foreach (float g in new float[] { 4f, 6f })
        {
            foreach (int h in new int[] { 6, 8, 12 })
            {
                planG = g; planH = h; PlanInit();
                Random rnd = new Random(12345);
                for (int i = 0; i < 300; i++)
                {
                    float bx = (float)(minX + rnd.NextDouble() * (maxX - minX));
                    float by = (float)(minY + rnd.NextDouble() * (maxY - minY));
                    float vx = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    float vy = (float)((rnd.NextDouble() - 0.5) * 8.0);
                    SetB(i, bx, by, vx, vy, 2f, 2f);
                }
                nBullets = 300;
                bool[] so = new bool[9];
                for (int w = 0; w < 2; w++) PlanHardFilter(px, py, h, so);
                Stopwatch swh = Stopwatch.StartNew();
                int M = 20;
                for (int k = 0; k < M; k++) PlanHardFilter(px, py, h, so);
                swh.Stop();
                int nSafe = 0; for (int d = 0; d <= 8; d++) if (so[d]) nSafe++;
                Console.WriteLine(string.Format("  planH={0,2} planG={1}   {2,6:F3} ms/帧   预筛后弹数 {3,3}/300   安全方向={4}/9",
                    h, g, swh.Elapsed.TotalMilliseconds / M, PlanPrefilter(px, py, h), nSafe));
            }
        }
        Console.WriteLine("---- PolyDirAlive（长时域软加分用）----");
        foreach (int sg in new int[] { 4, 8 })
        {
            planG = 6f; PlanInit();
            Random rnd = new Random(12345);
            for (int i = 0; i < 300; i++)
            {
                float bx = (float)(minX + rnd.NextDouble() * (maxX - minX));
                float by = (float)(minY + rnd.NextDouble() * (maxY - minY));
                float vx = (float)((rnd.NextDouble() - 0.5) * 8.0);
                float vy = (float)((rnd.NextDouble() - 0.5) * 8.0);
                SetB(i, bx, by, vx, vy, 2f, 2f);
            }
            nBullets = 300;
            float[] oa = new float[9];
            foreach (int KK in new int[] { 1, 20, 40, 60, 300 })
            {
                polyAliveNear = KK;      // 注意：PolyAliveNearInit 会把 <1 钳到 1，所以不能传 0 表示"全部"
                PolyAliveNearInit(px, py);
                int nearN = aliveNearN;
                for (int w = 0; w < 2; w++) PolyDirAlive(px, py, sg, 8, oa);
                Stopwatch swp2 = Stopwatch.StartNew();
                int M3 = 20;
                for (int k = 0; k < M3; k++) PolyDirAlive(px, py, sg, 8, oa);
                swp2.Stop();
                float mx = 0f; for (int d = 0; d <= 8; d++) if (oa[d] > mx) mx = oa[d];
                Console.WriteLine(string.Format("  segs={0} segLen=8 (时域 {1,2} 帧)  近弹K={2,3} (实际 {3,3})   {4,7:F3} ms/帧   最大存活={5}",
                    sg, sg * 8, KK, nearN, swp2.Elapsed.TotalMilliseconds / M3, mx));
            }
        }
    }

    // ---- 时空可达性自检（不需要游戏）----
    static void SetB(int i, float x, float y, float vx, float vy, float hw, float hh)
    {
        Blt b = new Blt();
        b.x = x; b.y = y; b.vx = vx; b.vy = vy; b.hw = hw; b.hh = hh;
        b.vmul = 1f; b.sp = 0; b.ex = 0; b.st = 1;
        bullets[i] = b;
    }
    static void MakeWall(float wy, float vy, float gap)
    {
        int k = 0;
        for (float x = 12f; x <= 372f; x += 3f)
        {
            if (gap > 0f && Math.Abs(x - 192f) < gap * 0.5f) continue;
            if (k >= bullets.Length - 1) break;
            SetB(k, x, wy, 0f, vy, 2f, 2f);
            k++;
        }
        nBullets = k;
    }
    static void PlanReport(string name, int got, int want, bool exact)
    {
        bool ok = exact ? (got == want) : (got < want);
        Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name + "  alive=" + got + "  want" + (exact ? "==" : "<") + want);
    }
    static void PlanSelfTest()
    {
        planH = 16; planG = 2f;
        Console.WriteLine("== PlanSelfTest  planH=" + planH + " planG=" + planG + " ==");
        int dd;
        nBullets = 0;
        PlanReport("[0] 无弹：应能活满时域", PlanAlive(192f, 400f, planH, out dd), planH, true);
        SetB(0, 192f, 400f, 0f, 0f, 40f, 40f); nBullets = 1;
        PlanReport("[1] 巨弹盖住自机：应立刻无解", PlanAlive(192f, 400f, planH, out dd), 0, true);
        MakeWall(380f, 6f, 24f);
        PlanReport("[2] 下压横墙但有缺口（自机正对缺口）：应有解", PlanAlive(192f, 400f, planH, out dd), planH, true);
        MakeWall(380f, 6f, 0f);
        PlanReport("[3] 下压横墙无缺口：应无解", PlanAlive(192f, 400f, planH, out dd), planH, false);
        SetB(0, 100f, 400f, 20f, 0f, 2f, 2f); nBullets = 1;
        PlanReport("[4] 高速弹横穿自机所在点：让开再回来即可，应有解", PlanAlive(192f, 400f, planH, out dd), planH, true);
        SetB(0, 192f, 300f, 0f, -12f, 2f, 2f); nBullets = 1;
        PlanReport("[5] 上方弹远离自机：应有解", PlanAlive(192f, 400f, planH, out dd), planH, true);

        // ---- 后向 viability 自检 ----
        // [6] 留缺口的墙：至少"向上"这一方向是"走出去还回得来"的
        MakeWall(380f, 6f, 24f);
        bool[] sd = new bool[9];
        PlanViable(192f, 400f, 12, sd);
        int nSafe6 = 0; for (int d = 0; d <= 8; d++) if (sd[d]) nSafe6++;
        Console.WriteLine((sd[1] ? "  PASS  " : "  FAIL  ") + "[6] 留缺口：向上方向应可行  safeUp=" + sd[1] + " 安全方向数=" + nSafe6);
        // [7] 无缺口的墙且横贯全场：不应存在任何安全方向
        MakeWall(380f, 6f, 0f);
        PlanViable(192f, 400f, 12, sd);
        int nSafe7 = 0; for (int d = 0; d <= 8; d++) if (sd[d]) nSafe7++;
        Console.WriteLine((nSafe7 == 0 ? "  PASS  " : "  FAIL  ") + "[7] 无缺口：应无任何安全方向  安全方向数=" + nSafe7);

        // ---- 精确版后向 viability：与膨胀版在"有解/无解"上必须一致 ----
        MakeWall(380f, 6f, 24f);
        bool[] sdE = new bool[9];
        PlanViableExact(192f, 400f, 12, sdE);
        int nSafeE6 = 0; for (int d = 0; d <= 8; d++) if (sdE[d]) nSafeE6++;
        Console.WriteLine((nSafeE6 > 0 ? "  PASS  " : "  FAIL  ") + "[8] 精确版·留缺口：应有安全方向  安全方向数=" + nSafeE6);
        MakeWall(380f, 6f, 0f);
        PlanViableExact(192f, 400f, 12, sdE);
        int nSafeE7 = 0; for (int d = 0; d <= 8; d++) if (sdE[d]) nSafeE7++;
        Console.WriteLine((nSafeE7 == 0 ? "  PASS  " : "  FAIL  ") + "[9] 精确版·无缺口：应无任何安全方向  安全方向数=" + nSafeE7);

        // ---- 快速硬约束（前向可达 + 只在 F[t] 上做后向）----
        MakeWall(380f, 6f, 24f);
        bool[] sdF = new bool[9];
        PlanHardFilter(192f, 400f, 12, sdF);
        int nSafeF6 = 0; for (int d = 0; d <= 8; d++) if (sdF[d]) nSafeF6++;
        Console.WriteLine((nSafeF6 > 0 ? "  PASS  " : "  FAIL  ") + "[10] 快速版·留缺口：应有安全方向  安全方向数=" + nSafeF6);
        MakeWall(380f, 6f, 0f);
        PlanHardFilter(192f, 400f, 12, sdF);
        int nSafeF7 = 0; for (int d = 0; d <= 8; d++) if (sdF[d]) nSafeF7++;
        Console.WriteLine((nSafeF7 == 0 ? "  PASS  " : "  FAIL  ") + "[11] 快速版·无缺口：应无任何安全方向  安全方向数=" + nSafeF7);
    }

    static float WallTicks(float px, float py, float vx, float vy)
    {
        float t = horizon;
        if (vx > 1e-6f) t = Math.Min(t, (maxX - px) / vx);
        if (vx < -1e-6f) t = Math.Min(t, (minX - px) / vx);
        if (vy > 1e-6f) t = Math.Min(t, (maxY - py) / vy);
        if (vy < -1e-6f) t = Math.Min(t, (minY - py) / vy);
        return t < 0f ? 0f : t;
    }

    static readonly float[] DIRX = { 0f, 0f, 0f, -1f, 1f, -0.7071f, 0.7071f, -0.7071f, 0.7071f };
    static readonly float[] DIRY = { 0f, -1f, 1f, 0f, 0f, -0.7071f, -0.7071f, 0.7071f, 0.7071f };
    // Direction index -> axis signs, plus which entries are diagonals (whose per-axis speed
    // is ShtData.speedDiagonal rather than ShtData.speed).
    static readonly int[] DSIGNX = { 0, 0, 0, -1, 1, -1, 1, -1, 1 };
    static readonly int[] DSIGNY = { 0, -1, 1, 0, 0, -1, -1, 1, 1 };
    static readonly bool[] DDIA = { false, false, false, false, false, true, true, true, true };

    static int lastDir = 0;
    static int prevBestTier = 4;
    static long focusFrames = 0, moveFrames = 0;

    // ---- per-frame direction/focus RLE log (--dirlog <path>), OFF by default ----
    // Purpose: measure the bot's MOVEMENT COMMITMENT (how many consecutive game frames it
    // holds one direction) on the same footing as the human baseline in doc 95
    // (human mean move-run = 9-12 frames).  The 120-frame `f=` log cannot resolve this.
    // TWO INDEPENDENT RLE STREAMS, deliberately:
    //   D,stage,dir,startF,runFrames    (dir 0=none, 1..8 as DIRX/DIRY)  <- "move run"
    //   F,stage,focus,startF,runFrames  (focus 1 = SHIFT held)          <- focus runs
    //   M,stage,val,startF,runFrames    (val = moving*2 + focus, 0..3)  <- the joint 2x2
    // The human baseline computes move-runs IGNORING focus; a single stream keyed on
    // (dir,focus) would split runs at every focus change and bias the comparison short.
    // M is a third derived stream so the joint focus-and-move share is still recoverable.
    static string dirLogPath = null;
    static StreamWriter dirLog = null;
    static int dlStage = -1, dlDir = -1, dlFocus = -1, dlMF = -1;
    static long dlDStart = 0, dlDRun = 0, dlFStart = 0, dlFRun = 0, dlMStart = 0, dlMRun = 0;
    static long dlDRuns = 0, dlDFrames = 0, dlFRuns = 0, dlFFrames = 0, dlMRuns = 0, dlMFrames = 0;

    static int DirCode(int gx, int gy)
    {
        if (gx == 0 && gy == 0) return 0;
        if (gx == 0) return gy < 0 ? 1 : 2;      // up / down
        if (gy == 0) return gx < 0 ? 3 : 4;      // left / right
        if (gy < 0) return gx < 0 ? 5 : 6;       // up-left / up-right
        return gx < 0 ? 7 : 8;                   // down-left / down-right
    }

    static void DirLogFlushDir()
    {
        if (dirLog == null || dlDir < 0) return;
        dirLog.WriteLine("D," + dlStage + "," + dlDir + "," + dlDStart + "," + dlDRun);
        dlDRuns++; dlDFrames += dlDRun;
    }
    static void DirLogFlushFocus()
    {
        if (dirLog == null || dlFocus < 0) return;
        dirLog.WriteLine("F," + dlStage + "," + dlFocus + "," + dlFStart + "," + dlFRun);
        dlFRuns++; dlFFrames += dlFRun;
    }
    static void DirLogFlushM()
    {
        if (dirLog == null || dlMF < 0) return;
        dirLog.WriteLine("M," + dlStage + "," + dlMF + "," + dlMStart + "," + dlMRun);
        dlMRuns++; dlMFrames += dlMRun;
    }
    static void DirLogFlush() { DirLogFlushDir(); DirLogFlushFocus(); DirLogFlushM(); }

    static void DirLogTick(int stage, int gx, int gy, bool focus, long f)
    {
        if (dirLog == null) return;
        int d = DirCode(gx, gy), fo = focus ? 1 : 0;
        int mv = ((gx != 0 || gy != 0) ? 1 : 0) * 2 + fo;     // joint: moving*2 + focus
        bool stageChg = (stage != dlStage);          // flush ALL with the OLD stage first
        if (stageChg || d != dlDir) { DirLogFlushDir(); dlDir = d; dlDStart = f; dlDRun = 1; }
        else dlDRun++;
        if (stageChg || fo != dlFocus) { DirLogFlushFocus(); dlFocus = fo; dlFStart = f; dlFRun = 1; }
        else dlFRun++;
        if (stageChg || mv != dlMF) { DirLogFlushM(); dlMF = mv; dlMStart = f; dlMRun = 1; }
        else dlMRun++;
        if (stageChg) dlStage = stage;
    }

    // Offline self-test for --dirlog (no game needed): feed a known sequence, then verify the
    // RLE is lossless and that the two streams are independent.  Run: --dirlogtest
    static void DirLogSelfTest()
    {
        string tp = Path.Combine(Path.GetTempPath(), "dirlogtest.csv");
        dirLog = new StreamWriter(tp, false);
        dirLog.WriteLine("kind,stage,val,startF,runFrames");
        long f = 0; int t1 = 0, t2 = 0;
        int[,] script = { {1,0,-1,0,5}, {1,1,0,0,1}, {1,0,0,0,4}, {1,0,0,1,3},
                          {2,0,-1,0,6}, {2,0,0,1,2} };
        for (int r = 0; r < script.GetLength(0); r++)
            for (int i = 0; i < script[r, 4]; i++)
            {
                DirLogTick(script[r, 0], script[r, 1], script[r, 2], script[r, 3] == 1, f);
                f++; if (script[r, 0] == 1) t1++; else t2++;
            }
        DirLogFlush(); dirLog.Close(); dirLog = null;

        long d1 = 0, d2 = 0, f1 = 0, f2 = 0, m1 = 0, m2 = 0; int pass = 0, fail = 0;
        string d1shape = "", f1shape = "", m1shape = "";
        foreach (string ln in File.ReadAllLines(tp))
        {
            if (ln.Length == 0 || ln[0] == 'k' || ln[0] == '#') continue;
            string[] c = ln.Split(',');
            if (c.Length != 5) { fail++; continue; }
            long len = long.Parse(c[4]); int st = int.Parse(c[1]);
            if (c[0] == "D") { if (st == 1) { d1 += len; d1shape += len + ":" + c[2] + " "; } else d2 += len; }
            else if (c[0] == "F") { if (st == 1) { f1 += len; f1shape += len + ":" + c[2] + " "; } else f2 += len; }
            else { if (st == 1) { m1 += len; m1shape += len + ":" + c[2] + " "; } else m2 += len; }
        }
        if (d1 == t1) { pass++; Console.WriteLine("  PASS  dir stream lossless (stage1)"); } else { fail++; Console.WriteLine("  FAIL  dir stream lossless (stage1) " + d1 + "!=" + t1); }
        if (d2 == t2) { pass++; Console.WriteLine("  PASS  dir stream lossless (stage2)"); } else { fail++; Console.WriteLine("  FAIL  dir stream lossless (stage2) " + d2 + "!=" + t2); }
        if (f1 == t1) { pass++; Console.WriteLine("  PASS  focus stream lossless (stage1)"); } else { fail++; Console.WriteLine("  FAIL  focus stream lossless (stage1) " + f1 + "!=" + t1); }
        if (f2 == t2) { pass++; Console.WriteLine("  PASS  focus stream lossless (stage2)"); } else { fail++; Console.WriteLine("  FAIL  focus stream lossless (stage2) " + f2 + "!=" + t2); }
        // stage1 dirs: up x5, right x1, then none x7 -- the focus change must NOT split it
        if (d1shape.Trim() == "5:1 1:4 7:0") { pass++; Console.WriteLine("  PASS  dir runs NOT split by focus change"); }
        else { fail++; Console.WriteLine("  FAIL  dir runs NOT split by focus change [" + d1shape.Trim() + "]"); }
        // stage1 focus: false x10 (=5+1+4), then true x3
        if (f1shape.Trim() == "10:0 3:1") { pass++; Console.WriteLine("  PASS  focus runs correct"); }
        else { fail++; Console.WriteLine("  FAIL  focus runs correct [" + f1shape.Trim() + "]"); }
        if (m1 == t1) { pass++; Console.WriteLine("  PASS  joint(move,focus) stream lossless (stage1)"); } else { fail++; Console.WriteLine("  FAIL  joint lossless " + m1 + "!=" + t1); }
        if (m2 == t2) { pass++; Console.WriteLine("  PASS  joint(move,focus) stream lossless (stage2)"); } else { fail++; Console.WriteLine("  FAIL  joint lossless (stage2) " + m2 + "!=" + t2); }
        // stage1 joint: moving+nofocus x6, still+nofocus x4, still+focus x3
        if (m1shape.Trim() == "6:2 4:0 3:1") { pass++; Console.WriteLine("  PASS  joint values correct (moving*2+focus)"); }
        else { fail++; Console.WriteLine("  FAIL  joint values [" + m1shape.Trim() + "]"); }
        Console.WriteLine("== DirLogSelfTest  pass=" + pass + " fail=" + fail + " ==");
    }

    static int nAim = 0;

    static bool goalIsPoc = false;
    static float goalWeight = 0f;

    // Value of an item to this bot right now. Power is worth much more than score while
    // the meter is not full; once full, Point (score + extends) and Cherry (Border + score
    // scaling) become the primary scoring drivers while Life/Bomb stay top priority.
    static float ItemWeight(int type, float power, float bombs)
    {
        bool needPower = power < MAX_POWER;
        switch (type)
        {
            case ITEM_LIFE: return 100f;
            case ITEM_FULLPWR: return needPower ? 65f : 6f;
            case ITEM_BOMB:
                if (bombs <= 0f) return 95f;
                if (bombs <= 1f) return 80f;
                if (bombs <= 3f) return 60f;
                return 45f;
            case ITEM_PWR_BIG: return needPower ? 38f : 6f;
            case ITEM_PWR_S: return needPower ? 15f : 4f;
            case ITEM_POINT: return needPower ? 12f : 18f;
            case ITEM_CHERRY: return needPower ? 9f : 14f;
            case ITEM_CHERRY_S: return 5f;
            case ITEM_STAR: return 2.5f;
            case ITEM_PT_BULLET: return 2.0f;
            default: return 0f;
        }
    }

    static bool ComputeGoal(float px, float py, float power, float bombs, int difficulty, out float gx, out float gy)
    {
        return ComputeGoal(px, py, power, bombs, difficulty, false, 192f, 120f, out gx, out gy);
    }

    static bool ComputeGoal(float px, float py, float power, float bombs, int difficulty, bool bossOk, out float gx, out float gy)
    {
        return ComputeGoal(px, py, power, bombs, difficulty, bossOk, 192f, 120f, out gx, out gy);
    }

    // Pick where the bot wants to be (general STG item & POC logic, zero spellcard knowledge).
    // Returns false when nothing is safely worth pursuing.
    static bool ComputeGoal(float px, float py, float power, float bombs, int difficulty,
                            bool bossOk, float bossX, float bossY, out float gx, out float gy)
    {
        gx = homeX; gy = homeY;
        goalIsPoc = false;
        goalWeight = 0f;

        // 1. Survey onscreen uncollected falling items
        int nCol = 0;
        float uncollectedMass = 0f;
        bool highValPresent = false;
        for (int i = 0; i < nItems; i++)
        {
            if (!items[i].onscreen) continue;
            if (items[i].state == STATE_AUTOCOLLECT || items[i].state == STATE_AUTOCOLLECT2) continue;
            float w = ItemWeight(items[i].type, power, bombs);
            if (w <= 0f) continue;
            nCol++;
            uncollectedMass += w;
            if (items[i].type == ITEM_LIFE || items[i].type == ITEM_BOMB
                || (items[i].type == ITEM_FULLPWR && power < MAX_POWER))
                highValPresent = true;
        }
        if (nCol == 0) return false;

        // 2. Safe POC auto-collect vacuum (ItemManager.cpp:152: power >= 128 || difficulty >= 4).
        //    Always trigger POC inside an open centered column (never hugging side walls) so the
        //    bot never gets pinned in a top/side corner when the next wave arrives.
        bool canPoc = (power >= 128f || difficulty >= 4);
        float pocTargetY = pocY - 8f;
        if (canPoc && pocChase && nLzRaw == 0 && nLaserCells == 0)
        {
            // 2a. Clean inter-wave POC (zero enemies, low bullet count, centered away from side walls)
            bool cleanWavePoc = (!bossOk && nEnemies == 0 && nSoftEnemies == 0 && nBullets < 24
                && (highValPresent || (nBullets == 0 && uncollectedMass >= 3f) || uncollectedMass >= 14f));
            if (cleanWavePoc)
            {
                float pocX = px;
                float loC = minX + 104f, hiC = maxX - 104f;
                if (pocX < loC) pocX = loC;
                if (pocX > hiC) pocX = hiC;
                gx = pocX; gy = pocTargetY;
                goalIsPoc = true;
                goalWeight = uncollectedMass > 90f ? 90f : uncollectedMass;
                return true;
            }

            // 2b. Boss-pause item-shower POC (0 bullets on screen between boss phases):
            //     dip up a safe flank column >= 95px horizontally away from the boss, vacuum every
            //     drop at 100% POC value in 1 frame, then immediately return to boss combat band.
            bool bossPausePoc = (bossOk && nBullets == 0 && nSoftEnemies == 0 && nEnemies <= 1
                && bossY <= 175f && (highValPresent || uncollectedMass >= 28f));
            if (bossPausePoc)
            {
                float loB = minX + 56f, hiB = maxX - 56f;
                float lx = bossX - 105f, rx = bossX + 105f;
                bool lOk = lx >= loB, rOk = rx <= hiB;
                if (lOk || rOk)
                {
                    float pocX;
                    if (lOk && rOk) pocX = (Math.Abs(px - lx) <= Math.Abs(px - rx)) ? lx : rx;
                    else pocX = lOk ? lx : rx;
                    gx = pocX; gy = pocTargetY;
                    goalIsPoc = true;
                    goalWeight = uncollectedMass > 95f ? 95f : uncollectedMass;
                    return true;
                }
            }
        }

        // 3. Active-wave falling-item intercept with local cluster valuation:
        //    predict where falling items will actually be when we arrive so we catch clusters
        //    at safe mid/lower altitude instead of climbing into upper enemy spawn zones.
        if (canPoc && !highValPresent && nEnemies > 0 && nBullets >= 45) return false;
        float safeCeil;
        if (canPoc) safeCeil = highValPresent ? 185f : 235f;
        else safeCeil = (nEnemies > 0 || nSoftEnemies > 0 || nBullets >= 20 || nLzRaw > 0) ? 190f : 140f;

        float best = 0f;
        float bestClustW = 0f;
        float bestX = homeX, bestY = homeY;
        for (int i = 0; i < nItems; i++)
        {
            if (!items[i].onscreen) continue;
            if (items[i].state == STATE_AUTOCOLLECT || items[i].state == STATE_AUTOCOLLECT2) continue;
            float w = ItemWeight(items[i].type, power, bombs);
            if (w <= 0f) continue;

            float dx0 = items[i].x - px, dy0 = items[i].y - py;
            float d0 = (float)Math.Sqrt(dx0 * dx0 + dy0 * dy0);
            float tInt = d0 * 0.25f; // ~dist / playerSpeed
            if (tInt < 4f) tInt = 4f; else if (tInt > 18f) tInt = 18f;
            float predY = items[i].y + items[i].vy * tInt + 0.015f * tInt * tInt;
            float maxFallY = items[i].y + 3.0f * tInt;
            if (predY > maxFallY) predY = maxFallY;
            if (predY > maxY + 14f) continue; // will fall offscreen before we can intercept

            float iy = predY;
            if (iy < safeCeil) iy = safeCeil;
            if (iy > maxY - 18f) iy = maxY - 18f;

            // Cluster bonus: sum weights of nearby collectible items around this item
            float clustW = w;
            for (int j = 0; j < nItems; j++)
            {
                if (j == i || !items[j].onscreen) continue;
                if (items[j].state == STATE_AUTOCOLLECT || items[j].state == STATE_AUTOCOLLECT2) continue;
                if (Math.Abs(items[j].x - items[i].x) <= 44f && Math.Abs(items[j].y - items[i].y) <= 48f)
                {
                    clustW += ItemWeight(items[j].type, power, bombs) * 0.65f;
                }
            }
            float capW = w * 3.5f;
            if (capW > 120f) capW = 120f;
            if (clustW > capW) clustW = capW;

            float dx = items[i].x - px, dy = iy - py;
            float d = (float)Math.Sqrt(dx * dx + dy * dy);
            float v = clustW / (d + 45f);
            // Items already fallen past us are expensive to dive after; items in the prime
            // mid-lower catch band (y=260..405) are urgent before despawning off the bottom.
            if (items[i].y > py + 20f) v *= 0.28f;
            else if (items[i].y >= 260f && items[i].y <= 405f) v *= 1.25f;

            if (v > best) { best = v; bestClustW = clustW; bestX = items[i].x; bestY = iy; }
        }
        if (best <= 0f) return false;
        gx = bestX; gy = bestY;
        if (gx < minX + 24f) gx = minX + 24f;
        if (gx > maxX - 24f) gx = maxX - 24f;
        if (gy < pocTargetY) gy = pocTargetY;
        if (gy > maxY - 18f) gy = maxY - 18f;
        goalWeight = bestClustW;
        return true;
    }

    // Smallest AABB gap between the player box at (x,y) and any hazard, capped.
    static float Clearance(float x, float y, float cap)
    {
        float best = cap;
        for (int i = 0; i < nBullets; i++)
        {
            float gx = Math.Max(Math.Abs(bullets[i].x - x) - (bullets[i].hw + pHalf), 0f);
            float gy = Math.Max(Math.Abs(bullets[i].y - y) - (bullets[i].hh + pHalf), 0f);
            float g = gx > gy ? gx : gy;              // Chebyshev: cheap and good enough here
            if (g < best) best = g;
        }
        for (int i = 0; i < nEnemies; i++)
        {
            float gx = Math.Max(Math.Abs(enemies[i].x - x) - (enemies[i].hw + pHalf), 0f);
            float gy = Math.Max(Math.Abs(enemies[i].y - y) - (enemies[i].hh + pHalf), 0f);
            float g = gx > gy ? gx : gy;
            if (g < best) best = g;
        }
        for (int i = 0; i < nLaserCells; i++)
        {
            float gx = Math.Max(Math.Abs(laserCells[i].x - x) - (laserCells[i].hw + pHalf), 0f);
            float gy = Math.Max(Math.Abs(laserCells[i].y - y) - (laserCells[i].hh + pHalf), 0f);
            float g = gx > gy ? gx : gy;
            if (g < best) best = g;
        }
        return best;
    }

    // ---- generic tuning interface -------------------------------------------------------
    // Every knob the search is allowed to touch, addressed by name: --p focusDist=120
    // One table means the search driver and the bot cannot drift apart, and --p list dumps the
    // exact current values so any run is reproducible from its command line.
    static void SetParam(string kv)
    {
        int eq = kv.IndexOf('=');
        if (eq <= 0) { Console.WriteLine("BAD_PARAM " + kv); return; }
        string k = kv.Substring(0, eq);
        string v = kv.Substring(eq + 1);
        switch (k)
        {
            case "focusDist": focusDist = float.Parse(v); break;
            case "focusPolicy": focusPolicy = int.Parse(v); break;
            case "speedWinW": speedWinW = int.Parse(v); break;
            case "polySegs": polySegs = int.Parse(v); break;
            case "polyLen": polyLen = int.Parse(v); break;
            case "polyBeam": polyBeam = int.Parse(v); break;
            case "polySeal": polySeal = int.Parse(v); break;
            case "polyRobust": polyRobust = int.Parse(v); break;
            case "polyFilter": polyFilter = int.Parse(v); break;
            case "sel17": sel17 = int.Parse(v); break;
            case "aimPursuit": aimPursuit = int.Parse(v); break;
            case "predK": predK = int.Parse(v); psK = predK; break;
            case "polyAliveW": polyAliveW = int.Parse(v); break;
            case "polyAliveSegs": polyAliveSegs = int.Parse(v); break;
            case "polyAliveSegLen": polyAliveSegLen = int.Parse(v); break;
            case "planH": planH = int.Parse(v); break;
            case "planG": planG = float.Parse(v); break;
            case "planMode": planMode = int.Parse(v); break;
            case "planExact": planExact = int.Parse(v); break;
            case "planEvery": planEvery = int.Parse(v); break;
            case "bottomMargin": bottomMargin = float.Parse(v); break;
            case "edgeW": edgeW = float.Parse(v); break;
            case "hotW": hotW = float.Parse(v); break;
            case "hotMin": hotMin = float.Parse(v); break;
            case "hotMode": hotMode = int.Parse(v); break;
            case "hotHalf": hotHalfFrames = int.Parse(v); break;
            case "aimW": aimW = float.Parse(v); break;
            case "noBombK": noBombK = float.Parse(v); break;
            case "aimSkip": aimSkipStage = int.Parse(v); break;
            case "bossLog": bossLogEvery = int.Parse(v); break;
            case "deathbombTicks": deathbombTicks = float.Parse(v); break;
            case "lookahead": lookahead = float.Parse(v); break;
            case "playerHalf": playerHalf = float.Parse(v); break;
            case "horizon": horizon = float.Parse(v); break;
            case "minX": minX = float.Parse(v); break;
            case "maxX": maxX = float.Parse(v); break;
            case "minY": minY = float.Parse(v); break;
            case "maxY": maxY = float.Parse(v); break;
            case "homeX": homeX = float.Parse(v); break;
            case "homeY": homeY = float.Parse(v); break;
            case "collectGate": collectGate = int.Parse(v); break;
            case "pocChase": pocChase = v == "1" || v == "true"; break;
            case "borderActive": borderActive = v == "1" || v == "true"; break;
            case "roomW": roomW = float.Parse(v); break;
            case "aimMode": aimMode = int.Parse(v); break;
            case "persistW": persistW = float.Parse(v); break;
            case "reverseW": reverseW = float.Parse(v); break;
            case "spawnVel": spawnVel = int.Parse(v); break;
            case "wallClamp": wallClamp = int.Parse(v); break;
            case "ttW": ttW = float.Parse(v); break;
            case "speedSearch": speedSearch = v == "1" || v == "true"; break;
            case "landW": landW = float.Parse(v); break;
            case "landCap": landCap = float.Parse(v); break;
            case "roomCap": roomCap = float.Parse(v); break;
            case "lexi": lexiRoll = int.Parse(v); break;
            case "lexim2": lexiM2 = int.Parse(v); if (lexiM2 < 0) lexiM2 = 0; if (lexiM2 > 1) lexiM2 = 1; break;
            case "lexih": lexiH = int.Parse(v); if (lexiH < 1) lexiH = 1; if (lexiH > 60) lexiH = 60; break;
            case "lexiq": lexiQuant = int.Parse(v); if (lexiQuant < 1) lexiQuant = 1; break;
            case "lexifocus": lexiFocus = int.Parse(v); if (lexiFocus < 0) lexiFocus = 0; if (lexiFocus > 1) lexiFocus = 1; break;
            case "seedAt": seedAt = int.Parse(v); break;
            case "frozenLimit": frozenLimit = int.Parse(v); break;
            case "stopAtStage": stopAtStage = int.Parse(v); break;
            case "pinMult": pinMult = v == "1" || v == "true"; break;
            case "frameLock": frameLock = v == "1" || v == "true"; break;
            case "readEvery": readEvery = int.Parse(v); break;
            case "bulletWin": bulletWin = int.Parse(v); break;
            case "unthrottle": unthrottle = v == "1" || v == "true"; break;
            case "fps": fpsTarget = int.Parse(v); break;
            case "paceSleep": paceSleep = int.Parse(v); break;
            case "paceDebug": paceDebug = v == "1" || v == "true"; break;
            case "gapW": gapW = int.Parse(v); break;
            case "gapMinDeg": gapMinDeg = float.Parse(v); break;
            case "harvestW": pv3HarvestW = float.Parse(v); break;
            case "grazeW": pv3GrazeW = float.Parse(v); break;
            case "noCurve": noCurve = v == "1" || v == "true"; break;
            case "noDeathbomb": noDeathbomb = v == "1" || v == "true"; break;
            case "noLasers": noLasers = v == "1" || v == "true"; break;
            case "salog": salogOn = (v == "1" || v == "true") ? 1 : 0; break;
            case "saldump": salDumpEvery = int.Parse(v); break;
            case "salogDepth": salogDepth = int.Parse(v); if (salogDepth < 2) salogDepth = 2; if (salogDepth > 600) salogDepth = 600; break;
            default: Console.WriteLine("UNKNOWN_PARAM " + k); return;
        }
    }

    static string ParamString()
    {
        return "focusDist=" + focusDist + " focusPolicy=" + focusPolicy + " speedWinW=" + speedWinW + " polySegs=" + polySegs + " polyLen=" + polyLen + " polyBeam=" + polyBeam + " polySeal=" + polySeal + " polyRobust=" + polyRobust + " polyFilter=" + polyFilter + " sel17=" + sel17 + " predK=" + predK + " readEvery=" + readEvery + " bulletWin=" + bulletWin + " aimPursuit=" + aimPursuit + " bulletMaxIdx=" + bulletMaxIdx + " polyAliveW=" + polyAliveW + " polyAliveSegs=" + polyAliveSegs + " polyAliveSegLen=" + polyAliveSegLen + " planH=" + planH + " planG=" + planG + " planMode=" + planMode + " planExact=" + planExact + " planEvery=" + planEvery + " bottomMargin=" + bottomMargin
            + " deathbombTicks=" + deathbombTicks + " lookahead=" + lookahead
            + " playerHalf=" + playerHalf + " pHalf=" + pHalf + " pHalfLive=" + pHalfLive + " horizon=" + horizon
            + " minX=" + minX + " maxX=" + maxX + " minY=" + minY + " maxY=" + maxY
            + " homeX=" + homeX + " homeY=" + homeY
            + " collectGate=" + collectGate + " seedAt=" + seedAt
            + " frozenLimit=" + frozenLimit + " stopAtStage=" + stopAtStage
            + " pinMult=" + (pinMult ? 1 : 0) + " frameLock=" + (frameLock ? 1 : 0)
            + " unthrottle=" + (unthrottle ? 1 : 0) + " fps=" + fpsTarget + " paceSleep=" + paceSleep + " paceDebug=" + (paceDebug ? 1 : 0) + " gapW=" + gapW + " gapMinDeg=" + gapMinDeg + " noCurve=" + (noCurve ? 1 : 0) + " aimMode=" + aimMode + " ttW=" + ttW + " persistW=" + persistW + " reverseW=" + reverseW + " spawnVel=" + spawnVel + " wallClamp=" + wallClamp
            + " noDeathbomb=" + (noDeathbomb ? 1 : 0) + " noLasers=" + (noLasers ? 1 : 0)
            + " noFocus=" + (noFocus ? 1 : 0) + " noFire=" + (noFire ? 1 : 0) + " noBomb=" + (noBomb ? 1 : 0)
            + " hotW=" + hotW + " hotMin=" + hotMin + " hotMode=" + hotMode + " hotHalf=" + hotHalfFrames
            + " aimW=" + aimW + " bossLog=" + bossLogEvery
            + " noBombK=" + noBombK + " aimSkip=" + aimSkipStage
            + " salog=" + salogOn + " salogDepth=" + salogDepth
            + " lexi=" + lexiRoll + " lexih=" + lexiH + " lexiq=" + lexiQuant + " lexifocus=" + lexiFocus + " lexim2=" + lexiM2
            + " plannerv2=" + (usePlannerV2 ? 1 : 0) + " pv2h=" + pv2H
            + " plannerv3=" + (usePlannerV3 ? 1 : 0) + " pv3h=" + pv3H + " pv3w=" + pv3BeamW
            + " gameinput=" + (gameInputAddr == 0 ? "0" : gameInputAddr.ToString("X")) + " readEvery=" + readEvery + " skip=" + skipOn;
    }

    // ---- offline verification of the pacer's timing machinery (doc 82) ----
    // The pacer can only be tested against the real game on the next batch, but its timing
    // loop (sleep + spin to a deadline) is measurable right now, with no game involved.
    // This answers the only question that matters for the change: can we hit N Hz precisely?
    static void PaceSelfTest(string[] args)
    {
        int target = 144;
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--pacetest") int.TryParse(args[i + 1], out target);
        if (target <= 0) target = 144;
        long period = Stopwatch.Frequency / target;
        Console.WriteLine("PACETEST target=" + target + " periodTicks=" + period
            + " (periodMs=" + (period * 1000.0 / Stopwatch.Frequency).ToString("F3") + ")");
        timeBeginPeriod(1);
        // warm-up so the first samples do not carry scheduler noise
        for (int w = 0; w < 20; w++)
        {
            long d = Stopwatch.GetTimestamp() + period;
            long m = (d - Stopwatch.GetTimestamp()) * 1000 / Stopwatch.Frequency;
            if (m > 2) Thread.Sleep((int)(m - 1));
            while (Stopwatch.GetTimestamp() < d) Thread.SpinWait(20);
        }
        int N = 500;
        long t0 = Stopwatch.GetTimestamp();
        long next = t0 + period;
        double sumLate = 0, maxLate = 0, sumEarly = 0;
        for (int i = 0; i < N; i++)
        {
            long now = Stopwatch.GetTimestamp();
            if (next < now) next = now;                     // never accumulate debt
            long remMs = (next - now) * 1000 / Stopwatch.Frequency;
            if (remMs > 2) Thread.Sleep((int)(remMs - 1));
            while (Stopwatch.GetTimestamp() < next) Thread.SpinWait(20);
            long done = Stopwatch.GetTimestamp();
            double lateMs = (done - next) * 1000.0 / Stopwatch.Frequency;
            if (lateMs > 0) { sumLate += lateMs; if (lateMs > maxLate) maxLate = lateMs; }
            else sumEarly += -lateMs;
            next += period;
        }
        double secs = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
        Console.WriteLine(string.Format(
            "PACETEST achievedHz={0:F2} errVsTarget={1:F3}Hz  meanLateMs={2:F3} maxLateMs={3:F3} meanEarlyMs={4:F3}  slots={5}",
            N / secs, N / secs - target, sumLate / N, maxLate, sumEarly / N, N));
        Console.WriteLine("PACETEST note: timeBeginPeriod(1) is active, so Thread.Sleep(1) == ~1 ms.");
        timeEndPeriod(1);
    }

    // ---- offline verification of the pacer's ORDERING (doc 84) ----
    // The in-game measurement showed decPerFrame=0.549 at fps=144 with the first ordering: the game
    // kept running during the bot's read+decide (0.47 ms) and so produced ~1.8 frames per slot.
    // The fix freezes it right after ONE produced frame. This test replays both orderings against a
    // synthetic producer running at the game's unthrottled rate (~2200 fps) and counts frames per
    // slot - no game required, fully reproducible.
    static int simPause = 1;
    static long simCounter = 0;

    static void PaceOrderTest(string[] args)
    {
        int target = 144, gameFps = 2200, slots = 400;
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--pacetest2") int.TryParse(args[i + 1], out target);
        if (target <= 0) target = 144;
        long period = Stopwatch.Frequency / target;
        long frameTicks = Stopwatch.Frequency / gameFps;
        long workTicks = (long)(0.00047 * Stopwatch.Frequency);   // measured workMs = 0.47

        Console.WriteLine("PACEORDER target=" + target + "Hz simulatedGame=" + gameFps + "fps workMs=0.47 slots=" + slots);
        var prod = new Thread(delegate ()
        {
            long next = 0;
            while (true)
            {
                if (Volatile.Read(ref simPause) != 0) { next = 0; continue; }
                long now = Stopwatch.GetTimestamp();
                if (next == 0) next = now + frameTicks;
                if (now >= next) { simCounter++; next += frameTicks; if (next < now) next = now + frameTicks; }
            }
        });
        prod.IsBackground = true;
        prod.Start();
        Thread.Sleep(200);   // let the producer settle

        foreach (bool newOrder in new bool[] { false, true })
        {
            Volatile.Write(ref simPause, 1); Thread.Sleep(50);
            long c0 = Interlocked.Read(ref simCounter);
            long t0 = Stopwatch.GetTimestamp();
            long nextSlot = t0 + period;
            for (int i = 0; i < slots; i++)
            {
                long now = Stopwatch.GetTimestamp();
                if (nextSlot < now) nextSlot = now;
                if (newOrder)
                {
                    Volatile.Write(ref simPause, 0);                  // 1. let it run
                    long c = Interlocked.Read(ref simCounter);
                    long spinEnd = now + (period / 2);
                    while (Interlocked.Read(ref simCounter) == c && Stopwatch.GetTimestamp() < spinEnd) Thread.SpinWait(20);
                    Volatile.Write(ref simPause, 1);                  // 2. freeze right after ONE frame
                    long w = Stopwatch.GetTimestamp() + workTicks;     // 3. work on a frozen game
                    while (Stopwatch.GetTimestamp() < w) Thread.SpinWait(20);
                }
                else
                {
                    Volatile.Write(ref simPause, 0);                  // 1. let it run ...
                    long w = Stopwatch.GetTimestamp() + workTicks;     //    ... during the work (the bug)
                    while (Stopwatch.GetTimestamp() < w) Thread.SpinWait(20);
                    Volatile.Write(ref simPause, 1);                  // 2. freeze for the rest of the slot
                    while (Stopwatch.GetTimestamp() < nextSlot) Thread.SpinWait(20);
                    Volatile.Write(ref simPause, 0);                  // 3. run again, wait for a frame
                    long c = Interlocked.Read(ref simCounter);
                    long spinEnd = Stopwatch.GetTimestamp() + (period / 2);
                    while (Interlocked.Read(ref simCounter) == c && Stopwatch.GetTimestamp() < spinEnd) Thread.SpinWait(20);
                    Volatile.Write(ref simPause, 1);
                }
                while (Stopwatch.GetTimestamp() < nextSlot) Thread.SpinWait(20);
                nextSlot += period;
                if (nextSlot < Stopwatch.GetTimestamp()) nextSlot = Stopwatch.GetTimestamp();
            }
            double secs = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;
            long produced = Interlocked.Read(ref simCounter) - c0;
            Console.WriteLine(string.Format(
                "PACEORDER {0,-3} slots={1} produced={2} framesPerSlot={3:F3} achievedHz={4:F1} decPerFrame={5:F3}",
                newOrder ? "new" : "old", slots, produced, (double)produced / slots, slots / secs, (double)slots / produced));
        }
        Volatile.Write(ref simPause, 1);
    }

    // ---- offline verification of the WAKE COST hypothesis (doc 86) ----
    // In-game, a paced run showed decMs=1.10 vs 0.22 unpaced while readMs was unchanged: the
    // pure-CPU decision burst right after Thread.Sleep ran ~5x slower. Hypothesis: sleeping lets
    // the core drop into a low-power state, so the wake-up burst runs at a reduced frequency.
    // This measures an IDENTICAL fixed CPU workload after (a) a sleep-based wait and (b) a
    // spin-based wait, with no game involved.
    static void PaceWakeTest(string[] args)
    {
        int target = 144, slots = 400;
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--pacetest3") int.TryParse(args[i + 1], out target);
        if (target <= 0) target = 144;
        // MUST raise the timer resolution first: without it Thread.Sleep has ~15.6 ms granularity
        // and this test would measure that instead of the pacer. (The first version forgot it.)
        timeBeginPeriod(1);
        long period = Stopwatch.Frequency / target;
        var buf = new float[8192];
        for (int i = 0; i < buf.Length; i++) buf[i] = i * 0.001f;
        Console.WriteLine("PACEWAKE target=" + target + "Hz slots=" + slots + " workload=8192-float sweep x24");

        foreach (bool useSleep in new bool[] { true, false })
        {
            for (int w = 0; w < 30; w++) { WakeWork(buf); }          // warm up this mode
            long sumWork = 0, sumLoop = 0;
            long next = Stopwatch.GetTimestamp() + period;
            for (int i = 0; i < slots; i++)
            {
                long now = Stopwatch.GetTimestamp();
                if (next < now) next = now;
                long remMs = (next - now) * 1000 / Stopwatch.Frequency;
                if (useSleep && remMs > 2) Thread.Sleep((int)(remMs - 1));
                while (Stopwatch.GetTimestamp() < next) Thread.SpinWait(20);
                long w0 = Stopwatch.GetTimestamp();
                WakeWork(buf);                                        // the "decision burst"
                sumWork += Stopwatch.GetTimestamp() - w0;
                sumLoop += Stopwatch.GetTimestamp() - (next - period);
                next += period;
                if (next < Stopwatch.GetTimestamp()) next = Stopwatch.GetTimestamp();
            }
            Console.WriteLine(string.Format(
                "PACEWAKE {0,-5} meanWorkMs={1:F3} meanLoopMs={2:F3}   (identical workload in both modes)",
                useSleep ? "sleep" : "spin",
                sumWork / (double)slots * 1000.0 / Stopwatch.Frequency,
                sumLoop / (double)slots * 1000.0 / Stopwatch.Frequency));
        }
    }

    static float WakeWork(float[] buf)
    {
        float acc = 0f;
        for (int r = 0; r < 24; r++)
            for (int i = 0; i < buf.Length; i++)
                acc += buf[i] * 1.0009765625f - acc * 0.0001220703125f;
        return acc;
    }

    // ================= ③ K 环形/扩散弹幕"穿缝"：目标驱动的缝检测器（doc 88） =================
    // 为什么不能靠"最大化存活时间"：在环型弹幕里，环外看起来最安全（存活时间最长），
    // 而正确打法是【朝缝走并穿过去】—— 两者负相关（doc 80 的 K 条已经写死这一点）。
    // 所以这里显式解出"缝在哪"，再给"朝缝对齐的方向"加分，让行为由目标驱动而不是由存活涌现。
    //
    // 这是软加分（像 polyAliveW），不是硬约束：硬约束在这套目标函数上出过多次
    // "平凡最优解"事故（d=0 camping、层守卫崩塌，见 doc 76/77），软加分可以失败而只是不起作用。
    static int gapW = 0;              // 朝缝对齐的加分权重；0=关闭（默认关闭，A/B 才开）
    static int gapRMin = 24;          // 环带内半径 px
    static int gapRMax = 140;         // 环带外半径 px
    static int gapBins = 360;         // 角度分辨率：360 格 = 1°/格（细到能准确膨胀弹体角半径）
    static float gapMinDeg = 10f;     // 判定为"可穿"的最小【净空】角宽。注意：自机判定点只有 ~1.65px 宽（pHalf=0.825），在 100px 处张角仅 ~0.94°，所以真正的瓶颈不是缝太窄，而是 8 方向 45° 间隔瞄不准 17° 的缝（doc 80 的 K 条）——阈值只需排除"看起来像缝其实过不去"的假缝。
    static int[] gapOcc = null;
    static bool gapFound = false;
    static float gapWidthDeg = 0f, gapUx = 0f, gapUy = 0f;

    // 在自机周围 [gapRMin,gapRMax] 环带内统计弹幕角占用，返回最大的连续空角缝。
    static bool FindRingGap(float px, float py)
    {
        gapFound = false; gapWidthDeg = 0f; gapUx = 0f; gapUy = 0f;
        if (gapOcc == null) gapOcc = new int[gapBins];
        for (int b = 0; b < gapBins; b++) gapOcc[b] = 0;
        float binRad = (float)(2.0 * Math.PI / gapBins);
        int inAnn = 0;
        for (int i = 0; i < nBullets; i++)
        {
            float dx = bullets[i].x - px, dy = bullets[i].y - py;
            float r = (float)Math.Sqrt(dx * dx + dy * dy);
            if (r < gapRMin || r > gapRMax) continue;
            if (r < 1f) r = 1f;
            float ang = (float)Math.Atan2(dy, dx);
            if (ang < 0f) ang += (float)(2.0 * Math.PI);
            // 按弹体角半径膨胀：缝必须容得下自机，不能只看弹心
            float halfR = bullets[i].hw > 0f ? bullets[i].hw : 4f;
            int hb = (int)Math.Ceiling((float)Math.Atan(halfR / r) / binRad);
            if (hb < 1) hb = 1;
            int c = (int)(ang / binRad);
            for (int k = -hb; k <= hb; k++) gapOcc[((c + k) % gapBins + gapBins) % gapBins] = 1;
            inAnn++;
        }
        if (inAnn < 4) return false;                  // 弹幕太少，不构成"环"
        int bestLen = 0, bestStart = 0, run = 0, runStart = 0;
        for (int i = 0; i < gapBins * 2; i++)
        {
            if (gapOcc[i % gapBins] == 0)
            {
                if (run == 0) runStart = i;
                run++;
                if (run > bestLen) { bestLen = run; bestStart = runStart; }
            }
            else run = 0;
            if (bestLen >= gapBins) break;            // 整圈空
        }
        if (bestLen > gapBins) bestLen = gapBins;
        gapWidthDeg = bestLen * (360f / gapBins);
        if (gapWidthDeg < gapMinDeg) return false;
        int startBin = bestStart % gapBins;
        float midAng = ((startBin + bestLen * 0.5f) % gapBins) * binRad;
        gapUx = (float)Math.Cos(midAng); gapUy = (float)Math.Sin(midAng);
        gapFound = true;
        return true;
    }

    // 方向 d（DIRX/DIRY，y 向下）与"朝缝"单位向量的对齐度，负值截断为 0
    static float GapAlign(int d)
    {
        if (!gapFound || d <= 0) return 0f;
        float dot = DIRX[d] * gapUx + DIRY[d] * gapUy;
        return dot > 0f ? dot : 0f;
    }

    // Offline check of the P6a hotspot infrastructure (no game needed): window lookup,
    // penalty shape, and the --p plumbing. Run with --hottest.
    static void HotSelfTest()
    {
        int fail = 0;
        hotW = 1f; hotMode = 0; hotMin = 24f; hotHalfFrames = 240;
        for (int i = 0; i < HOT_FS.Length; i++)
        {
            if (HotIdFor(HOT_STAGE[i], HOT_FS[i]) != i) { Console.WriteLine("FAIL centre " + i); fail++; }
            if (HotIdFor(HOT_STAGE[i], HOT_FS[i] + hotHalfFrames) != i) { Console.WriteLine("FAIL edge in " + i); fail++; }
            if (HotIdFor(HOT_STAGE[i], HOT_FS[i] + hotHalfFrames + 1) == i) { Console.WriteLine("FAIL edge out " + i); fail++; }
            if (HotIdFor(HOT_STAGE[i], HOT_FS[i] - hotHalfFrames - 1) == i) { Console.WriteLine("FAIL edge out lo " + i); fail++; }
            if (HotIdFor(HOT_STAGE[i] + 1, HOT_FS[i]) == i) { Console.WriteLine("FAIL stage " + i); fail++; }
        }
        if (HotIdFor(1, 1000) != -1) { Console.WriteLine("FAIL idle"); fail++; }
        int a = -1, c = -1;
        for (int i = 0; i < HOT_KIND.Length; i++)
        { if (a < 0 && HOT_KIND[i] == 1) a = i; if (c < 0 && HOT_KIND[i] == 2) c = i; }
        float midY = (minY + maxY) * 0.5f;
        float pWall = HotPenalty(a, minX + 1f, midY);
        float pMid = HotPenalty(a, minX + hotMin * 0.5f, midY);
        float pFree = HotPenalty(a, minX + hotMin + 5f, midY);
        if (!(pWall < pMid && pMid < 0f && pFree == 0f)) { Console.WriteLine("FAIL shape " + pWall + " " + pMid + " " + pFree); fail++; }
        if (HotPenalty(c, minX + 1f, midY) != 0f) { Console.WriteLine("FAIL kind2"); fail++; }
        // the penalty must be capped by hotW and linear in the missing distance
        if (Math.Abs(HotPenalty(a, minX, midY) - (-hotW * hotMin)) > 1e-3f) { Console.WriteLine("FAIL linear"); fail++; }
        SetParam("hotW=2.5"); SetParam("hotMin=30"); SetParam("hotMode=1"); SetParam("hotHalf=180");
        if (hotW != 2.5f || hotMin != 30f || hotMode != 1 || hotHalfFrames != 180) { Console.WriteLine("FAIL params"); fail++; }
        if (ParamString().IndexOf("hotW=2.5") < 0) { Console.WriteLine("FAIL paramstring"); fail++; }
        // with hotW back to 0 the whole feature must be invisible
        hotW = 0f; hotMode = 0;
        if (HotIdFor(HOT_STAGE[2], HOT_FS[2]) != -1) { Console.WriteLine("FAIL disabled"); fail++; }
        if (HotPenalty(2, minX, midY) != 0f) { Console.WriteLine("FAIL disabled pen"); fail++; }
        hotMin = 24f; hotHalfFrames = 240;
        Console.WriteLine("HOTTEST " + (fail == 0 ? "PASS" : "FAIL") + " cases=" + (HOT_FS.Length * 5 + 9) + " fails=" + fail);
    }

    // Offline check of the doc-110 policy knobs: the bomb-less margin and the per-stage
    // aim skip. Run with --policytest. No game needed.
    static void PolicySelfTest()
    {
        int fail = 0;
        noBombK = 1f; bottomMargin = 46f;
        if (BmEffective(3f) != 46f) { Console.WriteLine("FAIL k1 full"); fail++; }
        if (BmEffective(0f) != 46f) { Console.WriteLine("FAIL k1 empty"); fail++; }
        SetParam("noBombK=1.5");
        if (Math.Abs(BmEffective(3f) - 46f) > 1e-4f) { Console.WriteLine("FAIL k15 stocked"); fail++; }
        if (Math.Abs(BmEffective(0f) - 69f) > 1e-4f) { Console.WriteLine("FAIL k15 empty"); fail++; }
        bottomMargin = 90f;
        if (Math.Abs(BmEffective(0f) - 135f) > 1e-4f) { Console.WriteLine("FAIL k15 bm90"); fail++; }
        // a multiplier below 1 must never be able to narrow the band
        SetParam("noBombK=0.5");
        if (Math.Abs(BmEffective(0f) - 90f) > 1e-4f) { Console.WriteLine("FAIL k05 ignored"); fail++; }
        SetParam("noBombK=1");
        if (BmEffective(0f) != 90f) { Console.WriteLine("FAIL reset"); fail++; }
        // aim skip is a single stage id, 0 = never
        SetParam("aimSkip=4");
        if (aimSkipStage != 4) { Console.WriteLine("FAIL skip parse"); fail++; }
        if (ParamString().IndexOf("aimSkip=4") < 0) { Console.WriteLine("FAIL skip paramstring"); fail++; }
        if (ParamString().IndexOf("noBombK=1") < 0) { Console.WriteLine("FAIL nobomb paramstring"); fail++; }
        SetParam("aimSkip=0");
        if (aimSkipStage != 0) { Console.WriteLine("FAIL skip reset"); fail++; }
        bottomMargin = 46f;
        Console.WriteLine("POLICYTEST " + (fail == 0 ? "PASS" : "FAIL") + " cases=9 fails=" + fail);
    }

    // Offline check of the P2 boss read layer (no game needed): pointer plausibility,
    // coordinate sanity, aim weight shape, spell frame arithmetic, --p plumbing.
    static void BossSelfTest()
    {
        int fail = 0;
        Action<string, bool> chk = delegate (string name, bool ok)
        {
            if (!ok) { Console.WriteLine("FAIL " + name); fail++; }
        };
        // [1] pointer gate: reject 0, kernel range, misaligned; accept a normal heap address
        chk("ptr null", !BossPtrPlausible(0u));
        chk("ptr low", !BossPtrPlausible(0x100u));
        chk("ptr misaligned", !BossPtrPlausible(0x03456002u));
        chk("ptr kernel", !BossPtrPlausible(0xFFFF0000u));
        chk("ptr ok", BossPtrPlausible(0x03456000u));
        chk("ptr ok hi", BossPtrPlausible(0x7FFE0000u));
        // [2] coordinate gate: NaN/Inf/huge rejected, off-screen fly-in allowed
        chk("coord nan", !BossCoordOk(float.NaN, 100f));
        chk("coord inf", !BossCoordOk(100f, float.PositiveInfinity));
        chk("coord huge", !BossCoordOk(1e9f, 100f));
        chk("coord flyin", BossCoordOk(-150f, 80f));
        chk("coord field", BossCoordOk(192f, 96f));
        // [3] aim weight: 0 disables, linear in distance, monotone, sign is a penalty
        chk("aim off", AimPenalty(0f, 10f, 300f) == 0f);
        chk("aim on axis", AimPenalty(10f, 192f, 192f) == 0f);
        chk("aim linear", Math.Abs(AimPenalty(10f, 192f, 292f) - (-10f)) < 1e-4f);
        chk("aim monotone", AimPenalty(10f, 100f, 192f) > AimPenalty(10f, 50f, 192f));
        chk("aim negative", AimPenalty(10f, 0f, 192f) < 0f);
        // [4] spell frames: exact countdown, can be negative if the timer already fired
        chk("spell 600", SpellFrames(600, 0) == 600);
        chk("spell mid", SpellFrames(1800, 1200) == 600);
        chk("spell over", SpellFrames(600, 640) == -40);
        // [5] --p plumbing and default-off guarantee
        chk("aim default off", aimW == 0f);
        SetParam("aimW=7.5"); SetParam("bossLog=120");
        chk("aim param", aimW == 7.5f);
        chk("bossLog param", bossLogEvery == 120);
        chk("paramstring", ParamString().IndexOf("aimW=7.5") >= 0);
        aimW = 0f;
        Console.WriteLine("BOSSTEST " + (fail == 0 ? "PASS" : "FAIL") + " cases=23 fails=" + fail);
    }

    static void GapSelfTest()
    {
        Console.WriteLine("== GapSelfTest  gapBins=" + gapBins + " r=[" + gapRMin + "," + gapRMax + "] minDeg=" + gapMinDeg + " ==");
        int pass = 0, fail = 0;
        Action<string, bool> chk = delegate (string name, bool ok)
        {
            Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + name);
            if (ok) pass++; else fail++;
        };
        // 环上均匀布弹：角度 a(度)，半径 r
        Action<int, int, float> ring = delegate (int stepDeg, int skipLo, float r)
        {
            nBullets = 0;
            for (int a = 0; a < 360; a += stepDeg)
            {
                if (a >= skipLo && a < skipLo + 30) continue;      // 挖 30° 的缝
                bullets[nBullets].x = 192f + r * (float)Math.Cos(a * Math.PI / 180.0);
                bullets[nBullets].y = 384f + r * (float)Math.Sin(a * Math.PI / 180.0);
                bullets[nBullets].hw = 4f; bullets[nBullets].hh = 4f;
                bullets[nBullets].vx = 0f; bullets[nBullets].vy = 0f;
                bullets[nBullets].ex = 0; nBullets++;
            }
        };
        // [1] 5° 密环 + 挖 30° 缝：应找到，缝宽≥阈值，方向指向缺口
        ring(5, 90, 80f);
        bool f1 = FindRingGap(192f, 384f);
        float wantUx = (float)Math.Cos(105 * Math.PI / 180.0), wantUy = (float)Math.Sin(105 * Math.PI / 180.0);
        float dot1 = gapUx * wantUx + gapUy * wantUy;
        chk("密环挖 30 度(净空约 24 度) -> 找到缝 (found=" + f1 + " width=" + gapWidthDeg.ToString("F0") + "deg)",
            f1 && gapWidthDeg >= 20f && dot1 > 0.95f);
        // [2] 完整密环：不应找到缝
        ring(5, -9999, 80f);
        bool f2 = FindRingGap(192f, 384f);
        chk("完整密环 -> 无缝 (found=" + f2 + " width=" + gapWidthDeg.ToString("F0") + "deg)", !f2);
        // [3] 只挖 10°（一个格）：低于阈值，不应找到
        ring(5, 90, 80f); nBullets = 0;
        for (int a = 0; a < 360; a += 5) { if (a == 90) continue;
            bullets[nBullets].x = 192f + 80f * (float)Math.Cos(a * Math.PI / 180.0);
            bullets[nBullets].y = 384f + 80f * (float)Math.Sin(a * Math.PI / 180.0);
            bullets[nBullets].hw = 4f; bullets[nBullets].hh = 4f; bullets[nBullets].ex = 0; nBullets++; }
        bool f3 = FindRingGap(192f, 384f);
        chk("只挖 10 度(净空约 4 度) -> 不算可穿 (found=" + f3 + " width=" + gapWidthDeg.ToString("F0") + "deg)", !f3);
        // [4] 无弹幕：不得假阳性
        nBullets = 0;
        bool f4 = FindRingGap(192f, 384f);
        chk("无弹幕 -> 无缝", !f4);
        // [5] 全在环带外：不得假阳性
        ring(5, 90, 300f);
        bool f5 = FindRingGap(192f, 384f);
        chk("弹幕全在环带外(300px) -> 无缝", !f5);
        // [6] 对齐度：缝在正上方时，方向 1(上) 应最高、方向 2(下) 应为 0
        ring(5, 250, 80f);                   // 缝中心 ≈ 265°（向上偏左）
        FindRingGap(192f, 384f);
        chk("朝缝对齐度: up=" + GapAlign(1).ToString("F2") + " down=" + GapAlign(2).ToString("F2") + " (up>0, down=0)",
            GapAlign(1) > 0f && GapAlign(2) == 0f);
        nBullets = 0;
        Console.WriteLine("GAPTST PASS=" + pass + " FAIL=" + fail);
    }

    // ================= 离线裁决器（oracle）：时空可达 DP =================
    // 语义与游戏一致：每帧末对"自机点"做一次离散碰撞测试（子弹矩形按 pHalf 膨胀）。
    // 于是可行集可以精确前推：
    //     R_{t+1} = { clamp(p + v(u)) : p ∈ R_t, u ∈ U }  \  危险(t+1)
    // 三件套输出：survive（能撑几帧）、vol[t]=|R_t|（可选性体积）、以及第一次为空的帧。
    // 用途：死亡审计（"这一帧到底有没有活路"）与规划器的秒级离线 A/B。
    static float oraQ = 2f;                 // 桶/像素（0.5 px 一格）
    static int oraGw, oraGh, oraGCw, oraGCh;
    static int[] oraGen;                    // 每桶的帧戳（去重）
    static float[] oraFx, oraFy;            // 桶内保存的精确坐标
    static int[] oraLA, oraLB;              // 活跃桶列表（双缓冲）
    static int[] oraGCnt, oraGOff, oraGFill, oraGItem;
    static int oraGenStamp;
    static float[] oraBX, oraBY, oraBEx, oraBEy;
    static bool[] oraBLive;
    static int oraAimN;
    const float ORA_CELL = 12f;
    static int oraSweep = 1;
    static Enm[] oraLc = new Enm[512]; static int oraNLc = 0;   // 本帧激光链（视为静止）
    static Enm[] oraEn = new Enm[256]; static int oraNEn = 0;   // 本帧敌机（视为静止）
    const int ORA_CAP = MAX_BULLETS + 1 + 800;   // 1=连续扫掠（保守，默认） 0=仅端点（游戏离散真值，可隧穿）

    static void OraAlloc()
    {
        oraGw = (int)((maxX - minX) * oraQ) + 1;
        oraGh = (int)((maxY - minY) * oraQ) + 1;
        oraGCw = (int)((maxX - minX) / ORA_CELL) + 3;
        oraGCh = (int)((maxY - minY) / ORA_CELL) + 3;
        int nb = oraGw * oraGh, gc = oraGCw * oraGCh;
        if (oraGen == null || oraGen.Length < nb)
        {
            oraGen = new int[nb];
            oraFx = new float[nb];
            oraFy = new float[nb];
            oraLA = new int[nb];
            oraLB = new int[nb];
        }
        if (oraGCnt == null || oraGCnt.Length < gc)
        {
            oraGCnt = new int[gc]; oraGOff = new int[gc + 1];
            oraGFill = new int[gc]; oraGItem = new int[400000];
        }
        if (oraBX == null || oraBX.Length < ORA_CAP)
        {
            oraBX = new float[ORA_CAP]; oraBY = new float[ORA_CAP];
            oraBEx = new float[ORA_CAP]; oraBEy = new float[ORA_CAP];
            oraBLive = new bool[ORA_CAP];
        }
    }
    static int OraCellX(float x)
    {
        int c = (int)((x - (minX - ORA_CELL)) / ORA_CELL);
        if (c < 0) c = 0; else if (c >= oraGCw) c = oraGCw - 1;
        return c;
    }
    static int OraCellY(float y)
    {
        int c = (int)((y - (minY - ORA_CELL)) / ORA_CELL);
        if (c < 0) c = 0; else if (c >= oraGCh) c = oraGCh - 1;
        return c;
    }
    static int OraBkt(float x, float y)
    {
        int ix = (int)Math.Floor((x - minX) * oraQ);
        int iy = (int)Math.Floor((y - minY) * oraQ);
        if (ix < 0) ix = 0; else if (ix >= oraGw) ix = oraGw - 1;
        if (iy < 0) iy = 0; else if (iy >= oraGh) iy = oraGh - 1;
        return iy * oraGw + ix;
    }
    // 子弹在 t 帧的位置与是否可致命（生成中弹按真机制：sp 帧内不可致命且按 vmul 漂移）
    static void OraPos(ref Blt b, int t, out float x, out float y, out bool live)
    {
        x = b.x; y = b.y; live = true;
        if (b.sp > 0)
        {
            float spf = (float)b.sp;
            if ((float)t < spf)
            {
                live = false;
                x += b.vx * b.vmul * t; y += b.vy * b.vmul * t;
            }
            else
            {
                x += b.vx * b.vmul * spf + b.vx * (t - spf);
                y += b.vy * b.vmul * spf + b.vy * (t - spf);
            }
        }
        else { x += b.vx * t; y += b.vy * t; }
    }
    // 把"本帧静止"的盒子（激光链、敌机体）写进同一套原始数组
    static int OraAddStatic(Enm[] a, int na, int tot)
    {
        for (int i = 0; i < na && tot < ORA_CAP; i++)
        {
            float x = a[i].x, y = a[i].y, hw = a[i].hw, hh = a[i].hh;
            if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(hw) || float.IsNaN(hh)) continue;
            if (hw <= 0f || hh <= 0f) continue;
            oraBX[tot] = x; oraBY[tot] = y;
            oraBEx[tot] = hw + pHalf; oraBEy[tot] = hh + pHalf;
            oraBLive[tot] = true;
            if (x + oraBEx[tot] < minX - 40f || x - oraBEx[tot] > maxX + 40f) oraBLive[tot] = false;
            else if (y + oraBEy[tot] < minY - 40f || y - oraBEy[tot] > maxY + 40f) oraBLive[tot] = false;
            tot++;
        }
        return tot;
    }
    static void OraBuildFrame(Blt[] bs, int n, int t)
    {
        int gc = oraGCw * oraGCh;
        for (int i = 0; i < gc; i++) oraGCnt[i] = 0;
        oraAimN = 0;
        int tot = 0;
        for (int i = 0; i < n && tot < ORA_CAP; i++)
        {
            float x, y; bool live;
            OraPos(ref bs[i], t, out x, out y, out live);
            oraBX[tot] = x; oraBY[tot] = y;
            float padx = 0f, pady = 0f;
            if (oraSweep != 0)
            {
                padx = 0.5f * Math.Abs(bs[i].vx * bs[i].vmul);
                pady = 0.5f * Math.Abs(bs[i].vy * bs[i].vmul);
            }
            oraBEx[tot] = bs[i].hw + pHalf + padx; oraBEy[tot] = bs[i].hh + pHalf + pady;
            oraBLive[tot] = live;
            if ((bs[i].ex & 0x80) != 0) oraAimN++;
            if (live)
            {
                if (x + oraBEx[tot] < minX - 40f || x - oraBEx[tot] > maxX + 40f) { oraBLive[tot] = false; }
                else if (y + oraBEy[tot] < minY - 40f || y - oraBEy[tot] > maxY + 40f) { oraBLive[tot] = false; }
            }
            tot++;
        }
        tot = OraAddStatic(oraLc, oraNLc, tot);
        tot = OraAddStatic(oraEn, oraNEn, tot);
        for (int i = 0; i < tot; i++)
        {
            if (!oraBLive[i]) continue;
            int a0 = OraCellX(oraBX[i] - oraBEx[i]), a1 = OraCellX(oraBX[i] + oraBEx[i]);
            int b0 = OraCellY(oraBY[i] - oraBEy[i]), b1 = OraCellY(oraBY[i] + oraBEy[i]);
            for (int cy = b0; cy <= b1; cy++)
                for (int cx = a0; cx <= a1; cx++) oraGCnt[cy * oraGCw + cx]++;
        }
        int acc = 0;
        for (int c = 0; c < gc; c++) { oraGOff[c] = acc; oraGFill[c] = acc; acc += oraGCnt[c]; }
        oraGOff[gc] = acc;
        for (int i = 0; i < tot; i++)
        {
            if (!oraBLive[i]) continue;
            int cx0 = OraCellX(oraBX[i] - oraBEx[i]), cx1 = OraCellX(oraBX[i] + oraBEx[i]);
            int cy0 = OraCellY(oraBY[i] - oraBEy[i]), cy1 = OraCellY(oraBY[i] + oraBEy[i]);
            for (int cy = cy0; cy <= cy1; cy++)
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int c = cy * oraGCw + cx;
                    oraGItem[oraGFill[c]++] = i;
                }
        }
    }
    static bool OraHit(float x, float y)
    {
        int c = OraCellY(y) * oraGCw + OraCellX(x);
        for (int k = oraGOff[c]; k < oraGOff[c + 1]; k++)
        {
            int i = oraGItem[k];
            if (!oraBLive[i]) continue;
            float dx = x - oraBX[i], dy = y - oraBY[i];
            if (dx <= oraBEx[i] && dx >= -oraBEx[i] && dy <= oraBEy[i] && dy >= -oraBEy[i]) return true;
        }
        return false;
    }
    // 独立的逐帧判定（直接算位置，绕过粗格），供暴力穷举交叉验证
    static bool OraHitAt(Blt[] bs, int n, float x, float y, int t)
    {
        for (int i = 0; i < n; i++)
        {
            float bx, by; bool live;
            OraPos(ref bs[i], t, out bx, out by, out live);
            if (!live) continue;
            if (Math.Abs(x - bx) <= bs[i].hw + pHalf && Math.Abs(y - by) <= bs[i].hh + pHalf) return true;
        }
        return false;
    }
    // 返回"最多能撑几帧"（0 = 起手即死；T = 撑满）
    static int OraRun(float px0, float py0, Blt[] bs, int n, int T, out int[] vol)
    {
        OraAlloc();
        vol = new int[T + 1];
        OraBuildFrame(bs, n, 0);
        if (OraHit(px0, py0)) { vol[0] = 0; return 0; }
        int stamp = ++oraGenStamp;
        int na = 0;
        int b0 = OraBkt(px0, py0);
        oraGen[b0] = stamp; oraFx[b0] = px0; oraFy[b0] = py0;
        oraLA[na++] = b0; vol[0] = 1;
        for (int t = 0; t < T; t++)
        {
            OraBuildFrame(bs, n, t + 1);
            stamp = ++oraGenStamp;
            int nb2 = 0;
            for (int ai = 0; ai < na; ai++)
            {
                int a = oraLA[ai];
                float x = oraFx[a], y = oraFy[a];
                for (int d = 0; d < 9; d++)
                {
                    for (int fi = 0; fi < 2; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                        float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                        float nx = x + vx, ny = y + vy;
                        if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
                        if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
                        int b = OraBkt(nx, ny);
                        if (oraGen[b] == stamp) continue;
                        if (OraHit(nx, ny)) continue;
                        oraGen[b] = stamp; oraFx[b] = nx; oraFy[b] = ny;
                        oraLB[nb2++] = b;
                    }
                }
            }
            if (nb2 == 0) return t;
            int[] tmp = oraLA; oraLA = oraLB; oraLB = tmp;
            na = nb2; vol[t + 1] = na;
        }
        return T;
    }
    // 暴力穷举（无去重、无粗格）：小 H 下的真值
    static int OraBruteRec(Blt[] bs, int n, float x, float y, int t, int H)
    {
        if (t >= H) return H;
        int best = t;
        for (int d = 0; d < 9; d++)
        {
            for (int fi = 0; fi < 2; fi++)
            {
                float spd = (fi == 1) ? focusSpeed : playerSpeed;
                float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                float nx = x + vx, ny = y + vy;
                if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
                if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
                if (OraHitAt(bs, n, nx, ny, t + 1)) continue;
                int r = OraBruteRec(bs, n, nx, ny, t + 1, H);
                if (r > best) best = r;
                if (best >= H) return best;
            }
        }
        return best;
    }
    static int OraBrute(Blt[] bs, int n, float px0, float py0, int H)
    {
        if (OraHitAt(bs, n, px0, py0, 0)) return 0;
        return OraBruteRec(bs, n, px0, py0, 0, H);
    }
    static Blt OraMkBlt(float x, float y, float vx, float vy, float hw, float hh)
    {
        Blt b;
        b.x = x; b.y = y; b.vx = vx; b.vy = vy;
        b.hw = hw; b.hh = hh; b.vmul = 1f; b.sp = 0; b.ex = 0; b.st = 1; b.slot = -1; b.cid = -1; b.grazed = 0;
        return b;
    }
    // ---- 反向可达集 A_t：从 t 出发能撑满 T 帧的位置集合 ----
    // A_T = 第 T 帧的安全格；A_t = { p : p 在第 t 帧安全，且 ∃u, clamp(p+v(u)) ∈ A_{t+1} }。
    // 与正向 DP 互补：正向回答"从这里最多撑几帧"，反向回答"这一帧的位置是否已经没救"。
    static byte[][] oraA;
    static int[] OraBack(Blt[] bs, int n, int T, out int[] volb)
    {
        OraAlloc();
        int nbk = oraGw * oraGh;
        if (oraA == null || oraA.Length < T + 1 || oraA[0].Length < nbk)
        {
            oraA = new byte[T + 1][];
            for (int i = 0; i <= T; i++) oraA[i] = new byte[nbk];
        }
        for (int i = 0; i <= T; i++) Array.Clear(oraA[i], 0, nbk);
        volb = new int[T + 1];
        // 逐帧安全掩码：先把每帧的子弹网格建好，再对每格中心做一次判定
        for (int t = T; t >= 0; t--)
        {
            OraBuildFrame(bs, n, t);
            byte[] m = oraA[t];
            if (t == T)
            {
                int c = 0;
                for (int iy = 0; iy < oraGh; iy++)
                {
                    float y = minY + (iy + 0.5f) / oraQ;
                    for (int ix = 0; ix < oraGw; ix++)
                    {
                        float x = minX + (ix + 0.5f) / oraQ;
                        if (!OraHit(x, y)) { m[iy * oraGw + ix] = 1; c++; }
                    }
                }
                volb[t] = c;
                continue;
            }
            byte[] nxt = oraA[t + 1];
            int cnt = 0;
            for (int iy = 0; iy < oraGh; iy++)
            {
                float y = minY + (iy + 0.5f) / oraQ;
                int row = iy * oraGw;
                for (int ix = 0; ix < oraGw; ix++)
                {
                    float x = minX + (ix + 0.5f) / oraQ;
                    if (OraHit(x, y)) continue;
                    bool ok = false;
                    for (int d = 0; d < 9 && !ok; d++)
                    {
                        for (int fi = 0; fi < 2 && !ok; fi++)
                        {
                            float spd = (fi == 1) ? focusSpeed : playerSpeed;
                            float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                            float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                            float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                            float nx = x + vx, ny = y + vy;
                            if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
                            if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
                            int qb = OraBkt(nx, ny);
                            if (nxt[qb] != 0) ok = true;
                        }
                    }
                    if (ok) { m[row + ix] = 1; cnt++; }
                }
            }
            volb[t] = cnt;
        }
        return volb;
    }
    static bool OraInA0(float x, float y)
    {
        return oraA[0][OraBkt(x, y)] != 0;
    }

    // ================= 场记（salog）：死亡前 N 帧场景环形缓冲 =================
    static int salogOn = 0;
    static int salogDepth = 120;
    static int salogDumps = 0;
    // M7（doc131）：最近一次 SalogTick 实际写入的循环帧号。SalogDump 在帧首调用、
    // 而 SalogTick 在帧尾，故 dump 时 f 这一槽还没写，旧的 (f - k) 会读到 f-cap 的过期槽。
    static int slLastF = -1;
    static int salogCool = 0;
    // doc145 续：定期 dump（不依赖死亡）。>0 时每 salDumpEvery 游戏帧、且当前帧有激光原始结构时 dump 一次。
    static int salDumpEvery = 0;
    static int[] slFs, slStage, slNb;
    static float[] slPx, slPy;
    static float[] slB;     // depth * (MAX_BULLETS+1) * 7  (x,y,vx,vy,hw,hh,vmul)
    static int[] slSp;      // depth * (MAX_BULLETS+1)
    static float[] slL;     // depth * 512 * 4  (x,y,hw,hh) 激光链
    static int[] slNL;
    static float[] slE;     // depth * 256 * 6  (x,y,hw,hh,vx,vy) 敌机
    static int[] slNE;
    const int SL_LMAX = 512, SL_EMAX = 256;
    static int[] slEx;      // depth * (MAX_BULLETS+1)
    // doc127（B1/B2, 2026-11-21）：每帧状态量。salog 过去只存位置+弹幕，离线因此无法可靠切出
    // "死前活着的帧"（位置静止 != 死亡，见 doc126 §4 两次失败），也不知道那一刻是否无敌/刚放雷/
    // boss 血多少。slSt 每帧 20 个 float：
    //   0 lives 1 bombs 2 bombsUsed 3 deaths 4 power 5 playerState 6 respawnTimer
    //   7 borderState 8 borderInvuln 9 bossOk 10 bossLife 11 bossMaxLife 12 spellIdx
    //   13 spellActive 14 spellFrames 15 score 16 graze 17 bossX 18 bossY 19 spare
    static float[] slSt;
    const int SL_ST = 20;
    const int SL_STRIDE = 7;

    // Stage2②（doc144）：salog 增记激光原始结构体（R 行）。旧 L 行只是 512 格近似
    // （半厚 w/2+1.5 过厚 2.4 倍、SPAWNING 期被当成整条致命），离线无法复原真实
    // state/flags/timer；R 行存全字段，回放里可重跑 LexLaserStep 得到与线上同源的盒子。
    static float[] slR;     // depth * MAX_LASERS * 16 raw fields
    static int[] slNR;
    const int SL_RSTRIDE = 16;
    static int repLegacyCells = 0;    // --replegacycells：回放用 R 行重建旧 512 格模型（回归用）
    static int repLegacyJudge = 0;    // --replegacyjudge：判死仍用旧 L 格（回归用）
    static int repRawFrames = 0;
    static long repRawLasers = 0;

    static void SalogAlloc()
    {
        int cap = salogDepth + 2;
        if (slFs == null || slFs.Length < cap)
        {
            slFs = new int[cap]; slStage = new int[cap]; slNb = new int[cap];
            slPx = new float[cap]; slPy = new float[cap];
            slSt = new float[cap * SL_ST];
        }
        int nb = cap * (MAX_BULLETS + 1);
        if (slB == null || slB.Length < nb * SL_STRIDE)
        {
            slB = new float[nb * SL_STRIDE];
            slSp = new int[nb];
            slEx = new int[nb];
        }
        if (slL == null || slL.Length < cap * SL_LMAX * 4)
        {
            slL = new float[cap * SL_LMAX * 4];
            slNL = new int[cap];
            slE = new float[cap * SL_EMAX * 6];
            slNE = new int[cap];
        }

        if (slR == null || slR.Length < cap * MAX_LASERS * SL_RSTRIDE)
        {
            slR = new float[cap * MAX_LASERS * SL_RSTRIDE];
            slNR = new int[cap];
        }
    }

    // 每帧调用（在 ReadBullets/ReadState 之后）：写入环形槽
    static void SalogTick(int f, GameState gs)
    {
        if (salogOn == 0) return;
        SalogAlloc();
        int i = f % (salogDepth + 2);
        slFs[i] = gs.framesThisStage; slStage[i] = gs.stage;
        slPx[i] = gs.px; slPy[i] = gs.py;
        {
            int so = i * SL_ST;
            slSt[so] = gs.lives; slSt[so + 1] = gs.bombs; slSt[so + 2] = gs.bombsUsed;
            slSt[so + 3] = gs.deaths; slSt[so + 4] = gs.power;
            slSt[so + 5] = gs.playerState; slSt[so + 6] = gs.respawnTimer;
            slSt[so + 7] = gs.borderState; slSt[so + 8] = gs.borderInvuln;
            slSt[so + 9] = gs.bossOk ? 1 : 0; slSt[so + 10] = gs.bossLife; slSt[so + 11] = gs.bossMaxLife;
            slSt[so + 12] = gs.spellIdx; slSt[so + 13] = gs.spellActive ? 1 : 0; slSt[so + 14] = gs.spellFrames;
            slSt[so + 15] = gs.score; slSt[so + 16] = gs.graze;
            slSt[so + 17] = gs.bossX; slSt[so + 18] = gs.bossY;
        }
        int n = nBullets; if (n > MAX_BULLETS) n = MAX_BULLETS;
        slNb[i] = n;
        int baseI = i * (MAX_BULLETS + 1);
        for (int k = 0; k < n; k++)
        {
            Blt b = bullets[k];
            int o = (baseI + k) * SL_STRIDE;
            slB[o] = b.x; slB[o + 1] = b.y; slB[o + 2] = b.vx; slB[o + 3] = b.vy;
            slB[o + 4] = b.hw; slB[o + 5] = b.hh; slB[o + 6] = b.vmul;
            slSp[baseI + k] = b.sp; slEx[baseI + k] = b.ex;
        }
        int nl = nLaserCells; if (nl > SL_LMAX) nl = SL_LMAX;
        slNL[i] = nl;
        for (int k = 0; k < nl; k++)
        {
            int o = (i * SL_LMAX + k) * 4;
            slL[o] = laserCells[k].x; slL[o + 1] = laserCells[k].y;
            slL[o + 2] = laserCells[k].hw; slL[o + 3] = laserCells[k].hh;
        }
        int ne = nEnemies; if (ne > SL_EMAX) ne = SL_EMAX;
        slNE[i] = ne;
        for (int k = 0; k < ne; k++)
        {
            int o = (i * SL_EMAX + k) * 6;
            slE[o] = enemies[k].x; slE[o + 1] = enemies[k].y;
            slE[o + 2] = enemies[k].hw; slE[o + 3] = enemies[k].hh;
            slE[o + 4] = enemies[k].vx; slE[o + 5] = enemies[k].vy;
        }

        int nrz = nLzRaw; if (nrz > MAX_LASERS) nrz = MAX_LASERS;
        slNR[i] = nrz;
        for (int k = 0; k < nrz; k++)
        {
            LexLzRaw r = lzRaw[k];
            int o = (i * MAX_LASERS + k) * SL_RSTRIDE;
            slR[o] = r.state; slR[o + 1] = r.flags; slR[o + 2] = r.timer;
            slR[o + 3] = r.startTime; slR[o + 4] = r.hitboxStartTime; slR[o + 5] = r.duration;
            slR[o + 6] = r.endTime; slR[o + 7] = r.hitboxEndTime;
            slR[o + 8] = r.speed; slR[o + 9] = r.posx; slR[o + 10] = r.posy; slR[o + 11] = r.angle;
            slR[o + 12] = r.startOffset; slR[o + 13] = r.endOffset; slR[o + 14] = r.startLength; slR[o + 15] = r.width;
        }
        slLastF = f;   // M7：本帧槽已写满，dump 以它为窗口右端
    }

    static void SalogDump(int f, GameState gs, string path)
    {
        if (salogOn == 0) return;
        if (salogCool > 0) return;
        SalogAlloc();
        int cap = salogDepth + 2;
        // M7（doc131）：窗口右端用最近一次成功 Tick 的帧号，而不是本帧 f（本帧槽尚未写入）。
        int fEnd = slLastF; if (fEnd < 0) fEnd = f;
        int cnt = fEnd < salogDepth ? fEnd : salogDepth;
        salogDumps++;
        salogCool = 60;
        using (System.IO.StreamWriter w = new System.IO.StreamWriter(path))
        {
            w.WriteLine("SALOG 1");
            w.WriteLine("META stage=" + gs.stage + " depth=" + salogDepth + " frames=" + cnt + " deathFs=" + gs.framesThisStage);
            for (int k = cnt - 1; k >= 0; k--)
            {
                int fi = (fEnd - k) % cap; if (fi < 0) fi += cap;
                int n = slNb[fi]; int baseI = fi * (MAX_BULLETS + 1);
                w.WriteLine("F t=" + (cnt - 1 - k) + " fs=" + slFs[fi] + " p=" + slPx[fi].ToString("F2") + "," + slPy[fi].ToString("F2") + " nb=" + n + StTok(fi));
                for (int b = 0; b < n; b++)
                {
                    int o = (baseI + b) * SL_STRIDE;
                    w.WriteLine("B " + slB[o].ToString("F3") + " " + slB[o + 1].ToString("F3") + " "
                        + slB[o + 2].ToString("F4") + " " + slB[o + 3].ToString("F4") + " "
                        + slB[o + 4].ToString("F3") + " " + slB[o + 5].ToString("F3") + " "
                        + slB[o + 6].ToString("F3") + " " + slSp[baseI + b] + " " + slEx[baseI + b]);
                }
                int nl = slNL[fi];
                for (int b = 0; b < nl; b++)
                {
                    int o = (fi * SL_LMAX + b) * 4;
                    w.WriteLine("L " + slL[o].ToString("F3") + " " + slL[o + 1].ToString("F3") + " "
                        + slL[o + 2].ToString("F3") + " " + slL[o + 3].ToString("F3"));
                }
                int ne = slNE[fi];
                for (int b = 0; b < ne; b++)
                {
                    int o = (fi * SL_EMAX + b) * 6;
                    w.WriteLine("E " + slE[o].ToString("F3") + " " + slE[o + 1].ToString("F3") + " "
                        + slE[o + 2].ToString("F3") + " " + slE[o + 3].ToString("F3") + " "
                        + slE[o + 4].ToString("F4") + " " + slE[o + 5].ToString("F4"));
                }
                int nrz = slNR[fi];
                for (int b = 0; b < nrz; b++)
                {
                    int o = (fi * MAX_LASERS + b) * SL_RSTRIDE;
                    w.WriteLine("R " + b + " " + ((int)slR[o]) + " " + ((int)slR[o + 1]) + " " + ((int)slR[o + 2])
                        + " " + ((int)slR[o + 3]) + " " + ((int)slR[o + 4]) + " " + ((int)slR[o + 5])
                        + " " + ((int)slR[o + 6]) + " " + ((int)slR[o + 7])
                        + " " + slR[o + 8].ToString("F5") + " " + slR[o + 9].ToString("F3") + " " + slR[o + 10].ToString("F3")
                        + " " + slR[o + 11].ToString("F6") + " " + slR[o + 12].ToString("F3") + " " + slR[o + 13].ToString("F3")
                        + " " + slR[o + 14].ToString("F3") + " " + slR[o + 15].ToString("F3"));
                }
            }
            w.WriteLine("END");
        }
        if (log != null) log.WriteLine("SALOG_DUMP " + path + " frames=" + cnt + " n=" + salogDumps);
    }

    // ---------------- 离线复盘：读 salog，判断每一帧"还有没有救" ----------------
    // doc127：B1/B2 新增的每帧状态（旧 salog 没有这些 token，hasState 保持 0，行为与旧版一致）
    struct SlFrame
    {
        public float px, py; public int fs, nb; public Blt[] bs; public Enm[] ls; public Enm[] en;
        public int st, rt, lv, bm, bu, dt, pw, bst, bi, bo, bl, bmx, si, sa, sf, sc, gz, hasState;
        public float bx, by;
        public LexLzRaw[] rz; public int nrz;
    }
    static SlFrame[] SlLoad(string path, out int nf, out int stage)
    {
        string[] lines = System.IO.File.ReadAllLines(path);
        nf = 0; stage = -1;
        SlFrame[] fr = new SlFrame[8192];
        int cur = -1, bidx = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string s = lines[i];
            if (s.StartsWith("META"))
            {
                int p = s.IndexOf("stage=");
                if (p > 0) stage = int.Parse(s.Substring(p + 6).Split(' ')[0]);
            }
            else if (s.StartsWith("F "))
            {
                SlFrame x = new SlFrame();
                string[] tok = s.Split(' ');
                int nb = 0;
                for (int k = 1; k < tok.Length; k++)
                {
                    if (tok[k].StartsWith("fs=")) x.fs = int.Parse(tok[k].Substring(3));
                    else if (tok[k].StartsWith("nb=")) nb = int.Parse(tok[k].Substring(3));
                    else if (tok[k].StartsWith("p="))
                    {
                        string[] xy = tok[k].Substring(2).Split(',');
                        x.px = float.Parse(xy[0], System.Globalization.CultureInfo.InvariantCulture);
                        x.py = float.Parse(xy[1], System.Globalization.CultureInfo.InvariantCulture);
                    }
                    else SlTok(ref x, tok[k]);
                }
                x.nb = nb;
                x.bs = (nb > 0) ? new Blt[nb] : new Blt[0];
                x.ls = new Enm[SL_LMAX];
                x.en = new Enm[SL_EMAX];
                if (nf < fr.Length) { fr[nf] = x; cur = nf; nf++; bidx = 0; }
            }
            else if (s.StartsWith("B ") && cur >= 0 && bidx < fr[cur].bs.Length)
            {
                string[] tok = s.Split(' ');
                Blt b = new Blt();
                b.x = float.Parse(tok[1], System.Globalization.CultureInfo.InvariantCulture);
                b.y = float.Parse(tok[2], System.Globalization.CultureInfo.InvariantCulture);
                b.vx = float.Parse(tok[3], System.Globalization.CultureInfo.InvariantCulture);
                b.vy = float.Parse(tok[4], System.Globalization.CultureInfo.InvariantCulture);
                b.hw = float.Parse(tok[5], System.Globalization.CultureInfo.InvariantCulture);
                b.hh = float.Parse(tok[6], System.Globalization.CultureInfo.InvariantCulture);
                b.vmul = float.Parse(tok[7], System.Globalization.CultureInfo.InvariantCulture);
                b.sp = int.Parse(tok[8]); b.ex = (ushort)int.Parse(tok[9]); b.st = 1;
                fr[cur].bs[bidx++] = b;
            }
            else if (s.StartsWith("L ") && cur >= 0)
            {
                string[] tok = s.Split(' ');
                Enm e; int k = 0;
                while (k < SL_LMAX && fr[cur].ls[k].hw != 0f) k++;
                if (k < SL_LMAX)
                {
                    e.x = float.Parse(tok[1], System.Globalization.CultureInfo.InvariantCulture);
                    e.y = float.Parse(tok[2], System.Globalization.CultureInfo.InvariantCulture);
                    e.hw = float.Parse(tok[3], System.Globalization.CultureInfo.InvariantCulture);
                    e.hh = float.Parse(tok[4], System.Globalization.CultureInfo.InvariantCulture);
                    e.vx = 0f; e.vy = 0f;
                    fr[cur].ls[k] = e;
                }
            }
            else if (s.StartsWith("R ") && cur >= 0)
            {
                string[] tok = s.Split(' ');
                if (tok.Length >= 18)
                {
                    if (fr[cur].rz == null) fr[cur].rz = new LexLzRaw[MAX_LASERS];
                    if (fr[cur].nrz < MAX_LASERS)
                    {
                        LexLzRaw r;
                        r.inUse = true;
                        r.state = int.Parse(tok[2]); r.flags = int.Parse(tok[3]); r.timer = int.Parse(tok[4]);
                        r.startTime = int.Parse(tok[5]); r.hitboxStartTime = int.Parse(tok[6]);
                        r.duration = int.Parse(tok[7]); r.endTime = int.Parse(tok[8]); r.hitboxEndTime = int.Parse(tok[9]);
                        r.speed = float.Parse(tok[10], System.Globalization.CultureInfo.InvariantCulture);
                        r.posx = float.Parse(tok[11], System.Globalization.CultureInfo.InvariantCulture);
                        r.posy = float.Parse(tok[12], System.Globalization.CultureInfo.InvariantCulture);
                        r.angle = float.Parse(tok[13], System.Globalization.CultureInfo.InvariantCulture);
                        r.startOffset = float.Parse(tok[14], System.Globalization.CultureInfo.InvariantCulture);
                        r.endOffset = float.Parse(tok[15], System.Globalization.CultureInfo.InvariantCulture);
                        r.startLength = float.Parse(tok[16], System.Globalization.CultureInfo.InvariantCulture);
                        r.width = float.Parse(tok[17], System.Globalization.CultureInfo.InvariantCulture);
                        r.angVel = 0f; r.vx = 0f; r.vy = 0f; r.vOmega = 0f;
                        fr[cur].rz[fr[cur].nrz] = r; fr[cur].nrz++;
                    }
                }
            }
            else if (s.StartsWith("E ") && cur >= 0)
            {
                string[] tok = s.Split(' ');
                Enm e; int k = 0;
                while (k < SL_EMAX && fr[cur].en[k].hw != 0f) k++;
                if (k < SL_EMAX)
                {
                    e.x = float.Parse(tok[1], System.Globalization.CultureInfo.InvariantCulture);
                    e.y = float.Parse(tok[2], System.Globalization.CultureInfo.InvariantCulture);
                    e.hw = float.Parse(tok[3], System.Globalization.CultureInfo.InvariantCulture);
                    e.hh = float.Parse(tok[4], System.Globalization.CultureInfo.InvariantCulture);
                    e.vx = float.Parse(tok[5], System.Globalization.CultureInfo.InvariantCulture);
                    e.vy = float.Parse(tok[6], System.Globalization.CultureInfo.InvariantCulture);
                    fr[cur].en[k] = e;
                }
            }
        }
        return fr;
    }

    static bool SlDoomedAt(SlFrame[] fr, int k, int W, out int survive)
    {
        int[] vol;
        survive = OraRun(fr[k].px, fr[k].py, fr[k].bs, fr[k].bs.Length, W, out vol);
        return survive < W;
    }

    // 把第 k 帧的激光链/敌机装进 oracle 上下文
    static int SlSetCtx(SlFrame[] fr, int k)
    {
        int nl = 0, ne = 0;
        if (fr[k].ls != null) for (int i = 0; i < fr[k].ls.Length; i++) { if (fr[k].ls[i].hw > 0f && nl < oraLc.Length) oraLc[nl++] = fr[k].ls[i]; }
        if (fr[k].en != null) for (int i = 0; i < fr[k].en.Length; i++) { if (fr[k].en[i].hw > 0f && ne < oraEn.Length) oraEn[ne++] = fr[k].en[i]; }
        oraNLc = nl; oraNEn = ne;
        return nl + ne;
    }
    // --oraclefile <path>：对场记做死亡审计
    // 批量审计目录下所有场记，输出一行一个场景 + 汇总
    static void OraAuditDir(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        OraAlloc();
        int nScene = 0, nAvoid = 0, nSkip = 0, nDoomed = 0; long totMs = 0;
        System.Diagnostics.Stopwatch all = System.Diagnostics.Stopwatch.StartNew();
        Console.WriteLine("SCENE,tag,stage,frames,statics,svAll,horizon,avoidable,doomedFrom,ms");
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            string low = p.ToLowerInvariant();
            if (!low.EndsWith(".salog") && !low.EndsWith(".txt")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); }
            catch (Exception ex) { Console.WriteLine("ERR " + p + " " + ex.Message); nSkip++; continue; }
            if (nf < 2) { nSkip++; continue; }
            int nstat = SlSetCtx(fr, 0);
            int horizon = nf - 1;
            int[] vol;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int svAll = OraRun(fr[0].px, fr[0].py, fr[0].bs, fr[0].bs.Length, horizon, out vol);
            sw.Stop();
            bool avoid = svAll >= horizon;
            int firstDoomed = -1;
            for (int k = 0; k < nf && firstDoomed < 0; k += 2)
            {
                int h = nf - 1 - k; if (h > 40) h = 40;
                if (h < 1) h = 1;
                int[] v2;
                SlSetCtx(fr, k);
                if (OraRun(fr[k].px, fr[k].py, fr[k].bs, fr[k].bs.Length, h, out v2) < h) firstDoomed = k;
            }
            nScene++; if (avoid) nAvoid++; else nDoomed++;
            totMs += sw.ElapsedMilliseconds;
            Console.WriteLine("SCENE," + System.IO.Path.GetFileName(p) + "," + stage + "," + nf + "," + nstat
                + "," + svAll + "," + horizon + "," + (avoid ? 1 : 0) + "," + firstDoomed + "," + sw.ElapsedMilliseconds);
        }
        all.Stop();
        Console.WriteLine("DIR_SUMMARY dir=" + dir + " scenes=" + nScene + " avoidable=" + nAvoid + " unavoidable=" + nDoomed
            + " skipped=" + nSkip + " avoidRate=" + (nScene > 0 ? (100.0 * nAvoid / nScene).ToString("F1") : "n/a")
            + "% wallMs=" + all.ElapsedMilliseconds);
    }
    static void OraFileAudit(string path)
    {
        int nf, stage;
        SlFrame[] fr = SlLoad(path, out nf, out stage);
        if (nf < 2) { Console.WriteLine("SALOG empty " + path); return; }
        OraAlloc();
        int nstat = SlSetCtx(fr, 0);
        Console.WriteLine("AUDIT file=" + path + " stage=" + stage + " frames=" + nf + " statics_at_k0=" + nstat);
        // 全窗口裁决：从第 0 帧出发，存在能活满整段的轨迹吗？
        {
            int[] volT;
            SlSetCtx(fr, 0);
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int svAll = OraRun(fr[0].px, fr[0].py, fr[0].bs, fr[0].bs.Length, nf - 1, out volT);
            sw.Stop();
            Console.WriteLine("WINDOW survive_from_k0=" + svAll + "/" + (nf - 1) + " ms=" + sw.ElapsedMilliseconds
                + (svAll >= nf - 1 ? "  AVOIDABLE" : "  UNAVOIDABLE"));
        }
        int firstDoomed = -1;
        for (int k = 0; k < nf; k += 2)
        {
            int horizon = nf - 1 - k; if (horizon > 30) horizon = 30;
            if (horizon < 1) horizon = 1;
            int[] vol;
            SlSetCtx(fr, k);
            int sv = OraRun(fr[k].px, fr[k].py, fr[k].bs, fr[k].bs.Length, horizon, out vol);
            bool doomed = sv < horizon;
            if (doomed && firstDoomed < 0) firstDoomed = k;
            if (doomed || k >= nf - 12)
                Console.WriteLine("  k=" + k + " fs=" + fr[k].fs + " nb=" + fr[k].nb + " p=(" + fr[k].px.ToString("F1") + "," + fr[k].py.ToString("F1") + ")"
                    + " survive=" + sv + "/" + horizon + (doomed ? "  DOOMED" : ""));
        }
        if (firstDoomed < 0) Console.WriteLine("VERDICT avoidable (no doomed frame found)");
        else Console.WriteLine("VERDICT doomed_from_k=" + firstDoomed + " frames_before_end=" + (nf - 1 - firstDoomed));
    }


    // ==== 时间展开裁决（v2，2026-11-02）=====================================
    // 旧 --oracledir 的缺陷：整段窗口只用"起始那一帧"的子弹集合，靠常速外推模拟未来。
    // 东方弹幕是逐帧生成的，2 秒窗口里新生成的子弹它一个都看不见 ⇒ 系统性过于乐观
    // （实测 p7b 的 7/7 场景都判"可避免"，而 bot 明明死了）。
    // 这里改成：第 t 步换成"录下来的第 k0+t 帧"的真实子弹/激光/敌机，不外推、不猜生成。
    // 这是"如果当时看得见未来"的全知下界 —— 判"当时是不是还有活路"的正确口径。
    static int OraRunSeq(SlFrame[] fr, int k0, int T, out int[] vol)
    {
        OraAlloc();
        if (k0 < 0) k0 = 0;
        if (k0 + T > fr.Length - 1) T = fr.Length - 1 - k0;
        if (T < 0) T = 0;
        vol = new int[T + 1];
        SlSetCtx(fr, k0);
        OraBuildFrame(fr[k0].bs, fr[k0].bs.Length, 0);
        float px0 = fr[k0].px, py0 = fr[k0].py;
        if (OraHit(px0, py0)) { vol[0] = 0; return 0; }
        int stamp = ++oraGenStamp;
        int na = 0;
        int b0 = OraBkt(px0, py0);
        oraGen[b0] = stamp; oraFx[b0] = px0; oraFy[b0] = py0;
        oraLA[na++] = b0; vol[0] = 1;
        for (int t = 0; t < T; t++)
        {
            int k = k0 + t + 1;
            SlSetCtx(fr, k);
            OraBuildFrame(fr[k].bs, fr[k].bs.Length, 0);
            stamp = ++oraGenStamp;
            int nb2 = 0;
            for (int ai = 0; ai < na; ai++)
            {
                int a = oraLA[ai];
                float x = oraFx[a], y = oraFy[a];
                for (int d = 0; d < 9; d++)
                {
                    for (int fi = 0; fi < 2; fi++)
                    {
                        float spd = (fi == 1) ? focusSpeed : playerSpeed;
                        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                        float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                        float nx = x + vx, ny = y + vy;
                        if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
                        if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
                        int b = OraBkt(nx, ny);
                        if (oraGen[b] == stamp) continue;
                        if (OraHit(nx, ny)) continue;
                        oraGen[b] = stamp; oraFx[b] = nx; oraFy[b] = ny;
                        oraLB[nb2++] = b;
                    }
                }
            }
            if (nb2 == 0) return t;
            int[] tmp = oraLA; oraLA = oraLB; oraLB = tmp;
            na = nb2; vol[t + 1] = na;
        }
        return T;
    }

    // 录下来的自机轨迹本身，在同一套判定下第几帧算撞（-1 = 整段都不撞）
    // 这个值是模型的"自证"：如果它给的 -1 而游戏里真的死了，就说明模型漏了致死源
    static int SlTraceHit(SlFrame[] fr)
    {
        for (int t = 0; t < fr.Length; t++)
        {
            SlSetCtx(fr, t);
            OraBuildFrame(fr[t].bs, fr[t].bs.Length, 0);
            if (OraHit(fr[t].px, fr[t].py)) return t;
        }
        return -1;
    }
    static void OraSeqAuditFile(string path)
    {
        int nf, stage;
        SlFrame[] fr = SlLoad(path, out nf, out stage);
        if (nf < 2) { Console.WriteLine("SALOG empty " + path); return; }
        OraAlloc();
        System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
        int[] vol;
        int sv = OraRunSeq(fr, 0, nf - 1, out vol);
        sw.Stop();
        int nb0 = fr[0].nb, nb1 = fr[nf - 1].nb;
        int th = SlTraceHit(fr);
        Console.WriteLine("SEQ file=" + System.IO.Path.GetFileName(path) + " stage=" + stage + " frames=" + nf
            + " nb0=" + nb0 + " nbEnd=" + nb1 + " spawn=" + (nb1 - nb0)
            + " seqSurvive=" + sv + "/" + (nf - 1) + (sv >= nf - 1 ? "  SEQUIVABLE" : "  SEQDOOMED")
            + " traceHitK=" + th + " ms=" + sw.ElapsedMilliseconds);
        // 逐帧可达集大小（体积曲线：>0 且越来越小 = 空间在被封死）
        Console.Write("  vol=");
        for (int t = 0; t < vol.Length; t += 10) Console.Write(vol[t] + " ");
        Console.WriteLine();
    }
    static void OraSeqAuditDir(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        OraAlloc();
        int nScene = 0, nAvoid = 0, nSkip = 0, nModelMiss = 0; long totMs = 0;
        System.Diagnostics.Stopwatch all = System.Diagnostics.Stopwatch.StartNew();
        Console.WriteLine("SEQ,file,stage,frames,nb0,nbEnd,spawn,seqSv,horizon,seqAvoid,traceHit,ms");
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            string low = p.ToLowerInvariant();
            if (!low.EndsWith(".salog") && !low.EndsWith(".txt")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); }
            catch (Exception ex) { Console.WriteLine("ERR " + p + " " + ex.Message); nSkip++; continue; }
            if (nf < 2) { nSkip++; continue; }
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            int[] vol;
            int sv = OraRunSeq(fr, 0, nf - 1, out vol);
            int th = SlTraceHit(fr);
            sw.Stop();
            bool avoid = sv >= nf - 1;
            nScene++; if (avoid) nAvoid++;
            if (th < 0) nModelMiss++;
            totMs += sw.ElapsedMilliseconds;
            Console.WriteLine("SEQ," + System.IO.Path.GetFileName(p) + "," + stage + "," + nf + ","
                + fr[0].nb + "," + fr[nf - 1].nb + "," + (fr[nf - 1].nb - fr[0].nb) + ","
                + sv + "," + (nf - 1) + "," + (avoid ? 1 : 0) + "," + th + "," + sw.ElapsedMilliseconds);
        }
        all.Stop();
        Console.WriteLine("SEQ_SUMMARY dir=" + dir + " scenes=" + nScene + " seqAvoidable=" + nAvoid
            + " seqDoomed=" + (nScene - nAvoid) + " skipped=" + nSkip + " modelMiss=" + nModelMiss
            + " avoidRate=" + (nScene > 0 ? (100.0 * nAvoid / nScene).ToString("F1") : "n/a")
            + "% wallMs=" + all.ElapsedMilliseconds);
    }


    // 预警时间：死亡前 90/60/30 帧各起一次"还能不能活接下来 30 帧"（全知、逐帧真实弹幕）
    static void OraSeqWarn(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        OraAlloc();
        Console.WriteLine("WARN,file,stage,nbEnd,px,py,edge,sv90,sv60,sv30,ms");
        int n = 0, nDoomed90 = 0, nDoomed30 = 0;
        System.Diagnostics.Stopwatch all = System.Diagnostics.Stopwatch.StartNew();
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            string low = p.ToLowerInvariant();
            if (!low.EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 40) continue;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            // 死亡点：录下来的轨迹第一次撞的那一帧（找不到就用窗口末帧）
            int dk = SlTraceHit(fr);
            if (dk < 0) dk = nf - 1;
            int[] v;
            int s90 = -1, s60 = -1, s30 = -1;
            if (dk - 90 >= 0) s90 = OraRunSeq(fr, dk - 90, 30, out v);
            if (dk - 60 >= 0) s60 = OraRunSeq(fr, dk - 60, 30, out v);
            if (dk - 30 >= 0) s30 = OraRunSeq(fr, dk - 30, 30, out v);
            sw.Stop();
            SlFrame df = fr[dk];
            float ed = Math.Min(Math.Min(df.px - minX, maxX - df.px), Math.Min(df.py - minY, maxY - df.py));
            Console.WriteLine("WARN," + System.IO.Path.GetFileName(p) + "," + stage + "," + df.nb + ","
                + df.px.ToString("F1") + "," + df.py.ToString("F1") + "," + ed.ToString("F1") + ","
                + s90 + "," + s60 + "," + s30 + "," + sw.ElapsedMilliseconds);
            n++;
            if (s90 >= 0 && s90 < 30) nDoomed90++;
            if (s30 >= 0 && s30 < 30) nDoomed30++;
        }
        all.Stop();
        Console.WriteLine("WARN_SUMMARY scenes=" + n + " doomed_at_-90=" + nDoomed90 + " doomed_at_-30=" + nDoomed30
            + " wallMs=" + all.ElapsedMilliseconds + "  (svXX<30 = 活不满接下来 30 帧; -1 = 窗口不够)");
    }


    // 逃逸曲线：从死亡前 R 帧出发，还能不能活到死亡那一帧（T=R，末点就是死点）
    // 输出每个 R 的 survive；第一个 sv<R 的 R 就是"最后一次活路"所在的时间
    static void OraSeqCurve(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        OraAlloc();
        int[] RS = new int[] { 120, 90, 60, 45, 30, 20, 15, 10 };
        Console.Write("CURVE,file,stage");
        for (int i = 0; i < RS.Length; i++) Console.Write(",sv" + RS[i]);
        Console.WriteLine(",ms");
        System.Diagnostics.Stopwatch all = System.Diagnostics.Stopwatch.StartNew();
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 20) continue;
            int dk = SlTraceHit(fr);
            if (dk < 0) dk = nf - 1;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            Console.Write("CURVE," + System.IO.Path.GetFileName(p) + "," + stage);
            for (int i = 0; i < RS.Length; i++)
            {
                int R = RS[i];
                int sv = -1;
                if (dk - R >= 0)
                {
                    int[] v;
                    sv = OraRunSeq(fr, dk - R, R, out v);
                }
                Console.Write("," + sv);
            }
            sw.Stop();
            Console.WriteLine("," + sw.ElapsedMilliseconds);
        }
        all.Stop();
        Console.WriteLine("CURVE_DONE wallMs=" + all.ElapsedMilliseconds);
    }


    // ==== A3：逐帧决策后悔诊断（2026-11-03）================================
    // 反向 DP 只做一次，所有帧共用：
    //   A_t = { 第 t 帧的点位 | 只看录下来的 t..nfEnd 帧真实弹幕，从它出发能撑到第 nfEnd 帧 }
    // 然后逐 k 问：
    //   1) p_k in A_k ?           —— 几何/口径自检（doc115 说 7/7 应全真）
    //   2) p_{k+1} in A_{k+1} ?   —— bot 这一步有没有把自己走进死区（后悔帧）
    //   3) 18 个动作里几个能落进 A_{k+1} —— 当时的决策宽度
    static void OraBackSeqAll(SlFrame[] fr, int nf, int nfEnd, out int[] volb)
    {
        OraAlloc();
        int nbk = oraGw * oraGh;
        if (oraA == null || oraA.Length < nfEnd + 1 || oraA[0].Length < nbk)
        {
            oraA = new byte[nfEnd + 1][];
            for (int i = 0; i <= nfEnd; i++) oraA[i] = new byte[nbk];
        }
        for (int i = 0; i <= nfEnd; i++) Array.Clear(oraA[i], 0, nbk);
        volb = new int[nfEnd + 1];
        for (int t = nfEnd; t >= 0; t--)
        {
            SlSetCtx(fr, t);
            OraBuildFrame(fr[t].bs, fr[t].bs.Length, 0);
            byte[] m = oraA[t];
            int cnt = 0;
            if (t == nfEnd)
            {
                for (int iy = 0; iy < oraGh; iy++)
                {
                    float y = minY + (iy + 0.5f) / oraQ;
                    for (int ix = 0; ix < oraGw; ix++)
                    {
                        float x = minX + (ix + 0.5f) / oraQ;
                        if (!OraHit(x, y)) { m[iy * oraGw + ix] = 1; cnt++; }
                    }
                }
                volb[t] = cnt;
                continue;
            }
            byte[] nxt = oraA[t + 1];
            for (int iy = 0; iy < oraGh; iy++)
            {
                float y = minY + (iy + 0.5f) / oraQ;
                int row = iy * oraGw;
                for (int ix = 0; ix < oraGw; ix++)
                {
                    float x = minX + (ix + 0.5f) / oraQ;
                    if (OraHit(x, y)) continue;
                    bool ok = false;
                    for (int d = 0; d < 9 && !ok; d++)
                    {
                        for (int fi = 0; fi < 2 && !ok; fi++)
                        {
                            float spd = (fi == 1) ? focusSpeed : playerSpeed;
                            float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
                            float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                            float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                            float nx = x + vx, ny = y + vy;
                            if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
                            if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
                            if (nxt[OraBkt(nx, ny)] != 0) ok = true;
                        }
                    }
                    if (ok) { m[row + ix] = 1; cnt++; }
                }
            }
            volb[t] = cnt;
        }
    }
    // 从 p 迈一步（动作 d/fi，clamp 到场地）后的位置
    static void OraStep(float px, float py, int d, int fi, out float nx, out float ny)
    {
        float spd = (fi == 1) ? focusSpeed : playerSpeed;
        float sdg = (fi == 1) ? speedDiagonalFocus : speedDiagonal;
        float vx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
        float vy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
        nx = px + vx; ny = py + vy;
        if (nx < minX) nx = minX; else if (nx > maxX) nx = maxX;
        if (ny < minY) ny = minY; else if (ny > maxY) ny = maxY;
    }

    static void OraRegretDir(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        OraAlloc();
        Console.WriteLine("REGRET,scene,k,fs,gap,nb,nOk,botOk,pInA,px,py,actIdx,actRes");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            // 场记末尾有一帧越环旧帧（fs 倒退）—— 只取单调递增前缀
            int nfMono = 1;
            while (nfMono < nf && fr[nfMono].fs == fr[nfMono - 1].fs + 1) nfMono++;
            int nfEnd = nfMono - 1;
            if (nfEnd < 5) continue;
            string scene = System.IO.Path.GetFileName(p);
            int[] volb;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            OraBackSeqAll(fr, nfMono, nfEnd, out volb);
            sw.Stop();
            int dk = -1;
            for (int t = 0; t < nfMono && dk < 0; t++)
            {
                SlSetCtx(fr, t);
                OraBuildFrame(fr[t].bs, fr[t].bs.Length, 0);
                if (OraHit(fr[t].px, fr[t].py)) dk = t;
            }
            int firstBad = -1, prevOk = -1, nOkAtBad = -1, actAtBad = -1, pInAFail = 0, cntOk = 0;
            int minNOk = 99;
            for (int k = 0; k < nfEnd; k++)
            {
                float px = fr[k].px, py = fr[k].py;
                bool pInA = oraA[k][OraBkt(px, py)] != 0;
                if (!pInA) pInAFail++;
                float qx = fr[k + 1].px, qy = fr[k + 1].py;
                bool botOk = oraA[k + 1][OraBkt(qx, qy)] != 0;
                if (botOk) cntOk++;
                int nOk = 0;
                int bA = -1; float bR = 1e9f;
                for (int d = 0; d < 9; d++)
                {
                    for (int fi3 = 0; fi3 < 2; fi3++)
                    {
                        float nx, ny; OraStep(px, py, d, fi3, out nx, out ny);
                        if (oraA[k + 1][OraBkt(nx, ny)] != 0) nOk++;
                        float rx = nx - qx, ry = ny - qy;
                        float r2 = rx * rx + ry * ry;
                        if (r2 < bR) { bR = r2; bA = d * 2 + fi3; }
                    }
                }
                if (nOk < minNOk) minNOk = nOk;
                if (botOk && firstBad < 0) prevOk = k;
                if (!botOk && firstBad < 0) { firstBad = k; nOkAtBad = nOk; actAtBad = bA; }
                Console.WriteLine("REGRET," + scene + "," + k + "," + fr[k].fs + "," + (nfEnd - k) + ","
                    + fr[k].nb + "," + nOk + "," + (botOk ? 1 : 0) + "," + (pInA ? 1 : 0) + ","
                    + px.ToString("F1") + "," + py.ToString("F1") + "," + bA + "," + Math.Sqrt(bR).ToString("F2"));
            }
            Console.WriteLine("REGRET_SUM," + scene + ",stage=" + stage + ",nfMono=" + nfMono + ",nfEnd=" + nfEnd
                + ",dk=" + dk + ",firstBad=" + firstBad + ",prevOk=" + prevOk + ",nOkAtBad=" + nOkAtBad
                + ",actAtBad=" + actAtBad + ",okFrames=" + cntOk + "/" + nfEnd + ",minNOk=" + minNOk
                + ",pInAFail=" + pInAFail + ",A0cnt=" + volb[0]
                + ",p0InA=" + (oraA[0][OraBkt(fr[0].px, fr[0].py)] != 0 ? 1 : 0) + ",ms=" + sw.ElapsedMilliseconds);
        }
    }

    // 模型标定：把"录下来的轨迹"用不同安全边距去判定，看哪种边距能复现真实死亡帧。
    // 若某边距下"首撞帧"正好落在窗口末尾（游戏确实在这一帧死），说明这套几何是可信的。
    static void OraTraceMargins(string dir)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        float[] MS = new float[] { 0f, 0.5f, 1f, 1.5f, 2f, 3f };
        Console.Write("TRACE,file,stage,nf");
        for (int i = 0; i < MS.Length; i++) Console.Write(",m" + MS[i].ToString("F1"));
        Console.WriteLine(",closest,gapAtClosest");
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            Console.Write("TRACE," + System.IO.Path.GetFileName(p) + "," + stage + "," + nf);
            for (int mi = 0; mi < MS.Length; mi++)
            {
                float m = MS[mi];
                int first = -1;
                for (int t = 0; t < nf && first < 0; t++)
                {
                    float px = fr[t].px, py = fr[t].py;
                    for (int i = 0; i < fr[t].bs.Length; i++)
                    {
                        Blt b = fr[t].bs[i];
                        if (b.hw <= 0f) continue;
                        float ex = b.hw + pHalf + m, ey = b.hh + pHalf + m;
                        if (Math.Abs(px - b.x) <= ex && Math.Abs(py - b.y) <= ey) { first = t; break; }
                    }
                }
                Console.Write("," + first);
            }
            // 全程最近的那一帧与它的余量
            float best = 1e9f; int bk = -1;
            for (int t = 0; t < nf; t++)
            {
                float px = fr[t].px, py = fr[t].py;
                for (int i = 0; i < fr[t].bs.Length; i++)
                {
                    Blt b = fr[t].bs[i];
                    if (b.hw <= 0f) continue;
                    float d = Math.Max(Math.Abs(px - b.x) - b.hw, Math.Abs(py - b.y) - b.hh);
                    if (d < best) { best = d; bk = t; }
                }
            }
            Console.WriteLine("," + bk + "," + best.ToString("F2"));
        }
    }

    static void OraProbeTest()
    {
        OraAlloc();
        for (int c = 0; c < 2; c++)
        {
            float hw = (c == 0) ? 2f : 6f;
            Blt[] bs = new Blt[96];
            int n = 0;
            for (int k = 0; k < 80; k++)
            {
                float a = (float)(k * 2.0 * Math.PI / 80.0);
                bs[n++] = OraMkBlt(192f + (float)Math.Cos(a) * 60f, 300f + (float)Math.Sin(a) * 60f, -(float)Math.Cos(a) * 3.0f, -(float)Math.Sin(a) * 3.0f, hw, hw);
            }
            int[] vol;
            Console.WriteLine("hw=" + hw + " survive=" + OraRun(192f, 300f, bs, n, 60, out vol) + " (环厚 " + (2 * hw + 2 * pHalf).ToString("F2") + " 闭合速度 " + (3f + playerSpeed).ToString("F2") + ")");
        }
    }


    static void OracleSelfTest()
    {
        int pass = 0, fail = 0;
        System.Random rng = new System.Random(20261101);
        int[] vol;

        // 1) 空场：应撑满 T
        {
            Blt[] bs = new Blt[1];
            int s = OraRun(192f, 402f, bs, 0, 20, out vol);
            bool ok = s == 20 && vol[20] > 0;
            if (ok) pass++; else fail++;
            Console.WriteLine("  empty        survive=" + s + " volEnd=" + vol[vol.Length - 1] + (ok ? "  OK" : "  FAIL"));
        }
        // 2) 贴脸弹：起点即死
        {
            Blt[] bs = new Blt[1];
            bs[0] = OraMkBlt(192f, 402f, 0f, 0f, 3f, 3f);
            int s = OraRun(192f, 402f, bs, 1, 10, out vol);
            bool ok = s == 0;
            if (ok) pass++; else fail++;
            Console.WriteLine("  pointblank   survive=" + s + (ok ? "  OK" : "  FAIL"));
        }
        // 3) 迎面直线弹：能躲
        {
            Blt[] bs = new Blt[1];
            bs[0] = OraMkBlt(192f, 200f, 0f, 1.2f, 2f, 2f);
            int s = OraRun(192f, 402f, bs, 1, 30, out vol);
            bool ok = s == 30;
            if (ok) pass++; else fail++;
            Console.WriteLine("  oncoming     survive=" + s + (ok ? "  OK" : "  FAIL"));
        }
        // 4) 全屏横墙带 12px 缺口：找得到缺口就撑满，找不到就死
        {
            Blt[] bs = new Blt[64];
            int n = 0;
            for (float x = minX; x <= maxX; x += 8f)
            {
                if (Math.Abs(x - 120f) < 6f) continue;      // 缺口
                bs[n++] = OraMkBlt(x, 300f, 0f, 0f, 4f, 3f);
            }
            Blt[] b2 = new Blt[n];
            for (int i = 0; i < n; i++) b2[i] = bs[i];
            int s = OraRun(192f, 402f, b2, n, 90, out vol);
            int sb = OraBrute(b2, n, 192f, 402f, 6);
            bool ok = s >= 6 && sb == 6;
            if (ok) pass++; else fail++;
            Console.WriteLine("  wallgap      survive=" + s + " brute6=" + sb + (ok ? "  OK" : "  FAIL"));
        }
        // 5) 收拢环：体积应单调下降到 0
        {
            Blt[] bs = new Blt[96];
            int n = 0;
            for (int k = 0; k < 80; k++)
            {
                float a = (float)(k * 2.0 * Math.PI / 80.0);
                float bx = 192f + (float)Math.Cos(a) * 60f, by = 300f + (float)Math.Sin(a) * 60f;
                bs[n++] = OraMkBlt(bx, by, -(float)Math.Cos(a) * 3.0f, -(float)Math.Sin(a) * 3.0f, 2f, 2f);
            }
            int s = OraRun(192f, 300f, bs, n, 60, out vol);
            bool ok = s < 60 && s >= 5 && vol[s] > 0;
            if (ok) pass++; else fail++;
            Console.WriteLine("  ring         survive=" + s + " volEnd=" + vol[s] + (ok ? "  OK" : "  FAIL"));
        }
        // 6) 与暴力穷举交叉验证（随机场景，H=4 与 H=5）
        {
            int agree = 0, total = 0;
            for (int cs = 0; cs < 6; cs++)
            {
                int H = (cs < 4) ? 4 : 5;
                int n = 8 + cs;
                Blt[] bs = new Blt[n];
                for (int i = 0; i < n; i++)
                {
                    float bx = (float)(minX + rng.NextDouble() * (maxX - minX));
                    float by = (float)(minY + rng.NextDouble() * (maxY - minY));
                    float vx = (float)((rng.NextDouble() - 0.5) * 3.0);
                    float vy = (float)((rng.NextDouble() - 0.5) * 3.0);
                    bs[i] = OraMkBlt(bx, by, vx, vy, 2f + (float)rng.NextDouble() * 3f, 2f + (float)rng.NextDouble() * 3f);
                }
                float px0 = 192f, py0 = 402f;
                int sd = OraRun(px0, py0, bs, n, H, out vol);
                int sb = OraBrute(bs, n, px0, py0, H);
                total++;
                if (sd == sb) agree++;
                Console.WriteLine("  rand" + cs + " H=" + H + " dp=" + sd + " brute=" + sb + ((sd == sb) ? "  OK" : "  MISMATCH"));
            }
            pass += agree; fail += (total - agree);
        }
        // 7) 正反交叉验证：正向"能撑满 T" 必须等价于 "起点在 A_0 里"
        {
            int agree = 0, total = 0, maxdiff = 0;
            for (int cs = 0; cs < 3; cs++)
            {
                int T = 24, n = 14;
                Blt[] bs = new Blt[n];
                for (int i = 0; i < n; i++)
                {
                    float bx = (float)(minX + rng.NextDouble() * (maxX - minX));
                    float by = (float)(minY + rng.NextDouble() * (maxY - minY));
                    float vx = (float)((rng.NextDouble() - 0.5) * 2.0);
                    float vy = (float)((rng.NextDouble() - 0.5) * 2.0);
                    bs[i] = OraMkBlt(bx, by, vx, vy, 2f, 2f);
                }
                int[] vb;
                OraBack(bs, n, T, out vb);
                for (int k = 0; k < 8; k++)
                {
                    float px = (float)(minX + rng.NextDouble() * (maxX - minX));
                    float py = (float)(minY + rng.NextDouble() * (maxY - minY));
                    bool inA = OraInA0(px, py);
                    int[] vol2;
                    int fwd = OraRun(px, py, bs, n, T, out vol2);
                    bool fwdOk = (fwd >= T);
                    total++;
                    if (inA == fwdOk) agree++;
                    int diff = inA ? (T - fwd) : fwd;
                    if (diff > maxdiff) maxdiff = diff;
                    Console.WriteLine("  xchk cs" + cs + " k" + k + " A0=" + (inA ? 1 : 0) + " fwd=" + fwd + " vol0=" + vb[0] + ((inA == fwdOk) ? "  OK" : "  DIFF"));
                }
            }
            int bad = total - agree;
            pass += agree; fail += bad;
            Console.WriteLine("  xcheck agree=" + agree + "/" + total + " maxdiff=" + maxdiff);
        }
        // 8) 静态体（激光链/敌机体）是否真的接进判定
        {
            // L1 起点在激光带内 -> 立即死
            oraNLc = 0;
            for (int x = 8; x <= 376; x += 6) { Enm e; e.x = x; e.y = 400f; e.hw = 4f; e.hh = 4f; e.vx = 0f; e.vy = 0f; oraLc[oraNLc++] = e; }
            oraNEn = 0;
            int s1 = OraRun(192f, 400f, new Blt[0], 0, 10, out vol);
            // L2 激光带在远处 -> 不误判
            int s2 = OraRun(192f, 100f, new Blt[0], 0, 10, out vol);
            // L3 敌机体盖住起点 -> 立即死
            oraNLc = 0;
            { Enm e; e.x = 192f; e.y = 400f; e.hw = 20f; e.hh = 20f; e.vx = 0f; e.vy = 0f; oraEn[0] = e; oraNEn = 1; }
            int s3 = OraRun(192f, 400f, new Blt[0], 0, 10, out vol);
            // L4 敌机体挡在上方 -> 可绕，撑满
            { Enm e; e.x = 192f; e.y = 340f; e.hw = 20f; e.hh = 20f; e.vx = 0f; e.vy = 0f; oraEn[0] = e; oraNEn = 1; }
            int s4 = OraRun(192f, 400f, new Blt[0], 0, 10, out vol);
            oraNEn = 0;
            bool ok = s1 == 0 && s2 == 10 && s3 == 0 && s4 == 10;
            if (ok) pass++; else fail++;
            Console.WriteLine("  statics      laser_in=" + s1 + " laser_far=" + s2 + " enemy_in=" + s3 + " enemy_above=" + s4 + (ok ? "  OK" : "  FAIL"));
        }
        // 9) 激光带 + 自下而上的压迫：必须从缺口穿过
        {
            oraNLc = 0;
            for (int x = 8; x <= 376; x += 6)
            {
                if (x >= 200 && x <= 224) continue;
                Enm e; e.x = x; e.y = 200f; e.hw = 3.2f; e.hh = 4f; e.vx = 0f; e.vy = 0f; oraLc[oraNLc++] = e;
            }
            int n = 0; Blt[] bs = new Blt[40];
            for (int x = 8; x <= 376; x += 12) { bs[n++] = OraMkBlt(x, 430f, 0f, -3f, 3f, 3f); }
            int sc = OraRun(192f, 400f, bs, n, 60, out vol);
            int[] volb; oraNEn = 0;
            int[] vb = OraBack(bs, n, 40, out volb);
            bool inA = OraInA0(192f, 400f);
            bool ok = sc >= 55 && vb[0] > 0 && inA;
            if (ok) pass++; else fail++;
            Console.WriteLine("  laser+press  survive=" + sc + "/60 volA0=" + vb[0] + " inA=" + (inA ? 1 : 0) + (ok ? "  OK" : "  FAIL"));
            oraNLc = 0;
        }
        Console.WriteLine("ORACLE PASS=" + pass + " FAIL=" + fail);
    }

    // ================= M1' 字典序 rollout 内核 =================
    // 语义与 G:\th07bot_archive\p7_a1.py 的 lin rollout、p7_m1e.py 的 vq 逐字一致：
    //  · step：撞墙那一轴速度归零，另一轴吃满当前步长（= tick 扫描 wallClamp>=2 的语义）
    //  · 曲线弹（ex&0x30 != 0）不可预测 -> 不进模型（与 A1 的 exclude_curve 相同，已知盲点）
    //  · 生成中的弹 sp>0 在 k<sp 帧不可致命；飞行两段式：前 sp 帧乘 vmul，其后全速
    //  · 敌机按匀速外推，激光格视为静止
    // 返回：surv = 能活满的帧数；mincl = 这 H 帧轨迹上的最小净空（切比雪夫，上限 60，下限 0）
    static void LexStep(float pvx, float pvy, float full, float px, float py, out float nx, out float ny)
    {
        // Online only: during a bomb the engine scales the player's displacement per axis.
        // The offline replay (hProc == 0) keeps the historical full-speed step, so replay
        // numbers stay comparable with the 78 baseline.
        if (hProc != IntPtr.Zero)
        {
            pvx *= bombMulX;
            pvy *= bombMulY;
            full *= (bombMulX + bombMulY) * 0.5f;
        }
        // Player.cpp:1390-1409: pos += vel, then clamp x and y independently to movement bounds.
        // The engine NEVER boosts the unblocked axis to full orthogonal speed on a diagonal wall slide.
        float ax = px + pvx;
        float ay = py + pvy;
        if (ax < minX) ax = minX; else if (ax > maxX) ax = maxX;
        if (ay < minY) ay = minY; else if (ay > maxY) ay = maxY;
        nx = ax; ny = ay;
    }

    static void LexRoll(int d, float px, float py, float spdNow, float sdgNow,
                        int nb, int nEnemies, int nLaserCells, out int surv, out float mincl)
    {
        float sx = px, sy = py, mc = 999f;    // A1.rollout 的 mincl 初值 999（无 60 上限）
        int s = 0;
        int H = lexiH < 1 ? 1 : (lexiH > 60 ? 60 : lexiH);
        bool lzUseBoxes = lexLaser2 && lzPrepK >= H;   // Stage2: exact engine boxes available
        for (int k = 1; k <= H; k++)
        {
            // M8：前 lexPre 帧换成【已提交】的命令（方向+focus），其余帧用候选 d。
            int kd = d; bool kf = false;
            if (k <= lexPre && lexPreD[k - 1] >= 0) { kd = lexPreD[k - 1]; kf = lexPreF[k - 1] != 0; }
            bool kdiag = DDIA[kd];
            float kspd = kf ? focusSpeed : spdNow;
            float ksdg = kf ? speedDiagonalFocus : sdgNow;
            float pvx = kdiag ? DSIGNX[kd] * ksdg : DIRX[kd] * kspd;
            float pvy = kdiag ? DSIGNY[kd] * ksdg : DIRY[kd] * kspd;
            float full = kspd;                // A1.vel 的 full 恒为正交速度（对角也用 SPD），逐字对齐
            LexStep(pvx, pvy, full, sx, sy, out sx, out sy);
            bool dead = false;
            bool inv = !noInvModel && k <= lexSafe;   // Stage1 P0-3
            // 第一遍：致死判定（A1 语义：先判死，死的那一帧不贡献 mincl）
            for (int i = 0; i < nb && !dead && !inv; i++)
            {
                int spn = bullets[i].sp;
                if (k < spn) continue;
                if (!lexCurve && (bullets[i].ex & 0x30) != 0 && !C2Has(bullets[i].cid)) continue;  // curve: use exact path when available
                float bvx = bullets[i].vx * bullets[i].vmul;
                float bvy = bullets[i].vy * bullets[i].vmul;
                int tf = k < spn ? k : spn;
                float bx2, by2;
                if (C2Has(bullets[i].cid)) C2Pos(bullets[i].cid, k, out bx2, out by2);
                else { bx2 = bullets[i].x + bvx * tf + bullets[i].vx * (k - tf); by2 = bullets[i].y + bvy * tf + bullets[i].vy * (k - tf); }
                if (Math.Abs(bx2 - sx) <= bullets[i].hw + pHalf + lexPad &&
                    Math.Abs(by2 - sy) <= bullets[i].hh + pHalf + lexPad) dead = true;
            }
            for (int i = 0; i < nEnemies && !dead && !inv; i++)
            {
                float ex2 = enemies[i].x + enemies[i].vx * k;
                float ey2 = enemies[i].y + enemies[i].vy * k;
                if (Math.Abs(ex2 - sx) <= enemies[i].hw + pHalf + lexPad &&
                    Math.Abs(ey2 - sy) <= enemies[i].hh + pHalf + lexPad) dead = true;
            }
            if (lzUseBoxes)
            {
                if (!dead && !inv && LexLzAnyHit(k, sx, sy, lexPad)) dead = true;
            }
            else
            {
                for (int i = 0; i < nLaserCells && !dead && !inv; i++)
                {
                    if (Math.Abs(laserCells[i].x - sx) <= laserCells[i].hw + pHalf + lexPad &&
                        Math.Abs(laserCells[i].y - sy) <= laserCells[i].hh + pHalf + lexPad) dead = true;
                }
            }
            if (dead) break;
            // 第二遍：净空（只算致死类：spawn 期弹与曲线弹已跳过）
            for (int i = 0; i < nb; i++)
            {
                int spn = bullets[i].sp;
                if (k < spn) continue;
                if (!lexCurve && (bullets[i].ex & 0x30) != 0 && !C2Has(bullets[i].cid)) continue;  // curve: use exact path when available
                float bvx = bullets[i].vx * bullets[i].vmul;
                float bvy = bullets[i].vy * bullets[i].vmul;
                int tf = k < spn ? k : spn;
                float bx2, by2;
                if (C2Has(bullets[i].cid)) C2Pos(bullets[i].cid, k, out bx2, out by2);
                else { bx2 = bullets[i].x + bvx * tf + bullets[i].vx * (k - tf); by2 = bullets[i].y + bvy * tf + bullets[i].vy * (k - tf); }
                float gx = Math.Abs(bx2 - sx) - (bullets[i].hw + pHalf);
                float gy = Math.Abs(by2 - sy) - (bullets[i].hh + pHalf);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
            }
            for (int i = 0; i < nEnemies; i++)
            {
                float ex2 = enemies[i].x + enemies[i].vx * k;
                float ey2 = enemies[i].y + enemies[i].vy * k;
                float gx = Math.Abs(ex2 - sx) - (enemies[i].hw + pHalf);
                float gy = Math.Abs(ey2 - sy) - (enemies[i].hh + pHalf);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
            }
            if (lzUseBoxes)
            {
                float lzc = LexLzClear(k, sx, sy);
                if (lzc < mc) mc = lzc;
            }
            else
            {
                for (int i = 0; i < nLaserCells; i++)
                {
                    float gx = Math.Abs(laserCells[i].x - sx) - (laserCells[i].hw + pHalf);
                    float gy = Math.Abs(laserCells[i].y - sy) - (laserCells[i].hh + pHalf);
                    float c = gx > gy ? gx : gy;
                    if (c < mc) mc = c;
                }
            }
            s = k;
        }
        if (mc < 0f) mc = 0f;
        lexEndX = sx; lexEndY = sy;
        surv = s; mincl = mc;
    }
    // M9：显式计划序列的 rollout。sequence = 前缀（前 npre 帧取 lexPreD/lexPreF）+ 计划
    // planD[0..nplan-1]（用完后保持最后一个方向）。语义与 LexRoll 逐字相同（同 LexStep、
    // 同两遍判死/净空顺序、同 full=kspd），只有「本帧走哪个方向」的来源不同。
    static void LexRollSeq(int[] planD, bool[] planF, int nplan, int npre,
                           float px, float py, float spdNow, float sdgNow,
                           int nb, int nEnemies, int nLaserCells, out int surv, out float mincl)
    {
        float sx = px, sy = py, mc = 999f;
        int s = 0;
        int H = lexiH < 1 ? 1 : (lexiH > 60 ? 60 : lexiH);
        bool lzUseBoxes = lexLaser2 && lzPrepK >= H;   // Stage2: exact engine boxes available
        for (int k = 1; k <= H; k++)
        {
            int kd; bool kf = false;
            int pi = k - 1;
            if (pi < npre && lexPreD[pi] >= 0) { kd = lexPreD[pi]; kf = lexPreF[pi] != 0; }
            else
            {
                int j = pi - npre;
                if (j < 0) j = 0;
                if (j >= nplan) j = nplan - 1;
                kd = planD[j]; kf = planF[j];
            }
            bool kdiag = DDIA[kd];
            float kspd = kf ? focusSpeed : spdNow;
            float ksdg = kf ? speedDiagonalFocus : sdgNow;
            float pvx = kdiag ? DSIGNX[kd] * ksdg : DIRX[kd] * kspd;
            float pvy = kdiag ? DSIGNY[kd] * ksdg : DIRY[kd] * kspd;
            float full = kspd;
            LexStep(pvx, pvy, full, sx, sy, out sx, out sy);
            bool dead = false;
            bool inv = !noInvModel && k <= lexSafe;   // Stage1 P0-3
            for (int i = 0; i < nb && !dead && !inv; i++)
            {
                int spn = bullets[i].sp;
                if (k < spn) continue;
                if (!lexCurve && (bullets[i].ex & 0x30) != 0 && !C2Has(bullets[i].cid)) continue;
                float bvx = bullets[i].vx * bullets[i].vmul;
                float bvy = bullets[i].vy * bullets[i].vmul;
                int tf = k < spn ? k : spn;
                float bx2, by2;
                if (C2Has(bullets[i].cid)) C2Pos(bullets[i].cid, k, out bx2, out by2);
                else { bx2 = bullets[i].x + bvx * tf + bullets[i].vx * (k - tf); by2 = bullets[i].y + bvy * tf + bullets[i].vy * (k - tf); }
                if (Math.Abs(bx2 - sx) <= bullets[i].hw + pHalf + lexPad &&
                    Math.Abs(by2 - sy) <= bullets[i].hh + pHalf + lexPad) dead = true;
            }
            for (int i = 0; i < nEnemies && !dead && !inv; i++)
            {
                float ex2 = enemies[i].x + enemies[i].vx * k;
                float ey2 = enemies[i].y + enemies[i].vy * k;
                if (Math.Abs(ex2 - sx) <= enemies[i].hw + pHalf + lexPad &&
                    Math.Abs(ey2 - sy) <= enemies[i].hh + pHalf + lexPad) dead = true;
            }
            if (lzUseBoxes)
            {
                if (!dead && !inv && LexLzAnyHit(k, sx, sy, lexPad)) dead = true;
            }
            else
            {
                for (int i = 0; i < nLaserCells && !dead && !inv; i++)
                {
                    if (Math.Abs(laserCells[i].x - sx) <= laserCells[i].hw + pHalf + lexPad &&
                        Math.Abs(laserCells[i].y - sy) <= laserCells[i].hh + pHalf + lexPad) dead = true;
                }
            }
            if (dead) break;
            for (int i = 0; i < nb; i++)
            {
                int spn = bullets[i].sp;
                if (k < spn) continue;
                if (!lexCurve && (bullets[i].ex & 0x30) != 0 && !C2Has(bullets[i].cid)) continue;
                float bvx = bullets[i].vx * bullets[i].vmul;
                float bvy = bullets[i].vy * bullets[i].vmul;
                int tf = k < spn ? k : spn;
                float bx2, by2;
                if (C2Has(bullets[i].cid)) C2Pos(bullets[i].cid, k, out bx2, out by2);
                else { bx2 = bullets[i].x + bvx * tf + bullets[i].vx * (k - tf); by2 = bullets[i].y + bvy * tf + bullets[i].vy * (k - tf); }
                float gx = Math.Abs(bx2 - sx) - (bullets[i].hw + pHalf);
                float gy = Math.Abs(by2 - sy) - (bullets[i].hh + pHalf);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
            }
            for (int i = 0; i < nEnemies; i++)
            {
                float ex2 = enemies[i].x + enemies[i].vx * k;
                float ey2 = enemies[i].y + enemies[i].vy * k;
                float gx = Math.Abs(ex2 - sx) - (enemies[i].hw + pHalf);
                float gy = Math.Abs(ey2 - sy) - (enemies[i].hh + pHalf);
                float c = gx > gy ? gx : gy;
                if (c < mc) mc = c;
            }
            if (lzUseBoxes)
            {
                float lzc = LexLzClear(k, sx, sy);
                if (lzc < mc) mc = lzc;
            }
            else
            {
                for (int i = 0; i < nLaserCells; i++)
                {
                    float gx = Math.Abs(laserCells[i].x - sx) - (laserCells[i].hw + pHalf);
                    float gy = Math.Abs(laserCells[i].y - sy) - (laserCells[i].hh + pHalf);
                    float c = gx > gy ? gx : gy;
                    if (c < mc) mc = c;
                }
            }
            s = k;
        }
        if (mc < 0f) mc = 0f;
        lexEndX = sx; lexEndY = sy;
        surv = s; mincl = mc;
    }

    // M9：束搜索。每层给每个存活节点扩展 9 个方向（整段 lexBeamSeg 帧恒定），
    // 用 LexRollSeq 做 H 帧 rollout，按 (存活帧, LexQ, 首段是否移动) 保留前 W 个。
    // 返回该层最优节点的整段计划；oN = 计划帧数。
    static bool LexBeamPlan(float px, float py, int nb, int nEnemies, int nLaserCells,
                            float aimTx, float spdNow, float sdgNow,
                            int[] oD, bool[] oF, out int oN)
    {
        oN = 0;
        int W = lexBeamW < 1 ? 1 : (lexBeamW > 12 ? 12 : lexBeamW);
        int D = lexBeamD < 1 ? 1 : (lexBeamD > 4 ? 4 : lexBeamD);
        int S = lexBeamSeg < 1 ? 1 : (lexBeamSeg > 4 ? 4 : lexBeamSeg);
        int npre = lexPre < 0 ? 0 : (lexPre > 3 ? 3 : lexPre);
        int[] curD = new int[16 * 16], nxtD = new int[16 * 16];
        bool[] curF = new bool[16 * 16], nxtF = new bool[16 * 16];
        int[] curLen = new int[16], nxtLen = new int[16];
        int[] curSv = new int[16], nxtSv = new int[16];
        float[] curQ = new float[16], nxtQ = new float[16];
        int[] curMv = new int[16], nxtMv = new int[16];
        int[] tpD = new int[16]; bool[] tpF = new bool[16];
        int cn = 1; curLen[0] = 0;
        for (int lv = 0; lv < D; lv++)
        {
            int nn = 0;
            for (int e = 0; e < cn; e++)
            {
                for (int d = 0; d <= 8; d++)
                {
                    int pn = curLen[e];
                    for (int j = 0; j < pn; j++) { tpD[j] = curD[e * 16 + j]; tpF[j] = curF[e * 16 + j]; }
                    for (int j = 0; j < S && pn < 16; j++) { tpD[pn] = d; tpF[pn] = false; pn++; }
                    int sv = 0; float cl2 = 60f;
                    LexRollSeq(tpD, tpF, pn, npre, px, py, spdNow, sdgNow, nb, nEnemies, nLaserCells, out sv, out cl2);
                    lexCalls++;
                    float q2 = LexQ(cl2, lexEndX, aimTx);
                    int mv = (tpD[0] != 0) ? 1 : 0;
                    int pos = -1;
                    for (int t2 = 0; t2 < nn; t2++)
                    {
                        bool better = sv > nxtSv[t2] || (sv == nxtSv[t2] && (q2 > nxtQ[t2] || (q2 == nxtQ[t2] && mv > nxtMv[t2])));
                        if (better) { pos = t2; break; }
                    }
                    if (pos < 0) { if (nn < W) pos = nn; else continue; }
                    if (nn < W) nn++;
                    for (int t2 = nn - 1; t2 > pos; t2--)
                    {
                        nxtSv[t2] = nxtSv[t2 - 1]; nxtQ[t2] = nxtQ[t2 - 1];
                        nxtMv[t2] = nxtMv[t2 - 1]; nxtLen[t2] = nxtLen[t2 - 1];
                        for (int j = 0; j < 16; j++)
                        {
                            nxtD[t2 * 16 + j] = nxtD[(t2 - 1) * 16 + j];
                            nxtF[t2 * 16 + j] = nxtF[(t2 - 1) * 16 + j];
                        }
                    }
                    nxtSv[pos] = sv; nxtQ[pos] = q2; nxtMv[pos] = mv; nxtLen[pos] = pn;
                    for (int j = 0; j < pn; j++) { nxtD[pos * 16 + j] = tpD[j]; nxtF[pos * 16 + j] = tpF[j]; }
                }
            }
            int[] td = curD; curD = nxtD; nxtD = td;
            bool[] tf = curF; curF = nxtF; nxtF = tf;
            int[] tl = curLen; curLen = nxtLen; nxtLen = tl;
            int[] ts = curSv; curSv = nxtSv; nxtSv = ts;
            float[] tq = curQ; curQ = nxtQ; nxtQ = tq;
            int[] tm = curMv; curMv = nxtMv; nxtMv = tm;
            cn = nn;
            if (cn <= 0) return false;
        }
        int best = 0;
        for (int e = 1; e < cn; e++)
        {
            bool better = curSv[e] > curSv[best]
                || (curSv[e] == curSv[best] && (curQ[e] > curQ[best] || (curQ[e] == curQ[best] && curMv[e] > curMv[best])));
            if (better) best = e;
        }
        oN = curLen[best];
        if (oN > 16) oN = 16;
        for (int j = 0; j < oN; j++) { oD[j] = curD[best * 16 + j]; oF[j] = curF[best * 16 + j]; }
        lexBeamCalls++;
        return oN > 0;
    }

    // doc136：把最小净空压成有上限的有效分数，再叠加对齐奖励。
    // 动机（doc134）：字典序唯一奖励净空最大 ⇒ 屏幕底/角最安全 ⇒ 蹲底 ⇒ 丢水平对齐 ⇒ boss 战变长。
    // lexSat>0 时净空超过 sat 一律视作 sat；lexAim>0 时再加 aim*(1-|endX-tx|/60)。默认两个都 0 = 旧行为。
    static float LexQ(float cl, float endX, float tx)
    {
        float q = cl;
        if (lexSat > 0 && q > (float)lexSat) q = (float)lexSat;
        if (lexAim > 0 && tx > -1e8f)
        {
            float d = Math.Abs(endX - tx);
            if (d > 60f) d = 60f;
            q += (float)lexAim * (1f - d / 60f);
        }
        if (lexBot > 0 && lexEndY > 402f)
        {
            float dz = lexEndY - 402f;
            if (dz > 30f) dz = 30f;
            q -= (float)lexBot * (dz / 30f);
        }
        return q;
    }

    // ---- M1' 移植校验：在真实场记上逐帧 open-loop 打印字典序内核的 9 个候选键 ----
    // 用途：与 Python 侧 p7_m1e.vq / p7_a1.rollout 在同样帧上逐帧对拍，确认 C# 移植与离线内核等价。
    static void LexiDumpDir(string dir, float dspd, float dsdg)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        Console.WriteLine("LEXI,file,t,fs,px,py,nb,nen,nls,pHalf,H,keys,chosen");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            int nfMono = 1;
            while (nfMono < nf && fr[nfMono].fs == fr[nfMono - 1].fs + 1) nfMono++;
            int nfEnd = nfMono - 1;
            if (nfEnd < 5) continue;
            string scene = System.IO.Path.GetFileName(p);
            for (int t = 0; t < nfEnd; t++)
            {
                SlFrame s = fr[t];
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                int bestD = -1, bestS = -1; float bestQ = -1e18f;
                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                for (int d = 0; d < 9; d++)
                {
                    int sv; float cl;
                    LexRoll(d, s.px, s.py, dspd, dsdg, nbl, nen, nls, out sv, out cl);
                    float q = (float)Math.Floor(cl / 1f);
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(sv + "/" + (long)q);
                    if (bestD < 0 || sv > bestS || (sv == bestS && q > bestQ)) { bestD = d; bestS = sv; bestQ = q; }
                }
                Console.WriteLine("LEXI," + scene + "," + t + "," + s.fs + ","
                    + s.px.ToString("F2") + "," + s.py.ToString("F2") + "," + nbl + "," + nen + "," + nls + ","
                    + pHalf + "," + lexiH + "," + sb.ToString() + "," + bestD);
            }
        }
    }

    // ---- M1' 闭环回放校验：语义与 p7_a1.run 一致（open-loop 决策 + 记录弹幕推进自机）----
    static bool LexDead0(SlFrame s, float px, float py)
    {
        if (s.bs != null)
            for (int i = 0; i < s.bs.Length; i++)
            {
                if (s.bs[i].sp != 0) continue;   // A1 hazards_at(P,0): lethal = (sp == 0)
                if (Math.Abs(s.bs[i].x - px) <= s.bs[i].hw + pHalf &&
                    Math.Abs(s.bs[i].y - py) <= s.bs[i].hh + pHalf) return true;
            }
        if (s.en != null)
            for (int i = 0; i < s.en.Length; i++)
            {
                if (s.en[i].hw <= 0f) continue;
                if (Math.Abs(s.en[i].x - px) <= s.en[i].hw + pHalf &&
                    Math.Abs(s.en[i].y - py) <= s.en[i].hh + pHalf) return true;
            }
        if (s.nrz > 0 && s.rz != null && lexLaser2 && repLegacyJudge == 0)
        {
            if (LexLzNowHitAt(s, px, py)) return true;
        }
        else if (s.ls != null)
            for (int i = 0; i < s.ls.Length; i++)
            {
                if (s.ls[i].hw <= 0f) continue;
                if (Math.Abs(s.ls[i].x - px) <= s.ls[i].hw + pHalf &&
                    Math.Abs(s.ls[i].y - py) <= s.ls[i].hh + pHalf) return true;
            }
        return false;
    }

    static void LexiReplay(string dir, float dspd, float dsdg, int rh)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        lexiH = rh < 1 ? 1 : (rh > 60 ? 60 : rh);
        int nSurv = 0, nTot = 0;
        Console.WriteLine("REPLAY,file,alive,goal,dead0,chosen_last");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            string scene = System.IO.Path.GetFileName(p);
            float px = fr[0].px, py = fr[0].py;
            int alive = 0, goal = nf - 1, lastD = -1;
            for (int t = 0; t < nf - 1; t++)
            {
                SlFrame s = fr[t];
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                int bestD = -1, bestS = -1; float bestQ = -1e18f;
                for (int d = 0; d < 9; d++)
                {
                    int sv; float cl;
                    LexRoll(d, px, py, dspd, dsdg, nbl, nen, nls, out sv, out cl);
                    float q = (float)Math.Floor(cl / (lexiQuant < 1 ? 1f : (float)lexiQuant));
                    if (bestD < 0 || sv > bestS || (sv == bestS && q > bestQ)) { bestD = d; bestS = sv; bestQ = q; }
                }
                lastD = bestD;
                bool diag = DDIA[bestD];
                float mvx = diag ? DSIGNX[bestD] * dsdg : DIRX[bestD] * dspd;
                float mvy = diag ? DSIGNY[bestD] * dsdg : DIRY[bestD] * dspd;
                float nx, ny;
                LexStep(mvx, mvy, dspd, px, py, out nx, out ny);
                px = nx; py = ny;
                alive = t + 1;
                if (LexDead0(fr[t + 1], px, py)) break;
            }
            nTot++;
            if (alive >= goal) nSurv++;
            Console.WriteLine("REPLAY," + scene + "," + alive + "," + goal + "," + px.ToString("F2") + "," + lastD);
        }
        Console.WriteLine("LEXREPLAY survived=" + nSurv + "/" + nTot + "  H=" + lexiH + "  spd=" + dspd + "  sdg=" + dsdg);
    }

    // ---- M1'-18 闭环回放：18 候选（9 方向 × {普通,低速}）+ 原始净空，对齐 A1 run('lin') ----
    // 与 LexiReplay 的唯一区别是动作空间与第二关键字不做量化；用于证明 C# 侧 18 候选内核
    // 在真实 7 场上同样 7/7（python 侧 vq18 因 1px 量化只有 28/32，故这里刻意不量化）。
    // G1 gauntlet: arbitrary start position / window replay (offline instrument; defaults keep old behavior)
    static float repSx = float.NaN, repSy = float.NaN;
    static int repWin = 0;
    static int repWarm = 0;
    static string[] gArgs = null;
    static void ParseGauntArgs()
    {
        if (gArgs == null) return;
        for (int i = 0; i < gArgs.Length; i++)
        {
            if (gArgs[i] == "--repstart" && i + 1 < gArgs.Length)
            {
                string[] pp = gArgs[i + 1].Split(',');
                if (pp.Length >= 2)
                {
                    float vx0 = 0f, vy0 = 0f;
                    if (float.TryParse(pp[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out vx0)
                        && float.TryParse(pp[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out vy0))
                    { repSx = vx0; repSy = vy0; }
                }
            }
            else if (gArgs[i] == "--repwin" && i + 1 < gArgs.Length)
            {
                int vw0 = 0;
                if (int.TryParse(gArgs[i + 1], out vw0)) repWin = vw0;
            }
            else if (gArgs[i] == "--replegacycells") { repLegacyCells = 1; }
            else if (gArgs[i] == "--replegacyjudge") { repLegacyJudge = 1; }
            else if (gArgs[i] == "--repwarm" && i + 1 < gArgs.Length)
            {
                int wm0 = 0;
                if (int.TryParse(gArgs[i + 1], out wm0)) repWarm = wm0;
            }
        }
    }

    static void LexiReplay18(string dir, float dspd, float dsdg, int rh)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        lexiH = rh < 1 ? 1 : (rh > 60 ? 60 : rh);
        // PlannerV2/V3 need their whole horizon covered by the exact-laser predictor.
        PlannerV2EnsureHorizon();
        PlannerV3EnsureHorizon();
        // M9：beam 的语义基于 doc129 的 3 帧作动延迟（前缀 2 帧锁死），没显式给就自动配上。
        if (lexBeamW > 0)
        {
            if (lexLag <= 0) lexLag = 3;
            if (lexPre <= 0) lexPre = 2;
        }
        int nSurv = 0, nTot = 0;
        gAlN = 0; gAlTot = 0; gBotN = 0; gBotTot = 0; gFocN = 0; gFocTot = 0; gGap = 0;
        Console.WriteLine("REPLAY18,file,alive,goal,dead0,chosen_last,chosen_focus");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            string scene = System.IO.Path.GetFileName(p);
            int t0 = 0;
            if (repWin > 0 && nf - 1 - repWin > 0) t0 = nf - 1 - repWin;
            float px = fr[t0].px, py = fr[t0].py;
            if (!float.IsNaN(repSx)) { px = repSx; py = repSy; }
            int alive = 0, goal = nf - 1 - t0, lastD = -1, lastF = 0, swN = 0, prevF = 0;
            int alTot = 0, alN = 0, botTot = 0, botN = 0, focN = 0, focTot = 0;
            double gapSum = 0;
            int[] hd = new int[nf + 2]; int[] hf = new int[nf + 2];   // M6: 逐帧选中的命令历史（方向/是否 focus）
            lexQn = 0;   // M9：每场清空已提交队列
            if (usePlannerV2) PlannerV2Reset();   // shift buffer is per scene
            if (usePlannerV3) PlannerV3Reset();
            for (int t = t0; t < nf - 1; t++)
            {
                SlFrame s = fr[t];
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                // M8：把「下 K-1 帧已被历史命令锁死」这一事实喂给选择器。
                // Stage2②（doc145）：R 行存在时用真实激光结构体。
                if (s.nrz > 0 && s.rz != null && lexLaser2 && repLegacyCells == 0)
                {
                    int nrz0 = s.nrz > MAX_LASERS ? MAX_LASERS : s.nrz;
                    for (int q = 0; q < nrz0; q++) lzRaw[q] = s.rz[q];
                    nLzRaw = nrz0;
                    LexLaserPrep();
                    repRawFrames++; repRawLasers += nrz0;
                }
                else if (s.nrz > 0 && s.rz != null && repLegacyCells != 0)
                {
                    nLzRaw = 0; lzPrepK = 0;
                    nls = 0;
                    for (int q = 0; q < s.nrz && q < MAX_LASERS; q++)
                    {
                        LexLzRaw r = s.rz[q];
                        if (!r.inUse || r.width <= 0f || !(r.endOffset > r.startOffset)) continue;
                        float dxr = (float)Math.Cos(r.angle), dyr = (float)Math.Sin(r.angle);
                        float halfr = r.width * 0.5f;
                        int cells = (int)((r.endOffset - r.startOffset) / LASER_CELL_SPACING) + 1;
                        if (cells > LASER_MAX_CELLS) cells = LASER_MAX_CELLS;
                        for (int kk = 0; kk < cells && nls < laserCells.Length; kk++)
                        {
                            float offr = r.startOffset + (r.endOffset - r.startOffset) * (cells == 1 ? 0f : (float)kk / (cells - 1));
                            Enm ee; ee.x = r.posx + dxr * offr; ee.y = r.posy + dyr * offr;
                            ee.vx = 0f; ee.vy = 0f; ee.hw = halfr + 1.5f; ee.hh = halfr + 1.5f;
                            if (ee.y < -160f || ee.y > 600f) continue;
                            laserCells[nls++] = ee;
                        }
                    }
                    repRawFrames++;
                }
                else { nLzRaw = 0; lzPrepK = 0; }
                if (lexPre > 0 && lexLag > 0)
                {
                    for (int q = 0; q < 4; q++)
                    {
                        if (q >= lexPre) { lexPreD[q] = -1; continue; }
                        int srcF = t + 1 + q - lexLag;      // 第 t+1+q 帧实际执行的是 srcF 帧选出的命令
                        if (srcF >= t0 && srcF < t) { lexPreD[q] = hd[srcF]; lexPreF[q] = hf[srcF]; }
                        else lexPreD[q] = -1;               // 起步 ramp：没得锁定，退回候选
                    }
                }
                else { lexPreD[0] = -1; lexPreD[1] = -1; }
                // doc136：对齐目标 x —— 优先用 B1/B2 的 boss 坐标，旧 salog 退回「自机上方面积最大的敌机」
                float aimTx = -1e9f;
                if (s.hasState == 1 && s.bx > 0f && s.bx < 384f) aimTx = s.bx;
                else
                {
                    float bestA = -1f;
                    for (int ei = 0; ei < nen; ei++)
                    {
                        if (enemies[ei].y >= py) continue;
                        float ea = enemies[ei].hw * enemies[ei].hh;
                        if (ea > bestA) { bestA = ea; aimTx = enemies[ei].x; }
                    }
                }
                int bestCi = -1, bestS = -1; float bestClr = -1e18f;
                if (usePlannerV3)
                {
                    int pvD; bool pvF;
                    bool repIsBoss = (s.hasState == 1 && s.bx > 0f && s.bx < 384f);
                    PlannerV3Choose(px, py, dspd, dsdg, nbl, nen, nls,
                                    aimTx, false, homeX, homeY, 128f, 3f, false, repIsBoss,
                                    out pvD, out pvF);
                    bestCi = pvD + (pvF ? 9 : 0);
                }
                else if (usePlannerV2)
                {
                    // PlannerV2：两段折线 + 移位缓存滚动规划（18 候选 commit + 9 方向 recovery）
                    int pvD; bool pvF;
                    PlannerV2Choose(px, py, dspd, dsdg, nbl, nen, nls, aimTx, out pvD, out pvF);
                    bestCi = pvD + (pvF ? 9 : 0);
                }
                else if (lexBeamW > 0)
                {
                    // M9：与在线分支同构的束搜索（前缀已由上面的 lexPreD/lexPreF 填好）
                    if (lexQn > 0)
                    {
                        bestCi = lexQd[0] + (lexQf[0] ? 9 : 0);
                        for (int q = 1; q < lexQn; q++) { lexQd[q - 1] = lexQd[q]; lexQf[q - 1] = lexQf[q]; }
                        lexQn--;
                    }
                    else
                    {
                        int[] bpD = new int[16]; bool[] bpF = new bool[16]; int bpN = 0;
                        bool bpOk = LexBeamPlan(px, py, nbl, nen, nls, aimTx, dspd, dsdg, bpD, bpF, out bpN);
                        lexBeamDec++;
                        bestCi = 0;
                        if (bpOk && bpN > 0)
                        {
                            for (int q = 0; q < bpN && lexQn < 23; q++) { lexQd[lexQn] = bpD[q]; lexQf[lexQn] = bpF[q]; lexQn++; }
                            bestCi = lexQd[0] + (lexQf[0] ? 9 : 0);
                            for (int q = 1; q < lexQn; q++) { lexQd[q - 1] = lexQd[q]; lexQf[q - 1] = lexQf[q]; }
                            lexQn--;
                        }
                    }
                }
                else
                {
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    float lspd = lcf ? focusSpeed : dspd;
                    float lsdg = lcf ? speedDiagonalFocus : dsdg;
                int sv; float cl;
                LexRoll(ld, px, py, lspd, lsdg, nbl, nen, nls, out sv, out cl);
                float q = LexQ(cl, lexEndX, aimTx);
                if (bestCi < 0 || sv > bestS || (sv == bestS && q > bestClr))
                { bestCi = lci; bestS = sv; bestClr = q; }
                }
                }
                lastD = bestCi < 9 ? bestCi : bestCi - 9;
                lastF = bestCi >= 9 ? 1 : 0;
                if (lastF != prevF) { swN++; gSwN++; prevF = lastF; }
                hd[t] = lastD; hf[t] = lastF;
                int exD = lastD, exF = lastF;   // M6: 本帧真正执行的是哪条命令
                bool ramp = false;
                if (lexLag > 0)
                {
                    if (t < t0 + lexLag) ramp = true;                 // 起步阶段还没有可执行的旧命令
                    else { exD = hd[t - lexLag]; exF = hf[t - lexLag]; }
                }
                if (!ramp)
                {
                    bool diag = DDIA[exD];
                    float mvx, mvy, full;
                    if (exF == 1) { full = focusSpeed; mvx = diag ? DSIGNX[exD] * speedDiagonalFocus : DIRX[exD] * focusSpeed; mvy = diag ? DSIGNY[exD] * speedDiagonalFocus : DIRY[exD] * focusSpeed; }
                    else { full = dspd; mvx = diag ? DSIGNX[exD] * dsdg : DIRX[exD] * dspd; mvy = diag ? DSIGNY[exD] * dsdg : DIRY[exD] * dspd; }
                    float nx, ny;
                    LexStep(mvx, mvy, full, px, py, out nx, out ny);
                    px = nx; py = ny;
                }
                if (ramp && repWarm > 0)
                { px = fr[t + 1].px; py = fr[t + 1].py; }
                alive = t - t0 + 1;
                if (aimTx > -1e8f) { alTot++; gAlTot++; float ad = Math.Abs(px - aimTx); if (ad <= 30f) { alN++; gAlN++; } gapSum += ad; gGap += ad; }
                botTot++; gBotTot++; if (py > 402f) { botN++; gBotN++; }
                focTot++; gFocTot++; if (lastF == 1) { focN++; gFocN++; }
                if (LexDead0(fr[t + 1], px, py))
                {
                    SlFrame s1 = fr[t + 1];
                    float dbest = 1e9f, dlbest = 1e9f, debest = 1e9f;
                    if (s1.bs != null) for (int bi2 = 0; bi2 < s1.bs.Length; bi2++) { if (s1.bs[bi2].sp != 0) continue; float gx = Math.Abs(s1.bs[bi2].x - px) - (s1.bs[bi2].hw + pHalf); float gy = Math.Abs(s1.bs[bi2].y - py) - (s1.bs[bi2].hh + pHalf); if (gx < 0f) gx = 0f; if (gy < 0f) gy = 0f; float dd = (float)Math.Sqrt(gx * gx + gy * gy); if (dd < dbest) dbest = dd; }
                    if (s1.ls != null) for (int li2 = 0; li2 < s1.ls.Length; li2++) { if (s1.ls[li2].hw <= 0f) continue; float gx = Math.Abs(s1.ls[li2].x - px) - (s1.ls[li2].hw + pHalf); float gy = Math.Abs(s1.ls[li2].y - py) - (s1.ls[li2].hh + pHalf); if (gx < 0f) gx = 0f; if (gy < 0f) gy = 0f; float dd = (float)Math.Sqrt(gx * gx + gy * gy); if (dd < dlbest) dlbest = dd; }
                    if (s1.en != null) for (int ei2 = 0; ei2 < s1.en.Length; ei2++) { if (s1.en[ei2].hw <= 0f) continue; float gx = Math.Abs(s1.en[ei2].x - px) - (s1.en[ei2].hw + pHalf); float gy = Math.Abs(s1.en[ei2].y - py) - (s1.en[ei2].hh + pHalf); if (gx < 0f) gx = 0f; if (gy < 0f) gy = 0f; float dd = (float)Math.Sqrt(gx * gx + gy * gy); if (dd < debest) debest = dd; }
                    float dlprev = 1e9f; float kx = 0f, ky = 0f, khw = 0f, khh = 0f;
                    if (s1.ls != null) for (int li3 = 0; li3 < s1.ls.Length; li3++) { if (s1.ls[li3].hw <= 0f) continue; float gx = Math.Abs(s1.ls[li3].x - px) - (s1.ls[li3].hw + pHalf); float gy = Math.Abs(s1.ls[li3].y - py) - (s1.ls[li3].hh + pHalf); if (gx < 0f) gx = 0f; if (gy < 0f) gy = 0f; float dd = (float)Math.Sqrt(gx * gx + gy * gy); if (dd <= dlbest) { dlbest = dd; kx = s1.ls[li3].x; ky = s1.ls[li3].y; khw = s1.ls[li3].hw; khh = s1.ls[li3].hh; } }
                    SlFrame s0f = fr[t];
                    if (s0f.ls != null) for (int li3 = 0; li3 < s0f.ls.Length; li3++) { if (s0f.ls[li3].hw <= 0f) continue; float gx = Math.Abs(s0f.ls[li3].x - px) - (s0f.ls[li3].hw + pHalf); float gy = Math.Abs(s0f.ls[li3].y - py) - (s0f.ls[li3].hh + pHalf); if (gx < 0f) gx = 0f; if (gy < 0f) gy = 0f; float dd = (float)Math.Sqrt(gx * gx + gy * gy); if (dd < dlprev) dlprev = dd; }
                    int nl0 = 0, nl1 = 0;
                    if (s0f.ls != null) for (int li3 = 0; li3 < s0f.ls.Length; li3++) if (s0f.ls[li3].hw > 0f) nl0++;
                    if (s1.ls != null) for (int li3 = 0; li3 < s1.ls.Length; li3++) if (s1.ls[li3].hw > 0f) nl1++;
                    Console.WriteLine("RRDIAG," + scene + "," + t + "," + alive + "," + px.ToString("F2") + "," + py.ToString("F2") + "," + bestS + "," + dbest.ToString("F2") + "," + dlbest.ToString("F2") + "," + debest.ToString("F2") + "," + nbl + "," + nls + "," + nen + "," + dlprev.ToString("F2") + "," + kx.ToString("F2") + "," + ky.ToString("F2") + "," + khw.ToString("F2") + "," + khh.ToString("F2") + "," + nl0 + "," + nl1);
                    break;
                }
            }
            nTot++;
            if (alive >= goal) nSurv++;
            Console.WriteLine("REPLAY18," + scene + "," + alive + "," + goal + "," + px.ToString("F2") + "," + lastD + "," + lastF);
            Console.WriteLine("REPLAY18A," + scene + "," + (alTot > 0 ? ((float)alN / alTot).ToString("F3") : "nan") + "," + (botTot > 0 ? ((float)botN / botTot).ToString("F3") : "nan") + "," + (alTot > 0 ? (gapSum / alTot).ToString("F2") : "nan") + "," + (focTot > 0 ? ((float)focN / focTot).ToString("F3") : "nan") + "," + alTot + "," + swN + "," + (swN > 0 ? ((float)focTot / swN).ToString("F2") : "nan"));
        }
        Console.WriteLine("LEXREPLAY18 survived=" + nSurv + "/" + nTot + "  H=" + lexiH + "  spd=" + dspd + "  sdg=" + dsdg + "  lag=" + lexLag + "  pre=" + lexPre + "  rawF=" + repRawFrames + " rawL=" + repRawLasers + " legacyCells=" + repLegacyCells + " legacyJudge=" + repLegacyJudge);
        Console.WriteLine("LEXAIM meanAl=" + (gAlTot > 0 ? ((float)gAlN / gAlTot).ToString("F3") : "nan") + " meanBot=" + (gBotTot > 0 ? ((float)gBotN / gBotTot).ToString("F3") : "nan") + " meanGap=" + (gAlTot > 0 ? (gGap / gAlTot).ToString("F2") : "nan") + " focus=" + (gFocTot > 0 ? ((float)gFocN / gFocTot).ToString("F3") : "nan") + " alTot=" + gAlTot + " botTot=" + gBotTot + " lexSat=" + lexSat + " lexAim=" + lexAim + " sw=" + gSwN + " dwell=" + (gSwN > 0 ? ((float)gFocTot / gSwN).ToString("F2") : "nan"));
        if (usePlannerV3) PlannerV3Stat();
        else if (usePlannerV2) PlannerV2Stat();
        if (valNetLoaded) ValNetStat();
        if (rgEnabled) ReachGridStat();
        if (bcNetLoaded) BCNetStat();
    }


    // ---- open-loop 自由度诊断（doc126）：lex18 回放路径 vs 录制路径的偏离 ----
    // 回放是 open-loop：录制弹幕不随回放自机的新位置改变（自机狙/aimed 弹失真），
    // 因此回放能"发明"一条真实游戏里不存在的安全路线。meanDev/maxDev 是这个自由度的直接度量，
    // aimFrac0 度量场景的自机狙特征（t=0 时弹速方向与 自机-弹 连线夹角 <15 度的占比）。
    static void LexDev(string dir, float dspd, float dsdg, int rh)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        lexiH = rh < 1 ? 1 : (rh > 60 ? 60 : rh);
        Console.WriteLine("LEXDEV,scene,alive,goal,meanDev,maxDev,aimFrac0,nb0,survived,deadKind,deadNb,deadNe,deadNl");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            string scene = System.IO.Path.GetFileName(p);
            float px = fr[0].px, py = fr[0].py;
            int alive = 0, goal = nf - 1, lastD = -1;
            double devSum = 0; float devMax = 0f; int devN = 0;
            float aimFrac0 = -1f; int nb0 = 0;
            int deadKind = 0, deadNb = 0, deadNe = 0, deadNl = 0;
            for (int t = 0; t < nf - 1; t++)
            {
                SlFrame s = fr[t];
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                if (t == 0)
                {
                    nb0 = nbl; int aimN = 0, velN = 0;
                    for (int i = 0; i < nbl; i++)
                    {
                        float bvx = bullets[i].vx * bullets[i].vmul, bvy = bullets[i].vy * bullets[i].vmul;
                        float sp2 = (float)Math.Sqrt(bvx * bvx + bvy * bvy);
                        if (sp2 < 0.5f) continue;
                        float dx = s.px - bullets[i].x, dy = s.py - bullets[i].y;
                        float dn = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (dn < 1f) continue;
                        velN++;
                        float c0 = (bvx * dx + bvy * dy) / (sp2 * dn);
                        if (c0 > 0.9659f) aimN++;
                    }
                    aimFrac0 = velN > 0 ? (float)aimN / velN : 0f;
                }
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                int bestCi = -1, bestS = -1; float bestClr = -1e18f;
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    float lspd = lcf ? focusSpeed : dspd;
                    float lsdg = lcf ? speedDiagonalFocus : dsdg;
                    int sv; float cl;
                    LexRoll(ld, px, py, lspd, lsdg, nbl, nen, nls, out sv, out cl);
                    if (bestCi < 0 || sv > bestS || (sv == bestS && cl > bestClr))
                    { bestCi = lci; bestS = sv; bestClr = cl; }
                }
                lastD = bestCi < 9 ? bestCi : bestCi - 9;
                bool diag = DDIA[lastD];
                float mvx, mvy, full;
                if (bestCi >= 9) { full = focusSpeed; mvx = diag ? DSIGNX[lastD] * speedDiagonalFocus : DIRX[lastD] * focusSpeed; mvy = diag ? DSIGNY[lastD] * speedDiagonalFocus : DIRY[lastD] * focusSpeed; }
                else { full = dspd; mvx = diag ? DSIGNX[lastD] * dsdg : DIRX[lastD] * dspd; mvy = diag ? DSIGNY[lastD] * dsdg : DIRY[lastD] * dspd; }
                float nx, ny;
                LexStep(mvx, mvy, full, px, py, out nx, out ny);
                px = nx; py = ny;
                alive = t + 1;
                float ddx = px - fr[t + 1].px, ddy = py - fr[t + 1].py;
                float dv = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                devSum += dv; devN++; if (dv > devMax) devMax = dv;
                SlFrame sN = fr[t + 1];
                int kk = 0;
                if (sN.bs != null) { deadNb = sN.bs.Length; for (int i = 0; i < sN.bs.Length && kk == 0; i++) { if (sN.bs[i].sp != 0) continue; if (Math.Abs(sN.bs[i].x - px) <= sN.bs[i].hw + pHalf && Math.Abs(sN.bs[i].y - py) <= sN.bs[i].hh + pHalf) kk = 1; } }
                if (sN.en != null) { deadNe = sN.en.Length; for (int i = 0; i < sN.en.Length && kk == 0; i++) { if (sN.en[i].hw <= 0f) continue; if (Math.Abs(sN.en[i].x - px) <= sN.en[i].hw + pHalf && Math.Abs(sN.en[i].y - py) <= sN.en[i].hh + pHalf) kk = 2; } }
                if (sN.ls != null) { deadNl = sN.ls.Length; for (int i = 0; i < sN.ls.Length && kk == 0; i++) { if (sN.ls[i].hw <= 0f) continue; if (Math.Abs(sN.ls[i].x - px) <= sN.ls[i].hw + pHalf && Math.Abs(sN.ls[i].y - py) <= sN.ls[i].hh + pHalf) kk = 3; } }
                if (kk != 0) { deadKind = kk; break; }
            }
            float meanDev = devN > 0 ? (float)(devSum / devN) : 0f;
            Console.WriteLine("LEXDEV," + scene + "," + alive + "," + goal + ","
                + meanDev.ToString("F1") + "," + devMax.ToString("F1") + ","
                + aimFrac0.ToString("F3") + "," + nb0 + "," + (alive >= goal ? 1 : 0) + ","
                + deadKind + "," + deadNb + "," + deadNe + "," + deadNl);
        }
    }


    // ---- 决策对齐诊断（doc126）：录制轨迹的"实际动作" vs lex 9/18 候选的 argmax ----
    // 用途：不需要再跑游戏，直接用已有 salog 反推在线那一刻做了什么决定，
    // 与纯 lex 内核（9 候选 = 当前步长；18 候选 = 9 方向 × {普通,低速}）逐帧对拍。
    // 输出每场：agree9/agree18（与实际动作一致率）、danger 窗口内分歧的逐帧明细摘要。
    static void LexAlign(string dir, float dspd, float dsdg, int rh)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        lexiH = rh < 1 ? 1 : (rh > 60 ? 60 : rh);
        Console.WriteLine("LEXALIGN,scene,nf,agree9,agree18,unk,distAgree9,lexWorse9,lexWorse18");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            string scene = System.IO.Path.GetFileName(p);
            int agree9 = 0, agree18 = 0, unk = 0, frames = 0, distAgree9 = 0, lexWorse9 = 0, lexWorse18 = 0;
            for (int t = 0; t < nf - 1; t++)
            {
                SlFrame s = fr[t];
                float px = s.px, py = s.py;
                float px2 = fr[t + 1].px, py2 = fr[t + 1].py;
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                // 1) 反推实际动作：在 18 个候选的 LexStep 预测落点里找最近的那个
                int obsCi = -1; float obsErr = 1e9f;
                float obsNx = 0f, obsNy = 0f;
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    float cspd = lcf ? focusSpeed : dspd;
                    float csdg = lcf ? speedDiagonalFocus : dsdg;
                    bool cdiag = DDIA[ld];
                    float cvx = cdiag ? DSIGNX[ld] * csdg : DIRX[ld] * cspd;
                    float cvy = cdiag ? DSIGNY[ld] * csdg : DIRY[ld] * cspd;
                    float cnx, cny;
                    LexStep(cvx, cvy, cspd, px, py, out cnx, out cny);
                    float e0 = Math.Abs(cnx - px2) + Math.Abs(cny - py2);
                    if (e0 < obsErr) { obsErr = e0; obsCi = lci; obsNx = cnx; obsNy = cny; }
                }
                if (obsCi < 0 || obsErr > 1.2f) { unk++; continue; }
                frames++;
                int obsD = obsCi < 9 ? obsCi : obsCi - 9;
                // 2) lex 9 候选 argmax（当前步长口径：普通速度）
                int b9 = -1, s9 = -1; float q9 = -1e18f;
                for (int d = 0; d < 9; d++)
                {
                    int sv; float cl;
                    LexRoll(d, px, py, dspd, dsdg, nbl, nen, nls, out sv, out cl);
                    if (b9 < 0 || sv > s9 || (sv == s9 && cl > q9)) { b9 = d; s9 = sv; q9 = cl; }
                }
                // 3) lex 18 候选 argmax
                int b18 = -1; int s18 = -1; float q18 = -1e18f;
                int obsSurvAtObs = 0; float obsClrAtObs = 0f;
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    float cspd = lcf ? focusSpeed : dspd;
                    float csdg = lcf ? speedDiagonalFocus : dsdg;
                    int sv; float cl;
                    LexRoll(ld, px, py, cspd, csdg, nbl, nen, nls, out sv, out cl);
                    if (lci == obsCi) { obsSurvAtObs = sv; obsClrAtObs = cl; }
                    if (b18 < 0 || sv > s18 || (sv == s18 && cl > q18)) { b18 = lci; s18 = sv; q18 = cl; }
                }
                if (obsD == b9) agree9++; else
                {
                    distAgree9++;
                    // 实际动作的存活帧数比 lex9 的 argmax 短 => 决策层选了更差的动作
                    int obsSv9; float obsCl9;
                    LexRoll(obsD, px, py, dspd, dsdg, nbl, nen, nls, out obsSv9, out obsCl9);
                    if (obsSv9 < s9) lexWorse9++;
                }
                if (obsCi == b18) agree18++;
                else { if (obsSurvAtObs < s18) lexWorse18++; }
                // 死亡窗口前 40 帧的逐帧明细（doc126 的"对齐"证据）
                if (t >= nf - 41)
                    Console.WriteLine("LEXALIGN_T," + scene + "," + t + "," + px.ToString("F1") + "," + py.ToString("F1")
                        + "," + obsD + "," + obsCi + "/" + obsSurvAtObs + "," + b9 + "/" + s9 + "," + b18 + "/" + s18);
            }
            Console.WriteLine("LEXALIGN," + scene + "," + frames + "," + agree9 + "," + agree18 + "," + unk
                + "," + distAgree9 + "," + lexWorse9 + "," + lexWorse18);
        }
    }


    // ---- 死刑提前量诊断（doc126）：在【录制位置】上，18 候选里最好的一条还能活多久 ----
    // bestSurv(t) = 从录制帧 t 的位置出发、18 个候选动作里最长存活帧数（H 封顶）。
    // 最后一个 bestSurv>=H 的帧 = "最后安全帧"。死亡帧 - 最后安全帧 = 死刑提前量：
    //   提前量大 ⇒ 走进死局很早，责任在【路径/决策层】；提前量小 ⇒ 临门无解，责任在【内核外推】。
    static void LexDoom(string dir, float dspd, float dsdg, int rh)
    {
        if (!System.IO.Directory.Exists(dir)) { Console.WriteLine("NO_DIR " + dir); return; }
        string[] files = System.IO.Directory.GetFiles(dir);
        System.Array.Sort(files);
        lexiH = rh < 1 ? 1 : (rh > 60 ? 60 : rh);
        Console.WriteLine("LEXDOOM,scene,nf,lastSafe,lead,leadFrac,bestAtDeath1,bestAtDeath3,bestAtDeath5,bestAtDeath10,bestMed");
        for (int f2 = 0; f2 < files.Length; f2++)
        {
            string p = files[f2];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 10) continue;
            string scene = System.IO.Path.GetFileName(p);
            int H = lexiH;
            // 录制窗口尾部会带若干"死后冻结帧"（位置完全相同、无敌），先裁掉再算死刑提前量
            int nfLive = nf;
            for (int t = 2; t < nf; t++)
                if (Math.Abs(fr[t].px - fr[t - 1].px) < 0.01f && Math.Abs(fr[t].py - fr[t - 1].py) < 0.01f
                    && Math.Abs(fr[t - 1].px - fr[t - 2].px) < 0.01f && Math.Abs(fr[t - 1].py - fr[t - 2].py) < 0.01f)
                { nfLive = t - 1; break; }
            int lastSafe = -1;
            int b1 = -1, b3 = -1, b5 = -1, b10 = -1;
            System.Collections.Generic.List<int> prof = new System.Collections.Generic.List<int>();
            for (int t = 0; t < nfLive; t++)
            {
                SlFrame s = fr[t];
                int nbl = s.bs.Length; if (nbl > bullets.Length) nbl = bullets.Length;
                for (int i = 0; i < nbl; i++) bullets[i] = s.bs[i];
                int nen = 0;
                if (s.en != null) for (int i = 0; i < s.en.Length; i++) { if (s.en[i].hw > 0f && nen < enemies.Length) { enHasEx[nen] = false; enemies[nen++] = s.en[i]; } }
                int nls = 0;
                if (s.ls != null) for (int i = 0; i < s.ls.Length; i++) { if (s.ls[i].hw > 0f && nls < laserCells.Length) laserCells[nls++] = s.ls[i]; }
                int best = 0;
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    float cspd = lcf ? focusSpeed : dspd;
                    float csdg = lcf ? speedDiagonalFocus : dsdg;
                    int sv; float cl;
                    LexRoll(ld, s.px, s.py, cspd, csdg, nbl, nen, nls, out sv, out cl);
                    if (sv > best) best = sv;
                }
                prof.Add(best);
                if (best >= H) lastSafe = t;
                int back = (nfLive - 1) - t;
                if (back == 1) b1 = best;
                if (back == 3) b3 = best;
                if (back == 5) b5 = best;
                if (back == 10) b10 = best;
            }
            if (prof.Count == 0) continue;
            int lead = (nfLive - 1) - lastSafe;
            System.Collections.Generic.List<int> sorted = new System.Collections.Generic.List<int>(prof);
            sorted.Sort();
            int med = sorted[sorted.Count / 2];
            Console.WriteLine("LEXDOOM," + scene + "," + nfLive + "/" + nf + "," + lastSafe + "," + lead + ","
                + ((float)lead / (float)(nfLive > 1 ? nfLive - 1 : 1)).ToString("F3") + "," + b1 + "," + b3 + "," + b5 + "," + b10 + "," + med);
        }
    }

    // ---- doc127 B1/B2：状态量的写出与解析 ----
    static string StTok(int fi)
    {
        int o = fi * SL_ST;
        return " lv=" + (int)slSt[o] + " bm=" + (int)slSt[o + 1] + " bu=" + (int)slSt[o + 2]
             + " dt=" + (int)slSt[o + 3] + " pw=" + (int)slSt[o + 4]
             + " pst=" + (int)slSt[o + 5] + " rt=" + (int)slSt[o + 6]
             + " bst=" + (int)slSt[o + 7] + " bi=" + (int)slSt[o + 8]
             + " bo=" + (int)slSt[o + 9] + " bl=" + (int)slSt[o + 10] + " bmx=" + (int)slSt[o + 11]
             + " si=" + (int)slSt[o + 12] + " sa=" + (int)slSt[o + 13] + " sf=" + (int)slSt[o + 14]
             + " sc=" + (int)slSt[o + 15] + " gz=" + (int)slSt[o + 16]
             + " bx=" + slSt[o + 17].ToString("F1") + " by=" + slSt[o + 18].ToString("F1");
    }

    static void SlTok(ref SlFrame x, string t)
    {
        int e = t.IndexOf('=');
        if (e <= 0) return;
        string k = t.Substring(0, e), v = t.Substring(e + 1);
        if (k == "bx") { x.bx = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture); x.hasState = 1; return; }
        if (k == "by") { x.by = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture); x.hasState = 1; return; }
        int iv;
        if (!int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out iv)) return;
        if (k == "lv") x.lv = iv;
        else if (k == "bm") x.bm = iv;
        else if (k == "bu") x.bu = iv;
        else if (k == "dt") x.dt = iv;
        else if (k == "pw") x.pw = iv;
        else if (k == "pst") x.st = iv;
        else if (k == "rt") x.rt = iv;
        else if (k == "bst") x.bst = iv;
        else if (k == "bi") x.bi = iv;
        else if (k == "bo") x.bo = iv;
        else if (k == "bl") x.bl = iv;
        else if (k == "bmx") x.bmx = iv;
        else if (k == "si") x.si = iv;
        else if (k == "sa") x.sa = iv;
        else if (k == "sf") x.sf = iv;
        else if (k == "sc") x.sc = iv;
        else if (k == "gz") x.gz = iv;
        else return;
        x.hasState = 1;
    }

    // ---- doc127：用 B1/B2 字段可靠切出"死前活着的帧"（补 doc126 §4 两次度量失败的根因） ----
    // 判据三条任一成立即认为该帧已死：playerState==2 / lives 下降 / deaths 上升。
    // 输出 SLDIE 每场一行、SLDIE_T 死前 8 帧明细、SLDIE_SUM 汇总；
    // 旧 salog（无状态 token）打 nostate，不参与统计。
    static void SlDie(string dir)
    {
        string[] files = System.IO.Directory.GetFiles(dir);
        int nScene = 0, nCut = 0, nNoState = 0, sumLive = 0, minLive = 999999, maxLive = 0;
        for (int fi = 0; fi < files.Length; fi++)
        {
            string p = files[fi];
            if (!p.ToLowerInvariant().EndsWith(".salog")) continue;
            int nf, stage;
            SlFrame[] fr;
            try { fr = SlLoad(p, out nf, out stage); } catch { continue; }
            if (nf < 2) continue;
            nScene++;
            int has = 0;
            for (int t = 0; t < nf; t++) if (fr[t].hasState != 0) has++;
            if (has < 3) { nNoState++; Console.WriteLine("SLDIE," + System.IO.Path.GetFileName(p) + "," + nf + ",-1,-1,nostate"); continue; }
            int dAt = -1;
            for (int t = 1; t < nf; t++)
            {
                if (fr[t].st == 2) { dAt = t; break; }
                if (fr[t].lv < fr[t - 1].lv) { dAt = t; break; }
                if (fr[t].dt > fr[t - 1].dt) { dAt = t; break; }
            }
            if (dAt < 0) dAt = nf;
            int live = dAt;
            int lvA = fr[0].lv, bmA = fr[0].bm, pstA = fr[0].st;
            int lvB = live > 0 ? fr[live - 1].lv : lvA, bmB = live > 0 ? fr[live - 1].bm : bmA;
            int inv = 0, pst3 = 0, rtpos = 0, biset = 0;
            for (int t = 0; t < live; t++)
            {
                if (fr[t].bi > 0) biset++;
                if (fr[t].st == 3) pst3++;
                if (fr[t].rt > 0) rtpos++;
                if (fr[t].st == 3 || fr[t].rt > 0) inv++;
            }
            nCut++; sumLive += live; if (live < minLive) minLive = live; if (live > maxLive) maxLive = live;
            Console.WriteLine(string.Format("SLDIE,{0},{1},{2},{3},lv={4}>{5},bm={6}>{7},pst0={8},inv={9},pst3={10},rtpos={11},binv={12},bmx={13},si={14},sa={15}",
                System.IO.Path.GetFileName(p), nf, live, dAt, lvA, lvB, bmA, bmB, pstA, inv, pst3, rtpos, biset, fr[0].bmx, fr[0].si, fr[0].sa));
            int t0 = live - 8; if (t0 < 0) t0 = 0;
            for (int t = t0; t < nf && t < live + 2; t++)
                Console.WriteLine(string.Format("SLDIE_T,{0},{1},{2},{3:F1},{4:F1},pst={5},rt={6},lv={7},bm={8},bt={9}",
                    System.IO.Path.GetFileName(p), t, fr[t].fs, fr[t].px, fr[t].py, fr[t].st, fr[t].rt, fr[t].lv, fr[t].bm, fr[t].bi));
        }
        Console.WriteLine(string.Format("SLDIE_SUM scenes={0} cut={1} nostate={2} minLive={3} maxLive={4} meanLive={5:F1}",
            nScene, nCut, nNoState, minLive == 999999 ? 0 : minLive, maxLive, nCut > 0 ? (float)sumLive / nCut : 0f));
    }

    // ---- doc127 自检：走真实 SalogTick/SalogDump 写出，再用 --sldie 读回，验证写—读闭环 ----
    static void SalogWriteTest(string outPath)
    {
        int oldOn = salogOn, oldDepth = salogDepth;
        salogOn = 1; salogDepth = 8; SalogAlloc();
        nBullets = 0; nLaserCells = 0; nEnemies = 0;
        GameState gs = new GameState();
        for (int f = 0; f < 10; f++)
        {
            // M7 自检：主循环里死亡块（DumpRing + SalogDump）在帧首、SalogTick 在帧尾，
            // 所以这里复现「dump 先于本帧 tick」的顺序——否则自检压根碰不到过期槽 bug。
            if (f == 9) { gs.px = 100f + f; gs.py = 200f; SalogDump(f, gs, outPath); }
            gs.px = 100f + f; gs.py = 200f;
            gs.stage = 4; gs.framesThisStage = 5000 - 9 + f;
            gs.lives = f <= 5 ? 3 : 2; gs.bombs = 2; gs.bombsUsed = 1; gs.deaths = f <= 5 ? 1 : 2;
            gs.power = 128; gs.playerState = f <= 5 ? 0 : (f == 6 ? 2 : 1);
            gs.respawnTimer = f == 6 ? 60 : (f > 6 ? 40 : 0);
            gs.borderState = 0; gs.borderInvuln = 0; gs.bossOk = true;
            gs.bossLife = 1500; gs.bossMaxLife = 2000;
            gs.spellIdx = 3; gs.spellActive = true; gs.spellFrames = 900; gs.score = 1234; gs.graze = 56;
            SalogTick(f, gs);
        }
        salogOn = oldOn; salogDepth = oldDepth;
        Console.WriteLine("SALOGWRITETEST wrote " + outPath);
    }

    static void Main(string[] args)
    {
        gArgs = args; ParseGauntArgs();
        // 自检模式：不需要游戏，直接构造合成弹幕验证时空可达性语义
        // M5: 必须预扫描，因为 --lexreplay* 等分支在下面的循环里会立即 return，
        // 放在循环内（或第二遍参数循环里）都读不到。
        for (int pre = 0; pre < args.Length; pre++)
        {
            if (args[pre] == "--lexcurve") lexCurve = true;
            if (args[pre] == "--lexcurveoff") lexCurve = false;
            if (args[pre] == "--plannerv2") usePlannerV2 = true;
            if (args[pre] == "--plannerv2off") usePlannerV2 = false;
            if (args[pre] == "--pv2h" && pre + 1 < args.Length) pv2H = int.Parse(args[pre + 1]);
            if (args[pre] == "--plannerv3") usePlannerV3 = true;
            if (args[pre] == "--plannerv3off") usePlannerV3 = false;
            if (args[pre] == "--pv3h" && pre + 1 < args.Length) pv3H = int.Parse(args[pre + 1]);
            if (args[pre] == "--pv3w" && pre + 1 < args.Length) pv3BeamW = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexpreonline" && pre + 1 < args.Length) { lexPreOnline = int.Parse(args[pre + 1]); lexPreOnlineExplicit = true; }
            if (args[pre] == "--lexnoinv") noInvModel = true;
            if (args[pre] == "--lexpad" && pre + 1 < args.Length) lexPad = float.Parse(args[pre + 1], System.Globalization.CultureInfo.InvariantCulture);
            if (args[pre] == "--lexlag" && pre + 1 < args.Length) lexLag = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexpre" && pre + 1 < args.Length) lexPre = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexpre" && pre + 1 < args.Length) lexPre = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexsat" && pre + 1 < args.Length) lexSat = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexaim" && pre + 1 < args.Length) lexAim = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexbot" && pre + 1 < args.Length) lexBot = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexbeam" && pre + 1 < args.Length) lexBeamW = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexbeamd" && pre + 1 < args.Length) lexBeamD = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexbeamseg" && pre + 1 < args.Length) lexBeamSeg = int.Parse(args[pre + 1]);
            if (args[pre] == "--lexcurve2") lexCurve2 = true;
            if (args[pre] == "--curvestat") curvestat = true;
            if (args[pre] == "--laserlegacy") lexLaser2 = false;
        }
        for (int ai = 0; ai < args.Length; ai++)
        {
            if (args[ai] == "--lexcurve") { lexCurve = true; continue; }
            if (args[ai] == "--lexcurveoff") { lexCurve = false; continue; }
            if (args[ai] == "--lexpreonline") { lexPreOnline = int.Parse(args[++ai]); lexPreOnlineExplicit = true; continue; }
            if (args[ai] == "--lexnoinv") { noInvModel = true; continue; }
            if (args[ai] == "--laserlegacy") { lexLaser2 = false; continue; }
            if (args[ai] == "--lasertest") { LaserSelfTest(args[ai + 1], args[ai + 2]); return; }
            if (args[ai] == "--physicstest") { PhysicsSelfTest(); return; }
            if (args[ai] == "--lexpad") { lexPad = float.Parse(args[++ai], System.Globalization.CultureInfo.InvariantCulture); continue; }
            if (args[ai] == "--lexlag") { lexLag = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexpre") { lexPre = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexpre") { lexPre = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexsat") { lexSat = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexaim") { lexAim = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexbot") { lexBot = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexbeam") { lexBeamW = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexbeamd") { lexBeamD = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexbeamseg") { lexBeamSeg = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--lexcurve2") { lexCurve2 = true; continue; }
            if (args[ai] == "--plannerv2") { usePlannerV2 = true; continue; }
            if (args[ai] == "--plannerv2off") { usePlannerV2 = false; continue; }
            if (args[ai] == "--pv2h") { pv2H = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--plannerv3") { usePlannerV3 = true; continue; }
            if (args[ai] == "--plannerv3off") { usePlannerV3 = false; continue; }
            if (args[ai] == "--pv3h") { pv3H = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--pv3w") { pv3BeamW = int.Parse(args[++ai]); continue; }
            if (args[ai] == "--curvestat") { curvestat = true; continue; }
            if (args[ai] == "--plantest") { PlanSelfTest(); return; }
            if (args[ai] == "--pacetest") { PaceSelfTest(args); return; }
            if (args[ai] == "--pacetest2") { PaceOrderTest(args); return; }
            if (args[ai] == "--pacetest3") { PaceWakeTest(args); return; }
            if (args[ai] == "--gaptest") { GapSelfTest(); return; }
            if (args[ai] == "--hottest") { HotSelfTest(); return; }
            if (args[ai] == "--bosstest") { BossSelfTest(); return; }
            if (args[ai] == "--policytest") { PolicySelfTest(); return; }
            if (args[ai] == "--oracletest") { OracleSelfTest(); return; }
                if (args[ai] == "--oraprobe") { OraProbeTest(); return; }
                if (args[ai] == "--oraclefile") { OraFileAudit(args[ai + 1]); return; }
            if (args[ai] == "--oracledir") { OraAuditDir(args[ai + 1]); return; }
            if (args[ai] == "--oracleseq") { OraSeqAuditFile(args[ai + 1]); return; }
            if (args[ai] == "--oracleseqdir") { OraSeqAuditDir(args[ai + 1]); return; }
            if (args[ai] == "--oracleseqwarn") { OraSeqWarn(args[ai + 1]); return; }
            if (args[ai] == "--oracleseqcurve") { OraSeqCurve(args[ai + 1]); return; }
            if (args[ai] == "--oracletrace") { OraTraceMargins(args[ai + 1]); return; }
            if (args[ai] == "--oracleregret") { OraRegretDir(args[ai + 1]); return; }
        if (args[ai] == "--lexidump")
        {
            float dspd = playerSpeed, dsdg = speedDiagonal;
            if (args.Length > ai + 2) dspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) dsdg = float.Parse(args[ai + 3]);
            LexiDumpDir(args[ai + 1], dspd, dsdg); return;
        }
        if (args[ai] == "--lexreplay")
        {
            float rspd = playerSpeed, rsdg = speedDiagonal; int rh = lexiH;
            if (args.Length > ai + 2) rspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) rsdg = float.Parse(args[ai + 3]);
            if (args.Length > ai + 4) rh = int.Parse(args[ai + 4]);
            LexiReplay(args[ai + 1], rspd, rsdg, rh); return;
        }
        if (args[ai] == "--lexreplay18")
        {
            float rspd = playerSpeed, rsdg = speedDiagonal; int rh = lexiH;
            if (args.Length > ai + 2) rspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) rsdg = float.Parse(args[ai + 3]);
            if (args.Length > ai + 4) rh = int.Parse(args[ai + 4]);
            LexiReplay18(args[ai + 1], rspd, rsdg, rh); return;
        }
        if (args[ai] == "--lexdev")
        {
            float rspd = playerSpeed, rsdg = speedDiagonal; int rh = lexiH;
            if (args.Length > ai + 2) rspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) rsdg = float.Parse(args[ai + 3]);
            if (args.Length > ai + 4) rh = int.Parse(args[ai + 4]);
            LexDev(args[ai + 1], rspd, rsdg, rh); return;
        }
        if (args[ai] == "--lexalign")
        {
            float rspd = playerSpeed, rsdg = speedDiagonal; int rh = lexiH;
            if (args.Length > ai + 2) rspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) rsdg = float.Parse(args[ai + 3]);
            if (args.Length > ai + 4) rh = int.Parse(args[ai + 4]);
            LexAlign(args[ai + 1], rspd, rsdg, rh); return;
        }
        if (args[ai] == "--lexdoom")
        {
            float rspd = playerSpeed, rsdg = speedDiagonal; int rh = lexiH;
            if (args.Length > ai + 2) rspd = float.Parse(args[ai + 2]);
            if (args.Length > ai + 3) rsdg = float.Parse(args[ai + 3]);
            if (args.Length > ai + 4) rh = int.Parse(args[ai + 4]);
            LexDoom(args[ai + 1], rspd, rsdg, rh); return;
        }
        if (args[ai] == "--sldie") { SlDie(args[ai + 1]); return; }
        if (args[ai] == "--salogwritetest") { SalogWriteTest(args[ai + 1]); return; }
        if (args[ai] == "--valnettest" && ai + 2 < args.Length) { ValNetSelfTest(args[ai + 1], args[ai + 2]); return; }
        if (args[ai] == "--bctest" && ai + 2 < args.Length) { BCNetSelfTest(args[ai + 1], args[ai + 2]); return; }
        if (args[ai] == "--lexih") lexiH = int.Parse(args[ai + 1]);
            if (args[ai] == "--dirlogtest") { DirLogSelfTest(); return; }
            if (args[ai] == "--keepactivetest") { KeepActiveSelfTest(); return; }
            if (args[ai] == "--plantest2") { PlanCompareTest(); return; }
            if (args[ai] == "--plancost") { PlanCostTest(); return; }
            if (args[ai] == "--planconsist")
            {
                int cn = 40, ch = 8, csd = 20260928; float cg = 6f;
                if (ai + 1 < args.Length && int.TryParse(args[ai + 1], out cn)) { }
                if (ai + 2 < args.Length && int.TryParse(args[ai + 2], out ch)) { }
                if (ai + 3 < args.Length && float.TryParse(args[ai + 3], out cg)) { }
                PlanConsistTest(cn, ch, cg, csd);
                return;
            }
        }
        int maxFrames = 200000;
        bool debug = false, verbose = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--frames") maxFrames = int.Parse(args[++i]);
            if (args[i] == "--debug") debug = true;
            if (args[i] == "--nofocus") noFocus = true;
            if (args[i] == "--nofire") noFire = true;
            if (args[i] == "--nobomb") noBomb = true;
            if (args[i] == "--verbose") verbose = true;
            if (args[i] == "--speed") playerSpeed = float.Parse(args[++i]);
            if (args[i] == "--bombtick") deathbombTicks = float.Parse(args[++i]);
            if (args[i] == "--collectgate") collectGate = int.Parse(args[++i]);
            if (args[i] == "--stopatstage") stopAtStage = int.Parse(args[++i]);
            if (args[i] == "--stopatfs") stopAtFs = int.Parse(args[++i]);
            if (args[i] == "--stopwhenfrozen") frozenLimit = int.Parse(args[++i]);
            if (args[i] == "--fixseed") fixSeed = int.Parse(args[++i]);
            if (args[i] == "--seeduntil") seedUntil = int.Parse(args[++i]);
            if (args[i] == "--seedat") seedAt = int.Parse(args[++i]);
            if (args[i] == "--hash") hashEvery = int.Parse(args[++i]);
            if (args[i] == "--replay") { repMode = true; LoadReplayKeys(args[++i]); }
            if (args[i] == "--repseed") repSeed = Convert.ToInt32(args[++i], 16);
            if (args[i] == "--repseedmode") repSeedMode = int.Parse(args[++i]);
            if (args[i] == "--repstage") repStage = int.Parse(args[++i]);            if (args[i] == "--still") still = true;
            if (args[i] == "--skip") skipOn = int.Parse(args[++i]);
            if (args[i] == "--framelock") frameLock = true;
            if (args[i] == "--bmsync") bmSync = true;
            if (args[i] == "--log") logPath = args[++i];
            if (args[i] == "--dirlog") dirLogPath = args[++i];
            if (args[i] == "--pinmult") pinMult = true;
            if (args[i] == "--unthrottle") unthrottle = true;
            if (args[i] == "--fps") fpsTarget = int.Parse(args[++i]);
            if (args[i] == "--nolasers") noLasers = true;
            if (args[i] == "--nocurve") noCurve = true;
            if (args[i] == "--nodbs") noDeathbomb = true;
            if (args[i] == "--exhist") exHistEvery = int.Parse(args[++i]);
            if (args[i] == "--meminput") memInputAddr = Convert.ToInt32(args[++i], 16);
        if (args[i] == "--gameinput")
        {
            if (i + 1 < args.Length && args[i + 1].Length > 0 && args[i + 1][0] != '-')
                gameInputAddr = Convert.ToInt32(args[++i], 16);
            else gameInputAddr = 0x4B9E50;     // g_CurFrameGameInput
        }
            if (args[i] == "--keepactive") keepActiveAddr = (int)ADDR_ISAPPACTIVE;         // stop focus loss from freezing the game
            if (args[i] == "--keepactiveaddr") keepActiveAddr = Convert.ToInt32(args[++i], 16);
            if (args[i] == "--pid") targetPid = int.Parse(args[++i]);
            if (args[i] == "--focusdist") focusDist = float.Parse(args[++i]);
            if (args[i] == "--bottommargin") bottomMargin = float.Parse(args[++i]);
            if (args[i] == "--lexi") lexiRoll = 1;
            if (args[i] == "--lexih") lexiH = int.Parse(args[++i]);
            if (args[i] == "--lexiq") lexiQuant = int.Parse(args[++i]);
            if (args[i] == "--lexifocus") lexiFocus = int.Parse(args[++i]);
            if (args[i] == "--lexim2") lexiM2 = 1;
            if (args[i] == "--lexcurve") lexCurve = true;
            if (args[i] == "--lexcurveoff") lexCurve = false;
            if (args[i] == "--lexpreonline") { lexPreOnline = int.Parse(args[++i]); lexPreOnlineExplicit = true; }
            if (args[i] == "--lexnoinv") noInvModel = true;
            if (args[i] == "--lexpad") lexPad = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            if (args[i] == "--lexlag") lexLag = int.Parse(args[++i]);
            if (args[i] == "--lexpre") lexPre = int.Parse(args[++i]);
            if (args[i] == "--lexbeam") lexBeamW = int.Parse(args[++i]);
            if (args[i] == "--lexbeamd") lexBeamD = int.Parse(args[++i]);
            if (args[i] == "--lexbeamseg") lexBeamSeg = int.Parse(args[++i]);
            if (args[i] == "--lexcurve2") lexCurve2 = true;
            if (args[i] == "--plannerv2") usePlannerV2 = true;
            if (args[i] == "--plannerv2off") usePlannerV2 = false;
            if (args[i] == "--pv2h") pv2H = int.Parse(args[++i]);
            if (args[i] == "--plannerv3") usePlannerV3 = true;
            if (args[i] == "--plannerv3off") usePlannerV3 = false;
            if (args[i] == "--pv3h") pv3H = int.Parse(args[++i]);
            if (args[i] == "--pv3w") pv3BeamW = int.Parse(args[++i]);
            if (args[i] == "--pv3fast") pv3Fast = int.Parse(args[++i]);
            if (args[i] == "--sandbox") sandboxMode = true;
            if (args[i] == "--sbxlag") sbxInputLag = int.Parse(args[++i]);
            if (args[i] == "--sbxpresent") sbxPresentEvery = int.Parse(args[++i]);
            if (args[i] == "--sbxsound") sbxSkipSound = (int.Parse(args[++i]) != 0) ? 0 : 1;
            if (args[i] == "--curvestat") curvestat = true;
            if (args[i] == "--salog" && i + 1 < args.Length) salogOn = int.Parse(args[++i]);
            if (args[i] == "--laserlegacy") lexLaser2 = false;
            if (args[i] == "--saldump") salDumpEvery = int.Parse(args[++i]);
            if (args[i] == "--recbin" && i + 1 < args.Length) recBinPath = args[++i];
            if (args[i] == "--recstride" && i + 1 < args.Length) recStride = int.Parse(args[++i]);
            if (args[i] == "--valnet" && i + 1 < args.Length) valNetPath = args[++i];
            if (args[i] == "--valnetstride" && i + 1 < args.Length) valNetStride = int.Parse(args[++i]);
            if (args[i] == "--valnetw" && i + 1 < args.Length) valNetW = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
            if (args[i] == "--valnetwall" && i + 1 < args.Length)
            {
                valNetWallScale = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (valNetWallScale < 0f) valNetWallScale = 0f;
            }
            if (args[i] == "--valnetalt" && i + 1 < args.Length)
            {
                valNetAltScale = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (valNetAltScale < 0f) valNetAltScale = 0f;
            }
            if (args[i] == "--reachgrid") rgEnabled = true;
            if (args[i] == "--rgstride" && i + 1 < args.Length)
            {
                rgStride = int.Parse(args[++i]);
                if (rgStride < 1) rgStride = 1;
            }
            if (args[i] == "--rgw" && i + 1 < args.Length)
            {
                float v = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (!float.IsNaN(v) && !float.IsInfinity(v)) rgW = v < 0f ? 0f : v;
            }
            if (args[i] == "--rgpad" && i + 1 < args.Length)
            {
                float v = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (!float.IsNaN(v) && !float.IsInfinity(v)) rgPad = v < 0f ? 0f : (v > 12f ? 12f : v);
            }
            if (args[i] == "--rgwall" && i + 1 < args.Length)
            {
                float v = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (!float.IsNaN(v) && !float.IsInfinity(v)) rgWallScale = v < 0f ? -1f : v;
            }
            if (args[i] == "--rgalt" && i + 1 < args.Length)
            {
                float v = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                if (!float.IsNaN(v) && !float.IsInfinity(v)) rgAltScale = v < 0f ? -1f : v;
            }
            if (args[i] == "--bconly" && i + 1 < args.Length) bcNetPath = args[++i];
            if (args[i] == "--p")
            {
                if (i + 1 < args.Length && args[i + 1] == "list") { Console.WriteLine(ParamString()); return; }
                SetParam(args[++i]);
            }
        }

        if (sandboxMode)
        {
            usePlannerV3 = true;
            fpsTarget = 0;
            frameLock = false;
            unthrottle = false;
            if (memInputAddr == 0) memInputAddr = 0x4B9E68;
        }

        // PlannerV3 online defaults:
        //   * TH07's calc chain has a built-in 1-frame input buffer (Prio 0 reads mailbox ->
        //     Prio 16 copies RawInput to GameInput -> Prio 8 Player consumes GameInput next frame).
        //     Thus both native 60fps --bmsync AND --sandbox --sbxlag 0 have exact 2-frame lag
        //     (lexPreOnline = 1); --sbxlag k adds k extra frames -> lexPreOnline = 1 + k.
        //   * readEvery = 1 (fresh bullet+enemy memory read every frame, ~0.32ms cost)
        //   * lexCurve2 = true (exact decompiled command-bullet predictor)
        if (usePlannerV3)
        {
            lexiRoll = 1;
            lexiFocus = 1;
            if (!lexPreOnlineExplicit) lexPreOnline = sandboxMode ? (1 + sbxInputLag) : 1;
            if (readEvery == 0) readEvery = 1;
            lexCurve2 = true;
        }
        if (bmSync && !sandboxMode)
        {
            try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High; } catch { }
        }
        ResetLaserTracker();
        // PlannerV2/V3's default horizon is longer than lexiH's default (8); the exact-laser
        // predictor is sized from lexiH, so extend it before the first ReadLasers().
        PlannerV2EnsureHorizon();
        PlannerV2Reset();
        PlannerV3EnsureHorizon();
        PlannerV3Reset();

        var procs = Process.GetProcessesByName("th07");
        if (procs.Length == 0) { Console.WriteLine("NO_PROC"); return; }
        Process target = procs[0];
        if (targetPid != 0) { foreach (var pr in procs) if (pr.Id == targetPid) target = pr; }
        hwnd = target.MainWindowHandle;
        hProc = OpenProcess(0x0400 | 0x0020 | 0x0008 | 0x0010, false, target.Id);
        if (hProc == IntPtr.Zero) { Console.WriteLine("OPEN_FAIL"); return; }
        // The pacer needs PROCESS_SUSPEND_RESUME, which the main handle deliberately does not
        // request (keep the proven launch path untouched). If this extra handle cannot be
        // opened, degrade to "no pacing" instead of failing the whole run.
        if (fpsTarget > 0)
        {
            hPace = OpenProcess(PROCESS_SUSPEND_RESUME, false, target.Id);
            if (hPace == IntPtr.Zero)
            {
                // `log` does not exist yet at this point (it is created further down), so this must
                // NOT call log.WriteLine: doing so threw a NullReferenceException and killed the bot
                // before it ever wrote a log file. Record it and flush it once the log exists.
                pacerNote = "PACER_DISABLED reason=OPEN_SUSPEND_RESUME_FAILED err=" + Marshal.GetLastWin32Error();
                Console.WriteLine(pacerNote);
                fpsTarget = 0;
            }
        }
        timeBeginPeriod(1);   // make Thread.Sleep(1) mean ~1 ms, not ~15.6 ms

        // --bench: micro-benchmark the dominant cost (full-array ReadProcessMemory) without
        // needing to start a run. Works against a game sitting on the title screen.
        bool bench = false;
        for (int i = 0; i < args.Length; i++) if (args[i] == "--bench") bench = true;
        if (bench)
        {
            int[] slotCounts = { 1025, 512, 256, 192, 128, 64 };
            Console.WriteLine("ReadProcessMemory cost vs bytes copied (bulletBuf, stride 0x" + BULLET_STRIDE.ToString("X") + ")");
            foreach (int slots in slotCounts)
            {
                int bytes = slots * BULLET_STRIDE;
                // warm up
                IntPtr rdw;
                for (int i = 0; i < 20; i++) ReadProcessMemory(hProc, (IntPtr)(int)ADDR_BULLETS, bulletBuf, bytes, out rdw);
                const int N = 300;
                long t0 = Stopwatch.GetTimestamp();
                for (int i = 0; i < N; i++)
                {
                    IntPtr rd;
                    ReadProcessMemory(hProc, (IntPtr)(int)ADDR_BULLETS, bulletBuf, bytes, out rd);
                }
                double ms = (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency * 1000.0 / N;
                Console.WriteLine("  slots=" + slots + " bytes=" + bytes + " ms_per_read=" + ms.ToString("F3")
                    + "  MB_per_s=" + (bytes / 1048576.0 / (ms / 1000.0)).ToString("F0"));
            }
            return;
        }

        RECT cr; GetClientRect(hwnd, out cr);
        POINT pt = new POINT(); pt.X = 0; pt.Y = 0;
        ClientToScreen(hwnd, ref pt);
        fieldScreenX = pt.X + FIELD_CX; fieldScreenY = pt.Y + FIELD_CY;

        if (debug)
        {
            screenDC = GetDC(IntPtr.Zero);
            memDC = CreateCompatibleDC(screenDC);
            BITMAPINFO bmi = new BITMAPINFO();
            bmi.h.biSize = (uint)Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bmi.h.biWidth = PW; bmi.h.biHeight = -PH; bmi.h.biPlanes = 1; bmi.h.biBitCount = 32; bmi.h.biCompression = 0;
            dib = CreateDIBSection(memDC, ref bmi, 0, out dibBits, IntPtr.Zero, 0);
            SelectObject(memDC, dib);
            Directory.CreateDirectory(@"C:\touhou\dbg");
        }

        log = new StreamWriter(logPath, false); log.AutoFlush = true;
        RecBinOpen();
        if (!string.IsNullOrEmpty(valNetPath))
        {
            if (ValNetLoad(valNetPath)) log.WriteLine("VALNET_LOADED path=" + valNetPath + " stride=" + valNetStride + " w=" + valNetW.ToString("F2"));
            else log.WriteLine("VALNET_LOAD_FAIL path=" + valNetPath);
        }
        if (rgEnabled)
            log.WriteLine("REACHGRID_ON stride=" + rgStride + " w=" + rgW.ToString("F2") + " pad=" + rgPad.ToString("F2") + " wall=" + rgWallScale.ToString("F2") + " alt=" + rgAltScale.ToString("F2"));
        if (!string.IsNullOrEmpty(bcNetPath))
        {
            if (BCNetLoad(bcNetPath)) log.WriteLine("BCNET_LOADED path=" + bcNetPath);
            else log.WriteLine("BCNET_LOAD_FAIL path=" + bcNetPath);
        }
        if (dirLogPath != null)
        {
            dirLog = new StreamWriter(dirLogPath, false); dirLog.AutoFlush = true;   // survive watchdog kills
            dirLog.WriteLine("kind,stage,val,startF,runFrames");
            log.WriteLine("DIRLOG " + dirLogPath);
        }
        if (pacerNote != null) log.WriteLine(pacerNote);   // see the hPace block: cannot log before this

        if (!sandboxMode)
        {
            SetForegroundWindow(hwnd);
            Thread.Sleep(400);
        }
        else
        {
            if (!SbxAttach(target.Id))
            {
                log.WriteLine("SBX_ATTACH_FAIL pid=" + target.Id);
                Console.WriteLine("SBX_ATTACH_FAIL pid=" + target.Id);
                return;
            }
            log.WriteLine(string.Format("SANDBOX_ATTACHED pid={0} lag={1} presentEvery={2} pinMult={3} pv3Fast={4} lexPreOnline={5}",
                target.Id, sbxInputLag, sbxPresentEvery, pinMult ? 1 : 0, pv3Fast, lexPreOnline));
        }
        if (fpsTarget > 0 && !unthrottle)
        {
            // A pacer without --unthrottle is a silent no-op: the game's own limiter (60 Hz
            // fullscreen vsync, or the 1.0/60.0 software gate) would still cap the rate, and our
            // suspend window would just fight it. Make the dependency explicit instead.
            unthrottle = true;
            log.WriteLine("PACER_IMPLIES_UNTHROTTLE fpsTarget=" + fpsTarget + " -> unthrottle=1");
        }
        if (unthrottle)
        {
            byte[] ub = new byte[] { 1 };
            IntPtr uw;
            WriteProcessMemory(hProc, (IntPtr)(int)ADDR_USERELPATH, ub, 1, out uw);
            log.WriteLine("UNTHROTTLED via 0x" + ADDR_USERELPATH.ToString("X8"));
        }
        if (keepActiveAddr != 0)
            log.WriteLine("KEEPACTIVE addr=0x" + keepActiveAddr.ToString("X8") +
                          " (g_GameWindow.isAppActive; the game keeps simulating while the window is unfocused," +
                          " without us stealing focus)");
        if (!noFire) SetZ(true);
        ReadShtData();

        int bombCooldown = 0;
        long statB = 0; int statF = 0;
        long goalFrames = 0;
        long statFB = 0, moveFramesB = 0, focusFramesB = 0;   // gameplay-only (a bullet is on screen)
        // ---- continuous safety metric ----
        // A run contains only ~5-10 deaths, so any fitness built on that integer is dominated by
        // run-to-run noise (measured: identical configs scored -499532 and -499378, a swing of
        // 1.5 deaths, while the search's "improvements" were 0.5 deaths). This accumulates a
        // per-frame quantity instead, so one run contributes thousands of samples:
        //   closeCall = sum of max(0, CLOSE_REF - gap)   (smaller = spent less time near danger)
        //   minGap    = the single worst clearance of the whole run
        const float CLOSE_REF = 12f;          // px; frames closer than this count as a close call
        double closeCall = 0, gapSum = 0;
        float minGap = 9999f;
        long gapFrames = 0;
        int idleFrames = 0, dialogueFrames = 0;
        int lastFs = -1, frozenCount = 0;
        bool seedDone = false;
        Dictionary<int, int> exHist = null;
        long missedFrames = 0;
        // ---- pacer state (doc 82): the slot schedule that defines the game's frame rate ----
        long pacePeriod = fpsTarget > 0 ? Stopwatch.Frequency / fpsTarget : 0;
        long paceNext = 0;
        long paceSlots = 0;
        long paceTimeout = 0;   // pacer slots where the game's frame counter did not advance
        long tResumeWait = 0;   // ticks spent waiting for one frame after NtResumeProcess
        long tPaceSys = 0;      // ticks spent inside NtResumeProcess + NtSuspendProcess
        long tPaceLate = 0;     // ticks past the slot deadline (spin overshoot / deschedule)
        long paceClamp = 0;     // slots that were already past when the pacer got there (wait skipped)
        if (fpsTarget > 0)
        {
            log.WriteLine("PACER target=" + fpsTarget + " periodTicks=" + pacePeriod +
                          " (suspend/resume; --unthrottle is required so the game has no limiter of its own)");
            // The deadline wait is a pure spin, so it cannot overshoot by more than microseconds on
            // its own. Raising this thread's priority removes the other explanation for the 0.81 ms
            // of lateness measured in-game (the thread being descheduled under load) - see doc 86.
            try
            {
                Thread.CurrentThread.Priority = ThreadPriority.Highest;
                log.WriteLine("PACER thread priority -> " + Thread.CurrentThread.Priority);
            }
            catch (Exception ex) { log.WriteLine("PACER priority set failed: " + ex.GetType().Name); }
        }
        var swRun = Stopwatch.StartNew();
        int lastHashBucket = -1;
        float maxPower = 0f;
        int startStage = 0;
        var sw = new Stopwatch();
        long swTotal = 0;

        uint lastBmUpd = bmSync ? ReadU32(ADDR_BM_UPDATE_COUNT) : 0u;
        for (int f = 0; f < maxFrames; f++)
        {
            int sbxSeq = 0;
            uint sbxGmFlags = 0;
            int sbxInvuln = 0;
            if (bmSync && !sandboxMode) lastBmUpd = ReadU32(ADDR_BM_UPDATE_COUNT);
            if (sandboxMode)
            {
                if (!SbxWaitFrame(out sbxSeq))
                {
                    log.WriteLine("SBX_TIMEOUT f=" + f);
                    break;
                }
            }
            sw.Restart();
            long loopT0 = Stopwatch.GetTimestamp();
            long readTicksBefore = tReadTicks;
            // meminput does not need the foreground to RECEIVE input - but the game still needs it
            // to SIMULATE (see ADDR_ISAPPACTIVE), so the guard below deliberately skips the only
            // SetForegroundWindow fallback. --keepactive is the fix that does not steal focus.
            if (!sandboxMode)
            {
                if (keepActiveAddr != 0) KeepActiveTick();
                if (memInputAddr == 0 && GetForegroundWindow() != hwnd) { SetForegroundWindow(hwnd); Thread.Sleep(20); }
            }

            long tS0 = Stopwatch.GetTimestamp();
            GameState gs;
            curFrame = f;
            if (sandboxMode)
            {
                SbxReadAll(out gs, out sbxGmFlags, out sbxInvuln);
            }
            else
            {
                gs = ReadState();
            }
            kSkip = false;
            tStateTicks += Stopwatch.GetTimestamp() - tS0;
            giLive = gs.stage >= 1;
            if (stopAtFs > 0 && gs.framesThisStage >= stopAtFs)
            {
                log.WriteLine("STOP_AT_FS f=" + f + " fs=" + gs.framesThisStage);
                break;
            }
            if (startStage == 0 && gs.stage > 0) startStage = gs.stage;
            if (gs.stage > 0 && gs.stage != startStage)
            {
                log.WriteLine("STAGE_CHANGE f=" + f + " " + startStage + " -> " + gs.stage);
                startStage = gs.stage;
                ResetLaserTracker();
                if (stopAtStage > 0 && gs.stage >= stopAtStage) { log.WriteLine("STOP_AT_STAGE f=" + f); break; }
            }
            // Practice mode has no stage change to watch, so the run ends when the stage
            // timer stops advancing. It keeps ticking through the boss dialogue and only
            // freezes once the stage chain is gone and the result screen is up - which is
            // exactly the point where the replay-save prompt needs to be driven by hand.
            if (frozenLimit > 0 && startStage >= 1)
            {
                if (gs.framesThisStage != lastFs) { lastFs = gs.framesThisStage; frozenCount = 0; }
                else frozenCount++;
                if (frozenCount > frozenLimit) { log.WriteLine("STAGE_FROZEN f=" + f + " fs=" + gs.framesThisStage); break; }
                // 通关后立即退出。结算/结局画面需要【一次新的按键按下】才会前进，而 bot 在
                // frozenCount > 15 之后已停止"松 Z 再按 Z"的敲击（见 inDialogue 的定义），
                // 于是会一直空等到 frozenLimit——失焦被限帧时可达十几分钟，而且会产出一行
                // 看起来像通关的 DONE（与失焦停滞无法区分）。
                // 判据用权威的 finished 标志 + lives>0：finished 在【通关和出局】都会置位，
                // 所以必须配 lives>0 才能排除出局（出局另有 LIVES_ZERO 处理）。
                // flags 在 G_GAMEMANAGER + 0x93D8（Menu.exe --state 打出的就是它）。
                uint gmFlagsNow = sandboxMode ? sbxGmFlags : ReadU32(G_GAMEMANAGER + 0x93D8);
                if (frozenCount > 60 && gs.lives > 0f && (gmFlagsNow & 0x10u) != 0)
                {
                    log.WriteLine("CLEARED_STOP f=" + f + " fs=" + gs.framesThisStage +
                                  " stage=" + gs.stage + " lives=" + gs.lives);
                    break;
                }
            }

            // ---- forced RNG seed ----
            // ---- replay seed ----
            // 官方回放是在每面开始调用 g_Rng.SetSeed(stageRngSeed)（ReplayManager.cpp:413）。
            // 我们要复刻的是"种子的写入时机"，所以提供两种策略，用实测判定哪种能复现：
            //   0 = 第一次看到目标面就写一次（最早可观测时刻）
            //   1 = framesThisStage==0 期间反复写，到 >=1 冻结（覆盖掉关卡初始化期间的抽数）
            if (repMode && repSeed >= 0 && repSeedMode >= 0 && gs.stage == repStage)
            {
                bool doWrite = (repSeedMode == 0 && !seedDone)
                            || (repSeedMode == 1 && gs.framesThisStage == 0);
                if (doWrite)
                {
                    byte[] sb = new byte[8];
                    sb[0] = (byte)(repSeed & 0xFF); sb[1] = (byte)((repSeed >> 8) & 0xFF);
                    sb[2] = sb[0]; sb[3] = sb[1];
                    IntPtr wr2;
                    WriteProcessMemory(hProc, (IntPtr)(int)G_RNG, sb, 8, out wr2);
                    repSeedWrites++;
                    if (repSeedMode == 0)
                    {
                        seedDone = true;
                        log.WriteLine("REP_SEED mode=0 value=0x" + repSeed.ToString("X4") + " at_fs=" + gs.framesThisStage);
                    }
                }
                if (repSeedMode == 1 && gs.framesThisStage >= 1 && !seedDone)
                {
                    seedDone = true;
                    log.WriteLine("REP_SEED mode=1 value=0x" + repSeed.ToString("X4") + " writes=" + repSeedWrites + " frozen_at_fs=" + gs.framesThisStage);
                }
            }            // Rewritten every bot frame until the stage timer passes `seedUntil`, so the RNG
            // state at that game frame is identical in every run no matter when the bot was
            // launched. (Writing once at "the first frame the bot sees" would not be enough:
            // the number of draws before that point drifts with the launcher's timing, which
            // shifts the whole sequence.)
            if (!sandboxMode && fixSeed >= 0 && !seedDone && gs.framesThisStage >= seedAt)
            {
                byte[] sb = new byte[8];
                sb[0] = (byte)(fixSeed & 0xFF); sb[1] = (byte)((fixSeed >> 8) & 0xFF);
                sb[2] = sb[0]; sb[3] = sb[1];
                sb[4] = 0; sb[5] = 0; sb[6] = 0; sb[7] = 0;
                IntPtr wr;
                WriteProcessMemory(hProc, (IntPtr)(int)G_RNG, sb, 8, out wr);
                seedDone = true; log.WriteLine("SEED_FIXED value=" + fixSeed + " at_fs=" + gs.framesThisStage);
            }
            // ---- death forensics ----
            bool diedThisFrame = false;
            if (gs.deaths > lastDeaths)
            {
                diedThisFrame = true;
                lastDeaths = gs.deaths;
                log.WriteLine(string.Format("DEATH f={0} fs={1} stage={2} deaths={3:F0} lives={4:F0} bombs={5:F0} power={6:F1} ps={7} rt={8} p=({9:F1},{10:F1}) mb=0x{11:X3} kz={12}",
                    f, gs.framesThisStage, gs.stage, gs.deaths, gs.lives, gs.bombs, gs.power,
                    gs.playerState, gs.respawnTimer, gs.px, gs.py, lastMask, kZ ? 1 : 0));
                DumpRing("SNAP");
                if (salogOn != 0)
                {
                    // 场记落在 <logdir>\salog\<logbase>_s<stage>_fs<fs>_n<k>.salog，便于 --oracledir 批量审计
                    string slDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(logPath), "salog");
                    System.IO.Directory.CreateDirectory(slDir);
                    string slBase = System.IO.Path.GetFileNameWithoutExtension(logPath);
                    SalogDump(f, gs, System.IO.Path.Combine(slDir,
                        slBase + "_s" + gs.stage + "_fs" + gs.framesThisStage + "_n" + (salogDumps + 1) + ".salog"));
                }
            }

            if (gs.power > maxPower) maxPower = gs.power;
            // ---- frame lock ----
            // The loop runs at ~87 Hz while the game ticks at 60 Hz, so without this the
            // bot makes a different number of decisions per game frame from run to run - the
            // main reason two runs with identical settings still diverge. Decide exactly
            // once per game frame and just keep re-asserting the input in between.
            if (fpsTarget == 0 && frameLock && gs.framesThisStage == lastDecisionFs)
            {
                PushInput();
                // Sleep(0) yields the CPU and can hand it away for several milliseconds, while
                // a game frame at high speed lasts well under one - that is what made the bot
                // skip game frames and act on stale predictions. Spin instead.
                Thread.SpinWait(200);
                continue;
            }
            // 不再要求 frameLock：unthrottle 下也会漏帧，必须看得见（旧写法让这个计数器恒为 0）
            if (lastDecisionFs >= 0 && gs.framesThisStage > lastDecisionFs + 1)
                missedFrames += gs.framesThisStage - lastDecisionFs - 1;
            lastDecisionFs = gs.framesThisStage;
            // effectiveFramerateMultiplier is recomputed every frame from the actual frame
            // time and lands anywhere in 1.0001..1.0169; EnemyManager scales movement and
            // damage by it, which is enough to shift an enemy death by one frame. That is
            // exactly the residual divergence seen with the seed fixed and input frame
            // locked, so pin the multiplier to exactly 1.0.
            if (!sandboxMode && pinMult)
            {
                byte[] fb = BitConverter.GetBytes(1.0f);
                IntPtr wp;
                WriteProcessMemory(hProc, (IntPtr)(int)(G_SUPERVISOR + OFF_FRAMERATE_MULT), fb, 4, out wp);
            }
            // livesRemaining counts SPARE lives (the HUD stars): a fresh Easy run shows 2.
            // Reaching 0 means the next death is game over, which is where we stop.
            if (gs.lives <= 0f && startStage >= 1 && f > 120) { log.WriteLine("LIVES_ZERO f=" + f); break; }
            if (!sandboxMode)
            {
                if (f % 8 == 0) ReadShtData();

                curFrame = f;
                long tE0 = Stopwatch.GetTimestamp();
                if (frameLock || readEvery > 0 || f % 2 == 0) { ReadBullets(); ReadEnemies(); }
                else Extrapolate();
                tEnemyTicks += Stopwatch.GetTimestamp() - tE0;   // 含 ReadEnemies（ReadBullets 已在 readMs 里）
                long tL0 = Stopwatch.GetTimestamp();
                ReadLasers(gs.stage, gs.framesThisStage);   // only 50 KB, cheap enough every frame
                tLaserTicks += Stopwatch.GetTimestamp() - tL0;
                if (f % 4 == 0) ReadItems();
            }
            if (salogOn != 0) { if (salogCool > 0) salogCool--; SalogTick(f, gs); }
            // doc145 续：定期 dump。旧路径只在死亡时 dump，探针局若不死就抓不到带 R 行的真实激光语料；
            // 这里在“有激光原始结构”的帧上按固定间隔存一份，缺省 salDumpEvery=0 完全不动。
            if (salogOn != 0 && salDumpEvery > 0 && nLzRaw > 0 && gs.framesThisStage % salDumpEvery == 0)
            {
                string pdDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(logPath), "salog");
                System.IO.Directory.CreateDirectory(pdDir);
                string pdBase = System.IO.Path.GetFileNameWithoutExtension(logPath);
                SalogDump(f, gs, System.IO.Path.Combine(pdDir, pdBase + "_s" + gs.stage + "_fs" + gs.framesThisStage + "_p" + (salogDumps + 1) + ".salog"));
            }
            int nb = nBullets;

            // The Z key is held down permanently so the bot always shoots, but a held key
            // produces no new key-down event and the game only advances dialogue on a fresh
            // press. PCB stage 1 has a pre-boss conversation, and without this the bot sat
            // through it for 2280 frames (38 s) doing nothing. Nothing on screen for ~45
            // frames means dialogue, so briefly release and re-press Z.
            bool quiet = (nb == 0 && nItems == 0);
            if (quiet) idleFrames++; else idleFrames = 0;
            // frozenCount>60 时游戏的主循环被冻住（等按键的过场/结算屏），此时如果仍坚持
            // "冻住就别敲 Z" 就永远出不来：2026-11-02 的 p7a 局在第 3 面 boss 打完后卡了 2500 迭代。
            // 所以长冻结时恢复敲击（每 12 帧一次，见下面 idleFrames % 12）。
            bool inDialogue = idleFrames > 45 && (frozenCount < 15 || frozenCount > 60);
            bool dlgPulseZOff = false;
            if (inDialogue)
            {
                dialogueFrames++;
                if (!noFire)
                {
                    if (sandboxMode || fpsTarget > 0 || bmSync)
                    {
                        // Frame-exact Z release pulse (zero Thread.Sleep stall in lockstep/paced/bmsync runs)
                        if (idleFrames % 6 == 0) dlgPulseZOff = true;
                    }
                    else if (idleFrames % 12 == 0)
                    {
                        SetZ(false);
                        PushInput();
                        Thread.Sleep(30);
                        SetZ(true);
                        PushInput();
                    }
                }
            }

            if (bombCooldown > 0) bombCooldown--;

            // ---- goal ----
            float gx, gy;
            bool pursuing = ComputeGoal(gs.px, gs.py, gs.power, gs.bombs, gs.difficulty, gs.bossOk, gs.bossX, gs.bossY, out gx, out gy);
            if (pursuing) goalFrames++;

            // ---- decide FOCUS before planning ----
            // The planner has to know how fast the player will actually move. Deciding focus
            // afterwards (as the previous version did) meant every prediction assumed the
            // unfocused speed of 4.0 px/frame while the bot was in fact usually holding
            // Shift and travelling at 1.6 - a 2.5x error in its own displacement, which
            // corrupted both the collision sweep and the look-ahead position used to score
            // item collection.
            float px = gs.px, py = gs.py;
            lastPx = px; lastPy = py;   // 供预测精度记录器（aim 类重定向）用
            float nearest = Clearance(px, py, 999f);
            // bestTier is only known after the search, so the "do not crawl while safely
            // collecting" clause uses last frame's tier. That keeps this change to exactly
            // one thing - the speed the planner assumes - so any difference in the results
            // is attributable to it.
            bool useFocus;
            if (focusPolicy == 1)
            {
                // 机器式：默认吃满 4.0 全速去避弹，只在"要收道具/需要自机狙"时减速，
                // 且危险越近越不该减速。altFocus 兜底（下面）仍可在更安全时改回 focus。
                useFocus = !noFocus && pursuing && prevBestTier < 3 && nearest > 40f;
            }
            else
            {
                useFocus = !noFocus && (nearest < focusDist) && !(pursuing && prevBestTier >= 3);
            }
            float spd = useFocus ? focusSpeed : playerSpeed;
            float sdg = useFocus ? speedDiagonalFocus : speedDiagonal;

            // ---- per direction: survival tick ----
            // 当 sel17 != 0 时数组扩到 18：ci<9 = 当前步长，ci>=9 = 另一个步长（同一个方向）。
            // 这是为了复现 twinject 的动作空间（8 方向 × {普通,低速} + 不动 = 17 个候选）。
            bool sel17on = (sel17 != 0);
            int nCand = sel17on ? 18 : 9;
            float[] tick = new float[18];
            float[] clampVX = new float[18], clampVY = new float[18];   // 夹紧后的实际速度（供出界时间用）
            float[] dirScore = new float[9];   // 逐方向打分留档，供时空可达硬约束重排
            // 关键：本数组【只在 tier[d]==bestTier 的分支里】被赋值（见下面的打分段），
            // 越层方向永远是"未评估"。显式初始化成 -inf，让"未评估"不可能冒充一个分数
            // （旧版是默认 0.0f，而 0.0f 会赢过任何负分 —— viabH8b 崩塌的主因）。
            for (int d0 = 0; d0 < 9; d0++) dirScore[d0] = float.NegativeInfinity;
            // ---- 折线硬筛选：先丢掉"沿该方向走 polyLen 帧内必被命中"的方向 ----
            bool[] dirBlocked = new bool[9];
            // 长时域存活长度（软加分）；d=0（不动）不加分 —— 反退化守卫，见 PolyDirAlive 注释
            float[] dirAlive9 = new float[9];
            if (polyAliveW != 0 && nb > 0) { PolyAliveNearInit(px, py); PolyDirAlive(px, py, polyAliveSegs, polyAliveSegLen, dirAlive9); }
            // ③ 目标驱动的穿缝：每帧解一次"缝在哪"（软加分用；找不到缝只是不起作用，不会退化）
            if (gapW != 0 && nb > 0) FindRingGap(px, py);
            if (polyFilter > 0 && nb > 0 && polyLen > 0)
            {
                int nUsable = 0;
                for (int pd = 0; pd <= 8; pd++)
                {
                    bool ok = false;
                    for (int pfi = 0; pfi <= 1; pfi++)
                    {
                        float pspd = (pfi == 1) ? focusSpeed : playerSpeed;
                        float psdg = (pfi == 1) ? speedDiagonalFocus : speedDiagonal;
                        float pvx, pvy;
                        if (DDIA[pd]) { pvx = DSIGNX[pd] * psdg; pvy = DSIGNY[pd] * psdg; }
                        else { pvx = DIRX[pd] * pspd; pvy = DIRY[pd] * pspd; }
                        float pqx = px + pvx, pqy = py + pvy;
                        if (pqx < minX) pqx = minX; if (pqx > maxX) pqx = maxX;
                        if (pqy < minY) pqy = minY; if (pqy > maxY) pqy = maxY;
                        float pax = (pqx - px) / (float)polyLen, pay = (pqy - py) / (float)polyLen;
                        if (PolySegTick(px, py, pax, pay, 0f, (float)polyLen) >= (float)polyLen) { ok = true; break; }
                    }
                    dirBlocked[pd] = !ok;
                    if (ok) nUsable++;
                }
                // 全部被筛掉 => 不存在安全方向，此时不该强行筛选（否则等于没有选择）
                if (nUsable == 0) { for (int pd = 0; pd <= 8; pd++) dirBlocked[pd] = false; }
            }
            int[] tier = new int[9];
            int[] tier18 = new int[18];      // sel17=3 的联合 argmax 用：全部 18 格的生存层
            int bestTier = -1;
            int bestTier18 = -1;
            long tT0 = Stopwatch.GetTimestamp();
            bool skipLegacySweep = bcNetLoaded || (usePlannerV3 && (nb + nEnemies + nSoftEnemies + nLaserCells + nLzRaw > 0));
            if (skipLegacySweep)
            {
                bestTier = 4; bestTier18 = 4;
                for (int cdi = 0; cdi < nCand; cdi++) { tick[cdi] = horizon; tier18[cdi] = 4; if (cdi < 9) tier[cdi] = 4; }
            }
            for (int cdi = 0; !skipLegacySweep && cdi < nCand; cdi++)
            {
                int d = cdi < 9 ? cdi : cdi - 9;
                // cdi>=9 的那一半用另一个步长（twinject 的 F 前缀动作）
                bool candFocus = cdi < 9 ? useFocus : !useFocus;
                float cspd = candFocus ? focusSpeed : playerSpeed;
                float csdg = candFocus ? speedDiagonalFocus : speedDiagonal;
                // Player.cpp:1345 sets horizontalSpeed = verticalSpeed = speedDiagonal on a
                // diagonal, and this build reports speedDiagonal = 2.828 = speed / sqrt(2),
                // so a diagonal really does travel "speed" px along its axis - which is what
                // DIRX/DIRY encode. The per-axis values are used directly here so the
                // focused and unfocused cases are both exact.
                float pvx, pvy;
                if (DDIA[d]) { pvx = DSIGNX[d] * csdg; pvy = DSIGNY[d] * csdg; }
                else { pvx = DIRX[d] * cspd; pvy = DIRY[d] * cspd; }
                if (wallClamp >= 1)
                {
                    // 游戏把自机位置夹在 [minX,maxX]x[minY,maxY] 里，所以指向墙外的分量
                    // 实际位移是 0。bot 原来按完整速度做扫掠 -> 以为自己"往左下让开了"，
                    // 实际在底边没有向下位移，于是被普通直线弹直接命中（doc 47）。
                    bool bx = (px + pvx < minX || px + pvx > maxX);
                    bool by = (py + pvy < minY || py + pvy > maxY);
                    if (bx) pvx = 0f;
                    if (by) pvy = 0f;
                    if (wallClamp >= 2)
                    {
                        // 更精确：一轴被挡时，另一轴吃【整速】而不是对角分量。
                        // 实测依据：指令 dir=7(左下) focus 时名义 (-1.13,+1.13)，
                        // 而实测速度是 (-1.60, 0.00) —— x 上是整速 1.6，不是 1.131。
                        float full = candFocus ? focusSpeed : playerSpeed;
                        if (bx && !by) pvy = DIRY[d] * full;
                        if (by && !bx) pvx = DIRX[d] * full;
                    }
                }
                clampVX[cdi] = pvx; clampVY[cdi] = pvy;
                // NOTE: the playfield wall is deliberately NOT part of this tick. Reaching a
                // wall is harmless, but treating it as a "collision in 88 frames" demoted
                // every direction that headed anywhere and left standing still as the only
                // member of the top tier - which is what used to freeze the bot at <5%
                // moving. Wall clamping is handled in the scoring pass instead.
                float t = horizon;
                for (int i = 0; i < nb; i++)
                {
                    // BulletManager.cpp:993 does `pos += velocity` every frame, but when
                    // exFlags is set the command system rewrites the velocity first.
                    // 0x80 = UpdateBulletDirChangeAimAtPlayer: the bullet re-aims at us
                    // every single frame, so linear extrapolation is exactly wrong here.
                    float bvx = bullets[i].vx * bullets[i].vmul, bvy = bullets[i].vy * bullets[i].vmul;
                    if (aimMode == 0 && (bullets[i].ex & 0x80) != 0)
                    {
                        float dx = px - bullets[i].x, dy = py - bullets[i].y;
                        float dd = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (dd > 1e-3f)
                        {
                            float sp = (float)Math.Sqrt(bvx * bvx + bvy * bvy);
                            if (sp < 0.2f) sp = 2f;
                            bvx = dx / dd * sp; bvy = dy / dd * sp;
                        }
                    }
                    if (!noCurve && (bullets[i].ex & 0x30) != 0) continue;   // handled by the path test below
                    float ht;
                    int spn = bullets[i].sp;
                    if (spn > 0)
                    {
                        // 两段式：前 sp 帧按 v*vmul 慢速移动且【不可致命】（真机制里生成动画
                        // 期间 goto update_timers 跳过 do_collision），之后按全速 v 移动。
                        // 所以致命时间 = sp + (从 sp 帧后的双方位置、以全速算出的相遇时间)。
                        float n = spn;
                        float bx2 = bullets[i].x + bvx * n;
                        float by2 = bullets[i].y + bvy * n;
                        ht = n + SweptBox(px + pvx * n, py + pvy * n, pvx, pvy,
                                          bx2, by2, bullets[i].hw, bullets[i].hh,
                                          bullets[i].vx, bullets[i].vy);
                    }
                    else
                    {
                        ht = SweptHit(px, py, pvx, pvy, ref bullets[i], bvx, bvy);
                    }
                    // ---- 自机狙（ex&0x80）的【纯追踪】修正（doc 79 第 3 条）----
                    // 上面只把弹"朝自机重定向一次"就按直线扫掠；真机制是【每帧】重定向
                    // （UpdateBulletDirChangeAimAtPlayer），实测 12 帧就偏出 18~27px，
                    // 而且误差几乎全在垂直方向 —— 也就是"往侧面闪开"这条直觉对它无效。
                    // 便宜且解析的量是【视线闭合速率】：
                    //     closing = s + r̂·u      r̂ = 从自机指向弹的单位向量（= 弹飞行方向的反向）
                    //     s = 弹的模型速度（含 vmul）; u = 该候选方向下自机的速度（已含贴墙夹紧）
                    // 命中时间 ≈ d / closing。与直线模型取 min ⇒ 严格不比原来乐观。
                    if (aimPursuit != 0 && aimMode == 0 && (bullets[i].ex & 0x80) != 0)
                    {
                        float rx = bullets[i].x - px, ry = bullets[i].y - py;
                        float rd = (float)Math.Sqrt(rx * rx + ry * ry);
                        float sp2 = (float)Math.Sqrt(bvx * bvx + bvy * bvy);
                        if (rd > 1e-3f && sp2 > 0.05f)
                        {
                            float closing = sp2 + (rx * pvx + ry * pvy) / rd;
                            if (closing > 0.05f)
                            {
                                float tp = rd / closing;
                                if (spn > 0) tp += spn;      // 生成动画期间不可致命 ⇒ 保守地往后挪
                                if (tp < ht) ht = tp;
                            }
                        }
                    }
                    if (ht < t) t = ht;
                }
                // command-driven bullets: walk their precomputed path and test the player's
                // position at the matching frame
                for (int ci = 0; ci < nCurve; ci++)
                {
                    int baseIdx = ci * CURVE_MAXK * 2;
                    int kn = curveN[ci];
                    float hwx = curveHW[ci] + pHalf, hwy = curveHH[ci] + pHalf;
                    for (int k = 0; k < kn; k++)
                    {
                        float fr = (k + 1) * CURVE_STRIDE;
                        if (fr >= t) break;
                        float plx = px + pvx * fr, ply = py + pvy * fr;
                        if (Math.Abs(curvePts[baseIdx + k * 2] - plx) < hwx &&
                            Math.Abs(curvePts[baseIdx + k * 2 + 1] - ply) < hwy)
                        { t = fr; break; }
                    }
                }
                // enemy bodies are lethal too - this is what killed the previous build at
                // frame 1860 while only two bullets were on screen
                for (int i = 0; i < nEnemies; i++)
                {
                    float ht = SweptBox(px, py, pvx, pvy, enemies[i].x, enemies[i].y,
                                        enemies[i].hw, enemies[i].hh, enemies[i].vx, enemies[i].vy);
                    if (ht < t) t = ht;
                }
                // laser beams, as their chain of sample boxes
                for (int i = 0; i < nLaserCells; i++)
                {
                    float ht = SweptBox(px, py, pvx, pvy, laserCells[i].x, laserCells[i].y,
                                        laserCells[i].hw, laserCells[i].hh, 0f, 0f);
                    if (ht < t) t = ht;
                }
                tick[cdi] = t;
                // 层次只按【当前步长】的那一半写回 tier（cdi<9）：这样 sel17=0 时语义与原来完全一致。
                // tier18 记录全部 18 格，供 sel17=3 的"联合 argmax"用。
                tier18[cdi] = t >= 240f ? 4 : t >= 90f ? 3 : t >= 30f ? 2 : t >= 10f ? 1 : 0;
                if (tier18[cdi] > bestTier18) bestTier18 = tier18[cdi];
                if (cdi < 9)
                {
                    // Buckets so that one extra tier always beats any amount of positioning
                    // preference. Chosen from measured survival: below ~10 frames a hit is
                    // essentially certain, 30+ means the next half second is clear.
                    tier[d] = tier18[cdi];
                    if (tier[d] > bestTier) bestTier = tier[d];
                }
            }

            tTickTicks += Stopwatch.GetTimestamp() - tT0;   // tick 扫掠段计时结束
            // ---- inside the safest tier, optimise position ----
            int bestDir = 0;
            float bestScore = -1e18f;
            // Chasing items is only allowed when the next ~30 frames are clear; below that
            // the bot plays purely defensively and drifts home.
            // During the border every item on screen is auto-collected, so chasing items is
            // pointless; and a hit inside the border is free (CheckGraze -> BreakBorder), so the
            // only thing that matters is surviving to use the full 7 seconds. Drop the item goal
            // and stop penalising upward movement.
            bool inBorder = borderActive && gs.borderState == BSTATE_ACTIVE;
            bool noHazards = (nb + nEnemies + nSoftEnemies + nLaserCells + nLzRaw == 0);
            bool pv3SafeCol = noHazards || (pv3LastSurv >= pv3H && pv3LastNear >= 12f && pv3LastViable >= 6);
            bool collect = pursuing && !inBorder && (usePlannerV3 ? pv3SafeCol : bestTier >= collectGate);
            float tgtX = collect ? gx : homeX;
            float tgtY = collect ? gy : homeY;
            long tC0 = Stopwatch.GetTimestamp();
            // ---- P6a hotspot bookkeeping (doc 106) ----
            int hotPrev = curHot;
            curHot = HotIdFor(gs.stage, gs.framesThisStage);
            if (curHot != hotPrev)
            {
                if (curHot >= 0)
                    log.WriteLine(string.Format("HOT_ON id={0} stage={1} fs={2} kind={3} p={4:F1},{5:F1} nb={6} tier={7} hotW={8:F2}",
                        curHot, gs.stage, gs.framesThisStage, HOT_KIND[curHot], px, py, nb, bestTier, hotW));
                else
                    log.WriteLine(string.Format("HOT_OFF id={0} stage={1} fs={2} p={3:F1},{4:F1} nb={5} tier={6}",
                        hotPrev, gs.stage, gs.framesThisStage, px, py, nb, bestTier));
            }
            // ---- P6a hot penalty, current-frame position, for reference ----
            float hotHere = HotPenalty(curHot, px, py);
            // ---- P2: boss aim gate (doc 108) ----
            // The bot holds Z forever, but its shot only travels straight up, so damage depends
            // entirely on x alignment with the boss - which it never even read. Now it can be
            // nudged under the boss, but only when that cannot cost safety:
            //   - aimW=0 (default) keeps the old behaviour exactly
            //   - never inside a class-A hotspot window (there the wall is the threat)
            //   - only when the boss is inside the field and we are below it
            bool bossAimOk = aimW > 0f && gs.bossOk && curHot < 0
                             && (aimSkipStage <= 0 || gs.stage != aimSkipStage)
                             && py > gs.bossY + 24f
                             && gs.bossX > minX + 4f && gs.bossX < maxX - 4f;
            if (gs.spellIdx != lastSpellIdx)
            {
                log.WriteLine(string.Format("SPELL f={0} fs={1} stage={2} idx={3} active={4} sec={5} frames={6} hp={7}/{8} p={9:F1},{10:F1}",
                    f, gs.framesThisStage, gs.stage, gs.spellIdx, gs.spellActive ? 1 : 0, gs.spellSec,
                    gs.spellFrames, gs.bossLife, gs.bossMaxLife, px, py));
                lastSpellIdx = gs.spellIdx;
            }
            if (bossLogEvery > 0 && gs.bossOk && (f % bossLogEvery) == 0)
                log.WriteLine(string.Format("BOSS f={0} fs={1} stage={2} p=({3:F1},{4:F1}) boss=({5:F1},{6:F1}) hp={7}/{8} spell={9} sf={10} aim={11}",
                    f, gs.framesThisStage, gs.stage, px, py, gs.bossX, gs.bossY,
                    gs.bossLife, gs.bossMaxLife, gs.spellIdx, gs.spellFrames, bossAimOk ? 1 : 0));
            int lexBestDir = -1; float lexBestScore = -1e18f; int lexBestSurv = -1; float lexBestQ = -1e18f;
            // M3 (2026-11-21, doc122): with lexiRoll != 0 the weighted planner below never writes
            // bestDir (it keeps the "stay" init from :5356), so the M2' veto was rolling out the
            // do-nothing direction instead of the planner's pick and the bot camped (82% windows
            // with zero displacement). Track the planner's own argmax here for the veto baseline
            // and for the fallback direction.
            int planBestDir = -1; float planBestScore = -1e18f;
            dbgLexDir = -1; dbgPlanDir = -1; dbgLexSurv = -1; dbgBaseSurv = -1; dbgOver = -1;
            // ---- Stage1 P0-2 (doc142): online action-delay prefix ----
            // doc129 measured dp(f) = dir(pdir(f-3)): at decision frame f the displacements of
            // f+1/f+2 are already locked by the commands written at f-2/f-1. Feed those two
            // committed commands into the rollout as a fixed prefix (the beam branch has done
            // this since the port); without it the 18 candidates treat 8.0px of phantom motion
            // as free, i.e. 1.66x the real 4.0px-per-frame kill radius.
            if (lexiRoll != 0 && !repMode)
            {
                lexPre = lexPreOnline < 0 ? 0 : (lexPreOnline > 3 ? 3 : lexPreOnline);
                for (int q = 0; q < 4; q++)
                {
                    if (q < lexPre && lexWrN >= (lexPre - q))
                    {
                        int hIdx = (lexWrN - (lexPre - q)) & 7;
                        lexPreD[q] = lexWrD[hIdx];
                        lexPreF[q] = lexWrF[hIdx] ? 1 : 0;
                    }
                    else
                    {
                        lexPreD[q] = -1;
                        lexPreF[q] = 0;
                    }
                }
            }
            // ---- Stage1 P0-3 (doc142): invulnerability/protection window ----
            // Player.cpp:999-1036: only state==ALIVE can actually be killed; SPAWNING/DEAD/
            // INVULNERABLE/BORDER are immune (a BORDER hit only breaks the border). Remaining
            // invulnerable frames come from invulnerabilityTimer.current.
            lexSafe = 0;
            if (!noInvModel)
            {
                int pst = gs.playerState;
                if (pst != PSTATE_ALIVE)
                {
                    int invL = 999;
                    if (pst == PSTATE_INVULNERABLE)
                    {
                        invL = sandboxMode ? sbxInvuln : (int)ReadU32(G_PLAYER + OFF_PL_INVULN_CUR);
                        if (invL < 0 || invL > 600) invL = 0;    // sanity check failed -> no window
                        if (invL > invMaxSeen) invMaxSeen = invL;
                    }
                    lexSafe = invL < lexiH ? invL : lexiH;
                    if (lexSafe < 0) lexSafe = 0;
                    invSafeFrames++;
                }
            }
            for (int d = 0; !skipLegacySweep && d < 9; d++)
            {
                // M1'：字典序内核打开时不做 tier 硬过滤（doc119：硬过滤把同层压平、加权目标和生存项
                // 权重过低是病根）。关闭时保持旧语义，老行为逐字节不变。
                if (lexiRoll == 0 && tier[d] != bestTier) continue;
                // same per-axis speeds the tick search used, so the predicted landing spot
                // is where the player will really be
                float pvx = DDIA[d] ? DSIGNX[d] * sdg : DIRX[d] * spd;
                float pvy = DDIA[d] ? DSIGNY[d] * sdg : DIRY[d] * spd;
                float rawX = px + pvx * lookahead;
                float rawY = py + pvy * lookahead;
                // a direction that spends its motion on a wall achieves less than it looks
                // like it should, so charge for the movement that gets thrown away
                float tx = rawX < minX + 2f ? minX + 2f : rawX > maxX - 2f ? maxX - 2f : rawX;
                float ty = rawY < minY + 2f ? minY + 2f : rawY > maxY - 2f ? maxY - 2f : rawY;
                float waste = Math.Abs(rawX - tx) + Math.Abs(rawY - ty);
                float dx = tx - tgtX, dy = ty - tgtY;
                float gd = (float)Math.Sqrt(dx * dx + dy * dy);
                float clr = Clearance(tx, ty, 60f);
                // ---- 2nd-order (one-step-lookahead) term ----
                // Forensics: in 126/126 pre-death frames the nearest hazard was a PLAIN bullet
                // (ex=0x0000) closing with <=30 frames of warning, while the chosen direction
                // still looked safe (tier 4). So the model is right and the information is
                // there - the failure is that a single-step greedy check cannot see that this
                // direction lands in a dead end. Cheap 2nd-order test: freeze the player at the
                // landing spot and let every bullet keep flying; how long until one arrives?
                // Reuses SweptBox, so cost is one extra sweep per direction (~2x the tick pass).
                float land = 600f;
                for (int i = 0; i < nb; i++)
                {
                    float lt = SweptBox(tx, ty, 0f, 0f, bullets[i].x, bullets[i].y,
                                        bullets[i].hw, bullets[i].hh, bullets[i].vx * bullets[i].vmul, bullets[i].vy * bullets[i].vmul);
                    if (lt < land) land = lt;
                }
                float landScore = (land < landCap ? land : landCap) * landW;
                // ROOM: how much space is left before the nearest wall. The old score charged
                // for motion that the wall throws away (waste) but never for STANDING next to a
                // wall - so once the bot was pinned at x~9.6 half its escape directions were
                // simply gone and it could not get out. Measured on practice Easy stage 6:
                // 4 of 5 deaths were on a border, 3 of them in the bottom-left corner. This
                // term makes an open position worth more than a tight one.
                float roomRaw = Math.Min(Math.Min(tx - minX, maxX - tx), Math.Min(ty - minY, maxY - ty));
                if (roomRaw < 0f) roomRaw = 0f;
                if (roomRaw > roomCap) roomRaw = roomCap;
                float score = -gd * 0.7f + clr * 1.0f - waste * 0.5f + roomRaw * roomW + landScore;
                // Within the top tier every direction already survives 240+ frames, so the
                // tier alone cannot tell a wide-open escape from a soon-to-close pocket.
                // A small bonus on the raw survival time breaks that tie and keeps the bot
                // out of dead ends, without being able to outvote the tier itself or the
                // goal by much.
                float tt = tick[d] < 600f ? tick[d] : 600f;
                score += tt * ttW;
                // Getting pinned against the bottom edge is how this bot actually lost
                // bombs: bullets come from above, so at maxY the only escape is sideways
                // and a closing wall of bullets is then unavoidable. Keep a margin.
                float bmEff = BmEffective(gs.bombs);
                float bottomRoom = maxY - ty;
                if (bottomRoom < bmEff) score -= (bmEff - bottomRoom) * edgeW;
                // ---- P6a: inside a class-A window the wall is the trap, not the bullets ----
                score += HotPenalty(curHot, tx, ty);
                if (bossAimOk) score += AimPenalty(aimW, tx, gs.bossX);
                if (hotMode > 0 && curHot >= 0 && HOT_KIND[curHot] == 1)
                {
                    float edHereV = EdgeDist(px, py);
                    if (edHereV < hotMin && EdgeDist(tx, ty) < edHereV + 1f) score -= 100000f;
                }
                if (d == lastDir) score += persistW;                 // they re-adjust every ~4-7 frames
                if (reverseW > 0f && lastDir != 0 && d != 0 &&
                    DIRX[d] == -DIRX[lastDir] && DIRY[d] == -DIRY[lastDir]) score -= reverseW;
                if (d == 0) score += 3f;                             // faint preference against jitter
                if (DIRX[d] != 0f && DIRY[d] != 0f) score -= 4f;     // ~31% of human movement is diagonal
                if (DIRY[d] < 0f && !collect && !inBorder) score -= 15f;          // UP is 0.64x DOWN in human play
                int lexSurv = 0; float lexClr = 60f;
                if (lexiRoll != 0 && !usePlannerV3)
                {
                    long tLex0 = Stopwatch.GetTimestamp();
                    LexRoll(d, px, py, spd, sdg, nb, nEnemies, nLaserCells, out lexSurv, out lexClr);
                    lexMsTicks += Stopwatch.GetTimestamp() - tLex0;
                    lexCalls++;
                }
                dirScore[d] = score;
                // 长时域存活长度软加分：只在【移动方向】上加（d=0 不动不加，否则会扎营）
                if (polyAliveW != 0 && d != 0) score += dirAlive9[d] * (float)polyAliveW;
                if (gapW != 0 && d != 0) score += GapAlign(d) * (float)gapW;   // ③ 朝缝对齐
                if (polyAliveW != 0) dirScore[d] = score;
                // 硬筛选：该方向在接下来 polyLen 帧内必被命中 => 不参与 bestDir 竞争
                if (polyFilter > 0 && dirBlocked[d]) { polyFiltered++; continue; }
                if (lexiRoll == 0)
                {
                    if (score > bestScore) { bestScore = score; bestDir = d; }
                }
                else
                {
                    // M3: planner argmax (same weighted score the lexiRoll == 0 path would use)
                    if (score > planBestScore) { planBestScore = score; planBestDir = d; }
                    // 字典序先验：(存活帧数, 1px 量化后的轨迹最小净空) 优先于一切；
                    // 两个关键字都相等时才用原加权 score 决胜（保留目标/边距/扎营等旧偏好）。
                    float lexQ = (float)Math.Floor(lexClr / (lexiQuant < 1 ? 1f : (float)lexiQuant));
                    bool lexBetter = lexBestDir < 0
                        || lexSurv > lexBestSurv
                        || (lexSurv == lexBestSurv && (lexQ > lexBestQ
                            || (lexQ == lexBestQ && score > lexBestScore)));
                    if (lexBetter) { lexBestDir = d; lexBestSurv = lexSurv; lexBestQ = lexQ; lexBestScore = score; }
                }
            }
            if (lexiRoll != 0 && lexBestDir >= 0)
            {
                // M2' (2026-11-21, doc121): the lexicographic kernel ignores the boss-alignment
                // term (AimPenalty), so on an equal-survival tie it moved the bot off the boss x
                // and cost 24-36% DPS in the online AB. With lexiM2 the kernel may override the
                // weighted planner ONLY when its rollout proves a strictly longer survival for
                // the planner's own pick; on a tie the planner direction (aim term intact) wins.
                int m2Over = 1;
                dbgLexDir = lexBestDir; dbgPlanDir = planBestDir; dbgLexSurv = lexBestSurv;
                // M3: baseline = planner's own pick (planBestDir), never the "stay" init.
                if (lexiM2 != 0 && planBestDir >= 0 && lexBestDir != planBestDir)
                {
                    int baseSurv = 0; float baseClr = 60f;
                    LexRoll(planBestDir, px, py, spd, sdg, nb, nEnemies, nLaserCells, out baseSurv, out baseClr);
                    lexCalls++;
                    if (lexBestSurv <= baseSurv) m2Over = 0;
                    dbgBaseSurv = baseSurv;
                }
                dbgOver = m2Over;
                if (m2Over != 0) { bestDir = lexBestDir; bestScore = lexBestScore; }
                else if (planBestDir >= 0) { bestDir = planBestDir; bestScore = planBestScore; }
            }
            tScoreTicks += Stopwatch.GetTimestamp() - tC0;   // 计分段计时结束

            // ============ sel17=3：合成 —— 他的【动作空间】+ 我们的【目标函数】============
            // 依据（doc 78）：twinject 的 17 候选动作空间是对的、而且真的在用（31% 的决策帧换了步长），
            // 但它的目标函数 min(命中帧, 出界帧) 在稀疏弹幕下有平凡最优解＝"朝场地中心跑"
            // （实测 bot 冲到 y=52 的弹幕生成区，死时 power=9~19）。
            // 所以这里保留我们已被验证的目标（最优生存层 + 综合软打分），只是把候选集从
            // "9 个方向（步长事后打补丁）" 换成 "18 格 = 9 方向 × 2 步长" 的【联合 argmax】。
            // 打分公式与基线逐项相同，只把 step 换成该候选自己的步长 —— 这样 A/B 里
            // 唯一变化的就是动作空间。
            if (sel17 == 3)
            {
                int selBestCi = -1; float selBestScore = -1e18f;
                for (int cdj = 0; cdj < 18; cdj++)
                {
                    if (tier18[cdj] != bestTier18) continue;      // 只在最优生存层内比较
                    int d = cdj < 9 ? cdj : cdj - 9;
                    if (polyFilter > 0 && dirBlocked[d]) continue;
                    bool cf = cdj < 9 ? useFocus : !useFocus;
                    float cspd2 = cf ? focusSpeed : playerSpeed;
                    float csdg2 = cf ? speedDiagonalFocus : speedDiagonal;
                    float pvx2 = DDIA[d] ? DSIGNX[d] * csdg2 : DIRX[d] * cspd2;
                    float pvy2 = DDIA[d] ? DSIGNY[d] * csdg2 : DIRY[d] * cspd2;
                    float rawX2 = px + pvx2 * lookahead;
                    float rawY2 = py + pvy2 * lookahead;
                    float tx2 = rawX2 < minX + 2f ? minX + 2f : rawX2 > maxX - 2f ? maxX - 2f : rawX2;
                    float ty2 = rawY2 < minY + 2f ? minY + 2f : rawY2 > maxY - 2f ? maxY - 2f : rawY2;
                    float waste2 = Math.Abs(rawX2 - tx2) + Math.Abs(rawY2 - ty2);
                    float dx2 = tx2 - tgtX, dy2 = ty2 - tgtY;
                    float gd2 = (float)Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                    float clr2 = Clearance(tx2, ty2, 60f);
                    float land2 = 600f;
                    for (int i = 0; i < nb; i++)
                    {
                        float lt2 = SweptBox(tx2, ty2, 0f, 0f, bullets[i].x, bullets[i].y,
                                             bullets[i].hw, bullets[i].hh, bullets[i].vx * bullets[i].vmul, bullets[i].vy * bullets[i].vmul);
                        if (lt2 < land2) land2 = lt2;
                    }
                    float landScore2 = (land2 < landCap ? land2 : landCap) * landW;
                    float roomRaw2 = Math.Min(Math.Min(tx2 - minX, maxX - tx2), Math.Min(ty2 - minY, maxY - ty2));
                    if (roomRaw2 < 0f) roomRaw2 = 0f;
                    if (roomRaw2 > roomCap) roomRaw2 = roomCap;
                    float sc2 = -gd2 * 0.7f + clr2 * 1.0f - waste2 * 0.5f + roomRaw2 * roomW + landScore2;
                    float tt2 = tick[cdj] < 600f ? tick[cdj] : 600f;
                    sc2 += tt2 * ttW;
                    float bmEff2 = BmEffective(gs.bombs);
                    float bottomRoom2 = maxY - ty2;
                    if (bottomRoom2 < bmEff2) sc2 -= (bmEff2 - bottomRoom2) * edgeW;
                    sc2 += HotPenalty(curHot, tx2, ty2);
                    if (hotMode > 0 && curHot >= 0 && HOT_KIND[curHot] == 1)
                    {
                        float edHereV2 = EdgeDist(px, py);
                        if (edHereV2 < hotMin && EdgeDist(tx2, ty2) < edHereV2 + 1f) sc2 -= 100000f;
                    }
                    if (d == lastDir) sc2 += persistW;
                    if (reverseW > 0f && lastDir != 0 && d != 0 &&
                        DIRX[d] == -DIRX[lastDir] && DIRY[d] == -DIRY[lastDir]) sc2 -= reverseW;
                    if (d == 0) sc2 += 3f;
                    if (DIRX[d] != 0f && DIRY[d] != 0f) sc2 -= 4f;
                    if (DIRY[d] < 0f && !collect && !inBorder) sc2 -= 15f;
                    // 长时域软加分（与本项目既有机制一致；不给"不动"加分）
                    if (polyAliveW != 0 && d != 0) sc2 += dirAlive9[d] * (float)polyAliveW;
                    if (gapW != 0 && d != 0) sc2 += GapAlign(d) * (float)gapW;   // ③ 朝缝对齐
                    if (sc2 > selBestScore) { selBestScore = sc2; selBestCi = cdj; }
                }
                if (selBestCi >= 0)
                {
                    int bd3 = selBestCi < 9 ? selBestCi : selBestCi - 9;
                    bool bf3 = selBestCi < 9 ? useFocus : !useFocus;
                    if (bd3 != bestDir || bf3 != useFocus) sel17Diff++;
                    if (bf3 != useFocus && bd3 != 0) sel17SpeedSw++;
                    if (bd3 == 0) sel17Hold++;
                    bestDir = bd3;
                    useFocus = bf3;
                }
            }
            // ---- focus / speed override ----
            // The old code fixed the speed BEFORE searching, so "creep slowly through a gap" vs
            // "dash across it" was never a choice the planner could make - yet that is often the
            // difference between escaping and not. Full 16-way (8 dirs x 2 speeds) search needs a
            // rewrite of both loops; this cheap version keeps the chosen direction and simply
            // asks whether the OTHER speed survives noticeably longer in it.
            long tV0 = Stopwatch.GetTimestamp();
            if (sel17 == 0 && !noFocus && bestDir != 0 && !usePlannerV3)
            {
                bool altFocus = !useFocus;
                float aSpd = altFocus ? focusSpeed : playerSpeed;
                float aSdg = altFocus ? speedDiagonalFocus : speedDiagonal;
                int cntCur = 0, cntAlt = 0;
                for (int d = 0; d <= 8; d++)
                {
                    if (tick[d] >= (float)speedWinW) cntCur++;
                    float avx, avy;
                    if (DDIA[d]) { avx = DSIGNX[d] * aSdg; avy = DSIGNY[d] * aSdg; }
                    else { avx = DIRX[d] * aSpd; avy = DIRY[d] * aSpd; }
                    float altTick = horizon;
                    for (int i = 0; i < nb; i++)
                    {
                        float bvx = bullets[i].vx * bullets[i].vmul, bvy = bullets[i].vy * bullets[i].vmul;
                        if (aimMode == 0 && (bullets[i].ex & 0x80) != 0)
                        {
                            float ddx = px - bullets[i].x, ddy = py - bullets[i].y;
                            float dl = (float)Math.Sqrt(ddx * ddx + ddy * ddy);
                            float mag = (float)Math.Sqrt(bvx * bvx + bvy * bvy);
                            if (dl > 1e-3f) { bvx = ddx / dl * mag; bvy = ddy / dl * mag; }
                        }
                        float at = SweptBox(px, py, avx, avy, bullets[i].x, bullets[i].y,
                                            bullets[i].hw, bullets[i].hh, bvx, bvy);
                        if (at < altTick) altTick = at;
                    }
                    altTickBuf[d] = altTick;
                    if (altTick >= (float)speedWinW) cntAlt++;
                }
                speedCntCur += cntCur; speedCntAlt += cntAlt;
                // 另一步长能给出更多可行方向，且【当前所选方向在它下面也不更差】才切换
                // （保守：不动方向，只把"步长"这个自由度真正用起来，避免又退化成往空地飘）
                if (cntAlt > cntCur && altTickBuf[bestDir] >= tick[bestDir])
                {
                    useFocus = altFocus;
                    for (int d = 0; d <= 8; d++) tick[d] = altTickBuf[d];
                    focusOverrides++;
                    speedSwitched++;
                }
            }
            // ============ M1'-18：字典序内核（18 候选，含低速步长）============
            // 依据（doc119/120）：第一关键字＝H 帧 rollout 的存活帧数，第二关键字＝轨迹最小净空
            // （原始 px、不量化）；两者都相等才回退到原加权 score（保留目标/边距/防扎营偏好）。
            // 动作空间＝9 方向 × {普通,低速}＝18，与 twinject 一致；A1 离线对照里只有这一组
            // 「18 候选 + 原始净空」同时满足 真实7场 7/7、合成80场 80/80、压力档 31/32。
            if (bcNetLoaded)
            {
                bestDir = BCNetChooseLive(px, py, nb, nEnemies);
                useFocus = false;
                pv3LastSurv = 999;
                dbgLexDir = bestDir; dbgLexSurv = 999; dbgOver = 1;
            }
            else if (lexiRoll != 0 && lexiFocus != 0 && nb + nEnemies + nSoftEnemies + nLaserCells + nLzRaw > 0)
            {
                long tLF0 = Stopwatch.GetTimestamp();
                int lfBestCi = -1, lfBestSurv = -1;
                // doc136：在线路径必须自己算对齐目标（replay18 用 salog 的 bx，在线用 bossAimOk 的 bossX；
                // 没有 boss 时退回"自机上方面积最大的敌机"，与 LexiReplay18 的回落规则一致）
                // When --nofire is enabled, suppress DPS X-alignment because firing is disabled.
                float lfAimTx = -1e9f;
                if (!noFire)
                {
                    if (bossAimOk) lfAimTx = gs.bossX;
                    else
                    {
                        float lfBestA = 0f;
                        for (int lfEi = 0; lfEi < nEnemies; lfEi++)
                        {
                            if (enemies[lfEi].y >= py) continue;
                            float lfEa = enemies[lfEi].hw * enemies[lfEi].hh;
                            if (lfEa > lfBestA) { lfBestA = lfEa; lfAimTx = enemies[lfEi].x; }
                        }
                    }
                }
                if (usePlannerV3)
                {
                    if (valNetLoaded) ValNetUpdateLive(gs.stage, gs.framesThisStage, nb, nEnemies);
                    if (rgEnabled) ReachGridUpdateLive(gs.stage, gs.framesThisStage, nb, nEnemies);
                    // PlannerV3: spatial-culled multi-stage joint-(dir x speed) beam search +
                    // RHEA shift buffer + 2-speed ICS viability + CBF barrier + neural value layer.
                    int pvD; bool pvF;
                    PlannerV3Choose(px, py, playerSpeed, speedDiagonal, nb, nEnemies, nLaserCells,
                                    lfAimTx, collect, tgtX, tgtY, gs.power, gs.bombs, inBorder, gs.bossOk,
                                    out pvD, out pvF);
                    bestDir = pvD;
                    dbgLexDir = pvD; dbgLexSurv = pv3LastSurv; dbgOver = 1;
                    if (pvF != useFocus)
                    {
                        useFocus = pvF;
                        spd = useFocus ? focusSpeed : playerSpeed;
                        sdg = useFocus ? speedDiagonalFocus : speedDiagonal;
                        lexFocusSw++;
                    }
                    lexMsTicks += Stopwatch.GetTimestamp() - tLF0;
                }
                else if (usePlannerV2)
                {
                    // PlannerV2 接管 18 候选：两段折线 + 移位缓存 + 时间衰减危险场 + 逃逸自由度。
                    // 前缀 lexPreD/lexPreF 已在上方按 lexPreOnline 填好（命令写出的 K 帧延迟）。
                    int pvD; bool pvF;
                    PlannerV2Choose(px, py, playerSpeed, speedDiagonal, nb, nEnemies, nLaserCells,
                                    lfAimTx, out pvD, out pvF);
                    bestDir = pvD;
                    if (pvF != useFocus)
                    {
                        useFocus = pvF;
                        spd = useFocus ? focusSpeed : playerSpeed;
                        sdg = useFocus ? speedDiagonalFocus : speedDiagonal;
                        lexFocusSw++;
                    }
                    lexMsTicks += Stopwatch.GetTimestamp() - tLF0;
                }
                else if (lexBeamW > 0)
                {
                    // ---- M9：MPC + 束搜索（doc141）----
                    // 前缀 2 帧（doc129）：第 t+1 帧执行 t-2 帧写出的命令，第 t+2 帧执行 t-1 帧的，
                    // 都被历史锁死，只有 t+3 起才由本帧决策决定 ⇒ 计划从 t+3 对齐。
                    lexPre = 2;
                    lexPreD[0] = lexWrN >= 2 ? lexWrD[(lexWrN - 2) & 7] : -1;
                    lexPreF[0] = lexWrN >= 2 ? (lexWrF[(lexWrN - 2) & 7] ? 1 : 0) : 0;
                    lexPreD[1] = lexWrN >= 1 ? lexWrD[(lexWrN - 1) & 7] : -1;
                    lexPreF[1] = lexWrN >= 1 ? (lexWrF[(lexWrN - 1) & 7] ? 1 : 0) : 0;
                    if (lexQn > 0)
                    {
                        bestDir = lexQd[0];
                        bool lfFocus = lexQf[0];
                        for (int q = 1; q < lexQn; q++) { lexQd[q - 1] = lexQd[q]; lexQf[q - 1] = lexQf[q]; }
                        lexQn--;
                        if (lfFocus != useFocus)
                        {
                            useFocus = lfFocus;
                            spd = useFocus ? focusSpeed : playerSpeed;
                            sdg = useFocus ? speedDiagonalFocus : speedDiagonal;
                            lexFocusSw++;
                        }
                    }
                    else
                    {
                        int[] bpD = new int[16]; bool[] bpF = new bool[16]; int bpN = 0;
                        bool bpOk = LexBeamPlan(px, py, nb, nEnemies, nLaserCells, lfAimTx,
                                                playerSpeed, speedDiagonal, bpD, bpF, out bpN);
                        lexBeamDec++;
                        if (bpOk && bpN > 0)
                        {
                            for (int q = 0; q < bpN && lexQn < 23; q++) { lexQd[lexQn] = bpD[q]; lexQf[lexQn] = bpF[q]; lexQn++; }
                            bestDir = lexQd[0];
                            bool lfFocus2 = lexQf[0];
                            for (int q = 1; q < lexQn; q++) { lexQd[q - 1] = lexQd[q]; lexQf[q - 1] = lexQf[q]; }
                            lexQn--;
                            if (lfFocus2 != useFocus)
                            {
                                useFocus = lfFocus2;
                                spd = useFocus ? focusSpeed : playerSpeed;
                                sdg = useFocus ? speedDiagonalFocus : speedDiagonal;
                                lexFocusSw++;
                            }
                        }
                    }
                    lexMsTicks += Stopwatch.GetTimestamp() - tLF0;
                }
                else
                {
                float lfBestQ = -1e18f, lfBestScore = -1e18f;
                for (int lci = 0; lci < 18; lci++)
                {
                    int ld = lci < 9 ? lci : lci - 9;
                    bool lcf = lci >= 9;
                    if (polyFilter > 0 && dirBlocked[ld]) continue;
                    float lspd = lcf ? focusSpeed : playerSpeed;
                    float lsdg = lcf ? speedDiagonalFocus : speedDiagonal;
                    int lsv = 0; float lcl = 60f;
                    LexRoll(ld, px, py, lspd, lsdg, nb, nEnemies, nLaserCells, out lsv, out lcl);
                    lexCalls++;
                    // 低速那一半没有 dirScore（上面只按当前步长打分），给 -inf 让它在
                    // 两个关键字完全相等时永远输给当前步长，避免无意义的步长抖动。
                    float lsco = (lci < 9) ? dirScore[ld] : float.NegativeInfinity;
                    // doc136：并列主键改走 LexQ（净空饱和/对齐奖励/贴底惩罚，全部默认关时 LexQ==lcl）
                    float lfQ = LexQ(lcl, lexEndX, lfAimTx);
                    bool lfBetter = lfBestCi < 0
                        || lsv > lfBestSurv
                        || (lsv == lfBestSurv && (lfQ > lfBestQ
                            || (lfQ == lfBestQ && lsco > lfBestScore)));
                    if (lfBetter) { lfBestCi = lci; lfBestSurv = lsv; lfBestQ = lfQ; lfBestScore = lsco; }
                }
                lexMsTicks += Stopwatch.GetTimestamp() - tLF0;
                if (lfBestCi >= 0)
                {
                    bestDir = lfBestCi < 9 ? lfBestCi : lfBestCi - 9;
                    bool lfFocus = lfBestCi >= 9;
                    if (lfFocus != useFocus)
                    {
                        useFocus = lfFocus;
                        spd = useFocus ? focusSpeed : playerSpeed;
                        sdg = useFocus ? speedDiagonalFocus : speedDiagonal;
                        lexFocusSw++;
                    }
                    if (lfBestScore > -1e17f) bestScore = lfBestScore;
                }
                }
            }
            if (still) { bestDir = 0; }

            // ================= 折线逃逸（第 1 步）=========================
            // 单段基线只搜「1 个方向 × 恒定速度 × horizon 帧的直线」。这里改成
            // polySegs 段 × polyLen 帧的分段恒定方向 beam search，并把【速度(focus/不 focus)】
            // 与方向放进同一个搜索里联合评估（不再由 nearest<130 这种先验先定 focus）。
            // 目标量 pgAbs = 沿该折线第一次被命中的绝对帧数 —— 直接表达"这条路能撑多久"，
            // 是"存在安全路线"的第一近似（第 2 步换成真正的时空可达性）。
            // 只在严格更安全时覆盖基线，保证"不劣于基线"。
            if (polySegs > 0 && nb > 0)
            {
                int pgB = polyBeam < 1 ? 1 : (polyBeam > 48 ? 48 : polyBeam);
                int pgC = pgB * 18 + 4;
                float[] pgX = new float[pgB], pgY = new float[pgB];
                float[] pgT = new float[pgB], pgG = new float[pgB], pgM = new float[pgB];
                int[] pgFD = new int[pgB], pgFF = new int[pgB];
                int pgN = 1;
                pgX[0] = px; pgY[0] = py; pgT[0] = horizon; pgG[0] = 0f; pgM[0] = 99999f;
                pgFD[0] = -1; pgFF[0] = useFocus ? 1 : 0;

                float[] qX = new float[pgC], qY = new float[pgC];
                float[] qT = new float[pgC], qG = new float[pgC], qM = new float[pgC];
                int[] qFD = new int[pgC], qFF = new int[pgC];

                for (int pgSeg = 0; pgSeg < polySegs && pgN > 0; pgSeg++)
                {
                    float pgT0 = (float)(pgSeg * polyLen);
                    int pgNC = 0;
                    for (int pgE = 0; pgE < pgN; pgE++)
                    {
                        for (int pgD = 0; pgD <= 8; pgD++)
                        {
                            for (int pgF = 0; pgF <= 1; pgF++)
                            {
                                if (polySeal > 0 && pgF == 1) continue;
                                bool pgFoc = (pgF == 1);
                                float pgSpd = pgFoc ? focusSpeed : playerSpeed;
                                float pgSdg = pgFoc ? speedDiagonalFocus : speedDiagonal;
                                float pgVx, pgVy;
                                if (DDIA[pgD]) { pgVx = DSIGNX[pgD] * pgSdg; pgVy = DSIGNY[pgD] * pgSdg; }
                                else { pgVx = DIRX[pgD] * pgSpd; pgVy = DIRY[pgD] * pgSpd; }
                                // 段内撞墙滑动：算各轴到达墙的帧数，必要时把段切成两截
                                float pgTx = (float)polyLen, pgTy = (float)polyLen;
                                if (pgVx > 0f) { float pg2 = (maxX - pgX[pgE]) / pgVx; if (pg2 < pgTx) pgTx = pg2; }
                                else if (pgVx < 0f) { float pg2 = (minX - pgX[pgE]) / pgVx; if (pg2 < pgTx) pgTx = pg2; }
                                if (pgVy > 0f) { float pg2 = (maxY - pgY[pgE]) / pgVy; if (pg2 < pgTy) pgTy = pg2; }
                                else if (pgVy < 0f) { float pg2 = (minY - pgY[pgE]) / pgVy; if (pg2 < pgTy) pgTy = pg2; }
                                if (pgTx < 0f) pgTx = 0f;
                                if (pgTy < 0f) pgTy = 0f;
                                float pgL1 = pgTx < pgTy ? pgTx : pgTy;
                                if (pgL1 > (float)polyLen) pgL1 = (float)polyLen;
                                float pgTick = horizon;
                                if (pgL1 > 0.001f)
                                {
                                    float pgS1 = PolySegTick(pgX[pgE], pgY[pgE], pgVx, pgVy, pgT0, pgL1);
                                    if (pgS1 < pgTick) pgTick = pgS1;
                                }
                                float pgEx2 = pgX[pgE] + pgVx * pgL1, pgEy2 = pgY[pgE] + pgVy * pgL1;
                                if (pgL1 < (float)polyLen - 0.001f)
                                {
                                    // 已到墙的那一轴速度归零（位置夹在墙上），另一轴继续走
                                    float pgVx2 = (pgTx <= pgTy) ? 0f : pgVx;
                                    float pgVy2 = (pgTy < pgTx) ? 0f : pgVy;
                                    float pgRest = (float)polyLen - pgL1;
                                    float pgS2 = PolySegTick(pgEx2, pgEy2, pgVx2, pgVy2, pgT0 + pgL1, pgRest);
                                    if (pgL1 + pgS2 < pgTick) pgTick = pgL1 + pgS2;
                                    pgEx2 += pgVx2 * pgRest; pgEy2 += pgVy2 * pgRest;
                                }
                                float pgAbs = pgT0 + pgTick;
                                if (pgAbs > pgT[pgE]) pgAbs = pgT[pgE];
                                if (pgNC < pgC)
                                {
                                    qX[pgNC] = pgEx2; qY[pgNC] = pgEy2; qT[pgNC] = pgAbs;
                                    qG[pgNC] = pgG[pgE];               // 父节点净空做并列判据
                                    qM[pgNC] = pgM[pgE];               // 父节点"沿程最小净空"
                                    qFD[pgNC] = (pgFD[pgE] < 0) ? pgD : pgFD[pgE];
                                    qFF[pgNC] = (pgFD[pgE] < 0) ? pgF : pgFF[pgE];
                                    pgNC++;
                                }
                            }
                        }
                    }
                    // 选 top-pgB：主键 "第一次被命中越晚越好"，并列时父节点净空大者优先
                    pgN = 0;
                    for (int pgK = 0; pgK < pgB && pgNC > 0; pgK++)
                    {
                        int pgBi = -1;
                        for (int pgI = 0; pgI < pgNC; pgI++)
                        {
                            if (qT[pgI] < 0f) continue;
                            if (pgBi < 0) { pgBi = pgI; continue; }
                            if (qT[pgI] > qT[pgBi] + 1e-4f) pgBi = pgI;
                            else if (Math.Abs(qT[pgI] - qT[pgBi]) <= 1e-4f)
                            {
                                if (qM[pgI] > qM[pgBi] + 1e-3f) pgBi = pgI;
                                else if (Math.Abs(qM[pgI] - qM[pgBi]) <= 1e-3f && qG[pgI] > qG[pgBi]) pgBi = pgI;
                            }
                        }
                        if (pgBi < 0) break;
                        pgX[pgN] = qX[pgBi]; pgY[pgN] = qY[pgBi]; pgT[pgN] = qT[pgBi];
                        pgFD[pgN] = qFD[pgBi]; pgFF[pgN] = qFF[pgBi];
                        qT[pgBi] = -1f;                        // 标记已取走
                        float pgGapNow = PolyGap(pgX[pgN], pgY[pgN]);   // 只给幸存者算真实净空
                        pgG[pgN] = pgGapNow;
                        pgM[pgN] = qM[pgBi] < pgGapNow ? qM[pgBi] : pgGapNow;   // 沿程最小净空
                        pgN++;
                    }
                }
                if (pgN > 0)
                {
                    float pgBest = pgT[0];
                    polyAliveSum += pgBest; polyAliveN++;
                    polyMinSum += pgM[0]; polyMinN++;
                    if (pgBest < (float)polyLen) polyDeadFrames++;
                    bool pgTake;
                    if (polyRobust > 0) pgTake = (pgFD[0] >= 0);            // 折线自选策略
                    else pgTake = (pgFD[0] >= 0 && pgBest > tick[bestDir] + 0.5f);  // 只做修复
                    if (pgTake)
                    {
                        bestDir = pgFD[0];
                        useFocus = (pgFF[0] == 1);
                        tick[bestDir] = pgBest;
                        polyUsed++;
                    }
                }
            }

            // ---- 第 2 步：时空可达性（本帧只【测量】，不改行为）----
            // planAlive = 从当前位置出发，前向可达集合 S_t 保持非空的最长帧数
            // planDead  = S_t 在时域内变空的帧数 —— 这就是"不存在任何安全路线"的直接证据
            if (planH > 0 && nb > 0)
            {
                int pDead = -1;
                int pAlive = PlanAliveExact(px, py, planH, out pDead);   // 精确版：无假阳性
                planCalls++;
                planAliveSum += pAlive;
                if (pAlive < planMinAlive) planMinAlive = pAlive;
                if (pDead > 0) planDeadFrames++;
            }

            // ---- 第 2 步硬约束：只在"这一步走出去、之后还回得来"的方向里挑 ----
            // 这是把「存在安全路线」当【硬约束】：先筛掉所有必然走进死路的方向，
            // 再在幸存方向里用原有打分（收道具/居中/边界/抖动）排序 —— 软偏好降级为并列判据。
            if (planMode >= 2 && nb > 0 && !still)
            {
                if (planEvery <= 1 || (f % planEvery) == 0)
                {
                    if (planExact >= 2) PlanHardFilter(px, py, planH > 0 ? planH : 12, planSafeDir);
                    else if (planExact >= 1) PlanViableExact(px, py, planH > 0 ? planH : 12, planSafeDir);
                    else PlanViable(px, py, planH > 0 ? planH : 12, planSafeDir);
                    planFresh = true;
                }
                if (!planFresh) goto planApplySkip;
                // ================= 反退化守卫（两条，都是"别让重排选出基线不会选的候选"）=====
                // 守卫 1（doc 76 §6）：只在 8 个【移动】方向里选，排除 d=0（不动）。
                //   可达性判据几乎总认为"原地不动"仍然可行（站住当然也能再走），于是 d=0
                //   会被系统性选中 ⇒ bot 扎营 ⇒ 早死（viabH8/viabH6 12/12 全崩）。
                //   与 polyAliveW 的守卫同源（doc 72）："不动"是这类目标函数的平凡最优解。
                // 守卫 2（viabH8b 实测后新增，这是主因）：重排必须在【最优生存层】内进行。
                //   dirScore 是本帧的局部数组，只在 `tier[d] == bestTier` 的分支里被赋值，
                //   其余 6~7 个方向恒为"未评估"。而旧重排是 `argmax dirScore[d]` 直接拿
                //   未赋值项去比 —— 默认 0.0f 会赢过任何负分，于是一个"从未被评估、可能
                //   只活 5 帧"的方向被选中，把 bot 带进死路。
                //   viabH8b 的实测指纹（守卫 1 已加、守卫 2 未加）：planFiltered=43%、
                //   planStayOnly=0、moving=99.9%、focus=76.1%（不是扎营）、成本可比，
                //   但局仍缩到 5.8k/7.7k 帧（对照 66k/67.6k）⇒ 是"方向被系统性带错"，
                //   不是"不动"。修法：候选 = planSafeDir ∧ tier==bestTier（planMode=2 时再排除
                //   d=0）；本层没有可行方向时【不接管】，回退到已被验证的基线。
                int pAny = 0, pBest = -1, pBestRaw = -1;
                float rawBest = -1e18f;
                // 守卫 1 只在 planMode<=2 生效：viabH8c 实测（层守卫已加、成本可比）显示
                // planFiltered 的 98.7% 来自"基线想站着不动、被守卫强制改成移动"
                // （planForcedMove 11,637 / planFiltered 11,794），而 emRate 反而更差
                // （0.362→0.489，配对 0/6，p=0.016）。既然基线本身（moving≈53%）就大量
                // 站着不动且能通关，这条守卫的"扎营"前提是建立在【有 bug 的构建】上的，
                // 因此 planMode=3 = 只保留层守卫、把 d=0 当成普通候选。
                bool stayGuard = planMode <= 2;
                for (int d = 0; d <= 8; d++)
                {
                    if (!planSafeDir[d]) continue;
                    pAny++;
                    if (d == 0 && stayGuard) continue;         // 守卫 1：不动不参与重排
                    // 基线自己的折线硬筛也要尊重：不能把一个 polyFilter 已经否掉的方向塞回来
                    if (polyFilter > 0 && dirBlocked[d]) continue;
                    // 只为量化守卫 2 所修 bug 的触发率：旧实现把未评估项当作 0.0f
                    float raw = (tier[d] == bestTier) ? dirScore[d] : 0f;
                    if (raw > rawBest) { rawBest = raw; pBestRaw = d; }
                    if (tier[d] != bestTier) continue;         // 守卫 2：只在最优生存层内
                    if (pBest < 0 || dirScore[d] > dirScore[pBest]) pBest = d;
                }
                if (pBestRaw >= 0 && tier[pBestRaw] != bestTier) planTierDemoted++;
                if (pBest >= 0)
                {
                    // pBest == bestDir ⇒ 重排与基线一致，什么都不做（这才是常态；
                    // 旧实现把这种"其实没改"的帧也计入 planFiltered，读数因此被污染）
                    if (pBest != bestDir)
                    {
                        if (bestDir == 0) planForcedMove++;                  // 基线要站着不动
                        else if (!planSafeDir[bestDir]) planBestUnsafe++;    // 基线选的方向不可达
                        planFiltered++;
                        bestDir = pBest;
                    }
                }
                else if (pAny == 0) planNoRoute++;            // 连"不动"都不安全
                else if (planSafeDir[0]) planStayOnly++;      // 只有"不动"可行 ⇒ 保持基线
                else planInertTier++;                         // 本层无可行方向 ⇒ 保持基线
                planApplySkip: ;
            }

            // ================= sel17: 复现 twinject 的选择器（doc 78）=================
            // 出处：Netdex/twinject（README 声称 1CC 了风花录 Normal）的
            // th_vo_algo.cpp + control/movement.h —— 候选是
            //   不动 + 8 方向 × {普通速度, 低速} = 17 个
            // 打分是 min(首次被命中帧, 出界帧)，取最大；且
            //   （规则 1）只有在【完全没有任何障碍会撞到】时才允许"不动"，否则把不动踢出候选；
            //   （规则 2）追道具要求"先吃到、再谈危险"：该候选吃到道具的时间必须 < 它自己的碰撞时间；
            //   （规则 3）决死炸弹：所选动作 < 0.5 帧就撞 -> 立刻放（本 bot 原有的决死逻辑已覆盖）。
            // 这三条是照着它源码写的，值不值得留由 A/B 决定（--p sel17=1）。
            // 守卫必须是 sel17==1||sel17==2：写成 sel17!=0 会让 sel17=3（合成版）被本块覆盖。
            // 实测指纹：arm3 的轨迹贴在 y=16 顶边、focus 掉到 30%、且计数器 sel17Tie=3781
            // —— 而 sel17Tie 只由本块递增，这就是那次"合成版也崩"的真因（我的实现错误）。
            if ((sel17 == 1 || sel17 == 2) && nb + nEnemies + nLaserCells + nLzRaw > 0)
            {
                // 出界时间：自机在 [minX,maxX]x[minY,maxY] 内，按该候选速度走到边界要几帧。
                // 【必须用名义速度、不能用夹紧后的速度】—— 这是第一版移植的错误：
                // 夹紧会把"往墙里按"变成 (0,0)，于是它的出界时间变成 600（跟不动一样"永远
                // 不会出界"），而它又不受"有威胁时不许不动"那条规则约束，bot 就贴在下边界
                // 一直按"下"了（实测 arm1 只跑 1,755~2,327 帧就死）。
                // twinject 的 willExit(gameBounds) 用的正是 getPlayerMovement(dir) 的名义速度，
                // 贴墙按下去 -> 出界时间 ~0.5 帧 -> 直接被判成最差动作。这里照它的语义来。
                float[] wallT = new float[18];
                bool anyThreat = false;
                for (int ci = 0; ci < 18; ci++)
                {
                    // sel17=2：完全去掉"墙"这一项（只留障碍的首次命中帧）。
                    // 目的：验证 sel17=1 的崩塌是否由"墙项在稀疏弹幕下把 bot 赶到场地中心"造成
                    // —— 场中心到四面墙最远，min(命中帧,出界帧) 的最大值就在正中央。
                    if (sel17 >= 2) { wallT[ci] = 1e9f; if (tick[ci] < horizon) anyThreat = true; continue; }
                    int dd = ci < 9 ? ci : ci - 9;
                    bool cf = ci < 9 ? useFocus : !useFocus;
                    float nspd = cf ? focusSpeed : playerSpeed;
                    float nsdg = cf ? speedDiagonalFocus : speedDiagonal;
                    float vx, vy;
                    if (DDIA[dd]) { vx = DSIGNX[dd] * nsdg; vy = DSIGNY[dd] * nsdg; }
                    else { vx = DIRX[dd] * nspd; vy = DIRY[dd] * nspd; }
                    float wt = 600f;
                    if (vx > 1e-6f) { float q = (maxX - px) / vx; if (q < wt) wt = q; }
                    else if (vx < -1e-6f) { float q = (px - minX) / (-vx); if (q < wt) wt = q; }
                    if (vy > 1e-6f) { float q = (maxY - py) / vy; if (q < wt) wt = q; }
                    else if (vy < -1e-6f) { float q = (py - minY) / (-vy); if (q < wt) wt = q; }
                    wallT[ci] = wt;
                    if (tick[ci] < horizon) anyThreat = true;   // 有障碍在时域内会命中
                }
                // 规则 1：只有"完全没有威胁"时不动才进候选（twinject 的 bounded 分支）
                float[] sc17 = new float[18];
                for (int ci = 0; ci < 18; ci++) sc17[ci] = Math.Min(tick[ci], wallT[ci]);
                int bestCi = anyThreat ? 1 : 0;
                for (int ci = (anyThreat ? 1 : 0); ci < 18; ci++)
                {
                    // "不动"在数组里占两格（ci=0 与 ci=9 = 两种步长下的不动），
                    // 有威胁时两格都必须踢出候选（twinject 的 bounded 规则的等价形式）
                    if (anyThreat && (ci == 0 || ci == 9)) continue;
                    if (sc17[ci] > sc17[bestCi]) bestCi = ci;
                }
                // 规则 2：追道具 —— 前置条件与 twinject 一致（移动候选里最危险的还 >1 帧，
                // 且最安全的 >100 帧），然后选"吃到道具最快、且比它自己的碰撞时间更早"的候选。
                // 吃到道具的帧数用两轴 AABB 首次重叠算（与它的 willCollideWith 同义）。
                if (pursuing && gs.borderState != BSTATE_ACTIVE)
                {
                    float minMov = 1e18f, maxAll = -1e18f;
                    for (int ci = 1; ci < 18; ci++) if (sc17[ci] < minMov) minMov = sc17[ci];
                    for (int ci = 0; ci < 18; ci++) if (sc17[ci] > maxAll) maxAll = sc17[ci];
                    if (minMov > 1f && maxAll > 100f)
                    {
                        float itemR = pHalf + 8f;
                        int tarCi = -1; float tarT = 1e18f;
                        for (int ci = 0; ci < 18; ci++)
                        {
                            // "不动"两格不参与追道具：本 bot 的道具是个静态坐标 gx,gy，
                            // 站着不动会算出"0 帧就吃到"，与 twinject 里道具自己在飘不同
                            if (ci == 0 || ci == 9) continue;
                            float vx = clampVX[ci], vy = clampVY[ci];
                            float e0 = 0f, e1 = 1e18f;       // 两轴同时重叠的时间窗
                            bool empty = false;
                            for (int ax = 0; ax < 2; ax++)
                            {
                                float v = ax == 0 ? vx : vy;
                                float rel = ax == 0 ? (gx - px) : (gy - py);
                                float a0, a1;
                                if (Math.Abs(v) < 1e-6f)
                                {
                                    if (Math.Abs(rel) > itemR) { empty = true; break; }
                                    a0 = 0f; a1 = 1e18f;
                                }
                                else
                                {
                                    float q1 = (rel - itemR) / v, q2 = (rel + itemR) / v;
                                    a0 = Math.Min(q1, q2); a1 = Math.Max(q1, q2);
                                }
                                if (a0 > e0) e0 = a0;
                                if (a1 < e1) e1 = a1;
                            }
                            if (empty || e0 > e1 || e0 < 0f) continue;
                            if (e0 < sc17[ci] && e0 < tarT) { tarT = e0; tarCi = ci; }
                        }
                        if (tarCi >= 0) bestCi = tarCi;
                    }
                }
                int nb17 = bestCi < 9 ? bestCi : bestCi - 9;
                bool nf17 = bestCi < 9 ? useFocus : !useFocus;
                if (sc17[bestCi] >= horizon) sel17Tie++;   // 赢家"整段时域都安全" => 靠并列顺序定的
                if (nb17 != bestDir || nf17 != useFocus) sel17Diff++;
                if (bestCi == 0 || bestCi == 9) sel17Hold++;
                if (nf17 != useFocus && nb17 != 0) sel17SpeedSw++;
                bestDir = nb17;
                useFocus = nf17;
            }

            lastDir = bestDir;
            // M9：记录真正写出的命令历史，供 beam 前缀（doc129 的 3 帧作动延迟）使用。
            lexWrD[lexWrN & 7] = bestDir;
            lexWrF[lexWrN & 7] = useFocus;
            lexWrN++;
            prevBestTier = bestTier;
            float rawTick = tick[bestDir];

            tSpeedOvTicks += Stopwatch.GetTimestamp() - tV0;   // 步长覆盖块计时结束
            long tR0 = Stopwatch.GetTimestamp();
            // record the nearest hazard (bullet or enemy body) for the death log
            {
                int bi = -2; float bg = 99999f;
                for (int i = 0; i < nb; i++)
                {
                    float dgx = Math.Max(Math.Abs(bullets[i].x - px) - (bullets[i].hw + pHalf), 0f);
                    float dgy = Math.Max(Math.Abs(bullets[i].y - py) - (bullets[i].hh + pHalf), 0f);
                    float dg = (float)Math.Sqrt(dgx * dgx + dgy * dgy);
                    if (dg < bg) { bg = dg; bi = i; }
                }
                for (int i = 0; i < nEnemies; i++)
                {
                    float dgx = Math.Max(Math.Abs(enemies[i].x - px) - (enemies[i].hw + pHalf), 0f);
                    float dgy = Math.Max(Math.Abs(enemies[i].y - py) - (enemies[i].hh + pHalf), 0f);
                    float dg = (float)Math.Sqrt(dgx * dgx + dgy * dgy);
                    if (dg < bg) { bg = dg; bi = -1 - i; }
                }
                Snap s;
                s.f = f; s.fs = gs.framesThisStage; s.nb = nb; s.ne = nEnemies; s.dir = bestDir;
                s.px = px; s.py = py; s.tick = rawTick; s.gap = bg; s.power = gs.power;
                s.hx = 0; s.hy = 0; s.hw = 0; s.hh = 0; s.ex = 0;
                s.bvx = 0; s.bvy = 0;
                s.ldir = dbgLexDir; s.plandir = dbgPlanDir; s.lsurv = dbgLexSurv; s.bsurv = dbgBaseSurv; s.over = dbgOver;
                if (sandboxMode)
                {
                    s.pvx = 0f; s.pvy = 0f; s.pdir = lastDir;
                    if (bi >= 0) { s.hx = bullets[bi].x - px; s.hy = bullets[bi].y - py; s.hw = bullets[bi].hw; s.hh = bullets[bi].hh; s.ex = bullets[bi].ex; s.bvx = bullets[bi].vx; s.bvy = bullets[bi].vy; }
                    else if (bi <= -1) { int ei = -1 - bi; s.hx = enemies[ei].x - px; s.hy = enemies[ei].y - py; s.hw = enemies[ei].hw; s.hh = enemies[ei].hh; s.ex = 0xFFFF; s.bvx = enemies[ei].vx; s.bvy = enemies[ei].vy; }
                    s.actTick = horizon; s.knx = 0f; s.kny = 0f; s.kbvx = 0f; s.kbvy = 0f; s.kex = 0; s.ksp = 0;
                    s.tht = horizon; s.thx = 0f; s.thy = 0f; s.thex = 0; s.thsp = 0; s.thst = 0; s.thbvm = 0f;
                }
                else
                {
                // 自机【真实】速度（g_Player.velocity @ 0x9CC）：用来判定"指令方向 vs 实际位移"
                s.pvx = ReadF32(G_PLAYER + 0x9CC); s.pvy = ReadF32(G_PLAYER + 0x9D0);
                s.pdir = lastDir;   // 上一帧的指令方向（判断作动延迟）
                if (bi >= 0) { s.hx = bullets[bi].x - px; s.hy = bullets[bi].y - py; s.hw = bullets[bi].hw; s.hh = bullets[bi].hh; s.ex = bullets[bi].ex; s.bvx = bullets[bi].vx; s.bvy = bullets[bi].vy; }
                else if (bi <= -1) { int ei = -1 - bi; s.hx = enemies[ei].x - px; s.hy = enemies[ei].y - py; s.hw = enemies[ei].hw; s.hh = enemies[ei].hh; s.ex = 0xFFFF; s.bvx = enemies[ei].vx; s.bvy = enemies[ei].vy; }
                // ---- 致命弹推定：用自机真实速度扫掠全部弹，取最小命中 tick ----
                s.actTick = horizon; s.knx = 0f; s.kny = 0f; s.kbvx = 0f; s.kbvy = 0f; s.kex = 0; s.ksp = 0;
                for (int i = 0; i < nb; i++)
                {
                    float bvx2 = bullets[i].vx * bullets[i].vmul, bvy2 = bullets[i].vy * bullets[i].vmul;
                    if (aimMode == 0 && (bullets[i].ex & 0x80) != 0)
                    {
                        float ddx2 = px - bullets[i].x, ddy2 = py - bullets[i].y;
                        float dl2 = (float)Math.Sqrt(ddx2 * ddx2 + ddy2 * ddy2);
                        float mag2 = (float)Math.Sqrt(bvx2 * bvx2 + bvy2 * bvy2);
                        if (dl2 > 1e-3f) { bvx2 = ddx2 / dl2 * mag2; bvy2 = ddy2 / dl2 * mag2; }
                    }
                    float at2 = SweptBox(px, py, s.pvx, s.pvy, bullets[i].x, bullets[i].y,
                                         bullets[i].hw, bullets[i].hh, bvx2, bvy2);
                    if (at2 < s.actTick)
                    {
                        s.actTick = at2;
                        s.knx = bullets[i].x - px; s.kny = bullets[i].y - py;
                        s.kbvx = bullets[i].vx; s.kbvy = bullets[i].vy;
                        s.kex = bullets[i].ex; s.ksp = bullets[i].sp;
                    }
                }
                // ---- 决定性诊断：找出定义 tick[bestDir] 的那颗弹（tick=0 的元凶）----
                // 复刻主循环对所选方向的逐弹扫掠（生成中弹走两段式），取 argmin。
                s.tht = horizon; s.thx = 0f; s.thy = 0f; s.thex = 0; s.thsp = 0; s.thst = 0; s.thbvm = 0f;
                {
                    float tvx, tvy;
                    float spd0 = useFocus ? focusSpeed : playerSpeed;
                    float sdg0 = useFocus ? speedDiagonalFocus : speedDiagonal;
                    if (DDIA[bestDir]) { tvx = DSIGNX[bestDir] * sdg0; tvy = DSIGNY[bestDir] * sdg0; }
                    else { tvx = DIRX[bestDir] * spd0; tvy = DIRY[bestDir] * spd0; }
                    for (int i = 0; i < nb; i++)
                    {
                        float bvx3 = bullets[i].vx * bullets[i].vmul, bvy3 = bullets[i].vy * bullets[i].vmul;
                        if (aimMode == 0 && (bullets[i].ex & 0x80) != 0)
                        {
                            float ddx3 = px - bullets[i].x, ddy3 = py - bullets[i].y;
                            float dl3 = (float)Math.Sqrt(ddx3 * ddx3 + ddy3 * ddy3);
                            float mg3 = (float)Math.Sqrt(bvx3 * bvx3 + bvy3 * bvy3);
                            if (dl3 > 1e-3f) { bvx3 = ddx3 / dl3 * mg3; bvy3 = ddy3 / dl3 * mg3; }
                        }
                        float ht3;
                        int spn3 = bullets[i].sp;
                        if (spn3 > 0)
                        {
                            float n3 = spn3;
                            ht3 = n3 + SweptBox(px + tvx * n3, py + tvy * n3, tvx, tvy,
                                                bullets[i].x + bvx3 * n3, bullets[i].y + bvy3 * n3,
                                                bullets[i].hw, bullets[i].hh, bullets[i].vx, bullets[i].vy);
                        }
                        else
                        {
                            ht3 = SweptBox(px, py, tvx, tvy, bullets[i].x, bullets[i].y,
                                           bullets[i].hw, bullets[i].hh, bvx3, bvy3);
                        }
                        if (ht3 < s.tht)
                        {
                            s.tht = ht3; s.thx = bullets[i].x - px; s.thy = bullets[i].y - py;
                            s.thex = bullets[i].ex; s.thsp = bullets[i].sp; s.thst = bullets[i].st;
                            s.thbvm = bullets[i].vmul;
                        }
                    }
                }
                }
                ring[ringIdx] = s; ringIdx = (ringIdx + 1) % RING;

                // accumulate the continuous safety metric (bg = clearance to the nearest hazard).
                // bg is left at 99999 when nothing is on screen, so only count frames where a
                // real hazard was found - otherwise the sentinel swamps the mean.
                if (bg < 9000f)
                {
                    gapSum += bg; gapFrames++;
                    if (bg < minGap) minGap = bg;
                    if (bg < CLOSE_REF) closeCall += CLOSE_REF - bg;
                }
            }
            tRingTicks += Stopwatch.GetTimestamp() - tR0;   // 环快照/诊断块计时结束

            bool bombed = false;
            // 缁撶晫鏈熺鐢?B. 缁撶晫鍐呬腑寮逛笉姝?(CheckGraze 鐨?PLAYER_STATE_BORDER 鍒嗘敮鍙?BreakBorder),
            // 鍙槸缁撴潫缁撶晫 + 鍏ㄥ睆娑堝脊; 缁撶晫缁撴潫杩樻湁 0.67 绉掓棤鏁? 杩欐鏃堕棿璧?B 鏄妸璧勬簮涓㈣繘姘撮噷,
            // 搴旇鎶?B 鐣欏埌鐪熸鏃犱繚鎶ょ殑姝讳骸绐楀彛 (dbState) 涓?
            // Record every border ON/OFF with the surrounding context. The point is to answer
            // "does the border open when we need it?" without any control logic: tier tells us
            // whether the moment was safe, nb how thick the screen was, and the On/Off pair how
            // long it lasted (7 s nominal).
            bool nowBorder = gs.borderState == BSTATE_ACTIVE;
            if (nowBorder) borderFrames++;
            if (nowBorder && !lastBorderActive)
            {
                borderStartF = f;
                log.WriteLine(string.Format("BORDER_ON f={0} fs={1} stage={2} bombs={3:F0} lives={4:F0} nb={5} tier={6} p={7:F0},{8:F0} power={9:F1}",
                    f, gs.framesThisStage, gs.stage, gs.bombs, gs.lives, nb, bestTier, px, py, gs.power));
            }
            else if (!nowBorder && lastBorderActive)
            {
                log.WriteLine(string.Format("BORDER_OFF f={0} fs={1} held={2} nb={3} tier={4} bombs={5:F0} lives={6:F0} inv={7}",
                    f, gs.framesThisStage, f - borderStartF, nb, bestTier, gs.bombs, gs.lives, gs.borderInvuln));
            }
            lastBorderActive = nowBorder;
            bool borderSafe = borderActive && (gs.borderState == BSTATE_ACTIVE || gs.borderInvuln > 0);
            // Two independent triggers:
            //  (a) predictive - the planner already knows every direction collides within
            //      deathbombTicks frames;
            //  (b) real deathbomb - the game itself has flagged us DEAD and the life has not
            //      been deducted yet. UpdateBorderAndBombState() runs before UpdateDeath() in
            //      Player::OnUpdate, so a B press in this window converts the death into a bomb.
            bool dbState = !noDeathbomb && gs.playerState == PSTATE_DEAD && gs.respawnTimer > 0;
            // Stage1 P0-3 (doc142): pressing B while invulnerable/spawning/border is pure waste
            // (bomb 140/300 frames vs invulnerability 200/360, and a press during an ongoing bomb
            // is ignored by Player.cpp:1706-1755, which explains 38 of the 259 logged presses that
            // consumed no bomb). DEAD is deliberately absent: the real deathbomb must still fire.
            bool bInv = !noInvModel && (gs.playerState == PSTATE_INVULNERABLE
                                        || gs.playerState == PSTATE_SPAWNING
                                        || gs.playerState == PSTATE_BORDER);
            bool predBomb = usePlannerV3 ? (pv3LastSurv <= 2 && pv3LastViable == 0) : (rawTick < deathbombTicks);
            if (borderSafe && (predBomb || dbState)) borderSuppressed++;
            if (bInv && bombCooldown == 0 && gs.bombs > 0f
                && (predBomb || dbState)) bombSuppInv++;
            if (!noBomb && bombCooldown == 0 && gs.bombs > 0f && !borderSafe && !bInv
                && (predBomb || dbState))
            {
                TapX(); bombed = true; bombCooldown = 45;
                log.WriteLine(string.Format("BOMB f={0} tick={1:F2} rt={2} db={3} bs={4} p={5:F0},{6:F0} nb={7} power={8:F1} mb=0x{9:X3} stage={10} spell={11} surv={12} viab={13} near={14:F1} pred={15}",
                    f, rawTick, gs.respawnTimer, dbState ? 1 : 0, gs.borderState, px, py, nb, gs.power, lastMask,
                    gs.stage, gs.spellActive ? gs.spellIdx : -1, pv3LastSurv, pv3LastViable, pv3LastNear, predBomb ? 1 : 0));
                // 每次放 B 都是最后一刻的决死B => 当作一次"差点死"来审视
                DumpRing("BSNAP");
                if (salogOn != 0 && salogCool == 0)
                {
                    string slDir = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(logPath), "salog");
                    System.IO.Directory.CreateDirectory(slDir);
                    string slBase = System.IO.Path.GetFileNameWithoutExtension(logPath);
                    SalogDump(f, gs, System.IO.Path.Combine(slDir,
                        slBase + (dbState ? "_db1_s" : "_db0_s") + gs.stage + "_sp" + (gs.spellActive ? gs.spellIdx : -1) + "_fs" + gs.framesThisStage + "_n" + (salogDumps + 1) + ".salog"));
                }
            }

            int mgx = 0, mgy = 0;
            if (!bombed)
            {
                mgx = Math.Sign(DIRX[bestDir]); mgy = Math.Sign(DIRY[bestDir]);
            }

            if (repMode)
            {
                if (gs.stage == 0)
                {
                    // 还在菜单里：由 bot 自己用 mailbox 按下"开始"。
                    // 这样它从菜单阶段就在跑，stage 一变成 1 就能在 framesThisStage ~= 0 时写种子
                    // （由外部脚本导航完再启动 bot 的话，第一帧早就过去了）。
                    SetDir(false, false, false, false);
                    SetShift(false); SetZ(true);
                    bombHold = 0; PushInput();
                    if (f % 20 == 0) repMenuPress++;
                }
                else
                {
                // ---- replay injection ----
                int k = (gs.framesThisStage >= 0 && gs.framesThisStage < repKeys.Length)
                        ? repKeys[gs.framesThisStage] : 0;
                if (repLastFs >= 0 && gs.framesThisStage > repLastFs + 1)
                    repMissed += gs.framesThisStage - repLastFs - 1;
                repLastFs = gs.framesThisStage;
                repFrames++;
                if (k != repLastKey) { repChanges++; repLastKey = k; }
                SetDir((k & 0x040) != 0, (k & 0x080) != 0, (k & 0x010) != 0, (k & 0x020) != 0);
                SetShift((k & 0x004) != 0);
                SetZ((k & 0x001) != 0);
                bombHold = ((k & 0x002) != 0) ? 1 : 0;
                PushInput();
                }
            }
            else
            {
                kSkip = (skipOn != 0 && gs.stage >= 1 && nb == 0);
                if (kSkip) skipHold++;
                SetDir(mgx < 0, mgx > 0, mgy < 0, mgy > 0);
                // 修：必须【先设 Shift/Z，再 PushInput】。原来先 push 后设，等于永远把
                // 上一帧的 Z/Shift 推给游戏（第一帧更是 Z=0、Shift=0），既造成输入滞后一帧，
                // 也是一处"推出去的 mask 里 Z 为 0"的直接来源。
                SetShift(!noFocus && useFocus);
                SetZ(!noFire && !dlgPulseZOff);
                PushInput();
            }
            if (dirLog != null && !repMode) DirLogTick(gs.stage, mgx, mgy, useFocus, f);
            if (recBw != null && !repMode)
                RecBinTick(gs, px, py, nb, nEnemies, bestDir, useFocus, bombed, dbState, diedThisFrame, inBorder, predBomb);
            if (useFocus) focusFrames++;
            if (mgx != 0 || mgy != 0) moveFrames++;

            // ---- exFlags census ----
            // Bullets whose exFlags is non-zero have their velocity rewritten by the command
            // system every frame, so linear extrapolation is wrong for them. Only 0x80
            // (re-aim at the player) is modelled; everything else is merely padded by 3px.
            // This census says which values actually occur near the player, so the modelling
            // effort can go to the ones that matter instead of guessing.
            if (exHistEvery > 0 && f % exHistEvery == 0)
            {
                if (exHist == null) exHist = new Dictionary<int, int>();
                exHist.Clear();
                int near = 0;
                for (int i = 0; i < nb; i++)
                {
                    float ddx = bullets[i].x - px, ddy = bullets[i].y - py;
                    if (ddx * ddx + ddy * ddy > 250f * 250f) continue;
                    near++;
                    int k = bullets[i].ex;
                    int cnt; exHist.TryGetValue(k, out cnt);
                    exHist[k] = cnt + 1;
                }
                var sb = new StringBuilder();
                foreach (var kv in exHist) sb.Append(" 0x").Append(kv.Key.ToString("X4")).Append("x").Append(kv.Value);
                log.WriteLine("EXHIST f=" + f + " fs=" + gs.framesThisStage + " near250=" + near + " nb=" + nb + " :" + sb.ToString());
            }

            statB += nb; statF++;
            // ---- state fingerprint ----
            // A cheap hash of everything that decides the game: bullet count and positions,
            // enemy count, player position and power. Two runs with the same policy and the
            // same RNG seed must produce the same sequence of fingerprints; if they do not,
            // the run-to-run variance is coming from the bot's own input timing rather than
            // from the game, and no amount of seed control will make runs comparable.
            int hashBucket = hashEvery > 0 ? gs.framesThisStage / hashEvery : -1;
            bool newBucket = hashEvery > 0 && hashBucket != lastHashBucket;
            if (newBucket)
            {
                // Sample on GAME frames, not on bot-loop frames. The bot polls faster than the
                // game ticks, so keying on framesThisStage makes two runs report the exact
                // same game frame; keying on the loop counter did not, and the earlier
                // experiment could not be compared point-by-point because of it.
                lastHashBucket = hashBucket;
                ReadBullets(); ReadEnemies(); nb = nBullets;
                uint hh = 2166136261u;
                hh = (hh ^ (uint)gs.framesThisStage) * 16777619u;
                hh = (hh ^ (uint)nb) * 16777619u;
                hh = (hh ^ (uint)nEnemies) * 16777619u;
                for (int i = 0; i < nb; i++)
                {
                    hh = (hh ^ (uint)(int)(bullets[i].x * 2f)) * 16777619u;
                    hh = (hh ^ (uint)(int)(bullets[i].y * 2f)) * 16777619u;
                }
                hh = (hh ^ (uint)(int)(px * 4f)) * 16777619u;
                hh = (hh ^ (uint)(int)(py * 4f)) * 16777619u;
                hh = (hh ^ (uint)(int)(gs.power * 4f)) * 16777619u;
                log.WriteLine("HASH f=" + f + " fs=" + gs.framesThisStage + " nb=" + nb + " ne=" + nEnemies + " h=" + hh.ToString("X8"));
            }
            // Dialogue and other no-bullet stretches are not gameplay; report those frames
            // separately so moving/focus can be compared against replay statistics.
            bool gameplay = nb > 0;
            if (gameplay)
            {
                statFB++;
                if (useFocus) focusFramesB++;
                if (mgx != 0 || mgy != 0) moveFramesB++;
            }
            if (debug && f % 60 == 0) { Capture(); }
            if (verbose && f % 40 == 0)
                log.WriteLine(string.Format(
                    "f={0} p=({1:F1},{2:F1}) nb={3} ni={4} ne={19} nl={20} lc={21} pow={5:F1} lives={6:F0} bombs={7:F0} used={8:F0} dth={9:F0} ret={10} stage={11} fs={12} tier={13} goal=({14:F0},{15:F0}) coll={16} dir={17} ms={18} hot={22} hp={23:F1} bs={24} bx={25:F1} bhp={26}",
                    f, px, py, nb, nItems, gs.power, gs.lives, gs.bombs, gs.bombsUsed, gs.deaths, gs.retries,
                    gs.stage, gs.framesThisStage, bestTier, tgtX, tgtY, collect ? 1 : 0, bestDir, sw.ElapsedMilliseconds, nEnemies, nLasers, nLaserCells,
                    curHot, hotHere, gs.bossOk ? 1 : 0, gs.bossX, gs.bossLife));
            else if (f % 120 == 0)
                log.WriteLine(string.Format(
                    "f={0} p=({1:F1},{2:F1}) nb={3} ni={4} pow={5:F1} lives={6:F0} bombs={7:F0} used={8:F0} dth={9:F0} ret={10} stage={11} tier={12} dir={13} ms={14} hot={15} hp={16:F1} bs={17} bx={18:F1} bhp={19}",
                    f, px, py, nb, nItems, gs.power, gs.lives, gs.bombs, gs.bombsUsed, gs.deaths, gs.retries,
                    gs.stage, bestTier, bestDir, sw.ElapsedMilliseconds, curHot, hotHere,
                    gs.bossOk ? 1 : 0, gs.bossX, gs.bossLife));

            swTotal += sw.ElapsedMilliseconds;
            tDecideTicks += sw.ElapsedTicks - (tReadTicks - readTicksBefore);
            // Frame-locked runs are meant to go as fast as the game will produce frames, so
            // the 11 ms pacing that kept the loop near 87 Hz has to go; yield instead.
            // Pacing. The old code slept "11 ms" here, which (a) throttled the bot to ~87 Hz for
            // no reason and (b) actually slept ~15.6 ms because the process never raised the
            // timer resolution. Measured: a full 3.5 MB bullet read costs 0.31 ms and all reads
            // together ~0.2 ms, so there is nothing to throttle - the loop's real work is ~1 ms.
            // Instead, pace to the GAME: decide exactly once per game frame. That removes the
            // redundant polls (87 Hz of reads against 60 frames/s) and keeps the decision
            // aligned with the frame the input will be applied to.
            long workTicks = Stopwatch.GetTimestamp() - loopT0;   // 循环体（不含等帧）
            if (sandboxMode)
            {
                SbxCommit(lastMask, sbxSeq);
            }
            else if (fpsTarget > 0)
            {
                // ---- game-side pacer (doc 82; ordering corrected in doc 84) ----
                // ORDER MATTERS. The first version froze the game *after* the work, so the game ran
                // freely during the bot's read+decide (0.47 ms) and produced ~1.8 frames per slot:
                // measured in-game at fps=144 -> decPerFrame=0.549, missedGameFrames=1234.
                // Correct order: let the game run just long enough to produce ONE frame, freeze it
                // again, and only then wait out the rest of the slot. The whole read/decide/write
                // phase then happens on a frozen game - which also removes read races for free.
                // The game measures its own fps over a 0.5 s window (Supervisor.cpp:840-955) and
                // --pinmult keeps effectiveFramerateMultiplier at 1.0, so per-frame gameplay is
                // identical to the 60 fps baseline; only wall-clock time changes.
                long r0 = Stopwatch.GetTimestamp();
                NtResumeProcess(hPace);
                long r1 = Stopwatch.GetTimestamp();
                uint pfs = ReadU32(G_GAMEMANAGER + OFF_GM_FRAMES);
                bool advanced = false;
                for (int spin = 0; spin < 200000; spin++)
                {
                    if (ReadU32(G_GAMEMANAGER + OFF_GM_FRAMES) != pfs) { advanced = true; break; }
                    Thread.SpinWait(20);
                }
                long r2 = Stopwatch.GetTimestamp();
                // Instrumentation (doc 86): the paced rate came out 129 Hz instead of 144, and the
                // per-slot budget could not be closed by arithmetic alone. These two timers separate
                // the two candidates: the NtResume/NtSuspend syscall cost vs the wait for the game to
                // actually produce a frame after being resumed.
                tResumeWait += r2 - r1;
                tPaceSys += (r1 - r0);
                // A timed-out spin means the game's stage frame counter is not advancing (game over,
                // pause, dialogue, or a lost window). decPerFrame then reads a trivially perfect
                // 1.000 because no frame is ever missed -- so this counter exists to make such a
                // degenerate run self-identifying instead of looking like a success.
                if (!advanced) paceTimeout++;
                long q0 = Stopwatch.GetTimestamp();
                NtSuspendProcess(hPace);
                tPaceSys += Stopwatch.GetTimestamp() - q0;
                long nowT = Stopwatch.GetTimestamp();
                if (paceNext == 0) paceNext = nowT + pacePeriod;
                else { paceNext += pacePeriod; if (paceNext < nowT) paceNext = nowT; }   // 不累积欠账
                if (nowT < paceNext)
                {
                    long remMs = (paceNext - nowT) * 1000 / Stopwatch.Frequency;
                    if (paceSleep == 1 && remMs > 2) Thread.Sleep((int)(remMs - 1));   // timeBeginPeriod(1) already called
                    while (Stopwatch.GetTimestamp() < paceNext) Thread.SpinWait(20);
                }
                else
                {
                    // The slot was already past when we got here, so there was nothing left to wait
                    // for. paceLateMs alone cannot tell this case apart from "met the deadline exactly"
                    // (both read ~0), which is exactly why this counter exists.
                    paceClamp++;
                }
                if (paceDebug && paceSlots < 15)
                    log.WriteLine(string.Format(
                        "PACEDBG slot={0} Lk={1} workMs={2:F3} resumeMs={3:F3} A={4} end={5} period={6}",
                        paceSlots, loopT0, workTicks * 1000.0 / Stopwatch.Frequency,
                        (r2 - r1) * 1000.0 / Stopwatch.Frequency, paceNext, Stopwatch.GetTimestamp(), pacePeriod));
                // Lateness past the deadline. A pure spin loop cannot overshoot by more than a few
                // microseconds, so a larger value means this thread was descheduled (doc 86 measured
                // 0.81 ms/slot, which is exactly the 11% rate shortfall).
                long late = Stopwatch.GetTimestamp() - paceNext;
                if (late > 0) tPaceLate += late;
                paceSlots++;
            }
            else if (bmSync)
            {
                // Zero-invasion native 60fps end-of-calc-chain sync: wait for BulletManager::OnUpdate()
                // (Priority 12, last gameplay chain callback) to increment updateCount, so the next
                // frame's read/decide/write happens completely inside the ~15ms idle Draw/Present window
                // with zero NtSuspendProcess stalls and zero mid-frame torn snapshots.
                long bmT0 = Stopwatch.GetTimestamp();
                long bmSleepCut = Stopwatch.Frequency * 10 / 1000;
                long bmTimeout = Stopwatch.Frequency * 22 / 1000;
                while (true)
                {
                    if (ReadU32(ADDR_BM_UPDATE_COUNT) != lastBmUpd) break;
                    long el = Stopwatch.GetTimestamp() - bmT0;
                    if (el >= bmTimeout) break;
                    if (el < bmSleepCut) Thread.Sleep(1);
                    else Thread.SpinWait(50);
                }
            }
            else if (frameLock) Thread.SpinWait(200);
            else
            {
                // Spin (do not Sleep) until the game frame changes. Sleep(1) is ~1-2 ms, which is
                // longer than a whole frame once the frame limiter is bypassed (1.25 ms at
                // 800 fps), so sleeping would silently skip frames and the bot would only decide
                // on a fraction of them. Spinning keeps it at exactly one decision per game frame
                // at 60 fps AND unthrottled - which is what makes a 13x faster search honest.
                uint fsBefore = ReadU32(G_GAMEMANAGER + OFF_GM_FRAMES);
                for (int spin = 0; spin < 200000; spin++)
                {
                    if (ReadU32(G_GAMEMANAGER + OFF_GM_FRAMES) != fsBefore) break;
                    Thread.SpinWait(20);
                }
            }
            tWorkTicks += workTicks; tLoopTicks += Stopwatch.GetTimestamp() - loopT0; loopN++;
        }

        // Never leave the game frozen: the pacer suspends it for the whole read/decide phase, and a
        // break out of the loop can land inside that window.
        if (hPace != IntPtr.Zero) NtResumeProcess(hPace);
        if (sandboxMode) SbxDetach();
        GameState e = ReadState();
        SetDir(false, false, false, false); SetShift(false); SetZ(false);
        // with memory input the flags above only change our own state, so the mailbox has to
        // be pushed once more or the game is left holding whatever was last written
        if (memInputAddr != 0) { bombHold = 0; PushInput(); }
        log.WriteLine("PARAMS " + ParamString());
        log.WriteLine("DONE diff=" + e.difficulty + " stage=" + e.stage + " retries=" + e.retries + " deaths=" + (int)e.deaths +
            " lives=" + (int)e.lives + " bombs=" + (int)e.bombs + " bombsUsed=" + (int)e.bombsUsed +
            " maxPower=" + maxPower.ToString("F1") + " endPower=" + e.power.ToString("F1") +
            " score=" + (int)e.score + " graze=" + (int)e.graze +
            " avgBullets=" + (statF > 0 ? (float)statB / statF : 0).ToString("F1") +
            " focus=" + (statF > 0 ? (double)focusFrames / statF : 0).ToString("P1") +
            " moving=" + (statF > 0 ? (double)moveFrames / statF : 0).ToString("P1") +
            " collect=" + (statF > 0 ? (double)goalFrames / statF : 0).ToString("P1") +
            " dialogue=" + (statF > 0 ? (double)dialogueFrames / statF : 0).ToString("P1") +
            " [gameplay " + statFB + "f moving=" + (statFB > 0 ? (double)moveFramesB / statFB : 0).ToString("P1") +
            " focus=" + (statFB > 0 ? (double)focusFramesB / statFB : 0).ToString("P1") + "]" +
            " minGap=" + (minGap > 9990f ? -1 : minGap).ToString("F2") +
            " meanGap=" + (gapFrames > 0 ? gapSum / gapFrames : 0).ToString("F2") +
            " closeCall=" + closeCall.ToString("F0") +
            " gapFrames=" + gapFrames +
            " borderFrames=" + borderFrames + " bombSuppressed=" + borderSuppressed +
            " invSafeFrames=" + invSafeFrames + " bombSuppInv=" + bombSuppInv + " invMaxSeen=" + invMaxSeen +
            " lexPreOnline=" + lexPreOnline + " lexPad=" + lexPad + " lexCurve=" + (lexCurve ? 1 : 0) +
            " lexLaser2=" + (lexLaser2 ? 1 : 0) + " nLzRaw=" + nLzRaw + " lzBoxes=" + lzBoxTotal + " lzPrepCalls=" + lzPrepCalls +
            " giWrites=" + giWrites +
            " push=" + pushCount + " zOffPush=" + zOffPush + " zeroPush=" + zeroPush + " mbMismatch=" + mbMismatch +
            " polyUsed=" + polyUsed + " polyDead=" + polyDeadFrames + " polyAliveMean=" + (polyAliveN > 0 ? (polyAliveSum / polyAliveN) : 0f).ToString("F1") +
            " polyMinMean=" + (polyMinN > 0 ? (polyMinSum / polyMinN) : 0f).ToString("F2") +
            " planCalls=" + planCalls + " planDead=" + planDeadFrames + " planAliveMean=" + (planCalls > 0 ? (planAliveSum / (float)planCalls) : 0f).ToString("F1") + " planMinAlive=" + (planMinAlive > 9000 ? -1 : planMinAlive) +
            " speedSwitched=" + speedSwitched + " speedCntCur=" + (speedSwitched > 0 || speedCntCur > 0 ? speedCntCur : 0) + " speedCntAlt=" + speedCntAlt +
            " planFiltered=" + planFiltered + " planNoRoute=" + planNoRoute + " planStayOnly=" + planStayOnly +            " planBestUnsafe=" + planBestUnsafe + " planForcedMove=" + planForcedMove +
            " planTierDemoted=" + planTierDemoted + " planInertTier=" + planInertTier +
            " polyFiltered=" + polyFiltered +
            " sel17Diff=" + sel17Diff + " sel17Hold=" + sel17Hold + " sel17SpeedSw=" + sel17SpeedSw + " sel17Tie=" + sel17Tie +
            " focusOverrides=" + focusOverrides +
            " avgMs=" + (statF > 0 ? (double)swTotal / statF : 0).ToString("F2") +
            " readMs=" + (statF > 0 ? (double)tReadTicks / statF / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F2") +
            " decMs=" + (statF > 0 ? (double)tDecideTicks / statF / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F2") +
            " missedGameFrames=" + missedFrames +
            " fpsTarget=" + fpsTarget +
            " pacedSlots=" + paceSlots +
            " paceTimeout=" + paceTimeout +
            " paceResumeMs=" + (paceSlots > 0 ? (tResumeWait / (double)paceSlots * 1000.0 / Stopwatch.Frequency).ToString("F3") : "0") +
            " paceSysMs=" + (paceSlots > 0 ? (tPaceSys / (double)paceSlots * 1000.0 / Stopwatch.Frequency).ToString("F3") : "0") +
            " paceLateMs=" + (paceSlots > 0 ? (tPaceLate / (double)paceSlots * 1000.0 / Stopwatch.Frequency).ToString("F3") : "0") +
            " paceClamp=" + paceClamp +
            // keepActiveFixes > 0 proves the OS had deactivated the window; without --keepactive
            // every one of those frames would have been a frame the game never simulated.
            " keepActiveFixes=" + kaFixes +
            " keepActiveWrites=" + kaWrites +
            " pacedFps=" + (swRun.Elapsed.TotalSeconds > 0 ? (paceSlots / swRun.Elapsed.TotalSeconds).ToString("F0") : "0") +
            " decPerFrame=" + ((loopN + missedFrames) > 0 ? ((double)loopN / (loopN + missedFrames)).ToString("F3") : "0") +
            " enemyMs=" + (loopN > 0 ? (double)tEnemyTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " laserMs=" + (loopN > 0 ? (double)tLaserTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " ringMs=" + (loopN > 0 ? (double)tRingTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " speedOvMs=" + (loopN > 0 ? (double)tSpeedOvTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " stateMs=" + (loopN > 0 ? (double)tStateTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " tickMs=" + (loopN > 0 ? (double)tTickTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " scoreMs=" + (loopN > 0 ? (double)tScoreTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " lexMs=" + (loopN > 0 ? (double)lexMsTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " lexCalls=" + lexCalls +
            " lexBeamCalls=" + lexBeamCalls + " lexBeamDec=" + lexBeamDec +
            " lexFocusSw=" + lexFocusSw +
            " workMs=" + (loopN > 0 ? (double)tWorkTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " loopMs=" + (loopN > 0 ? (double)tLoopTicks / loopN / (double)Stopwatch.Frequency * 1000.0 : 0).ToString("F3") +
            " decisions=" + loopN +
            " gameFps=" + (swRun.Elapsed.TotalSeconds > 0 ? ((double)(maxPower > 0 ? statF : statF) / swRun.Elapsed.TotalSeconds).ToString("F0") : "0") +
            " wallSec=" + swRun.Elapsed.TotalSeconds.ToString("F1") +
            " repFrames=" + repFrames + " repChanges=" + repChanges + " repMissed=" + repMissed + " repSeedWrites=" + repSeedWrites + " repMenuPress=" + repMenuPress +
            " skipOn=" + skipOn + " skipHold=" + skipHold);
        if (curvestat) C2Stat();
        if (usePlannerV3) PlannerV3Stat();
        else if (usePlannerV2) PlannerV2Stat();
        if (valNetLoaded) ValNetStat();
        if (rgEnabled) ReachGridStat();
        if (bcNetLoaded) BCNetStat();
        // ---- 预测精度记录器：按弹种给出「模型预测 k 次读取后的位置 vs 实际位置」的误差 ----
        if (predK > 0)
        {
            string[] clsName = { "普通   ", "自机狙 ", "曲线/命令", "狙+曲线" };
            string[] baseName = { "普通   ", "自机狙 ", "曲线   ", "狙+曲线" };
            System.Text.StringBuilder sbp = new System.Text.StringBuilder();
            sbp.Append("PREDCHK 单位=真实帧差 readEvery=" + readEvery + "  (缺额=投影/df = 模型速度比真实小多少 px/帧)\r\n");
            int[] show = { 1, 2, 3, 6, 12 };
            for (int c = 0; c < 8; c++)
            {
                bool any = false;
                for (int q = 0; q < show.Length; q++) if (predCnt[c, show[q]] > 0) any = true;
                if (!any) continue;
                sbp.Append(baseName[c / 2] + (c % 2 == 1 ? "(生成中)" : "(正常)  ") + ": ");
                for (int q = 0; q < show.Length; q++)
                {
                    int df = show[q];
                    if (predCnt[c, df] == 0) continue;
                    double mean = predSum[c, df] / predCnt[c, df];
                    double deficit = predProj[c, df] / predCnt[c, df] / df;
                    double mspd = predSpd[c, df] / predCnt[c, df];
                    sbp.Append(string.Format("df{0}: {1,5:F2}px(缺额{2,5:F2}/帧,模型速度{3,4:F2},n={4,-6}) ", df, mean, deficit, mspd, predCnt[c, df]));
                }
                sbp.Append("\r\n");
            }
            sbp.Append("槽位消失=" + predGone + " 疑似复用=" + predReuse + " 每次读取新增弹=" + predNew);
            log.WriteLine(sbp.ToString());
            Console.WriteLine(sbp.ToString());
        }
        DirLogFlush();
        if (dirLog != null) { dirLog.WriteLine("#dirRuns=" + dlDRuns + " dirFrames=" + dlDFrames + " focusRuns=" + dlFRuns + " focusFrames=" + dlFFrames + " jointRuns=" + dlMRuns + " jointFrames=" + dlMFrames); dirLog.Close(); }
        RecBinClose();
        log.Close();
        Console.WriteLine("DONE");
    }
}
