"""Fan tuning helper. Drives fans through the fantec CLI with temporary overrides and logs what happens.

  python tune.py config.json identify          raise one group at a time, so you can see which fans move
  python tune.py config.json noise             timed level sequence for a sound recording
  python tune.py config.json run plan.json     hold a list of duty settings and log temperatures

Overrides expire by themselves, so fans return to their normal control if this script dies.
config.json: {"fantec": "path", "pipe": null, "groups": {"cpu": "fan id", ...},
              "idle": {"cpu": 25, ...}, "levels": {"cpu": [25, 40, 60, 80, 100], ...},
              "limits": [{"match": "DIMM", "max": 48}, ...]}
"""
import json
import subprocess
import sys
import time
from pathlib import Path


class Abort(Exception):
    pass


class TooHot(Abort):
    pass


class Rig:
    def __init__(self, config, log):
        self.cfg = config
        self.groups = config["groups"]
        self.out = open(log, "w", encoding="utf-8", newline="\n")
        self.start = time.monotonic()

    def cli(self, *args):
        pipe = ["--pipe", self.cfg["pipe"]] if self.cfg.get("pipe") else []
        done = subprocess.run([self.cfg["fantec"], *pipe, "--json", *map(str, args)],
                              capture_output=True, text=True, encoding="utf-8", timeout=20)
        if done.returncode:
            raise Abort(f"{args}: {done.stderr.strip() or done.stdout.strip()}")
        return json.loads(done.stdout) if done.stdout.strip() else None

    def set(self, duties, seconds):
        for group, duty in duties.items():
            self.cli("override-fan", self.groups[group], duty, seconds)

    def release(self):
        for fan in self.groups.values():
            try:
                self.cli("override-fan", fan, 0, 0)
            except Exception as error:               # go on with the others
                print("release failed:", fan, error)

    def sample(self, label):
        power = self.cli("get-telemetry")                # first: it waits for the next sensor read
        s = self.cli("get-snapshot")
        fans = {f["id"]: f for f in s["fans"]}
        keys = ("duty", "actual", "rpm", "status")
        row = {
            "t": round(time.monotonic() - self.start, 2), "wall": time.time(), "label": label,
            "fans": {g: {k: fans[i].get(k) for k in keys} for g, i in self.groups.items()},
            "temps": {x["id"] + "|" + x["name"]: x.get("value") for x in s["sensors"] if x["kind"] == "Temperature"},
            "telemetry": {x["id"] + "|" + x["name"]: x.get("value") for x in power["readings"]},
            "lag": s["sequence"] - power["sequence"],    # 0 = same sensor read
        }
        self.out.write(json.dumps(row) + "\n")
        self.out.flush()
        for limit in self.cfg.get("limits", []):
            hits = [(n, v) for n, v in row["temps"].items() if limit["match"].lower() in n.lower()]
            if not hits or all(v is None for _, v in hits):
                raise Abort("no reading for limit " + limit["match"])
            for name, value in hits:
                if value is not None and value >= limit["max"]:
                    raise TooHot(f"{name} reached {value:.1f} (limit {limit['max']})")
        bad = [g for g, f in row["fans"].items() if f["status"] in ("ControlFailed", "SensorMissing", "Critical")]
        if bad:
            raise Abort("not following: " + ", ".join(bad))
        return row

    def hold(self, label, duties, seconds, settle=90):
        """Sets the duties, waits until they are reached, then logs for the given time."""
        self.set(duties, int(settle + seconds + 30))
        deadline = time.monotonic() + settle
        while True:
            row = self.sample(label + " (moving)")
            actual = {g: row["fans"][g]["actual"] for g in duties}
            off = {g: a for g, a in actual.items() if a is not None and abs(a - duties[g]) > 2}
            if not off:
                break
            if time.monotonic() > deadline:
                raise Abort(f"duty not reached: {off}")
            time.sleep(1)
        rows, end = [], time.monotonic() + seconds
        while time.monotonic() < end:
            rows.append(self.sample(label))
            time.sleep(1)
        return rows


def describe(rows, groups):
    parts = []
    for g in groups:
        f = rows[-1]["fans"][g]
        duty = f["duty"] if f["actual"] is None else f["actual"]
        parts.append(f"{g} {duty or 0:.0f} % {f['rpm'] or 0:.0f} RPM")
    return "  ".join(parts)


def identify(rig):
    for group in rig.groups:
        input(f"Press Enter to raise '{group}' to 100 % for 10 s... ")
        print(" ", describe(rig.hold("identify " + group, {**rig.cfg["idle"], group: 100}, 10), [group]))


def noise(rig):
    idle, marker = rig.cfg["idle"], rig.cfg.get("marker") or next(iter(rig.groups))

    def sync():                                       # three loud-quiet swings align the recording with the log
        for _ in range(3):
            rig.hold("sync high", {**idle, marker: 100}, 4)
            rig.hold("sync low", idle, 4)

    sync()
    rig.hold("floor", idle, 12)
    for group, levels in rig.cfg["levels"].items():
        for level in levels:
            print(" ", describe(rig.hold(f"noise {group} {level}", {**idle, group: level}, 12), [group]))
    for i, combo in enumerate(rig.cfg.get("combos", [])):    # checks that the levels add up
        print(" ", describe(rig.hold(f"combo {i}", {**idle, **combo}, 12), rig.groups))
    sync()


def run(rig, plan):
    for i, step in enumerate(plan):
        label = step.get("label", f"step {i}")
        rows = rig.hold(label, {**rig.cfg["idle"], **step["duties"]}, step["seconds"])
        hot = sorted(((v, n.split("|")[1]) for n, v in rows[-1]["temps"].items() if v is not None), reverse=True)[:4]
        print(" ", label, describe(rows, rig.groups), "|", ", ".join(f"{n} {v:.1f}" for v, n in hot))


def main():
    config = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    mode = sys.argv[2]
    if mode not in ("identify", "noise", "run"):
        raise SystemExit(__doc__)
    log = Path(f"tune-{mode}-{time.strftime('%Y%m%d-%H%M%S')}.jsonl")
    rig = Rig(config, log)
    try:
        if mode == "identify":
            identify(rig)
        elif mode == "noise":
            noise(rig)
        else:
            run(rig, json.loads(Path(sys.argv[3]).read_text(encoding="utf-8")))
        print("done,", log)
    except (Exception, KeyboardInterrupt) as error:
        print("stopped:", repr(error))
        if isinstance(error, TooHot):
            print("running every group at 100 % for 60 s")
            try:
                rig.set({g: 100 for g in rig.groups}, 90)
                time.sleep(60)
            except Exception as failure:
                print("could not raise the fans:", failure)
        raise SystemExit(1)
    finally:
        rig.release()


if __name__ == "__main__":
    main()
