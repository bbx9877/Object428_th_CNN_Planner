import argparse
import os
import struct
import time
import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt

from train_valnet import (
    C_IN, GRID_H, GRID_W, AREA, IN_LEN, META_DTYPE,
    ConvBNReLU, dequantize_x_batch, make_dequant_params,
)

# DIRX/DIRY mirror map (0:Stay, 1:U, 2:D, 3:L, 4:R, 5:UL, 6:UR, 7:DL, 8:DR)
FLIP_DIR = torch.tensor([0, 1, 2, 4, 3, 6, 5, 8, 7], dtype=torch.long)
DIR_NAMES = ["Stay", "U", "D", "L", "R", "UL", "UR", "DL", "DR"]


def splat_player_channel(px: torch.Tensor, py: torch.Tensor) -> torch.Tensor:
    """Exact PyTorch equivalent of ValNetFeat.SplatSoft(ch12, px, py, 1.0) on 28x24 (16px cell)."""
    B = px.size(0)
    dev = px.device
    ch = torch.zeros((B, 1, GRID_H, GRID_W), dtype=torch.float32, device=dev)
    fx = px * 0.0625 - 0.5
    fy = py * 0.0625 - 0.5
    ix = torch.floor(fx).long()
    iy = torch.floor(fy).long()
    tx = fx - ix.float()
    ty = fy - iy.float()
    b_idx = torch.arange(B, device=dev)

    for dy, wy in ((0, 1.0 - ty), (1, ty)):
        yy = iy + dy
        my = (yy >= 0) & (yy < GRID_H)
        for dx, wx in ((0, 1.0 - tx), (1, tx)):
            xx = ix + dx
            m = my & (xx >= 0) & (xx < GRID_W)
            if m.any():
                ch[b_idx[m], 0, yy[m], xx[m]] += (wx * wy)[m]
    return ch


def sample_bilinear_chw(feat: torch.Tensor, px: torch.Tensor, py: torch.Tensor, cell: float) -> torch.Tensor:
    """Exact PyTorch equivalent of C# SampleBilinear on [B, C, H, W]."""
    B, C, H, W = feat.shape
    fx = (px / cell - 0.5).clamp(0.0, W - 1.001)
    fy = (py / cell - 0.5).clamp(0.0, H - 1.001)
    ix = fx.long()
    iy = fy.long()
    tx = (fx - ix.float()).view(B, 1)
    ty = (fy - iy.float()).view(B, 1)
    b_idx = torch.arange(B, device=feat.device)
    v00 = feat[b_idx, :, iy, ix]
    v10 = feat[b_idx, :, iy, ix + 1]
    v01 = feat[b_idx, :, iy + 1, ix]
    v11 = feat[b_idx, :, iy + 1, ix + 1]
    v0 = v00 * (1.0 - tx) + v10 * tx
    v1 = v01 * (1.0 - tx) + v11 * tx
    return v0 * (1.0 - ty) + v1 * ty


