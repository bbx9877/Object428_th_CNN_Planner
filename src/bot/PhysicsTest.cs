using System;
using System.IO;

// ---------------------------------------------------------------------------------------
// PhysicsTest.cs: Offline unit tests verifying decomp-audited TH07 engine physics fixes:
//   1. Player.cpp:1390-1409 exact independent X/Y wall clamp (no diagonal wall-speed boost)
//   2. BulletManager.cpp:843-873 ex&0x80 linear deceleration + discrete snap-aim
//   3. BulletManager.cpp:876-909 + GameManager.cpp:40-63 wall bounce (0x400 / 0x800)
//   4. BulletManager.cpp:349-445 Bullet::RunCommands() multi-command sequential chaining
//   5. ItemManager.cpp:152 POC auto-collect gate (power>=128 || difficulty>=4)
//   6. BulletManager.cpp:1067-1074 spawning transition double-step & non-lethal spawn phase
//   7. EnemyManager.cpp:789-808 non-Boss Cherry vs Boss Focus firing-column policy
// ---------------------------------------------------------------------------------------
partial class Bot
{
    static void PhysicsSelfTest()
    {
        int pass = 0, fail = 0;
        Action<string, bool, string> chk = (name, ok, detail) =>
        {
            if (ok) { pass++; Console.WriteLine("  PASS  " + name + "  " + detail); }
            else { fail++; Console.WriteLine("  FAIL  " + name + "  " + detail); }
        };

        // ---- 1) LexStep independent wall clamp (Player.cpp:1390-1409) ------------------
        {
            float nx, ny;
            // Bottom wall slide: diagonal down-left (-2.828, +2.828) at y=maxY must move X by -2.828, NOT -4.0
            LexStep(-2.828f, 2.828f, 4.0f, 100f, maxY, out nx, out ny);
            bool ok1 = Math.Abs(nx - (100f - 2.828f)) < 1e-3f && Math.Abs(ny - maxY) < 1e-3f;
            chk("[1a] LexStep bottom-wall diagonal slide", ok1,
                string.Format("nx={0:F3} (expect {1:F3}) ny={2:F3}", nx, 100f - 2.828f, ny));

            // Right wall slide: focused diagonal up-right (+1.131, -1.131) at x=maxX must move Y by -1.131, NOT -1.6
            LexStep(1.131f, -1.131f, 1.6f, maxX, 200f, out nx, out ny);
            bool ok2 = Math.Abs(nx - maxX) < 1e-3f && Math.Abs(ny - (200f - 1.131f)) < 1e-3f;
            chk("[1b] LexStep right-wall focus diagonal slide", ok2,
                string.Format("nx={0:F3} ny={1:F3} (expect {2:F3})", nx, ny, 200f - 1.131f));
        }

        // ---- 2) ex&0x80 decel-then-snap-aim (BulletManager.cpp:843-873) ----------------
        {
            float[] ox = new float[20], oy = new float[20];
            float tvx, tvy;
            // Moving right at speed=4, duration=4, then snap-aim at player directly below (110, 300) with s3=3.0
            int len = C2SimPath(
                100f, 100f, 4f, 0f, 0f, 4f,
                0x80, 0x80, 5, 16f, 1f,
                110f, 300f,
                0, 0, 0, 0f, 0f, 0, 0, 0f, 0f,
                0, 4, 0f, 3f, 1, 0,
                0f, 0, 0,
                null, null, null, null, null, null,
                ox, oy, 0, 10, out tvx, out tvy);
            // k=1..4: u3=0,1,2,3 -> speeds 4,3,2,1 along +x => x=104,107,109,110, y=100
            // k=5: u3==4 -> snaps straight down toward (110,300), speed=3 => x=110, y=103, clears 0x80
            bool okDecel = Math.Abs(ox[4] - 110f) < 1e-3f && Math.Abs(oy[4] - 100f) < 1e-3f;
            bool okSnap = Math.Abs(ox[5] - 110f) < 1e-2f && Math.Abs(oy[5] - 103f) < 1e-2f && len == 5;
            chk("[2a] 0x80 linear decel phase (k=1..4)", okDecel,
                string.Format("pos@4=({0:F2},{1:F2}) expect (110.00,100.00)", ox[4], oy[4]));
            chk("[2b] 0x80 discrete snap-aim turn (k=5)", okSnap,
                string.Format("pos@5=({0:F2},{1:F2}) len={2} expect (110.00,103.00) len=5", ox[5], oy[5], len));
        }

        // ---- 3) 0x800 / 0x400 wall bounce (BulletManager.cpp:876-909) ------------------
        {
            float[] ox = new float[20], oy = new float[20];
            float tvx, tvy;
            // Left bounce (0x800): x=0, vx=-4, sprPx=16 -> OOB when x+8<0 (x<-8): k=1(-4),k=2(-8),k=3(-12 -> bounces at k=4!)
            int lenL = C2SimPath(
                0f, 200f, -4f, 0f, C2PI, 4f,
                0x800, 0x800, 5, 16f, 1f,
                192f, 400f,
                0, 0, 0, 0f, 0f, 0, 0, 0f, 0f,
                0, 0, 0f, 0f, 0, 0,
                3f, 0, 1,
                null, null, null, null, null, null,
                ox, oy, 0, 8, out tvx, out tvy);
            // k=3 ends at x=-12 (OOB); at start of k=4 IsInBounds(-12,200,16,16)==false -> angle flips to 0, vx=+3 -> x=-9
            bool okL = Math.Abs(ox[3] - (-12f)) < 1e-2f && Math.Abs(ox[4] - (-9f)) < 1e-2f && tvx > 2.9f && lenL == 4;
            chk("[3a] 0x800 left-wall bounce", okL,
                string.Format("x@3={0:F2} x@4={1:F2} tvx={2:F2} len={3}", ox[3], ox[4], tvx, lenL));

            // Bottom bounce (0x400 vs 0x800): y=450, vy=+4, sprPx=16 -> OOB at y-8>448 (y>456)
            int lenB4 = C2SimPath(
                192f, 450f, 0f, 4f, C2PI * 0.5f, 4f,
                0x400, 0x400, 5, 16f, 1f,
                192f, 400f,
                0, 0, 0, 0f, 0f, 0, 0, 0f, 0f,
                0, 0, 0f, 0f, 0, 0,
                2.5f, 0, 1,
                null, null, null, null, null, null,
                ox, oy, 0, 8, out tvx, out tvy);
            // k=1: 454, k=2: 458 (OOB!), k=3: bounces up with vy=-2.5 -> 455.5
            bool okB4 = Math.Abs(oy[2] - 458f) < 1e-2f && Math.Abs(oy[3] - 455.5f) < 1e-2f && tvy < -2.4f && lenB4 == 3;
            chk("[3b] 0x400 bottom-wall bounce", okB4,
                string.Format("y@2={0:F2} y@3={1:F2} tvy={2:F2} len={3}", oy[2], oy[3], tvy, lenB4));

            // 0x800 must NOT bounce off bottom wall (keeps positive vy)
            float tvx8, tvy8;
            C2SimPath(
                192f, 450f, 0f, 4f, C2PI * 0.5f, 4f,
                0x800, 0x800, 5, 16f, 1f,
                192f, 400f,
                0, 0, 0, 0f, 0f, 0, 0, 0f, 0f,
                0, 0, 0f, 0f, 0, 0,
                2.5f, 0, 1,
                null, null, null, null, null, null,
                ox, oy, 0, 5, out tvx8, out tvy8);
            bool okB8 = tvy8 > 2.4f;
            chk("[3c] 0x800 no bottom-wall bounce", okB8,
                string.Format("tvy={0:F2} (expect +2.50)", tvy8));
        }

        // ---- 4) RunCommands() sequential 2-command chain (BulletManager.cpp:349-445) ---
        {
            float[] ox = new float[20], oy = new float[20];
            float[] cs = new float[5] { 1f, C2PI * 0.5f, 0f, 0f, 0f };
            float[] ca = new float[5] { 0f, 5f, 0f, 0f, 0f };
            int[] cd = new int[5] { 2, 1, 0, 0, 0 };
            int[] cl = new int[5] { 0, 1, 0, 0, 0 };
            uint[] ct = new uint[5] { 0x10u, 0x100u, 0u, 0u, 0u };
            int[] cf = new int[5] { 0, 0, 0, 0, 0 };
            float tvx, tvy;
            // Starts ef=0, v=(0,0).
            // k=1: pops cmd0 (0x10, dur=2, ax=1, ay=0) -> u1=0<2 -> vx=1, x=101
            // k=2: u1=1<2 -> vx=2, x=103
            // k=3: u1=2>=2 -> clears 0x10, x=105
            // k=4: ef==0 -> pops cmd1 (0x100, dur=1, a3=+PI/2, s3=5, maxT3=1) -> u3=0<1 -> decel along a=0, x=105+spdField
            // k=5: u3=1>=1 -> snaps to a=+PI/2, vy=+5, clears 0x100!
            int len = C2SimPath(
                100f, 100f, 0f, 0f, 0f, 2f,
                0, 0x110, 0, 16f, 1f,
                192f, 400f,
                0, 0, 0, 0f, 0f, 0, 0, 0f, 0f,
                0, 0, 0f, 0f, 0, 0,
                0f, 0, 0,
                cs, ca, cd, cl, ct, cf,
                ox, oy, 0, 10, out tvx, out tvy);
            bool okChain = Math.Abs(tvx) < 1e-2f && Math.Abs(tvy - 5f) < 1e-2f && len == 5;
            chk("[4] RunCommands() sequential 0x10 -> 0x100 chain", okChain,
                string.Format("termV=({0:F2},{1:F2}) len={2} expect (0.00,5.00) len=5", tvx, tvy, len));
        }

        // ---- 5) ComputeGoal POC gate (ItemManager.cpp:152) -----------------------------
        {
            int savedItems = nItems;
            nItems = 1;
            items[0].x = 200f; items[0].y = 350f; items[0].vx = 0f; items[0].vy = 1f;
            items[0].type = ITEM_PWR_S; items[0].state = 0; items[0].onscreen = true;
            float gx, gy;
            bool pLow = ComputeGoal(192f, 400f, 23f, 2f, 3, out gx, out gy);
            bool okLow = pLow && Math.Abs(gx - 200f) < 1f && gy > 300f; // must NOT fly to pocY=120!
            chk("[5a] ComputeGoal below full power intercepts item directly", okLow,
                string.Format("g=({0:F1},{1:F1}) expect near (200,358)", gx, gy));

            bool pFull = ComputeGoal(192f, 400f, 128f, 2f, 3, out gx, out gy);
            bool okFull = pFull && Math.Abs(gy - (pocY - 8f)) < 1f;
            chk("[5b] ComputeGoal at full power (128) triggers POC line", okFull,
                string.Format("g=({0:F1},{1:F1}) expect y={2:F1}", gx, gy, pocY - 8f));

            bool pExtra = ComputeGoal(192f, 400f, 23f, 2f, 4, out gx, out gy);
            bool okExtra = pExtra && Math.Abs(gy - (pocY - 8f)) < 1f;
            chk("[5c] ComputeGoal on Extra (diff=4) triggers POC line", okExtra,
                string.Format("g=({0:F1},{1:F1}) expect y={2:F1}", gx, gy, pocY - 8f));
            nItems = savedItems;
        }

        // ---- 6) Spawning bullet double-step transition (BulletManager.cpp:1067-1074) ---
        {
            int savedNb = nBullets;
            nBullets = 1;
            bullets[0].x = 192f; bullets[0].y = 100f;
            bullets[0].vx = 0f; bullets[0].vy = 4f;
            bullets[0].hw = 2f; bullets[0].hh = 2f;
            bullets[0].vmul = 0.5f; bullets[0].sp = 3;
            bullets[0].ex = 0; bullets[0].st = 2; bullets[0].slot = 0; bullets[0].cid = -1;
            Pv3Prep(192f, 110f, 4f, 1, 0, 10);
            float clr;
            bool hitK2 = Pv3Eval(192f, 104f, 2, 0, false, out clr);   // k=2 < sp=3: non-lethal!
            bool hitK3 = Pv3Eval(192f, 110f, 3, 0, false, out clr);   // k=3 == sp=3: y = 100 + 2*3 + 4*1 = 110 -> lethal!
            bool okSpawn = !hitK2 && hitK3;
            chk("[6] Spawning non-lethal (k<sp) & double-step lethal (k==sp)", okSpawn,
                string.Format("hit@k2={0} (expect False) hit@k3@y110={1} (expect True)", hitK2, hitK3));
            nBullets = savedNb;
        }

        // ---- 7) Non-Boss Cherry vs Boss Focus column policy (EnemyManager.cpp:789) -----
        {
            Pv3Prep(192f, 350f, 4f, 0, 0, 26);
            int vc1, vc2, vc3, vc4;
            float scStageF, scStageN, scBossF, scBossN;
            pv3PrevDir = 0; pv3PrevF = 0;
            // Open field (nearMin=30) aligned under enemy x=192:
            Pv3FinalEval(192f, 350f, 26, 0f, 30f, 0, true, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 402f, 128f, 3f, false, false, false, out vc1, out scStageF);
            Pv3FinalEval(192f, 350f, 26, 0f, 30f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 402f, 128f, 3f, false, false, false, out vc2, out scStageN);
            Pv3FinalEval(192f, 350f, 26, 0f, 30f, 0, true, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 402f, 128f, 3f, false, true, false, out vc3, out scBossF);
            Pv3FinalEval(192f, 350f, 26, 0f, 30f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 402f, 128f, 3f, false, true, false, out vc4, out scBossN);
            bool okPol = (scStageN > scStageF) && (scBossF > scBossN);
            chk("[7] Non-Boss prefers Unfocus (Cherry) & Boss prefers Focus (DPS)", okPol,
                string.Format("stage N={0:F1} vs F={1:F1} | boss F={2:F1} vs N={3:F1}", scStageN, scStageF, scBossF, scBossN));
        }

        // ---- 8) Dynamic rotating & translating lasers (EclManager prio 10 -> BulletManager prio 12) ----
        {
            int savedH = lexiH;
            lexiH = 20;
            ResetLaserTracker();
            Array.Clear(laserBuf, 0, laserBuf.Length);
            // Helper to pack slot 0 into laserBuf
            Action<float, float, float, int> writeLz = (px0, py0, ang0, tmr0) =>
            {
                Array.Clear(laserBuf, 0, LASER_STRIDE);
                Buffer.BlockCopy(BitConverter.GetBytes(1), 0, laserBuf, L2_OFF_INUSE, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(px0), 0, laserBuf, L2_OFF_POS, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(py0), 0, laserBuf, L2_OFF_POS + 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(ang0), 0, laserBuf, L2_OFF_ANGLE, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(0f), 0, laserBuf, L2_OFF_START, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(200f), 0, laserBuf, L2_OFF_END, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(200f), 0, laserBuf, L2_OFF_STARTLEN, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(16f), 0, laserBuf, L2_OFF_WIDTH, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(0f), 0, laserBuf, L2_OFF_SPEED, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(10), 0, laserBuf, L2_OFF_STARTTIME, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(10), 0, laserBuf, L2_OFF_HITSTARTTIME, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(120), 0, laserBuf, L2_OFF_DURATION, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(10), 0, laserBuf, L2_OFF_ENDTIME, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(10), 0, laserBuf, L2_OFF_HITENDTIME, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(tmr0), 0, laserBuf, L2_OFF_TIMER, 4);
                laserBuf[L2_OFF_STATE] = 1; // ACTIVE
            };
            // Frame 100: horizontal beam (angle=0) at (100,100); Frame 101: rotated +0.05 rad & shifted +2px in X
            writeLz(100f, 100f, 0.00f, 10);
            ReadLaserRaw2(6, 100);
            writeLz(102f, 100f, 0.05f, 11);
            ReadLaserRaw2(6, 101);
            bool okTrack = nLzRaw == 1 && Math.Abs(lzRaw[0].angVel - 0.05f) < 1e-4f && Math.Abs(lzRaw[0].vx - 2.0f) < 1e-4f;
            chk("[8a] ReadLaserRaw2 tracks angVel & origin velocity across frames", okTrack,
                string.Format("av={0:F4} vx={1:F2}", nLzRaw > 0 ? lzRaw[0].angVel : 0f, nLzRaw > 0 ? lzRaw[0].vx : 0f));

            // Same-frame re-read (fs=101 again) must preserve angVel without zeroing
            ReadLaserRaw2(6, 101);
            bool okSame = nLzRaw == 1 && Math.Abs(lzRaw[0].angVel - 0.05f) < 1e-4f;
            chk("[8b] ReadLaserRaw2 same-frame re-read preserves angVel", okSame,
                string.Format("av={0:F4}", nLzRaw > 0 ? lzRaw[0].angVel : 0f));

            // At k=10: angle = 0.05 + 10*0.05 = 0.55 rad, pos = (122, 100). Point 100px along rotated beam must hit,
            // while point on old horizontal line (222, 100) must now be clear!
            float tx = 122f + (float)Math.Cos(0.55f) * 100f;
            float ty = 100f + (float)Math.Sin(0.55f) * 100f;
            bool hitRot = LexLzAnyHit(10, tx, ty, 0f);
            bool hitOld = LexLzAnyHit(10, 222f, 100f, 0f);
            chk("[8c] Rotating+moving laser hits swept point & clears old ray", hitRot && !hitOld,
                string.Format("hitSwept={0} hitOld={1}", hitRot, hitOld));

            // [8d] 2nd-order circular orbit laser extrapolation (R=80, omega=0.04 rad/f around (192,200))
            // Must track true circle within <1.5px at k=26 and k=45 instead of O(k^2) linear tangent drift (>40px)!
            lexiH = 48;
            ResetLaserTracker();
            float ocx = 192f, ocy = 200f, oR = 80f, oW = 0.04f;
            for (int f0 = 0; f0 < 6; f0++)
            {
                float th = f0 * oW;
                float ox = ocx + oR * (float)Math.Cos(th);
                float oy = ocy + oR * (float)Math.Sin(th);
                writeLz(ox, oy, th + 1.570796f, 20 + f0);
                ReadLaserRaw2(4, 200 + f0);
            }
            bool okOm = nLzRaw == 1 && Math.Abs(lzRaw[0].vOmega - oW) < 0.005f;
            float trueX26 = ocx + oR * (float)Math.Cos((5 + 26) * oW);
            float trueY26 = ocy + oR * (float)Math.Sin((5 + 26) * oW);
            float trueX45 = ocx + oR * (float)Math.Cos((5 + 45) * oW);
            float trueY45 = ocy + oR * (float)Math.Sin((5 + 45) * oW);
            LexLzBox b26 = lzBoxes[lzKOff[26]];
            LexLzBox b45 = lzBoxes[lzKOff[45]];
            float err26 = (float)Math.Sqrt((b26.posx - trueX26) * (b26.posx - trueX26) + (b26.posy - trueY26) * (b26.posy - trueY26));
            float err45 = (float)Math.Sqrt((b45.posx - trueX45) * (b45.posx - trueX45) + (b45.posy - trueY45) * (b45.posy - trueY45));
            chk("[8d] 2nd-order orbiting laser tracks circular path with O(1) error at k=26,45",
                okOm && err26 < 1.5f && err45 < 2.5f,
                string.Format("vOmega={0:F4} err26={1:F2}px err45={2:F2}px", nLzRaw > 0 ? lzRaw[0].vOmega : 0f, err26, err45));

            // [8e] Straight-line moving laser keeps vOmega == 0 and exact linear path
            ResetLaserTracker();
            for (int f0 = 0; f0 < 4; f0++)
            {
                writeLz(100f + f0 * 3f, 150f + f0 * 1.5f, 0.2f, 20 + f0);
                ReadLaserRaw2(4, 300 + f0);
            }
            bool okLin = nLzRaw == 1 && Math.Abs(lzRaw[0].vOmega) < 1e-5f;
            LexLzBox bl26 = lzBoxes[lzKOff[26]];
            float linErr = Math.Abs(bl26.posx - (109f + 26f * 3f)) + Math.Abs(bl26.posy - (154.5f + 26f * 1.5f));
            chk("[8e] Straight-line laser keeps vOmega=0 & exact linear extrapolation",
                okLin && linErr < 0.05f,
                string.Format("vOmega={0:F5} linErr={1:F3}px", nLzRaw > 0 ? lzRaw[0].vOmega : 0f, linErr));

            ResetLaserTracker();
            nLzRaw = 0; lzPrepK = 0; lexiH = savedH;
        }

        // ---- 9) Enemy exact kinematics (POLAR/INTERP) & afterimage trail (EnemyManager.cpp:756-771) ----
        {
            int savedNe = nEnemies;
            nEnemies = 1;
            enemies[0].x = 200f; enemies[0].y = 100f;
            enemies[0].vx = 0f; enemies[0].vy = 10f;
            enemies[0].hw = 11f; enemies[0].hh = 11f;
            EnmKin kin = new EnmKin();
            kin.moveMode = 2; // ENEMY_MOVE_INTERP
            kin.interpEasing = 0; // linear
            kin.interpStartX = 200f; kin.interpStartY = 100f;
            kin.interpX = 0f; kin.interpY = 50f;
            kin.interpStartTime = 5;
            kin.interpTimer = 5;
            kin.rawHx = 30f; kin.rawHy = 30f;
            kin.trailFlags = 3; // enable | shrink
            kin.trailCount = 20;
            kin.trailInterval = 19; // checks j = 1, 7, 13
            kin.histSlot = 0;
            // Populate enemyHistory[0..18]: enemy was moving down at 10px/f from y=100 backwards
            for (int hj = 0; hj < 19; hj++)
            {
                enHistX[hj] = (hj < 12) ? 200f : -999f; // hj>=12 uninitialized (EnemyManager.hpp:297 sets pos.x=-999)
                enHistY[hj] = (hj < 12) ? (100f - hj * 5f) : -999f;
            }
            enKin[0] = kin;
            enHasEx[0] = true;

            float[] hx = new float[20], hy = new float[20];
            EnmSimPath(ref enemies[0], ref kin, 10, hx, hy);
            // k=1..5: y = 110, 120, 130, 140, 150; k=6..10: stops at 150!
            bool okInterp = Math.Abs(hy[3] - 130f) < 1e-2f && Math.Abs(hy[5] - 150f) < 1e-2f && Math.Abs(hy[9] - 150f) < 1e-2f;
            chk("[9a] EnmSimPath ENEMY_MOVE_INTERP reaches target and stops", okInterp,
                string.Format("y@3={0:F1} y@5={1:F1} y@9={2:F1} (expect 130,150,150)", hy[3], hy[5], hy[9]));

            // Test trail afterimage collision inside Pv3Prep / Pv3Eval:
            // At k=2, trail node j=7 is at enemyHistory[7-2]=enemyHistory[5] -> (200, 75),
            // whereas head is at (200, 120) -> 45px away from y=75!
            Pv3Prep(200f, 80f, 4f, 0, 1, 10);
            float clr;
            bool hitTrailPast = Pv3Eval(200f, 75f, 2, 0, false, out clr);
            // At k=10, trail node j=7 is at head[10-7]=head[3] -> (200, 130), whereas head is at (200, 150)!
            bool hitTrailFut = Pv3Eval(200f, 130f, 10, 0, false, out clr);
            // At k=1, trail node j=13 reads enemyHistory[12] == -999 (uninitialized) -> must NOT hit at (200, 40)!
            bool hitUninit = Pv3Eval(200f, 40f, 1, 0, false, out clr);
            chk("[9b] Enemy trail afterimage hits exact past(k<=j) & future(k>j) nodes", hitTrailPast && hitTrailFut && !hitUninit,
                string.Format("hitPast@y75={0} hitFut@y130={1} hitUninit={2}", hitTrailPast, hitTrailFut, hitUninit));

            enHasEx[0] = false;
            nEnemies = savedNe;
        }

        // ---- 10) v83 LNN Fixes: Wall-clamped viability, Pending enemy soft repulsion, Safe POC ceiling, Slow-mo barrier ----
        {
            int savedNe = nEnemies, savedNse = nSoftEnemies, savedNb = nBullets, savedNi = nItems;
            float savedMult = curEffectiveMult;

            // [10a] Wall-clamped viability must reject degenerate clamped directions at corners
            nBullets = 0; nEnemies = 0; nSoftEnemies = 0;
            Pv3Prep(192f, 300f, 4f, 0, 0, 10);
            int vcCenter, vcCorner; float vsCenter, vsCorner;
            Pv3Viability(192f, 300f, 1, 4f, 2.828f, 0, false, out vcCenter, out vsCenter);
            Pv3Viability(minX, maxY, 1, 4f, 2.828f, 0, false, out vcCorner, out vsCorner);
            chk("[10a] Pv3Viability discounts wall-clamped corner directions", vcCenter == 9 && vcCorner == 4 && vsCorner < vsCenter * 0.6f,
                string.Format("center={0}({1:F1}) corner={2}({3:F1})", vcCenter, vsCenter, vcCorner, vsCorner));

            // [10b] Visible pending enemy (e.g. Alice doll) never hard-kills, only reduces soft clearance
            nSoftEnemies = 1;
            softEnemies[0].x = 200f; softEnemies[0].y = 300f;
            softEnemies[0].vx = 0f; softEnemies[0].vy = 0f;
            softEnemies[0].hw = 9f; softEnemies[0].hh = 9f;
            Pv3Prep(200f, 300f, 4f, 0, 0, 10);
            float clrPend;
            bool hitPend = Pv3Eval(200f, 300f, 1, 0, false, out clrPend);
            chk("[10b] Visible pending enemy is non-lethal soft repulsion only", !hitPend && clrPend < 1.0f,
                string.Format("hit={0} clr={1:F2}", hitPend, clrPend));
            nSoftEnemies = 0;

            // [10c] ComputeGoal safe ceiling: POC allowed between waves, suppressed during active enemy waves
            nItems = 1;
            items[0].x = 180f; items[0].y = 90f; items[0].type = ITEM_POINT; items[0].state = 0; items[0].onscreen = true;
            nEnemies = 0; nBullets = 0;
            float gx1, gy1, gx2, gy2;
            bool pClean = ComputeGoal(192f, 360f, 128f, 3f, 3, false, out gx1, out gy1);
            nEnemies = 3; nBullets = 50;
            bool pWave = ComputeGoal(192f, 360f, 128f, 3f, 3, false, out gx2, out gy2);
            chk("[10c] ComputeGoal dips POC cleanly between waves & blocks wave-suicide", pClean && Math.Abs(gy1 - (pocY - 8f)) < 1f && !pWave,
                string.Format("clean={0}(gy={1:F1}) wave={2}(gy={3:F1})", pClean, gy1, pWave, gy2));

            // [10d] Youmu slow-mo (effectiveMult=0.25) raises near-bullet and bottom-wall barriers
            pv3SlowMo = false;
            float bNorm = Pv3Barrier(10f, 1), wNorm = Pv3WallCornerBarrier(192f, maxY - 10f, 3f);
            pv3SlowMo = true;
            float bSlow = Pv3Barrier(10f, 1), wSlow = Pv3WallCornerBarrier(192f, maxY - 10f, 3f);
            pv3SlowMo = false;
            chk("[10d] Youmu slow-mo widens clearance and bottom-wall barriers", bSlow > bNorm * 2.0f && wSlow > wNorm * 1.25f,
                string.Format("bar norm={0:F1} slow={1:F1}; wall norm={2:F1} slow={3:F1}", bNorm, bSlow, wNorm, wSlow));

            // [11a] Player.cpp:1384-1389 exact slow-mo player displacement scaling (effectiveMult=1/3)
            pv3MoveMult = 1f / 3f;
            float nxSlow, nySlow;
            Pv3Step(4, false, 100f, 300f, 4.0f, 2.828f, out nxSlow, out nySlow);
            float nxFoc, nyFoc;
            Pv3Step(6, true, 100f, 300f, 4.0f, 2.828f, out nxFoc, out nyFoc);
            int vcSlow; float vsSlow;
            Pv3Viability(192f, 300f, 1, 4f, 2.828f, 0, false, out vcSlow, out vsSlow);
            pv3MoveMult = 1.0f;
            bool okSlowStep = Math.Abs((nxSlow - 100f) - (4.0f / 3f)) < 1e-2f
                           && Math.Abs((nxFoc - 100f) - (speedDiagonalFocus / 3f)) < 1e-2f
                           && vcSlow == 9;
            chk("[11a] Pv3Step & Pv3Viability match Player.cpp slow-mo 1/3 velocity", okSlowStep,
                string.Format("fastDx={0:F3} focDiagDx={1:F3} viab={2}", nxSlow - 100f, nxFoc - 100f, vcSlow));

            // [11b] Boss combat altitude band favors y=350 over Youmu slash zone y=290
            int vcHi, vcMid; float scHi, scMid;
            Pv3FinalEval(192f, 290f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 350f, 128f, 3f, false, true, false, out vcHi, out scHi);
            Pv3FinalEval(192f, 350f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         192f, false, 192f, 350f, 128f, 3f, false, true, false, out vcMid, out scMid);
            chk("[11b] Boss altitude band strongly prefers y=350 over slash band y=290", scMid > scHi + 20f,
                string.Format("sc@290={0:F1} sc@350={1:F1}", scHi, scMid));

            nEnemies = savedNe; nSoftEnemies = savedNse; nBullets = savedNb; nItems = savedNi;
            curEffectiveMult = savedMult;
        }

        // ---- 12) v86 General Scoring & Item Collection (Survival-First) ----
        {
            int savedNe = nEnemies, savedNse = nSoftEnemies, savedNb = nBullets, savedNi = nItems;
            int savedLz = nLzRaw, savedLc = nLaserCells;
            bool savedPoc = goalIsPoc;
            float savedGw = goalWeight;

            // [12a] Safe-annulus graze rewards clr in [10.5, 27] ungrazed bullets, ignores grazed
            //       bullets, and gives ZERO bonus when any bullet is closer than 10.5px.
            nEnemies = 0; nSoftEnemies = 0; nLzRaw = 0; nLaserCells = 0; nItems = 0;
            nBullets = 2;
            // Bullet 0: ungrazed at x=214 (dx=22, hw=2+2+0.5=4.5 -> clr=17.5px, inside [10.5, 27])
            bullets[0].x = 214f; bullets[0].y = 350f; bullets[0].vx = 0f; bullets[0].vy = 0f;
            bullets[0].hw = 2f; bullets[0].hh = 2f; bullets[0].vmul = 1f; bullets[0].sp = 0;
            bullets[0].ex = 0; bullets[0].st = 1; bullets[0].slot = 0; bullets[0].cid = -1; bullets[0].grazed = 0;
            // Bullet 1: already grazed at x=170 (clr=17.5px)
            bullets[1] = bullets[0]; bullets[1].x = 170f; bullets[1].slot = 1; bullets[1].grazed = 1;
            Pv3Prep(192f, 350f, 4f, 2, 0, 26, 128f, 3f, false);
            float hbSafe, hbClose, hbLowNear; int grSafe, grClose, grLowNear, itTmp;
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 17.5f, false, false, 128f, false, out hbSafe, out grSafe, out itTmp);
            // Low nearMin (<8.5px) must give ZERO bonus even if bullets exist
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 7.0f, false, false, 128f, false, out hbLowNear, out grLowNear, out itTmp);
            // Put Bullet 1 closer than 10.5px (dx=10 -> clr=5.5px) -> must block graze credit!
            bullets[1].x = 202f; bullets[1].grazed = 0;
            Pv3Prep(192f, 350f, 4f, 2, 0, 26, 128f, 3f, false);
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 12.0f, false, false, 128f, false, out hbClose, out grClose, out itTmp);
            // Wall-edge grazing (y=420) and active-laser grazing (nLzRaw=1) must yield ZERO bonus
            bullets[1].x = 170f; bullets[1].grazed = 1;
            bullets[0].y = 420f;
            Pv3Prep(192f, 420f, 4f, 2, 0, 26, 128f, 3f, false);
            float hbWall, hbLz; int grWall, grLz;
            Pv3EvalPathHarvest(192f, 420f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 17.5f, false, false, 128f, false, out hbWall, out grWall, out itTmp);
            bullets[0].y = 350f; nLzRaw = 1;
            Pv3Prep(192f, 350f, 4f, 2, 0, 26, 128f, 3f, false);
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 17.5f, false, false, 128f, false, out hbLz, out grLz, out itTmp);
            nLzRaw = 0;
            chk("[12a] Safe-annulus graze credits only ungrazed [10.5..27] & blocks <10.5/wall/laser",
                grSafe == 1 && hbSafe > 0f && grLowNear == 0 && hbLowNear == 0f && grClose == 0 && hbClose == 0f
                && grWall == 0 && hbWall == 0f && grLz == 0 && hbLz == 0f,
                string.Format("safe={0}({1:F1}) lowNear={2} close={3} wall={4} lz={5}", grSafe, hbSafe, grLowNear, grClose, grWall, grLz));

            // [12b] Trajectory item scoop catches falling item cluster when safe, zero when unsafe
            nBullets = 0; nItems = 2;
            items[0].x = 192f; items[0].y = 330f; items[0].vx = 0f; items[0].vy = 2f;
            items[0].type = ITEM_POINT; items[0].state = 0; items[0].onscreen = true;
            items[1].x = 198f; items[1].y = 336f; items[1].vx = 0f; items[1].vy = 2f;
            items[1].type = ITEM_CHERRY; items[1].state = 0; items[1].onscreen = true;
            Pv3Prep(192f, 350f, 4f, 0, 0, 26, 128f, 3f, false);
            float hbIt, hbItUnsafe; int grIt, nIt, nItUnsafe;
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 9, 48f, false, false, 128f, false, out hbIt, out grIt, out nIt);
            Pv3EvalPathHarvest(192f, 350f, 0, 26, 4f, 2.828f, -1, 0, false, 0, false,
                               26, 2, 48f, false, false, 128f, false, out hbItUnsafe, out grIt, out nItUnsafe);
            chk("[12b] Trajectory item scoop catches safe cluster & suppresses on low viability",
                nIt == 2 && hbIt > 8f && nItUnsafe == 0 && hbItUnsafe == 0f,
                string.Format("safe={0}({1:F1}) lowViab={2}({3:F1})", nIt, hbIt, nItUnsafe, hbItUnsafe));

            // [12c] Centered clean POC & Boss-pause flank POC (>=95px from bossX, aborts on nb>0)
            nEnemies = 0; nBullets = 0; nItems = 3;
            for (int ii = 0; ii < 3; ii++)
            {
                items[ii].x = 20f; items[ii].y = 200f; items[ii].vx = 0f; items[ii].vy = 1f;
                items[ii].type = ITEM_POINT; items[ii].state = 0; items[ii].onscreen = true;
            }
            float gxC, gyC, gxB0, gyB0, gxB1, gyB1;
            bool okCleanC = ComputeGoal(25f, 360f, 128f, 3f, 3, false, 192f, 120f, out gxC, out gyC);
            bool cleanCentered = okCleanC && goalIsPoc && gxC >= minX + 80f && Math.Abs(gyC - (pocY - 8f)) < 1f;
            nEnemies = 1;
            bool okBoss0 = ComputeGoal(140f, 350f, 128f, 3f, 3, true, 192f, 120f, out gxB0, out gyB0);
            bool bossFlank = okBoss0 && goalIsPoc && Math.Abs(gxB0 - 192f) >= 95f && Math.Abs(gyB0 - (pocY - 8f)) < 1f;
            nBullets = 10;
            bool okBoss1 = ComputeGoal(140f, 350f, 128f, 3f, 3, true, 192f, 120f, out gxB1, out gyB1);
            bool bossAbort = !goalIsPoc;
            chk("[12c] Centered inter-wave POC & Boss-pause flank POC (aborts on nb>0)",
                cleanCentered && bossFlank && bossAbort,
                string.Format("cleanX={0:F0} bossFlankX={1:F0} abortPoc={2}", gxC, gxB0, bossAbort));

            // [12d] Post-POC upper-altitude recovery strongly prefers descending to mid-lower field
            nBullets = 0; nEnemies = 0; nItems = 0;
            Pv3Prep(192f, 200f, 4f, 0, 0, 26, 128f, 3f, false);
            int vcTop, vcLow; float scTop, scLow;
            Pv3FinalEval(192f, 110f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         -1e9f, false, 192f, 360f, 128f, 3f, false, false, false, 0f, 0, out vcTop, out scTop);
            Pv3FinalEval(192f, 310f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         -1e9f, false, 192f, 360f, 128f, 3f, false, false, false, 0f, 0, out vcLow, out scLow);
            chk("[12d] Post-POC altitude recovery strongly pulls y=110 back down to y=310",
                scLow > scTop + 70f,
                string.Format("sc@110={0:F1} sc@310={1:F1}", scTop, scLow));

            nEnemies = savedNe; nSoftEnemies = savedNse; nBullets = savedNb; nItems = savedNi;
            nLzRaw = savedLz; nLaserCells = savedLc; goalIsPoc = savedPoc; goalWeight = savedGw;
        }

        // ---- 13) RecBin TREC v1 round-trip & ValNetFeat online-vs-offline parity ----
        {
            int savedNe = nEnemies, savedNse = nSoftEnemies, savedLz = nLzRaw;
            int savedH = lexiH;
            lexiH = 26;
            nEnemies = 1; nSoftEnemies = 0;
            enemies[0].x = 192f; enemies[0].y = 120f; enemies[0].hw = 16f; enemies[0].hh = 16f;
            enemies[0].vx = 1.5f; enemies[0].vy = 0.5f; enHasEx[0] = false; enIsBoss[0] = true;
            bullets[0].x = 180f; bullets[0].y = 200f; bullets[0].vx = 1.25f; bullets[0].vy = 2.5f;
            bullets[0].hw = 4f; bullets[0].hh = 4f; bullets[0].vmul = 1f; bullets[0].sp = 0; bullets[0].ex = 0; bullets[0].cid = -1;
            bullets[1].x = 220f; bullets[1].y = 300f; bullets[1].vx = -2.0f; bullets[1].vy = 1.0f;
            bullets[1].hw = 6f; bullets[1].hh = 6f; bullets[1].vmul = 0.5f; bullets[1].sp = 8; bullets[1].ex = 0; bullets[1].cid = -1;
            nLzRaw = 0; lzPrepK = 0;

            float[] liveIn = new float[ValNetFeat.IN_LEN];
            float[] liveW = new float[ValNetFeat.AREA];
            BuildValNetInputLive(liveIn, liveW, 2, 1);

            string tmpRec = Path.Combine(Path.GetTempPath(), "th07_recbin_test.trec");
            recBinPath = tmpRec; recStride = 2; fixSeed = 40001;
            RecBinOpen();
            GameState gsT = new GameState();
            gsT.stage = 4; gsT.framesThisStage = 100; gsT.bossOk = true; gsT.spellActive = true; gsT.spellIdx = 67;
            RecBinTick(gsT, 192f, 380f, 2, 1, 3, false, false, false, false, false, false);
            RecBinClose();
            recBinPath = null;

            float[] offIn = new float[ValNetFeat.IN_LEN];
            float[] offW = new float[ValNetFeat.AREA];
            bool okHdr = false;
            float maxDiff = 999f;
            using (BinaryReader br = new BinaryReader(File.OpenRead(tmpRec)))
            {
                byte[] mag = br.ReadBytes(4);
                int ver = br.ReadInt32(), str = br.ReadInt32(), sd = br.ReadInt32();
                int stg = br.ReadInt32(), fs = br.ReadInt32();
                float pxr = br.ReadSingle(), pyr = br.ReadSingle();
                ushort rnb = br.ReadUInt16(), rne = br.ReadUInt16(), rlz0 = br.ReadUInt16(), rlzf = br.ReadUInt16();
                ushort rfl = br.ReadUInt16(); short rsp = br.ReadInt16();
                br.ReadBytes(4); br.ReadSingle();
                okHdr = (mag[0] == 'T' && mag[3] == 'C' && ver == 1 && str == 2 && sd == 40001 && stg == 4 && fs == 100 && rnb == 2 && rne == 1 && rsp == 67);
                ValNetFeat.BeginFrame(offIn, offW);
                for (int i = 0; i < rnb; i++)
                {
                    float bx = br.ReadInt16() / 16f, by = br.ReadInt16() / 16f;
                    float bvx = br.ReadInt16() / 256f, bvy = br.ReadInt16() / 256f;
                    float bhw = br.ReadByte() / 8f, bhh = br.ReadByte() / 8f;
                    int bsp = br.ReadByte(); byte bfl = br.ReadByte();
                    float bvm = (bfl >> 2) / 20f;
                    float x16, y16, x32, y32, x56, y56;
                    if ((bfl & 1) != 0)
                    {
                        x16 = br.ReadInt16() / 16f; y16 = br.ReadInt16() / 16f;
                        x32 = br.ReadInt16() / 16f; y32 = br.ReadInt16() / 16f;
                        x56 = br.ReadInt16() / 16f; y56 = br.ReadInt16() / 16f;
                    }
                    else
                    {
                        ValNetFeat.PredictLinearBullet(bx, by, bvx, bvy, bvm, bsp, 16, out x16, out y16);
                        ValNetFeat.PredictLinearBullet(bx, by, bvx, bvy, bvm, bsp, 32, out x32, out y32);
                        ValNetFeat.PredictLinearBullet(bx, by, bvx, bvy, bvm, bsp, 56, out x56, out y56);
                    }
                    ValNetFeat.AddBullet(offIn, offW, bx, by, x16, y16, x32, y32, x56, y56, bvx, bvy, bhw, bhh, bsp);
                }
                for (int i = 0; i < rne; i++)
                {
                    float ex0 = br.ReadInt16() / 16f, ey0 = br.ReadInt16() / 16f;
                    short ex26s = br.ReadInt16(), ey26s = br.ReadInt16();
                    br.ReadInt16(); br.ReadInt16();
                    float ehw = br.ReadByte() / 4f, ehh = br.ReadByte() / 4f;
                    byte efl = br.ReadByte(); br.ReadByte();
                    float ex26 = ex26s <= -31000 ? -9999f : ex26s / 16f;
                    float ey26 = ey26s <= -31000 ? -9999f : ey26s / 16f;
                    ValNetFeat.AddEnemy(offIn, ex0, ey0, ex26, ey26, ehw, ehh, efl);
                }
                ValNetFeat.Finalize(offIn, offW);
                maxDiff = 0f;
                for (int i = 0; i < ValNetFeat.IN_LEN; i++)
                {
                    float d = Math.Abs(liveIn[i] - offIn[i]);
                    if (d > maxDiff) maxDiff = d;
                }
            }
            try { File.Delete(tmpRec); } catch { }
            chk("[13] RecBin TREC v1 round-trip & ValNetFeat online-vs-offline parity",
                okHdr && maxDiff < 1e-3f,
                string.Format("okHdr={0} maxAbsDiff={1:F6}", okHdr, maxDiff));

            nEnemies = savedNe; nSoftEnemies = savedNse; nLzRaw = savedLz; lexiH = savedH;
        }

        // ---- 14) ReachGrid online H=60 forward viability basin unit tests ----
        {
            bool savedRgOn = rgEnabled;
            float savedRgW = rgW, savedRgPad = rgPad, savedRgWall = rgWallScale, savedRgAlt = rgAltScale;
            bool savedNoFire = noFire;
            int savedNb = nBullets, savedNe = nEnemies, savedLz = nLzRaw;
            float savedMult = pv3MoveMult;

            rgEnabled = true; rgW = 1.0f; rgPad = 3.2f; rgWallScale = -1f; rgAltScale = -1f;
            pv3MoveMult = 1.0f; nBullets = 0; nEnemies = 0; nLzRaw = 0;

            // [14a] Empty field: center (192,224) has larger 30f/60f basin than corner (12,428)
            ReachGridBuild(26, 0, 0);
            float cb30, cb60, kb30, kb60; bool cDead, kDead; int cStep, kStep;
            ReachGridQuery(192f, 224f, 4f, out cb30, out cb60, out cDead, out cStep);
            ReachGridQuery(12f, 428f, 4f, out kb30, out kb60, out kDead, out kStep);
            chk("[14a] ReachGrid empty-field center basin exceeds corner basin",
                !cDead && !kDead && cb30 > kb30 + 0.25f && cb60 > kb60 + 0.05f,
                string.Format("center=({0:F3},{1:F3}) corner=({2:F3},{3:F3})", cb30, cb60, kb30, kb60));

            // [14b] Closing bullet wall trapping bottom-right corner at k=40..70 -> dead60=true on trapped side, open on left
            int bi = 0;
            // Solid vertical sealing wall at x=280 moving right + horizontal lid at y=340 moving down
            for (int y = 320; y <= 440; y += 10)
            {
                bullets[bi].x = 220f; bullets[bi].y = y; bullets[bi].vx = 2.0f; bullets[bi].vy = 0f;
                bullets[bi].hw = 6f; bullets[bi].hh = 6f; bullets[bi].sp = 0; bullets[bi].vmul = 1f; bullets[bi].ex = 0; bullets[bi].cid = -1;
                bi++;
            }
            for (int x = 280; x <= 380; x += 10)
            {
                bullets[bi].x = x; bullets[bi].y = 260f; bullets[bi].vx = 0f; bullets[bi].vy = 2.5f;
                bullets[bi].hw = 6f; bullets[bi].hh = 6f; bullets[bi].sp = 0; bullets[bi].vmul = 1f; bullets[bi].ex = 0; bullets[bi].cid = -1;
                bi++;
            }
            nBullets = bi;
            ReachGridBuild(26, nBullets, 0);
            float tb30, tb60, ob30, ob60; bool tDead, oDead; int tStep, oStep;
            ReachGridQuery(364f, 420f, 4f, out tb30, out tb60, out tDead, out tStep);
            ReachGridQuery(100f, 300f, 4f, out ob30, out ob60, out oDead, out oStep);
            float scTrap = ReachGridQueryTerminal(364f, 420f, 4f);
            float scOpen = ReachGridQueryTerminal(100f, 300f, 4f);
            chk("[14b] ReachGrid detects closing corner trap vs open left ocean",
                tDead && !oDead && ob60 > 0.80f && scOpen > scTrap + 220f,
                string.Format("trapDead={0}(step={1}) scTrap={2:F1} openB60={3:F3} scOpen={4:F1}", tDead, tStep, scTrap, ob60, scOpen));

            // [14c] Laser non-destructive stepping into ReachGrid blocks cells at k=50 without corrupting lzPrepK
            nBullets = 0; nEnemies = 0;
            nLzRaw = 1;
            lzRaw[0] = new LexLzRaw
            {
                inUse = true, state = 1, flags = 1, timer = 0,
                startTime = 0, duration = 200, endTime = 20, hitboxStartTime = 0, hitboxEndTime = 20,
                posx = 192f, posy = 20f, angle = (float)(Math.PI * 0.5), angVel = 0f,
                vx = 0f, vy = 0f, vOmega = 0f,
                startOffset = 0f, endOffset = 420f, startLength = 420f, width = 32f, speed = 0f
            };
            lzPrepK = 123; // sentinel to verify non-destruction
            ReachGridBuild(26, 0, 0);
            // Verify center column x=192 (cell 24) is blocked at step ti=15 (k=56) while x=100 (cell 12) is open
            ulong rowMid = rgFree[15 * RG_H + 28];
            bool lzBlockedMid = (rowMid & (1UL << 24)) == 0UL;
            bool lzFreeLeft = (rowMid & (1UL << 12)) != 0UL;
            chk("[14c] ReachGrid rasterizes future laser box non-destructively",
                lzBlockedMid && lzFreeLeft && lzPrepK == 123,
                string.Format("blockedMid={0} freeLeft={1} lzPrepK={2}", lzBlockedMid, lzFreeLeft, lzPrepK));

            // [14d] Non-boss stage top-edge repulsion stays full 1.0 under --nofire + ReachGrid (prevents S5:stg corner climbs)
            nBullets = 0; nEnemies = 0; nLzRaw = 0; noFire = true;
            ReachGridBuild(26, 0, 0);
            Pv3Prep(192f, 200f, 4f, 0, 0, 26, 128f, 3f, false);
            int vcHi, vcMid; float scHi, scMid;
            Pv3FinalEval(192f, 60f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         -1e9f, false, 192f, 360f, 128f, 3f, false, false, false, 0f, 0, out vcHi, out scHi);
            Pv3FinalEval(192f, 300f, 26, 0f, 48f, 0, false, 0, 26, 4f, 2.828f, 0, false,
                         -1e9f, false, 192f, 360f, 128f, 3f, false, false, false, 0f, 0, out vcMid, out scMid);
            chk("[14d] Non-boss top-screen barrier stays active under noFire+ReachGrid",
                scMid > scHi + 100f,
                string.Format("sc@y60={0:F1} sc@y300={1:F1}", scHi, scMid));

            // [14e] Latency micro-benchmark: 600 live bullets + 12 queries < 1.5 ms
            nBullets = 600;
            for (int i = 0; i < nBullets; i++)
            {
                bullets[i].x = (i * 37) % 380;
                bullets[i].y = (i * 53) % 440;
                bullets[i].vx = ((i % 7) - 3) * 0.7f;
                bullets[i].vy = 1.2f + (i % 5) * 0.4f;
                bullets[i].hw = 4f; bullets[i].hh = 4f; bullets[i].sp = 0; bullets[i].vmul = 1f; bullets[i].ex = 0; bullets[i].cid = -1;
            }
            for (int w = 0; w < 5; w++) ReachGridBuild(26, nBullets, 0);
            System.Diagnostics.Stopwatch swRg = System.Diagnostics.Stopwatch.StartNew();
            const int RG_IT = 50;
            for (int it = 0; it < RG_IT; it++)
            {
                ReachGridBuild(26, nBullets, 0);
                for (int q = 0; q < 12; q++) ReachGridQueryTerminal(40f + q * 28f, 320f, 4f);
            }
            swRg.Stop();
            double rgMs = swRg.Elapsed.TotalMilliseconds / RG_IT;
            chk("[14e] ReachGrid 600-bullet build + 12 terminal queries latency < 1.5 ms",
                rgMs < 1.5,
                string.Format("msPerCall={0:F3}", rgMs));

            // Restore state
            ReachGridReset();
            rgEnabled = savedRgOn; rgW = savedRgW; rgPad = savedRgPad; rgWallScale = savedRgWall; rgAltScale = savedRgAlt;
            noFire = savedNoFire; nBullets = savedNb; nEnemies = savedNe; nLzRaw = savedLz; pv3MoveMult = savedMult;
        }

        Console.WriteLine("PHYSICSTEST PASS=" + pass + " FAIL=" + fail);
        if (fail > 0) Environment.Exit(1);
    }
}
