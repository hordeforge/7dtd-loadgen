#!/usr/bin/env python3
"""Standard blood-moon stress profile: 64 live players + ~1000 ENDGAME zombies.

The canonical worst-case load: if the sim holds ~20 TPS here, every lighter load is
fine. Composition is a fixed, deterministic endgame mix (radiated commons, ferals,
exploding cops + demolishers, a screamer) so runs are reproducible - unlike an
RNG game horde. Zombies are telnet-spawned (bypasses the MaxSpawnedZombies world cap,
which otherwise limits the game's own spawns to ~MaxSpawnedZombies x1.9 on a blood
moon). Players join on a gentle ramp (~1/s) to avoid the connect/disconnect storm that
64 simultaneous joins triggers (root cause closed 2026-08-10: stock receive-thread
client-list race in LiteNetLib event dispatch, `7dtd-engine-research/docs/network/network.md` §4.0;
the ~1 join/s ramp avoids it - validated 24 bots @ 3 s ramp, 0 drops vs 302 non-ramped).

Env: BM_PLAYERS (64), BM_ZOMBIES (1000), BM_GAMESTAGE (250), BM_HOLD_S (0 = hold until
Ctrl-C; >0 = teardown after N s). Requires a dedicated server reachable on telnet; use
--start-server to bring one up with the blood-moon server caps.
"""

import json
import os
import re
import socket
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import procs
import runlock
from loadgen_config import env_float, env_host, env_int, env_port, env_str

# Teardown targets, matched as a cmdline substring by scripts/procs.py.
BOT_PROC = "net8.0/7dtd-loadgen"
SERVER_PROC = "7DaysToDieServer.x86_64"

ROOT = Path(__file__).resolve().parent.parent
# Run logs are regenerable one-off captures, so they land in the gitignored
# scratch dir instead of the project root.
SCRATCH = ROOT / ".scratch"
# The bot data port is a port: a typo here used to travel as an unvalidated
# string into the client's LOADGEN_PORT and into the run lock's key, and only
# surfaced as a connection failure minutes later. Same range check the shell
# lane's int_in_range applies to LOADGEN_PORT.
HOST = env_host("LOADGEN_HOST")
GAME_PORT = str(env_port("LOADGEN_PORT", 26902))
TELNET_PORT = env_port("LOADGEN_TELNET_PORT", 8081)
# One name for the lab telnet credential across this repo's tools;
# SEVENDTD_TELNET_PASSWORD stays as a legacy alias.
TELNET_PW = (
    os.environ.get("LOADGEN_TELNET_PASSWORD")
    or os.environ.get("SEVENDTD_TELNET_PASSWORD")
    or "retest"
)
# Unset and empty are the same thing here, as they are in run_loadgen.sh's
# ${DOTNET_ROOT:-...}: an empty variable is a shell export that lost its value,
# and reading it as the path would hand the child an empty SDK root.
DOTNET = env_str("DOTNET_ROOT", str(Path.home() / ".cache/dotnet-sdk"))
APM_SNAP = Path(
    env_str(
        "APM_SNAPSHOT",
        str(
            Path.home()
            / ".local/share/Steam/steamapps/common/7 Days to Die Dedicated Server"
            / "Mods/7dtd-server-apm-bridge/telemetry/apm_app_latest.json"
        ),
    )
)

PLAYERS = env_int("BM_PLAYERS", 64, minimum=1)
ZOMBIES = env_int("BM_ZOMBIES", 1000, minimum=1)
GAMESTAGE = env_int("BM_GAMESTAGE", 250, minimum=0)
HOLD_S = env_int("BM_HOLD_S", 0, minimum=0)
# Frame-period budget for the "are we at 20 TPS" verdict (unityDeltaMs). 20 TPS
# is a 50 ms period; 55 ms is the harness slack on top of it, the same default
# capacity_sweep uses (SWEEP_BUDGET_MS), so the two profiles judge the same
# load the same way.
FRAME_BUDGET_MS = env_float("BM_FRAME_BUDGET_MS", 55.0, minimum=0.1)

# Deterministic endgame composition (weights per 20-zombie cycle). ~15% exploders
# (FatCop + Demolition), the rest radiated/feral tanks + a screamer. All names
# verified present in this build's entityclasses.xml.
ENDGAME_MIX = (
    ["zombieBoeRadiated"] * 3
    + ["zombieMarleneRadiated"] * 2
    + ["zombieJoeRadiated"] * 2
    + ["zombieArleneRadiated"] * 2
    + ["zombieSteveRadiated"] * 2  # radiated bulk (11)
    + ["zombieBikerFeral"] * 2
    + ["zombieWightFeral"] * 1  # feral tanks (3)
    + ["zombieSoldierRadiated"] * 1  # heavy (1)
    + ["zombieFatCop"] * 2
    + ["zombieDemolition"] * 1  # exploders (3)
    + ["zombieScreamer"] * 1  # summoner (1)
)  # 20 per cycle


