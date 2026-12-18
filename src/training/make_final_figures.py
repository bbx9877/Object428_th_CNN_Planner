import os
import numpy as np
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
from matplotlib.patches import FancyBboxPatch

plt.rcParams["font.sans-serif"] = ["Microsoft YaHei", "SimHei", "DejaVu Sans"]
plt.rcParams["axes.unicode_minus"] = False

OUT_DIR = r"G:\py_ai\figures\final"
os.makedirs(OUT_DIR, exist_ok=True)


def make_fig1_ablation():
    labels = [
        "Pure NN BC\n(22.8k CNN,\nNo Shield)",
        "Symbolic H=26\n+ Hand-Crafted\nPotential",
        "Pure Symbolic\nH=26 Baseline\n(BotItems87)",
        "Symbolic H=26\n+ Online H=60\nReachGrid",
        "Zero-Shot\nLeave-Stg6-Out\nValNet_NoStg6",
        "Phase A:\nH=26 +\nValNet v2",
        "Phase B:\nDual Engine\n(RG + ValNet v2)",
    ]
    lnnnn = [0.0, 30.0, 45.0, 55.0, 65.0, 70.0, 90.0]
    counts = ["0/20", "6/20", "9/20", "11/20", "13/20", "14/20", "18/20"]
    colors = ["#8c8c8c", "#d95f02", "#7570b3", "#386cb0", "#1b9e77", "#2b8cbe", "#08519c"]

    # Right panel: Total Bombs + S6:sp99 bombs (excluding Pure NN which died out in Stage 1)
    b_labels = labels[1:]
    tot_bombs = [28, 19, 13, 9, 8, 2]
    sp99_bombs = [10, 11, 8, 7, 3, 2]

    fig, (ax1, ax2) = plt.subplots(1, 2, figsize=(14.5, 5.4), dpi=180, gridspec_kw={"width_ratios": [1.22, 1.0]})

    x = np.arange(len(labels))
    bars = ax1.bar(x, lnnnn, color=colors, width=0.64, edgecolor="#222222", linewidth=0.8)
    for rect, pct, cnt in zip(bars, lnnnn, counts):
        y = rect.get_height()
        ax1.text(rect.get_x() + rect.get_width() / 2, y + 1.8, f"{pct:.0f}%\n({cnt})",
                 ha="center", va="bottom", fontsize=9.2, fontweight="bold", color="#111111")
    ax1.set_ylim(0, 108)
    ax1.set_xticks(x)
    ax1.set_xticklabels(labels, fontsize=8.3)
    ax1.set_ylabel("LNNNN Pass Rate (%)", fontsize=11, fontweight="bold")
    ax1.set_title("(a) Matched 20-Seed Ablation Ladder (31001–31020, 4.0M Frames)", fontsize=11.5, fontweight="bold", pad=10)
    ax1.grid(axis="y", linestyle="--", alpha=0.35)
    ax1.spines["top"].set_visible(False)
    ax1.spines["right"].set_visible(False)

    xb = np.arange(len(b_labels))
    w = 0.36
    b1 = ax2.bar(xb - w / 2, tot_bombs, width=w, color="#e34a33", edgecolor="#222222", linewidth=0.8, label="Total Bombs (All 6 Stages)")
    b2 = ax2.bar(xb + w / 2, sp99_bombs, width=w, color="#fdbb84", edgecolor="#222222", linewidth=0.8, label="Stage 6 S6:sp99 Bombs")
    for r in b1:
        ax2.text(r.get_x() + r.get_width() / 2, r.get_height() + 0.5, f"{int(r.get_height())}",
                 ha="center", va="bottom", fontsize=9.2, fontweight="bold", color="#990000")
    for r in b2:
        ax2.text(r.get_x() + r.get_width() / 2, r.get_height() + 0.5, f"{int(r.get_height())}",
                 ha="center", va="bottom", fontsize=8.8, fontweight="bold", color="#7f4f00")
    ax2.set_ylim(0, 33)
    ax2.set_xticks(xb)
    ax2.set_xticklabels(b_labels, fontsize=8.1)
    ax2.set_ylabel("Emergency Bombs across 20 Runs", fontsize=11, fontweight="bold")
    ax2.set_title("(b) Bomb Collapse & S6:sp99 Reduction (-89.5% vs Baseline)", fontsize=11.5, fontweight="bold", pad=10)
    ax2.grid(axis="y", linestyle="--", alpha=0.35)
    ax2.legend(loc="upper right", fontsize=9, frameon=True)
    ax2.spines["top"].set_visible(False)
    ax2.spines["right"].set_visible(False)

    plt.tight_layout()
    out = os.path.join(OUT_DIR, "fig1_ablation_ladder.png")
    plt.savefig(out)
    plt.close(fig)
    print("Wrote", out)


