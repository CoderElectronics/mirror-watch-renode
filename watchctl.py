#!/usr/bin/env python3
"""Command line client for a running Mirror Watch simulator (stdlib only, Python 3.8+).

Every command exits 0 on success and non-zero on failure or timeout, so it composes in shell
scripts and agent tool calls. Port comes from --port or MIRROR_SIM_PORT (default 8765).

  watchctl.py state                         JSON snapshot (lcd, battery, haptics, sensors, buttons, rtc)
  watchctl.py click back [--ms 50]          press and release a button (up | down | select | back)
  watchctl.py press|release select          hold / let go (long-press tests)
  watchctl.py screenshot out.png [--scale 4]
  watchctl.py settle [--quiet 0.6]          wait until the display stopped changing
  watchctl.py wait-frame [--timeout 5]      wait until the next display update
  watchctl.py wait-ready [--timeout 60]     wait until the firmware booted (past the boot animation)
  watchctl.py log [-n 40]                   last RTT console lines
  watchctl.py wait-log REGEX [--timeout 10] [--all]   wait for a console line (new lines only unless --all)
  watchctl.py set usb on|off | soc 42 | fault on|off | motion walk | altitude 500 | temperature 30
                | time 2026-06-01T08:59:50 | pressure 95000 | battery-accel 2000
  watchctl.py reboot | reload-flash
  watchctl.py checksum                      FNV hash of the framebuffer (cheap "did the screen change" probe)
"""
import argparse, base64, json, os, re, sys, time, urllib.parse, urllib.request

PORT = int(os.environ.get("MIRROR_SIM_PORT", "8765"))


def call(path, timeout=10):
    with urllib.request.urlopen("http://127.0.0.1:%d%s" % (PORT, path), timeout=timeout) as r:
        return r.read()


def jcall(path, timeout=10):
    return json.loads(call(path, timeout))


# last line of a normal boot: services are up and the watch face is about to show
BOOTED = "motion tracker init done"


def state():
    return jcall("/api/state")


def log_lines(n=500):
    d = jcall("/api/log?n=%d" % n)
    return d["total"], d["lines"]


def fail(msg):
    print(msg, file=sys.stderr)
    sys.exit(1)


def cmd_state(a):
    print(json.dumps(state(), indent=None if a.compact else 2))


def cmd_click(a):
    jcall("/api/btn?name=%s&ms=%d" % (a.name, a.ms))
    time.sleep(a.ms / 1000.0 + 0.05)


def cmd_press(a):
    jcall("/api/btn?name=%s&action=down" % a.name)


def cmd_release(a):
    jcall("/api/btn?name=%s&action=up" % a.name)


def cmd_screenshot(a):
    with open(a.out, "wb") as f:
        f.write(call("/lcd.png?scale=%d" % a.scale))
    print(a.out)


def cmd_checksum(a):
    print(state()["lcd"]["checksum"])


def cmd_wait_frame(a):
    seq = jcall("/api/frame?since=-1&scale=1")["seq"]
    end = time.time() + a.timeout
    while time.time() < end:
        n = jcall("/api/frame?since=%d&scale=1" % seq, timeout=5)["seq"]
        if n != seq:
            return
    fail("no display update within %.1fs" % a.timeout)


def cmd_settle(a):
    end = time.time() + a.timeout
    last, since = None, time.time()
    while time.time() < end:
        c = state()["lcd"]["checksum"]
        if c != last:
            last, since = c, time.time()
        elif time.time() - since >= a.quiet:
            print(c)
            return
        time.sleep(0.05)
    fail("display still changing after %.1fs" % a.timeout)


def cmd_wait_ready(a):
    end = time.time() + a.timeout
    while time.time() < end:
        try:
            s = state()
            # the boot animation draws frames before the UI exists and button presses made
            # during it are dropped, so wait until main() has started the services
            if s["uptime"] > 1.0 and s["lcd"]["frames"] >= 1 and \
                    any(BOOTED in l for l in log_lines()[1]):
                return
        except Exception:
            pass
        time.sleep(0.25)
    fail("simulator not ready within %.0fs (is it running? `just start`)" % a.timeout)