def log(msg):
    # UTC, like every other stamp this repo writes (the save name below, the
    # runner manifest, the client's event lines). A local prefix puts the
    # profile's own timeline a zone offset away from the evidence it is read
    # against, and at a fall-back transition the local clock repeats an hour,
    # so two different moments in one run print the same prefix.
    print(f"[{time.strftime('%H:%M:%S', time.gmtime())}] {msg}", flush=True)


def decode_stream(chunks):
    """Decode accumulated socket chunks as one UTF-8 stream.

    TCP splits multi-byte sequences (player names in listplayers rows) at
    arbitrary byte offsets; decoding each chunk independently turns every
    split into U+FFFD mojibake. The C# side fixes the same defect with
    Utf8ChunkDecoder, and tools/sut_telnet.py accumulates raw bytes for one
    final decode - this is that convention.
    """
    return b"".join(chunks).decode("utf-8", errors="replace")


def telnet(cmds, settle=1.0):
    out = []
    try:
        with socket.create_connection((HOST, TELNET_PORT), timeout=10) as s:
            s.settimeout(3)

            def drain(sec):
                # Monotonic: a wall-clock step must not cut the settle window.
                end = time.monotonic() + sec
                while time.monotonic() < end:
                    try:
                        b = s.recv(65536)
                        if b:
                            # Raw bytes only; decode_stream folds them once
                            # below so chunk boundaries stay invisible.
                            out.append(b)
                    except TimeoutError:
                        break

            drain(0.5)
            s.sendall((TELNET_PW + "\n").encode())
            drain(0.5)
            for c in cmds:
                s.sendall((c + "\n").encode())
                time.sleep(0.02)
            drain(settle)
    except OSError as e:
        log(f"telnet error: {e}")
    return decode_stream(out)


class SnapshotUnavailable(RuntimeError):
    """The APM bridge snapshot is missing, unreadable, or not JSON."""


def player_ids():
    return [int(m) for m in re.findall(r"\d+\.\s*id=(\d+),", telnet(["listplayers"]))]


def alive():
    """Live entity count from a fresh APM snapshot; -1 when unreadable."""
    try:
        value = (snapshot().get("world") or {}).get("entityAlives")
    except SnapshotUnavailable as e:
        log(f"  apm snapshot unavailable: {e}")
        return -1
    try:
        return int(value) if value is not None else -1
    except (TypeError, ValueError):
        return -1


def zombies_alive(players=None):
    """Live non-player entities. `entityAlives` is the whole live-entity list,
    so counting it directly reports players as spawned zombies and makes every
    spawn loop stop short of its target. `players` is a count the caller already
    has (or None to read it from the same snapshot class)."""
    total = alive()
    if total < 0:
        return -1
    if players is None:
        players = snap_players()
    return max(0, total - max(0, players))


def start_server():
    # Unique save per run: reusing a save from a crashed/saturated run reloads its
    # persisted entities + stale player profiles and poisons the load (bot churn).
    # UTC stamp, not local: at a fall-back transition the local clock repeats an
    # hour, and two runs then resolve to the same save name.
    game_name = f"BloodMoonStd_{time.strftime('%Y%m%dT%H%M%SZ', time.gmtime())}"
    env = dict(
        os.environ,
        DOTNET_ROOT=DOTNET,
        RE_WORLD_NAME="Navezgane",
        RE_GAME_NAME=game_name,
        RE_SERVER_MAX_PLAYERS=str(max(PLAYERS, 64)),
        RE_MAX_ZOMBIES=str(max(ZOMBIES, 64)),
        RE_ENEMY_DIFFICULTY="5",
        # This profile already holds the target's run lock (main), and
        # start_dedicated_prefab.sh contends for that same lock before its
        # destructive pkill. Without the opt-out the boot reads its own
        # parent's lock and exits 4 with no server running.
        LOADGEN_ALLOW_OVERLAP="1",
    )
    log(f"starting server (MaxSpawnedZombies={max(ZOMBIES, 64)}, maxplayers={max(PLAYERS, 64)})...")
    SCRATCH.mkdir(exist_ok=True)
    log_path = SCRATCH / "bloodmoon_server_start.log"
    try:
        with log_path.open("wb") as fh:
            r = subprocess.run(
                ["bash", str(ROOT / "scripts/start_dedicated_prefab.sh")],
                cwd=ROOT,
                env=env,
                timeout=400,
                stdout=fh,
                stderr=subprocess.STDOUT,
                check=False,
            )
    except subprocess.TimeoutExpired as e:
        # Same surface as a non-zero exit: the operator gets the boot log tail,
        # not a bare traceback.
        tail = (
            log_path.read_text(encoding="utf-8", errors="replace")[-2000:]
            if log_path.is_file()
            else ""
        )
        raise RuntimeError(f"start_dedicated_prefab timed out after 400s\n{tail}") from e
    if r.returncode != 0:
        tail = (
            log_path.read_text(encoding="utf-8", errors="replace")[-2000:]
            if log_path.is_file()
            else ""
        )
        raise RuntimeError(f"start_dedicated_prefab failed rc={r.returncode}\n{tail}")
    time.sleep(5)