def make_fig2_matched_vs_blind():
    groups = ["Pure Symbolic\nH=26 (v87)", "Phase A:\nValNet v2 (v89)", "Phase B:\nDual Engine (v90)"]
    x = np.arange(len(groups))
    w = 0.34

    matched_rate = [45.0, 70.0, 90.0]
    blind_rate = [40.0, 80.0, 90.0]
    matched_ics = [2358, 838, 573]
    blind_ics = [2496, 742, 627]
    matched_res = [356, 226, 42]
    blind_res = [364, 124, 40]

    fig, axes = plt.subplots(1, 3, figsize=(15.0, 4.8), dpi=180)

    # Panel A: Pass Rate
    r1 = axes[0].bar(x - w / 2, matched_rate, w, color="#4292c6", edgecolor="#222", label="Matched Set (31001–31020)")
    r2 = axes[0].bar(x + w / 2, blind_rate, w, color="#08519c", edgecolor="#222", label="Untouched Blind (32001–32020)")
    for r in list(r1) + list(r2):
        axes[0].text(r.get_x() + r.get_width() / 2, r.get_height() + 1.8, f"{r.get_height():.0f}%",
                     ha="center", va="bottom", fontsize=9.5, fontweight="bold")
    axes[0].set_ylim(0, 108)
    axes[0].set_xticks(x); axes[0].set_xticklabels(groups, fontsize=9)
    axes[0].set_ylabel("LNNNN Pass Rate (%)", fontsize=10.5, fontweight="bold")
    axes[0].set_title("(a) Matched vs Blind Pass Rate\n(Zero Overfitting: 90% vs 90%)", fontsize=10.8, fontweight="bold")
    axes[0].grid(axis="y", linestyle="--", alpha=0.35)
    axes[0].legend(loc="upper left", fontsize=8.5)

    # Panel B: ICS Demotions
    r1 = axes[1].bar(x - w / 2, matched_ics, w, color="#fc8d59", edgecolor="#222", label="Matched (N=20)")
    r2 = axes[1].bar(x + w / 2, blind_ics, w, color="#d7301f", edgecolor="#222", label="Blind (N=20)")
    for r in list(r1) + list(r2):
        axes[1].text(r.get_x() + r.get_width() / 2, r.get_height() + 45, f"{int(r.get_height()):,}",
                     ha="center", va="bottom", fontsize=8.8, fontweight="bold")
    axes[1].set_ylim(0, 2900)
    axes[1].set_xticks(x); axes[1].set_xticklabels(groups, fontsize=9)
    axes[1].set_ylabel("Total ICS Demotions (4.0M Frames)", fontsize=10.5, fontweight="bold")
    axes[1].set_title("(b) Inevitable-Collision Crisis Rate\n(-75.3% Avg Reduction)", fontsize=10.8, fontweight="bold")
    axes[1].grid(axis="y", linestyle="--", alpha=0.35)
    axes[1].legend(loc="upper right", fontsize=8.5)

    # Panel C: Emergency Rescue Activations
    r1 = axes[2].bar(x - w / 2, matched_res, w, color="#74c476", edgecolor="#222", label="Matched (N=20)")
    r2 = axes[2].bar(x + w / 2, blind_res, w, color="#238b45", edgecolor="#222", label="Blind (N=20)")
    for r in list(r1) + list(r2):
        axes[2].text(r.get_x() + r.get_width() / 2, r.get_height() + 8, f"{int(r.get_height())}",
                     ha="center", va="bottom", fontsize=9.2, fontweight="bold")
    axes[2].set_ylim(0, 425)
    axes[2].set_xticks(x); axes[2].set_xticklabels(groups, fontsize=9)
    axes[2].set_ylabel("Total Micro-Dodge Rescues (4.0M Frames)", fontsize=10.5, fontweight="bold")
    axes[2].set_title("(c) Emergency Micro-Dodge Rescues\n(-88.6% Avg Reduction)", fontsize=10.8, fontweight="bold")
    axes[2].grid(axis="y", linestyle="--", alpha=0.35)
    axes[2].legend(loc="upper right", fontsize=8.5)

    for ax in axes:
        ax.spines["top"].set_visible(False)
        ax.spines["right"].set_visible(False)

    plt.tight_layout()
    out = os.path.join(OUT_DIR, "fig2_matched_vs_blind.png")
    plt.savefig(out)
    plt.close(fig)
    print("Wrote", out)