def cmd_log(a):
    for l in log_lines(a.n)[1]:
        print(l)


def cmd_wait_log(a):
    rx = re.compile(a.regex)
    start_total, lines = log_lines()
    if a.all:
        for l in lines:
            if rx.search(l):
                print(l)
                return
        start_total = 0
    seen = start_total
    end = time.time() + a.timeout
    while time.time() < end:
        total, lines = log_lines()
        fresh = lines[-(total - seen):] if total > seen else []
        for l in fresh:
            if rx.search(l):
                print(l)
                return
        seen = total
        time.sleep(0.1)
    fail("no console line matching /%s/ within %.0fs" % (a.regex, a.timeout))


SETTERS = {
    "usb": ("usb", "on", lambda v: "on=%d" % (1 if v in ("on", "1", "true") else 0)),
    "fault": ("fault", "on", lambda v: "on=%d" % (1 if v in ("on", "1", "true") else 0)),
    "soc": ("soc", "v", lambda v: "v=%s" % v),
    "battery-accel": ("battery_accel", "v", lambda v: "v=%s" % v),
    "motion": ("motion", "profile", lambda v: "profile=%s" % v),
    "altitude": ("altitude", "m", lambda v: "m=%s" % v),
    "pressure": ("pressure", "pa", lambda v: "pa=%s" % v),
    "temperature": ("temperature", "c", lambda v: "c=%s" % v),
    "time": ("time", "iso", lambda v: "iso=%s" % urllib.parse.quote(v)),
}


def cmd_set(a):
    ep, _, enc = SETTERS[a.what]
    r = jcall("/api/%s?%s" % (ep, enc(a.value)))
    if "error" in r:
        fail(r["error"])


def cmd_reboot(a):
    jcall("/api/reboot")
    time.sleep(0.5)
    cmd_wait_ready(argparse.Namespace(timeout=30))


def cmd_reload_flash(a):
    jcall("/api/reload_flash")
    time.sleep(0.5)
    cmd_wait_ready(argparse.Namespace(timeout=30))


def main():
    global PORT
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--port", type=int, default=PORT)
    sp = p.add_subparsers(dest="cmd", required=True)

    def add(name, fn, *args):
        s = sp.add_parser(name)
        s.set_defaults(fn=fn)
        for spec, kw in args:
            s.add_argument(*spec, **kw)
        return s

    add("state", cmd_state, (("--compact",), dict(action="store_true")))
    add("click", cmd_click, (("name",), {}), (("--ms",), dict(type=int, default=50)))
    add("press", cmd_press, (("name",), {}))
    add("release", cmd_release, (("name",), {}))
    add("screenshot", cmd_screenshot, (("out",), {}), (("--scale",), dict(type=int, default=4)))
    add("checksum", cmd_checksum)
    add("wait-frame", cmd_wait_frame, (("--timeout",), dict(type=float, default=5)))
    add("settle", cmd_settle, (("--quiet",), dict(type=float, default=0.6)),
        (("--timeout",), dict(type=float, default=10)))
    add("wait-ready", cmd_wait_ready, (("--timeout",), dict(type=float, default=60)))
    add("log", cmd_log, (("-n",), dict(type=int, default=40)))
    add("wait-log", cmd_wait_log, (("regex",), {}), (("--timeout",), dict(type=float, default=10)),
        (("--all",), dict(action="store_true")))
    add("set", cmd_set, (("what",), dict(choices=sorted(SETTERS))), (("value",), {}))
    add("reboot", cmd_reboot)
    add("reload-flash", cmd_reload_flash)
    a = p.parse_args()
    PORT = a.port
    try:
        a.fn(a)
    except (OSError, ValueError) as e:
        fail("simulator not reachable on port %d: %s (start it with `just start`)" % (PORT, e))


if __name__ == "__main__":
    main()