def join_ramped(target):
    # Single loadgen process, gentle ramp (~1 join/s) so joins do not storm the connect
    # pump. Unique bot names come from one process (multi-process would name-collide).
    ramp_ms = str(target * 1000)
    env = dict(
        os.environ,
        DOTNET_ROOT=DOTNET,
        LOADGEN_MODE="join",
        LOADGEN_HOST=HOST,
        LOADGEN_PORT=GAME_PORT,
        LOADGEN_COUNT=str(target),
        LOADGEN_CONCURRENCY=str(target),
        LOADGEN_RAMP_MS=ramp_ms,
        LOADGEN_TIMEOUT="3600000",
        LOADGEN_BOT_MODE="wander",
        LOADGEN_ACTIONS="100000000",
        LOADGEN_NO_SPAWN="1",
        LOADGEN_SEED="7777",
        LOADGEN_QUIET="1",
        # The profile itself holds this target's run lock
        # (runlock.acquire_or_exit in main), and it is the only cohort this
        # run starts. Without the opt-out the nested runner would read its
        # own parent's lock and exit 4 before joining a single bot.
        LOADGEN_ALLOW_OVERLAP="1",
    )
    SCRATCH.mkdir(exist_ok=True)
    fh_path = SCRATCH / "bloodmoon_bots.log"
    with fh_path.open("wb") as fh:
        p = subprocess.Popen(
            ["bash", str(ROOT / "scripts/run_loadgen.sh")], cwd=ROOT, env=env, stdout=fh, stderr=fh
        )
    # wait for a STABLE cohort (tolerate ramp churn): count must hold >= 90% target twice.
    # Monotonic deadline: the ramp gate measures elapsed time, not wall time.
    deadline = time.monotonic() + target + 180
    hits = 0
    while time.monotonic() < deadline:
        # A cohort that already exited (build failure, gate FAIL, crash) cannot
        # reach the target: waiting out the ramp deadline would stall the profile
        # for minutes after an instant failure. Report and return what we know.
        if p.poll() is not None:
            log(f"  join ramp: client exited early rc={p.returncode}; see {fh_path.name}")
            break
        time.sleep(10)
        n = len(player_ids())
        log(f"  join ramp: {n}/{target} players")
        if n >= target * 0.9:
            hits += 1
            if hits >= 2:
                break
        else:
            hits = 0
    return p, len(player_ids())


def set_gamestage(stage):
    ids = player_ids()
    # No `setgamestage` command exists (gamestage is read-only); game stage is
    # derived from player XP/level. Give each bot enough XP to reach a level
    # whose gameStage approximates the target. GS is level-dominated; ~250 GS
    # needs a high level, so grant a large flat XP (the blood-moon party budget
    # scales with party game stage, see research aidirector.md).
    for pid in ids:
        telnet([f"givexp {pid} 5000000"], settle=0.6)
    log(f"  gamestage boosted via givexp -> ~{stage} target")
    time.sleep(3)


