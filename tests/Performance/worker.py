"""Internal entry point, invoked by bench.py ONLY inside its fresh namespaces."""
import hashlib
import json
import os
from pathlib import Path
import signal
import sqlite3
import subprocess
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))
from metrics import sample, Summary
from private_x import Display, DISPLAY, HEIGHT, WIDTH, auth_file
from records import COUNTS, seed, verify_reads


def private_environment(host_namespaces):
    names = ("mnt", "net", "pid", "ipc")
    if len(host_namespaces) != len(names) or any(
            os.stat("/proc/self/ns/" + n).st_ino == int(host)
            for n, host in zip(names, host_namespaces)):
        raise RuntimeError("worker requires distinct mount/network/PID/IPC namespaces")
    interfaces = {s.split(":", 1)[0].strip() for s in Path("/proc/net/dev").read_text().splitlines()[2:]}
    if interfaces != {"lo"}:
        raise RuntimeError("private network must have loopback only")
    if (os.environ.get("DISPLAY") != DISPLAY or os.environ.get("HOME") != "/home/bench"
            or os.getenv("XDG_DATA_HOME") != "/home/bench/data"
            or os.getenv("XAUTHORITY") != "/run/bench/Xauthority"
            or os.getenv("DBUS_SESSION_BUS_ADDRESS") != "unix:path=/run/no-session-bus"
            or os.getenv("DBUS_SYSTEM_BUS_ADDRESS") != "unix:path=/run/no-system-bus"):
        raise RuntimeError("unexpected worker environment")
    if any(p.exists() for p in (Path("/tmp/.X11-unix/X71"), Path("/run/no-session-bus"),
                                Path("/run/no-system-bus"), Path("/home/bench/data"))):
        raise RuntimeError("worker environment is not fresh")


def snapshot(source, target, expected):
    # Only these named, host-pinned ELF inputs are present in /inputs. The copy
    # actually executed is private: replacement in the publish dir cannot change it.
    allowed = {"BundleMail", "libSkiaSharp.so", "libHarfBuzzSharp.so", "libe_sqlite3.so", "libAvaloniaNative.so"}
    if ("BundleMail" not in expected or not set(expected) <= allowed
            or {p.name for p in source.iterdir()} != set(expected)):
        raise RuntimeError("runtime inventory mismatch")
    target.mkdir(mode=0o700, exist_ok=False)
    for name, digest in expected.items():
        h = hashlib.sha256()
        copy = target / name
        with (source / name).open("rb") as inp, copy.open("xb") as out:
            for chunk in iter(lambda: inp.read(1 << 20), b""):
                h.update(chunk)
                out.write(chunk)
        if h.hexdigest() != digest:
            raise RuntimeError("runtime fingerprint mismatch")
        copy.chmod(0o500 if name == "BundleMail" else 0o400)
    return target / "BundleMail"


def launch(argv, env=None):
    return subprocess.Popen(argv, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                            close_fds=True, env=env)


def stop(child):
    if child is None:
        return
    if child.poll() is None:
        child.terminate()
        try:
            child.wait(timeout=1)
        except subprocess.TimeoutExpired:
            child.kill()
    child.wait()


def check(child, name):
    if child is not None and child.poll() is not None:
        raise RuntimeError(name + " exited prematurely (exit " + str(child.returncode) + ")")


def until(predicate, end, processes, reason):
    while True:
        for proc, name in processes:
            check(proc, name)
        result = predicate()
        if result:
            return result
        left = end - time.monotonic()
        if left <= 0:
            raise RuntimeError(reason)
        time.sleep(min(left, 0.1))


def pause(seconds, processes):
    target = time.monotonic() + seconds
    until(lambda: time.monotonic() >= target, target + 0.1, processes, "wait expired")


def owns_lock(pid, lock):
    for fd in Path(f"/proc/{pid}/fd").iterdir():
        try:
            if os.readlink(fd) == str(lock):
                return True
        except FileNotFoundError:
            continue
    return False


def workload(count, cutoff, interval, period, x, procs, pid):
    # Bound both sampling and interaction counts, not just result storage.
    observed = time.monotonic()
    span = cutoff - observed
    if span < (3.1 if count else 0.5):
        raise RuntimeError("no time for both idle sample and cached reading evidence")
    interval = max(interval, span / 1024)
    period = max(period, span / 512)
    due = observed if count else float("inf")
    result, hits, pairs, interaction = Summary(), 0, 0, 0.0
    result.observe(sample(pid))
    while (left := cutoff - time.monotonic()) > 0.08:
        now = time.monotonic()
        if count and now >= due and left >= 1.3:
            for top in (True, False):
                x.select(top=top)
                pause(0.55, procs)  # allow the UI/cache work to settle; do not treat this window as idle
                hits += 1
            interaction += time.monotonic() - now
            pairs += 1
            due = time.monotonic() + (0.25 if pairs == 1 else period)
            result.observe(sample(pid))
        else:
            idle = min(interval, left, due - now if due > now else left)
            if idle <= 0:
                continue
            start = sample(pid)
            pause(idle, procs)
            finish = sample(pid)
            result.idle(start, finish)
            result.observe(finish)
    if count and pairs < 2:
        raise RuntimeError("repeated opening of both messages not exercised")
    return (hits, {"observation_seconds": round(time.monotonic() - observed, 3),
                   "input_and_settle_seconds": round(interaction, 3), "input_pairs": pairs, **result.result()})


