import argparse
import os
import struct
import time
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.utils.data import Dataset, DataLoader
from sklearn.metrics import roc_auc_score
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt


C_IN = 12
C_OUT = 3
GRID_H = 28
GRID_W = 24
AREA = GRID_H * GRID_W
IN_LEN = C_IN * AREA
OUT_LEN = C_OUT * AREA
META_DTYPE = np.dtype([
    ("seed", "<i4"), ("stage", "<i4"), ("fs", "<i4"),
    ("px", "<f4"), ("py", "<f4"),
    ("spellIdx", "<i2"), ("flags", "<u2"),
    ("bestDir", "u1"), ("pv3Surv", "u1"), ("pv3Viab", "u1"), ("isCrisis", "u1"),
    ("crisisDist", "<i2"), ("minFutS1000", "<i2"),
])


def dequantize_x_batch(x_u8: torch.Tensor, scale: torch.Tensor, bias: torch.Tensor) -> torch.Tensor:
    return x_u8.float() * scale + bias


def make_dequant_params(device):
    scale = torch.tensor(
        [1/255, 1/255, 1/255, 1/255, 1/127.5, 1/127.5,
         1/255, 1/255, 1/255, 1/127.5, 1/127.5, 1/255],
        dtype=torch.float32, device=device
    ).view(1, C_IN, 1, 1)
    bias = torch.tensor(
        [0, 0, 0, 0, -1, -1, 0, 0, 0, -1, -1, 0],
        dtype=torch.float32, device=device
    ).view(1, C_IN, 1, 1)
    return scale, bias


class MemDataset:
    """Fast in-RAM / memmap dataset with vectorized batch slicing (no Windows spawn overhead)."""
    def __init__(self, prefix: str, load_ram: bool = True, exclude_stages=None, only_stages=None):
        x_mm = np.memmap(prefix + "_X.u8", dtype=np.uint8, mode="r")
        n = x_mm.size // IN_LEN
        x_mm = x_mm.reshape(n, C_IN, GRID_H, GRID_W)
        y_mm = np.memmap(prefix + "_Y.u8", dtype=np.uint8, mode="r").reshape(n, C_OUT, GRID_H, GRID_W)
        M = np.fromfile(prefix + "_M.bin", dtype=META_DTYPE)
        assert len(M) == n, f"Meta len {len(M)} != {n}"
        keep = np.ones(n, dtype=bool)
        if exclude_stages:
            keep &= ~np.isin(M["stage"], exclude_stages)
        if only_stages:
            keep &= np.isin(M["stage"], only_stages)
        if not keep.all():
            idx = np.flatnonzero(keep)
            self.M = M[idx]
            self.X = np.array(x_mm[idx], copy=True)
            self.Y = np.array(y_mm[idx], copy=True)
            self.n = len(idx)
        else:
            self.M = M
            self.n = n
            if load_ram and (x_mm.nbytes + y_mm.nbytes) < 3_500_000_000:
                self.X = np.array(x_mm, copy=True)
                self.Y = np.array(y_mm, copy=True)
            else:
                self.X = x_mm
                self.Y = y_mm
        self.is_crisis = self.M["isCrisis"].astype(np.uint8)

    def __len__(self):
        return self.n


class ConvBNReLU(nn.Module):
    def __init__(self, cin, cout, k, pad=0, groups=1):
        super().__init__()
        self.conv = nn.Conv2d(cin, cout, k, padding=pad, groups=groups, bias=True)
        self.bn = nn.BatchNorm2d(cout)

    def forward(self, x):
        return F.relu(self.bn(self.conv(x)), inplace=True)

    def fused_weights(self):
        w = self.conv.weight.detach().float()
        b = self.conv.bias.detach().float()
        mean = self.bn.running_mean.detach().float()
        var = self.bn.running_var.detach().float()
        gamma = self.bn.weight.detach().float()
        beta = self.bn.bias.detach().float()
        inv_std = gamma / torch.sqrt(var + self.bn.eps)
        w_fused = w * inv_std.view(-1, 1, 1, 1)
        b_fused = (b - mean) * inv_std + beta
        return w_fused.cpu().numpy(), b_fused.cpu().numpy()


