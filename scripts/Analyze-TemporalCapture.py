#!/usr/bin/env python3
"""Offline analysis of FuckTheseOptics temporal captures (capture.json + raw textures).

Decides from real frames whether the motion vectors (MVs) handed to TAA/DLSS are right for
the world, the first-person viewmodel ("near") and the Optic Lock scope disc / rim.

Usage:
    python scripts/Analyze-TemporalCapture.py <capture-folder> [--out <dir>] [--flip-rows auto|yes|no]
    python scripts/Analyze-TemporalCapture.py --selftest

Conventions (see the shared temporal-capture contract):
  * Internally every array is in Unity viewport convention: row 0 = bottom, +y up.
  * Unity MV = current - previous position in viewport UV (non-jittered). Content at pixel x of
    frame k was at x - mv*[w,h] in frame k-1. Rendered position = true position + j, where j is the
    per-frame `jitterContentShiftPixels` (the actual rendered content shift; when absent it is
    -`jitterPixels`, because the contract's projection-matrix formula yields the negative of the
    content shift). The sample location in frame k-1 for pixel x of frame k is
    x - j_k - mv*[w,h] + j_(k-1).
  * Empirical motion per 16x16 block: SSD block matching on tonemapped luminance (+-radius px,
    parabola sub-pixel refinement), converted with the same jitter compensation, compared with the
    block's mean MV in pixels.
  * Regions are disjoint per pixel: scope_rim (|r - rMask| <= 4 px), scope_disc (inside the mask
    radius minus the rim band), near (linear depth < 2 m, reversed-Z raw depth with near/far),
    world (the rest). The contract's scope_disc (|c - 0.5| <= rMask) therefore excludes the rim band
    here. Blocks are assigned a region only when (almost) fully inside it; mixed blocks are ignored.
  * Viewmodel pose (frame.pose, optional): render-time camera-space positions of the first-person weapon/hands
    transforms (OpenGL convention: the camera looks down -z). Their frame-to-frame delta is reported in mm and, through
    each frame's non-jittered projection, in internal pixels (+y up). A stall (|delta| ~ 0) followed by a jump, or a
    delta that reverses direction from one frame to the next (zig-zag), means the weapon pose is not advanced smoothly
    in render time. Cross-checked against the FixedUpdate count between the frames.
  * PoseOnly captures (`"mode": "PoseOnly"`, every frame `"textures": []`): all image analysis is skipped and only the
    pose analysis runs. Over long series it judges whether the viewmodel advances continuously per rendered frame or only
    on 50 Hz physics ticks: frames with dt < fixedDeltaTime are grouped by the FixedUpdate count since the previous frame
    (0 steps = tick-less frame), and the weapon speed on tick-less frames is compared with the speed on tick frames. The
    per-frame series is also written to pose_series.csv.
  * Precise relative pose (`relRotD` / `relPosD` per viewmodel transform, optional): the capture composes the local TRS chain
    up to the lowest common ancestor of the transform and the camera in double precision, so the camera-relative pose has no
    float32 world-space cancellation (the plain `cameraSpace` position is quantised at ~0.01 mm at 100 m from the origin,
    which is the size of the per-frame sway). When present, the viewmodel continuity analysis is based on it: per frame the
    weapon's angular delta (degrees, converted to px with angle * internalHeight/2 * P.m11) plus the relPosD delta projected
    to px (vector sum of the two where possible) is the `screen motion px`; all continuity thresholds are then in px.
    `externalSettings` (e.g. whether FuckThesePhysics' viewmodel interpolation was on) is printed at the top of summary.md.
  * FSR3 internals (`fsr3_*` textures and the per-frame `fsr3` object, optional; EFT's FSR3 upscaler, not DLSS): reactive mask
    statistics per region plus PNGs of the masks and |after_alpha - before_alpha|; whether the before/after alpha snapshots
    match main_color 1:1 or hold a miniature of the frame (scaled by the render/display ratio) at the origin; the dilated
    MVs against main_motion (scale / sign, and the integer pixel shift that aligns them, per region and around the scope
    disc); and the frame-to-frame flicker of the upscaled output inside the disc against outside, normalised by gradient.
Only numpy and the standard library are used.
"""
import argparse
import csv
import json
import math
import os
import shutil
import struct
import sys
import tempfile
import zlib

import numpy as np

BLOCK = 16
BORDER_MARGIN_PX = 4          # blocks closer than this to the image border are not matched
RIM_HALF_WIDTH_PX = 4.0
NEAR_METERS = 2.0
MV_TOL_PX = 0.4               # median MV error up to this is called "consistent"
MIN_BLOCKS = 3                # fewer matched blocks than this -> inconclusive
LOWTEX_STD = 0.01             # tonemapped luminance std below this -> low texture
APERTURE_MIN_EIG = 2e-5       # structure tensor min eigenvalue (per px) below this -> low texture / aperture
POOR_MATCH_RATIO = 0.5        # best SSD / block energy above this -> poor match
MOVING_PX = 0.05              # MV magnitude (px) that counts as "moving" for DLSS comparisons
ORIENT_THRESHOLD = 0.2        # |log(top depth / bottom depth)| needed to call the orientation

REGION_NAMES = ("world", "near", "scope_disc", "scope_rim")        # label id -> name
REPORT_ORDER = ("scope_disc", "scope_rim", "near", "world")
OUTLINE_RGB = {1: (255, 255, 0), 2: (0, 255, 255), 3: (255, 0, 255)}

ST_OK, ST_LOWTEX, ST_POOR, ST_BORDER = 0, 1, 2, 3

DTYPES = {"float16": "<f2", "float32": "<f4", "uint8": "u1"}


# --------------------------------------------------------------------------------------
# PNG writer
# --------------------------------------------------------------------------------------
def write_png(path, rgb_unity):
    """Write an (h, w, 3) uint8 array given in Unity convention (row 0 = bottom) as a PNG."""
    rgb = np.ascontiguousarray(np.asarray(rgb_unity, dtype=np.uint8)[::-1])
    h, w, _ = rgb.shape
    raw = np.zeros((h, 1 + w * 3), dtype=np.uint8)
    raw[:, 1:] = rgb.reshape(h, w * 3)

    def chunk(tag, data):
        body = tag + data
        return struct.pack(">I", len(data)) + body + struct.pack(">I", zlib.crc32(body) & 0xFFFFFFFF)

    png = (b"\x89PNG\r\n\x1a\n"
           + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0))
           + chunk(b"IDAT", zlib.compress(raw.tobytes(), 6))
           + chunk(b"IEND", b""))
    with open(path, "wb") as f:
        f.write(png)


# --------------------------------------------------------------------------------------
# Capture loading
# --------------------------------------------------------------------------------------
class Capture:
    def __init__(self, folder):
        self.folder = folder
        with open(os.path.join(folder, "capture.json"), "r", encoding="utf-8-sig") as f:
            self.meta = json.load(f)
        self.frames = self.meta.get("frames") or []
        if not self.frames:
            raise ValueError("capture.json contains no frames")
        self.extra_flip = False   # flip every texture relative to its stated rowOrder

    @staticmethod
    def texture_info(frame, name):
        for t in frame.get("textures") or []:
            if t.get("name") == name:
                return t
        return None

    def load(self, frame, name):
        """(h, w, c) float32 array in Unity convention, or None when the frame has no such texture."""
        info = self.texture_info(frame, name)
        if info is None:
            return None
        path = os.path.join(self.folder, info["file"])
        dt = np.dtype(DTYPES[info["dtype"]])
        w, h, c = int(info["width"]), int(info["height"]), int(info["channels"])
        expected = w * h * c * dt.itemsize
        size = os.path.getsize(path)
        if size != expected:
            raise ValueError(f"{info['file']}: size {size} != {w}x{h}x{c} {info['dtype']} = {expected}")
        arr = np.fromfile(path, dtype=dt).reshape(h, w, c).astype(np.float32)
        if info["dtype"] == "uint8":
            arr /= 255.0
        flip = info.get("rowOrder", "bottomUp") == "topDown"
        if self.extra_flip:
            flip = not flip
        if flip:
            arr = arr[::-1]
        return np.ascontiguousarray(arr)


def fit_size(arr, h, w):
    """Nearest-neighbour resize of (h0, w0, ...) to (h, w, ...)."""
    if arr.shape[0] == h and arr.shape[1] == w:
        return arr
    ri = (np.arange(h) * arr.shape[0]) // h
    ci = (np.arange(w) * arr.shape[1]) // w
    return arr[ri][:, ci]


def jitter_of(frame):
    """Rendered content shift j (internal px, +y up): rendered = true + j."""
    shift = frame.get("jitterContentShiftPixels")
    if shift:
        return np.array(shift, dtype=np.float64)
    return -np.array(frame.get("jitterPixels") or [0.0, 0.0], dtype=np.float64)


def linear_depth(raw, near, far):
    """Eye depth from reversed-Z raw device depth: _ZBufferParams = (far/near-1, 1, x/far, 1/far)."""
    zx = -1.0 + far / near
    denom = zx / far * np.clip(raw, 0.0, 1.0) + 1.0 / far
    return 1.0 / np.maximum(denom, 1e-12)


def tonemapped_luminance(col):
    rgb = col[..., :3] if col.shape[2] >= 3 else np.repeat(col[..., :1], 3, axis=2)
    lum = np.maximum(rgb[..., 0] * 0.2126 + rgb[..., 1] * 0.7152 + rgb[..., 2] * 0.0722, 0.0)
    return (lum / (1.0 + lum)).astype(np.float32)


def tonemapped_rgb(col):
    rgb = col[..., :3] if col.shape[2] >= 3 else np.repeat(col[..., :1], 3, axis=2)
    rgb = np.maximum(np.nan_to_num(rgb, nan=0.0, posinf=1e4, neginf=0.0), 0.0)
    rgb = (rgb / (1.0 + rgb)) ** (1.0 / 2.2)
    return rgb


