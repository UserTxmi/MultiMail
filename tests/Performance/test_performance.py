"""Offline unit/CLI tests. Doubles below never represent application or Xvfb measurements."""
from contextlib import closing, redirect_stdout
import hashlib
import io
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import Mock, call, patch

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import bench
import metrics
import private_x
import records
import worker


def touch(db, row):
    # Test-only model of MailCache.GetBody, never used in a campaign.
    with closing(sqlite3.connect(db)) as con, con:
        con.execute("UPDATE bodies SET touched=(SELECT MAX(touched)+1 FROM bodies) WHERE header=?", (row,))


class Fixtures(unittest.TestCase):
    def test_all_five_sizes_charge_types_order_and_privacy(self):
        with tempfile.TemporaryDirectory() as tmp:
            for count in records.COUNTS:
                with self.subTest(count=count):
                    profile = Path(tmp) / str(count)
                    db = records.seed(profile, count)
                    self.assertEqual({f.name for f in profile.iterdir()}, {"accounts.json","preferences.json","mail.sqlite"})
                    self.assertEqual(profile.stat().st_mode & 0o777, 0o700)
                    for path in profile.iterdir():
                        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
                    accounts = json.loads((profile / "accounts.json").read_text())
                    self.assertEqual(len(accounts), count)
                    self.assertEqual(len({a["Id"] for a in accounts}), count)
                    self.assertTrue(all(a["User"].endswith("@example.invalid") and not a["Removing"]
                                        and a["Host"] == "gmail.googleapis.com" and a["Port"] == 0
                                        and a["ClientId"].endswith(".apps.googleusercontent.com") for a in accounts))
                    self.assertEqual(json.loads((profile / "preferences.json").read_text()), {"View":0})
                    n = 50 * count
                    with closing(sqlite3.connect(db)) as con:
                        scalar = lambda sql: con.execute(sql).fetchone()[0]
                        self.assertEqual(scalar("PRAGMA application_id"), 0x424D4301)
                        self.assertEqual(scalar("PRAGMA user_version"), 1)
                        self.assertEqual(scalar("PRAGMA integrity_check"), "ok")
                        self.assertFalse(list(con.execute("PRAGMA foreign_key_check")))
                        self.assertEqual(scalar("SELECT COUNT(*) FROM bodies b JOIN headers h ON h.id=b.header"), n)
                        self.assertEqual(scalar("SELECT COUNT(*) FROM headers WHERE typeof(uid)='blob' AND folder='INBOX' AND validity=1"), n)
                        groups = dict(con.execute("SELECT account,COUNT(*) FROM headers GROUP BY account"))
                        self.assertEqual(groups, {records.cache_id(a):50 for a in accounts})
                        total = scalar("SELECT COALESCE(SUM(charge),0) FROM headers") + scalar("SELECT COALESCE(SUM(charge),0) FROM bodies")
                        self.assertEqual(scalar("SELECT bytes FROM usage"), total)
                        if n:
                            self.assertEqual(records.cache_id(accounts[0]), "634fa3d7-cfee-5967-7e37-9ed66ad3f1a9")
                            rows = list(con.execute("SELECT id FROM headers ORDER BY utc DESC LIMIT 2"))
                            self.assertEqual(rows, [(n,), (n - 1,)])
                            self.assertEqual(scalar("SELECT count(*) FROM headers WHERE charge != 96+5+length(sender)+length(subject)+length(uid)"),0)
                            self.assertEqual(scalar("SELECT count(*) FROM bodies WHERE charge != 16+length(text)"),0)

    def test_existing_profile_and_invalid_count_preserved(self):
        with tempfile.TemporaryDirectory() as tmp:
            profile = Path(tmp) / "profile"
            profile.mkdir()
            sentinel = profile / "untouched"
            sentinel.write_text("test")
            with self.assertRaises(FileExistsError):
                records.seed(profile, 1)
            with self.assertRaises(ValueError):
                records.seed(profile / "other", 2)
            self.assertEqual([sentinel], list(profile.iterdir()))

    def test_lru_exact_total_targets_non_targets_and_missing_reads(self):
        with tempfile.TemporaryDirectory() as tmp:
            db = records.seed(Path(tmp) / "data", 1)
            with self.assertRaisesRegex(ValueError, "not verified"):
                records.verify_reads(db, 1, 4)
            for row in (50,49):
                touch(db, row)
            with self.assertRaisesRegex(ValueError, "incomplete"):
                records.verify_reads(db, 1, 2)
            for row in (50,49):
                touch(db, row)
            self.assertEqual(records.verify_reads(db, 1, 4)["verified_hits"], 4)
            for count in (3, 6):
                with self.subTest(count=count), self.assertRaises(ValueError):
                    records.verify_reads(db, 1, count)
            touch(db, 48)
            touch(db, 49)
            with self.assertRaisesRegex(ValueError, "not verified"):
                records.verify_reads(db, 1, 6)
            with closing(sqlite3.connect(db)) as con, con:
                con.execute("DELETE FROM headers WHERE id=1")
            with self.assertRaisesRegex(ValueError, "inventory"):
                records.verify_reads(db, 1, 6)

    def test_order_audit_separate_from_uninstrumented_database(self):
        with tempfile.TemporaryDirectory() as tmp:
            for label, audit, seq in [("native",False,(50,50,50,49)),("right",True,(50,49,50,49)),
                                      ("wrong",True,(50,50,50,49))]:
                db = records.seed(Path(tmp)/label, 1, audit=audit)
                with closing(sqlite3.connect(db)) as con:
                    self.assertEqual(con.execute("SELECT count(*) FROM sqlite_schema WHERE name='perf_lru'").fetchone()[0],int(audit))
                for row in seq:
                    touch(db,row)
                if label == "wrong":
                    # Identical final native LRU and hit total, but second read was on the wrong body.
                    with self.assertRaisesRegex(ValueError,"sequence witness"):
                        records.verify_reads(db,1,4,audit=True)
                else:
                    self.assertEqual(records.verify_reads(db,1,4,audit=audit)["order_verified"],audit)

    def test_empty_roster_has_no_fake_hits(self):
        with tempfile.TemporaryDirectory() as tmp:
            db = records.seed(Path(tmp) / "case", 0)
            self.assertEqual(records.verify_reads(db, 0, 0)["verified_hits"], 0)
            with self.assertRaises(ValueError):
                records.verify_reads(db, 0, 1)