class MobileUNetV1(nn.Module):
    """
    Lightweight 2D Spatial-Temporal Value Map CNN (~15K params, ~1.7M MACs, <0.2ms in C#).
    Input:  [B, 12, 28, 24] universal STG spatial-temporal fields
    Output: [B,  3, 28, 24] logits for (S_now60, S_fut60, A_fut60)
    """
    def __init__(self, c0=16, c1=32, c2=48, d1=24, d0=16):
        super().__init__()
        self.dims = (c0, c1, c2, d1, d0)
        # Encoder level 0: 28x24
        self.enc0_pw = ConvBNReLU(C_IN, c0, 1)
        self.enc0_dw = ConvBNReLU(c0, c0, 3, pad=1, groups=c0)

        # Encoder level 1: 14x12
        self.enc1_pw1 = ConvBNReLU(c0, c1, 1)
        self.enc1_dw = ConvBNReLU(c1, c1, 3, pad=1, groups=c1)
        self.enc1_pw2 = ConvBNReLU(c1, c1, 1)

        # Encoder level 2 (bottleneck): 7x6 + global SE context
        self.enc2_pw1 = ConvBNReLU(c1, c2, 1)
        self.enc2_dw1 = ConvBNReLU(c2, c2, 3, pad=1, groups=c2)
        self.enc2_pw2 = ConvBNReLU(c2, c2, 1)
        self.enc2_dw2 = ConvBNReLU(c2, c2, 3, pad=1, groups=c2)
        self.enc2_pw3 = ConvBNReLU(c2, c2, 1)

        se_mid = max(16, c2 // 2)
        self.se_mid = se_mid
        self.se_fc1 = nn.Linear(c2, se_mid)
        self.se_fc2 = nn.Linear(se_mid, c2)

        # Decoder level 1: 14x12 (c2 + c1 -> d1)
        self.dec1_pw = ConvBNReLU(c2 + c1, d1, 1)
        self.dec1_dw = ConvBNReLU(d1, d1, 3, pad=1, groups=d1)

        # Decoder level 0: 28x24 (d1 + c0 -> d0 -> 3)
        self.dec0_pw = ConvBNReLU(d1 + c0, d0, 1)
        self.dec0_dw = ConvBNReLU(d0, d0, 3, pad=1, groups=d0)
        self.head = nn.Conv2d(d0, C_OUT, 1, bias=True)

    def forward(self, x):
        s0 = self.enc0_dw(self.enc0_pw(x))                        # [B, c0, 28, 24]
        p1 = F.avg_pool2d(s0, 2)                                  # [B, c0, 14, 12]
        s1 = self.enc1_pw2(self.enc1_dw(self.enc1_pw1(p1)))       # [B, c1, 14, 12]
        p2 = F.avg_pool2d(s1, 2)                                  # [B, c1,  7,  6]
        b = self.enc2_pw2(self.enc2_dw1(self.enc2_pw1(p2)))       # [B, c2,  7,  6]
        b = self.enc2_pw3(self.enc2_dw2(b))                       # [B, c2,  7,  6]
        # Global Squeeze-and-Excitation context (100% playfield receptive field)
        gap = b.mean(dim=(2, 3))                                  # [B, c2]
        gate = torch.sigmoid(self.se_fc2(F.relu(self.se_fc1(gap), inplace=True)))
        b = b * gate.unsqueeze(-1).unsqueeze(-1)

        u1 = F.interpolate(b, scale_factor=2, mode="nearest")     # [B, c2, 14, 12]
        u1 = self.dec1_dw(self.dec1_pw(torch.cat([u1, s1], dim=1)))

        u0 = F.interpolate(u1, scale_factor=2, mode="nearest")    # [B, d1, 28, 24]
        u0 = self.dec0_dw(self.dec0_pw(torch.cat([u0, s0], dim=1)))
        return self.head(u0)                                      # [B,  3, 28, 24] logits

    def export_vnet_bin(self, path: str):
        self.eval()
        c0, c1, c2, d1, d0 = self.dims
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        conv_layers = [
            self.enc0_pw, self.enc0_dw,
            self.enc1_pw1, self.enc1_dw, self.enc1_pw2,
            self.enc2_pw1, self.enc2_dw1, self.enc2_pw2, self.enc2_dw2, self.enc2_pw3,
            self.dec1_pw, self.dec1_dw,
            self.dec0_pw, self.dec0_dw,
        ]
        with open(path, "wb") as f:
            f.write(b"VNET")
            f.write(struct.pack("<8i", 1, C_IN, C_OUT, c0, c1, c2, d1, d0))
            f.write(struct.pack("<i", self.se_mid))
            for lyr in conv_layers:
                w, b = lyr.fused_weights()
                f.write(w.astype("<f4").tobytes())
                f.write(b.astype("<f4").tobytes())
            # SE FC1 & FC2
            for fc in (self.se_fc1, self.se_fc2):
                f.write(fc.weight.detach().cpu().numpy().astype("<f4").tobytes())
                f.write(fc.bias.detach().cpu().numpy().astype("<f4").tobytes())
            # Final head (no BN)
            f.write(self.head.weight.detach().cpu().numpy().astype("<f4").tobytes())
            f.write(self.head.bias.detach().cpu().numpy().astype("<f4").tobytes())


def make_play_mask(device):
    m = torch.zeros((1, 1, GRID_H, GRID_W), dtype=torch.float32, device=device)
    m[:, :, 1:27, 1:23] = 1.0  # playable interior rows 1..26, cols 1..22
    return m


def compute_loss(logits, y_true, is_crisis, play_mask, mode="v1"):
    # y_true in [0, 1] float32, shape [B, 3, 28, 24]
    y0 = y_true[:, 0:1]
    y1 = y_true[:, 1:2]
    y2 = y_true[:, 2:3]

    if mode == "basin":
        # Forward Viability Basin targets: y0=V_basin36, y1=V_basin60, y2=V_bottleneck90
        # Upweight shrinking / dying pockets (V_bot90 < 0.60) by 2.5x!
        hard_w = torch.where(y2 < 0.60, 2.5, 1.0)
        sample_w = torch.where(is_crisis > 0, 1.8, 1.0).view(-1, 1, 1, 1)
        w = play_mask * hard_w * sample_w
        w_sum = w.sum().clamp_min(1.0)
        p = torch.sigmoid(logits)
        l0 = (F.smooth_l1_loss(p[:, 0:1], y0, beta=0.04, reduction="none") * w).sum() / w_sum
        l1 = (F.smooth_l1_loss(p[:, 1:2], y1, beta=0.04, reduction="none") * w).sum() / w_sum
        l2 = (F.smooth_l1_loss(p[:, 2:3], y2, beta=0.04, reduction="none") * w).sum() / w_sum
        bce1 = (F.binary_cross_entropy_with_logits(logits[:, 1:2], y1, reduction="none") * w).sum() / w_sum
        bce2 = (F.binary_cross_entropy_with_logits(logits[:, 2:3], y2, reduction="none") * w).sum() / w_sum
        return 1.5 * l0 + 3.0 * l1 + 3.5 * l2 + 0.6 * bce1 + 0.8 * bce2

    hard_w = torch.where(y1 < 0.75, 2.5, 1.0)
    sample_w = torch.where(is_crisis > 0, 1.5, 1.0).view(-1, 1, 1, 1)
    w = play_mask * hard_w * sample_w
    w_sum = w.sum().clamp_min(1.0)

    loss_now = (F.binary_cross_entropy_with_logits(logits[:, 0:1], y0, reduction="none") * w).sum() / w_sum
    loss_fut = (F.binary_cross_entropy_with_logits(logits[:, 1:2], y1, reduction="none") * w).sum() / w_sum
    pred_a = torch.sigmoid(logits[:, 2:3])
    loss_a = (F.smooth_l1_loss(pred_a, y2, beta=0.05, reduction="none") * w).sum() / w_sum
    return 0.6 * loss_now + 2.0 * loss_fut + 2.5 * loss_a


@torch.no_grad()
def evaluate(model, ds: MemDataset, batch_size: int, device, play_mask, dq_scale, dq_bias, mode="v1"):
    model.eval()
    tot_loss = 0.0
    tot_n = 0
    mae_fut_sum = 0.0
    mae_a_sum = 0.0
    auc_y_true = []
    auc_y_pred = []
    mask_np = play_mask[0, 0].cpu().numpy() > 0.5
    m_sum = play_mask.sum().item()

    for s in range(0, ds.n, batch_size):
        e = min(s + batch_size, ds.n)
        x_u8 = torch.from_numpy(np.array(ds.X[s:e], copy=True)).to(device, non_blocking=True)
        y_u8 = torch.from_numpy(np.array(ds.Y[s:e], copy=True)).to(device, non_blocking=True)
        is_c = torch.from_numpy(ds.is_crisis[s:e]).to(device, non_blocking=True)
        x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
        y = y_u8.float() / 255.0
        logits = model(x)
        loss = compute_loss(logits, y, is_c, play_mask, mode=mode)
        bs = e - s
        tot_loss += loss.item() * bs
        tot_n += bs

        probs = torch.sigmoid(logits)
        mae_fut_sum += ((probs[:, 1:2] - y[:, 1:2]).abs() * play_mask).sum().item() / m_sum
        mae_a_sum += ((probs[:, 2:3] - y[:, 2:3]).abs() * play_mask).sum().item() / m_sum

        pf = probs[:, 1].cpu().numpy()[:, mask_np]
        tf = y[:, 1].cpu().numpy()[:, mask_np]
        lo_thr, hi_thr = (0.35, 0.70) if mode == "basin" else (0.25, 0.75)
        sel = (tf <= lo_thr) | (tf >= hi_thr)
        if sel.any():
            yt = (tf[sel][::8] <= lo_thr).astype(np.uint8)
            yp = 1.0 - pf[sel][::8]
            auc_y_true.append(yt)
            auc_y_pred.append(yp)

    yt_all = np.concatenate(auc_y_true) if auc_y_true else np.array([0, 1])
    yp_all = np.concatenate(auc_y_pred) if auc_y_pred else np.array([0.0, 1.0])
    trap_rate = float(yt_all.mean())
    auc = float(roc_auc_score(yt_all, yp_all)) if (0 < yt_all.sum() < len(yt_all)) else 0.5
    return {
        "loss": tot_loss / max(tot_n, 1),
        "mae_fut": mae_fut_sum / max(tot_n, 1),
        "mae_a": mae_a_sum / max(tot_n, 1),
        "auc_trap": auc,
        "trap_rate": trap_rate,
    }


@torch.no_grad()
def save_visualizations(model, val_ds: MemDataset, device, fig_dir, history, dq_scale, dq_bias):
    os.makedirs(fig_dir, exist_ok=True)

    # 1. Training curves figure
    epochs = [h["epoch"] for h in history]
    fig, axes = plt.subplots(1, 3, figsize=(14, 4.2), dpi=150)
    axes[0].plot(epochs, [h["train_loss"] for h in history], label="Train Loss", lw=2)
    axes[0].plot(epochs, [h["val_loss"] for h in history], label="Val Loss", lw=2)
    axes[0].set_title("Multi-Task Hindsight Loss")
    axes[0].set_xlabel("Epoch"); axes[0].grid(alpha=0.3); axes[0].legend()

    axes[1].plot(epochs, [h["val_auc"] for h in history], color="#d62728", lw=2.2)
    axes[1].set_title("Hold-Out 60f Trap Detection ROC-AUC")
    axes[1].set_xlabel("Epoch"); axes[1].set_ylim(0.5, 1.0); axes[1].grid(alpha=0.3)

    axes[2].plot(epochs, [h["val_mae_fut"] for h in history], label="MAE(S_fut60)", lw=2)
    axes[2].plot(epochs, [h["val_mae_a"] for h in history], label="MAE(A_fut60)", lw=2)
    axes[2].set_title("Spatial Value Calibration MAE")
    axes[2].set_xlabel("Epoch"); axes[2].grid(alpha=0.3); axes[2].legend()

    plt.tight_layout()
    plt.savefig(os.path.join(fig_dir, "valnet_training_curves.png"))
    plt.close(fig)

    # 2. Side-by-side playfield heatmap comparisons on 6 challenging hold-out frames
    model.eval()
    # Pick diverse frames with actual traps (low minFutS) & lasers / high density
    M = val_ds.M
    score = (1000 - M["minFutS1000"]).astype(np.float32) + M["isCrisis"] * 400.0
    order = np.argsort(-score)
    chosen = []
    seen_stg_spell = set()
    for idx in order:
        key = (int(M["stage"][idx]), int(M["spellIdx"][idx]))
        if key in seen_stg_spell and len(chosen) < 4:
            continue
        seen_stg_spell.add(key)
        chosen.append(int(idx))
        if len(chosen) >= 6:
            break
    if len(chosen) < 6:
        for idx in order[:6]:
            if int(idx) not in chosen:
                chosen.append(int(idx))
            if len(chosen) >= 6:
                break

    fig, axes = plt.subplots(len(chosen), 4, figsize=(12.5, 3.1 * len(chosen)), dpi=140)
    if len(chosen) == 1:
        axes = axes[None, :]
    col_titles = [
        "Input: Bullets(t+0,t+32) & Lasers",
        "Ground Truth S_fut60 (Real Future)",
        "ValNet Pred S_fut60 (Real-Time)",
        "ValNet Pred Soft-Bellman A_fut60",
    ]
    for ri, idx in enumerate(chosen):
        x_u8 = torch.from_numpy(np.array(val_ds.X[idx], copy=True)).unsqueeze(0).to(device)
        y = np.array(val_ds.Y[idx], dtype=np.float32) / 255.0
        x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
        pred = torch.sigmoid(model(x))[0].cpu().numpy()
        x_np = x[0].cpu().numpy()
        # Composite visualization of input hazards
        haz = np.clip(x_np[0] * 0.6 + x_np[2] * 0.5 + x_np[8] * 0.9 + x_np[6] * 0.5, 0, 1)

        px_g = M["px"][idx] / 16.0 - 0.5
        py_g = M["py"][idx] / 16.0 - 0.5
        stg, sp, fs = int(M["stage"][idx]), int(M["spellIdx"][idx]), int(M["fs"][idx])

        imgs = [haz, y[1], pred[1], pred[2]]
        cmaps = ["inferno", "RdYlGn", "RdYlGn", "viridis"]
        for ci in range(4):
            ax = axes[ri, ci]
            ax.imshow(imgs[ci], cmap=cmaps[ci], vmin=0.0, vmax=1.0, origin="upper", aspect="auto")
            ax.scatter([px_g], [py_g], c="cyan", edgecolors="black", s=45, marker="o", zorder=5)
            if ri == 0:
                ax.set_title(col_titles[ci], fontsize=10, fontweight="bold")
            if ci == 0:
                ax.set_ylabel(f"S{stg} sp={sp}\nfs={fs}", fontsize=9)
            ax.set_xticks([]); ax.set_yticks([])

    plt.tight_layout()
    plt.savefig(os.path.join(fig_dir, "valnet_heatmaps.png"))
    plt.close(fig)


@torch.no_grad()
def export_parity_vectors(model, val_ds: MemDataset, device, out_path, dq_scale, dq_bias):
    model.eval()
    n = min(4, len(val_ds))
    xs = []
    ys = []
    for i in range(n):
        idx = (i * max(1, len(val_ds) // n)) % len(val_ds)
        x_u8 = torch.from_numpy(np.array(val_ds.X[idx], copy=True)).unsqueeze(0).to(device)
        x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
        p = torch.sigmoid(model(x))[0].cpu().numpy().astype("<f4")
        xs.append(x[0].cpu().numpy().astype("<f4"))
        ys.append(p)
    with open(out_path, "wb") as f:
        f.write(struct.pack("<i", n))
        for i in range(n):
            f.write(xs[i].tobytes())
            f.write(ys[i].tobytes())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--train", required=True, help="Train dataset prefix")
    ap.add_argument("--val", required=True, help="Val dataset prefix")
    ap.add_argument("--out-model", required=True, help="Output .bin VNET file")
    ap.add_argument("--out-pt", required=True, help="Output PyTorch .pt checkpoint")
    ap.add_argument("--fig-dir", required=True, help="Output figure directory")
    ap.add_argument("--epochs", type=int, default=20)
    ap.add_argument("--batch", type=int, default=384)
    ap.add_argument("--lr", type=float, default=2.5e-3)
    ap.add_argument("--mode", default="v1", choices=["v1", "basin"])
    ap.add_argument("--resume", default="", help="Optional .pt checkpoint for DAgger fine-tune")
    ap.add_argument("--exclude-stage", default="", help="Comma-separated stages to exclude from train (e.g. '6' for Leave-Stage-6-Out)")
    args = ap.parse_args()

    torch.manual_seed(42)
    np.random.seed(42)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    print(f"[ValNet] device={device} cuda={torch.cuda.is_available()}")

    excl = [int(s) for s in args.exclude_stage.split(",") if s.strip()] if args.exclude_stage else None
    train_ds = MemDataset(args.train, load_ram=True, exclude_stages=excl)
    val_ds = MemDataset(args.val, load_ram=True, exclude_stages=excl)
    zs_val_ds = MemDataset(args.val, load_ram=True, only_stages=excl) if excl else None
    print(f"[ValNet] exclude_stages={excl} | train={len(train_ds):,} samples ({len(train_ds)*AREA:,} targets), val={len(val_ds):,} samples"
          + (f", zero_shot_val={len(zs_val_ds):,}" if zs_val_ds is not None else ""))

    dq_scale, dq_bias = make_dequant_params(device)
    model = MobileUNetV1(c0=16, c1=32, c2=48, d1=24, d0=16).to(device)
    if args.resume and os.path.exists(args.resume):
        model.load_state_dict(torch.load(args.resume, map_location=device, weights_only=True))
        print(f"[ValNet] resumed weights from {args.resume}")
    n_params = sum(p.numel() for p in model.parameters())
    print(f"[ValNet] MobileUNetV1 params={n_params:,}")

    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=args.epochs, eta_min=args.lr * 0.05)
    scaler = torch.amp.GradScaler("cuda", enabled=(device.type == "cuda"))
    play_mask = make_play_mask(device)

    best_loss = 1e9
    history = []
    t0 = time.time()
    os.makedirs(os.path.dirname(os.path.abspath(args.out_pt)), exist_ok=True)
    rng = np.random.default_rng(42)

    for ep in range(1, args.epochs + 1):
        ep_t0 = time.time()
        model.train()
        perm = rng.permutation(train_ds.n)
        tr_loss = 0.0
        tr_n = 0
        for s in range(0, train_ds.n, args.batch):
            idx = perm[s:s + args.batch]
            if len(idx) < 8:
                continue
            x_u8 = torch.from_numpy(train_ds.X[idx]).to(device, non_blocking=True)
            y_u8 = torch.from_numpy(train_ds.Y[idx]).to(device, non_blocking=True)
            is_c = torch.from_numpy(train_ds.is_crisis[idx]).to(device, non_blocking=True)
            x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
            y = y_u8.float() / 255.0

            # Vectorized GPU left-right mirror symmetry augmentation (50% of batch)
            flip_mask = torch.rand(x.size(0), device=device) < 0.5
            if flip_mask.any():
                xf = torch.flip(x[flip_mask], dims=[3])
                xf[:, 4] = -xf[:, 4]
                xf[:, 9] = -xf[:, 9]
                x[flip_mask] = xf
                y[flip_mask] = torch.flip(y[flip_mask], dims=[3])

            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast("cuda", enabled=(device.type == "cuda")):
                logits = model(x)
                loss = compute_loss(logits, y, is_c, play_mask, mode=args.mode)
            scaler.scale(loss).backward()
            scaler.step(opt)
            scaler.update()
            bs = x.size(0)
            tr_loss += loss.item() * bs
            tr_n += bs
        sched.step()
        tr_loss /= max(tr_n, 1)

        val_m = evaluate(model, val_ds, args.batch, device, play_mask, dq_scale, dq_bias, mode=args.mode)
        zs_str = ""
        if zs_val_ds is not None and len(zs_val_ds) > 0:
            zs_m = evaluate(model, zs_val_ds, args.batch, device, play_mask, dq_scale, dq_bias, mode=args.mode)
            zs_str = f" | ZS_valLoss={zs_m['loss']:.4f} ZS_AUC={zs_m['auc_trap']:.4f} ZS_MAE={zs_m['mae_a']:.4f}"
        ep_s = time.time() - ep_t0
        history.append({
            "epoch": ep,
            "train_loss": tr_loss,
            "val_loss": val_m["loss"],
            "val_auc": val_m["auc_trap"],
            "val_mae_fut": val_m["mae_fut"],
            "val_mae_a": val_m["mae_a"],
        })
        mark = ""
        if val_m["loss"] < best_loss:
            best_loss = val_m["loss"]
            torch.save(model.state_dict(), args.out_pt)
            mark = " *BEST*"
        print(f"Ep {ep:02d}/{args.epochs} ({ep_s:4.1f}s) lr={sched.get_last_lr()[0]:.5f} "
              f"trLoss={tr_loss:.4f} valLoss={val_m['loss']:.4f} "
              f"AUC_trap={val_m['auc_trap']:.4f} (trapRate={val_m['trap_rate']*100:.1f}%) "
              f"MAE_S={val_m['mae_fut']:.4f} MAE_A={val_m['mae_a']:.4f}{zs_str}{mark}", flush=True)

    # Reload best weights, export fused VNET binary + parity test vectors + report figures
    model.load_state_dict(torch.load(args.out_pt, map_location=device, weights_only=True))
    model.export_vnet_bin(args.out_model)
    parity_path = os.path.splitext(args.out_model)[0] + "_parity.bin"
    export_parity_vectors(model, val_ds, device, parity_path, dq_scale, dq_bias)
    save_visualizations(model, val_ds, device, args.fig_dir, history, dq_scale, dq_bias)
    print(f"[ValNet] DONE in {time.time()-t0:.1f}s | bestValLoss={best_loss:.4f} | exported={args.out_model} ({os.path.getsize(args.out_model)/1024:.1f} KB)")


if __name__ == "__main__":
    main()
