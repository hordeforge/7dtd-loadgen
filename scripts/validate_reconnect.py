#!/usr/bin/env python3
"""Live reconnect validation: server restart mid-cohort.

Starts a stock dedicated server, joins a small loadgen cohort (ramped), kills
the server mid-session, restarts it, and asserts the bots rejoin once the
server is back (loadgen's RunWithRejoin retries until the wall clock expires).

This closes the TODO "Test reconnect behavior after server restart" with a
real restart, not just the unit-tested state machine.

Usage:
  python3 scripts/validate_reconnect.py [--players 8] [--hold-before-kill 40]
                                         [--hold-after-restart 30]

Env:
  SKIP_SERVER_START=1 to reuse a running dedicated server (then the script
  only kills/restarts it via the pid from `ss`).
"""

from __future__ import annotations

import argparse
import os
import signal
import socket
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from loadgen_config import env_bool

ROOT = Path(__file__).resolve().parent.parent
GAME_PORT = 26900
TELNET_PORT = 8081

# Boot wrappers this run started, kept so teardown can reap them. A shell only
# reaps a background child when it says so, so an un-waited wrapper sits in the
# process table as a zombie for the rest of the run (this script restarts the
# server once, so two per run).
_SERVER_STARTS: list[subprocess.Popen[bytes]] = []


class ServerPidLookupFailed(RuntimeError):
    """The server PID could not be determined, as opposed to being absent."""


def telnet_ready(timeout_s: float = 180.0) -> bool:
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        try:
            with socket.create_connection(("127.0.0.1", TELNET_PORT), timeout=2):
                return True
        except OSError:
            time.sleep(3)
    return False


def _listening(port: int, proto: str) -> bool:
    """Whether `port` is bound for `proto` ("t" or "u") on this host.

    `ss` is the only way to see another process's socket in stdlib Python, and
    this file already shells out to it for the pid. A game port is UDP and the
    telnet port is TCP, so the protocol is an argument rather than a constant:
    probing a UDP port with a TCP connect always fails, which reads as "the
    server is down" while it is still holding the port.

    An `ss` that cannot run reports the port as still bound, never as free: a
    missing lookup must not be the evidence that lets a restart proceed
    against a port the old server still holds.
    """
    try:
        out = subprocess.run(
            ["ss", f"-{proto}ln"],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        ).stdout
    except OSError as e:
        print(
            f"[reconnect] cannot list {proto} ports via ss: {e}; treating the port as still bound",
            file=sys.stderr,
        )
        return True
    return any(f":{port} " in line for line in out.splitlines())


def wait_gone(timeout_s: float = 60.0) -> bool:
    # Monotonic deadlines: an NTP step mid-wait must not truncate or extend it.
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        if not _listening(GAME_PORT, "u"):
            return True
        time.sleep(2)
    return False


def server_pid() -> int | None:
    """PID of the dedicated server, or None when the lookup succeeded and the
    server is not listening. Raises ServerPidLookupFailed when the lookup
    itself failed: a missing or broken `ss` must not read as "already down",
    because kill_server would then report a kill it never performed and the
    reconnect check would validate a session whose server never restarted.
    """
    # Telnet (8081) binds during boot before the game port (26900) - check
    # both so a kill during startup still finds the server. The game port is
    # UDP, so the two ports are listed under different protocols.
    for port, proto in ((TELNET_PORT, "t"), (GAME_PORT, "u")):
        try:
            out = subprocess.run(
                ["ss", f"-{proto}lnp"],
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                check=False,
            ).stdout
        except OSError as e:
            raise ServerPidLookupFailed(f"ss -{proto}lnp failed: {e}") from e
        for line in out.splitlines():
            if f":{port} " in line and "pid=" in line:
                pid = line.split("pid=")[1].split(",")[0]
                if not pid.isdigit():
                    raise ServerPidLookupFailed(
                        f"ss reported a non-numeric pid {pid!r} for port {port}"
                    )
                return int(pid)
    return None


def kill_server() -> bool:
    try:
        pid = server_pid()
    except ServerPidLookupFailed as e:
        print(f"[reconnect] cannot find the server to kill: {e}", file=sys.stderr)
        return False
    if pid is None:
        print("[reconnect] no server pid found (already down)")
        return True
    print(f"[reconnect] killing server pid={pid}")
    os.kill(pid, signal.SIGTERM)
    if not wait_gone():
        print("[reconnect] server did not stop in time")
        return False
    time.sleep(5)  # let the port fully release before restart
    print("[reconnect] server down")
    return True


def start_server(players: int) -> None:
    env = dict(
        os.environ,
        RE_WORLD_NAME="Navezgane",
        RE_GAME_NAME=f"ReconnectStd_{time.strftime('%Y%m%dT%H%M%SZ', time.gmtime())}",
        RE_SERVER_MAX_PLAYERS=str(max(players, 16)),
    )
    _SERVER_STARTS.append(
        subprocess.Popen(
            ["bash", str(ROOT / "scripts/start_dedicated_navezgane.sh")],
            cwd=ROOT,
            env=env,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.STDOUT,
        )
    )


def reap_server_starts() -> None:
    """Wait out (or stop) every boot wrapper this run started.

    The wrapper stays alive for the whole dedicated boot, waiting for
    "StartGame done", so it outlives the telnet-ready wait that follows it. Left
    un-waited it is a zombie for the rest of the run; a wrapper still booting at
    teardown would also keep waiting on a server that is being stopped under it.
    """
    for proc in _SERVER_STARTS:
        if proc.poll() is not None:
            proc.wait(timeout=0)  # reaps the exited child
            continue
        proc.terminate()
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait(timeout=15)


