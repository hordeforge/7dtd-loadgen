# AGENTS.md - 7dtd-loadgen

LiteNetLib **load-test clients** for **7 Days to Die** dedicated servers
(target **V3.4.0**). Bots join the real game protocol, wander, optionally take
pressure, die, respawn, and rejoin until a wall-clock timeout.

Not a full game client. Not a profiler. Not an optimizer.

Workspace root guide: [`hordeforge/.github` MODDING_BEST_PRACTICES.md](https://github.com/hordeforge/.github/blob/main/MODDING_BEST_PRACTICES.md)

## Scope

| Owns | Does not own |
|---|---|
| net8 LiteNetLib join bots, actions, death/respawn | Server measurement (use `7dtd-server-apm`) |
| Dedicated start helpers and workload runners | Runtime optim patches (use `7dtd-server-optimizer`) |
| Protocol self-tests and golden-wire gates | In-game `Mods/` install |
| Controlled multiplayer demand for A/B runs | RealEarth terrain generation |
| Demand for playtest/APM A/B (barriers, peers) | Playtest world-under-test / suite scoring (`7dtd-playtest`; prefer sandbox/attach over loadgen dedi as default target) |

## Critical rules

1. **Generate load only.** Never apply Harmony patches or ship performance “fixes” from this repo.
2. **EAC and full encryption are not supported for bots.** Test servers must disable EAC. Do not claim official-client parity.
3. **Run bots only against servers you administer** or have permission to test.
4. **Telnet passwords are test-only.** Prefer env / local config; default lab password must not be exposed publicly.
5. **Reproducible perf runs need fixed world, seed, bot count, concurrency, duration, action seed, and pressure settings.** Warm worlds consistently; do not compare first RWG gen to a warm save.
6. **Fake clients bind unique `127.x.x.x` addresses** to bypass per-IP connect throttles; preserve that behavior when changing networking. Where the host does not route `127.0.0.0/8`, the client probes the address and shares `127.0.0.1` rather than failing the bot, so a missing map must degrade to a shared bind, never to a join failure.
7. **.NET 8** for the client (`src/LoadGen`). Python runs through **`uv`**, never pip and never a bare `python3`: the Makefile lanes use `uv run --locked`, and every `scripts/*.sh` reaches its tools through `run_python` from `scripts/python_env.sh` (`uv run --locked --project "$ROOT" python`). A script that calls the host `python3` runs on whatever interpreter the machine has, which is a different stdlib than the pin `uv.lock` and `.python-version` record; `tests/test_build_contract.py` fails the lane when one appears. The sibling renderer's `sbconfig.py` is the one exception: it belongs to `7dtd-sandbox` and that checkout states its own interpreter.
8. **No AI attribution** in commits/docs/comments. **No em dashes** in shipped text.
9. Empty height-test maps often lack AI spawn points; prefer stock pregen or RWG 4k for sleeper/POI pressure.
10. **Overlapping runs are refused, not merged.** `run_loadgen.sh` takes an
    advisory flock per target `host:port` (exit 4); `scripts/runlock.py` gives
    the two Python load profiles (`bloodmoon_profile`, `capacity_sweep`) the
    same lock, same file name, so the lanes exclude each other. Boot is the
    destructive step: `start_dedicated_prefab.sh` opens with
    `pkill -x 7DaysToDieServe`, and both profiles end in a `procs.kill` by
    cmdline substring, so a second run ends the first one's server and cohort
    and both then report numbers from a world neither measured.
    `LOADGEN_ALLOW_OVERLAP=1` is the deliberate opt-out; the profiles pass it
    to the `run_loadgen.sh` and the `start_dedicated_prefab.sh` they start
    internally, which are the nested cases where the overlap is the intent.
    The boot script itself takes the same lock (keyed on the LiteNet join port,
    `ServerPort + 2`) before it rewrites `platform.cfg`, quarantines the mod
    or pkills a dedicated, and releases it once the server is launched, so a
    bare `make dedicated-4k` is refused while a measured run holds the target.
    `runlock.py` separates contention (exit 4, the shell runner's code) from a
    lock file it could not open (exit 5): the guard is inert in the second
    case, so it must not be read as "wait for the other run".
    The two orchestrators hold the same lock across the whole measured run,
    not only around their boot: `compare_sut.sh` takes the stock and zdtd join
    ports on fds 9 and 8, `bench_stock.sh` takes the stock one, and each passes
    `LOADGEN_ALLOW_OVERLAP=1` to the `start_dedicated_prefab.sh` and
    `run_loadgen.sh` it starts, which is the same nested case the profiles use.
    `reset_world.sh` takes it too: it stops the dedicated and wipes the save,
    so a reset raced against a measured run destroys the world that run is
    measuring, and it passes the opt-out to the boot it execs with `--start`.
    One implementation owns the file name, tag and exit code:
    `acquire_run_lock` in `scripts/harness_lib.sh`, which every shell lane and
    `runlock.py` must agree with byte for byte
    (`tests/test_harness_contract.py`).
11. **Remote text into a log line goes through `RunReport.ScrubLineUnsafe`**
    (or `RunReport.SafeText`, which caps as well). `char.IsControl` is not the
    test: it is false for U+2028 and U+2029, and the Python report lanes read
    the client log with `str.splitlines`, which breaks a line on either. A
    player name or a ban reason carrying one forges a log line in the run's own
    evidence. The bidi controls (U+061C, U+200E, U+200F, U+202A..U+202E,
    U+2066..U+2069) are scrubbed for the same reason: they reorder what the
    operator reads. Zero-width joiners and spaces are not; U+200D carries emoji
    sequences. Everything else passes through, non-ASCII letters included, so
    death-word and name matching still work. Player-name identity is compared in
    NFC (`WorldDeathBus.NormalizeIdentity`); do not match it byte-wise.

## Build / test / run

```bash
make build
make selftest          # in-process mock join + respawn; no dedicated required
make test              # lint (shellcheck + ruff + ty) + build + selftest
                       # + C# unit tests + pytest gates
make dedicated-4k      # start RWG 4096 dedicated (POI/sleepers)
make join              # join bots (defaults: port 26902, count 6)
make dedicated-realearth
make join-realearth
make scenarios
make clean
```

Full lane catalog (unit tests, bench-stock, compare-*, research-save-check): `make help`.
CI runs `make test`.

```bash
# CLI
./src/LoadGen/bin/Release/net8.0/7dtd-loadgen --help
./src/LoadGen/bin/Release/net8.0/7dtd-loadgen --join --host 127.0.0.1 --port 26902 \
  --count 8 --timeout 3600000

# Env overrides for scripts
LOADGEN_COUNT=24 LOADGEN_PORT=26902 LOADGEN_TIMEOUT=1800000 ./scripts/run_loadgen.sh
```

Default dedicated install:

```text
~/.local/share/Steam/steamapps/common/7 Days to Die Dedicated Server
```

Override with `-p:GameDir=...` or `SEVENDTD_SERVER_DIR`. Userdata default:
`~/.cache/7dtd-loadgen` (`RE_DEDICATED_USERDATA`).

Lab telnet (from README helpers): `127.0.0.1:8081` (test-only credentials).

## Layout

```text
Directory.Build.props  Shared C# build flags: LangVersion pin, PathMap, no
                       git queries at compile time (keeps artifacts
                       byte-identical across checkout paths)
global.json            SDK pin: 8.0.x only (rollForward latestFeature)
.python-version        Python pin: 3.11, the minor ty analyses against
src/LoadGen/       C# client (join, actions, death, respawn, telnet pressure)
src/LoadGen.Tests/ C# unit tests (`make unittest`)
scripts/           dedicated start + client/scenario/bench runners
tests/             Python gates: golden-wire, self-test, scenario/compare/bench
tools/             report + comparison tooling
```

Python test deps come from `uv.lock` (`make test` runs
`uv run --locked --extra dev pytest`); do not bypass the lock with
`uv run --with`. The interpreter is pinned by `.python-version` (3.11) and
must stay the minor `[tool.ty.environment] python-version` analyses; `uv` resolves it,
so a host with only a newer Python downloads the pinned one rather than
silently running the gates elsewhere.

A new dependency needs a reason recorded here (or in `README.md`) that beats
writing it: the tree is stdlib-only on the Python side and one NuGet package
(`LiteNetLib`, exact-pinned) on the client. `tests/test_dependency_contract.py`
is the gate: it fails an unpinned range, an uncommitted lock, a dev extra no
lane runs, an import nothing declared, and a NuGet audit posture dropped from
`Directory.Build.props`. `make sbom` renders both lock files as CycloneDX.

## Workload controls

Common knobs: `--count`, `--concurrency`, `--timeout`, `--mode`, `--actions`,
`--pace-ms`, `--seed`, `--min-pass-rate`,
`--no-spawn-zombies`, `--spawn-every-ms`, `--spawn-per-player`,
`--kill-fallback` / `--no-kill-fallback`.

Exit code + cohort summary are the automation contract. Preserve client logs
with server config and APM session IDs when comparing runs.

## Deterministic replay

`--seed` decides a bot's action stream, its think-time stream and its place in
the cohort. Bot seeds are `actionSeed + clientId + life * 997`, and they pass
through `BotRng.Decorrelate` before reaching `Random`: a seeded `Random` lays
nearby seeds' opening values on a fixed lattice, which would start the cohort in
near-lockstep.

The action loop takes its clock (`ActionLoop.Options.ElapsedMs`) and its
think-time wait (`ActionLoop.Options.Sleep`) from its options, defaulting to a
real stopwatch and `Thread.Sleep`. A test injects both to replay a whole run on
virtual time and diff the log stream against another execution of the same seed;
`ActionLoopReplayTests` does exactly that. New time or randomness in the decision
path belongs behind the same options rather than a direct clock or `Random` call.

## Docs / tracking

| Path | Role |
|---|---|
| `README.md` | Operator guide |
| `CHANGELOG.md` | Release record; `tests/test_release_contract.py` gates it against the shipped version |
| `TODO.md` | Protocol, workload, ops backlog |
| `BLOODMOON.md` | Canonical worst-case load profile |
| [`hordeforge/.github` MODDING_BEST_PRACTICES.md](https://github.com/hordeforge/.github/blob/main/MODDING_BEST_PRACTICES.md) | Workspace boundaries and EAC notes |

## Sibling projects

| Project | Role |
|---|---|
| `../7dtd-server-apm` | Capture/compare while load runs; may call public runners only |
| `../7dtd-server-optimizer` | Optim under test; independent install |
| `../7dtd-realearth` | Optional RealEarth world under test; bots used to live under its tools |
| `../7dtd-sandbox` | Owns the workspace serverconfig renderer (`scripts/sbconfig.py`) and instance isolation |

Do not silently install mods into game trees from loadgen except via explicit
documented dedicated-start scripts the operator runs.

### Serverconfig rendering lives in Safehouse

`scripts/start_dedicated_prefab.sh` and `scripts/compare_sut.sh` render their
config through `$SANDBOX_ROOT/scripts/sbconfig.py render` (default
`../7dtd-sandbox`), and fail by name when that checkout is absent. This repo
ships no XML rewriter: one renderer per workspace is what keeps escaping,
comment handling and insert-if-missing from drifting across four copies. See
[ADR 0001](https://github.com/hordeforge/.github/blob/main/docs/adr/0001-test-tiers-and-declarative-suites.md).
Its rerun-convergence gate moved with it, to
`7dtd-sandbox/scripts/test_sbconfig.py`.

## RealEarth

[`docs/REALEARTH.md`](docs/REALEARTH.md) - scenario catalog; server scripts stay in `../7dtd-realearth`.

## Stock-game research -> 7dtd-engine-research

Anything that studies the **stock** dedicated server belongs in
[`../7dtd-engine-research/`](../7dtd-engine-research/), not here: reverse-engineering
narratives (`docs/`), the Mono.Cecil dump tooling (`tools/`), wire/protocol
analysis, and engine cost/loop RE. This repo owns load generation and LiteNetLib test clients;
it does not host stock-game RE docs or dumpers. When RE is needed, add it
under `../7dtd-engine-research/` and link back. How to RE:
[`../7dtd-engine-research/docs/meta/re-methodology.md`](../7dtd-engine-research/docs/meta/re-methodology.md).

## Python type checking

Use `ty` for local Python type checking. Run `uvx ty check` on the relevant paths from the project root, or `uv run ty check` if the project already pins `ty`.
