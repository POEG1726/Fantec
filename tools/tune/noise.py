"""Reads a phone recording of 'tune.py noise' and reports the level of every step.

  python noise.py recording.wav tune-noise-....jsonl [result.json]

With result.json it also writes result.html: the spectrum of every step as charts, with a table of tones.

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
FRAME = 0.5          # s, FFT length of the published spectra (2 Hz lines)
BANDS = 50 * 2 ** (np.arange(0, 208) / 24)            # Hz, 1/24 octave centres up to about 20 kHz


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


def spectrogram(x, rate, length=HOP, overlap=1):
    """A-weighted power spectrum per frame; each row sums to the mean square of its frame."""
    n = int(rate * length)
    window = np.hanning(n)
    frames = np.lib.stride_tricks.sliding_window_view(x, n)[:: n // overlap] * window
    power = np.abs(np.fft.rfft(frames, axis=1)) ** 2 * 2 / (n * (window**2).sum())
    f = np.fft.rfftfreq(n, 1 / rate)
    return f, power * a_weight(f)


def fine(x, rate, a, b):
    """Mean spectrum of the quieter three quarters of the frames between two times."""
    f, power = spectrogram(x[int(a * rate) : int(b * rate)], rate, FRAME, 2)
    total = power.sum(axis=1)
    return f, power[total <= np.percentile(total, 75)].mean(axis=0)


def bands(f, spectrum):
    """Power per 1/24 octave; lines wider than a band are shared between bands."""
    half, step = 2 ** (1 / 48), f[1] - f[0]
    edges = np.append(BANDS / half, BANDS[-1] * half)
    cumulative = np.append(0, np.cumsum(spectrum))
    return np.diff(np.interp(edges, np.append(f - step / 2, f[-1] + step / 2), cumulative))


def db(power):
    return 10 * np.log10(np.maximum(power, 1e-20))


def slide(level, model):
    """Correlation of the model with every part of the level track."""
    parts = np.lib.stride_tricks.sliding_window_view(level, len(model))
    parts = parts - parts.mean(axis=1, keepdims=True)
    m = model - model.mean()
    return parts @ m / np.sqrt(np.maximum((parts**2).sum(axis=1) * (m**2).sum(), 1e-12))


def align(level, rows):
    """Returns a function from log time to recording time, the correlations it is based on and the clock drift.

    Uses only the swings of the marker group at both ends, where every other fan is steady.
    """
    labels = [r["label"] for r in rows]
    first = next(i for i, name in enumerate(labels) if not name.startswith("sync"))
    last = len(labels) - next(i for i, name in enumerate(reversed(labels)) if not name.startswith("sync"))
    t = np.array([r["t"] for r in rows])
    speed = {g: np.maximum([r["fans"][g]["rpm"] or 0 for r in rows], 1.0) for g in rows[0]["fans"]}
    marker = max(speed, key=lambda g: speed[g][:first].max() / speed[g][:first].min())

    def model(i, j):
        return np.interp(np.arange(t[i], t[j - 1], HOP), t, np.log10(speed[marker]))

    smooth = np.convolve(level, np.ones(5) / 5, "same")      # doors and voices weigh less
    if len(smooth) * HOP < t[-1] - t[0]:
        raise SystemExit("The recording is shorter than the run.")
    begin, end = slide(smooth, model(0, first)), slide(smooth, model(last, len(rows)))
    apart, slack = int(round((t[last] - t[0]) / HOP)), int(5 / HOP)
    best = (-3.0, 0, 0)
    for i in range(min(len(begin), len(end) - apart + slack)):
        low = max(0, i + apart - slack)
        window = end[low : i + apart + slack + 1]
        if len(window):
            j = int(window.argmax())
            best = max(best, (float(begin[i] + window[j]), i, low + j))
    _, i, j = best
    d0, d1 = i * HOP - t[0], j * HOP - t[last]
    return (lambda x: x + d0 + (d1 - d0) * (x - t[0]) / (t[last] - t[0])), [float(begin[i]), float(end[j])], d1 - d0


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


def tones(f, spectrum, rpm, count=6):
    """Peaks that stand at least 7 dB above their surroundings, with the order of the fan speed if one fits."""
    s = db(spectrum)
    found = []
    for i in range(3, len(f) - 3):
        if 60 <= f[i] <= 16000 and s[i] == s[i - 2 : i + 3].max():
            near = np.r_[s[max(0, i - 25) : i - 2], s[i + 3 : i + 26]]
            excess = s[i] - np.median(near)
            if excess >= 7:
                found.append((round(float(excess), 1), round(float(f[i]))))
    out = []
    for excess, hz in sorted(found, reverse=True)[:count]:
        tone = {"hz": hz, "excess": excess}
        order = hz * 60 / rpm if rpm else 0
        if 1 <= round(order) <= 40 and abs(order - round(order)) <= max(0.04, 0.01 * order) and 0.01 * order < 0.25:
            tone["order"] = round(order)
        out.append(tone)
    return out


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
        rpm = {g: round(float(np.mean([r["fans"][g]["rpm"] or 0 for r in step["rows"]]))) for g in step["rows"][0]["fans"]}
        group = step["label"].split(" ")[1] if step["label"].startswith("noise ") else None
        lines, spectrum = fine(x, rate, a, b)
        entry = {
            "label": step["label"], "group": group, "dba": round(float(db(mean.sum())), 2),
            "high": round(float(db(mean[(f >= HIGH[0]) & (f <= HIGH[1])].sum())), 2),
            "spread": round(float(np.percentile(part, 90) - np.percentile(part, 10)), 2),
            "rpm": rpm,
            "tones": tones(lines, spectrum, rpm.get(group)),
            "spectrum": [round(float(v), 1) for v in db(bands(lines, spectrum))],
        }
        result.append(entry)
        print(f"{entry['label']:<22} {entry['dba']:7.2f} dBA  high {entry['high']:7.2f}  spread {entry['spread']:4.1f}", entry["rpm"],
              " ".join(f"{t['hz']} Hz +{t['excess']}" + (f" (x{t['order']})" if "order" in t else "") for t in entry["tones"]))
    if len(sys.argv) > 3:
        keep = BANDS * 2 ** (1 / 48) <= rate / 2
        for entry in result:
            entry["spectrum"] = [v for v, k in zip(entry["spectrum"], keep) if k]
        data = json.dumps({"alignment": quality, "drift": drift, "clipped": clipped,
                           "bands": [round(float(v), 2) for v in BANDS[keep]], "steps": result})
        target = Path(sys.argv[3])
        target.write_text(data, encoding="utf-8")
        page = Path(__file__).with_name("spectrum.html").read_text(encoding="utf-8")
        target.with_suffix(".html").write_text(page.replace("/*DATA*/", data.replace("<", "\\u003c")), encoding="utf-8")


if __name__ == "__main__":
    main()
