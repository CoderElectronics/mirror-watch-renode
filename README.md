# Mirror Watch in Renode

<img src=".images/sim_ss.png"></img>

A [Renode](https://renode.io) simulator for rev 1 Mirror Watch PCBA. Runs completely unmodified firmware ELF files, so you can test firmware features and watch faces without hardware, or from CI/scripts. Warning that this is mostly AI-written for testing, unlike the rest of this project.

```
just where          # which firmware tree / ELF will be used
just sim            # Renode window + browser panel at http://localhost:8765/
just start          # background, waits until the firmware booted (for tools and CI)
just ctl click back # press a button; `just stop` to end it
just test           # regression tests (24 checks)
```

Requirements: Renode 1.16 (macOS app path is the default, override with `RENODE=`), `just`, `python3`,
`mklittlefs` (`brew install mklittlefs`), and a built Mirror OS (`just build`).

## Pointing at a firmware tree

`MIRROR_OS` is the **west workspace root**: the folder containing `zephyr/`, `modules/` and `mirror-os/`.

```
MIRROR_OS=~/code/mirror-os just start
just mirror_os=~/code/mirror-os start      # same thing
MIRROR_ELF=/tmp/other.elf just start       # a specific ELF
MIRROR_FACES=~/code/faces just face        # where face repos live (default ../../faces)
MIRROR_SIM_PORT=8800 just start            # run several sims side by side
```

Default is the workspace this folder lives in. The sim only reads from the tree
(`<MIRROR_OS>/mirror-os/build/app/zephyr/zephyr.elf` and the nRF52833 SVD under `modules/`).
Nothing in `mirror-os/` or `zephyr/` is changed.

## In-the-loop workflows

**Firmware feature**
```
just build                 # west build of the tree in MIRROR_OS
just restart               # reload the new ELF (state in sim/state/ survives)
just ctl wait-ready
just ctl click select      # drive the UI
just ctl settle            # wait until the display stops changing
just screenshot out.png    # look at it
just ctl wait-log "my feature ready"     # RTT console, regex
just test
```

**Watch face / app**
```
just face ../../faces/analog     # build with the face's own `just build`, repack ext flash, live reload
just face                        # all faces
just ctl reload-flash            # reload after editing sim/ext_storage by hand
```
Faces live on the external flash (`/ext_storage/faces/*.mbin`). `sim/ext_storage/` is the source tree for
that littlefs image; `just ext-flash` packs it into `sim/state/ext_flash.bin`.

**Environment**
```
just ctl set usb on|off            just ctl set soc 15            just ctl set fault on
just ctl set motion still|walk|run just ctl set altitude 500      just ctl set temperature 30
just ctl set time 2026-06-01T08:59:50     (watch the minute tick over)
just ctl press back; sleep 1; just ctl release back        (long press)
just ctl reboot       just reset-state (factory-fresh flash and settings)
```

`just start true` runs the virtual clock unthrottled (measured about 10x real time on this Mac), good for long
battery or timer scenarios. Button timing stays correct because it is in virtual time.

## What is modelled

| Part | Model | Notes |
|---|---|---|
| nRF52833 core, NVIC, RTC0-2, TIMER0-4, PPI, GPIOTE, GPIO, EGU, RNG, ECB, WDT | Renode's nRF52840 models | same register layout for what Zephyr uses |
| CLOCK + POWER | `NrfClockPower` | VBUS detect, SYSTEMOFF wake by GPIO SENSE or USB, RESETREAS |
| NVMC + internal flash | `NrfNvmc` | page erase, `/storage` persists in `sim/state/internal_flash_storage.bin` |
| USBD | `NrfUsbd` | registers only; no USB host, so mcumgr/CDC over USB is not simulated |
| TWI0 + DRV2605L, BMP581, LSM6DSO32, RV3028, MAX17048 | `sim/peripherals/*.cs` | register level, timing in virtual time |
| SPIM1 + MX25R6435F | `Mx25r6435f` | real command set, 8 MiB, persists in `sim/state/ext_flash.bin` |
| SPIM2 + Sharp LS013B7DH03 | `SharpLcd` | 128x128 framebuffer, checks that VCOM keeps toggling |
| nPM1100 + 150 mAh battery | `Npm1100`, `Battery` | CHG/ERR pins, ship mode, charge/discharge curve |
| Four buttons (P0.15, 19, 23, 17, active low) | Renode `Button` | via the panel, keyboard, or `watchctl.py` |
| Radio | stub | no BLE / 802.15.4 |

Not modelled: USB data, radio, real power draw (the battery load is a fixed estimate), analog peripherals
the firmware does not use.

## Panel

`http://localhost:8765/`: LCD plus four buttons (arrow keys, Enter = select, Esc/Backspace = back; holding a key
holds the button), power/USB/battery, sensors, RTC, live state and the RTT console.

## Driving it from scripts

`sim/watchctl.py` (stdlib only; `just ctl <args>` wraps it). Every command exits non-zero on failure.
The same endpoints are plain HTTP on the panel port: `/api/state`, `/api/log?n=`, `/api/btn?name=&ms=`,
`/lcd.png?scale=`, `/api/frame?since=` (long-poll, returns when the display changes).

```
watchctl.py state | click NAME | press NAME | release NAME | screenshot OUT.png | settle | wait-frame
watchctl.py wait-ready | log -n 40 | wait-log REGEX [--all] | set WHAT VALUE | reboot | reload-flash | checksum
```

`state` JSON: `time`, `uptime`, `lcd{disp,frames,checksum,vcomHz,vcomOk,vcomFaults}`, `haptics{count,last,vibrating}`,
`battery{soc,mv,ma,charging,full,fault}`, `usb`, `baro`, `imu`, `flash`, `buttons`.

## Repo layout

```
justfile              recipes (run `just` in this folder)
README.md  AGENTS.md  this file, tool guidance
watchctl.py           CLI client
mirror_watch.resc     machine, firmware load, reset macro
run.resc              start script used by the recipes
platform/*.repl       board description (pins, addresses, chips)
peripherals/*.cs      custom models (compiled by Renode at start)
scripts/              FICR/UICR values, model loader
ui/index.html         panel
tests/test_watch.py   regression tests
state/  ext_storage/  generated: flash images, pid/log, face files (git-ignored)
```