class BCNetV1(nn.Module):
    """
    Pure-NN Behavioral Cloning Policy (Negative Baseline for Neuro-Symbolic Ablation).
    Input: 12-ch universal STG fields + 1-ch player marker -> multi-scale player-centric
    readout (24 + 48 + 64 + 2 = 138 dims) -> 2-layer MLP -> 9 No-Focus actions.
    """
    def __init__(self, c0=24, c1=48, c2=64, hid=64):
        super().__init__()
        self.dims = (c0, c1, c2, hid)
        self.e0_pw = ConvBNReLU(C_IN + 1, c0, 1)
        self.e0_dw = ConvBNReLU(c0, c0, 3, pad=1, groups=c0)

        self.e1_pw1 = ConvBNReLU(c0, c1, 1)
        self.e1_dw = ConvBNReLU(c1, c1, 3, pad=1, groups=c1)
        self.e1_pw2 = ConvBNReLU(c1, c1, 1)

        self.e2_pw1 = ConvBNReLU(c1, c2, 1)
        self.e2_dw = ConvBNReLU(c2, c2, 3, pad=1, groups=c2)
        self.e2_pw2 = ConvBNReLU(c2, c2, 1)

        self.fc1 = nn.Linear(c0 + c1 + c2 + 2, hid)
        self.fc2 = nn.Linear(hid, 9)

    def forward(self, x12: torch.Tensor, px: torch.Tensor, py: torch.Tensor) -> torch.Tensor:
        p_ch = splat_player_channel(px, py)
        x = torch.cat([x12, p_ch], dim=1)                         # [B, 13, 28, 24]
        s0 = self.e0_dw(self.e0_pw(x))                            # [B, c0, 28, 24]
        p1 = F.avg_pool2d(s0, 2)                                  # [B, c0, 14, 12]
        s1 = self.e1_pw2(self.e1_dw(self.e1_pw1(p1)))             # [B, c1, 14, 12]
        p2 = F.avg_pool2d(s1, 2)                                  # [B, c1,  7,  6]
        s2 = self.e2_pw2(self.e2_dw(self.e2_pw1(p2)))             # [B, c2,  7,  6]

        f0 = sample_bilinear_chw(s0, px, py, 16.0)                # [B, c0]
        f1 = sample_bilinear_chw(s1, px, py, 32.0)                # [B, c1]
        f2 = s2.mean(dim=(2, 3))                                  # [B, c2]
        nx = ((px - 192.0) / 192.0).unsqueeze(1)
        ny = ((py - 224.0) / 224.0).unsqueeze(1)
        feat = torch.cat([f0, f1, f2, nx, ny], dim=1)             # [B, c0+c1+c2+2]
        h = F.relu(self.fc1(feat), inplace=True)
        return self.fc2(h)                                        # [B, 9]

    def export_bcnt_bin(self, path: str):
        self.eval()
        c0, c1, c2, hid = self.dims
        os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
        conv_layers = [
            self.e0_pw, self.e0_dw,
            self.e1_pw1, self.e1_dw, self.e1_pw2,
            self.e2_pw1, self.e2_dw, self.e2_pw2,
        ]
        with open(path, "wb") as f:
            f.write(b"BCNT")
            f.write(struct.pack("<6i", 1, C_IN + 1, c0, c1, c2, hid))
            for lyr in conv_layers:
                w, b = lyr.fused_weights()
                f.write(w.astype("<f4").tobytes())
                f.write(b.astype("<f4").tobytes())
            for fc in (self.fc1, self.fc2):
                f.write(fc.weight.detach().cpu().numpy().astype("<f4").tobytes())
                f.write(fc.bias.detach().cpu().numpy().astype("<f4").tobytes())


class BCDataset:
    def __init__(self, prefix: str):
        x_mm = np.memmap(prefix + "_X.u8", dtype=np.uint8, mode="r")
        n = x_mm.size // IN_LEN
        x_mm = x_mm.reshape(n, C_IN, GRID_H, GRID_W)
        M = np.fromfile(prefix + "_M.bin", dtype=META_DTYPE)
        assert len(M) == n
        valid = M["bestDir"] < 9
        idx = np.flatnonzero(valid)
        self.X = np.array(x_mm[idx], copy=True)
        self.px = M["px"][idx].astype(np.float32)
        self.py = M["py"][idx].astype(np.float32)
        self.act = M["bestDir"][idx].astype(np.int64)
        self.n = len(idx)


