#!/usr/bin/env python3
"""Black-box tests: start the simulator headless, drive it over the panel's HTTP API.

Run with `just test`. Exit code is non-zero if any non-xfail check fails.
"""
import json, os, subprocess, sys, time, urllib.request

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
MIRROR_OS = os.environ.get("MIRROR_OS", os.path.abspath(os.path.join(ROOT, "..", "mirror-os")))
RENODE = os.environ.get("RENODE", "/Applications/Renode.app/Contents/MacOS/renode")
ELF = os.environ.get("MIRROR_ELF", os.path.join(MIRROR_OS, "mirror-os/build/app/zephyr/zephyr.elf"))
SVD = os.environ.get("MIRROR_SVD", os.path.join(MIRROR_OS, "modules/hal/nordic/nrfx/bsp/stable/mdk/nrf52/nrf52833/nrf52833.svd"))
PORT = int(os.environ.get("MIRROR_SIM_PORT", "8791"))
BASE = f"http://127.0.0.1:{PORT}"


def get(path):
    with urllib.request.urlopen(BASE + path, timeout=5) as r:
        return r.read()


# last line of a normal boot: services are up and the watch face is about to show
BOOTED = "motion tracker init done"


def state():
    return json.loads(get("/api/state"))


def logs():
    return "\n".join(json.loads(get("/api/log?n=500"))["lines"])


def wait(cond, timeout=15, what=""):
    end = time.time() + timeout
    while time.time() < end:
        try:
            if cond():
                return True
        except Exception:
            pass
        time.sleep(0.2)
    return False


results = []


def check(name, ok, xfail=None):
    tag = "PASS" if ok else ("XFAIL" if xfail else "FAIL")
    results.append((tag, name))
    print(f"{tag:5} {name}" + (f"  ({xfail})" if (xfail and not ok) else ""))


env = dict(os.environ, MIRROR_SIM_ROOT=ROOT)
cmd = [RENODE, "--disable-gui", "--console", "-e",
       f"$elf=@{ELF}; $svd=@{SVD}; $port={PORT}; include @run.resc"]
proc = subprocess.Popen(cmd, cwd=ROOT, env=env, stdin=subprocess.PIPE,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
try:
    up = wait(lambda: state()["uptime"] > 2.5, 60)
    check("simulator boots and runs", up)
    if not up:
        sys.exit(1)

    # main() starts the services (and the UI) only after the boot animation, ~7 s in
    wait(lambda: BOOTED in logs(), 60)
    log = logs()
    for needle in ["pmic init done", "LCD init done", "Haptics init done", "input init done",
                   "RTC init done", "sensing init done", "motion tracker init done"]:
        check(f"boot log: {needle}", needle in log)
    check("no init errors in boot log", "init err" not in log and "not ready" not in log)

    s = state()
    check("display is on and has been written", s["lcd"]["disp"] and s["lcd"]["frames"] >= 1)
    check("RTC has a valid time", s["time"].startswith("20"))

    base = s["lcd"]["checksum"]
    get("/api/btn?name=select&ms=100")
    check("SELECT opens the menu (framebuffer changes)",
          wait(lambda: state()["lcd"]["checksum"] != base, 5))
    menu = state()["lcd"]["checksum"]
    get("/api/btn?name=down&ms=100")
    check("DOWN moves the menu selection",
          wait(lambda: state()["lcd"]["checksum"] != menu, 5))
    moved = state()["lcd"]["checksum"]
    get("/api/btn?name=back&ms=100")
    # compare with the menu, not the old face frame: an animated face can change between the two
    check("BACK leaves the menu",
          wait(lambda: state()["lcd"]["checksum"] not in (menu, moved), 6))

    get("/api/btn?name=up&action=down")
    check("held button reads as pressed", wait(lambda: state()["buttons"]["up"], 3))
    get("/api/btn?name=up&action=up")
    check("released button reads as released", wait(lambda: not state()["buttons"]["up"], 3))

    # frame push: a button press must produce a new frame quickly through the long-poll endpoint
    seq0 = json.loads(get("/api/frame?since=-1&scale=1"))["seq"]
    t0 = time.time()
    get("/api/btn?name=select&ms=100")
    seq1 = json.loads(get("/api/frame?since=%d&scale=1" % seq0))["seq"]
    check("frame long-poll returns on change (%.0f ms)" % ((time.time() - t0) * 1000), seq1 != seq0 and time.time() - t0 < 1.5)
    get("/api/btn?name=back&ms=100")
    time.sleep(1)

    soc0 = state()["battery"]["soc"]
    get("/api/battery_accel?v=2000")
    get("/api/usb?on=1")
    check("USB plug starts charging",
          wait(lambda: state()["usb"] and state()["battery"]["charging"], 5))
    check("battery charges", wait(lambda: state()["battery"]["soc"] > soc0 + 0.05, 8))
    get("/api/usb?on=0")
    check("USB unplug stops charging", wait(lambda: not state()["battery"]["charging"], 5))

    get("/api/altitude?m=500")
    check("barometer set from the host", abs(state()["baro"]["pa"] - 95461) < 200)

    get("/api/time?iso=2026-06-01T08:59:55")
    check("RTC can be set from the host", wait(lambda: state()["time"].startswith("2026-06-01T"), 3))

    # EXTCOMIN must keep alternating or the panel takes DC bias damage (30 Hz in the DTS).
    time.sleep(3)
    s = state()
    check("VCOM toggles (EXTCOMIN ~30 Hz)", s["lcd"]["vcomOk"] and 20 < s["lcd"]["vcomHz"] < 40)
    check("no VCOM faults during the run", s["lcd"]["vcomFaults"] == 0)
finally:
    proc.kill()

bad = [n for t, n in results if t == "FAIL"]
print(f"\n{len(results) - len(bad)}/{len(results)} ok" + (f", FAILED: {bad}" if bad else ""))
sys.exit(1 if bad else 0)
