# Parallel Sandbox Sweep Report: val90_dual_w11_s4

- Bot: `BotItems90.exe` | Workers: 4 (Masks: `0x3,0xC,0x30,0xC0`) | Seeds: 4
- Config: Lag=0, Pv3Fast=1, PinMult=0, PresentEvery=600, CurveStat=0, Salog=0
- ExtraArgs: `--plannerv3 --lexcurve2 --nofocus --nofire --reachgrid --rgstride 2 --rgw 0.50 --rgpad 1.5 --valnet G:\py_ai\models\valnet_v2_basin.bin --valnetstride 2 --valnetw 1.0 --valnetwall 1.10 --valnetalt 0.60`
- **Aggregate**: LNN=**4/4 (100.0%)** | 0-Death 1CC=4/4 | Clear=4/4 | Bombs=**0** (db1=0, db0=0)
- **Scoring**: MeanScore=**28,626,757** | Median=27,985,745 | Min=27,748,289 | Max=30,910,670 | MeanGraze=**4,223** (Median=4,244)
- **Throughput**: Wall=**393.2s** | TotalFrames=801,299 | AggregateEffectiveFPS=**2,038** | MeanWorkerFPS=537
- **Hotspots**: NONE

| Seed | Result | Stg | Deaths | Lives | Bombs(db1/db0) | Score | Graze | Collect | FPS | Wall(s) | PV3(ms) | Calc(ms) | Read(ms) | Rescue | Hotspots |
|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 40001 | LNN | 6 | 0 | 4 | 0(0/0) | 27,862,323 | 4,244 | 3.3% | 516 | 389 | 0.735 | 0.201 | 0.326 | 1 | - |
| 40002 | LNN | 6 | 0 | 4 | 0(0/0) | 27,985,745 | 4,339 | 3.3% | 540 | 371.5 | 0.710 | 0.186 | 0.315 | 0 | - |
| 40003 | LNN | 6 | 0 | 4 | 0(0/0) | 27,748,289 | 4,066 | 3.3% | 544 | 368.7 | 0.700 | 0.184 | 0.314 | 0 | - |
| 40004 | LNN | 6 | 0 | 5 | 0(0/0) | 30,910,670 | 4,244 | 3.3% | 548 | 366.1 | 0.697 | 0.176 | 0.314 | 2 | - |
