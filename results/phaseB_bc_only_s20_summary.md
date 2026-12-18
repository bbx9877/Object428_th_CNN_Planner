# Parallel Sandbox Sweep Report: phaseB_bc_only_s20

- Bot: `BotItems90.exe` | Workers: 4 (Masks: `0x3,0xC,0x30,0xC0`) | Seeds: 20
- Config: Lag=0, Pv3Fast=1, PinMult=0, PresentEvery=600, CurveStat=0, Salog=0
- ExtraArgs: `--plannerv3 --lexcurve2 --nofocus --nofire --nobomb --bconly G:\py_ai\models\bcnet_v1.bin`
- **Aggregate**: LNN=**0/20 (0.0%)** | 0-Death 1CC=0/20 | Clear=0/20 | Bombs=**0** (db1=0, db0=0)
- **Scoring**: MeanScore=**24,326** | Median=26,261 | Min=5,202 | Max=37,075 | MeanGraze=**104** (Median=112)
- **Throughput**: Wall=**92.3s** | TotalFrames=107,579 | AggregateEffectiveFPS=**1,165** | MeanWorkerFPS=825
- **Hotspots**: S1:DEATH@2376x2, S1:DEATH@2365x1, S1:DEATH@6417x1, S1:DEATH@2080x1, S1:DEATH@4876x1, S1:DEATH@2077x1, S1:DEATH@5965x1, S1:DEATH@2106x1, S1:DEATH@2091x1, S1:DEATH@7433x1, S1:DEATH@6141x1, S1:DEATH@2129x1, S1:DEATH@2143x1, S1:DEATH@5812x1, S1:DEATH@5159x1, S1:DEATH@4814x1, S1:DEATH@6512x1, S1:DEATH@3584x1, S1:DEATH@5261x1, S1:DEATH@6155x1, S1:DEATH@7078x1, S1:DEATH@4822x1, S1:DEATH@7429x1, S1:DEATH@5975x1, S1:DEATH@4810x1, S1:DEATH@2072x1, S1:DEATH@6389x1, S1:DEATH@1984x1, S1:DEATH@7079x1, S1:DEATH@5531x1, S1:DEATH@2165x1, S1:DEATH@2014x1, S1:DEATH@1912x1, S1:DEATH@5174x1, S1:DEATH@5206x1, S1:DEATH@4823x1, S1:DEATH@4951x1, S1:DEATH@4829x1, S1:DEATH@2378x1

| Seed | Result | Stg | Deaths | Lives | Bombs(db1/db0) | Score | Graze | Collect | FPS | Wall(s) | PV3(ms) | Calc(ms) | Read(ms) | Rescue | Hotspots |
|---|---|---|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 31001 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 26,202 | 111 | 4.8% | 851 | 12.1 | ? | 0.105 | 0.052 | ? | S1:DEATH@4822, S1:DEATH@5531 |
| 31002 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 19,562 | 78 | 5.6% | 898 | 8.6 | ? | 0.091 | 0.049 | ? | S1:DEATH@2129, S1:DEATH@4823 |
| 31003 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 19,611 | 79 | 5.6% | 852 | 13.4 | ? | 0.097 | 0.053 | ? | S1:DEATH@2072, S1:DEATH@4876 |
| 31004 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 30,170 | 131 | 4.4% | 874 | 9.1 | ? | 0.098 | 0.039 | ? | S1:DEATH@4829, S1:DEATH@6155 |
| 31005 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 28,600 | 123 | 4.4% | 692 | 13.1 | ? | 0.141 | 0.045 | ? | S1:DEATH@5174, S1:DEATH@5965 |
| 31006 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 31,106 | 136 | 3.7% | 876 | 8.9 | ? | 0.099 | 0.033 | ? | S1:DEATH@5206, S1:DEATH@7433 |
| 31007 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 32,169 | 141 | 4.0% | 852 | 13.1 | ? | 0.107 | 0.041 | ? | S1:DEATH@2365, S1:DEATH@6389 |
| 31008 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 13,962 | 50 | 5.4% | 884 | 9 | ? | 0.090 | 0.047 | ? | S1:DEATH@2014, S1:DEATH@4951 |
| 31009 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 35,044 | 156 | 3.9% | 682 | 12.7 | ? | 0.150 | 0.039 | ? | S1:DEATH@6512, S1:DEATH@7078 |
| 31010 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 36,569 | 163 | 3.8% | 850 | 13.3 | ? | 0.104 | 0.035 | ? | S1:DEATH@5812, S1:DEATH@7429 |
| 31011 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 30,412 | 133 | 4.6% | 831 | 9.3 | ? | 0.105 | 0.044 | ? | S1:DEATH@2080, S1:DEATH@5975 |
| 31012 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 19,810 | 80 | 5.8% | 850 | 14 | ? | 0.090 | 0.051 | ? | S1:DEATH@2106, S1:DEATH@4810 |
| 31013 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 37,075 | 166 | 3.8% | 644 | 17.8 | ? | 0.162 | 0.048 | ? | S1:DEATH@6417, S1:DEATH@7079 |
| 31014 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 5,601 | 28 | 11.0% | 878 | 4.4 | ? | 0.090 | 0.004 | ? | S1:DEATH@1984, S1:DEATH@2376 |
| 31015 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 5,202 | 26 | 10.9% | 887 | 9.3 | ? | 0.086 | 0.004 | ? | S1:DEATH@1912, S1:DEATH@2378 |
| 31016 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 27,694 | 118 | 4.9% | 835 | 13.6 | ? | 0.100 | 0.046 | ? | S1:DEATH@2165, S1:DEATH@5261 |
| 31017 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 26,261 | 112 | 4.5% | 817 | 9.2 | ? | 0.107 | 0.041 | ? | S1:DEATH@2077, S1:DEATH@6141 |
| 31018 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 20,568 | 83 | 6.9% | 622 | 8.7 | ? | 0.155 | 0.042 | ? | S1:DEATH@2376, S1:DEATH@3584 |
| 31019 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 23,463 | 97 | 5.0% | 877 | 6.1 | ? | 0.090 | 0.047 | ? | S1:DEATH@2143, S1:DEATH@5159 |
| 31020 | FAIL(S1) | 1 | 2 | 0 | 0(0/0) | 17,441 | 68 | 5.7% | 950 | 5.6 | ? | 0.078 | 0.045 | ? | S1:DEATH@2091, S1:DEATH@4814 |
