set shell := ["bash", "-euo", "pipefail", "-c"]
set positional-arguments

# Mirror OS hardware simulator (Renode). See README.md.
#
# Recipes run from the simulator's project root, so `just` works from this folder or via
# `just --justfile <path>/justfile <recipe>` from anywhere.
#
# Pointing at a firmware tree:
#   MIRROR_OS=/path/to/mirror-os-workspace just start      (env var)
#   just mirror_os=/path/to/workspace start                (just override)
# MIRROR_OS is the west workspace root: the folder that contains zephyr/, modules/ and mirror-os/.
# The firmware sources there are never modified. The sim loads <MIRROR_OS>/mirror-os/build/app/zephyr/zephyr.elf,
# or MIRROR_ELF if you set it.

renode    := env_var_or_default("RENODE", "/Applications/Renode.app/Contents/MacOS/renode")
port      := env_var_or_default("MIRROR_SIM_PORT", "8765")
mirror_os := env_var_or_default("MIRROR_OS", justfile_directory() + "/../mirror-os")
app_dir   := mirror_os + "/mirror-os"
elf       := env_var_or_default("MIRROR_ELF", app_dir + "/build/app/zephyr/zephyr.elf")
svd       := mirror_os + "/modules/hal/nordic/nrfx/bsp/stable/mdk/nrf52/nrf52833/nrf52833.svd"
faces     := env_var_or_default("MIRROR_FACES", justfile_directory() + "/../mirror-faces")
root      := justfile_directory()
sim_env   := "MIRROR_SIM_ROOT=" + root + " MIRROR_SIM_PORT=" + port
rargs     := "$elf=@" + elf + "; $svd=@" + svd + "; $port=" + port

default:
    @just --list

# Show which firmware tree, ELF and ports the recipes will use.
where:
    @echo "MIRROR_OS  {{mirror_os}}"
    @echo "firmware   {{elf}} $([ -f '{{elf}}' ] && echo '(built)' || echo '(MISSING: run just build)')"
    @echo "faces      {{faces}}"
    @echo "port       {{port}}"
    @echo "sim state  {{root}}/state"

# Build the firmware with the tree's own recipe (west, sysbuild). Sources are not modified.
build:
    cd "{{app_dir}}" && just build

# Run with the Renode window and the browser panel (http://localhost:PORT/), in the foreground.
sim: _ready
    {{sim_env}} {{renode}} --console -e '{{rargs}}; include @run.resc'

# Start in the background and wait for boot (for tools/CI). advance=true: virtual clock unthrottled.
start advance="false": _ready
    #!/bin/bash
    set -euo pipefail
    if curl -sf -m 1 "http://127.0.0.1:{{port}}/api/state" >/dev/null 2>&1; then
        echo "simulator already running on port {{port}} (just stop to restart it)"; exit 0
    fi
    mkdir -p state
    # Renode's monitor port is unused here but must not collide between instances
    mon=$(( {{port}} + 1000 ))
    {{sim_env}} nohup {{renode}} --disable-gui --port "$mon" \
        -e '{{rargs}}; $advance={{advance}}; include @run.resc' \
        < /dev/null > state/renode.log 2>&1 &
    echo $! > state/renode.pid
    python3 watchctl.py --port {{port}} wait-ready --timeout 90 \
        || { echo "boot failed, last log lines:"; tail -n 20 state/renode.log; exit 1; }
    echo "simulator up: http://localhost:{{port}}/  (pid $(cat state/renode.pid), log state/renode.log)"

# Stop the background simulator.
stop:
    #!/bin/bash
    if [ -f state/renode.pid ]; then kill "$(cat state/renode.pid)" 2>/dev/null || true; rm -f state/renode.pid; fi
    # also stop one started in a terminal with `just sim`
    pkill -f "include @run.resc" 2>/dev/null || true
    echo stopped

# Restart the background simulator (picks up a rebuilt firmware ELF).
restart advance="false": stop
    @sleep 1
    @just --justfile {{justfile()}} start {{advance}}

# Run the regression tests against the selected firmware (starts its own simulator on a spare port).
test: _ready
    {{sim_env}} MIRROR_ELF={{elf}} MIRROR_SVD={{svd}} RENODE={{renode}} python3 tests/test_watch.py

# ---- driving a running simulator ----------------------------------------------------------

# Press a button: up | down | select | back (ms = hold time; the firmware ignores < 20 ms)
click name ms="50":
    @python3 watchctl.py click {{name}} --ms {{ms}}

# Save the current display as PNG.
screenshot out="lcd.png":
    @python3 watchctl.py screenshot {{out}}

# Dump simulator state (display, battery, haptics, sensors, buttons, RTC) as JSON.
status:
    @python3 watchctl.py state

# Any watchctl command, e.g. `just ctl set usb on`, `just ctl wait-log "face loaded"`.
ctl +args:
    @python3 watchctl.py "$@"

# ---- faces and external storage -------------------------------------------------------------

# Rebuild faces (all, or one dir like ../mirror-faces/analog), repack external flash, reload the running sim.
face dir="all":
    #!/bin/bash
    set -euo pipefail
    mkdir -p ext_storage/faces
    if [ "{{dir}}" = "all" ]; then dirs=$(ls -d "{{faces}}"/*/); else dirs="{{dir}}"; fi
    for d in $dirs; do
        echo "== building $d"; (cd "$d" && just build)
        cp -f "$d"/build/*.mbin ext_storage/faces/
    done
    {{just_executable()}} --justfile {{justfile()}} ext-flash
    if curl -sf -m 2 "http://127.0.0.1:{{port}}/api/state" >/dev/null; then
        python3 watchctl.py reload-flash && echo "simulator reloaded with the new faces"
    else
        echo "simulator not running; the new image is used on the next start"
    fi

# Build the 8 MiB external flash (littlefs) from ext_storage/. Seeded from <faces>/*/build on first use.
ext-flash:
    #!/bin/bash
    set -euo pipefail
    mkdir -p ext_storage/faces state
    ls ext_storage/faces/*.mbin >/dev/null 2>&1 || cp -f "{{faces}}"/*/build/*.mbin ext_storage/faces/ 2>/dev/null \
        || echo "no built faces found in {{faces}}/*/build"
    # board DTS: MX25R6435F ext_storage partition = 8 MiB, 64 KiB erase blocks, 16 byte prog size
    mklittlefs -c ext_storage -b 65536 -p 16 -s 8388608 state/ext_flash.bin
    echo "wrote state/ext_flash.bin"

# Forget saved flash and settings: next start boots like a factory-fresh watch.
reset-state:
    rm -f state/*.bin
    @echo "state cleared"

_ready:
    #!/bin/bash
    set -euo pipefail
    [ -f "{{elf}}" ] || { echo "firmware not built: {{elf}}"; echo "  run: just build   (or set MIRROR_OS / MIRROR_ELF)"; exit 1; }
    [ -f "{{svd}}" ] || { echo "SVD not found: {{svd}}"; echo "  MIRROR_OS must be a west workspace root (contains modules/ and zephyr/)"; exit 1; }
    mkdir -p state
    [ -f state/ext_flash.bin ] || {{just_executable()}} --justfile {{justfile()}} ext-flash