def execute(count, end, interval, period, expected, host_namespaces, audit=False, startup_timeout=20):
    if count not in COUNTS or not (1 <= interval <= 3600 and 2 <= period <= 3600 and 1 <= startup_timeout <= 600):
        raise ValueError("invalid case")
    start = time.monotonic()
    if not 0 < end - start <= 86400:
        raise ValueError("invalid deadline")
    private_environment(host_namespaces)
    os.umask(0o077)
    home = Path("/home/bench")
    home.chmod(0o700)
    Path("/run/bench").chmod(0o700)
    for key in ("XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME"):
        Path(os.environ[key]).mkdir(mode=0o700, exist_ok=False)
    profile = Path(os.environ["XDG_DATA_HOME"]) / "MultiMail"
    binary = snapshot(Path("/inputs"), home / "runtime", expected)
    db = seed(profile, count, audit)
    auth = Path("/run/bench/Xauthority")
    auth_file(auth)
    return drive(binary, profile, db, auth, count, start, end, interval, period, audit, startup_timeout)


def drive(binary, profile, db, auth, count, start, end, interval, period, audit=False, startup_timeout=20):
    x, server, app = None, None, None
    cutoff = end - min(10.0, max(3.2, 0.07 * (end - start)))  # graceful shutdown, release exclusive cache lock and validate
    try:
        x = Display()
        server = launch(["/usr/bin/Xvfb", DISPLAY, "-screen", "0", f"{WIDTH}x{HEIGHT}x24", "-dpi", "96",
                         "-nolisten", "tcp", "-auth", str(auth), "-noreset"])
        until(x.connect, min(cutoff, time.monotonic() + startup_timeout), [(server, "Xvfb")], "private Xvfb unavailable")
        app = launch([str(binary)], env={**os.environ, "LD_LIBRARY_PATH": str(binary.parent)})
        procs = [(server, "Xvfb"), (app, "application")]
        win = until(lambda: x.window(app.pid) if owns_lock(app.pid, profile / "instance.lock") else None,
                    min(cutoff, time.monotonic() + startup_timeout), procs, "main window or synthetic profile lock missing")
        x.configure(win)
        ready = time.monotonic()
        pause(1.75, procs)
        if audit:
            hits = 0
            for i in range(4 if count else 0):
                if time.monotonic() + 0.55 > cutoff:
                    raise RuntimeError("no time for full reading audit")
                x.select(top=(i % 2 == 0))
                pause(0.55, procs)
                hits += 1
            extra = {}  # This instrumented path emits NO performance measurements.
        else:
            hits, measured = workload(count, cutoff, interval, period, x, procs, app.pid)
            extra = {"ready_after_case_start_s": round(ready-start, 3), "measurements": measured}
        check(app, "application")
        if x.geometry(win) != (0, 0, WIDTH, HEIGHT):
            raise RuntimeError("main window geometry changed during observation")
        x.request_close(win)
        try:
            rc = app.wait(timeout=max(0.05, end - time.monotonic() - 0.3))
        except subprocess.TimeoutExpired:
            raise RuntimeError("graceful exit timed out; no verified result") from None
        if rc != 0:
            raise RuntimeError("application returned nonzero; no verified result")
        evidence = verify_reads(db, count, hits, audit)
        if (profile / "oauth.local.json").exists():
            raise RuntimeError("unexpected OAuth configuration")
        return {"status": "reads_verified" if audit else "measured", "headers": count * 50, "screen_and_window": [WIDTH, HEIGHT],
                "app_exit": rc, "profile": "synthetic Gmail", "reads": evidence, **extra}
    finally:
        stop(app)
        try:
            if x is not None and server is not None and server.poll() is None:
                x.finish()
        finally:
            stop(server)
        # All writable paths are mounted inside this case's namespace. Destruction is
        # independent of Python cleanup, including kill, timeout or Xlib fatal I/O.


def main(argv):
    try:
        if len(argv) != 11 or argv[5] not in ("0","1"):
            raise ValueError("internal worker only")
        data = execute(int(argv[0]), float(argv[1]), int(argv[2]), int(argv[3]), json.loads(argv[4]), argv[7:], argv[5] == "1", int(argv[6]))
        print(json.dumps(data), flush=True)
        return 0
    except (RuntimeError, ValueError, OSError, sqlite3.Error) as e:
        print(json.dumps({"status": "not_measured", "error": str(e)}), flush=True)
        return 1


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))
    raise SystemExit(main(sys.argv[1:]))