@torch.no_grad()
def evaluate(model, ds: BCDataset, batch_size: int, device, dq_scale, dq_bias, ce_loss):
    model.eval()
    tot_loss = 0.0
    tot_top1 = 0
    tot_top3 = 0
    tot_n = 0
    conf = np.zeros((9, 9), dtype=np.int64)
    for s in range(0, ds.n, batch_size):
        e = min(s + batch_size, ds.n)
        x_u8 = torch.from_numpy(ds.X[s:e]).to(device, non_blocking=True)
        px = torch.from_numpy(ds.px[s:e]).to(device, non_blocking=True)
        py = torch.from_numpy(ds.py[s:e]).to(device, non_blocking=True)
        y = torch.from_numpy(ds.act[s:e]).to(device, non_blocking=True)
        x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
        logits = model(x, px, py)
        loss = ce_loss(logits, y)
        bs = e - s
        tot_loss += loss.item() * bs
        pred = logits.argmax(dim=1)
        tot_top1 += (pred == y).sum().item()
        top3 = logits.topk(3, dim=1).indices
        tot_top3 += (top3 == y.unsqueeze(1)).any(dim=1).sum().item()
        tot_n += bs
        yt = y.cpu().numpy()
        yp = pred.cpu().numpy()
        for a, b in zip(yt, yp):
            conf[a, b] += 1
    return {
        "loss": tot_loss / max(tot_n, 1),
        "top1": tot_top1 / max(tot_n, 1),
        "top3": tot_top3 / max(tot_n, 1),
        "conf": conf,
    }