class Metrics(unittest.TestCase):
    def test_ticks_bracketed_comm_and_units(self):
        # state through cmajflt, then utime and stime. Exclude child ticks.
        self.assertEqual(metrics.ticks("101 (a ) b) S " + "0 "*10 + "123 17 5500 230"), 140)
        self.assertEqual(metrics.memory("Some: 55 kB\nRss: 12 kB\nPss: 10 kB\nAnonymous: 7 kB"),
                         {"rss":12,"pss":10,"anonymous":7})
        for invalid in ("Rss: 7 kB", "Rss: 1 MB\nPss: 1 kB\nAnonymous: 0 kB"):
            with self.assertRaises(ValueError):
                metrics.memory(invalid)

    def test_weighted_one_core_cpu_no_artificial_100_percent_cap(self):
        s = metrics.Summary(hz=100)
        values = [{"rss": i, "pss": i//2, "anonymous":i//4} for i in (8,16,12)]
        a,b,c = [(t,cpu,m) for t,cpu,m in zip((1,2,5),(0,200,600),values)]
        for r in (a,b,c):
            s.observe(r)
        s.idle(a,b)
        s.idle(b,c)
        out = s.result()
        self.assertEqual(out["idle_cpu_percent_one_core"],150.0)
        self.assertEqual(out["memory_sampled_peak"], values[1])
        self.assertEqual(out["memory_last"],values[2])
        with self.assertRaises(ValueError):
            s.idle(c,b)

    def test_real_linux_counters_of_this_test_process_only(self):
        first = metrics.sample(os.getpid())
        time.sleep(0.03)
        last = metrics.sample(os.getpid())
        s = metrics.Summary()
        s.observe(first)
        s.observe(last)
        s.idle(first,last)
        self.assertGreater(s.result()["memory_last"]["rss"],0)
        self.assertGreaterEqual(s.result()["memory_last"]["pss"],0)
        self.assertGreater(s.seconds,0)


class Controls(unittest.TestCase):
    def test_cli_invalid_path_no_work(self):
        with tempfile.TemporaryDirectory() as tmp:
            for path in (Path(tmp)/"absent",Path(tmp)):
                result = subprocess.run([sys.executable, "-I","-B",str(HERE/"bench.py"),"--binary",str(path)],
                                        stdout=subprocess.PIPE, timeout=5)
                self.assertNotEqual(result.returncode,0)
                self.assertEqual(json.loads(result.stdout)["status"],"not_measured")

    def test_cli_invalid_budget_counts_intervals(self):
        for args in (["--accounts","1,1"],["--accounts","51"],["--accounts","x"],["--duration","86401"],
                     ["--duration","1"],["--sample-every","0"],["--cycle-every","1"]):
            with patch("sys.stderr", new=io.StringIO()), self.assertRaises(SystemExit):
                bench.arguments(["--binary","app",*args])
        args = bench.arguments(["--binary","app","--mode","long","--accounts","100","--duration","86400"])
        self.assertEqual((args.duration,args.accounts), (86400,[100]))

    def test_missing_virtual_server_never_launches_anything(self):
        real = os.access
        def absent(p, mode):
            return False if p == "/usr/bin/Xvfb" else True if p == "/usr/bin/bwrap" else real(p,mode)
        with patch.object(bench.os,"access",side_effect=absent), patch.object(bench,"run_worker") as run, redirect_stdout(io.StringIO()) as out:
            self.assertNotEqual(bench.main(["--binary","/usr/bin/true"]),0)
        run.assert_not_called()
        self.assertIn("Xvfb", json.loads(out.getvalue())["error"])

    def test_nonelf_and_untrusted_symlink_rejected(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            f = root/"bad"
            f.write_bytes(b"not elf")
            with self.assertRaises(ValueError):
                bench.elf(f)
            link = root/"alias"
            link.symlink_to("/usr/bin/true")
            with self.assertRaises(ValueError):
                bench.elf(link)

    def test_private_namespace_command_no_host_home_bus_display_or_upload(self):
        cmd = bench.command(Path("/input/BundleMail"), [Path("/input/libe_sqlite3.so")], 1, 900, 2, 4, {})
        for flag in ("--unshare-user","--unshare-net","--unshare-pid","--unshare-ipc","--clearenv","--die-with-parent","--new-session"):
            self.assertIn(flag,cmd)
        self.assertNotIn("--share-net",cmd)
        self.assertNotIn("--bind",cmd)
        self.assertNotIn("--dev-bind",cmd)
        mounts = {cmd[i+2]:cmd[i+1] for i,v in enumerate(cmd) if v=="--ro-bind"}
        self.assertFalse({"/","/tmp","/home","/run","/etc","/app","/inputs"} & mounts.keys())
        self.assertEqual(mounts["/inputs/BundleMail"],"/input/BundleMail")
        self.assertFalse(any("oauth.local.json" in x for x in cmd))
        env = {cmd[i+1]:cmd[i+2] for i,v in enumerate(cmd) if v=="--setenv"}
        self.assertEqual(env["DISPLAY"],":71")
        self.assertEqual(env["DBUS_SESSION_BUS_ADDRESS"], "unix:path=/run/no-session-bus")
        self.assertNotIn("WAYLAND_DISPLAY",env)
        self.assertNotIn("LD_PRELOAD",env)
        self.assertIn("/bench/worker.py",cmd)

    def test_arch_xkb_symlink_target_is_mounted_only_if_present_and_read_only(self):
        target = "/usr/share/xkeyboard-config-2"
        # Simulate two system layouts: the X11 resource tree is present in both,
        # but only Arch/CachyOS needs the literal XKB symlink destination.
        def command(present):
            with patch.object(Path, "exists", lambda p: str(p) in present):
                return bench.command(Path("/input/BundleMail"), [], 1, 900, 2, 4, {})

        without = command({"/usr/share/X11"})
        with_xkb = command({"/usr/share/X11", target})
        x11 = without.index("/usr/share/X11") - 1
        self.assertEqual(without[x11:x11+3], ["--ro-bind", "/usr/share/X11", "/usr/share/X11"])
        self.assertNotIn(target, without)
        self.assertNotIn("/usr/share", with_xkb)
        self.assertEqual(with_xkb, without[:x11+3] + ["--ro-bind", target, target] + without[x11+3:])

    def test_direct_worker_refuses_ambient_namespaces_before_files_or_input(self):
        ns = [os.stat("/proc/self/ns/"+n).st_ino for n in bench.NAMESPACES]
        with patch.object(worker,"seed") as create, patch.object(worker,"launch") as launch, self.assertRaisesRegex(RuntimeError,"distinct"):
            worker.execute(1,time.monotonic()+20,2,4,{},ns)
        create.assert_not_called()
        launch.assert_not_called()

    def test_snapshot_verified_bytes_and_rejected_mismatch_or_extra(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            src = root/"input"
            src.mkdir()
            (src/"BundleMail").write_bytes(b"synthetic snapshot test, not executed")
            h = hashlib.sha256((src/"BundleMail").read_bytes()).hexdigest()
            binary = worker.snapshot(src, root/"runtime", {"BundleMail":h})
            (src/"BundleMail").write_bytes(b"changed")
            self.assertEqual(hashlib.sha256(binary.read_bytes()).hexdigest(),h)
            with self.assertRaisesRegex(RuntimeError,"fingerprint"):
                worker.snapshot(src, root/"second", {"BundleMail":h})
            (src/"oauth.local.json").touch()
            with self.assertRaisesRegex(RuntimeError,"inventory"):
                worker.snapshot(src, root/"third", {"BundleMail":h})
            self.assertFalse((root/"third").exists())

    @staticmethod
    def fake_display():
        # Build only the Python object: no libX11, X server or desktop connection.
        display = object.__new__(private_x.Display)
        display.d = object()
        events = Mock()
        for name in ("motion", "button", "sync"):
            op = getattr(events, name)
            op.return_value = 1
            setattr(display, name, op)
        return display, events

    def test_every_open_clicks_the_requested_row_without_keyboard_focus(self):
        display, events = self.fake_display()
        for top in (True, False, True, False):
            display.select(top=top)
        d = display.d
        self.assertEqual(events.mock_calls, [
            event for y in (150, 245, 150, 245) for event in (
                call.motion(d, 0, 130, y, 0), call.button(d, 1, 1, 0),
                call.button(d, 1, 0, 0), call.sync(d, 0))
        ])

    def test_click_failure_stops_at_the_failed_input_without_retry(self):
        for failed in ("motion", "press", "release"):
            with self.subTest(failed=failed):
                display, events = self.fake_display()
                d = display.d
                expected = [call.motion(d, 0, 130, 245, 0)]
                if failed == "motion":
                    events.motion.return_value = 0
                else:
                    events.button.side_effect = [0] if failed == "press" else [1, 0]
                    expected.append(call.button(d, 1, 1, 0))
                    if failed == "release":
                        expected.append(call.button(d, 1, 0, 0))
                with self.assertRaisesRegex(RuntimeError, "private XTest input unavailable"):
                    display.select(top=False)
                self.assertEqual(events.mock_calls, expected)

    def test_xauthority_is_private_fresh_and_for_named_display(self):
        with tempfile.TemporaryDirectory() as tmp:
            files = [Path(tmp)/k for k in ("a","b")]
            for f in files:
                private_x.auth_file(f)
                self.assertEqual(f.stat().st_mode & 0o777,0o600)
                self.assertIn(b"MIT-MAGIC-COOKIE-1",f.read_bytes())
                self.assertIn(b"\0\x0271",f.read_bytes())
            self.assertNotEqual(files[0].read_bytes()[-16:],files[1].read_bytes()[-16:])

    def test_supervisor_deadline_kills_reaps_and_closes_pipe(self):
        proc = Mock()
        proc.communicate.side_effect = subprocess.TimeoutExpired("private worker",1)
        proc.poll.return_value = None
        with patch.object(bench.subprocess,"Popen",return_value=proc), self.assertRaisesRegex(RuntimeError,"deadline"):
            bench.run_worker(["not-launched"], time.monotonic()+1)
        proc.kill.assert_called_once()
        proc.wait.assert_called_once()
        proc.stdout.close.assert_called_once()

    def test_unavailable_worker_returns_no_measurement(self):
        proc = Mock(returncode=1)
        proc.communicate.return_value = (b"",None)
        proc.poll.return_value = 1
        with patch.object(bench.subprocess,"Popen",return_value=proc), self.assertRaisesRegex(RuntimeError,"unavailable"):
            bench.run_worker(["not-launched"],time.monotonic()+10)

    def test_failed_app_start_reaps_both_children_without_measuring(self):
        server, app, display = Mock(), Mock(), Mock()
        display.geometry.return_value = (0,0,1920,1046)
        server.poll.return_value = None
        app.poll.return_value = app.returncode = 7
        display.connect.return_value = True
        with tempfile.TemporaryDirectory() as tmp, patch.object(worker,"Display",return_value=display), \
                patch.object(worker,"launch",side_effect=[server,app]), patch.object(worker,"workload") as measure:
            with self.assertRaisesRegex(RuntimeError,"exited prematurely"):
                worker.drive(Path("/dummy"),Path(tmp),None,Path(tmp)/"auth",1,time.monotonic(),time.monotonic()+25,2,4)
        measure.assert_not_called()
        app.wait.assert_called_once()
        server.terminate.assert_called_once()
        self.assertGreater(server.wait.call_count,0)
        display.finish.assert_called_once()

    def test_audit_worker_uses_sequence_witness_and_never_reports_performance(self):
        server, app, display = Mock(), Mock(), Mock()
        display.geometry.return_value = (0,0,1920,1046)
        server.poll.return_value = app.poll.return_value = None
        app.wait.return_value = 0
        display.connect.return_value = display.window.return_value = True
        with tempfile.TemporaryDirectory() as tmp:
            profile = Path(tmp)/"data"
            db = records.seed(profile, 1, True)
            display.select.side_effect = lambda top: touch(db, 50 if top else 49)
            with patch.object(worker,"Display",return_value=display), patch.object(worker,"launch",side_effect=[server,app]), \
                    patch.object(worker,"owns_lock",return_value=True), patch.object(worker,"pause"), patch.object(worker,"workload") as measured:
                r = worker.drive(Path("/dummy"),profile,db,Path(tmp)/"auth",1,time.monotonic(),time.monotonic()+25,2,4,True)
            self.assertEqual(r["status"],"reads_verified")
            self.assertEqual(r["reads"]["verified_hits"],4)
            self.assertTrue(r["reads"]["order_verified"])
            self.assertNotIn("measurements",r)
            measured.assert_not_called()

    def test_healthy_exit_without_observed_reads_is_not_success(self):
        server, app, display = Mock(), Mock(), Mock()
        display.geometry.return_value = (0,0,1920,1046)
        server.poll.return_value = app.poll.return_value = None
        app.wait.return_value = 0
        display.connect.return_value = display.window.return_value = True
        with tempfile.TemporaryDirectory() as tmp:
            profile = Path(tmp)/"data"
            db = records.seed(profile, 1)
            with patch.object(worker,"Display",return_value=display), patch.object(worker,"launch",side_effect=[server,app]), \
                    patch.object(worker,"owns_lock",return_value=True), patch.object(worker,"pause"), \
                    patch.object(worker,"workload",return_value=(4,{})), self.assertRaisesRegex(ValueError,"not verified"):
                worker.drive(Path("/dummy"),profile,db,Path(tmp)/"auth",1,time.monotonic(),time.monotonic()+20,2,4)
            server.terminate.assert_called_once()

    def test_independent_cases_continue_but_denied_namespaces_do_not_retry(self):
        for error, expected_calls in [(RuntimeError("cached reads not verified"),2),
                                      (bench.InfrastructureUnavailable("no private capsule"),1)]:
            with self.subTest(error=type(error)), patch.object(bench.os,"access",return_value=True), \
                    patch.object(bench,"command",return_value=[]), \
                    patch.object(bench,"run_worker",side_effect=[error,{"status":"measured"}]) as run, redirect_stdout(io.StringIO()) as out:
                self.assertNotEqual(bench.main(["--binary","/usr/bin/true","--accounts","1,10"]),0)
            self.assertEqual(run.call_count,expected_calls)
            items = [json.loads(line) for line in out.getvalue().splitlines()]
            self.assertEqual(items[-1]["status"],"incomplete")
            self.assertEqual(items[-1]["failed_accounts"],[1])

    def test_normal_close_timeout_is_not_success(self):
        server, app, display = Mock(), Mock(), Mock()
        display.geometry.return_value = (0,0,1920,1046)
        app.poll.return_value = server.poll.return_value = None
        display.connect.return_value = display.window.return_value = True
        app.wait.side_effect = [subprocess.TimeoutExpired("app",1),0,0]
        with tempfile.TemporaryDirectory() as tmp, patch.object(worker,"Display",return_value=display), \
                patch.object(worker,"launch",side_effect=[server,app]), patch.object(worker,"owns_lock",return_value=True), \
                patch.object(worker,"pause"), patch.object(worker,"workload",return_value=(4,{})), \
                patch.object(worker,"verify_reads") as verify:
            with self.assertRaisesRegex(RuntimeError,"graceful exit timed out"):
                worker.drive(Path("/dummy"),Path(tmp),None,Path(tmp)/"auth",1,time.monotonic(),time.monotonic()+25,2,4)
        verify.assert_not_called()
        app.terminate.assert_called_once()
        server.terminate.assert_called_once()

    def test_simulated_schedule_no_ui_activity_on_empty_bounded_long_run_and_repeat(self):
        for count, duration, period in [(0,7200,2),(1,5,3600),(1,21600,2)]:
            clock = [500.0]
            def sleep(s, procs):
                clock[0] += s
            def get(_pid):
                return (clock[0],int(clock[0]*10),{"rss":8,"pss":4,"anonymous":2})
            display = Mock()
            with self.subTest(count=count, duration=duration), patch.object(worker.time,"monotonic",side_effect=lambda:clock[0]), \
                    patch.object(worker,"pause",side_effect=sleep),patch.object(worker,"sample",side_effect=get):
                hits, result = worker.workload(count,clock[0]+duration,1,period,display,[],123)
            self.assertLessEqual(result["samples"],2200)
            self.assertLessEqual(result["input_pairs"],513)
            self.assertEqual(hits,display.select.call_count)
            self.assertEqual(hits,2*result["input_pairs"])
            if count:
                self.assertGreaterEqual(hits,4)
                self.assertEqual(display.select.call_args_list, [call(top=True), call(top=False)] * (hits//2))
            else:
                display.select.assert_not_called()
                self.assertEqual(hits,0)
            self.assertGreater(result["idle_seconds"],0)


if __name__ == "__main__":
    unittest.main()
