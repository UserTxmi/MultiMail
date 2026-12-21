"""CLI for a private, offline Linux stability campaign. No application code import."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import platform
import signal
import struct
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from records import COUNTS

HARD_MAX = 86400
NAMESPACES = ("mnt", "net", "pid", "ipc")
SOURCES = ("worker.py", "records.py", "private_x.py", "metrics.py")
# The app's published native runtime libraries only. Never mount its directory/config/profile.
LIBRARIES = ("libSkiaSharp.so", "libHarfBuzzSharp.so", "libe_sqlite3.so", "libAvaloniaNative.so")
SYSTEM = ("/usr/bin", "/usr/lib", "/usr/lib64", "/lib", "/lib64",
          "/etc/ld.so.cache", "/etc/fonts", "/usr/share/fontconfig", "/usr/share/fonts",
          "/var/cache/fontconfig", "/usr/share/X11",
          "/usr/share/xkeyboard-config-2",  # Arch/CachyOS XKB symlink target
          "/usr/share/locale", "/usr/share/zoneinfo")

ENV = {"PATH": "/usr/bin:/bin", "HOME": "/home/bench", "XDG_DATA_HOME": "/home/bench/data",
       "XDG_CONFIG_HOME": "/home/bench/config", "XDG_CACHE_HOME": "/home/bench/cache",
       "XDG_STATE_HOME": "/home/bench/state", "XDG_RUNTIME_DIR": "/run/bench", "TMPDIR": "/tmp",
       "DBUS_SESSION_BUS_ADDRESS": "unix:path=/run/no-session-bus",
       "DBUS_SYSTEM_BUS_ADDRESS": "unix:path=/run/no-system-bus", "NO_AT_BRIDGE": "1",
       "XAUTHORITY": "/run/bench/Xauthority", "DISPLAY": ":71", "AVALONIA_SCREEN_SCALE_FACTORS": "1",
       "GSETTINGS_BACKEND": "memory", "GIO_USE_VFS": "local", "LC_ALL": "C.UTF-8", "TZ": "UTC"}


def arguments(argv):
    parser = argparse.ArgumentParser(
        description="Banco Linux x64 sin red para Bundle Mail Native AOT (.NET 10). Salida JSONL por caso.",
        formatter_class=argparse.RawDescriptionHelpFormatter, epilog="""
Ejemplos (ejecutable confiable ya publicado, con sus .so oficiales al lado):
  python3 -I -B tests/Performance/bench.py --binary artifacts/app/BundleMail
  python3 -I -B tests/Performance/bench.py --binary artifacts/app/BundleMail --mode long --accounts 100 --duration 3600

