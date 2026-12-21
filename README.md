# 😱 Screamer (LoadGen)

> **Part of [HordeForge](https://github.com/hordeforge)**: High-Performance Systems Engineering for 7 Days to Die.

![CI](https://github.com/hordeforge/7dtd-loadgen/actions/workflows/ci.yml/badge.svg)
![coverage](https://raw.githubusercontent.com/hordeforge/7dtd-loadgen/badges/coverage.svg)
![license](https://img.shields.io/github/license/hordeforge/7dtd-loadgen)
![release](https://img.shields.io/github/v/release/hordeforge/7dtd-loadgen)
![languages](https://img.shields.io/github/languages/count/hordeforge/7dtd-loadgen)
![top language](https://img.shields.io/github/languages/top/hordeforge/7dtd-loadgen)

LiteNetLib load-test synthetic clients for **7 Days to Die** dedicated servers.

Not a full game client. Bots join over the real game protocol, walk the world,
optionally take world damage / admin pressure, log deaths, respawn, and rejoin
until a wall-clock timeout. Useful for dedicated capacity and multiplayer soak
tests.

**EAC/encrypted servers are unsupported.** The join client parses the
`serverUseEAC` flag from `NetPackagePackageIds` and logs a NOTE, then proceeds
and typically fails the login/encryption handshake; it does not implement the
EAC client or the encrypted channel. Do not imply current support for
EAC-enabled or encrypted servers (see `TODO.md` Protocol compatibility); run
bots against EAC-off test servers only.

## Requirements

`make doctor` checks the three build/test tools in this table at once and names
whatever is missing. It does not look for a game install:

| Tool | Needed for | Version |
|---|---|---|
| .NET SDK | build, selftest, C# unit tests | 8.0.x (pinned in `global.json`) |
| `shellcheck` | `make lint` on `scripts/*.sh` | any recent release |
| `uv` + Python | pytest gates, ruff, ty, and the interpreter every repo shell script runs its tools with (locked env from `uv.lock`) | Python >= 3.11 (`pyproject.toml`) |
| 7DTD dedicated server | live joins only | V3.5.0 |

`make test` (the lane CI runs) needs all three tools; a game install is never
required for it, and `make build` always uses the pinned NuGet LiteNetLib so
binaries do not depend on a local install.

`uv` is required by the scenario, compare, bench and dedicated-start scripts
too, not only by the test lane. They call their tools through `run_python`
from `scripts/python_env.sh` (`uv run --locked`), so a report or scenario
catalog reads the same JSON on a box whose system Python is a different
minor; without `uv` on PATH the call fails with that name rather than
falling back.

Platform: Linux on x86-64, which is what CI runs (`ubuntu-latest`) and the only
platform the runners and `make` lanes are written for. The load client itself
(`src/LoadGen`) is .NET 8 and portable; the dedicated-start, scenario and bench
scripts need bash, GNU coreutils and the Linux game server layout.

Default dedicated install path:

```text
~/.local/share/Steam/steamapps/common/7 Days to Die Dedicated Server
```

Override with `-p:GameDir=...` or `SEVENDTD_SERVER_DIR`. To build against a
game install's LiteNetLib instead of the pinned NuGet package:
`make build GAME_DIR=/path/to/dedicated`, or
`LOADGEN_GAME_DIR=/path/to/dedicated` for the load lanes (`scripts/run_loadgen.sh`
and everything that calls it). Both default to empty, so a normal build compiles
against the pinned package on every machine.

`make` pins `LC_ALL=C` and `TZ=UTC` for every recipe. The emitted assembly
follows the ambient locale, so without the pin a runner's `LANG` decides which
binary a source tree produces. Both stay overridable:
`make build LC_ALL=en_US.UTF-8`.

## Dependencies

Three surfaces, all pinned: `uv.lock` (Python tooling, every download
sha256-hashed) and `src/LoadGen.Tests/packages.lock.json` (the .NET test
graph, content-hashed). The shipped client itself has no Python runtime
dependency and one .NET package, LiteNetLib, exact-pinned because a bare
NuGet version is a minimum that floats. Dependabot tracks all three, CI
actions included.

NuGet audits during restore over the whole resolved graph, and a published
advisory (NU1901-NU1904) fails the lane rather than scrolling past in the log.

`make sbom` writes the CycloneDX inventory of both lock files to
`workspace/sbom/7dtd-loadgen.cdx.json`: every resolved package with the hash
its lock recorded, for scanners and for whoever reads a release without
checking out the tree. The NuGet side is scoped: `LiteNetLib` is `required`
because it is compiled into the client, the rest restore into the test project
and are `optional`. The tag lane renders the same document into the release
run's summary, so a `vX.Y.Z` tag leaves the inventory behind instead of
discarding it with the runner.

## Quick start

```bash
# Preflight: names any missing tool before a lane fails on it
make doctor

# Build
make build

# CI: mock server join + death/respawn (no dedicated)
make selftest

# Start a 4k RWG dedicated with POIs/sleepers (vanilla, RealEarth disabled)
make dedicated-4k
# RE_DYNAMIC_MESH=1 enables DynamicMesh in the test world (mesh-streaming A/Bs)

# Join 6 bots for up to 1 hour (default port 26902)
make join
# or:
LOADGEN_COUNT=32 LOADGEN_TIMEOUT=3600000 make join
```

### CLI

```bash
./src/LoadGen/bin/Release/net8.0/7dtd-loadgen --help

# Probe only
7dtd-loadgen --host 127.0.0.1 --port 26902 --count 100

# Full join + wander until death/timeout + respawn
7dtd-loadgen --join --host 127.0.0.1 --port 26902 --count 8 --timeout 3600000

# Prefer natural/scouts pressure (no admin kill fallback)
7dtd-loadgen --join --count 6 --no-kill-fallback --timeout 3600000

# Reproducible runs: write a run manifest (schema 7dtd.loadgen.run.v1) that
# records server build, world/seed, bots, concurrency, seed, and pressure
# settings alongside --stats-json cohort output
7dtd-loadgen --join --count 6 --seed 7 --ramp-ms 3000 \
  --run-manifest run.json --stats-json stats.json
```

### Dedicated worlds

```bash
# Default: RWG 4096
./scripts/start_dedicated_prefab.sh

# Stock pregens
RE_WORLD_NAME=Pregen06k01 ./scripts/start_dedicated_prefab.sh
RE_WORLD_NAME=Navezgane ./scripts/start_dedicated_navezgane.sh

# Custom RWG
RE_WORLD_NAME=RWG RE_WORLD_GEN_SIZE=4096 RE_WORLD_GEN_SEED=myseed \
  RE_GAME_NAME=BotPoi4k ./scripts/start_dedicated_prefab.sh
```

Server userdata defaults to `~/.cache/7dtd-loadgen` (`RE_DEDICATED_USERDATA`).

Telnet (for scouts / diagnostics): `127.0.0.1:8081`, password `retest` unless
overridden with `LOADGEN_TELNET_PASSWORD`.

## RealEarth (sibling `7dtd-realearth`)

In-game client tests for RealEarth **reuse this loadgen**. Server expand/mod/world
setup stays in `7dtd-realearth`; bots and scenario gates live here.

```bash
make scenarios
make test                         # CI: registry + self-test client path
make dedicated-realearth          # terminal A: H500 dedicated (ServerPort 26900)
make join-realearth               # terminal B: wander bots (connect on 26902)
./scripts/run_scenario.sh re-h500-join-demolition
LOADGEN_LIVE_REALEARTH=1 make test
```

Details: [`docs/REALEARTH.md`](docs/REALEARTH.md).

## Stock-vs-zdtd comparison (SUT harness)

Boots the same client scenario against the stock dedicated server and zdtd,
captures the observable surface per run (server log categories, join outcome,
telnet listents/listplayers/gettime/getgamestat snapshot, save-file presence,
zdtd APM cost snapshot),
and diffs the two runs into a machine-readable report. A difference is a
finding to triage (zdtd bug vs harness artifact vs known divergence), never a
pass to fake; known divergences are recorded in `../zdtd-server/docs/PROVENANCE.md`
(divergence register).

```bash
make compare-sut                           # join-probe on both servers
make compare-all                           # every catalog scenario
make compare-worlds                        # join-fast across the world matrix
make compare-consolidated                  # one overview over ALL evidence (no servers)
make compare-verify                        # triage re-run: compare-all + consolidated + verdict
SCENARIO=join-probe SUT=zdtd make compare-sut   # one side only
COMPARE_COUNT=2 COMPARE_TIMEOUT_MS=120000 make compare-sut
COMPARE_WORLD=Pregen06k01 make compare-sut      # compare on another world
COMPARE_APM=0 make compare-sut                  # skip the stock cost capture
COMPARE_APM_SECONDS=15 make compare-sut         # smaller stock cost window
```

`compare-consolidated` reads the playtest suites from the `7dtd-playtest`
sibling checkout, so it needs that repo beside this one. Without it the run
stops with the missing path rather than rewriting the committed ledger one
shorter; pass `--playtest-root` to point it at another checkout.

A non-default world never clobbers the canonical evidence: `--world
Pregen08k01` (or `COMPARE_WORLD=Pregen08k01`) writes to
`workspace/comparison/join-fast-pregen08k01/` unless the scenario id already
carries the `-pregen08k01` suffix (the `compare-worlds` convention). A
scenario id that encodes a world while `COMPARE_WORLD` disagrees is warned,
never silently accepted. `COMPARE_OUT` retargets the whole evidence tree, and
each run dir under it is deleted before the server boots, so a value that is
not a dedicated scratch dir is refused rather than wiped.

Catalog: join-probe, wander-2bot, join-fast, probe-15s, horde-lite (spawn
pressure), soak-4bot (sustained multi-bot). Each side carries a cost axis:
the zdtd run embeds an APM tick snapshot, the stock run gets a 7dtd-server-apm
capture over the connected window (`COMPARE_APM=0` to skip, the sibling
`7dtd-server-apm` repo must have its bridge installed in the stock dedicated
server). Both cost snapshots are reported, not diffed: their formats differ
by design. Cost numbers (wall time, APM counters) are host-relative: compare
runs under like conditions, and a busy host skews them (the behavioral axes
are unaffected).

Output per scenario (`workspace/comparison/<scenario>/`): `stock/` and `zdtd/`
run dirs (boot.log, loadgen.log, server.log, telnet.txt, surface.json) plus
`REPORT.md` + `diff.json` (the normalized diff). Both servers get the same
client knobs (`COMPARE_*`) and the same game options (zdtd boots with a
serverconfig carrying the stock run's live values, except the day lengths,
which the stock start script overrides and the zdtd template does not). If a
scenario cannot run on one server the report says NOT COMPARED; it is never
reported as compared on one side's data alone. A one-sided rerun over an
earlier two-sided run is reported the same way (the sides carry different
`runId`s, so they are not a comparison of the same moment); re-run
`--sut all` to compare.

Details, axis definitions, status semantics and current findings:
[`docs/SUT_COMPARE.md`](docs/SUT_COMPARE.md). Running the real stock client
against a test server without Steam: [`docs/STOCK_AUTH.md`](docs/STOCK_AUTH.md).

## Stock benchmark lane (bench-stock)

A stock-only benchmark: one stock dedicated server (fixed world, fresh save
per lap) runs the scenario matrix, including the **bench profile** (ramped
16-bot cohort with warm-up + measurement window), with a 7dtd-server-apm capture
per scenario and per-scenario `stats-json` (the bench block carries
window-sliced action/death/respawn counts and the active-cohort curve).

```bash
make bench-stock LAP=1        # full matrix -> workspace/bench/lap1/
make bench-stock LAP=2        # second lap (repeatability)
make bench-report             # consolidate all laps -> bench-stock.md/.json
BENCH_LAPS_ONLY=1 make bench-stock   # fast smoke: bench profile only
BENCH_ADMIN_PORT=8084 make bench-stock   # admin telnet (docker owns 8081/8082)
COMPARE_APM=0 make bench-stock       # skip the cost capture
BENCH_LAP_FORCE=1 make bench-stock LAP=1   # replace an already-measured lap
```

A lap number is one measured run, so `bench-stock` refuses to reuse
`workspace/bench/lap<N>`: booting it again would load the same save (the
previous lap's entities, claims and player profiles) and add a second APM
session to the dir, so the rerun would measure the wrong world and
`bench-report` would summarize whichever session sorts last. `BENCH_LAP_FORCE=1`
replaces the lap instead of merging into it. `BENCH_OUT` moves the lap tree
(`RE_SUT_WORLD` does the same for the zdtd boot) and both directories are
deleted, so a value that is not a dedicated scratch dir is refused.

The bench client mode: `--profile bench` presets the cohort (16 bots,
15s ramp, 30s warm-up, 60s window, no telnet world pressure) and
`--bench-warmup-ms` / `--bench-window-ms` override the timing. Inside the
window the client counts action iterations, deaths and respawns; the
active-cohort curve is sampled once per second. The `BENCH_SUMMARY` line and
the stats-json `bench` block expose: actionsInWindow, actionsPerSec,
deaths/respawns in window, joinRatePerSec (joins over the warm-up), and
active min/max/at-window-start/at-window-end.

`bench-report` compares per-scenario wall across laps against a +-20% bound;
over-tolerance rows are flagged with their hostLoad so host contention is
recorded, never hidden. Evidence layout:
`workspace/bench/lap<N>/<scenario>/{client.log,stats.json,run-meta.json,apm/}`.

## Layout

```text
src/LoadGen/          C# client (join, actions, death, respawn, telnet pressure)
scripts/               dedicated start + client runners + scenario runners
tests/                 golden-wire + self-test gates
tools/                 SUT-comparison capture/report + bench consolidation
```

## Workload controls

The join runner accepts `--count` and `--concurrency` for cohort size, plus
`--timeout` for the wall-clock budget in milliseconds (1 to 2147483647, about
24.9 days). Bots default to wandering until death;
`--mode`, `--actions`, `--pace-ms`, and `--seed` make shorter
or deterministic action workloads possible. Use `--min-pass-rate` to require a
minimum successful-client fraction. The seed fixes every bot's action sequence
and its think-time jitter, so two runs at the same seed issue the same packages
in the same order; pacing still runs on real time, so step timestamps differ.

Bot modes: `wander`, `mixed`, `chatty`, `combat`, `patrol`, `chaos`,
`demolition`, `bait`, `kite`, and `traverse`. Demolition bots roam and repeatedly detonate
real dynamite against terrain (falling-block, block-ticker, and chunk-resend
pressure); `--max-dynamite` bounds charges per life (demolition default 200,
others 3). The per-life dynamite grant is issued over one cohort-shared telnet
console by a background worker, so a bot never blocks its action loop on an
admin round trip and the cohort opens one connection instead of one per life.
Bait bots stand nearly still (tiny shuffle) so spawned zombies
pursue a fixed cluster: pair with `7dtd-server-apm scenario run --rally` to measure
AI/pathfinding/combat cost without chunk-streaming noise. Kite bots move in a
slow continuous arc inside the leash so chasing zombies must repath every tick,
maximizing A* pathfinding churn (the `AstarVoxelGrid.InitScan` allocation
hotspot); pair with `7dtd-server-apm capture --only alloc,app` to measure gross
allocation and name the churn. Traverse bots drop the spawn leash and march in
a straight line, streaming fresh chunks and tile entities across the map
(validated: single bot roamed ~1800 m, a 10-bot cohort spread ~3700 m). Bots
move at a real run speed (~6 m/s) and continuously reconcile their position with
the server's authoritative corrections, like a real client. Moving faster than
that outruns the server's chunk streamer. Even while roaming, kernel chunk
bandwidth stays modest (chunks compress well); the chunk COST the server pays is
CPU + allocation (serialization), not network bytes. Join-mode
`--ramp-ms` staggers client arrivals across the given window; `--stats-json`
writes a cohort action/death summary; the run manifest records seed, dynamite
cap, and spawn configuration for workload comparability. Every bot samples
its LiteNetLib RTT during the action loop; the cohort stats JSON reports ping
p50/p95/max and spikes over 150 ms (client-perceived lag, distinct from
server tick stall).

### Filtered replicated-state observation

Loadgen can act as a headless second-session observer for exact CVar and buff
names. This is opt-in: ordinary load runs do not decode or print state events.
When enabled, the output file is JSON Lines with schema
`7dtd.loadgen.event.v1`. A `joined` event identifies the bot and assigned game
entity immediately; `state` events identify the bot, target entity, exact
name, value or active state, packet source (`delta` or `snapshot`), monotonic
sequence, and elapsed milliseconds.

Observe a protection CVar and both mutually exclusive fallout buffs:

```bash
./src/LoadGen/bin/Release/net8.0/7dtd-loadgen --join --count 1 --no-actions --no-spawn-zombies --observe-cvar atomicDoomsdayFalloutProtection --observe-buff buffAtomicDoomsdayFallout --observe-buff buffAtomicDoomsdayFalloutProtected --events-jsonl observer.jsonl
```

`--observe-cvar` and `--observe-buff` are repeatable exact-name filters and
require `--events-jsonl`. The observer applies `NetPackageModifyCVar`
operations to a per-entity map, maintains buff membership from
`NetPackageAddRemoveBuff`, and replaces both filtered views when a full
`NetPackageEntityStatsBuff` snapshot arrives. This covers peers that join
before state changes and peers that join after the state already exists.

**Stock join flake under churn (root cause closed 2026-08-10 in
`7dtd-engine-research/docs/network/network.md` §4.0):** >12-bot cohorts can trigger a stock
race where `LiteNetLibAuthWrapperServer.ConnectionRequestCheck` enumerates
`ConnectionManager.Clients.List` on the socket-receive thread
(`UnsyncedEvents=true`) while the main thread mutates it -> `Collection was
modified` in `CreateEvent` -> `RemoteConnectionClose`. **Validated workaround
(2026-08-10):** `--ramp-ms 3000` with 24 concurrent bots -> 0 race exceptions
and ~0 client drops over a 4 min window (vs 302 `RemoteConnectionClose` in the
same cohort without ramp). Keep cohorts <=12 for non-ramped measurement runs.
A second stock bug is pacing-independent and also drops clients: the
`NetPackageMinEventFire.write` NRE on null `itemValue` (zombie-cop explosions,
`protocol-packages.md` §6.23) fired 60x in the same ramped run.

For a heterogeneous cohort (a real population, not one behaviour), `--bot-mix`
takes a weighted list, e.g. `traverse:35,wander:15,combat:20,bait:15,demolition:10,chatty:5`;
modes are assigned deterministically by client id so runs are repeatable. It
overrides `--bot-mode`. The sibling `7dtd-server-apm` canonical HEAVY load profile
(64 players + ~300 zombies, seed-locked) is built on it:
`../7dtd-server-apm/plans/profile.canonical.json`, with the tier ladder in
`../7dtd-server-apm/plans/profile.tiers.json` (see `../7dtd-server-apm/docs/LOAD_PROFILE.md`).

**Named workload profiles** (`--profile`): `probe` (1 bot, bounded steps, no
death, join/handshake health), `join-burst` (24 bots, simultaneous joins,
short steps), `steady-wander` (8 bots, endless wander soak), `death-soak`
(6 combat bots, self-kill + respawn loop), `mixed` (12 weighted wander/combat
with deaths). Presets apply before the arg loop, so an explicit flag on the
same command line overrides the profile; an unknown name exits 2 and prints the
valid list.

Live tests can create world pressure through server telnet. Relevant options
include `--no-spawn-zombies`, `--telnet-host`, `--telnet-port`
(the password comes from `LOADGEN_TELNET_PASSWORD`), `--spawn-every-ms`, `--spawn-per-player`,
`--spawn-entity`, `--horde-every-ms`, and `--horde-waves`. `--spawn-entity`
takes a comma list of any entity classes (`zombieBoe`, `animalDireWolf`,
`vehicleTruck4x4`, `zombieDemolition`, `entityJunkDrone`, ...), spawned near
players as a steady trickle. `--horde-every-ms` adds a distinct wandering-horde
stream: periodic scout-horde bursts that spawn at distance and path in as a
group (long-range pathfinding + spawn manager). Treat the telnet password as
test-only and do not expose the configured port publicly.

Runner scripts expose the common values as environment variables.

## Configuration reference

Precedence everywhere: **CLI flag > environment variable > built-in default**.
Out-of-range values are rejected at startup with the offending option named and
its valid range given (ports outside 1..65535, `--min-pass-rate` outside 0..1,
non-positive timeouts, negative respawn delays), instead of failing confusingly
mid-run or silently changing gate semantics.

### Client runner variables (`scripts/run_loadgen.sh`, `make join`)

| Variable | Default | Meaning / valid values |
|---|---|---|
| `LOADGEN_MODE` | `probe` | `probe` \| `join` \| `self-test` \| `self-test-join` |
| `LOADGEN_HOST` | `127.0.0.1` | target server host |
| `LOADGEN_PORT` | `26902` | LiteNet data port = ServerPort + 2 |
| `LOADGEN_COUNT` | `2` | cohort size, >= 1 (the runner caps at 1000) |
| `LOADGEN_CONCURRENCY` | `0` (auto) | live-bot cap; 0 = count for joins |
| `LOADGEN_TIMEOUT` | `8000` (`make join`: `3600000`) | per-run wall clock, ms > 0 |
| `LOADGEN_ACTIONS` | `24` | steps after join; 0 = endless wander until death/timeout |
| `LOADGEN_MIN_PASS_RATE` | `0.95` | successful-client fraction, 0..1 |
| `LOADGEN_RAMP_MS` | `0` | join stagger window; outside 0..3600000 exits 2 rather than clamping |
| `LOADGEN_QUIET` | unset | non-empty silences probe/self-test logs |
| `LOADGEN_ALLOW_OVERLAP` | unset | `1` skips the per-target rerun lock that otherwise fails a second cohort, a dedicated boot, a `compare-sut` run or a `bench-stock` lap, against the same host:port |
| `LOADGEN_SELF_TEST` | `0` | `1` forces self-test mode |
| `LOADGEN_BOT_MODE` | unset | one of the bot modes listed above; unset means the CLI default, `wander` until world death |
| `LOADGEN_BOT_MIX` | empty | weighted mix, e.g. `traverse:35,combat:20` (overrides `LOADGEN_BOT_MODE`) |
| `LOADGEN_DEATH` | unset | `none` \| `drown` \| `suicide` \| `killed` \| `random`; unset means the CLI default, `none` (no client self-kill) |
| `LOADGEN_PACE_MS` | mode default | ms between action steps, 0 or more; below 0 exits 2 (a negative value would pace at the mode default instead) |
| `LOADGEN_SEED` | `42` | action RNG seed for reproducible runs |
| `LOADGEN_NO_SPAWN` | unset | non-empty disables telnet zombie spawns |
| `LOADGEN_SPAWN_ENTITY` | `zombieBoe` | comma-separated entity classes |
| `LOADGEN_SPAWN_PER_PLAYER` | `4` | entities per player per wave |
| `LOADGEN_SPAWN_EVERY_MS` | `20000` | spawn wave cadence |
| `LOADGEN_HORDE_EVERY_MS` | `0` (off) | wandering-horde cadence |
| `LOADGEN_HORDE_WAVES` | `3` | waves per horde burst |
| `LOADGEN_MAX_DYNAMITE` | `3` (`demolition`: `200`) | charges per life |
| `LOADGEN_TELNET_HOST` / `LOADGEN_TELNET_PORT` | `127.0.0.1` / `8081` | dedicated admin telnet endpoint |
| `LOADGEN_BENCH_WARMUP_MS` / `LOADGEN_BENCH_WINDOW_MS` | profile preset | bench measurement timing |
| `LOADGEN_STATS_JSON` / `LOADGEN_MANIFEST` | under `src/LoadGen/bin` | evidence output paths |
| `RE_SCRATCH` | unset | copy logs/evidence here instead of the build tree |

### Secrets: environment over argv

A secret on the command line is visible in `ps` output to every user on the
host, so both credentials come from the environment and there is no flag for
either. Passing `--key`, `--password`, or `--telnet-password` exits 2 naming the
environment variable to use, in every mode (probe, `--join`, `--self-test`,
`--self-test-join`); the refusal never echoes the value.

| Secret | Environment variable | Default |
|---|---|---|
| game server join password | `LOADGEN_KEY` | empty (open server) |
| dedicated admin telnet password | `LOADGEN_TELNET_PASSWORD` | `retest` (test-only lab credential) |

Treat both as test-only; do not expose the configured ports publicly
(`docs/THREAT_MODEL.md` R1 and R3).

### Dedicated server start variables

Consumed by `scripts/start_dedicated_*.sh` (also listed in `make help`):
`SEVENDTD_SERVER_DIR`, `RE_DEDICATED_USERDATA`, `RE_DEDICATED_FOREGROUND`,
`RE_WORLD_NAME`, `RE_WORLD_GEN_SIZE`, `RE_WORLD_GEN_SEED`, `RE_GAME_NAME`,
`RE_SERVER_MAX_PLAYERS` (default 64), `RE_MAX_ZOMBIES` (64),
`RE_ENEMY_DIFFICULTY` (1), `RE_TELNET_PORT` (8081), `RE_DYNAMIC_MESH`
(false).

Also read there, each with a format the start script enforces or refuses:
`SANDBOX_ROOT` (sibling `7dtd-sandbox` checkout that renders the serverconfig;
start fails by name when absent), `MONO_ENV_OPTIONS` (appended with
`--jitmap` when it lacks one), `RE_ADMIN_STEAM_ID64` (17-digit Steam id64
granted admin), `RE_ADMIN_EOS_ID` (32 hex chars), `RE_ADMIN_WEB_PASSWORD`
(dashboard webuser secret; only its hash is written, plaintext is never
logged and the variable is unset after use), `RE_SCENARIO_PACK` (RealEarth
world pack, one of the names `start_dedicated_realearth.sh` accepts),
`REALEARTH_ROOT`, `SEVENDTD_GAME_DIR`, `SEVENDTD_APM_DIR`.

### Comparison, bench, and stress lanes

- SUT compare: `COMPARE_COUNT`, `COMPARE_TIMEOUT_MS`, `COMPARE_WORLD`,
  `COMPARE_HOST`, `COMPARE_ACTIONS`, `COMPARE_APM`, `COMPARE_APM_SECONDS`,
  `COMPARE_TELNET_PORT_STOCK` / `COMPARE_TELNET_PORT_ZDTD`,
  `COMPARE_TELNET_PASSWORD` (`SCENARIO` / `SUT` are make variables).
- SUT compare spawn and snapshot knobs: `COMPARE_SPAWN_ENTITY`,
  `COMPARE_SPAWN_PER_PLAYER`, `COMPARE_SPAWN_EVERY_MS`,
  `COMPARE_SNAPSHOT_DELAY_MS`, `COMPARE_OUT`.
- SUT under test (`scripts/sut_zdtd.sh`): `RE_SUT_PORT` (27120),
  `RE_SUT_ADMIN_PORT` (8082), `RE_SUT_WORLD`, `RE_SUT_WORLD_NAME`,
  `RE_SUT_GAME_DIR`, `RE_SUT_SERVERCONFIG`, `RE_SUT_LOGFILE`, plus `ZIG` and
  the sibling `ZDTD_ROOT` checkout. Ports and the world name are range-checked
  before anything is wiped or started.
- Bench lane: `LAP` (make variable), `BENCH_LAPS_ONLY`, `BENCH_ADMIN_PORT`.
- Blood-moon stress profile: `BM_PLAYERS` (64), `BM_ZOMBIES` (1000),
  `BM_GAMESTAGE` (250), `BM_HOLD_S` (0), `BM_FRAME_BUDGET_MS` (55, the
  ms/frame ceiling the ~20 TPS verdict is judged against); telnet credential
  honors `LOADGEN_TELNET_PASSWORD` (`SEVENDTD_TELNET_PASSWORD` accepted as
  legacy alias).
- Capacity sweep: `SWEEP_STEP`, `SWEEP_MAX`, `SWEEP_BUDGET_MS`,
  `CAPTURE_AT_CEILING` (`1` runs a full APM capture at the break point).
- Live RealEarth pytest gates: `LOADGEN_LIVE_REALEARTH=1`, `REALEARTH_ROOT`,
  `LOADGEN_TEST_SCRATCH`.

Run the executable with `--help` for the complete option list supported by the
current build.

## Host resource limits and scaling

Bots are lightweight clients but not free. Practical ceilings on a mid-range
dedicated host (validated on a stock V3.1.0 dedi, 2026-08-10):

- **Threads/memory:** each live bot pins one ThreadPool thread (~1 MB stack,
  provisioned up-front so `--ramp-ms` is the real gate; see the JOIN_LOAD
  comment in `Program.Join.cs`). 1000 bots = ~1 GB of thread stacks before game
  cost. Prefer fewer bots + server-side zombie spawn for load, not more bots.
- **Loopback IPs:** unique `127.x.x.x` binds bypass the server's per-IP 500 ms
  connect throttle. On stock Linux `lo` is configured as `127.0.0.1/8`, so the
  whole /8 is bindable (~16.7M addresses; `LoopbackBindForIndex` walks exactly
  that space). Past it, bots share IPs and the throttle re-engages (slower
  join, not an error). A host that does not route `127.0.0.0/8` (macOS routes
  `127.0.0.1/32`) makes the client log one `NOTE loopback bind map
  unavailable` per bot and fall back to a shared `127.0.0.1`, the same
  slower-join cost rather than a failed cohort.
- **Server-side caps:** the dedicated server has its own limits that bound a
  bot cohort: MaxPlayers (join denial past it, `NetPackagePlayerDenied`
  reason 2), the LiteNetLib join-churn race under >12 simultaneous joins
  (mitigate with `--ramp-ms`, see the Verified-game-builds / join-flake note
  above), and world-spawn caps (MaxSpawnedZombies).
- **Measurement hygiene:** for perf A/B, disable telnet pressure
  (`--no-spawn-zombies --no-kill-fallback`) so the measurement is join/action
  cost only, and use `--ramp-ms` for a deterministic active-client curve.

## Troubleshooting

- **Bots never connect (UDP):** the game UDP port is `ServerPort + 2` (e.g.
  26902 for 26900). Verify the server listens on both; `ss -ulnp` shows the
  UDP socket. Join against `--port 26902`, not 26900.
- **Joins stall / `Limiting connect rate from that IP!`:** the dedicated server
  rate-limits per-IP connections (500 ms window). Unique `127.x.x.x` binds
  bypass it; if several bots share an IP, slow the cohort with `--ramp-ms` or
  drop `--concurrency`.
- **Empty world, no zombies spawn:** empty height-test maps often lack AI spawn
  points. Use a stock pregen or RWG 4k (see `start_dedicated_prefab.sh`); join
  mode already telnet-spawns zombies near bots by default (`--no-spawn-zombies`
  disables it), so verify the admin telnet endpoint is reachable.
- **RWG warm-up is slow:** first RWG generation takes minutes; join after the
  log shows `createWorld() done`. For repeatable loads use a fixed world
  (`RE_WORLD_NAME=pregen06k01` or a saved RWG) instead of regenerating per run.

## Verified game builds

`PackageCodec.GameVersion` is pinned to **V3.5.0 (b16)** (previously V3.4.0
b10), i.e. `VersionInfo(1, 3, 50, 16)`: the engine packs release `V` as
release=1, major=3, and minor=50 for "3.5.0", and `Constants..cctor` builds that
tuple. The join client reads the server's version from `NetPackagePackageIds`
and builds its `PlayerLogin` from it (VersionAuthorizer compares
`LongStringNoBuild`, where the display form packs Minor as `mid*10 + patch`, so
50 renders as "V 3.5.0"), so joining another build of the same branch works
without a client change. The golden-wire body size constants and the checked-in
`PackageIds` head fixtures (V3.0.1 b4 and V3.1.0 b14 with 189 mappings, V3.5.0
b16 with 190) are build-specific and fail loudly (`FAIL golden-wire`) on a
different build. Bump `GameVersion` and re-verify against the new dump before
shipping a fixture for another release.

The V3.5.0 b16 wire registry holds the same 190 packages (ids 0..189) as
V3.4.0 b10, with the same registration walk and metadata order; no id moved and
no package was added or removed. The V3.4.0 measured table
(`../7dtd-engine-research/workspace/outputs/wire/netpackage-ids-v3.4.0.json`)
still describes the registry, and the IL probe over the V3.5.0 DLL reproduces it
byte for byte. One package body changed: `NetPackageAddRemoveBuff` (id 3) gained
a trailing `instigatorItemName` string, set only by `MinEventActionAddBuff`.
The state observer reads and bounds-checks that string; a V3.4.0 and a V3.5.0
peer break on the package (and the version gate already rejects a mixed pair).
`StockWireIds` keeps the measured table and `--golden-wire` cross-checks it
against the body builders. The client still resolves ids from the server's
advertised mapping by name, so the table is evidence, not a routing path.

**Live re-verified 2026-12-21 against stock V3.5.0 (b16)**, the dedicated
install at `~/.cache/zdtd-scratch/sdtd_v350` (copied to `.scratch/v350-server`,
`LinuxServer 64 Bit`, Navezgane, Local platform, EAC off): the server booted
headless with `Version: V 3.5.0 (b16)`, a full join reported
`PackageIdsReceived: ver=V 3.5.0 (1.3.50.16) maps=190 eac=False`,
`LoginAnswered: allowed=True`, and a four-bot 45 s wander cohort met the pass
rate at 100 % with no disconnects. Logs and hashes are under
`.scratch/live-v350/` (`loadgen-cli.out`, `loadgen-load.log`,
`loadgen-stats.json`, `server_game.log`, `evidence.sha256`).

Two harness conditions carried over from the V3.4.0 run. The stock server
accepts the Local platform only when its `platform.cfg` lists `Local` in
`serverplatforms`; the shipped file does not, and the server then answers
`Kicking player (Unsupported client platform: Local)`. The join also needs the
game's bundled `LiteNetLib.dll`, not the NuGet fallback: `make build` restored
the fallback and every bot failed with `ConnectionFailed` before a single
package arrived, while `make build GAME_DIR=<install>` joined on the first
attempt. Set `LOADGEN_GAME_DIR` for the shell runners, which pass it as
`GameDir`.

The post-login package set received by a fresh bot (ConfigFile x42, AuthState,
IdMapping, WorldSpawnPoints, WorldInfo, WorldAreas, PlayerLoginAnswer,
PlayerId, Localization, DecoUpdate; no EntitySpawn without other entities)
matches the documented join path (`7dtd-engine-research/docs/network/network.md` §3b).

## Reading results

Each client logs its join stage, actions, death cause, respawn count, and final
failure reason. The cohort summary and process exit code are the automation
contract: a probe proves network reachability, while a successful join test
proves the expected handshake and action path completed at the configured pass
rate. The summary's `JOIN_LATENCY` line (and the stats JSON's `joinMsP50`,
`joinMsP95`, `joinMsMax`) reports handshake latency per bot and across the
cohort: connect request to server-confirmed spawn, excluding bots that never
joined. Preserve logs alongside the server configuration and APM session when
comparing runs.

## Reproducible performance runs

Keep the server build, world and seed, bot count, concurrency, duration, action
seed, and telnet pressure identical between baseline and candidate. Warm the
world consistently and avoid comparing initial RWG generation with an already
generated save. The load generator creates demand; use server-side metrics or
the sibling `7dtd-server-apm` project to decide whether a change improved performance.

## Development and cleanup

New contributors: [`CONTRIBUTING.md`](CONTRIBUTING.md) is the runnable path
(setup, verification, edit-test loop, layout).

Upgrading: [`CHANGELOG.md`](CHANGELOG.md) is the release record, and its
`[Unreleased]` section names every breaking change with the replacement and the
migration step.

```bash
make selftest  # in-process mock join and respawn; no game server required
make test      # lint + build + self-test-join + C# unit tests + pytest gates
               # (this is the whole verification; CI runs exactly this)
make clean     # remove C# bin/ and obj/
```

The edit-test loop, one test at a time:

```bash
make unittest-one T=JoinStateMachineTests   # C# test by name substring
make pytest-one T=test_procs                # Python gate by name substring
```

The mock tests validate protocol layouts and state transitions, but a live
server run is still required to validate compatibility with a particular 7DTD
release. `--golden-wire` cross-checks package body layouts against the
independent IL-derived wire docs in `7dtd-engine-research/docs/network/protocol-packages.md`
§6.23 (e.g. `NetPackageEntityPosAndRot`: `rot:Vector3` at byte 17 when
`bUseQRotation=false`, `qrot:Quaternion` when true; both sources agree).

Current protocol, workload, and operations work is tracked in
[`TODO.md`](TODO.md).

## Relationship to other repos

- **7dtd-realearth** (sibling under `~/Desktop/hordeforge/`): RealEarth terrain mod.
  Load-test bots used to live under `tools/simulated_client/`; they now live here.
- **7dtd-server-apm**: dedicated efficiency / APM toolkit (separate concern).
- **7dtd-engine-research**: stock-engine RE corpus; wire layouts here are cross-checked
  against its IL-derived docs (`protocol-packages.md` §6.23), and the stock
  join-churn race it documents (`network.md` §4.0) is what `--ramp-ms`
  mitigates. This repo's server wrapper is also the **live-verification rig** for
  scheduled stock behavior: the research corpus's live runs (air drop, wandering
  horde, blood-moon start, save-format round-trips, weather state; `settime`-driven,
  bot-joined) boot through `scripts/start_dedicated_*.sh`; see
  `7dtd-engine-research/docs/meta/re-methodology.md` 5e. Any save these sessions produce is
  machine-checked against the documented on-disk codecs by
  `7dtd-engine-research/tools/save_roundtrip_check.py` (`make save-roundtrip` there):
  main.ttw, region files, chunk bodies, decoration/multiblocks, id mappings -
  and the stock server itself boots the probe saves back (game-reader round-trip,
  `save-region.md` §1).

## Notes

- Fake clients bind unique `127.x.x.x` addresses to bypass per-IP connect
  throttles.
- Empty height-test style maps often lack AI spawn points; use a stock pregen
  or RWG 4k for real POI/sleeper activity.
- Admin `kill` fallback fires when `spawnscouts` / `spawnentity` cannot place
  zombies, keeping
  death/respawn soak working on such maps (`--no-kill-fallback` disables it;
  default on).
- Fake clients are test actors, not gameplay-compatible replacements for the
  official client. Run them only against servers you administer or have
  permission to test.