def make_fig3_architecture():
    fig, ax = plt.subplots(figsize=(14.0, 7.2), dpi=180)
    ax.set_xlim(0, 100)
    ax.set_ylim(0, 62)
    ax.axis("off")

    def box(x, y, w, h, title, body, fc, ec="#1f2937", title_c="#111827", body_off=4.8):
        p = FancyBboxPatch((x, y), w, h, boxstyle="round,pad=0.5,rounding_size=1.1",
                           facecolor=fc, edgecolor=ec, linewidth=1.5)
        ax.add_patch(p)
        ax.text(x + w / 2, y + h - 1.5, title, ha="center", va="top",
                fontsize=9.8, fontweight="bold", color=title_c)
        ax.text(x + w / 2, y + h - body_off, body, ha="center", va="top",
                fontsize=8.2, color="#1f2937", linespacing=1.32)

    def arrow(x1, y1, x2, y2, lbl="", lx=None, ly=None, col="#374151", ls="-"):
        ax.annotate("", xy=(x2, y2), xytext=(x1, y1),
                    arrowprops=dict(arrowstyle="->,head_width=0.32,head_length=0.50", lw=1.6, color=col, linestyle=ls))
        if lbl:
            ax.text(lx if lx is not None else (x1 + x2) / 2,
                    ly if ly is not None else (y1 + y2) / 2 + 1.1,
                    lbl, ha="center", va="center", fontsize=7.8, color=col, fontweight="bold")

    ax.text(50, 60.2, "Dual-Engine Neuro-Symbolic Real-Time STG Planning Architecture (BotItems90)",
            ha="center", va="center", fontsize=13.0, fontweight="bold", color="#0f172a")

    # Top feedback track (y = 55.2) — clean, zero overlap with any box
    ax.plot([89, 89, 11.5, 11.5], [47.5, 55.2, 55.2, 50.6], color="#6d28d9", lw=1.7, ls="--")
    ax.annotate("", xy=(11.5, 48.2), xytext=(11.5, 51.0),
                arrowprops=dict(arrowstyle="->,head_width=0.35,head_length=0.55", lw=1.7, color="#6d28d9"))
    ax.text(50.2, 56.5, "Selected Optimal Action (9-Dir / Focus)  ->  Next Frame  (Total Decision: ~1.45 ms / 16.67 ms 60 Hz Budget)",
            ha="center", va="center", fontsize=8.4, color="#5b21b6", fontweight="bold")

    # Left: Game Environment
    box(2, 18, 19, 29.5, "Game Environment",
        "Live Zero-Intrusion 60 FPS\n(ReadProcessMemory +\nSendInput, Pristine th07.exe)\n\nOR 4-Core Lock-Seed\nOffline Sandbox\n(2,000–3,600 FPS)\n\nBullets / Enemies / Lasers",
        "#f1f5f9", "#475569", body_off=5.0)

    # Col 2 Top: Exact Physics Predictors
    box(26, 37.5, 22, 12.5, "Exact Physics Predictors",
        "Curve2 (C2SimPath, k <= 112)\nLaser2 (2nd-Order vOmega)\nEnmSimPath + Trail History\n0 Stage / Spell Hardcoding",
        "#e0f2fe", "#0369a1", "#0c4a6e", body_off=4.2)

    # Col 2 Mid: ReachGrid H=60
    box(26, 22.5, 22, 11.5, "Layer 2a: ReachGrid (H=60)",
        "0-Param 48x56 64-bit Bitboard\n30x Swept 2-Frame Steps\nExact Forward Basin Volume\n(~0.13 ms/frame amortized)",
        "#dcfce7", "#15803d", "#14532d", body_off=4.0)

    # Col 2 Bot: ValNet v2 H=90
    box(26, 13.0, 22, 6.8, "Layer 2b: ValNet v2 (H=90)",
        "12-Ch 28x24 Tensor -> MobileUNetV1 (15.9k, 58.5 KB)\nForward Viability Basin Map (~0.60 ms/f amortized)",
        "#fef3c7", "#b45309", "#78350f", body_off=3.4)

    # Col 3 Top: Symbolic Shield
    box(53, 35.5, 21, 14.5, "Layer 1: Symbolic Shield\n(PlannerV3, H=26)",
        "10-Branch Beam Search\nExact Continuous Collision\n2-Speed ICS Viability\nRHEA Shift + 1f Rescue\n(~0.72 ms / frame)",
        "#dbeafe", "#1d4ed8", "#1e3a8a", body_off=5.5)

    # Col 4 Right: Lexicographic Fusion
    box(79, 18.0, 19, 29.0, "Lexicographic\nDecision Fusion",
        "Tier 1: max surv (H=26)\nTier 2: non-ICS (viab > 0)\nTier 3: Combined Value\n\n  + Wall/Corner (1.10)\n  + Anti-Spawn Barrier\n  + ValNet v2 (w=1.00)\n  + ReachGrid (w=0.50)\n\nStrict Safety Priority",
        "#ede9fe", "#6d28d9", "#4c1d95", body_off=6.0)

    # Bottom Full-Width: Offline Self-Supervised Hindsight Pipeline
    box(2, 1.2, 96, 8.6, "Offline Self-Supervised Hindsight Training Pipeline (PyTorch CUDA, RTX 3050 GPU)",
        "28 Train Seeds (40005–40032, 126k Frames)  ->  Multi-Thread C# Forward Viability Basin Labeler (84.7M Spatial Targets, 167 s)\n"
        "PyTorch MobileUNetV1 + 50% Mirror Symmetry Aug  ->  Fused Conv+BN Binary (58.5 KB, PyTorch vs C# maxAbsDiff = 2.41e-6)\n"
        "Strict Zero-Leakage Seed Isolation:  Val 40001–40004 (4/4)  |  Matched 31001–31020 (18/20)  |  Untouched Blind 32001–32020 (18/20)",
        "#fdf2f8", "#be185d", "#831843", body_off=3.5)

    # Arrows: Env -> Physics, ReachGrid, ValNet
    arrow(21.6, 42.5, 25.4, 43.5)
    arrow(21.6, 30.0, 25.4, 28.5)
    arrow(21.6, 21.0, 25.4, 16.5)

    # Physics -> Symbolic Shield & Physics -> ReachGrid
    arrow(48.6, 43.5, 52.4, 43.5)
    arrow(37.0, 36.9, 37.0, 34.6)

    # Symbolic Shield -> Fusion
    arrow(74.6, 42.5, 78.4, 41.0)

    # ReachGrid -> Fusion
    arrow(48.6, 28.2, 78.4, 28.2, "rgBasin30/60 + dead60 (exact 8px)", 63.5, 29.6, "#15803d")

    # ValNet -> Fusion & ValNet -> Symbolic Shield (Step 1/2 mid-beam)
    arrow(48.6, 16.5, 78.4, 21.5, "V_basin60/90 (O(1) bilinear)", 64.0, 17.6, "#b45309")
    arrow(48.6, 18.8, 57.5, 34.9, "Mid-beam\nhint", 56.8, 24.8, "#b45309", "--")

    # Offline Pipeline -> ValNet weights
    arrow(37.0, 10.3, 37.0, 12.4, "58.5 KB weights", 45.2, 11.2, "#be185d", "--")

    plt.tight_layout()
    out = os.path.join(OUT_DIR, "fig3_system_architecture.png")
    plt.savefig(out)
    plt.close(fig)
    print("Wrote", out)


if __name__ == "__main__":
    make_fig1_ablation()
    make_fig2_matched_vs_blind()
    make_fig3_architecture()
    print("ALL FINAL FIGURES GENERATED SUCCESSFULLY.")