Requiere Python 3.9+ del sistema, SQLite 3, bubblewrap con namespaces de usuario/red/PID/IPC,
Xvfb, X11 y XTest del sistema. No instala nada ni usa el display, HOME, bus o llavero personal.
0/1/10/50/100 cuentas Gmail ficticias, 50 cabeceras/cuenta. Sin oauth.local.json. Xvfb y
ventana a 1920x1046; CPU del PID (% de un núcleo, sin dividir por CPU disponibles), memoria
RSS/PSS/anónima en KiB. Las lecturas se validan con LRU tras cierre normal, no contando clics.
Muestreo agregado/acotado, sin umbral de velocidad. Preparación y cierre consumen el presupuesto.
El LRU final nativo comprueba cantidad y destinos; no reconstruye todo el orden de clics.
En una ejecución APARTE, --audit-reads verifica la secuencia con una fila adicional de SQLite,
sin informar métricas de rendimiento. No modifica el esquema de las campañas medidas.
Reposo significa intervalo sin entrada de usuario (incluye actividad de fondo de la app).
No estima latencia de renderizado ni memoria de descendientes. Un ELF no demuestra por sí solo
procedencia Native AOT: conservá el SHA y el registro de publicación. Salida != 0 si no se verificó.""")
    parser.add_argument("--binary", type=Path, required=True, help="ruta al ELF Linux x64 confiable")
    parser.add_argument("--audit-reads", action="store_true", help="sólo auditoría de secuencia, sin medir rendimiento")
    parser.add_argument("--mode", choices=("short", "long"), default="short", help="corto o prolongado")
    parser.add_argument("--duration", type=int, help="presupuesto TOTAL en segundos (máx. 86400)")
    parser.add_argument("--accounts", default="0,1,10,50,100", help="subconjunto sin repetir, separado por comas")
    parser.add_argument("--startup-timeout", type=int, default=20, help="límite operativo de inicio por proceso en s, sujeto al presupuesto")
    parser.add_argument("--sample-every", type=int, default=2, help="intervalo objetivo en segundos (mín. 1)")
    parser.add_argument("--cycle-every", type=int, help="intervalo objetivo entre pares de aperturas (mín. 2 s)")
    a = parser.parse_args(argv)
    try:
        a.accounts = [int(x) for x in a.accounts.split(",")]
    except ValueError:
        parser.error("lista de cuentas no válida")
    if not a.accounts or len(set(a.accounts)) != len(a.accounts) or any(x not in COUNTS for x in a.accounts):
        parser.error("use sólo 0,1,10,50,100, sin repeticiones")
    if a.duration is None:
        a.duration = 30 * len(a.accounts) if a.mode == "short" else 3600
    if a.cycle_every is None:
        a.cycle_every = 4 if a.mode == "short" else 60
    if not 15 * len(a.accounts) <= a.duration <= HARD_MAX:
        parser.error("reserve al menos 15 s/caso; máximo 24 h en total")
    if not 1 <= a.startup_timeout <= 600:
        parser.error("límite de inicio fuera de rango (1–600 s)")
    if not 1 <= a.sample_every <= 3600 or not 2 <= a.cycle_every <= 3600:
        parser.error("intervalo fuera de rango")
    return a


def elf(path, executable=False, deadline=None):
    if path.is_symlink() or not path.is_file() or (executable and not os.access(path, os.X_OK)):
        raise ValueError("expected a regular, non-symlink executable/library")
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        hdr = stream.read(64)
        if (len(hdr) != 64 or hdr[:6] != b"\x7fELF\x02\x01" or
                struct.unpack_from("<HH", hdr, 16) not in ((2, 62), (3, 62))):
            raise ValueError("expected a native Linux x86-64 ELF image")
        digest.update(hdr)
        for block in iter(lambda: stream.read(1 << 20), b""):
            if deadline is not None and time.monotonic() >= deadline:
                raise RuntimeError("campaign deadline during ELF hashing")
            digest.update(block)
    return digest.hexdigest()


def command(binary, libs, count, end, interval, cycle, expected, audit=False, startup_timeout=20):
    args = ["/usr/bin/bwrap", "--unshare-user", "--unshare-net", "--unshare-pid", "--unshare-ipc",
            "--unshare-uts", "--die-with-parent", "--new-session", "--cap-drop", "ALL", "--clearenv"]
    for name in SYSTEM:
        if Path(name).exists():
            args += ["--ro-bind", name, name]
    args += ["--symlink", "usr/bin", "/bin", "--proc", "/proc", "--dev", "/dev",
             "--perms", "1777", "--tmpfs", "/tmp", "--tmpfs", "/home", "--tmpfs", "/run", "--dir", "/home/bench",
             "--dir", "/run/bench", "--chdir", "/", "--ro-bind", str(binary), "/inputs/BundleMail"]
    for lib in libs:
        args += ["--ro-bind", str(lib), "/inputs/" + lib.name]
    for name in SOURCES:
        args += ["--ro-bind", str(HERE / name), "/bench/" + name]
    for k, v in ENV.items():
        args += ["--setenv", k, v]
    ns = [str(os.stat("/proc/self/ns/" + n).st_ino) for n in NAMESPACES]
    return args + ["--", "/usr/bin/python3", "-I", "-B", "/bench/worker.py", str(count),
                   str(end), str(interval), str(cycle), json.dumps(expected, sort_keys=True), str(int(audit)), str(startup_timeout), *ns]


class InfrastructureUnavailable(RuntimeError):
    pass


def run_worker(cmd, deadline, audit=False):
    # bwrap PID namespace/reaper + die-with-parent contain descendants on ALL exits.
    proc = subprocess.Popen(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            start_new_session=True, env={"PATH": "/usr/bin:/bin", "LC_ALL": "C"})
    try:
        try:
            out, _ = proc.communicate(timeout=max(0, deadline - time.monotonic()))
        except subprocess.TimeoutExpired:
            raise RuntimeError("case deadline exceeded") from None
        if not out:
            raise InfrastructureUnavailable("private namespace or worker startup unavailable (no result)")
        data = json.loads(out)
        if proc.returncode or data.get("status") != ("reads_verified" if audit else "measured"):
            raise RuntimeError(data.get("error", "private worker failed"))
        return data
    finally:
        if proc.poll() is None:
            proc.kill()
        proc.wait()
        proc.stdout.close()


def emit(**data):
    print(json.dumps(data, sort_keys=True, ensure_ascii=False), flush=True)


def main(argv=None):
    args = arguments(argv)
    started = time.monotonic()
    end = started + args.duration
    try:
        if platform.system() != "Linux" or platform.machine() != "x86_64":
            raise ValueError("Linux x86_64 is required")
        binary = args.binary.absolute()
        if not binary.is_file() or binary.is_symlink() or not os.access(binary, os.X_OK):
            raise ValueError("invalid executable path")
        for exe in ("/usr/bin/bwrap", "/usr/bin/Xvfb", "/usr/bin/python3"):
            if not os.access(exe, os.X_OK):
                raise RuntimeError("missing host prerequisite: " + exe.rsplit("/", 1)[1])
        sha = elf(binary, executable=True, deadline=end)
        libs = [binary.parent / n for n in LIBRARIES if (binary.parent / n).exists()]
        hashes = {p.name: elf(p, deadline=end) for p in libs}
        emit(type="campaign", utc=datetime.now(timezone.utc).isoformat(), binary_sha256=sha,
             native_libraries_sha256=hashes, audit_only=args.audit_reads, kernel=platform.release(), mode=args.mode, accounts=args.accounts,
             budget_seconds=args.duration, provenance="supplied ELF; build provenance is external",
             scope="synthetic offline workload; not a provider/network or keyring benchmark")
        failures, attempted = [], []
        for i, count in enumerate(args.accounts):
            attempted.append(count)
            now = time.monotonic()
            finish = now + (end - now) / (len(args.accounts) - i)
            if finish - now < 8:
                raise RuntimeError("insufficient remaining campaign budget")
            try:
                data = run_worker(command(binary, libs, count, finish - 0.3, args.sample_every, args.cycle_every,
                                          {"BundleMail": sha, **hashes}, args.audit_reads, args.startup_timeout),
                                  finish, args.audit_reads)
            except (RuntimeError, OSError, ValueError) as e:
                emit(type="case", accounts=count, status="not_measured", error=str(e),
                     wall_seconds=round(time.monotonic() - now, 3))
                failures.append(count)
                if isinstance(e, InfrastructureUnavailable):
                    break  # Nothing is gained by reattempting denied namespaces for each account count.
                continue
            emit(type="case", accounts=count, wall_seconds=round(time.monotonic() - now, 3), **data)
        emit(type="end", status="incomplete" if failures else "complete", failed_accounts=failures,
             unattempted_accounts=[n for n in args.accounts if n not in attempted],
             wall_seconds=round(time.monotonic() - started, 3))
        return 1 if failures else 0
    except (ValueError, RuntimeError, OSError) as e:
        emit(type="error", status="not_measured", error=str(e))
        return 1
    except KeyboardInterrupt:
        emit(type="end", status="interrupted")
        return 130


if __name__ == "__main__":
    def interrupt(_signo, _frame):
        raise KeyboardInterrupt
    signal.signal(signal.SIGTERM, interrupt)
    raise SystemExit(main())
