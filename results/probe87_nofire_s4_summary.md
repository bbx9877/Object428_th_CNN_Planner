# Parallel Sandbox Sweep Report: probe87_nofire_s4

- Bot: `BotItems87.exe` | Workers: 4 (Masks: `0x3,0xC,0x30,0xC0`) | Seeds: 4
- Config: Lag=0, Pv3Fast=1, PinMult=0, PresentEvery=600, CurveStat=0, Salog=0
- ExtraArgs: `--nofire`
- **Aggregate**: LNN=**2/4 (50.0%)** | 0-Death 1CC=4/4 | Clear=4/4 | Bombs=**2** (db1=1, db0=1)
- **Scoring**: MeanScore=**23,765,760** | Median=24,031,887 | Min=23,272,520 | Max=24,458,882 | MeanGraze=**5,214** (Median=5,223)
- **Throughput**: Wall=**436.5s** | TotalFrames=801,321 | AggregateEffectiveFPS=**1,836** | MeanWorkerFPS=519
- **Hotspots**: S6:sp99:db0x1, S4:sp67:db1x1

| Seed | Result | Stg | Deaths | Lives | Bombs(db1/db0) | Score | Graze | Collect | FPS | Wall(s) | PV3(ms) | Calc(ms) | Read(ms) | Rescue | Hotspots |
|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 30001 | 0-death 1CC | 6 | 0 | 3 | 1(0/1) | 23,299,750 | 5,207 | 4.4% | 464 | 432.5 | 1.518 | 0.326 | 0.251 | 3 | S6:sp99:db0 |
| 30002 | LNN | 6 | 0 | 3 | 0(0/0) | 24,458,882 | 5,223 | 4.0% | 555 | 361.4 | 1.357 | 0.237 | 0.238 | 18 | - |
| 30003 | LNN | 6 | 0 | 3 | 0(0/0) | 24,031,887 | 5,387 | 4.3% | 515 | 389.6 | 1.423 | 0.280 | 0.235 | 4 | - |
| 30004 | 0-death 1CC | 6 | 0 | 3 | 1(1/0) | 23,272,520 | 5,037 | 4.1% | 543 | 369 | 1.398 | 0.241 | 0.235 | 5 | S4:sp67:db1 |
