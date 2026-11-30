"""Reads a phone recording of 'tune.py noise' and reports the level of every step.

  python noise.py recording.wav tune-noise-....jsonl [result.json]

The recording must be one uncompressed WAV covering the whole run, with automatic gain off and the phone not moved.
Levels are A-weighted dB relative to full scale: differences are meaningful, absolute values are not.
Needs numpy and scipy.
"""
import json
import sys
from pathlib import Path

import numpy as np
from scipy.io import wavfile

HOP = 0.1            # s, one level per hop
EDGE = 1.0           # s cut from both ends of a step
HIGH = 2000, 16000   # Hz, the band of hiss and wind noise, reported on its own


def load(path):
    rate, data = wavfile.read(path)
    full = 1.0 if data.dtype.kind == "f" else (128.0 if data.dtype == np.uint8 else float(np.iinfo(data.dtype).max))
    data = data.astype(np.float64)
    if data.ndim > 1:
        data = data[:, 0]
    if full == 128.0:
        data -= 128.0
    return rate, data / full


def a_weight(f):
    """Power weight of the A curve."""
    f2 = np.maximum(f, 1e-6) ** 2
    ra = 12194**2 * f2**2 / ((f2 + 20.6**2) * np.sqrt((f2 + 107.7**2) * (f2 + 737.9**2)) * (f2 + 12194**2))
    return (ra * 1.2589) ** 2


def spectrogram(x, rate):
    """A-weighted power spectrum per hop; each row sums to the mean square of its frame."""
    n = int(rate * HOP)
    count = len(x) // n
    window = np.hanning(n)
    frames = x[: count * n].reshape(count, n) * window
    power = np.abs(np.fft.rfft(frames, axis=1)) ** 2 * 2 / (n * (window**2).sum())
    f = np.fft.rfftfreq(n, 1 / rate)
    return f, power * a_weight(f)


def db(power):
    return 10 * np.log10(np.maximum(power, 1e-20))


def expected(rows):
    """Rough level over log time from the fan speeds (50 log10 of speed), used only to find the time offset."""
    t = np.array([r["t"] for r in rows])
    energy = sum(np.maximum([r["fans"][g]["rpm"] or 0 for r in rows], 1.0) ** 5 for g in rows[0]["fans"])
    grid = np.arange(t[0], t[-1], HOP)
    return grid, np.interp(grid, t, 10 * np.log10(energy))


def correlate(level, model, low, high):
    """Best shift (in hops) of the model inside the level track, with its correlation."""
    best = (-2.0, 0)
    m = model - model.mean()
    for shift in range(max(0, low), min(len(level) - len(model), high) + 1):
        part = level[shift : shift + len(model)]
        part = part - part.mean()
        scale = np.sqrt((part**2).sum() * (m**2).sum())
        if scale > 0:
            best = max(best, (float((part * m).sum() / scale), shift))
    return best


def align(level, rows):
    """Returns a function from log time to recording time, and the correlations it is based on."""
    grid, model = expected(rows)
    if len(level) < len(model):
        raise SystemExit("The recording is shorter than the run.")
    smooth = np.convolve(level, np.ones(5) / 5, "same")      # doors and voices weigh less
    coarse, shift = correlate(smooth, model, 0, len(smooth))
    labels = [r["label"] for r in rows]
    first = next(i for i, name in enumerate(labels) if not name.startswith("sync"))
    last = len(labels) - next(i for i, name in enumerate(reversed(labels)) if not name.startswith("sync"))
    points, quality = [], [coarse]
    for a, b in ((rows[0]["t"], rows[first]["t"]), (rows[last]["t"], rows[-1]["t"])):
        i, j = int((a - grid[0]) / HOP), int((b - grid[0]) / HOP)
        q, s = correlate(smooth, model[i:j], shift + i - 50, shift + i + 50)
        points.append(((a + b) / 2, (s - i) * HOP - grid[0]))
        quality.append(q)
    (t0, d0), (t1, d1) = points
    return (lambda t: t + d0 + (d1 - d0) * (t - t0) / (t1 - t0)), quality, d1 - d0


def steps(rows):
    """Consecutive rows with one label, without the parts where the fans were still moving."""
    out = []
    for r in rows:
        if r["label"].endswith("(moving)"):
            continue
        if out and out[-1]["label"] == r["label"] and out[-1]["open"]:
            out[-1]["rows"].append(r)
        else:
            out.append({"label": r["label"], "rows": [r], "open": True})
        for s in out[:-1]:
            s["open"] = False
    return [s for s in out if not s["label"].startswith("sync")]


def tones(f, spectrum, count=3):
    """Peaks that stand at least 6 dB above their surroundings."""
    s = db(spectrum)
    found = []
    for i in range(3, len(f) - 3):
        if 60 <= f[i] <= 16000 and s[i] == s[i - 2 : i + 3].max():
            near = np.r_[s[max(0, i - 25) : i - 2], s[i + 3 : i + 26]]
            excess = s[i] - np.median(near)
            if excess >= 6:
                found.append((round(float(excess), 1), round(float(f[i]))))
    return [{"hz": hz, "excess": e} for e, hz in sorted(found, reverse=True)[:count]]


def main():
    if len(sys.argv) < 3:
        raise SystemExit(__doc__)
    rate, x = load(sys.argv[1])
    rows = [json.loads(line) for line in Path(sys.argv[2]).read_text(encoding="utf-8").splitlines()]
    clipped = float(np.mean(np.abs(x) > 0.99))
    f, power = spectrogram(x, rate)
    level = db(power.sum(axis=1))
    to_record, quality, drift = align(level, rows)
    print("alignment", [round(q, 3) for q in quality], f"clock drift {drift:+.2f} s", f"clipped {clipped:.4%}")
    if min(quality) < 0.8:
        print("WARNING: weak alignment, do not trust the levels")
    result = []
    for step in steps(rows):
        a, b = to_record(step["rows"][0]["t"]) + EDGE, to_record(step["rows"][-1]["t"]) - EDGE
        i, j = int(np.ceil(a / HOP)), int(b / HOP)
        if j - i < 20:
            print("too short:", step["label"])
            continue
        part = level[i:j]
        quiet = part <= np.percentile(part, 75)               # drops knocks and voices
        mean = power[i:j][quiet].mean(axis=0)
        entry = {
            "label": step["label"], "dba": round(float(db(mean.sum())), 2),
            "high": round(float(db(mean[(f >= HIGH[0]) & (f <= HIGH[1])].sum())), 2),
            "spread": round(float(np.percentile(part, 90) - np.percentile(part, 10)), 2),
            "rpm": {g: round(float(np.mean([r["fans"][g]["rpm"] or 0 for r in step["rows"]]))) for g in step["rows"][0]["fans"]},
            "tones": tones(f, mean),
        }
        result.append(entry)
        print(f"{entry['label']:<22} {entry['dba']:7.2f} dBA  high {entry['high']:7.2f}  spread {entry['spread']:4.1f}", entry["rpm"],
              " ".join(f"{t['hz']} Hz +{t['excess']}" for t in entry["tones"]))
    if len(sys.argv) > 3:
        Path(sys.argv[3]).write_text(json.dumps({"alignment": quality, "drift": drift, "clipped": clipped, "steps": result}, indent=1))


if __name__ == "__main__":
    main()