# --------------------------------------------------------------------------------------
# Orientation check
# --------------------------------------------------------------------------------------
def orientation_metric(depth_raw, near, far):
    """log(median linear depth in top quarter) - log(median in bottom quarter); > 0 in a normal outdoor frame
    (sky / far terrain at the top, ground / weapon at the bottom) when row 0 is the bottom."""
    lin = linear_depth(depth_raw[..., 0], near, far)
    h = lin.shape[0]
    q = max(1, h // 4)
    top = float(np.nanmedian(lin[h - q:]))
    bottom = float(np.nanmedian(lin[:q]))
    return math.log(max(top, 1e-6)) - math.log(max(bottom, 1e-6))


def check_orientation(cap, max_frames=6):
    cap.extra_flip = False
    metrics = []
    stated = None
    step = max(1, len(cap.frames) // max_frames)
    for frame in cap.frames[::step][:max_frames]:
        d = cap.load(frame, "main_depth")
        if d is None:
            continue
        if stated is None:
            stated = (cap.texture_info(frame, "main_depth") or {}).get("rowOrder")
        metrics.append(orientation_metric(d, float(frame.get("near", 0.01)), float(frame.get("far", 1000.0))))
    if not metrics:
        return {"status": "unavailable", "statedRowOrder": stated, "metric": None, "verdict": "no main_depth available"}
    m = float(np.median(metrics))
    if m > ORIENT_THRESHOLD:
        status, text = "consistent", "far depth is at the top after applying the stated rowOrder"
    elif m < -ORIENT_THRESHOLD:
        status, text = "mismatch", "far depth is at the BOTTOM after applying the stated rowOrder: rows are probably flipped"
    else:
        status, text = "inconclusive", "top/bottom depth difference too small to tell"
    return {"status": status, "statedRowOrder": stated, "metric": m, "perFrameMetric": metrics, "verdict": text}


# --------------------------------------------------------------------------------------
# Per-frame data and region labelling
# --------------------------------------------------------------------------------------
class FrameData:
    pass


def disc_geometry(frame, h, w):
    """(distance of every pixel centre from the scope disc centre in main px, mask radius in px), or None without Optic Lock geometry."""
    ol = frame.get("opticLock")
    if not (ol and all(k in ol for k in ("s0Main", "jMain", "rMask"))):
        return None
    j = np.array(ol["jMain"], dtype=np.float64).reshape(2, 2)
    det = abs(j[0, 0] * j[1, 1] - j[0, 1] * j[1, 0])
    if det <= 1e-9:
        return None
    jinv = np.linalg.inv(j)
    scale = math.sqrt(det)
    xs = (np.arange(w, dtype=np.float32) + 0.5)[None, :] - np.float32(ol["s0Main"][0])
    ys = (np.arange(h, dtype=np.float32) + 0.5)[:, None] - np.float32(ol["s0Main"][1])
    cx = np.float32(jinv[0, 0]) * xs + np.float32(jinv[0, 1]) * ys
    cy = np.float32(jinv[1, 0]) * xs + np.float32(jinv[1, 1]) * ys
    return np.hypot(cx, cy) * np.float32(scale), float(ol["rMask"]) * scale


def region_labels(frame, depth_lin):
    """uint8 label map (world 0, near 1, scope_disc 2, scope_rim 3) in Unity convention."""
    h, w = depth_lin.shape
    labels = np.zeros((h, w), dtype=np.uint8)
    labels[depth_lin < NEAR_METERS] = 1
    geo = disc_geometry(frame, h, w)
    if geo is not None:
        d_px, r_px = geo
        labels[d_px < r_px - RIM_HALF_WIDTH_PX] = 2
        labels[np.abs(d_px - r_px) <= RIM_HALF_WIDTH_PX] = 3
    return labels


def load_frame(cap, frame):
    color = cap.load(frame, "main_color")
    mv = cap.load(frame, "main_motion")
    depth = cap.load(frame, "main_depth")
    missing = [n for n, v in (("main_color", color), ("main_motion", mv), ("main_depth", depth)) if v is None]
    if missing:
        raise ValueError(f"frame {frame.get('index')}: missing required textures {missing}")
    h, w = color.shape[:2]
    fd = FrameData()
    fd.frame = frame
    fd.index = int(frame.get("index", 0))
    fd.color = color
    fd.mv = np.nan_to_num(fit_size(mv, h, w)[..., :2], nan=0.0, posinf=0.0, neginf=0.0)
    fd.depth_raw = fit_size(depth, h, w)[..., :1]
    fd.depth_lin = linear_depth(fd.depth_raw[..., 0], float(frame.get("near", 0.01)), float(frame.get("far", 1000.0)))
    fd.lum = tonemapped_luminance(color)
    fd.labels = region_labels(frame, fd.depth_lin)
    fd.shape = (h, w)
    return fd


# --------------------------------------------------------------------------------------
# Resampling and block matching
# --------------------------------------------------------------------------------------
def bilinear(img, fx, fy):
    """Sample img (H, W) at array coordinates (fx = column, fy = row); NaN outside the image."""
    h, w = img.shape
    valid = (fx >= 0) & (fx <= w - 1) & (fy >= 0) & (fy <= h - 1)
    x0 = np.clip(np.floor(fx), 0, w - 2).astype(np.int64)
    y0 = np.clip(np.floor(fy), 0, h - 2).astype(np.int64)
    tx = (fx - x0).astype(np.float32)
    ty = (fy - y0).astype(np.float32)
    a = img[y0, x0]
    b = img[y0, x0 + 1]
    c = img[y0 + 1, x0]
    d = img[y0 + 1, x0 + 1]
    out = (a * (1 - tx) + b * tx) * (1 - ty) + (c * (1 - tx) + d * tx) * ty
    out[~valid] = np.nan
    return out


def _parabola(cm, c0, cp, valid):
    with np.errstate(all="ignore"):
        den = cm - 2.0 * c0 + cp
        ok = valid & np.isfinite(cm) & np.isfinite(cp) & np.isfinite(c0) & (den > 1e-12)
        off = np.zeros(c0.shape, dtype=np.float32)
        off[ok] = np.clip(0.5 * (cm[ok] - cp[ok]) / den[ok], -0.5, 0.5)
    return off


def block_match(lum_cur, lum_prev, radius):
    """SSD block matching. Returns (shift (by,bx,2) as (sx, sy) with prev sample at x + s, status (by,bx))."""
    h, w = lum_cur.shape
    by, bx = h // BLOCK, w // BLOCK
    hc, wc = by * BLOCK, bx * BLOCK
    cur = np.ascontiguousarray(lum_cur[:hc, :wc])
    pad = np.full((h + 2 * radius, w + 2 * radius), np.nan, dtype=np.float32)
    pad[radius:radius + h, radius:radius + w] = lum_prev
    n = 2 * radius + 1
    cost = np.empty((n, n, by, bx), dtype=np.float32)
    for sy in range(n):
        for sx in range(n):
            d = cur - pad[sy:sy + hc, sx:sx + wc]
            d *= d
            cost[sy, sx] = d.reshape(hc, bx, BLOCK).sum(axis=2).reshape(by, BLOCK, bx).sum(axis=1)
    cost[np.isnan(cost)] = np.inf

    idx = cost.reshape(n * n, by, bx).argmin(axis=0)
    iy, ix = idx // n, idx % n
    jj, ii = np.indices((by, bx))
    c0 = cost[iy, ix, jj, ii]
    offx = _parabola(cost[iy, np.clip(ix - 1, 0, n - 1), jj, ii], c0,
                     cost[iy, np.clip(ix + 1, 0, n - 1), jj, ii], (ix > 0) & (ix < n - 1))
    offy = _parabola(cost[np.clip(iy - 1, 0, n - 1), ix, jj, ii], c0,
                     cost[np.clip(iy + 1, 0, n - 1), ix, jj, ii], (iy > 0) & (iy < n - 1))
    shift = np.stack([ix - radius + offx, iy - radius + offy], axis=-1).astype(np.float32)

    # texture / confidence measures on the current frame
    blk = cur.reshape(by, BLOCK, bx, BLOCK)
    mean = blk.mean(axis=(1, 3))
    var = ((blk - mean[:, None, :, None]) ** 2).mean(axis=(1, 3))
    gy, gx = np.gradient(cur)
    a = (gx * gx).reshape(by, BLOCK, bx, BLOCK).mean(axis=(1, 3))
    c = (gy * gy).reshape(by, BLOCK, bx, BLOCK).mean(axis=(1, 3))
    b = (gx * gy).reshape(by, BLOCK, bx, BLOCK).mean(axis=(1, 3))
    lam_min = 0.5 * (a + c) - np.sqrt((0.5 * (a - c)) ** 2 + b * b)
    lowtex = (np.sqrt(var) < LOWTEX_STD) | (lam_min < APERTURE_MIN_EIG)
    with np.errstate(all="ignore"):
        ratio = c0 / (BLOCK * BLOCK * var + 1e-12)
    at_limit = (ix == 0) | (ix == n - 1) | (iy == 0) | (iy == n - 1)
    poor = ~np.isfinite(c0) | at_limit | (ratio > POOR_MATCH_RATIO)

    status = np.full((by, bx), ST_OK, dtype=np.int8)
    status[poor] = ST_POOR
    status[lowtex] = ST_LOWTEX
    bj, bi = np.indices((by, bx))
    border = ((bi * BLOCK < BORDER_MARGIN_PX) | ((bi + 1) * BLOCK > w - BORDER_MARGIN_PX)
              | (bj * BLOCK < BORDER_MARGIN_PX) | ((bj + 1) * BLOCK > h - BORDER_MARGIN_PX))
    status[border] = ST_BORDER
    return shift, status


def block_labels(labels, by, bx):
    lc = labels[:by * BLOCK, :bx * BLOCK].reshape(by, BLOCK, bx, BLOCK)
    f = [(lc == r).mean(axis=(1, 3)) for r in range(4)]
    out = np.full((by, bx), -1, dtype=np.int8)
    out[f[0] >= 0.95] = 0
    out[f[1] >= 0.9] = 1
    out[f[2] >= 0.9] = 2
    out[f[3] >= 0.05] = 3
    return out


# --------------------------------------------------------------------------------------
# Region statistics
# --------------------------------------------------------------------------------------
def nan0(x):
    return 0.0 if x is None or (isinstance(x, float) and math.isnan(x)) else x


class RegionAcc:
    def __init__(self):
        self.blocks_total = 0
        self.lowtex = 0
        self.poor = 0
        self.border = 0
        self.pixels = 0
        self.raw = []        # (n,2) empirical motion without jitter compensation, px (= -shift)
        self.delta = []      # (n,2) jitter compensation -j_k + j_(k-1)
        self.mvb = []        # (n,2) block mean MV, px
        self.photo_mv = []   # per-pair median photometric error (MV reprojection)
        self.photo_zero = []  # per-pair median photometric error (zero motion)

    def merge(self, o):
        self.blocks_total += o.blocks_total
        self.lowtex += o.lowtex
        self.poor += o.poor
        self.border += o.border
        self.pixels += o.pixels
        self.raw += o.raw
        self.delta += o.delta
        self.mvb += o.mvb
        self.photo_mv += o.photo_mv
        self.photo_zero += o.photo_zero

    def stats(self, name):
        empty = np.zeros((0, 2), dtype=np.float64)
        raw = np.concatenate(self.raw) if self.raw else empty
        delta = np.concatenate(self.delta) if self.delta else empty
        mvb = np.concatenate(self.mvb) if self.mvb else empty
        n = len(raw)
        nan = float("nan")
        s = {"region": name, "pixels": int(self.pixels), "blocksTotal": int(self.blocks_total),
             "blocksMatched": int(n), "blocksLowTexture": int(self.lowtex),
             "blocksPoorMatch": int(self.poor), "blocksBorder": int(self.border),
             "medianMvErrorPx": nan, "p95MvErrorPx": nan, "medianSignedErrorPx": [nan, nan],
             "medianBlockMvPx": [nan, nan], "jitterHypothesesMedianErrorPx": {},
             "medianPhotoErrorMv": float(np.nanmedian(self.photo_mv)) if self.photo_mv else nan,
             "medianPhotoErrorZero": float(np.nanmedian(self.photo_zero)) if self.photo_zero else nan}
        if n:
            emp = raw + delta
            diff = emp - mvb
            err = np.hypot(diff[:, 0], diff[:, 1])
            s["medianMvErrorPx"] = float(np.median(err))
            s["p95MvErrorPx"] = float(np.percentile(err, 95))
            s["medianSignedErrorPx"] = [float(np.median(diff[:, 0])), float(np.median(diff[:, 1]))]
            s["medianBlockMvPx"] = [float(np.median(mvb[:, 0])), float(np.median(mvb[:, 1]))]
            hyps = {"contract": raw + delta,
                    "noJitterCompensation": raw,
                    "jitterSignFlipped": raw - delta,
                    "jitterYFlipped": raw + delta * np.array([1.0, -1.0])}
            for hname, h in hyps.items():
                e = h - mvb
                s["jitterHypothesesMedianErrorPx"][hname] = float(np.median(np.hypot(e[:, 0], e[:, 1])))
        s["verdict"] = region_verdict(s)
        return s


def region_verdict(s):
    if s["pixels"] == 0 and s["blocksTotal"] == 0:
        return "region absent"
    if s["blocksMatched"] < MIN_BLOCKS:
        return (f"inconclusive (low texture / too few matched blocks: {s['blocksMatched']} of "
                f"{s['blocksTotal']}; skipped low-texture {s['blocksLowTexture']}, poor match "
                f"{s['blocksPoorMatch']}, border {s['blocksBorder']})")
    med, p95 = s["medianMvErrorPx"], s["p95MvErrorPx"]
    if med <= MV_TOL_PX:
        return f"MV consistent (median error {med:.2f} px, p95 {p95:.2f} px)"
    sx, sy = s["medianSignedErrorPx"]
    text = (f"MVs wrong by {med:.2f} px (median, p95 {p95:.2f} px); empirical - MV = ({sx:+.2f}, {sy:+.2f}) px")
    pm, pz = s["medianPhotoErrorMv"], s["medianPhotoErrorZero"]
    if not (math.isnan(pm) or math.isnan(pz)) and pm >= pz:
        text += "; MV reprojection is no better than zero motion"
    return text


# --------------------------------------------------------------------------------------
# Visualisation
# --------------------------------------------------------------------------------------
def hsv_to_rgb(h, s, v):
    hh = h * 6.0
    i = np.floor(hh).astype(np.int64) % 6
    f = hh - np.floor(hh)
    p = v * (1 - s)
    q = v * (1 - f * s)
    t = v * (1 - (1 - f) * s)
    r = np.choose(i, [v, q, p, p, t, v])
    g = np.choose(i, [t, v, v, q, p, p])
    b = np.choose(i, [p, p, t, v, v, q])
    return np.stack([r, g, b], axis=-1)


def to_u8(rgb01):
    return np.clip(np.nan_to_num(rgb01, nan=0.0) * 255.0 + 0.5, 0, 255).astype(np.uint8)


def mv_visualization(mv_px, full_px=4.0):
    mag = np.hypot(mv_px[..., 0], mv_px[..., 1])
    hue = (np.arctan2(mv_px[..., 1], mv_px[..., 0]) / (2 * math.pi)) % 1.0
    val = np.clip(mag / full_px, 0.0, 1.0)
    return to_u8(hsv_to_rgb(hue.astype(np.float32), np.ones_like(val), val))


def outlines(labels):
    edge = np.zeros(labels.shape, dtype=bool)
    edge[:, :-1] |= labels[:, :-1] != labels[:, 1:]
    edge[:-1, :] |= labels[:-1, :] != labels[1:, :]
    edge[:, 1:] |= labels[:, 1:] != labels[:, :-1]
    edge[1:, :] |= labels[1:, :] != labels[:-1, :]
    return edge


def error_heatmap(base_rgb01, err_blk, status, blk_labels, labels, hc, wc):
    h, w = labels.shape
    out = base_rgb01.copy() * 0.6
    t = np.clip(np.nan_to_num(err_blk, nan=0.0) / 2.0, 0.0, 1.0)
    heat = np.stack([t, 1.0 - np.abs(2 * t - 1.0), 1.0 - t], axis=-1)
    ok = (status == ST_OK) & (blk_labels >= 0)
    heat[~ok] = 0.3
    heat_full = np.repeat(np.repeat(heat, BLOCK, axis=0), BLOCK, axis=1)
    out[:hc, :wc] = out[:hc, :wc] * 0.4 + heat_full * 0.6
    out = to_u8(out)
    e = outlines(labels)
    for rid, rgb in OUTLINE_RGB.items():
        out[e & (labels == rid)] = rgb
    return out


def photo_image(err_mv, err_zero, scale=4.0):
    def g(e):
        bad = ~np.isfinite(e)
        v = np.clip(np.where(bad, 0.0, e) * scale, 0.0, 1.0)
        rgb = np.repeat(v[..., None], 3, axis=2)
        rgb[bad] = (0.25, 0.0, 0.25)
        return to_u8(rgb)
    left, right = g(err_mv), g(err_zero)
    sep = np.full((left.shape[0], 4, 3), 255, dtype=np.uint8)
    return np.concatenate([left, sep, right], axis=1)


# --------------------------------------------------------------------------------------
# Pair analysis
# --------------------------------------------------------------------------------------
def analyze_pair(prev, cur, radius, out_dir):
    h, w = cur.shape
    jk, jp = jitter_of(cur.frame), jitter_of(prev.frame)
    delta = -jk + jp
    mv_px = np.empty((h, w, 2), dtype=np.float32)
    mv_px[..., 0] = cur.mv[..., 0] * w
    mv_px[..., 1] = cur.mv[..., 1] * h

    # (a) jitter-compensated reprojection of the previous luminance
    xs = np.arange(w, dtype=np.float32)[None, :] + np.float32(0.5 + delta[0] - 0.5)
    ys = np.arange(h, dtype=np.float32)[:, None] + np.float32(0.5 + delta[1] - 0.5)
    zeros = np.zeros((h, w), dtype=np.float32)
    fx0 = xs + zeros       # array-space column for zero MV (x - j_k + j_(k-1) - 0.5)
    fy0 = ys + zeros
    err_mv = np.abs(cur.lum - bilinear(prev.lum, fx0 - mv_px[..., 0], fy0 - mv_px[..., 1]))
    err_zero = np.abs(cur.lum - bilinear(prev.lum, fx0, fy0))

    # (b) empirical motion per block
    shift, status = block_match(cur.lum, prev.lum, radius)
    by, bx = status.shape
    hc, wc = by * BLOCK, bx * BLOCK
    mv_blk = mv_px[:hc, :wc].reshape(by, BLOCK, bx, BLOCK, 2).mean(axis=(1, 3))
    emp_raw = -shift
    emp = emp_raw + delta.astype(np.float32)
    diff = emp - mv_blk
    err_blk = np.hypot(diff[..., 0], diff[..., 1])
    err_blk[status != ST_OK] = np.nan
    blk_lab = block_labels(cur.labels, by, bx)

    # (c) per-region accumulators
    accs = {}
    for rid, name in enumerate(REGION_NAMES):
        acc = RegionAcc()
        sel = blk_lab == rid
        acc.blocks_total = int(sel.sum())
        acc.lowtex = int((sel & (status == ST_LOWTEX)).sum())
        acc.poor = int((sel & (status == ST_POOR)).sum())
        acc.border = int((sel & (status == ST_BORDER)).sum())
        ok = sel & (status == ST_OK)
        k = int(ok.sum())
        if k:
            acc.raw.append(emp_raw[ok].astype(np.float64))
            acc.delta.append(np.tile(delta, (k, 1)))
            acc.mvb.append(mv_blk[ok].astype(np.float64))
        pm = (cur.labels == rid) & np.isfinite(err_mv)
        acc.pixels = int(pm.sum())
        if acc.pixels:
            acc.photo_mv.append(float(np.median(err_mv[pm])))
            acc.photo_zero.append(float(np.median(err_zero[pm])))
        accs[name] = acc

    # images
    tag = f"pair{prev.index:03d}-{cur.index:03d}"
    base = tonemapped_rgb(cur.color)
    write_png(os.path.join(out_dir, tag + "_main_color.png"), to_u8(base))
    write_png(os.path.join(out_dir, tag + "_mv.png"), mv_visualization(mv_px))
    write_png(os.path.join(out_dir, tag + "_mv_error.png"),
              error_heatmap(base, err_blk, status, blk_lab, cur.labels, hc, wc))
    write_png(os.path.join(out_dir, tag + "_photo_error.png"), photo_image(err_mv, err_zero))

    return accs, {"status": "ok", "prev": prev.index, "cur": cur.index,
                  "jitterPrev": jp.tolist(), "jitterCur": jk.tolist(),
                  "images": [tag + s for s in ("_main_color.png", "_mv.png", "_mv_error.png", "_photo_error.png")]}


# --------------------------------------------------------------------------------------
# DLSS and optic checks
# --------------------------------------------------------------------------------------
def _corr(a, b):
    a = a.astype(np.float64) - float(a.mean())
    b = b.astype(np.float64) - float(b.mean())
    den = math.sqrt(float((a * a).sum()) * float((b * b).sum()))
    return float((a * b).sum() / den) if den > 1e-20 else float("nan")


def describe_scale(s, dim):
    sign = "negated " if s < 0 else ""
    a = abs(s)
    if abs(a - 1.0) < 0.1:
        return sign + "same scale as main_motion (UV units)"
    if abs(a - dim) / dim < 0.1:
        return sign + f"pixel units (x{dim})"
    if abs(a - 2.0) < 0.2:
        return sign + "NDC-like (x2)"
    if abs(a - 0.5) < 0.05:
        return sign + "half scale"
    return sign + f"scale x{a:.4g}"


def check_dlss_motion(main_mv, dl_mv):
    h, w = main_mv.shape[:2]
    d = fit_size(dl_mv[..., :2], h, w)
    m_px = main_mv[..., :2] * np.array([w, h], dtype=np.float32)
    mask = np.hypot(m_px[..., 0], m_px[..., 1]) > MOVING_PX
    n = int(mask.sum())
    res = {"sizeMain": [w, h], "sizeDlss": [int(dl_mv.shape[1]), int(dl_mv.shape[0])], "movingPixels": n}
    if n < 200:
        res["status"] = "inconclusive (too little motion in the frame)"
        res["rowFlipDetected"] = None
        return res
    cands = {}
    m = main_mv[..., :2][mask].astype(np.float64)
    for flip in (False, True):
        dd = d[::-1] if flip else d
        a = dd[mask].astype(np.float64)
        corr = [[_corr(a[:, i], m[:, j]) for j in range(2)] for i in range(2)]
        score = abs(nan0(corr[0][0])) + abs(nan0(corr[1][1]))
        slope = [float((a[:, i] * m[:, i]).sum() / max(float((m[:, i] ** 2).sum()), 1e-30)) for i in range(2)]
        diff = (a - m) * np.array([w, h])
        cands[flip] = (score, corr, slope, float(np.median(np.hypot(diff[:, 0], diff[:, 1]))))
    flip = cands[True][0] > cands[False][0] + 0.02
    score, corr, slope, mad = cands[flip]
    res.update({
        "status": "ok",
        "rowFlipDetected": bool(flip),
        "correlation": corr,                       # [dlss comp][main comp] after the detected flip
        "slope": slope,                            # dlss_i ~ slope_i * main_i
        "scaleX": describe_scale(slope[0], w),
        "scaleY": describe_scale(slope[1], h),
        "channelsSwapped": bool(abs(nan0(corr[0][1])) > abs(nan0(corr[0][0])) and abs(nan0(corr[1][0])) > abs(nan0(corr[1][1]))),
        "medianAbsDiffPxUnscaled": mad,
        "scoreNoFlip": cands[False][0],
        "scoreFlip": cands[True][0],
    })
    return res


def check_dlss_depth(main_depth, dl_depth):
    h, w = main_depth.shape[:2]
    md = main_depth[..., 0]
    dd0 = fit_size(dl_depth[..., :1], h, w)[..., 0]
    best = None
    for flip in (False, True):
        dd = dd0[::-1] if flip else dd0
        c = _corr(md.ravel(), dd.ravel())
        mad = float(np.nanmedian(np.abs(md - dd)))
        if best is None or abs(nan0(c)) > abs(nan0(best["correlation"])) + 0.01:
            var = float(np.var(md.astype(np.float64)))
            slope = float(np.cov(md.ravel().astype(np.float64), dd.ravel().astype(np.float64))[0, 1] / var) if var > 1e-30 else float("nan")
            best = {"rowFlipDetected": flip, "correlation": c, "medianAbsDiff": mad, "slope": slope}
    c = nan0(best["correlation"])
    if c > 0.99 and best["medianAbsDiff"] < 1e-3:
        best["status"] = "identical to main_depth"
    elif c > 0.9:
        best["status"] = "similar to main_depth (differs in encoding/precision)"
    elif c < -0.9:
        best["status"] = "inverted relative to main_depth (reversed-Z mismatch)"
    else:
        best["status"] = "does not match main_depth"
    best["sizeDlss"] = [int(dl_depth.shape[1]), int(dl_depth.shape[0])]
    return best


def check_dlss_color(main_color, dl_color):
    h, w = main_color.shape[:2]
    ml = tonemapped_luminance(main_color)
    dc = fit_size(dl_color, h, w)
    dl = tonemapped_luminance(dc)
    best = None
    for flip in (False, True):
        dd = dl[::-1] if flip else dl
        c = _corr(ml.ravel(), dd.ravel())
        mad = float(np.nanmedian(np.abs(ml - dd)))
        if best is None or nan0(c) > nan0(best["correlation"]) + 0.01:
            best = {"rowFlipDetected": flip, "correlation": c, "medianAbsDiffTonemapped": mad}
    rm = float(np.mean(main_color[..., :3]))
    rd = float(np.mean(dc[..., :3]))
    best["meanRatioDlssOverMain"] = rd / rm if abs(rm) > 1e-12 else float("nan")
    c = nan0(best["correlation"])
    best["status"] = ("identical to main_color" if c > 0.999 and best["medianAbsDiffTonemapped"] < 2e-3
                      else "similar to main_color" if c > 0.9 else "does not match main_color")
    best["sizeDlss"] = [int(dl_color.shape[1]), int(dl_color.shape[0])]
    return best


def check_dlss(cap, fd):
    dm = cap.load(fd.frame, "dlss_motion")
    dd = cap.load(fd.frame, "dlss_depth")
    dc = cap.load(fd.frame, "dlss_color")
    if dm is None and dd is None and dc is None:
        return None
    res = {"frame": fd.index}
    if dm is not None:
        res["motion"] = check_dlss_motion(fd.mv, dm)
    if dd is not None:
        res["depth"] = check_dlss_depth(fd.depth_raw, dd)
    if dc is not None:
        res["color"] = check_dlss_color(fd.color, dc)
    for key in ("dlssMvScale", "swapDlssUpDown", "dlssNotes"):
        if key in fd.frame:
            res[key] = fd.frame[key]
    return res


def check_optic(cap, fd):
    om = cap.load(fd.frame, "optic_motion")
    if om is None:
        return None
    ol = fd.frame.get("opticLock")
    res = {"frame": fd.index}
    if not ol or "og" not in ol or "ogPrev" not in ol:
        res["status"] = "optic_motion present but opticLock is null / lacks og, ogPrev"
        return res
    nh, nw = om.shape[:2]
    h, w = fd.shape
    og = np.array(ol["og"], dtype=np.float64)
    ogp = np.array(ol["ogPrev"], dtype=np.float64)
    ogi = np.round(og).astype(np.int64)
    rows, cols = np.nonzero(fd.labels == 2)
    tc, tr = cols - ogi[0], rows - ogi[1]
    inb = (tc >= 0) & (tc < nw) & (tr >= 0) & (tr < nh)
    rows, cols, tc, tr = rows[inb], cols[inb], tc[inb], tr[inb]
    res["discontinuity"] = bool(ol.get("discontinuity", False))
    res["pixels"] = int(len(rows))
    if len(rows) < 50:
        res["status"] = "inconclusive (too few disc pixels inside the optic texture)"
        return res
    omv = om[tr, tc, :2].astype(np.float64) * np.array([nw, nh], dtype=np.float64)
    main = fd.mv[rows, cols].astype(np.float64) * np.array([w, h], dtype=np.float64)
    expected = omv + (og - ogp)
    diff = main - expected
    err = np.hypot(diff[:, 0], diff[:, 1])
    diff0 = main - omv
    err0 = np.hypot(diff0[:, 0], diff0[:, 1])
    res.update({
        "medianErrorPx": float(np.median(err)),
        "p95ErrorPx": float(np.percentile(err, 95)),
        "medianSignedErrorPx": [float(np.median(diff[:, 0])), float(np.median(diff[:, 1]))],
        "medianErrorWithoutOgTermPx": float(np.median(err0)),
        "ogMinusOgPrev": (og - ogp).tolist(),
        "medianMainMvPx": [float(np.median(main[:, 0])), float(np.median(main[:, 1]))],
        "medianExpectedMvPx": [float(np.median(expected[:, 0])), float(np.median(expected[:, 1]))],
    })
    if res["medianErrorPx"] <= MV_TOL_PX:
        res["status"] = "main_motion in the disc matches optic_motion*n + (og - ogPrev)"
    else:
        res["status"] = (f"main_motion in the disc differs from optic_motion*n + (og - ogPrev) by "
                         f"{res['medianErrorPx']:.2f} px (median)")
    return res


# --------------------------------------------------------------------------------------
# FSR3 internals (fsr3_* textures and frame.fsr3)
# --------------------------------------------------------------------------------------
FSR3_TEXTURES = ("fsr3_color", "fsr3_before_alpha", "fsr3_after_alpha", "fsr3_reactive", "fsr3_dilated_reactive",
                 "fsr3_dilated_motion", "fsr3_dilated_depth", "fsr3_prepared_color", "fsr3_lock_status", "fsr3_upscaled")
FSR3_MV_SEARCH_PX = 32        # integer shifts tried between fsr3_dilated_motion and main_motion (+- this many px)
FSR3_MV_SURROUND_PX = 48      # the scope_surround region reaches this far past the disc radius
FSR3_MV_MIN_PIXELS = 400      # fewer masked pixels than this -> inconclusive
FSR3_MV_MIN_STD_PX = 0.01     # std of the main MV magnitude in a region below this -> no structure to align on
FSR3_MV_MIN_CORR = 0.5        # best normalised correlation below this -> no structural match
FSR3_MV_ALIGNED_PX = 1        # best shift within this many px on both axes counts as aligned
FSR3_MV_ZERO_TIE = 0.01       # a best correlation within this of the zero-shift one is reported as zero shift
FSR3_ALIGN_MIN_CORR = 0.6     # snapshot hypotheses: best correlation below this -> neither matches
FSR3_ALIGN_MARGIN = 0.05      # the winning hypothesis must lead by this much
FSR3_REACTIVE_ON = 0.5        # a mask value above this counts as reactive
ALPHA_DIFF_VIS = 10.0         # |after - before| (tonemapped luminance) is white at 1 / ALPHA_DIFF_VIS
FLICKER_VIS = 10.0            # |dL| between consecutive upscaled frames is white at 1 / FLICKER_VIS
FSR3_TABLE_MAX_ROWS = 40      # per-frame / per-pair rows listed in summary.md (the full series is in summary.json)


class Fsr3Frame:
    """Per-frame FSR3 result: `info` (serialisable) plus the luminance planes kept for the next frame's stability pair."""


def has_fsr3(frame):
    return bool(frame.get("fsr3")) or any(Capture.texture_info(frame, n) is not None for n in FSR3_TEXTURES)


def _finite(x):
    return x is not None and math.isfinite(x)


def _finite_median(vals):
    vals = [v for v in vals if _finite(v)]
    return float(np.median(vals)) if vals else None


def _gray_rgb(v01):
    g = to_u8(np.clip(np.nan_to_num(v01, nan=0.0), 0.0, 1.0))
    return np.repeat(g[..., None], 3, axis=2)


def area_downscale(arr, h, w):
    """Box-filter resize of (h0, w0, ...) down to (h, w, ...)."""
    h0, w0 = arr.shape[:2]
    if (h0, w0) == (h, w):
        return arr
    re = (np.arange(h + 1) * h0) // h
    ce = (np.arange(w + 1) * w0) // w
    a = np.add.reduceat(arr.astype(np.float64), re[:-1], axis=0)
    a = np.add.reduceat(a, ce[:-1], axis=1)
    cnt = (np.diff(re)[:, None] * np.diff(ce)[None, :]).astype(np.float64)
    return (a / cnt.reshape(cnt.shape + (1,) * (arr.ndim - 2))).astype(np.float32)


def fsr3_miniature_scale(frame):
    """((sx, sy), source): the scale of the frame inside an output-sized target sampled over its full UV range."""
    m = frame.get("fsr3") or {}
    rs, ds = m.get("renderSize"), m.get("displaySize")
    if isinstance(rs, (list, tuple)) and isinstance(ds, (list, tuple)) and len(rs) == 2 and len(ds) == 2 and ds[0] and ds[1]:
        return (rs[0] / ds[0], rs[1] / ds[1]), "fsr3.renderSize / displaySize"
    r = frame.get("ssRatio")
    if r:
        return (float(r), float(r)), "frame ssRatio"
    return (1.0, 1.0), "none (1:1)"


def snapshot_alignment(ref, snap, ss):
    """Does `snap` match `ref` 1:1, or hold a miniature of it (scale ss, anchored at the origin = row 0 / column 0)?
    ref, snap: (h, w) tonemapped luminance on the same grid. Correlations are Pearson; the miniature hypothesis compares the
    snapshot's lower-left (wm, hm) crop with a box-filtered copy of ref."""
    h, w = ref.shape
    hm, wm = int(round(h * ss[1])), int(round(w * ss[0]))
    res = {"correlation1to1": _corr(ref, snap), "medianAbsDiff1to1": float(np.median(np.abs(ref - snap))),
           "miniatureSize": [wm, hm], "correlationMiniature": float("nan"), "medianAbsDiffMiniature": float("nan"),
           "meanInsideMiniature": float("nan"), "meanOutsideMiniature": float("nan"), "snapshotStd": float(snap.std())}
    if 8 <= hm < h - 1 and 8 <= wm < w - 1:
        crop = snap[:hm, :wm]
        small = area_downscale(ref, hm, wm)
        res["correlationMiniature"] = _corr(small, crop)
        res["medianAbsDiffMiniature"] = float(np.median(np.abs(small - crop)))
        res["meanInsideMiniature"] = float(crop.mean())
        res["meanOutsideMiniature"] = float((snap.sum(dtype=np.float64) - crop.sum(dtype=np.float64)) / (h * w - hm * wm))
    c1, cm = nan0(res["correlation1to1"]), nan0(res["correlationMiniature"])
    if res["snapshotStd"] < 1e-6:
        res["winner"] = "constant snapshot"
    elif max(c1, cm) < FSR3_ALIGN_MIN_CORR:
        res["winner"] = "neither"
    elif c1 >= cm + FSR3_ALIGN_MARGIN:
        res["winner"] = "1:1"
    elif cm >= c1 + FSR3_ALIGN_MARGIN:
        res["winner"] = "miniature"
    else:
        res["winner"] = "ambiguous"
    return res


def region_plane_stats(masks, planes):
    """Per region: pixel count and, per plane (array, threshold or None), the mean and the fraction above the threshold."""
    out = {}
    nan = float("nan")
    for rname, mask in masks.items():
        n = int(mask.sum())
        r = {"pixels": n}
        for key, (arr, thr) in planes.items():
            v = arr[mask] if n else None
            r[key + "Mean"] = float(v.mean()) if n else nan
            r[key + "Frac"] = float((v > thr).mean()) if n and thr is not None else nan
        out[rname] = r
    return out


def masked_shift_search(m, d, mask, radius):
    """Normalised cross-correlation of m(x) with d(x + s) over the masked pixels for every integer s in +-radius (FFT).
    The mask must keep x + s inside the image. Returns the best shift (sx, sy; array axes: +x right, +y up in Unity row
    order) and correlations; inconclusive when either image has no structure under the mask."""
    n = int(mask.sum())
    out = {"pixels": n}
    if n < FSR3_MV_MIN_PIXELS:
        out["status"] = f"inconclusive (region has {n} usable pixels)"
        return out
    mk = mask.astype(np.float64)
    mm = m * mk
    sm = float(mm.sum())
    var_m = float((m * mm).sum()) - sm * sm / n
    std_m = math.sqrt(max(var_m, 0.0) / n)
    out["meanMainMagnitudePx"] = sm / n
    out["stdMainMagnitudePx"] = std_m
    if std_m < FSR3_MV_MIN_STD_PX:
        out["status"] = f"inconclusive (main MV magnitude has no structure here: std {std_m:.4f} px)"
        return out
    h, w = m.shape
    fm, fmm = np.fft.rfft2(mk), np.fft.rfft2(mm)
    fd, fd2 = np.fft.rfft2(d), np.fft.rfft2(d * d)

    def cc(fa, fb):
        return np.fft.irfft2(np.conj(fa) * fb, s=(h, w))

    sd, sd2, smd = cc(fm, fd), cc(fm, fd2), cc(fmm, fd)
    var_d = sd2 - sd * sd / n
    with np.errstate(all="ignore"):
        ncc = (smd - sm * sd / n) / np.sqrt(var_m * var_d)
    ncc[~(var_d > 1e-9 * np.maximum(sd2, 1e-30))] = np.nan
    r = int(min(radius, (min(h, w) - 1) // 2))
    win = np.roll(ncc, (r, r), axis=(0, 1))[:2 * r + 1, :2 * r + 1]
    if not np.isfinite(win).any():
        out["status"] = "inconclusive (dilated MV magnitude has no structure under the mask)"
        return out
    iy, ix = divmod(int(np.nanargmax(win)), 2 * r + 1)
    best, zero = float(win[iy, ix]), float(win[r, r])
    sx, sy = ix - r, iy - r
    if np.isfinite(zero) and best - zero < FSR3_MV_ZERO_TIE:
        sx, sy = 0, 0
    out.update({"status": "ok", "bestShiftPx": [sx, sy], "bestCorr": best, "zeroShiftCorr": zero, "searchRadiusPx": r})
    if best < FSR3_MV_MIN_CORR:
        out["verdict"] = f"no structural match (best corr {best:.2f} at ({sx:+d}, {sy:+d}), {zero:.2f} at zero)"
    elif abs(sx) <= FSR3_MV_ALIGNED_PX and abs(sy) <= FSR3_MV_ALIGNED_PX:
        out["verdict"] = f"aligned (best shift ({sx:+d}, {sy:+d}) px, corr {best:.2f}, {zero:.2f} at zero)"
    else:
        words = [f"{abs(sx)} px {'left' if sx < 0 else 'right'}" if sx else "", f"{abs(sy)} px {'up' if sy > 0 else 'down'}" if sy else ""]
        out["verdict"] = (f"dilated MVs displaced by ({sx:+d}, {sy:+d}) px = {', '.join(t for t in words if t)} of main_motion "
                          f"(corr {best:.2f}, {zero:.2f} at zero)")
    return out


def fsr3_motion_check(fd, dil, ss):
    """fsr3_dilated_motion against main_motion: scale / sign (whole frame and per region), the integer shift that aligns the
    MV magnitudes (dilated(x + s) ~ main(x)) per region and around the disc, and the miniature hypothesis for the MV image."""
    h, w = fd.shape
    res = {"sizeDilated": [int(dil.shape[1]), int(dil.shape[0])]}
    scale = check_dlss_motion(fd.mv, dil)
    res["scale"] = scale
    flip = bool(scale.get("rowFlipDetected"))
    d = np.nan_to_num(fit_size(dil[..., :2], h, w), nan=0.0, posinf=0.0, neginf=0.0)
    if flip:
        d = d[::-1]
    mag_main = np.hypot(fd.mv[..., 0] * w, fd.mv[..., 1] * h).astype(np.float64)
    mag_dil = np.hypot(d[..., 0], d[..., 1]).astype(np.float64)
    moving = mag_main > MOVING_PX

    slopes = {}
    for rid, name in enumerate(REGION_NAMES):
        sel = (fd.labels == rid) & moving
        n = int(sel.sum())
        if n < 50:
            slopes[name] = {"pixels": n, "status": "inconclusive (too little motion)"}
            continue
        m, a = fd.mv[sel].astype(np.float64), d[sel].astype(np.float64)
        slope = [float((a[:, i] * m[:, i]).sum() / max(float((m[:, i] ** 2).sum()), 1e-30)) for i in range(2)]
        slopes[name] = {"pixels": n, "status": "ok", "slope": slope,
                        "correlation": [_corr(a[:, i], m[:, i]) for i in range(2)],
                        "scaleX": describe_scale(slope[0], w), "scaleY": describe_scale(slope[1], h)}
    res["slopes"] = slopes

    r = FSR3_MV_SEARCH_PX
    interior = np.zeros((h, w), dtype=bool)
    interior[r:h - r, r:w - r] = True
    masks = {"near": fd.labels == 1, "world": fd.labels == 0, "all": np.ones((h, w), dtype=bool)}
    geo = disc_geometry(fd.frame, h, w)
    if geo is not None:
        masks = {"scope_surround": geo[0] < geo[1] + FSR3_MV_SURROUND_PX, **masks}
    res["offsets"] = {name: masked_shift_search(mag_main, mag_dil, mask & interior, r) for name, mask in masks.items()}
    if geo is None:
        res["offsets"]["scope_surround"] = {"pixels": 0, "status": "inconclusive (no Optic Lock disc in this frame)"}
    res["alignment"] = snapshot_alignment(mag_main.astype(np.float32), mag_dil.astype(np.float32), ss)
    return res


def flicker_stats(lum_cur, lum_prev, labels):
    """Mean |dL| between consecutive frames, mean gradient magnitude of the current frame and their quotient, per region
    (disc, rim, near, world) and for `outside` (world + near). Returns (stats, |dL| plane)."""
    diff = np.abs(lum_cur - lum_prev)
    gy, gx = np.gradient(lum_cur)
    grad = np.hypot(gx, gy)
    groups = {name: labels == REGION_NAMES.index(name) for name in REPORT_ORDER}
    groups["outside"] = labels <= 1
    nan = float("nan")
    out = {}
    for name, mask in groups.items():
        n = int(mask.sum())
        md = float(diff[mask].mean()) if n else nan
        mg = float(grad[mask].mean()) if n else nan
        out[name] = {"pixels": n, "meanAbsDL": md, "meanGrad": mg, "normalised": md / mg if n and mg > 1e-9 else nan}
    return out, diff


def flicker_ratio(regions):
    """(normalised, raw) flicker of the disc divided by that of the outside."""
    d, o = regions["scope_disc"], regions["outside"]
    norm = d["normalised"] / o["normalised"] if _finite(d["normalised"]) and _finite(o["normalised"]) and o["normalised"] > 1e-12 else float("nan")
    raw = d["meanAbsDL"] / o["meanAbsDL"] if _finite(d["meanAbsDL"]) and _finite(o["meanAbsDL"]) and o["meanAbsDL"] > 1e-12 else float("nan")
    return norm, raw


def _flicker_image(diff, labels):
    out = _gray_rgb(diff * FLICKER_VIS)
    e = outlines(labels)
    for rid, rgb in OUTLINE_RGB.items():
        out[e & (labels == rid)] = rgb
    return out


def analyze_fsr3_frame(cap, fd, out_dir):
    """All single-frame FSR3 checks of one frame. Returns an Fsr3Frame (`info` is the serialisable result)."""
    frame = fd.frame
    h, w = fd.shape
    meta = frame.get("fsr3")
    ss, ss_source = fsr3_miniature_scale(frame)
    tag = f"fsr3_f{fd.index:03d}"
    thr = float((meta or {}).get("reactiveThreshold") or (0.05 if frame.get("opticLock") else 0.2))
    info = {"frame": fd.index, "fsr3": meta, "notes": frame.get("notes"), "frameJitterPixels": frame.get("jitterPixels"),
            "miniatureScale": [ss[0], ss[1]], "miniatureScaleSource": ss_source, "reactiveThreshold": thr,
            "textures": {}, "alignment": {}, "images": []}
    for n in FSR3_TEXTURES:
        ti = Capture.texture_info(frame, n)
        if ti is not None:
            info["textures"][n] = [int(ti["width"]), int(ti["height"]), int(ti["channels"])]

    def image(name, rgb):
        fname = f"{tag}_{name}.png"
        write_png(os.path.join(out_dir, fname), rgb)
        info["images"].append(fname)

    planes = {}
    reactive = cap.load(frame, "fsr3_reactive")
    if reactive is not None:
        r = fit_size(reactive, h, w)[..., 0]
        planes["reactive"] = (r, FSR3_REACTIVE_ON)
        info["reactiveMiniature"] = reactive_miniature_share(r, ss)
        image("reactive", _gray_rgb(r))
    dreact = cap.load(frame, "fsr3_dilated_reactive")
    if dreact is not None:
        dr = fit_size(dreact, h, w)
        for c in range(min(2, dr.shape[2])):
            planes[f"dilatedReactive{c}"] = (dr[..., c], FSR3_REACTIVE_ON)
            image(f"dilated_reactive_ch{c}", _gray_rgb(dr[..., c]))
    before, after = cap.load(frame, "fsr3_before_alpha"), cap.load(frame, "fsr3_after_alpha")
    if before is not None and after is not None:
        b, a = fit_size(before, h, w), fit_size(after, h, w)
        dl = np.abs(np.nan_to_num(tonemapped_luminance(a)) - np.nan_to_num(tonemapped_luminance(b)))
        planes["alphaLumDiff"] = (dl, None)
        planes["alphaMaxDelta"] = (np.abs(np.nan_to_num(a[..., :3]) - np.nan_to_num(b[..., :3])).max(axis=2), thr)
        image("alpha_diff", _gray_rgb(dl * ALPHA_DIFF_VIS))
    masks = {name: fd.labels == REGION_NAMES.index(name) for name in REPORT_ORDER}
    info["regions"] = region_plane_stats(masks, planes)

    ref = fd.lum
    color = cap.load(frame, "fsr3_color")
    for key, arr in (("afterAlpha", after), ("beforeAlpha", before), ("color", color)):
        if arr is not None:
            info["alignment"][key] = snapshot_alignment(ref, np.nan_to_num(tonemapped_luminance(fit_size(arr, h, w))), ss)
    if color is not None:
        info["colorCheck"] = check_dlss_color(fd.color, color)
    prepared = cap.load(frame, "fsr3_prepared_color")
    if prepared is not None:
        info["preparedColorCheck"] = check_dlss_color(fd.color, prepared)
    ddepth = cap.load(frame, "fsr3_dilated_depth")
    if ddepth is not None:
        info["dilatedDepthCheck"] = check_dlss_depth(fd.depth_raw, ddepth)
    dmotion = cap.load(frame, "fsr3_dilated_motion")
    if dmotion is not None:
        info["motion"] = fsr3_motion_check(fd, dmotion, ss)
        info["alignment"]["dilatedMotion"] = info["motion"].pop("alignment")
    lock = cap.load(frame, "fsr3_lock_status")
    if lock is not None:
        lab = fit_size(fd.labels, lock.shape[0], lock.shape[1])
        info["lockStatus"] = {}
        for name in REPORT_ORDER:
            sel = lab == REGION_NAMES.index(name)
            info["lockStatus"][name] = {"pixels": int(sel.sum()),
                                        **{f"ch{c}Mean": float(lock[..., c][sel].mean()) if sel.any() else float("nan")
                                           for c in range(min(2, lock.shape[2]))}}

    f3 = Fsr3Frame()
    f3.info = info
    f3.index = fd.index
    f3.planes = {}
    for key, name in (("upscaled", "fsr3_upscaled"), ("outputHdr", "output_hdr")):
        arr = cap.load(frame, name)
        if arr is None:
            continue
        lum = np.nan_to_num(tonemapped_luminance(arr))
        f3.planes[key] = (lum, fit_size(fd.labels, lum.shape[0], lum.shape[1]))
        info["textures"].setdefault(name, [int(arr.shape[1]), int(arr.shape[0]), int(arr.shape[2])])
    return f3


def reactive_miniature_share(reactive, ss):
    """Share of the reactive mask's total value that lies inside the origin-anchored miniature rectangle, and its area share."""
    h, w = reactive.shape
    hm, wm = int(round(h * ss[1])), int(round(w * ss[0]))
    total = float(reactive.sum(dtype=np.float64))
    inside = float(reactive[:hm, :wm].sum(dtype=np.float64))
    return {"rectSize": [wm, hm], "shareInside": inside / total if total > 0 else float("nan"), "areaShare": hm * wm / (h * w)}


def fsr3_pair(prev, cur, out_dir):
    """Frame-to-frame stability of the upscaled output and of output_hdr, disc against outside."""
    res = {"prev": prev.index, "cur": cur.index, "images": []}
    for key, tagname in (("upscaled", "fsr3_upscaled"), ("outputHdr", "output_hdr")):
        if key not in prev.planes or key not in cur.planes:
            continue
        lp, _ = prev.planes[key]
        lc, labels = cur.planes[key]
        if lp.shape != lc.shape:
            continue
        stats, diff = flicker_stats(lc, lp, labels)
        norm, raw = flicker_ratio(stats)
        res[key] = {"size": [int(lc.shape[1]), int(lc.shape[0])], "regions": stats, "ratioNormalised": norm, "ratioRaw": raw}
        fname = f"fsr3_pair{prev.index:03d}-{cur.index:03d}_{tagname}_dl.png"
        write_png(os.path.join(out_dir, fname), _flicker_image(diff, labels))
        res["images"].append(fname)
    return res if len(res) > 3 else None


def _counts(values):
    out = {}
    for v in values:
        out[v] = out.get(v, 0) + 1
    return out


def _top(counts):
    return max(counts, key=counts.get) if counts else None


def summarize_fsr3(frames, pairs):
    """Aggregate the per-frame / per-pair FSR3 results; {"present": False} when no frame carried FSR3 data."""
    if not frames:
        return {"present": False}
    agg = {"present": True, "frames": frames, "pairs": pairs}

    keys = sorted({k for f in frames for r in (f.get("regions") or {}).values() for k in r if k != "pixels"})
    regions = {}
    for name in REPORT_ORDER:
        rows = [f["regions"][name] for f in frames if name in (f.get("regions") or {})]
        entry = {"pixels": _finite_median([r["pixels"] for r in rows])}
        for k in keys:
            num = sum(r[k] * r["pixels"] for r in rows if k in r and _finite(r[k]) and r["pixels"])
            den = sum(r["pixels"] for r in rows if k in r and _finite(r[k]) and r["pixels"])
            entry[k] = num / den if den else float("nan")
        regions[name] = entry
    agg["regions"] = regions

    align = {}
    for key in sorted({k for f in frames for k in f["alignment"]}):
        rows = [f["alignment"][key] for f in frames if key in f["alignment"]]
        winners = _counts([r["winner"] for r in rows])
        align[key] = {"frames": len(rows), "medianCorr1to1": _finite_median([r["correlation1to1"] for r in rows]),
                      "medianCorrMiniature": _finite_median([r["correlationMiniature"] for r in rows]),
                      "winners": winners, "verdict": _top(winners)}
    agg["alignment"] = align
    shares = [f["reactiveMiniature"] for f in frames if "reactiveMiniature" in f]
    agg["reactiveMiniature"] = ({"medianShareInside": _finite_median([s["shareInside"] for s in shares]),
                                 "areaShare": shares[0]["areaShare"], "rectSize": shares[0]["rectSize"]} if shares else None)

    checks = {}
    for key in ("colorCheck", "preparedColorCheck", "dilatedDepthCheck"):
        rows = [f[key] for f in frames if key in f]
        if rows:
            st = _counts([r["status"] for r in rows])
            checks[key] = {"frames": len(rows), "statuses": st, "verdict": _top(st),
                           "medianCorrelation": _finite_median([r["correlation"] for r in rows])}
    agg["checks"] = checks

    motion = [f["motion"] for f in frames if "motion" in f]
    mv = {"frames": len(motion)}
    if motion:
        scales = [m["scale"] for m in motion]
        mv["scaleStatuses"] = _counts([m.get("status", "n/a") for m in scales])
        mv["rowFlipFrames"] = sum(1 for m in scales if m.get("rowFlipDetected"))
        mv["slopes"] = {}
        for name in REPORT_ORDER:
            rows = [m["slopes"][name] for m in motion if m["slopes"][name].get("status") == "ok"]
            if rows:
                sx, sy = [_finite_median([r["slope"][i] for r in rows]) for i in range(2)]
                dims = motion[0]["scale"].get("sizeMain") or [1, 1]
                mv["slopes"][name] = {"frames": len(rows), "slope": [sx, sy], "scaleX": describe_scale(sx, dims[0]),
                                      "scaleY": describe_scale(sy, dims[1]),
                                      "medianCorr": [_finite_median([r["correlation"][i] for r in rows]) for i in range(2)]}
            else:
                mv["slopes"][name] = {"frames": 0}
        mv["offsets"] = {}
        for name in ("scope_surround", "near", "world", "all"):
            rows = [m["offsets"][name] for m in motion if m["offsets"].get(name, {}).get("status") == "ok"]
            conclusive = [r for r in rows if r["bestCorr"] >= FSR3_MV_MIN_CORR]
            entry = {"frames": len(motion), "framesWithStructure": len(rows), "framesMatched": len(conclusive)}
            if conclusive:
                shifts = [tuple(r["bestShiftPx"]) for r in conclusive]
                entry.update({"medianShiftPx": [_finite_median([s[0] for s in shifts]), _finite_median([s[1] for s in shifts])],
                              "shiftCounts": {f"({s[0]:+d}, {s[1]:+d})": c for s, c in _counts(shifts).items()},
                              "medianBestCorr": _finite_median([r["bestCorr"] for r in conclusive]),
                              "medianZeroShiftCorr": _finite_median([r["zeroShiftCorr"] for r in conclusive])})
                sx, sy = entry["medianShiftPx"]
                entry["verdict"] = (f"aligned (median shift ({sx:+.0f}, {sy:+.0f}) px)" if abs(sx) <= FSR3_MV_ALIGNED_PX
                                    and abs(sy) <= FSR3_MV_ALIGNED_PX else
                                    f"dilated MVs displaced by ({sx:+.0f}, {sy:+.0f}) px (negative x = left, positive y = up)")
            elif rows:
                entry["verdict"] = f"no structural match (best corr below {FSR3_MV_MIN_CORR})"
            else:
                entry["verdict"] = "inconclusive (no MV structure under the mask)"
            mv["offsets"][name] = entry
    agg["motion"] = mv

    stability = {}
    for key in ("upscaled", "outputHdr"):
        rows = [p[key] for p in pairs if key in p]
        if not rows:
            continue
        regs = {}
        for name in list(REPORT_ORDER) + ["outside"]:
            parts = [r["regions"][name] for r in rows if r["regions"][name]["pixels"] and _finite(r["regions"][name]["meanAbsDL"])
                     and _finite(r["regions"][name]["meanGrad"])]
            n = sum(p["pixels"] for p in parts)
            md = sum(p["meanAbsDL"] * p["pixels"] for p in parts) / n if n else float("nan")
            mg = sum(p["meanGrad"] * p["pixels"] for p in parts) / n if n else float("nan")
            regs[name] = {"pixels": n / len(rows), "meanAbsDL": md, "meanGrad": mg, "normalised": md / mg if n and mg > 1e-9 else float("nan")}
        norm, raw = flicker_ratio(regs)
        stability[key] = {"pairs": len(rows), "size": rows[0]["size"], "regions": regs, "ratioNormalised": norm, "ratioRaw": raw,
                          "medianPairRatioNormalised": _finite_median([r["ratioNormalised"] for r in rows])}
    agg["stability"] = stability
    return agg


def _list_str(v, digits=3):
    if not isinstance(v, (list, tuple)):
        return "n/a"
    return "(" + ", ".join(fmt(float(x), digits) if isinstance(x, float) else str(x) for x in v) + ")"


def _truncate_note(rows):
    return [f"(first {FSR3_TABLE_MAX_ROWS} of {len(rows)} listed; the rest is in summary.json)"] if len(rows) > FSR3_TABLE_MAX_ROWS else []


def fsr3_markdown(f):
    frames, pairs = f["frames"], f["pairs"]
    L = ["", "## FSR3 internals (fsr3_* textures)", "",
         f"{len(frames)} frames carry FSR3 data, {len(pairs)} consecutive pairs analysed. Render-size textures are read on the main "
         "pixel grid (same size as `main_*`), display-size ones are mapped with the main-grid region labels scaled "
         "(nearest neighbour). Per-frame detail and the PNGs (`fsr3_f*_*.png`, `fsr3_pair*_dl.png`) are next to this file.", ""]

    L += ["### Frame object (`fsr3`)", "",
          "| frame | renderSize | displaySize | jitter (fsr3, = -arg) | frame jitterPixels | jitterPhaseCount | opticOrCollimator | "
          "reactiveThreshold | externalCommandBuffer | frameNum | notes |", "|---|---|---|---|---|---|---|---|---|---|---|"]
    for fr in frames[:FSR3_TABLE_MAX_ROWS]:
        m = fr.get("fsr3") or {}
        note = (fr.get("notes") or "").replace("|", "/")
        L.append(f"| {fr['frame']} | {_list_str(m.get('renderSize'))} | {_list_str(m.get('displaySize'))} | "
                 f"{_list_str(m.get('jitter'), 4)} | {_list_str(fr.get('frameJitterPixels'), 4)} | {m.get('jitterPhaseCount', 'n/a')} | "
                 f"{m.get('opticOrCollimator', 'n/a')} | {m.get('reactiveThreshold', 'n/a')} | {m.get('externalCommandBuffer', 'n/a')} | "
                 f"{m.get('frameNum', 'n/a')} | {note or '-'} |" if m else
                 f"| {fr['frame']} | n/a (no `fsr3` object) | | | {_list_str(fr.get('frameJitterPixels'), 4)} | | | | | | {note or '-'} |")
    L += _truncate_note(frames)

    L += ["", "### Reactive masks per region (pixel-weighted mean over all frames)", "",
          "| region | pixels | reactive mean | reactive > 0.5 | dilated ch0 mean | ch0 > 0.5 | dilated ch1 mean | ch1 > 0.5 | "
          "mean abs(after - before) tonemapped lum | max-channel delta > threshold |", "|---|---|---|---|---|---|---|---|---|---|"]

    def reactive_row(label, r):
        return (f"| {label} | {fmt(r.get('pixels'), 0)} | {fmt(r.get('reactiveMean'), 3)} | {fmt(r.get('reactiveFrac'), 3)} | "
                f"{fmt(r.get('dilatedReactive0Mean'), 3)} | {fmt(r.get('dilatedReactive0Frac'), 3)} | "
                f"{fmt(r.get('dilatedReactive1Mean'), 3)} | {fmt(r.get('dilatedReactive1Frac'), 3)} | "
                f"{fmt(r.get('alphaLumDiffMean'), 4)} | {fmt(r.get('alphaMaxDeltaFrac'), 3)} |")

    for name in REPORT_ORDER:
        L.append(reactive_row(name, f["regions"][name]))
    L += ["", "Per frame:", "", "| frame | region | pixels | reactive mean | reactive > 0.5 | dilated ch0 mean | ch0 > 0.5 | ch1 mean | "
          "ch1 > 0.5 | abs(after - before) lum | delta > thr |", "|---|---|---|---|---|---|---|---|---|---|---|"]
    for fr in frames[:FSR3_TABLE_MAX_ROWS]:
        for name in REPORT_ORDER:
            r = (fr.get("regions") or {}).get(name)
            if r:
                L.append(reactive_row(f"{fr['frame']} | {name}", r))
    L += _truncate_note(frames)

    L += ["", "### Snapshot alignment: 1:1 or miniature at the origin?", "",
          "Pearson correlation of tonemapped luminance against `main_color` (`dilatedMotion`: MV magnitude against `main_motion`). "
          "The miniature hypothesis compares the snapshot's lower-left crop (frame scaled by renderSize / displaySize, or ssRatio) "
          "with a box-filtered `main_color`. Winner needs a correlation of at least "
          f"{FSR3_ALIGN_MIN_CORR} and a lead of {FSR3_ALIGN_MARGIN}.", "",
          "| texture | frames | median corr 1:1 | median corr miniature | winners | verdict |", "|---|---|---|---|---|---|"]
    for key, a in f["alignment"].items():
        L.append(f"| {key} | {a['frames']} | {fmt(a['medianCorr1to1'], 4)} | {fmt(a['medianCorrMiniature'], 4)} | {a['winners']} | **{a['verdict']}** |")
    rm = f.get("reactiveMiniature")
    if rm:
        L.append("")
        L.append(f"- `fsr3_reactive`: median {fmt(rm['medianShareInside'], 3)} of the mask's total lies inside the {rm['rectSize'][0]}x{rm['rectSize'][1]} "
                 f"origin rectangle that holds {fmt(rm['areaShare'], 3)} of the area (a miniature-driven mask would put nearly all of it there).")
    L += ["", "Per frame:", "", "| frame | texture | corr 1:1 | corr miniature (size) | mean inside / outside miniature | winner |", "|---|---|---|---|---|---|"]
    for fr in frames[:FSR3_TABLE_MAX_ROWS]:
        for key, a in fr["alignment"].items():
            L.append(f"| {fr['frame']} | {key} | {fmt(a['correlation1to1'], 4)} | {fmt(a['correlationMiniature'], 4)} "
                     f"({a['miniatureSize'][0]}x{a['miniatureSize'][1]}) | {fmt(a['meanInsideMiniature'], 4)} / {fmt(a['meanOutsideMiniature'], 4)} | {a['winner']} |")
    L += _truncate_note(frames)

    L += ["", "### Colour and depth inputs against main_*", "",
          "| frame | fsr3_color vs main_color | fsr3_prepared_color vs main_color | fsr3_dilated_depth vs main_depth |", "|---|---|---|---|"]

    def check_cell(c, depth=False):
        if not c:
            return "n/a"
        extra = f"slope {fmt(c.get('slope'), 3)}" if depth else f"mean ratio {fmt(c.get('meanRatioDlssOverMain'), 3)}"
        return f"{c['status']} (flip {c.get('rowFlipDetected')}, corr {fmt(c.get('correlation'), 4)}, {extra})"

    for fr in frames[:FSR3_TABLE_MAX_ROWS]:
        L.append(f"| {fr['frame']} | {check_cell(fr.get('colorCheck'))} | {check_cell(fr.get('preparedColorCheck'))} | "
                 f"{check_cell(fr.get('dilatedDepthCheck'), True)} |")
    L += _truncate_note(frames)
    if any("lockStatus" in fr for fr in frames):
        L += ["", "Lock status (display size, mean per region, ch0 / ch1), first frame with it:", ""]
        ls = next(fr["lockStatus"] for fr in frames if "lockStatus" in fr)
        L += ["| region | ch0 | ch1 |", "|---|---|---|"]
        for name in REPORT_ORDER:
            L.append(f"| {name} | {fmt(ls[name].get('ch0Mean'), 4)} | {fmt(ls[name].get('ch1Mean'), 4)} |")

    mv = f["motion"]
    L += ["", "### Dilated motion vectors against main_motion", ""]
    if not mv["frames"]:
        L.append("No fsr3_dilated_motion textures in this capture.")
    else:
        L += [f"Scale / sign (EFT feeds `fMotionVectorScale = (-1, -1)`), whole frame over moving pixels: {mv['scaleStatuses']}; "
              f"row flip detected in {mv['rowFlipFrames']} of {mv['frames']} frames.", "",
              "| region | frames | slope x, y (dilated = slope * main) | corr xx, yy | scale |", "|---|---|---|---|---|"]
        for name in REPORT_ORDER:
            s = mv["slopes"][name]
            if not s["frames"]:
                L.append(f"| {name} | 0 | inconclusive (too little motion) | | |")
            else:
                L.append(f"| {name} | {s['frames']} | {fmt(s['slope'][0], 4)}, {fmt(s['slope'][1], 4)} | "
                         f"{fmt(s['medianCorr'][0], 3)}, {fmt(s['medianCorr'][1], 3)} | "
                         f"{s['scaleX']} / {s['scaleY']} |")
        L += ["", f"Spatial offset: integer shift s in +-{FSR3_MV_SEARCH_PX} px with `dilated(x + s) ~ main_motion(x)` maximising the normalised "
              "correlation of the MV magnitudes (negative x = dilated MVs sit to the LEFT of the main ones, positive y = up). "
              f"`scope_surround` = the disc plus {FSR3_MV_SURROUND_PX} px around it, so the disc edge supplies structure; regions "
              "are cut back by the search radius at the image border.", "",
              "| region | frames (structure / matched / total) | median shift x, y | shift counts | median corr best / at zero | verdict |",
              "|---|---|---|---|---|---|"]
        for name in ("scope_surround", "near", "world", "all"):
            o = mv["offsets"][name]
            sh = o.get("medianShiftPx") or [None, None]
            L.append(f"| {name} | {o['framesWithStructure']} / {o['framesMatched']} / {o['frames']} | {fmt(sh[0], 1)}, {fmt(sh[1], 1)} | "
                     f"{o.get('shiftCounts', 'n/a')} | {fmt(o.get('medianBestCorr'), 3)} / {fmt(o.get('medianZeroShiftCorr'), 3)} | {o['verdict']} |")
        L += ["", "Per frame:", "", "| frame | scale status | row flip | scale x / y | corr xx, yy | scope_surround | near | world | all |",
              "|---|---|---|---|---|---|---|---|---|"]
        for fr in frames[:FSR3_TABLE_MAX_ROWS]:
            m = fr.get("motion")
            if not m:
                continue
            sc = m["scale"]
            corr = sc.get("correlation")
            cs = f"{fmt(corr[0][0])}, {fmt(corr[1][1])}" if corr else "n/a"

            def off(name):
                o = m["offsets"][name]
                return o.get("verdict") or o["status"]

            L.append(f"| {fr['frame']} | {sc.get('status', 'n/a')} | {sc.get('rowFlipDetected')} | {sc.get('scaleX', 'n/a')} / "
                     f"{sc.get('scaleY', 'n/a')} | {cs} | {off('scope_surround')} | {off('near')} | {off('world')} | {off('all')} |")
        L += _truncate_note(frames)

    L += ["", "### Temporal stability: flicker inside the disc against outside", ""]
    if not f["stability"]:
        L.append("No consecutive frames with fsr3_upscaled / output_hdr.")
    else:
        L += ["Flicker = mean |dL| between consecutive frames of the tonemapped luminance, divided by the mean gradient magnitude of the "
              "current frame in the same region (so textured regions are not penalised). `outside` = world + near. Ratio = disc / outside. "
              "Still scenes only: real motion also counts as flicker.", "",
              "| image | pairs | region | mean abs dL | mean gradient | flicker (dL / gradient) |", "|---|---|---|---|---|---|"]
        for key, label in (("upscaled", "fsr3_upscaled"), ("outputHdr", "output_hdr")):
            s = f["stability"].get(key)
            if not s:
                continue
            for name in list(REPORT_ORDER) + ["outside"]:
                r = s["regions"][name]
                L.append(f"| {label} {s['size'][0]}x{s['size'][1]} | {s['pairs']} | {name} | {fmt(r['meanAbsDL'], 5)} | "
                         f"{fmt(r['meanGrad'], 5)} | {fmt(r['normalised'], 4)} |")
        L.append("")
        for key, label in (("upscaled", "fsr3_upscaled"), ("outputHdr", "output_hdr")):
            s = f["stability"].get(key)
            if s:
                L.append(f"- **{label}: disc / outside flicker ratio {fmt(s['ratioNormalised'], 2)} normalised "
                         f"({fmt(s['ratioRaw'], 2)} raw |dL|)**, median of per-pair ratios {fmt(s['medianPairRatioNormalised'], 2)}")
        L += ["", "Per pair (normalised flicker disc / outside, ratio):", "",
              "| pair | fsr3_upscaled disc | outside | ratio | output_hdr disc | outside | ratio |", "|---|---|---|---|---|---|---|"]
        for p in pairs[:FSR3_TABLE_MAX_ROWS]:
            cells = []
            for key in ("upscaled", "outputHdr"):
                s = p.get(key)
                cells += ([fmt(s["regions"]["scope_disc"]["normalised"], 4), fmt(s["regions"]["outside"]["normalised"], 4),
                           fmt(s["ratioNormalised"], 2)] if s else ["n/a"] * 3)
            L.append(f"| {p['prev']} -> {p['cur']} | " + " | ".join(cells) + " |")
        L += _truncate_note(pairs)
    return L + [""]


# --------------------------------------------------------------------------------------
# Viewmodel pose (render-time transforms, frame.pose)
# --------------------------------------------------------------------------------------
POSE_TRANSFORMS = ("weaponRoot", "weapon", "weaponRootAnim", "leftPalm", "rightPalm")
STALL_MM = 0.01               # camera-space weapon delta below this (mm) is a stall
JUMP_MM = 0.05                # a delta above this (mm) right after a stall is a jump
ZIGZAG_COS = -0.5             # cosine between consecutive deltas below this is a direction reversal
ZIGZAG_MIN_MM = 0.03          # both deltas of a reversal must exceed this (mm)

V_TICKS = "viewmodel advances on physics ticks (not interpolated)"
V_INTERPOLATED = "viewmodel advances every frame (interpolated or per-frame)"
V_INCONCLUSIVE = "inconclusive (frame times >= fixed step / too little motion)"
DEFAULT_FIXED_MS = 20.0       # Unity default fixedDeltaTime when the capture carries none
CONT_MIN_QUALIFIED = 20       # fewer qualified frames (dt < fixed step) than this -> inconclusive
CONT_MIN_GROUP = 5            # tick-less and tick frames needed (each) among the qualified frames
CONT_TICKS_RATIO = 0.35       # speed(0 steps) / speed(>= 1 step) at or below this -> advances on ticks
CONT_INTERP_RATIO = 0.65      # ... at or above this -> advances every frame
CONT_MIN_MOTION_MM = JUMP_MM  # mean weapon delta on tick frames below this -> too little motion to judge
POSE_TABLE_MAX_ROWS = 120     # per-frame rows listed in summary.md (the full series is in summary.json / pose_series.csv)
POSE_EVENT_MAX_LISTED = 40
STALL_PX = 0.02               # on-screen weapon delta below this (px) is a stall (relative basis)
JUMP_PX = 0.1                 # a delta above this (px) right after a stall is a jump
ZIGZAG_MIN_PX = 0.05          # both deltas of a reversal must exceed this (px)
CONT_MIN_MOTION_PX = 0.05     # mean screen motion on tick frames below this (px) -> too little motion to judge
ROT_PLANAR_MIN = 0.05         # rotation axis in-plane share below this (roll about the view axis) -> no screen direction
BASIS_CAMERA = {"name": "cameraSpacePosition", "unit": "mm", "stall": STALL_MM, "jump": JUMP_MM,
                "zigzagMin": ZIGZAG_MIN_MM, "minMotion": CONT_MIN_MOTION_MM}
BASIS_SCREEN = {"name": "relativeScreenMotion", "unit": "px", "stall": STALL_PX, "jump": JUMP_PX,
                "zigzagMin": ZIGZAG_MIN_PX, "minMotion": CONT_MIN_MOTION_PX}


def _vec(v, n):
    if not isinstance(v, (list, tuple)) or len(v) != n or any(x is None for x in v):
        return None
    return np.array(v, dtype=np.float64)


def _quat(v):
    q = _vec(v, 4)
    if q is None:
        return None
    n = float(np.linalg.norm(q))
    return q / n if n > 1e-9 else None


def _pose_sample(frame):
    pose = frame.get("pose")
    if not isinstance(pose, dict):
        return None
    camera = pose.get("camera")
    l2w = _vec(camera.get("localToWorld"), 16) if isinstance(camera, dict) else None
    viewmodel = pose.get("viewmodel")
    parts, rel = {}, {}
    if isinstance(viewmodel, dict):
        for name in POSE_TRANSFORMS:
            t = viewmodel.get(name)
            if not isinstance(t, dict):
                continue
            p = _vec(t.get("cameraSpace"), 3)
            if p is not None:
                parts[name] = p
            rp, rq = _vec(t.get("relPosD"), 3), _quat(t.get("relRotD"))
            if rp is not None or rq is not None:
                rel[name] = {"pos": rp, "rot": rq, "precision": t.get("relPrecision")}
    proj = _vec(frame.get("mainProjNonJittered"), 16)
    return {"pose": pose, "cam": l2w.reshape(4, 4) if l2w is not None else None, "parts": parts, "rel": rel,
            "proj": proj.reshape(4, 4) if proj is not None else None, "internal": frame.get("internal")}


def _project_px(proj, internal, p):
    """Camera-space point (OpenGL convention) -> internal pixel offset from the image centre, +y up."""
    if proj is None or not internal or len(internal) < 2:
        return None
    clip = proj @ np.append(p, 1.0)
    if clip[3] <= 1e-9:
        return None
    return clip[:2] / clip[3] * 0.5 * np.array(internal[:2], dtype=np.float64)


def _rotation_deg(a, b):
    """Angle of the rotation between two camera localToWorld matrices (scale removed)."""
    ra, rb = a[:3, :3].copy(), b[:3, :3].copy()
    for r in (ra, rb):
        norms = np.linalg.norm(r, axis=0)
        if np.any(norms < 1e-9):
            return None
        r /= norms
    rel = ra.T @ rb
    cos_part = float(np.trace(rel)) - 1.0
    sin_part = math.sqrt((rel[2, 1] - rel[1, 2]) ** 2 + (rel[0, 2] - rel[2, 0]) ** 2 + (rel[1, 0] - rel[0, 1]) ** 2)
    return math.degrees(math.atan2(sin_part, cos_part))


def _quat_mul(a, b):
    """Hamilton product a * b of (x, y, z, w) quaternions (apply b, then a)."""
    ax, ay, az, aw = a
    bx, by, bz, bw = b
    return np.array([aw * bx + bw * ax + ay * bz - az * by,
                     aw * by + bw * ay + az * bx - ax * bz,
                     aw * bz + bw * az + ax * by - ay * bx,
                     aw * bw - ax * bx - ay * by - az * bz])


def _quat_gl(q):
    """relRotD is the Unity camera-local rotation (+z forward, left-handed); relPosD is in GL camera space (-z forward).
    Conjugating a rotation with the z flip S = diag(1, 1, -1) turns (x, y, z, w) into (-x, -y, z, w)."""
    return np.array([-q[0], -q[1], q[2], q[3]])


def _quat_delta(prev, cur):
    """Camera-space rotation d = cur * conj(prev) taking the weapon's previous orientation to the current one:
    (angle in radians, unit axis or None for zero rotation). The angle is 2 * atan2(|vector part|, |w|), which equals
    2 * acos(|dot|) but stays accurate for the tiny (1e-4 rad) per-frame sway where acos loses all precision."""
    d = _quat_mul(cur, np.array([-prev[0], -prev[1], -prev[2], prev[3]]))
    if d[3] < 0.0:
        d = -d
    s = float(np.linalg.norm(d[:3]))
    return 2.0 * math.atan2(s, float(d[3])), (d[:3] / s if s > 0.0 else None)


def _relative_motion(prev, cur, name):
    """Frame-to-frame motion of one transform from the double-precision camera-relative pose (relRotD / relPosD).
    Rotation px = angle * internalHeight / 2 * P.m11, translation px = projected relPosD delta, screen motion = their
    vector sum where both have an on-screen direction, else the scalar sum (rotation px alone without relPosD)."""
    a, b = prev["rel"].get(name), cur["rel"].get(name)
    out = {"rotDeg": None, "rotPx": None, "rotVec": None, "transMm": None, "transPx": None, "transVec": None,
           "screenPx": None, "screenVec": None}
    if a is None or b is None:
        return out
    proj, internal = cur["proj"], cur["internal"]
    if a["rot"] is not None and b["rot"] is not None:
        angle, axis = _quat_delta(_quat_gl(a["rot"]), _quat_gl(b["rot"]))
        out["rotDeg"] = math.degrees(angle)
        if proj is not None and internal and len(internal) >= 2:
            out["rotPx"] = angle * 0.5 * float(internal[1]) * float(proj[1, 1])
            if axis is None:
                out["rotVec"] = np.zeros(2)
            else:
                planar = math.hypot(float(axis[0]), float(axis[1]))
                if planar >= ROT_PLANAR_MIN:
                    # a rotation by theta about axis a moves the forward direction (0, 0, -1) by theta * (-a.y, a.x, 0)
                    out["rotVec"] = out["rotPx"] * np.array([-axis[1], axis[0]]) / planar
    if a["pos"] is not None and b["pos"] is not None:
        out["transMm"] = (b["pos"] - a["pos"]) * 1000.0
        pa = _project_px(prev["proj"], prev["internal"], a["pos"])
        pb = _project_px(cur["proj"], cur["internal"], b["pos"])
        if pa is not None and pb is not None:
            out["transVec"] = pb - pa
            out["transPx"] = float(np.linalg.norm(pb - pa))
    rp, tp, rv, tv = out["rotPx"], out["transPx"], out["rotVec"], out["transVec"]
    if rp is not None and tp is not None:
        if rv is not None and tv is not None:
            out["screenVec"] = rv + tv
            out["screenPx"] = float(np.linalg.norm(out["screenVec"]))
        else:
            out["screenPx"] = rp + tp
    elif rp is not None:
        out["screenPx"], out["screenVec"] = rp, rv
    elif tp is not None:
        out["screenPx"], out["screenVec"] = tp, tv
    return out


def _ms(seconds):
    return None if seconds is None else float(seconds) * 1000.0


def analyze_pose(frames):
    """Per-frame viewmodel/camera deltas and the stall/jump and zig-zag flags; {"present": False} without pose blocks.

    The continuity analysis runs on the relative screen motion (px) when the capture carries relRotD / relPosD for the weapon,
    else on the camera-space position delta (mm)."""
    samples = [_pose_sample(f) for f in frames]
    if not any(s is not None for s in samples):
        return {"present": False}
    counts = {n: sum(1 for s in samples if s is not None and (n in s["parts"] or n in s["rel"])) for n in POSE_TRANSFORMS}
    primary = max(POSE_TRANSFORMS, key=lambda n: counts[n])
    if counts[primary] == 0:
        primary = None
    relative = primary is not None and any(s is not None and primary in s["rel"] for s in samples)
    basis = BASIS_SCREEN if relative else BASIS_CAMERA

    rows = []
    for k, frame in enumerate(frames):
        s = samples[k]
        pose = s["pose"] if s is not None else {}
        has_vm = s is not None and primary is not None and (primary in s["parts"] or primary in s["rel"])
        row = {"frame": frame.get("index", k), "frameCount": frame.get("frameCount"), "gapBefore": bool(frame.get("gapBefore")),
               "timeS": pose.get("time"),
               "deltaTimeMs": _ms(pose.get("deltaTime")), "unscaledDeltaTimeMs": _ms(pose.get("unscaledDeltaTime")),
               "timeStepMs": None, "dtMs": None, "fixedSteps": pose.get("fixedStepsSincePrevFrame"),
               "viewmodel": has_vm,
               "relPrecision": s["rel"][primary]["precision"] if has_vm and primary in s["rel"] else None,
               "positionMm": None, "deltaMm": None, "deltaMagMm": None, "deltaPx": None, "deltaPxMag": None,
               "rotDeg": None, "rotPx": None, "transMm": None, "transPx": None, "screenPx": None,
               "motionMag": None, "motionVec": None,
               "cameraRotationDeg": None, "cameraMoveMm": None, "transforms": {}, "flags": []}
        if has_vm and primary in s["parts"]:
            row["positionMm"] = s["parts"][primary] * 1000.0
        prev = samples[k - 1] if k > 0 else None
        if s is not None and prev is not None:
            if pose.get("time") is not None and prev["pose"].get("time") is not None:
                row["timeStepMs"] = _ms(pose["time"] - prev["pose"]["time"])
            if s["cam"] is not None and prev["cam"] is not None:
                row["cameraRotationDeg"] = _rotation_deg(prev["cam"], s["cam"])
                row["cameraMoveMm"] = float(np.linalg.norm(s["cam"][:3, 3] - prev["cam"][:3, 3])) * 1000.0
            for name in POSE_TRANSFORMS:
                if name not in s["parts"] or name not in prev["parts"]:
                    continue
                d_mm = (s["parts"][name] - prev["parts"][name]) * 1000.0
                entry = {"deltaMm": d_mm, "magMm": float(np.linalg.norm(d_mm)), "deltaPx": None, "magPx": None}
                a = _project_px(prev["proj"], prev["internal"], prev["parts"][name])
                b = _project_px(s["proj"], s["internal"], s["parts"][name])
                if a is not None and b is not None:
                    entry["deltaPx"] = b - a
                    entry["magPx"] = float(np.linalg.norm(b - a))
                row["transforms"][name] = entry
                if name == primary:
                    row["deltaMm"], row["deltaMagMm"] = d_mm, entry["magMm"]
                    row["deltaPx"], row["deltaPxMag"] = entry["deltaPx"], entry["magPx"]
            if relative:
                if primary in s["rel"] and primary in prev["rel"]:
                    m = _relative_motion(prev, s, primary)
                    row["rotDeg"], row["rotPx"], row["transMm"], row["transPx"], row["screenPx"] = (
                        m["rotDeg"], m["rotPx"], m["transMm"], m["transPx"], m["screenPx"])
                    row["motionMag"], row["motionVec"] = m["screenPx"], m["screenVec"]
            else:
                row["motionMag"], row["motionVec"] = row["deltaMagMm"], row["deltaMm"]
        row["dtMs"] = next((v for v in (row["deltaTimeMs"], row["timeStepMs"], row["unscaledDeltaTimeMs"]) if v is not None), None)
        rows.append(row)

    events = []
    evaluated = 0
    unit = basis["unit"]
    for i in range(2, len(rows)):
        ma, mb = rows[i - 1]["motionMag"], rows[i]["motionMag"]
        if ma is None or mb is None or rows[i]["gapBefore"] or rows[i - 1]["gapBefore"]:
            continue
        evaluated += 1
        if ma < basis["stall"] and mb >= basis["jump"]:
            rows[i - 1]["flags"].append("stall")
            rows[i]["flags"].append("jump after stall")
            events.append({"type": "stallThenJump", "frames": [rows[i - 1]["frame"], rows[i]["frame"]],
                           "stall": ma, "jump": mb, "unit": unit,
                           "fixedSteps": [rows[i - 1]["fixedSteps"], rows[i]["fixedSteps"]]})
        va, vb = rows[i - 1]["motionVec"], rows[i]["motionVec"]
        if va is not None and vb is not None and ma >= basis["zigzagMin"] and mb >= basis["zigzagMin"]:
            na, nb = float(np.linalg.norm(va)), float(np.linalg.norm(vb))
            if na > 0.0 and nb > 0.0:
                cos = float(np.dot(va, vb)) / (na * nb)
                if cos < ZIGZAG_COS:
                    rows[i]["flags"].append("zig-zag")
                    events.append({"type": "zigzag", "frames": [rows[i - 1]["frame"], rows[i]["frame"]],
                                   "cosine": cos, "delta": [ma, mb], "unit": unit,
                                   "fixedSteps": [rows[i - 1]["fixedSteps"], rows[i]["fixedSteps"]]})

    by_steps = {}
    for r in rows:
        if r["motionMag"] is not None and r["fixedSteps"] is not None:
            by_steps.setdefault(int(r["fixedSteps"]), []).append(r)

    def _median(vals):
        vals = [v for v in vals if v is not None]
        return float(np.median(vals)) if vals else None

    by_fixed = {steps: {"count": len(rs),
                        "medianMotion": _median([r["motionMag"] for r in rs]),
                        "medianDeltaMm": _median([r["deltaMagMm"] for r in rs]),
                        "medianDeltaPx": _median([r["deltaPxMag"] for r in rs])}
                for steps, rs in sorted(by_steps.items())}
    notes = sorted({str(s["pose"]["notes"]) for s in samples if s is not None and s["pose"].get("notes")})
    if relative:
        world = sum(1 for r in rows if r["relPrecision"] == "world")
        if world:
            notes.append(f"{world} frame(s) have relPrecision 'world': no common ancestor with the camera, so the relative "
                         f"pose was computed from float32-derived world matrices and may be quantised")
    fixed_vals = [float(s["pose"]["fixedDeltaTime"]) * 1000.0 for s in samples
                  if s is not None and isinstance(s["pose"].get("fixedDeltaTime"), (int, float)) and s["pose"]["fixedDeltaTime"] > 0]
    continuity = analyze_continuity(rows, events, evaluated, float(np.median(fixed_vals)) if fixed_vals else None, basis)
    return {"present": True, "primaryTransform": primary,
            "basis": basis["name"], "unit": unit,
            "framesWithoutViewmodel": sum(1 for r in rows if not r["viewmodel"]),
            "stallThenJumpCount": sum(1 for e in events if e["type"] == "stallThenJump"),
            "zigzagCount": sum(1 for e in events if e["type"] == "zigzag"),
            "thresholds": {"unit": unit, "stall": basis["stall"], "jump": basis["jump"], "zigzagCosine": ZIGZAG_COS,
                           "zigzagMin": basis["zigzagMin"]},
            "continuity": continuity,
            "frames": rows, "events": events, "byFixedSteps": by_fixed, "captureNotes": notes}


def _mean(vals):
    vals = [v for v in vals if v is not None]
    return float(np.mean(vals)) if vals else None


def _step_key(steps):
    return "3+" if steps >= 3 else str(steps)


def analyze_continuity(rows, events, evaluated_pairs, fixed_ms, basis=BASIS_CAMERA):
    """Is the viewmodel advanced every rendered frame or only on FixedUpdate ticks?

    Only frames with dt < fixedDeltaTime are judged: at dt >= the fixed step every frame contains a tick anyway.
    Judged by the weapon speed motion / dt on tick-less frames (0 fixed steps) relative to frames with >= 1 step, where
    motion is the row's `motionMag` in the basis unit (relative screen motion px, or camera-space position delta mm)."""
    if not fixed_ms or fixed_ms <= 0:
        fixed_ms = DEFAULT_FIXED_MS
    unit = basis["unit"]
    min_motion = basis["minMotion"]
    total = len(rows)
    dts = np.array([r["dtMs"] for r in rows if r["dtMs"] is not None], dtype=np.float64)
    frame_time = None
    if dts.size:
        frame_time = {"count": int(dts.size), "meanMs": float(dts.mean()), "medianMs": float(np.median(dts)),
                      "stdMs": float(dts.std()), "minMs": float(dts.min()), "p95Ms": float(np.percentile(dts, 95)),
                      "p99Ms": float(np.percentile(dts, 99)), "maxMs": float(dts.max()),
                      "meanFps": 1000.0 / float(dts.mean()) if dts.mean() > 0 else None,
                      "fractionAtOrAboveFixedStep": float(np.mean(dts >= fixed_ms))}
    hist = {"0": 0, "1": 0, "2": 0, "3+": 0, "unknown": 0}
    for r in rows:
        if r["fixedSteps"] is None:
            hist["unknown"] += 1
        else:
            hist[_step_key(int(r["fixedSteps"]))] += 1

    qualified = [r for r in rows if r["viewmodel"] and r["motionMag"] is not None and r["fixedSteps"] is not None
                 and r["dtMs"] is not None and r["dtMs"] > 0 and r["dtMs"] < fixed_ms and not r["gapBefore"]]
    mags = np.array([r["motionMag"] for r in qualified], dtype=np.float64)
    speeds = np.array([r["motionMag"] / (r["dtMs"] / 1000.0) for r in qualified], dtype=np.float64)
    steps = np.array([int(r["fixedSteps"]) for r in qualified], dtype=np.int64)
    groups = {}
    for key in ("0", "1", "2", "3+"):
        idx = [i for i, r in enumerate(qualified) if _step_key(int(r["fixedSteps"])) == key]
        if idx:
            groups[key] = {"count": len(idx), "meanMotion": float(mags[idx].mean()),
                           "meanDeltaMm": _mean([qualified[i]["deltaMagMm"] for i in idx]),
                           "meanDeltaPx": _mean([qualified[i]["deltaPxMag"] for i in idx]),
                           "meanDtMs": float(np.mean([qualified[i]["dtMs"] for i in idx])),
                           "meanSpeedPerS": float(speeds[idx].mean())}
    zero, tick = np.flatnonzero(steps == 0), np.flatnonzero(steps >= 1)
    ratio_abs = ratio_speed = ratio_expected = None
    tick_mean = None
    if zero.size >= CONT_MIN_GROUP and tick.size >= CONT_MIN_GROUP:
        tick_mean = float(mags[tick].mean())
        if tick_mean > 0:
            ratio_abs = float(mags[zero].mean()) / tick_mean
        if float(speeds[tick].mean()) > 0:
            ratio_speed = float(speeds[zero].mean()) / float(speeds[tick].mean())
        d_zero = float(np.mean([qualified[i]["dtMs"] for i in zero]))
        d_tick = float(np.mean([qualified[i]["dtMs"] for i in tick]))
        ratio_expected = d_zero / d_tick
    correlation = _corr(speeds, steps.astype(np.float64)) if len(qualified) >= 3 else float("nan")

    firsts, seconds = [], []
    for i in range(1, total):
        a, b = rows[i - 1]["motionVec"], rows[i]["motionVec"]
        if a is None or b is None or rows[i]["gapBefore"] or rows[i - 1]["gapBefore"]:
            continue
        firsts.append(float(np.dot(b, b)))
        seconds.append(float(np.dot(b - a, b - a)))
    rms1 = math.sqrt(float(np.mean(firsts))) if firsts else None
    rms2 = math.sqrt(float(np.mean(seconds))) if seconds else None
    smooth_ratio = rms2 / rms1 if rms1 is not None and rms1 > 1e-9 else None

    if len(qualified) < CONT_MIN_QUALIFIED:
        verdict = V_INCONCLUSIVE
        reason = (f"only {len(qualified)} frame(s) qualified (dt < {fixed_ms:.1f} ms with a weapon delta and a fixed-step count); "
                  f"at least {CONT_MIN_QUALIFIED} needed - at frame times >= the fixed step every frame has a tick anyway")
    elif tick_mean is None:
        verdict = V_INCONCLUSIVE
        reason = (f"among the {len(qualified)} qualified frames only {zero.size} are tick-less and {tick.size} have a tick; "
                  f"at least {CONT_MIN_GROUP} of each needed")
    elif tick_mean < min_motion or ratio_speed is None:
        verdict = V_INCONCLUSIVE
        reason = f"too little weapon motion (mean {basis['name']} on tick frames {tick_mean:.4f} {unit} < {min_motion} {unit})"
    elif ratio_speed <= CONT_TICKS_RATIO:
        verdict = V_TICKS
        reason = (f"weapon speed on tick-less frames is {ratio_speed:.3f}x the speed on tick frames (<= {CONT_TICKS_RATIO}): "
                  f"it is frozen between physics ticks")
    elif ratio_speed >= CONT_INTERP_RATIO:
        verdict = V_INTERPOLATED
        reason = (f"weapon speed on tick-less frames is {ratio_speed:.3f}x the speed on tick frames (>= {CONT_INTERP_RATIO}): "
                  f"it keeps moving without a tick")
    else:
        verdict = V_INCONCLUSIVE
        reason = (f"weapon speed on tick-less frames is {ratio_speed:.3f}x the speed on tick frames, between the "
                  f"{CONT_TICKS_RATIO} and {CONT_INTERP_RATIO} decision thresholds")

    stall_count = sum(1 for e in events if e["type"] == "stallThenJump")
    zigzag_count = sum(1 for e in events if e["type"] == "zigzag")
    return {"verdict": verdict, "reason": reason, "fixedStepMs": fixed_ms, "basis": basis["name"], "unit": unit,
            "totalFrames": total, "qualifiedFrames": len(qualified),
            "framesWithDelta": sum(1 for r in rows if r["motionMag"] is not None),
            "frameTime": frame_time, "fixedStepsHistogram": hist,
            "evaluatedPairs": evaluated_pairs,
            "stallThenJump": {"count": stall_count, "rate": stall_count / evaluated_pairs if evaluated_pairs else None},
            "zigzag": {"count": zigzag_count, "rate": zigzag_count / evaluated_pairs if evaluated_pairs else None},
            "qualifiedByFixedSteps": groups,
            "ratioMeanDeltaZeroVsTick": ratio_abs, "ratioMeanSpeedZeroVsTick": ratio_speed,
            "ratioExpectedIfFrameTimeProportional": ratio_expected,
            "speedFixedStepsCorrelation": correlation,
            "smoothness": {"rmsFirstDiff": rms1, "rmsSecondDiff": rms2, "ratio": smooth_ratio, "samples": len(firsts)},
            "thresholds": {"ticksRatio": CONT_TICKS_RATIO, "interpolatedRatio": CONT_INTERP_RATIO,
                           "minQualified": CONT_MIN_QUALIFIED, "minGroup": CONT_MIN_GROUP, "minMotion": min_motion, "unit": unit}}


def _csv_num(x, digits):
    return "" if x is None or (isinstance(x, float) and not math.isfinite(x)) else f"{x:.{digits}f}"


def write_pose_csv(pose, path):
    """One row per captured frame: weapon camera-space position (mm), its delta since the previous frame, timing, and the
    relative-pose motion (rotation deg / px, translation px, combined screen px; empty without relRotD / relPosD)."""
    with open(path, "w", encoding="utf-8", newline="") as f:
        w = csv.writer(f)
        w.writerow(["frame", "time", "dt_ms", "fixed_steps", "weapon_x_mm", "weapon_y_mm", "weapon_z_mm",
                    "delta_mm", "delta_px", "cam_rot_deg", "rot_deg", "rot_px", "trans_px", "screen_px"])
        for r in pose["frames"]:
            p = r["positionMm"] if r["positionMm"] is not None else [None, None, None]
            w.writerow([r["frame"], _csv_num(r["timeS"], 6), _csv_num(r["dtMs"], 3),
                        "" if r["fixedSteps"] is None else int(r["fixedSteps"]),
                        _csv_num(p[0], 4), _csv_num(p[1], 4), _csv_num(p[2], 4),
                        _csv_num(r["deltaMagMm"], 5), _csv_num(r["deltaPxMag"], 5), _csv_num(r["cameraRotationDeg"], 5),
                        _csv_num(r["rotDeg"], 6), _csv_num(r["rotPx"], 5), _csv_num(r["transPx"], 5), _csv_num(r["screenPx"], 5)])


def continuity_markdown(c):
    unit = c["unit"]
    motion = "relative screen motion (rotation px + relPosD translation px)" if unit == "px" else "camera-space position delta"
    L = ["### Viewmodel continuity", "", f"**Verdict: {c['verdict']}**", "", f"- {c['reason']}",
         f"- basis: {motion}, thresholds in {unit}",
         f"- frames judged: {c['qualifiedFrames']} of {c['totalFrames']} (dt < fixed step {fmt(c['fixedStepMs'], 1)} ms, with a weapon delta "
         f"and a fixed-step count); frames with a weapon delta: {c['framesWithDelta']}"]
    ft = c["frameTime"]
    if ft:
        L.append(f"- frame time ms: mean {fmt(ft['meanMs'], 2)} ({fmt(ft['meanFps'], 1)} fps), median {fmt(ft['medianMs'], 2)}, "
                 f"std {fmt(ft['stdMs'], 2)}, min {fmt(ft['minMs'], 2)}, p95 {fmt(ft['p95Ms'], 2)}, p99 {fmt(ft['p99Ms'], 2)}, "
                 f"max {fmt(ft['maxMs'], 2)}; {fmt(ft['fractionAtOrAboveFixedStep'] * 100.0, 1)}% of frames >= the fixed step")
    h = c["fixedStepsHistogram"]
    L.append(f"- fixed steps per frame: 0 -> {h['0']}, 1 -> {h['1']}, 2 -> {h['2']}, 3+ -> {h['3+']}, unknown -> {h['unknown']}")
    st, zz = c["stallThenJump"], c["zigzag"]
    L.append(f"- stall-then-jump: {st['count']} ({fmt(None if st['rate'] is None else st['rate'] * 100.0, 2)}% of {c['evaluatedPairs']} "
             f"frame pairs); zig-zag: {zz['count']} ({fmt(None if zz['rate'] is None else zz['rate'] * 100.0, 2)}%)")
    L.append(f"- correlation of weapon speed (motion/dt) with fixed steps per frame (judged frames): {fmt(c['speedFixedStepsCorrelation'], 3)} "
             f"(high positive = motion advances with ticks)")
    L.append(f"- mean motion (0 steps) / mean motion (>= 1 step): {fmt(c['ratioMeanDeltaZeroVsTick'], 3)}; "
             f"speed ratio (decision value): {fmt(c['ratioMeanSpeedZeroVsTick'], 3)}; ratio expected if proportional to frame time: "
             f"{fmt(c['ratioExpectedIfFrameTimeProportional'], 3)} (about 0 = frozen on tick-less frames)")
    sm = c["smoothness"]
    L.append(f"- smoothness: RMS(2nd difference) / RMS(1st difference) of the per-frame weapon motion vector = {fmt(sm['ratio'], 3)} "
             f"(RMS 1st {fmt(sm['rmsFirstDiff'], 4)} {unit}, 2nd {fmt(sm['rmsSecondDiff'], 4)} {unit}, {sm['samples']} samples; "
             f"about 0 = smooth, >= 1 = jerky)")
    if c["qualifiedByFixedSteps"]:
        L += ["", "Judged frames (dt < fixed step) grouped by fixed steps since the previous frame:", "",
              f"| fixed steps | frames | mean motion {unit} | mean camera-space abs mm | mean camera-space abs px | mean dt ms | "
              f"mean speed {unit}/s |", "|---|---|---|---|---|---|---|"]
        for key, g in c["qualifiedByFixedSteps"].items():
            L.append(f"| {key} | {g['count']} | {fmt(g['meanMotion'], 4)} | {fmt(g['meanDeltaMm'], 4)} | {fmt(g['meanDeltaPx'], 4)} | "
                     f"{fmt(g['meanDtMs'], 2)} | {fmt(g['meanSpeedPerS'], 2)} |")
    return L + [""]


def pose_markdown(p):
    L = ["## Viewmodel pose (render-time, camera space)", ""]
    if not p.get("present"):
        return L + ["No `pose` block in this capture.", ""]
    L += continuity_markdown(p["continuity"])
    relative = p["basis"] == BASIS_SCREEN["name"]
    th = p["thresholds"]
    if p["primaryTransform"] is None:
        L.append("The capture has pose timing but no viewmodel transform (see notes below).")
    elif relative:
        L.append(f"Weapon = `{p['primaryTransform']}`; the per-frame motion is computed from the double-precision camera-relative "
                 f"pose (`relRotD` / `relPosD`): rot deg = angle between consecutive relative rotations, rot px = angle * "
                 f"internal height / 2 * P.m11, trans px = relPosD delta projected with each frame's non-jittered projection, "
                 f"screen px = vector sum of both (scalar sum / rotation alone when no on-screen direction or no relPosD). "
                 f"Flags: stall = screen px < {th['stall']} followed by at least {th['jump']} px; zig-zag = consecutive deltas "
                 f"(both >= {th['zigzagMin']} px) with cosine < {th['zigzagCosine']}.")
    else:
        L.append(f"Weapon = `{p['primaryTransform']}`; delta = camera-space position change since the previous captured frame "
                 f"(camera motion is already removed; px = projected with each frame's non-jittered projection, +y up). "
                 f"Flags: stall = |delta| < {th['stall']} mm followed by a delta of at least "
                 f"{th['jump']} mm; zig-zag = consecutive deltas (both >= {th['zigzagMin']} mm) with "
                 f"cosine < {th['zigzagCosine']}.")
    shown = p["frames"][:POSE_TABLE_MAX_ROWS]
    if len(shown) < len(p["frames"]):
        L += ["", f"First {len(shown)} of {len(p['frames'])} frames (the full series is in summary.json and pose_series.csv)."]
    if relative:
        L += ["", "| frame | dt ms | fixed steps | rot deg | rot px | trans px | screen px | camera rot deg | camera move mm | flags |",
              "|---|---|---|---|---|---|---|---|---|---|"]
        for r in shown:
            steps = "n/a" if r["fixedSteps"] is None else str(r["fixedSteps"])
            L.append(f"| {r['frame']} | {fmt(r['deltaTimeMs'], 1)} | {steps} | {fmt(r['rotDeg'], 5)} | {fmt(r['rotPx'], 4)} | "
                     f"{fmt(r['transPx'], 4)} | {fmt(r['screenPx'], 4)} | "
                     f"{fmt(r['cameraRotationDeg'], 4)} | {fmt(r['cameraMoveMm'], 3)} | {', '.join(r['flags']) or '-'} |")
    else:
        L += ["", "| frame | dt ms | fixed steps | weapon delta mm (x, y, z) | abs mm | weapon delta px (x, y) | abs px | camera rot deg | camera move mm | flags |",
              "|---|---|---|---|---|---|---|---|---|---|"]
        for r in shown:
            d = r["deltaMm"] if r["deltaMm"] is not None else [None, None, None]
            px = r["deltaPx"] if r["deltaPx"] is not None else [None, None]
            steps = "n/a" if r["fixedSteps"] is None else str(r["fixedSteps"])
            L.append(f"| {r['frame']} | {fmt(r['deltaTimeMs'], 1)} | {steps} | "
                     f"{fmt(d[0], 3)}, {fmt(d[1], 3)}, {fmt(d[2], 3)} | {fmt(r['deltaMagMm'], 3)} | "
                     f"{fmt(px[0], 3)}, {fmt(px[1], 3)} | {fmt(r['deltaPxMag'], 3)} | "
                     f"{fmt(r['cameraRotationDeg'], 4)} | {fmt(r['cameraMoveMm'], 3)} | {', '.join(r['flags']) or '-'} |")
    L += ["", f"- stall-then-jump events: {p['stallThenJumpCount']}; zig-zag events: {p['zigzagCount']}; "
              f"frames without viewmodel transforms: {p['framesWithoutViewmodel']}"]
    for e in p["events"][:POSE_EVENT_MAX_LISTED]:
        L.append(f"  - {e['type']} at frames {e['frames'][0]} -> {e['frames'][1]} (fixed steps {e['fixedSteps']})")
    if len(p["events"]) > POSE_EVENT_MAX_LISTED:
        L.append(f"  - ... {len(p['events']) - POSE_EVENT_MAX_LISTED} more in summary.json")
    if p["byFixedSteps"]:
        L += ["", f"Weapon motion grouped by the FixedUpdate count since the previous frame (all frames):", "",
              f"| fixed steps | frames | median motion {p['unit']} | median camera-space abs mm | median camera-space abs px |",
              "|---|---|---|---|---|"]
        for steps, g in p["byFixedSteps"].items():
            L.append(f"| {steps} | {g['count']} | {fmt(g['medianMotion'], 4)} | {fmt(g['medianDeltaMm'], 3)} | {fmt(g['medianDeltaPx'], 3)} |")
    others = sorted({n for r in p["frames"] for n in r["transforms"] if n != p["primaryTransform"]})
    if others:
        L += ["", "Other transforms (abs camera-space position delta mm / px per frame):", "",
              "| frame | " + " | ".join(others) + " |", "|---|" + "---|" * len(others)]
        for r in shown:
            cells = []
            for n in others:
                t = r["transforms"].get(n)
                cells.append("n/a" if t is None else f"{fmt(t['magMm'], 3)} / {fmt(t['magPx'], 3)}")
            L.append(f"| {r['frame']} | " + " | ".join(cells) + " |")
    for n in p["captureNotes"]:
        L.append(f"- capture note: {n}")
    return L + [""]


# --------------------------------------------------------------------------------------
# External settings (sampled by the capture at arm time and at write time)
# --------------------------------------------------------------------------------------
EXTERNAL_LABELS = {"fuckthesephysics.ViewmodelInterpolation.InterpolateFixedTick":
                   "FuckThesePhysics viewmodel interpolation (Viewmodel interpolation / InterpolateFixedTick)"}


def _on_off(v):
    return "ON" if v is True else "OFF" if v is False else "unknown"


def external_settings_warnings(raw):
    """Warnings about the capture's externalSettings: missing block, unavailable entries, values changed during the capture."""
    if not isinstance(raw, dict) or not raw:
        return ["the capture records no externalSettings (older capture, or none sampled): whether the viewmodel interpolation "
                "was on is unknown"]
    warnings = []
    for key, v in raw.items():
        if not isinstance(v, dict):
            warnings.append(f"{key}: not available (plugin or config entry not found at capture time)")
            continue
        a, e = v.get("atStart"), v.get("atEnd")
        if a != e:
            warnings.append(f"{key}: changed during the capture (at start {_on_off(a)}, at end {_on_off(e)}); the series mixes both states")
        elif a is None:
            warnings.append(f"{key}: not available (plugin or config entry not found at capture time)")
    return warnings


def external_settings_markdown(s):
    L = ["## External settings", ""]
    raw = s.get("externalSettings")
    if isinstance(raw, dict):
        for key, v in raw.items():
            label = EXTERNAL_LABELS.get(key, key)
            if isinstance(v, dict):
                L.append(f"- **{label}: {_on_off(v.get('atStart'))} at start, {_on_off(v.get('atEnd'))} at end** (`{key}`)")
            else:
                L.append(f"- **{label}: unknown** (`{key}`)")
    else:
        L.append("- **externalSettings: not recorded in this capture**")
    for w in s.get("externalSettingsWarnings") or []:
        L.append(f"- **WARNING: {w}**")
    return L + [""]


# --------------------------------------------------------------------------------------
# Whole-capture analysis and reporting
# --------------------------------------------------------------------------------------
def clean(o):
    if isinstance(o, dict):
        return {str(k): clean(v) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [clean(v) for v in o]
    if isinstance(o, np.ndarray):
        return clean(o.tolist())
    if isinstance(o, np.generic):
        return clean(o.item())
    if isinstance(o, float) and not math.isfinite(o):
        return None
    return o


def fmt(x, digits=2):
    if x is None or (isinstance(x, float) and not math.isfinite(x)):
        return "n/a"
    return f"{x:.{digits}f}"


def analyze_images(cap, out_dir, flip_mode, radius, max_pairs, log):
    orient = check_orientation(cap)
    if flip_mode == "yes":
        cap.extra_flip = True
    elif flip_mode == "no":
        cap.extra_flip = False
    else:
        cap.extra_flip = orient["status"] == "mismatch"
    orient["flipRowsMode"] = flip_mode
    orient["extraFlipApplied"] = bool(cap.extra_flip)
    log(f"orientation: {orient['status']} - {orient['verdict']} (extra row flip applied: {cap.extra_flip})")

    total = {name: RegionAcc() for name in REGION_NAMES}
    pairs, skipped, dlss, optic = [], [], [], []
    prev = None
    fsr3_frames, fsr3_pairs, prev_f3 = [], [], None
    for i, frame in enumerate(cap.frames):
        fd = load_frame(cap, frame)
        d = check_dlss(cap, fd)
        if d:
            dlss.append(d)
        o = check_optic(cap, fd)
        if o:
            optic.append(o)
        f3 = None
        if has_fsr3(frame):
            log(f"fsr3 frame {fd.index}")
            f3 = analyze_fsr3_frame(cap, fd, out_dir)
            fsr3_frames.append(f3)
            if (prev_f3 is not None and not frame.get("gapBefore") and not (max_pairs and len(fsr3_pairs) >= max_pairs)):
                fp = fsr3_pair(prev_f3, f3, out_dir)
                if fp:
                    fsr3_pairs.append(fp)
        if prev is not None:
            pidx = prev.index
            if frame.get("gapBefore"):
                skipped.append({"prev": pidx, "cur": fd.index, "reason": "gapBefore"})
            elif prev.shape != fd.shape:
                skipped.append({"prev": pidx, "cur": fd.index, "reason": "internal size changed"})
            elif max_pairs and len(pairs) >= max_pairs:
                skipped.append({"prev": pidx, "cur": fd.index, "reason": "--max-pairs reached"})
            else:
                log(f"pair {pidx} -> {fd.index}")
                accs, info = analyze_pair(prev, fd, radius, out_dir)
                info["regions"] = {name: accs[name].stats(name) for name in REPORT_ORDER}
                info["fsr3Cur"] = frame.get("fsr3")
                pairs.append(info)
                for name in REGION_NAMES:
                    total[name].merge(accs[name])
        prev = fd
        prev_f3 = f3
    fsr3 = summarize_fsr3([f.info for f in fsr3_frames], fsr3_pairs)
    if fsr3["present"]:
        log(f"FSR3: {len(fsr3_frames)} frames with fsr3_* data, {len(fsr3_pairs)} pairs")
    return orient, {name: total[name].stats(name) for name in REPORT_ORDER}, pairs, skipped, dlss, optic, fsr3


def analyze_capture(folder, out_dir, flip_mode="auto", radius=24, max_pairs=0, log=print):
    cap = Capture(folder)
    os.makedirs(out_dir, exist_ok=True)

    # PoseOnly captures (mode "PoseOnly", or no frame carries any texture) have nothing for the image analysis
    image_analysis = cap.meta.get("mode") != "PoseOnly" and any(f.get("textures") for f in cap.frames)
    mode = cap.meta.get("mode") or ("Full" if image_analysis else "PoseOnly")
    if image_analysis:
        orient, aggregate, pairs, skipped, dlss, optic, fsr3 = analyze_images(cap, out_dir, flip_mode, radius, max_pairs, log)
    else:
        orient, aggregate, pairs, skipped, dlss, optic, fsr3 = None, {}, [], [], [], [], {"present": False}
        log(f"mode {mode}: no textures, image analysis skipped; analysing the pose series only")

    pose = analyze_pose(cap.frames)
    for warning in external_settings_warnings(cap.meta.get("externalSettings")):
        log(f"WARNING: {warning}")
    deviations = cap.meta.get("deviations")
    summary = {
        "capture": os.path.abspath(folder),
        "captureVersion": cap.meta.get("version"),
        "mode": mode,
        "imageAnalysis": image_analysis,
        "eftBuild": cap.meta.get("eftBuild"),
        "modVersion": cap.meta.get("ftoVersion", cap.meta.get("ftfxVersion")),
        "notes": cap.meta.get("notes"),
        "captureDeviations": deviations,
        "frames": len(cap.frames),
        "tolerancePx": MV_TOL_PX,
        "minBlocks": MIN_BLOCKS,
        "searchRadiusPx": radius,
        "orientation": orient,
        "aggregate": aggregate,
        "pairs": pairs,
        "skippedPairs": skipped,
        "dlss": dlss,
        "optic": optic,
        "externalSettings": cap.meta.get("externalSettings"),
        "externalSettingsWarnings": external_settings_warnings(cap.meta.get("externalSettings")),
        "pose": pose,
        "fsr3": fsr3,
        "analyzerNotes": [
            "scope_disc here excludes the rim band (|r - rMask| <= 4 px), which is reported as scope_rim.",
            "Rim blocks contain two different motions (scope image / world), so block matching there is "
            "often inconclusive; the photometric columns are the more reliable indicator for the rim.",
            "Photometric error = |tonemapped luminance(k) - bilinear tonemapped luminance(k-1) at the "
            "jitter-compensated location|; 'zero' keeps the jitter compensation but uses MV = 0. "
            "Aggregate photometric values are medians of the per-pair medians.",
        ] if image_analysis else [
            "PoseOnly capture: no textures, so only the viewmodel pose analysis ran.",
            "The continuity verdict only judges frames with dt < fixedDeltaTime; at longer frame times every frame "
            "contains a FixedUpdate tick and ticks cannot be told apart from per-frame motion.",
        ],
    }
    if pose.get("present"):
        write_pose_csv(pose, os.path.join(out_dir, "pose_series.csv"))
    summary = clean(summary)
    with open(os.path.join(out_dir, "summary.json"), "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=2)
    with open(os.path.join(out_dir, "summary.md"), "w", encoding="utf-8") as f:
        f.write(build_markdown(summary))
    log(f"wrote {os.path.join(out_dir, 'summary.md')}")
    return summary


def region_table(regions):
    lines = ["| region | blocks matched / total | skipped (low-tex / poor / border) | median MV err px | p95 px | "
             "median (emp - MV) x,y px | photo err MV | photo err zero | verdict |",
             "|---|---|---|---|---|---|---|---|---|"]
    for name in REPORT_ORDER:
        s = regions[name]
        sx, sy = s["medianSignedErrorPx"]
        lines.append(
            f"| {name} | {s['blocksMatched']} / {s['blocksTotal']} | "
            f"{s['blocksLowTexture']} / {s['blocksPoorMatch']} / {s['blocksBorder']} | "
            f"{fmt(s['medianMvErrorPx'])} | {fmt(s['p95MvErrorPx'])} | {fmt(sx)}, {fmt(sy)} | "
            f"{fmt(s['medianPhotoErrorMv'], 4)} | {fmt(s['medianPhotoErrorZero'], 4)} | {s['verdict']} |")
    return lines


def image_markdown(s):
    L = []
    o = s["orientation"]
    L += ["", "## Row orientation", "",
          f"- stated rowOrder (main_depth): {o.get('statedRowOrder')}; check: **{o['status']}** "
          f"(log top/bottom depth = {fmt(o.get('metric'))}) - {o['verdict']}",
          f"- --flip-rows {o['flipRowsMode']}; additional row flip applied: {o['extraFlipApplied']}"]
    L += ["", "## Verdict per region (all pairs)", ""] + region_table(s["aggregate"])
    L += ["", "### Jitter compensation hypotheses (median MV error px, all pairs)", "",
          "| region | contract (-j_k + j_k-1) | none | sign flipped | y flipped |", "|---|---|---|---|---|"]
    for name in REPORT_ORDER:
        h = s["aggregate"][name]["jitterHypothesesMedianErrorPx"] or {}
        L.append(f"| {name} | {fmt(h.get('contract'))} | {fmt(h.get('noJitterCompensation'))} | "
                 f"{fmt(h.get('jitterSignFlipped'))} | {fmt(h.get('jitterYFlipped'))} |")
    L += ["", "The hypothesis with the lowest error in the `world` row is the jitter convention the MVs actually follow.",
          "", "## DLSS inputs vs main_*", ""]
    if not s["dlss"]:
        L.append("No dlss_* textures in this capture.")
    else:
        L += ["| frame | motion | motion row flip | motion scale x / y | motion corr (xx, yy) | depth | color |",
              "|---|---|---|---|---|---|---|"]
        for d in s["dlss"]:
            m = d.get("motion") or {}
            corr = m.get("correlation")
            cs = f"{fmt(corr[0][0])}, {fmt(corr[1][1])}" if corr else "n/a"
            dp, cl = d.get("depth") or {}, d.get("color") or {}
            L.append(f"| {d['frame']} | {m.get('status', 'n/a')} | {m.get('rowFlipDetected')} | "
                     f"{m.get('scaleX', 'n/a')} / {m.get('scaleY', 'n/a')} | {cs} | "
                     f"{dp.get('status', 'n/a')} (flip {dp.get('rowFlipDetected')}, corr {fmt(dp.get('correlation'), 4)}) | "
                     f"{cl.get('status', 'n/a')} (flip {cl.get('rowFlipDetected')}, corr {fmt(cl.get('correlation'), 4)}) |")
    L += ["", "## Optic Lock: main_motion in the disc vs optic_motion*n + (og - ogPrev)", ""]
    if not s["optic"]:
        L.append("No optic_motion textures in this capture.")
    else:
        L += ["| frame | pixels | median err px | p95 px | median (main - expected) x,y | err without og term px | status |",
              "|---|---|---|---|---|---|---|"]
        for d in s["optic"]:
            sg = d.get("medianSignedErrorPx") or [None, None]
            L.append(f"| {d['frame']} | {d.get('pixels')} | {fmt(d.get('medianErrorPx'))} | {fmt(d.get('p95ErrorPx'))} | "
                     f"{fmt(sg[0])}, {fmt(sg[1])} | {fmt(d.get('medianErrorWithoutOgTermPx'))} | {d.get('status')} |")
    return L


def build_markdown(s):
    image = s.get("imageAnalysis", True)
    L = ["# Temporal capture analysis", ""] + external_settings_markdown(s) + [
         f"- capture: `{s['capture']}`",
         f"- mode: **{s.get('mode')}**" + ("" if image else " (no textures: image analysis skipped, pose analysis only)"),
         f"- EFT {s.get('eftBuild')}, FuckTheseOptics {s.get('modVersion')}, {s['frames']} frames"
         + (f", {len(s['pairs'])} analysed pairs, {len(s['skippedPairs'])} skipped" if image else ""),
         f"- notes: {s.get('notes')}"]
    if image:
        L.append(f"- MV tolerance: median error <= {s['tolerancePx']} px counts as consistent; at least {s['minBlocks']} "
                 f"matched blocks required; block search radius +-{s['searchRadiusPx']} px")
    if s.get("captureDeviations"):
        L.append(f"- capture deviations from the contract: {s['captureDeviations']}")
    if image:
        L += image_markdown(s)
        if (s.get("fsr3") or {}).get("present"):
            L += fsr3_markdown(s["fsr3"])
    L += pose_markdown(s["pose"])
    if image:
        L += ["", "## Per pair", ""]
        for p in s["pairs"]:
            L += [f"### frames {p['prev']} -> {p['cur']}", "",
                  f"jitter prev {p['jitterPrev']} cur {p['jitterCur']}; images: " + ", ".join(f"`{n}`" for n in p["images"]), ""]
            if p.get("fsr3Cur"):
                m = p["fsr3Cur"]
                L += [f"fsr3 (frame {p['cur']}): renderSize {_list_str(m.get('renderSize'))}, displaySize {_list_str(m.get('displaySize'))}, "
                      f"jitter {_list_str(m.get('jitter'), 4)}, jitterPhaseCount {m.get('jitterPhaseCount')}, "
                      f"opticOrCollimator {m.get('opticOrCollimator')}, reactiveThreshold {m.get('reactiveThreshold')}, "
                      f"externalCommandBuffer {m.get('externalCommandBuffer')}, frameNum {m.get('frameNum')}", ""]
            L += region_table(p["regions"]) + [""]
        if s["skippedPairs"]:
            L += ["## Skipped pairs", ""] + [f"- {k['prev']} -> {k['cur']}: {k['reason']}" for k in s["skippedPairs"]] + [""]
    L += ["## Notes", ""] + [f"- {n}" for n in s["analyzerNotes"]] + [""]
    return "\n".join(L)


# --------------------------------------------------------------------------------------
# Self test
# --------------------------------------------------------------------------------------
class _Tex:
    """Smooth band-limited procedural texture, unit variance, evaluated at continuous coordinates."""

    def __init__(self, rng, n=14, wl=(10.0, 32.0)):
        ang = rng.uniform(0, 2 * math.pi, n)
        k = 2 * math.pi / rng.uniform(wl[0], wl[1], n)
        self.kx, self.ky = k * np.cos(ang), k * np.sin(ang)
        self.ph = rng.uniform(0, 2 * math.pi, n)
        self.n = n

    def __call__(self, x, y):
        v = np.zeros(np.broadcast(x, y).shape, dtype=np.float64)
        for i in range(self.n):
            v += np.cos(self.kx[i] * x + self.ky[i] * y + self.ph[i])
        return v / math.sqrt(self.n / 2.0)


def _write_tex(folder, fname, name, arr, dtype, stated, physical_flip, space):
    a = np.ascontiguousarray(arr[::-1] if physical_flip else arr).astype(DTYPES[dtype])
    a.tofile(os.path.join(folder, fname))
    return {"name": name, "file": fname, "width": int(arr.shape[1]), "height": int(arr.shape[0]),
            "channels": int(arr.shape[2]), "dtype": dtype, "rowOrder": stated, "space": space}


def synthesize_capture(folder):
    W, H, N = 320, 180, 4
    rng = np.random.default_rng(12345)
    tex_w, tex_n, tex_d = _Tex(rng), _Tex(rng), _Tex(rng)
    jit = [(0.25, -0.10), (-0.30, 0.40), (0.10, 0.30), (-0.20, -0.35)]
    m_w = np.array([1.3, -0.7])
    m_n = np.array([0.7, 0.4])
    m_d = np.array([-1.2, 0.6])
    near_offset = np.array([1.5, 0.0])
    cam_near, cam_far = 0.1, 1000.0
    disc_c, disc_r = (110.0, 100.0), 40.0
    og, og_prev, n_opt = np.array([70.0, 60.0]), np.array([70.5, 60.0]), 80
    xs = np.arange(W)[None, :] + 0.5 + np.zeros((H, W))
    ys = np.arange(H)[:, None] + 0.5 + np.zeros((H, W))
    near_rect = (xs >= 208) & (ys < 96)
    disc = np.hypot(xs - disc_c[0], ys - disc_c[1]) <= disc_r
    lin = 5.0 + 0.2 * ys
    lin[near_rect] = 0.6
    zx = cam_far / cam_near - 1.0
    raw_depth = ((1.0 / lin - 1.0 / cam_far) * cam_far / zx).astype(np.float32)
    eye = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]

    # pose block: weapon at 0.5 m in front of the camera that stalls (frame 1), jumps (frame 2) and reverses (frame 3)
    fov_f = 1.0 / math.tan(math.radians(60.0) / 2)
    aspect = W / H
    proj_gl = [fov_f / aspect, 0, 0, 0, 0, fov_f, 0, 0,
               0, 0, -(cam_far + cam_near) / (cam_far - cam_near), -2 * cam_far * cam_near / (cam_far - cam_near), 0, 0, -1, 0]
    weapon_pos = [[0.100, -0.100, -0.5], [0.100, -0.100, -0.5], [0.1006, -0.100, -0.5], [0.1002, -0.100, -0.5]]
    cam_yaw = [0.0, 0.0, 0.0, 0.1]
    fixed_steps = [None, 1, 0, 2]

    frames = []
    for k in range(N):
        j = jit[k]
        u, v = xs - j[0], ys - j[1]
        lum = 0.45 + 0.25 * tex_w(u - k * m_w[0], v - k * m_w[1])
        lum = np.where(near_rect, 0.45 + 0.25 * tex_n(u - k * m_n[0], v - k * m_n[1]), lum)
        lum = np.where(disc, 0.45 + 0.25 * tex_d(u - k * m_d[0], v - k * m_d[1]), lum)
        lum = np.clip(lum, 0.02, 0.98)
        color = np.stack([lum * 0.9, lum, lum * 1.1, np.ones_like(lum)], axis=-1).astype(np.float32)
        mv = np.zeros((H, W, 2), dtype=np.float32)
        mv[...] = (m_w / [W, H]).astype(np.float32)
        mv[near_rect] = ((m_n + near_offset) / [W, H]).astype(np.float32)
        mv[disc] = (m_d / [W, H]).astype(np.float32)
        depth = raw_depth[..., None]
        omv = np.zeros((n_opt, n_opt, 2), dtype=np.float32)
        omv[...] = ((m_d - (og - og_prev)) / n_opt).astype(np.float32)

        textures = [
            _write_tex(folder, f"f{k:02d}_main_color.raw", "main_color", color, "float16", "topDown", True, "internal"),
            _write_tex(folder, f"f{k:02d}_main_motion.raw", "main_motion", mv, "float32", "topDown", True, "internal"),
            _write_tex(folder, f"f{k:02d}_main_depth.raw", "main_depth", depth, "float32", "topDown", True, "internal"),
            _write_tex(folder, f"f{k:02d}_dlss_color.raw", "dlss_color", color, "float16", "bottomUp", False, "dlss"),
            # deliberately row-flipped while claiming bottomUp: the analyzer must detect it
            _write_tex(folder, f"f{k:02d}_dlss_motion.raw", "dlss_motion", mv, "float32", "bottomUp", True, "dlss"),
            _write_tex(folder, f"f{k:02d}_dlss_depth.raw", "dlss_depth", depth, "float32", "bottomUp", False, "dlss"),
            _write_tex(folder, f"f{k:02d}_optic_motion.raw", "optic_motion", omv, "float32", "bottomUp", False, "optic"),
        ]
        c_yaw, s_yaw = math.cos(math.radians(cam_yaw[k])), math.sin(math.radians(cam_yaw[k]))
        pose = {
            "time": 5.0 + k * 0.016, "deltaTime": 0.016, "unscaledDeltaTime": 0.016, "fixedTime": 4.98, "fixedDeltaTime": 0.02,
            "fixedStepsSincePrevFrame": None if k == 0 else fixed_steps[k], "timeScale": 1.0,
            "camera": {"localToWorld": [c_yaw, 0, s_yaw, 0.0, 0, 1, 0, 1.6, -s_yaw, 0, c_yaw, 0.0, 0, 0, 0, 1],
                       "position": [0.0, 1.6, 0.0]},
            "viewmodel": {"firstPerson": True, "isAiming": False,
                          "weaponRoot": {"localToWorld": eye, "cameraSpace": weapon_pos[k]},
                          "leftPalm": {"localToWorld": eye, "cameraSpace": [-0.1 + 0.001 * k, -0.2, -0.4]},
                          "rightPalm": None},
            "notes": "viewmodel transforms unavailable: weapon, weaponRootAnim, rightPalm"}
        frames.append({
            "index": k, "frameCount": 1000 + k, "gapBefore": False, "unscaledTime": 10.0 + k / 60.0,
            "screen": [W, H], "mainPixelRect": [0, 0, W, H], "internal": [W, H],
            "aa": "TemporalAntialiasing", "dlss": True, "ssRatio": 1.0,
            "jitterPixels": [-j[0], -j[1]], "jitterContentShiftPixels": list(j),
            "jitterPixelSpaceStatic": [-j[0], -j[1]],
            "mainView": eye, "mainProjNonJittered": proj_gl, "mainProjJittered": proj_gl, "mainPrevVP": eye,
            "near": cam_near, "far": cam_far,
            "opticLock": {"rtSize": n_opt, "og": og.tolist(), "ogPrev": og_prev.tolist(), "discontinuity": False,
                          "s0Optic": list(disc_c), "jOptic": [80.0, 0.0, 0.0, 80.0],
                          "s0Main": list(disc_c), "jMain": [80.0, 0.0, 0.0, 80.0],
                          "rMask": 0.5, "jitterPixels": list(j)},
            "pose": pose, "textures": textures})
    meta = {"version": 1, "eftBuild": "selftest", "ftoVersion": "selftest", "createdUtc": "2026-01-01T00:00:00Z",
            "notes": "synthetic selftest capture", "frames": frames}
    with open(os.path.join(folder, "capture.json"), "w", encoding="utf-8") as f:
        json.dump(meta, f)


def synthesize_pose_only_capture(folder, motion, dt_ms=8, n=200, fixed_ms=20, relative=False, scale=1.0, settings=None):
    """PoseOnly capture (no textures): weapon moving at a constant velocity in camera space, 50 Hz physics ticks.
    motion 'ticks': the weapon position only changes on a tick; 'smooth': it follows render time.
    relative=True: the weapon instead sways (yaw about the camera y axis at 0.12 rad/s over a constant pitch, 0.02 m/s along y;
    about 0.4 px / 0.12 px per 20 ms tick at scale 1) and carries relRotD (float32-rounded) / relPosD; its plain `cameraSpace`
    position is then quantised to 0.2 mm like the float32 world-matrix path of a real capture. settings -> externalSettings."""
    W, H = 320, 180
    cam_near, cam_far = 0.1, 1000.0
    fov_f = 1.0 / math.tan(math.radians(60.0) / 2)
    proj_gl = [fov_f / (W / H), 0, 0, 0, 0, fov_f, 0, 0,
               0, 0, -(cam_far + cam_near) / (cam_far - cam_near), -2 * cam_far * cam_near / (cam_far - cam_near), 0, 0, -1, 0]
    eye = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]
    frames, prev_ticks = [], 0
    for k in range(n):
        t_ms = k * dt_ms
        ticks = t_ms // fixed_ms
        t = ticks * fixed_ms / 1000.0 if motion == "ticks" else t_ms / 1000.0
        weapon = [0.10 + 0.10 * t, -0.10 + 0.04 * t, -0.5]    # 0.1 m/s along x: 2 mm per 20 ms
        node = {"localToWorld": eye, "cameraSpace": weapon}
        if relative:
            rel_pos = [0.10, -0.10 + scale * 0.02 * t, -0.5]
            yaw = scale * 0.12 * t
            q = _quat_mul(np.array([0.0, math.sin(yaw / 2.0), 0.0, math.cos(yaw / 2.0)]),
                          np.array([math.sin(0.25), 0.0, 0.0, math.cos(0.25)]))
            node = {"localToWorld": eye, "cameraSpace": [round(v / 2e-4) * 2e-4 for v in rel_pos],
                    "relPosD": rel_pos, "relRotD": [float(np.float32(v)) for v in q], "relPrecision": "ancestor"}
        pose = {"time": 5.0 + t_ms / 1000.0, "deltaTime": dt_ms / 1000.0, "unscaledDeltaTime": dt_ms / 1000.0,
                "fixedTime": 4.98 + ticks * fixed_ms / 1000.0, "fixedDeltaTime": fixed_ms / 1000.0,
                "fixedStepsSincePrevFrame": None if k == 0 else int(ticks - prev_ticks), "timeScale": 1.0,
                "camera": {"localToWorld": [1, 0, 0, 0, 0, 1, 0, 1.6, 0, 0, 1, 0, 0, 0, 0, 1], "position": [0.0, 1.6, 0.0]},
                "viewmodel": {"firstPerson": True, "isAiming": False, "weaponRoot": node}}
        prev_ticks = ticks
        frames.append({"index": k, "frameCount": 1000 + k, "gapBefore": False, "unscaledTime": 10.0 + t_ms / 1000.0,
                       "screen": [W, H], "mainPixelRect": [0, 0, W, H], "internal": [W, H],
                       "mainProjNonJittered": proj_gl, "mainProjJittered": proj_gl, "near": cam_near, "far": cam_far,
                       "pose": pose, "textures": []})
    meta = {"version": 1, "mode": "PoseOnly", "eftBuild": "selftest", "ftoVersion": "selftest",
            "createdUtc": "2026-01-01T00:00:00Z", "notes": f"synthetic PoseOnly selftest capture ({motion}, {dt_ms} ms frames)",
            "frames": frames}
    if settings is not None:
        meta["externalSettings"] = settings
    with open(os.path.join(folder, "capture.json"), "w", encoding="utf-8") as f:
        json.dump(meta, f)


def selftest_pose_only(tmp, check):
    last = {}

    def run(name, motion, dt_ms, **kwargs):
        folder = os.path.join(tmp, name)
        os.makedirs(folder)
        synthesize_pose_only_capture(folder, motion, dt_ms=dt_ms, **kwargs)
        out = os.path.join(folder, "analysis")
        summary = analyze_capture(folder, out, log=lambda *_: None)
        last["summary"] = summary
        check(summary["mode"] == "PoseOnly" and summary["imageAnalysis"] is False, f"{name}: mode {summary['mode']}")
        check(summary["pairs"] == [] and summary["orientation"] is None, f"{name}: image analysis was not skipped")
        with open(os.path.join(out, "summary.md"), encoding="utf-8") as md:
            text = md.read()
        check("PoseOnly" in text and "## Viewmodel pose" in text and "## Row orientation" not in text, f"{name}: summary.md content")
        check(os.path.isfile(os.path.join(out, "pose_series.csv")), f"{name}: pose_series.csv missing")
        return summary["pose"], summary["pose"]["continuity"], text, out

    pose, c, text, out = run("pose-ticks", "ticks", 8)
    check(pose["present"] and pose["primaryTransform"] == "weaponRoot", f"pose-ticks: pose {pose.get('primaryTransform')}")
    check(c["verdict"] == V_TICKS, f"pose-ticks: verdict '{c['verdict']}' ({c['reason']})")
    check(c["verdict"] in text, "pose-ticks: verdict missing from summary.md")
    check(c["qualifiedFrames"] == 199, f"pose-ticks: {c['qualifiedFrames']} qualified frames, expected 199")
    check(c["ratioMeanDeltaZeroVsTick"] is not None and c["ratioMeanDeltaZeroVsTick"] < 0.01,
          f"pose-ticks: mean|delta| ratio {c['ratioMeanDeltaZeroVsTick']}, expected ~0")
    check((c["speedFixedStepsCorrelation"] or 0.0) > 0.8, f"pose-ticks: correlation {c['speedFixedStepsCorrelation']}")
    check(c["stallThenJump"]["count"] > 20, f"pose-ticks: stall-then-jump count {c['stallThenJump']['count']}")
    check((c["smoothness"]["ratio"] or 0.0) > 0.5, f"pose-ticks: smoothness ratio {c['smoothness']['ratio']}")
    h = c["fixedStepsHistogram"]
    check(h["0"] + h["1"] == 199 and h["2"] == 0 and h["unknown"] == 1, f"pose-ticks: histogram {h}")
    check(abs(c["frameTime"]["meanMs"] - 8.0) < 1e-6, f"pose-ticks: frame time {c['frameTime']}")
    with open(os.path.join(out, "pose_series.csv"), encoding="utf-8") as f:
        lines = f.read().splitlines()
    check(len(lines) == 201 and lines[0].startswith("frame,time,dt_ms,fixed_steps,weapon_x_mm"), f"pose-ticks: csv {len(lines)} lines")

    pose, c, text, _ = run("pose-smooth", "smooth", 8)
    check(c["verdict"] == V_INTERPOLATED, f"pose-smooth: verdict '{c['verdict']}' ({c['reason']})")
    check(c["verdict"] in text, "pose-smooth: verdict missing from summary.md")
    check(c["ratioMeanSpeedZeroVsTick"] is not None and 0.8 < c["ratioMeanSpeedZeroVsTick"] < 1.2,
          f"pose-smooth: speed ratio {c['ratioMeanSpeedZeroVsTick']}")
    check(c["stallThenJump"]["count"] == 0 and c["zigzag"]["count"] == 0, f"pose-smooth: events {c['stallThenJump']} {c['zigzag']}")
    check((c["smoothness"]["ratio"] if c["smoothness"]["ratio"] is not None else 9.0) < 0.05,
          f"pose-smooth: smoothness ratio {c['smoothness']['ratio']}")

    pose, c, _, _ = run("pose-slow", "smooth", 30)
    check(c["verdict"] == V_INCONCLUSIVE and c["qualifiedFrames"] == 0,
          f"pose-slow: verdict '{c['verdict']}', qualified {c['qualifiedFrames']} (30 ms frames must be inconclusive)")

    # ---- precise relative pose (relRotD / relPosD) and externalSettings ----
    key = "fuckthesephysics.ViewmodelInterpolation.InterpolateFixedTick"

    def settings(at_start, at_end):
        return {key: {"atStart": at_start, "atEnd": at_end}}

    tiny = _quat_delta(np.array([0.0, 0.0, 0.0, 1.0]), np.array([0.0, float(np.float32(math.sin(5e-5))), 0.0, 1.0]))[0]
    check(abs(tiny - 1e-4) < 1e-9, f"quat delta: angle {tiny} rad, expected 1e-4 (acos would lose this)")
    check(external_settings_warnings(settings(True, True)) == [] and len(external_settings_warnings({key: None})) == 1
          and len(external_settings_warnings(settings(True, None))) == 1 and len(external_settings_warnings(None)) == 1,
          "external settings warnings")

    pose, c, text, out = run("pose-legacy", "ticks", 8)
    s = last["summary"]
    check(pose["basis"] == "cameraSpacePosition" and pose["unit"] == "mm" and c["unit"] == "mm",
          f"pose-legacy: basis {pose['basis']} / {c['unit']}")
    check(s["externalSettings"] is None and len(s["externalSettingsWarnings"]) == 1 and "not recorded" in text,
          f"pose-legacy: externalSettings {s['externalSettings']} {s['externalSettingsWarnings']}")
    check(all(r["rotPx"] is None and r["screenPx"] is None for r in pose["frames"]), "pose-legacy: relative columns must be empty")

    pose, c, text, out = run("pose-rel-ticks", "ticks", 8, relative=True, settings=settings(False, False))
    s = last["summary"]
    check(pose["basis"] == "relativeScreenMotion" and pose["unit"] == "px" and c["unit"] == "px",
          f"pose-rel-ticks: basis {pose['basis']} / {c['unit']}")
    check(c["verdict"] == V_TICKS, f"pose-rel-ticks: verdict '{c['verdict']}' ({c['reason']})")
    check(c["verdict"] in text, "pose-rel-ticks: verdict missing from summary.md")
    check(c["qualifiedFrames"] == 199, f"pose-rel-ticks: {c['qualifiedFrames']} qualified frames, expected 199")
    check(c["ratioMeanDeltaZeroVsTick"] is not None and c["ratioMeanDeltaZeroVsTick"] < 0.01,
          f"pose-rel-ticks: motion ratio {c['ratioMeanDeltaZeroVsTick']}, expected ~0")
    check(c["stallThenJump"]["count"] > 20, f"pose-rel-ticks: stall-then-jump count {c['stallThenJump']['count']}")
    check(c["zigzag"]["count"] == 0, f"pose-rel-ticks: zig-zag count {c['zigzag']['count']}")
    check((c["smoothness"]["ratio"] or 0.0) > 0.5, f"pose-rel-ticks: smoothness ratio {c['smoothness']['ratio']}")
    check(c["thresholds"]["minMotion"] == CONT_MIN_MOTION_PX, f"pose-rel-ticks: thresholds {c['thresholds']}")
    rows = pose["frames"]
    check(rows[1]["screenPx"] is not None and rows[1]["screenPx"] < 1e-6 and rows[1]["rotDeg"] < 1e-6,
          f"pose-rel-ticks: tick-less frame moved: {rows[1]['screenPx']} px, {rows[1]['rotDeg']} deg")
    check(rows[3]["fixedSteps"] == 1 and abs(rows[3]["rotPx"] - 0.37412) < 0.002 and abs(rows[3]["transPx"] - 0.12471) < 0.002
          and abs(rows[3]["screenPx"] - 0.39437) < 0.003,
          f"pose-rel-ticks: tick frame rot {rows[3]['rotPx']} / trans {rows[3]['transPx']} / screen {rows[3]['screenPx']} px")
    check(s["externalSettings"] == settings(False, False) and s["externalSettingsWarnings"] == [],
          f"pose-rel-ticks: externalSettings {s['externalSettings']} {s['externalSettingsWarnings']}")
    check("OFF at start, OFF at end" in text and "WARNING" not in text and 0 <= text.find(key) < text.find("- mode:"),
          "pose-rel-ticks: externalSettings must be printed at the top of summary.md")
    check("| rot deg | rot px | trans px | screen px |" in text, "pose-rel-ticks: relative frame table missing")
    with open(os.path.join(out, "pose_series.csv"), encoding="utf-8") as f:
        lines = f.read().splitlines()
    cells = lines[4].split(",")
    check(lines[0].endswith(",rot_deg,rot_px,trans_px,screen_px") and len(cells) == 14 and all(cells[10:]),
          f"pose-rel-ticks: csv header '{lines[0]}' / row '{lines[4]}'")

    pose, c, text, out = run("pose-rel-smooth", "smooth", 8, relative=True, settings=settings(True, True))
    s = last["summary"]
    check(c["verdict"] == V_INTERPOLATED, f"pose-rel-smooth: verdict '{c['verdict']}' ({c['reason']})")
    check(c["ratioMeanSpeedZeroVsTick"] is not None and 0.8 < c["ratioMeanSpeedZeroVsTick"] < 1.2,
          f"pose-rel-smooth: speed ratio {c['ratioMeanSpeedZeroVsTick']}")
    check(c["stallThenJump"]["count"] == 0 and c["zigzag"]["count"] == 0, f"pose-rel-smooth: events {c['stallThenJump']} {c['zigzag']}")
    check((c["smoothness"]["ratio"] if c["smoothness"]["ratio"] is not None else 9.0) < 0.05,
          f"pose-rel-smooth: smoothness ratio {c['smoothness']['ratio']}")
    r = pose["frames"][5]
    check(abs(r["rotDeg"] - math.degrees(0.12 * 0.008)) < 5e-4 and abs(r["rotPx"] - 0.14965) < 0.002
          and abs(r["transPx"] - 0.04988) < 0.001 and abs(r["screenPx"] - 0.15774) < 0.002,
          f"pose-rel-smooth: rot {r['rotDeg']} deg / {r['rotPx']} px, trans {r['transPx']} px, screen {r['screenPx']} px")
    check(r["screenPx"] < r["rotPx"] + r["transPx"] - 0.01, "pose-rel-smooth: screen px must be the vector sum, not the scalar sum")
    check("ON at start, ON at end" in text and "WARNING" not in text, "pose-rel-smooth: externalSettings text")

    pose, c, text, _ = run("pose-rel-changed", "smooth", 8, relative=True, settings=settings(True, False))
    s = last["summary"]
    check(len(s["externalSettingsWarnings"]) == 1 and "changed during the capture" in s["externalSettingsWarnings"][0]
          and "WARNING" in text and "ON at start, OFF at end" in text,
          f"pose-rel-changed: warnings {s['externalSettingsWarnings']}")

    pose, c, _, _ = run("pose-rel-still", "ticks", 8, relative=True, scale=0.1)
    check(c["verdict"] == V_INCONCLUSIVE and "too little weapon motion" in c["reason"],
          f"pose-rel-still: verdict '{c['verdict']}' ({c['reason']})")


def synthesize_fsr3_capture(folder, shift=(-6, 0), display=(640, 360)):
    """Full capture plus FSR3 textures at display scale 2: the alpha snapshots hold a miniature of the frame in their lower-left
    corner, the dilated MVs are -main_motion displaced by `shift` px (dilated(x + shift) = -main(x)), the reactive mask is the
    disc, and the upscaled output / output_hdr are static apart from noise inside the disc (flicker)."""
    synthesize_capture(folder)
    cap = Capture(folder)
    h, w = 180, 320
    dw, dh = display
    hm, wm = h * h // dh, w * w // dw
    rng = np.random.default_rng(777)
    base = None
    for k, frame in enumerate(cap.frames):
        fd = load_frame(cap, frame)
        color, depth = fd.color, fd.depth_raw
        disc = fd.labels == 2
        after = np.zeros((h, w, 4), dtype=np.float32)
        after[:hm, :wm] = area_downscale(color, hm, wm)
        before = after.copy()
        before[..., :3] *= 0.5
        reactive = (disc * 255).astype(np.uint8)[..., None]
        dil = np.roll(-fd.mv, (shift[1], shift[0]), axis=(0, 1))
        if base is None:
            base = fit_size(color, dh, dw).copy()
        up = base.copy()
        up[..., :3] += rng.normal(0.0, 0.002, up[..., :3].shape).astype(np.float32)
        disc_up = fit_size(fd.labels, dh, dw) == 2
        up[disc_up, :3] += rng.normal(0.0, 0.1, (int(disc_up.sum()), 3)).astype(np.float32)
        lock = np.full((dh, dw, 2), 0.5, dtype=np.float32)
        j = frame["jitterContentShiftPixels"]
        frame["ssRatio"] = 0.5
        frame["fsr3"] = {"renderSize": [w, h], "displaySize": [dw, dh], "jitter": [-j[0], -j[1]], "jitterPhaseCount": 8,
                         "opticOrCollimator": True, "reactiveThreshold": 0.05, "externalCommandBuffer": True, "frameNum": 100 + k}
        pre = f"f{k:02d}_"
        frame["textures"] += [
            _write_tex(folder, pre + "fsr3_color.raw", "fsr3_color", color, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_before_alpha.raw", "fsr3_before_alpha", before, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_after_alpha.raw", "fsr3_after_alpha", after, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_reactive.raw", "fsr3_reactive", reactive, "uint8", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_dilated_reactive.raw", "fsr3_dilated_reactive",
                       np.concatenate([reactive, np.zeros_like(reactive)], axis=2), "uint8", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_dilated_motion.raw", "fsr3_dilated_motion", dil, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_dilated_depth.raw", "fsr3_dilated_depth", depth, "float32", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_prepared_color.raw", "fsr3_prepared_color", color, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_lock_status.raw", "fsr3_lock_status", lock, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "fsr3_upscaled.raw", "fsr3_upscaled", up, "float16", "bottomUp", False, "fsr3"),
            _write_tex(folder, pre + "output_hdr.raw", "output_hdr", up, "float16", "bottomUp", False, "output")]
    with open(os.path.join(folder, "capture.json"), "w", encoding="utf-8") as f:
        json.dump(cap.meta, f)


def selftest_fsr3(tmp, check):
    folder = os.path.join(tmp, "fsr3")
    os.makedirs(folder)
    synthesize_fsr3_capture(folder, shift=(-6, 0))
    out = os.path.join(folder, "analysis")
    s = analyze_capture(folder, out, log=lambda *_: None)
    f = s["fsr3"]
    check(f["present"] and len(f["frames"]) == 4 and len(f["pairs"]) == 3, f"fsr3: frames/pairs {len(f.get('frames', []))}/{len(f.get('pairs', []))}")
    if not f["present"]:
        return
    al = f["alignment"]
    check(al["afterAlpha"]["verdict"] == "miniature" and al["beforeAlpha"]["verdict"] == "miniature",
          f"fsr3: snapshot alignment {al['afterAlpha']} / {al['beforeAlpha']}")
    check(al["color"]["verdict"] == "1:1", f"fsr3: fsr3_color alignment {al['color']}")
    check(f["checks"]["colorCheck"]["verdict"] == "identical to main_color"
          and f["checks"]["preparedColorCheck"]["verdict"] == "identical to main_color"
          and f["checks"]["dilatedDepthCheck"]["verdict"] == "identical to main_depth", f"fsr3: checks {f['checks']}")
    reg = f["regions"]
    check(reg["scope_disc"]["reactiveMean"] > 0.99 and reg["scope_disc"]["reactiveFrac"] > 0.99 and reg["world"]["reactiveMean"] < 0.01
          and reg["scope_disc"]["dilatedReactive1Mean"] < 0.01, f"fsr3: reactive stats {reg['scope_disc']} / {reg['world']}")
    check(abs(f["reactiveMiniature"]["areaShare"] - 0.25) < 0.01, f"fsr3: reactiveMiniature {f['reactiveMiniature']}")
    mv = f["motion"]
    sl = mv["slopes"]["world"]
    check(abs(sl["slope"][0] + 1.0) < 0.1 and abs(sl["slope"][1] + 1.0) < 0.1 and "negated" in sl["scaleX"], f"fsr3: slope {sl}")
    for name in ("scope_surround", "all"):
        o = mv["offsets"][name]
        check(o["framesMatched"] == 4 and o["medianShiftPx"] == [-6.0, 0.0], f"fsr3: offset {name}: {o}")
    check("left" in mv["offsets"]["scope_surround"]["verdict"], f"fsr3: offset verdict {mv['offsets']['scope_surround']['verdict']}")
    for key in ("upscaled", "outputHdr"):
        st = f["stability"][key]
        check(st["ratioNormalised"] > 3.0 and st["regions"]["scope_disc"]["meanAbsDL"] > 0.01, f"fsr3: stability {key}: {st['ratioNormalised']}")
    for fr in f["frames"]:
        for img in fr["images"]:
            check(os.path.getsize(os.path.join(out, img)) > 64, f"fsr3: {img} missing or empty")
    for p in f["pairs"]:
        for img in p["images"]:
            check(os.path.getsize(os.path.join(out, img)) > 64, f"fsr3: {img} missing or empty")
    with open(os.path.join(out, "summary.md"), encoding="utf-8") as md:
        text = md.read()
    check("## FSR3 internals" in text and "displaced by" in text and "disc / outside flicker ratio" in text, "fsr3: summary.md section incomplete")


def selftest():
    tmp = tempfile.mkdtemp(prefix="fto-temporal-selftest-")
    failures = []

    def check(cond, msg):
        if not cond:
            failures.append(msg)

    try:
        synthesize_capture(tmp)
        out = os.path.join(tmp, "analysis")
        summary = analyze_capture(tmp, out, flip_mode="auto", radius=24, log=lambda *_: None)
        agg = summary["aggregate"]
        check(summary["orientation"]["status"] == "consistent", f"orientation not consistent: {summary['orientation']}")
        check(len(summary["pairs"]) == 3, f"expected 3 pairs, got {len(summary['pairs'])}")
        for name in ("world", "scope_disc"):
            s = agg[name]
            check(s["blocksMatched"] >= MIN_BLOCKS, f"{name}: only {s['blocksMatched']} matched blocks")
            check(s["medianMvErrorPx"] < 0.25, f"{name}: median MV error {s['medianMvErrorPx']} >= 0.25 px")
            check(s["verdict"].startswith("MV consistent"), f"{name}: verdict '{s['verdict']}'")
        n = agg["near"]
        check(n["blocksMatched"] >= MIN_BLOCKS, f"near: only {n['blocksMatched']} matched blocks")
        check(abs(n["medianMvErrorPx"] - 1.5) <= 0.3, f"near: median MV error {n['medianMvErrorPx']} not 1.5 +- 0.3 px")
        check(n["verdict"].startswith("MVs wrong"), f"near: verdict '{n['verdict']}'")
        check(len(summary["dlss"]) == 4, f"expected dlss checks for 4 frames, got {len(summary['dlss'])}")
        for d in summary["dlss"]:
            m, dp, cl = d.get("motion", {}), d.get("depth", {}), d.get("color", {})
            check(m.get("rowFlipDetected") is True, f"dlss_motion row flip not detected in frame {d['frame']}: {m}")
            check(dp.get("rowFlipDetected") is False and dp.get("status") == "identical to main_depth",
                  f"dlss_depth check wrong in frame {d['frame']}: {dp}")
            check(cl.get("rowFlipDetected") is False and cl.get("status") == "identical to main_color",
                  f"dlss_color check wrong in frame {d['frame']}: {cl}")
        check(len(summary["optic"]) == 4, f"expected optic checks for 4 frames, got {len(summary['optic'])}")
        for d in summary["optic"]:
            check(d.get("medianErrorPx", 99.0) < 0.05, f"optic check frame {d['frame']}: {d}")
        pose = summary["pose"]
        check(pose.get("present") is True and pose.get("primaryTransform") == "weaponRoot", f"pose block not analysed: {pose}")
        if pose.get("present"):
            rows = pose["frames"]
            check(len(rows) == 4 and rows[0]["deltaMm"] is None, "pose: first frame must have no delta")
            check(abs(rows[2]["deltaMagMm"] - 0.6) < 0.01, f"pose: frame 2 delta {rows[2]['deltaMagMm']} mm, expected 0.6")
            expected_px = 0.0006 * (1.0 / math.tan(math.radians(60.0) / 2)) / (320 / 180) / 0.5 * 0.5 * 320
            check(abs(rows[2]["deltaPxMag"] - expected_px) < 0.01, f"pose: frame 2 delta {rows[2]['deltaPxMag']} px, expected {expected_px}")
            check(abs(rows[3]["cameraRotationDeg"] - 0.1) < 0.01, f"pose: frame 3 camera rotation {rows[3]['cameraRotationDeg']} deg, expected 0.1")
            check(abs(rows[1]["transforms"]["leftPalm"]["magMm"] - 1.0) < 0.01, f"pose: leftPalm delta {rows[1]['transforms']}")
            stalls = [e for e in pose["events"] if e["type"] == "stallThenJump"]
            zigzags = [e for e in pose["events"] if e["type"] == "zigzag"]
            check(len(stalls) == 1 and stalls[0]["frames"] == [1, 2], f"pose: stall-then-jump events {stalls}")
            check(len(zigzags) == 1 and zigzags[0]["frames"] == [2, 3], f"pose: zig-zag events {zigzags}")
            check(set(pose["byFixedSteps"].keys()) == {"0", "1", "2"}, f"pose: byFixedSteps {pose['byFixedSteps']}")
        with open(os.path.join(out, "summary.md"), encoding="utf-8") as md:
            check("## Viewmodel pose" in md.read(), "summary.md has no pose section")
        check(analyze_pose([{"index": 0}, {"index": 1}]) == {"present": False}, "pose analysis must report absence for frames without pose")
        for fname in ("summary.md", "summary.json"):
            check(os.path.isfile(os.path.join(out, fname)), f"{fname} missing")
        for p in summary["pairs"]:
            for img in p["images"]:
                path = os.path.join(out, img)
                check(os.path.isfile(path) and os.path.getsize(path) > 64, f"{img} missing or empty")
        selftest_pose_only(tmp, check)
        with open(os.path.join(out, "summary.md"), encoding="utf-8") as md:
            check("FSR3" not in md.read() and summary["fsr3"] == {"present": False}, "a capture without fsr3_* data must have no FSR3 section")
        selftest_fsr3(tmp, check)
    except Exception as ex:  # noqa: BLE001 - report any failure as a selftest failure
        failures.append(f"exception: {type(ex).__name__}: {ex}")
    finally:
        shutil.rmtree(tmp, ignore_errors=True)

    if failures:
        print("SELFTEST FAILED:")
        for f in failures:
            print("  - " + f)
        return 1
    print("selftest passed")
    return 0


def main(argv=None):
    ap = argparse.ArgumentParser(description="Analyze a FuckTheseOptics temporal capture folder.")
    ap.add_argument("capture", nargs="?", help="capture folder containing capture.json")
    ap.add_argument("--out", help="output folder (default <capture>/analysis)")
    ap.add_argument("--flip-rows", choices=("auto", "yes", "no"), default="auto",
                    help="extra row flip applied on top of each texture's stated rowOrder: no = trust the stated "
                         "order, yes = flip everything, auto = flip only if the depth orientation check reports a mismatch")
    ap.add_argument("--search", type=int, default=24, help="block matching search radius in pixels (default 24)")
    ap.add_argument("--max-pairs", type=int, default=0, help="analyse at most this many pairs (0 = all)")
    ap.add_argument("--selftest", action="store_true", help="run the synthetic self test and exit")
    args = ap.parse_args(argv)
    if args.selftest:
        return selftest()
    if not args.capture:
        ap.error("capture folder required (or --selftest)")
    out = args.out or os.path.join(args.capture, "analysis")
    try:
        analyze_capture(args.capture, out, args.flip_rows, args.search, args.max_pairs)
    except (OSError, ValueError, KeyError) as ex:
        print(f"error: {ex}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