@torch.no_grad()
def export_parity(model, ds: BCDataset, device, out_path, dq_scale, dq_bias):
    model.eval()
    n = min(4, ds.n)
    with open(out_path, "wb") as f:
        f.write(struct.pack("<i", n))
        for i in range(n):
            idx = (i * max(1, ds.n // n)) % ds.n
            x_u8 = torch.from_numpy(ds.X[idx:idx + 1]).to(device)
            px = torch.from_numpy(ds.px[idx:idx + 1]).to(device)
            py = torch.from_numpy(ds.py[idx:idx + 1]).to(device)
            x = dequantize_x_batch(x_u8, dq_scale, dq_bias)
            logits = model(x, px, py)[0].cpu().numpy().astype("<f4")
            f.write(x[0].cpu().numpy().astype("<f4").tobytes())
            f.write(struct.pack("<2f", float(ds.px[idx]), float(ds.py[idx])))
            f.write(logits.tobytes())


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--train", required=True)
    ap.add_argument("--val", required=True)
    ap.add_argument("--out-model", required=True)
    ap.add_argument("--out-pt", required=True)
    ap.add_argument("--fig-dir", required=True)
    ap.add_argument("--epochs", type=int, default=20)
    ap.add_argument("--batch", type=int, default=384)
    ap.add_argument("--lr", type=float, default=2.5e-3)
    args = ap.parse_args()

    torch.manual_seed(42)
    np.random.seed(42)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    print(f"[BCNet] device={device} cuda={torch.cuda.is_available()}")

    tr_ds = BCDataset(args.train)
    va_ds = BCDataset(args.val)
    counts = np.bincount(tr_ds.act, minlength=9)
    print(f"[BCNet] train={tr_ds.n:,} val={va_ds.n:,} | action counts={counts.tolist()}")

    # Mild inverse-sqrt class weights so rare diagonal micro-dodges aren't drowned out by Stay
    cls_w = (tr_ds.n / np.maximum(counts, 1.0)) ** 0.25
    cls_w = cls_w / cls_w.mean()
    ce_train = nn.CrossEntropyLoss(weight=torch.tensor(cls_w, dtype=torch.float32, device=device))
    ce_eval = nn.CrossEntropyLoss()

    dq_scale, dq_bias = make_dequant_params(device)
    flip_map = FLIP_DIR.to(device)
    model = BCNetV1(c0=24, c1=48, c2=64, hid=64).to(device)
    n_params = sum(p.numel() for p in model.parameters())
    print(f"[BCNet] BCNetV1 params={n_params:,}")

    opt = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(opt, T_max=args.epochs, eta_min=args.lr * 0.05)
    scaler = torch.amp.GradScaler("cuda", enabled=(device.type == "cuda"))

    best_loss = 1e9
    best_conf = None
    history = []
    t0 = time.time()
    os.makedirs(os.path.dirname(os.path.abspath(args.out_pt)), exist_ok=True)
    rng = np.random.default_rng(42)

    for ep in range(1, args.epochs + 1):
        ep_t0 = time.time()
        model.train()
        perm = rng.permutation(tr_ds.n)
        tr_loss = 0.0
        tr_n = 0
        for s in range(0, tr_ds.n, args.batch):
            idx = perm[s:s + args.batch]
            if len(idx) < 8:
                continue
            x_u8 = torch.from_numpy(tr_ds.X[idx]).to(device, non_blocking=True)
            px = torch.from_numpy(tr_ds.px[idx]).to(device, non_blocking=True)
            py = torch.from_numpy(tr_ds.py[idx]).to(device, non_blocking=True)
            y = torch.from_numpy(tr_ds.act[idx]).to(device, non_blocking=True)
            x = dequantize_x_batch(x_u8, dq_scale, dq_bias)

            # Exact horizontal mirror symmetry augmentation (50%)
            fm = torch.rand(x.size(0), device=device) < 0.5
            if fm.any():
                xf = torch.flip(x[fm], dims=[3])
                xf[:, 4] = -xf[:, 4]
                xf[:, 9] = -xf[:, 9]
                x[fm] = xf
                px[fm] = 384.0 - px[fm]
                y[fm] = flip_map[y[fm]]

            opt.zero_grad(set_to_none=True)
            with torch.amp.autocast("cuda", enabled=(device.type == "cuda")):
                logits = model(x, px, py)
                loss = ce_train(logits, y)
            scaler.scale(loss).backward()
            scaler.step(opt)
            scaler.update()
            bs = x.size(0)
            tr_loss += loss.item() * bs
            tr_n += bs
        sched.step()
        tr_loss /= max(tr_n, 1)

        vm = evaluate(model, va_ds, args.batch, device, dq_scale, dq_bias, ce_eval)
        history.append((ep, tr_loss, vm["loss"], vm["top1"], vm["top3"]))
        mark = ""
        if vm["loss"] < best_loss:
            best_loss = vm["loss"]
            best_conf = vm["conf"].copy()
            torch.save(model.state_dict(), args.out_pt)
            mark = " *BEST*"
        print(f"Ep {ep:02d}/{args.epochs} ({time.time()-ep_t0:4.1f}s) trLoss={tr_loss:.4f} "
              f"valLoss={vm['loss']:.4f} top1={vm['top1']*100:.2f}% top3={vm['top3']*100:.2f}%{mark}", flush=True)

    model.load_state_dict(torch.load(args.out_pt, map_location=device, weights_only=True))
    model.export_bcnt_bin(args.out_model)
    parity_path = os.path.splitext(args.out_model)[0] + "_parity.bin"
    export_parity(model, va_ds, device, parity_path, dq_scale, dq_bias)

    os.makedirs(args.fig_dir, exist_ok=True)
    eps = [h[0] for h in history]
    fig, axes = plt.subplots(1, 2, figsize=(10.5, 4.0), dpi=150)
    axes[0].plot(eps, [h[1] for h in history], label="Train CE", lw=2)
    axes[0].plot(eps, [h[2] for h in history], label="Val CE", lw=2)
    axes[0].set_title("Pure-NN Behavioral Cloning Loss")
    axes[0].set_xlabel("Epoch"); axes[0].grid(alpha=0.3); axes[0].legend()

    axes[1].plot(eps, [h[3] * 100 for h in history], label="Val Top-1 Acc (%)", lw=2)
    axes[1].plot(eps, [h[4] * 100 for h in history], label="Val Top-3 Acc (%)", lw=2)
    axes[1].set_title("Expert Action Imitation Accuracy")
    axes[1].set_xlabel("Epoch"); axes[1].set_ylim(0, 100); axes[1].grid(alpha=0.3); axes[1].legend()
    plt.tight_layout()
    plt.savefig(os.path.join(args.fig_dir, "bc_training_curves.png"))
    plt.close(fig)

    print(f"[BCNet] DONE in {time.time()-t0:.1f}s | bestValLoss={best_loss:.4f} | exported={args.out_model} ({os.path.getsize(args.out_model)/1024:.1f} KB)")


if __name__ == "__main__":
    main()