def stop_server() -> None:
    """Stop the dedicated server this run started (same ownership rule as
    bloodmoon_profile/capacity_sweep): a server left behind keeps holding the
    game + telnet ports and loading the host until someone notices. A
    half-booted one holds them too, so every exit path stops it."""
    try:
        pid = server_pid()
    except ServerPidLookupFailed as e:
        # Teardown still has to report; a server that outlives the run is the
        # expensive miss here, so say the stop did not happen.
        print(
            f"[reconnect] teardown: cannot look up the server pid ({e}); it may still be running",
            file=sys.stderr,
        )
        return
    finally:
        reap_server_starts()
    if pid is None:
        print("[reconnect] teardown: server already down")
        return
    print(f"[reconnect] teardown: stopping server pid={pid}")
    os.kill(pid, signal.SIGTERM)
    if not wait_gone(timeout_s=30):
        print("[reconnect] teardown: SIGTERM timed out, sending SIGKILL")
        try:
            os.kill(pid, signal.SIGKILL)
        except OSError:
            pass


def main() -> int:
    ap = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    ap.add_argument("--players", type=int, default=8, help="cohort size (default: %(default)s)")
    ap.add_argument(
        "--hold-before-kill", type=float, default=40.0, help="seconds of walking before kill"
    )
    ap.add_argument(
        "--hold-after-restart", type=float, default=30.0, help="seconds to observe rejoins"
    )
    args = ap.parse_args()

    skip_start = env_bool("SKIP_SERVER_START")
    # proc is set inside try so a fault or Ctrl-C on ANY step reaches the
    # teardown below: an orphaned cohort keeps wandering against the server
    # until its wall clock expires.
    proc = None
    try:
        if not skip_start:
            print(f"[reconnect] starting dedicated (Navezgane, {args.players} players)...")
            start_server(args.players)
            if not telnet_ready():
                print("[reconnect] FAIL: server did not come up")
                return 1
            print("[reconnect] server up")

        # Join cohort (ramped to avoid the join-churn race; long timeout so the
        # bots keep retrying through the kill + restart).
        print(f"[reconnect] joining {args.players} bots (ramp 2.5 s)...")
        exe = ROOT / "src/LoadGen/bin/Release/net8.0/7dtd-loadgen.dll"
        stamp = time.strftime("%Y%m%dT%H%M%SZ", time.gmtime())
        log_path = ROOT / "server" / "logs" / f"reconnect_{stamp}.out"
        log_path.parent.mkdir(parents=True, exist_ok=True)
        cmd = [
            "dotnet",
            str(exe),
            "--join",
            "--count",
            str(args.players),
            "--concurrency",
            str(args.players),
            "--mode",
            "wander",
            "--respawn",
            "--max-lives",
            "0",
            "--timeout",
            str(int(args.hold_before_kill + args.hold_after_restart + 120) * 1000),
            "--pace-ms",
            "40",
            "--no-spawn-zombies",
            "--ramp-ms",
            "2500",
            "--min-pass-rate",
            "0.5",  # tolerate the kill gap; rejoins count as passes
            "--log",
            str(log_path),
            "--host",
            "127.0.0.1",
            "--port",
            str(GAME_PORT + 2),
        ]
        with log_path.open("w", encoding="utf-8", newline="\n") as fh:
            proc = subprocess.Popen(cmd, stdout=fh, stderr=subprocess.STDOUT)
            time.sleep(args.hold_before_kill)

            # Kill and restart mid-cohort.
            print("[reconnect] killing server mid-cohort...")
            if not kill_server():
                print("[reconnect] FAIL: aborting")
                return 1
            print("[reconnect] restarting server...")
            start_server(args.players)
            if not telnet_ready():
                print("[reconnect] FAIL: server did not come back up")
                return 1
            print("[reconnect] server restarted")

            # Observe rejoins for the hold window.
            time.sleep(args.hold_after_restart)
        out = log_path.read_text(encoding="utf-8", errors="replace") if log_path.exists() else ""
        joins = out.count("STAGE Joined")
        rejoin_lines = [ln for ln in out.splitlines() if "REJOIN" in ln]
        joined_lines = [ln for ln in out.splitlines() if "JOINED entity=" in ln]
        # A rejoin is any retry past the first join attempt per bot. Success = at
        # least one bot logged a REJOIN after the server came back, and at least
        # one bot in the world ("JOINED entity="; "PASS joined" is the
        # session-end summary, written only at disconnect).
        ok = joins >= 1 and len(rejoin_lines) >= 1 and len(joined_lines) >= 1
        print(
            f"[reconnect] joins={joins} rejoin events={len(rejoin_lines)} "
            f"joined={len(joined_lines)} log={log_path.name}"
        )
        print(f"[reconnect] {'PASS' if ok else 'FAIL'}: bots rejoined after server restart")
        return 0 if ok else 1
    finally:
        if proc is not None:
            proc.terminate()
            try:
                proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                proc.kill()
                # The cohort is this process's own child: a kill with no
                # following wait leaves it unreaped in the process table for
                # the rest of the run, which is also the window the server
                # teardown below runs in.
                proc.wait(timeout=10)
        # A pre-existing server (SKIP_SERVER_START=1) belongs to its operator
        # and is left alone; anything this run booted, it stops.
        if not skip_start:
            stop_server()


if __name__ == "__main__":
    sys.exit(main())
