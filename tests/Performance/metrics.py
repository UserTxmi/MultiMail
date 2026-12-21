"""Linux main-process counters; no descendants, X server or host-aggregate CPU."""
import os
from pathlib import Path
import time


def ticks(stat):
    # comm is parenthesized, may contain spaces and right parentheses.
    fields = stat.rsplit(")", 1)[1].split()
    return int(fields[11]) + int(fields[12])  # fields 14 & 15, not child times


def memory(rollup):
    wanted = {"Rss:", "Pss:", "Anonymous:"}
    values = {}
    for line in rollup.splitlines():
        parts = line.split()
        if parts and parts[0] in wanted:
            if len(parts) != 3 or parts[2] != "kB":
                raise ValueError("bad smaps_rollup units")
            values[parts[0][:-1].lower()] = int(parts[1])
    if len(values) != 3 or any(v < 0 for v in values.values()):
        raise ValueError("required memory counters unavailable")
    return values


def sample(pid):
    root = Path("/proc") / str(pid)
    # Timestamp adjacent to ticks, separately from smaps_rollup (which may be slower).
    cpu = ticks((root / "stat").read_text())
    when = time.monotonic()
    return when, cpu, memory((root / "smaps_rollup").read_text())


class Summary:
    """O(1) memory despite long runs. Only no-input intervals enter idle CPU."""
    def __init__(self, hz=None):
        self.hz = os.sysconf("SC_CLK_TCK") if hz is None else hz
        self.seconds = self.cpu_seconds = 0.0
        self.intervals = 0
        self.first = self.last = self.peak = None
        self.samples = 0

    def observe(self, reading):
        values = reading[2]
        self.samples += 1
        if self.first is None:
            self.first = dict(values)
            self.peak = dict(values)
        self.last = dict(values)
        for k, v in values.items():
            self.peak[k] = max(self.peak[k], v)

    def idle(self, previous, current):
        delta, used = current[0] - previous[0], current[1] - previous[1]
        if delta <= 0 or used < 0:
            raise ValueError("invalid monotonic process counters")
        self.seconds += delta
        self.cpu_seconds += used / self.hz
        self.intervals += 1

    def result(self):
        if not self.intervals or not self.seconds or self.first is None:
            raise ValueError("idle interval not measured")
        return {"scope": "application PID only", "memory_unit": "KiB", "memory_first": self.first,
                "memory_last": self.last, "memory_sampled_peak": self.peak, "samples": self.samples,
                "idle_intervals": self.intervals, "idle_seconds": round(self.seconds, 3),
                "idle_cpu_seconds": round(self.cpu_seconds, 4),
                "idle_cpu_percent_one_core": round(100 * self.cpu_seconds / self.seconds, 4)}