def spawn_endgame(target):
    """Spawn the endgame mix up to `target`, returning the reached count, or
    None when the live count was never readable.

    An unknown count is not a count of zero. `zombies_alive` reports -1 for an
    unreadable snapshot, and -1 compares below every target, so a loop that
    took it at face value would keep spawning into a server nobody is
    measuring and then print the sentinel back as a reached ceiling.
    """
    cur = zombies_alive()
    if cur < 0:
        log(
            "  apm snapshot unavailable, so the live-zombie count is unknown - "
            "aborting spawn rather than reporting an unverified ceiling"
        )
        return None
    stalls = 0
    telnet_fails = 0
    # A round that did not move the entity count is not proof that its batch
    # failed: the count is read from a fresh APM snapshot, and an autosave or a
    # late snapshot can report the pre-round number. Re-sending the full batch
    # then stacks a second copy of every entity in it on a server nobody
    # despawns, so a stalled round is followed by a single-entity probe round
    # and the count gets a chance to catch up.
    probe_next_round = False
    while cur < target and stalls < 4:
        ids = player_ids()
        if not ids:  # listplayers can time out under load; retry before believing it
            time.sleep(2)
            ids = player_ids()
        if not ids:
            sp = snap_players()
            if sp > 0:  # players are really there, telnet just hitched
                telnet_fails += 1
                if telnet_fails >= 6:
                    # Server too bogged to service telnet = it has already saturated.
                    # Stop here and report the reached ceiling instead of hanging.
                    log(
                        f"  telnet unresponsive under load x{telnet_fails} - server saturated "
                        f"at ~{cur} zombies; stopping spawn"
                    )
                    break
                log(f"  listplayers empty but players present (x{telnet_fails}) - retrying")
                time.sleep(3)
                continue
            if sp < 0:
                log(
                    "  apm snapshot unavailable, so player count is unknown - "
                    "aborting spawn rather than reporting an unverified ceiling"
                )
            else:
                log("  no players - aborting spawn")
            break
        telnet_fails = 0
        # ~1 cycle of the mix distributed across players per round.
        cmds = []
        mi = 0
        per = 1 if probe_next_round else max(1, (target - cur) // max(1, len(ids)) // 4 + 1)
        for pid in ids:
            for _ in range(per):
                cmds.append(f"spawnentity {pid} {ENDGAME_MIX[mi % len(ENDGAME_MIX)]}")
                mi += 1
        telnet(cmds, settle=4)
        new = zombies_alive(len(ids))
        if new < 0:
            log(
                "  apm snapshot unavailable mid-ramp, so the reached count is "
                "unknown - stopping spawn rather than reporting an unverified ceiling"
            )
            return None
        log(f"  spawn: alive={new}/{target}" + (" (probe round)" if probe_next_round else ""))
        stalls = stalls + 1 if new <= cur + 2 else 0
        # Only a stalled round forces the next one to probe; a round that moved
        # the count resumes full batches.
        probe_next_round = new <= cur + 2
        cur = new
    return cur


def snapshot():
    """One APM reading, or SnapshotUnavailable naming the file and the cause.

    Lost telemetry is never mapped to an empty dict: every caller would then
    read missing fields as measurements of zero."""
    telnet(["apm dump"])
    time.sleep(1.5)
    try:
        raw = APM_SNAP.read_text(encoding="utf-8")
    except OSError as e:
        raise SnapshotUnavailable(f"{APM_SNAP}: {e}") from e
    try:
        return json.loads(raw)
    except json.JSONDecodeError as e:
        raise SnapshotUnavailable(f"{APM_SNAP}: invalid JSON ({e})") from e


def snap_players():
    """Live player count, or -1 when the snapshot is unreadable (so a broken
    telemetry path is never reported as a server with no players)."""
    try:
        d = snapshot()
    except SnapshotUnavailable as e:
        log(f"  apm snapshot unavailable: {e}")
        return -1
    return (d.get("world") or {}).get("players") or 0


def health():
    """Steady-state reading, flagged readable=False with the cause when the
    snapshot is unavailable. A caller judging a load from a dict of Nones would
    report a server it never measured."""
    try:
        d = snapshot()
    except SnapshotUnavailable as e:
        return {"readable": False, "error": str(e)}
    w = d.get("world") or {}
    u = d.get("update") or {}
    # unityDeltaMs is the real frame period (the "are we at 20 TPS" signal,
    # judged against FRAME_BUDGET_MS).
    return {
        "readable": True,
        "entityAlives": w.get("entityAlives"),
        "players": w.get("players"),
        "frameMs": w.get("unityDeltaMs"),
        "tickAvgMs": u.get("serverTickIntervalAvgMs"),
        "tickMaxMs": u.get("serverTickIntervalMaxMs"),
        "gmMaxMs": u.get("gmUpdateDurationMaxMs"),
        "lateTicks": u.get("lateTicks"),
        "stallMs": u.get("tickStallMsTotal"),
    }


def teardown(bots, stop_server=False):
    """Stop the workload on every exit path. A cohort left running keeps loading
    the server (and the host) until its own wall clock expires, poisoning any
    run that follows; Ctrl-C mid-spawn must tear down exactly like a clean end.
    A server this run started via --start-server is stopped too (same ownership
    rule as capacity_sweep); a server this profile found already running is
    left alone."""
    log("tearing down")
    telnet(["kickall", "kick all"])
    if bots is not None:
        bots.terminate()
        try:
            bots.wait(timeout=15)
        except subprocess.TimeoutExpired:
            bots.kill()
            # The cohort is this process's own child, so a kill without a
            # following wait leaves a zombie table entry (and the pid) behind
            # for the rest of the run. The profile holds here while the sweep
            # finishes reading the cohort, so reap before returning.
            bots.wait(timeout=15)
    procs.kill(BOT_PROC)
    if stop_server:
        procs.kill(SERVER_PROC)
        log("stopped the dedicated server this run started")


def main():
    # Both flags are set inside try so every exit path reaches teardown: a fault
    # during server boot must stop the half-booted server, not orphan it.
    started_server = False
    bots = None
    # Taken before the server boot, because boot is itself the destructive step:
    # start_dedicated_prefab.sh pkills any running dedicated, so an overlapping
    # profile would end this one's server mid-measurement. The fd stays open
    # through teardown (the process exiting releases it), so the lock also
    # covers the teardown that stops the cohort.
    runlock.acquire_or_exit(HOST, GAME_PORT, "blood-moon profile")
    try:
        if "--start-server" in sys.argv:
            start_server()
            started_server = True
        log(
            f"=== BLOOD MOON STANDARD: {PLAYERS} players + {ZOMBIES} endgame zombies "
            f"(GS{GAMESTAGE}) ==="
        )
        bots, joined = join_ramped(PLAYERS)
        log(f"players stable: {joined}/{PLAYERS}")
        set_gamestage(GAMESTAGE)
        # Bench godmode (mod diagnostic): level-1 bots die to endgame zombies in
        # seconds, collapsing target anchors into a spawn-equilibrium plateau instead
        # of an active siege. Immortal bots keep the horde attacking.
        telnet(["es benchgod on"], settle=1)
        log("benchgod on (bots immortal - active-siege load)")
        log(f"spawning endgame mix to {ZOMBIES}...")
        za = spawn_endgame(ZOMBIES)
        time.sleep(8)  # let the spawn churn settle before reading steady-state health
        h = health()
        log("=== LOAD ESTABLISHED ===")
        reached = "unknown" if za is None else f"{za}/{ZOMBIES}"
        log(
            f"  players={h.get('players')}  zombies~{reached}  entityAlives={h.get('entityAlives')}"
        )
        log(
            f"  frame={h.get('frameMs')}ms (budget {FRAME_BUDGET_MS}ms/frame)  "
            f"tickMax={h.get('tickMaxMs')}ms  "
            f"gmMax={h.get('gmMaxMs')}ms  lateTicks={h.get('lateTicks')}  "
            f"stall={h.get('stallMs')}ms"
        )
        frame = h.get("frameMs")
        if not h.get("readable"):
            # A missing snapshot is not an over-budget server: say the load was
            # never measured instead of printing a verdict from a None frame.
            log(f"  apm snapshot unreadable: {h.get('error')}")
            log("  VERDICT: UNKNOWN (no apm snapshot; the load was not measured)")
        elif not isinstance(frame, (int, float)):
            log("  VERDICT: UNKNOWN (snapshot has no unityDeltaMs; the load was not measured)")
        else:
            keeps = frame <= FRAME_BUDGET_MS
            over = f"OVER BUDGET at {frame}ms/frame (cannot hold 20 TPS)"
            log(f"  VERDICT: {'HOLDS ~20 TPS' if keeps else over}")
        if HOLD_S <= 0:
            log("holding load (BM_HOLD_S=0). Attach APM/capture now. Ctrl-C to tear down.")
            try:
                while True:
                    time.sleep(30)
                    h = health()
                    if not h.get("readable"):
                        log(f"  hold: apm snapshot unreadable: {h.get('error')}")
                    else:
                        log(
                            f"  hold: alive={h.get('entityAlives')} "
                            f"frame={h.get('frameMs')}ms lateTicks={h.get('lateTicks')}"
                        )
            except KeyboardInterrupt:
                pass
        else:
            log(f"holding {HOLD_S}s...")
            time.sleep(HOLD_S)
    finally:
        teardown(bots, stop_server=started_server)
    log("=== BLOOD MOON STANDARD COMPLETE ===")


if __name__ == "__main__":
    main()
