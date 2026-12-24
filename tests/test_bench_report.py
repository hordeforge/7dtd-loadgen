#!/usr/bin/env python3
"""Offline gates for tools/bench_report.py (bench-stock consolidation).

Synthetic lap evidence dirs verify the repeatability math (per-scenario wall
within +-20% = OK, over = OVER with a hostLoad caveat) and the report shape.
"""

from __future__ import annotations

import json
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / "tools" / "bench_report.py"


def _make_lap(root: Path, lap: str, scenarios: dict[str, dict]) -> Path:
    d = root / lap
    for sc, meta in scenarios.items():
        scd = d / sc
        scd.mkdir(parents=True)
        meta["startUtc"] = meta.get("startUtc", "2026-08-22T10:00:00Z")
        meta["endUtc"] = meta.get(
            "endUtc",
            "2026-08-22T10:01:00Z" if meta.get("wallS", 60) == 60 else "2026-08-22T10:01:30Z",
        )
        (scd / "run-meta.json").write_text(json.dumps(meta), encoding="utf-8")
        if "bench" in meta:
            (scd / "stats.json").write_text(
                json.dumps({"passRate": 1.0, "bench": meta["bench"]}), encoding="utf-8"
            )
    return d


def _run(root: Path, out: Path, extra: list[str] | None = None) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        [sys.executable, str(TOOL), "--laps-dir", str(root), "--out", str(out)] + (extra or []),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=30,
        check=False,
    )


def test_report_repeatability_ok(tmp_path):
    t0 = time.time()
    meta = {
        "scenario": "bench",
        "summary": {"pass": 16, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.2",
        # Format the whole stamp from gmtime (not a pinned date + live
        # time-of-day): a run just before UTC midnight would otherwise wrap
        # endUtc behind startUtc on the same pinned date and clamp wall to 0.
        "startUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0)),
        "endUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0 + 100)),
        "bench": {
            "windowStartMs": 30000,
            "windowEndMs": 90000,
            "actionsPerSec": 280.0,
            "activeMin": 0,
            "activeMax": 16,
        },
    }
    m2 = dict(meta, endUtc=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0 + 110)))  # +10% wall
    _make_lap(tmp_path, "lap1", {"bench": meta})
    _make_lap(tmp_path, "lap2", {"bench": m2})
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "| bench | 100.0 | 110.0 | 10.0% | OK (10.0%) |" in md
    payload = json.loads((out / "bench-stock.json").read_text(encoding="utf-8"))
    assert payload["schema"] == "7dtd.loadgen.benchstock.v1"
    assert set(payload["laps"]) == {"lap1", "lap2"}


def test_report_over_tolerance_flagged(tmp_path):
    t0 = time.time()
    meta = {
        "scenario": "soak-4bot",
        "summary": {"pass": 4, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "8.5",
        "startUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0)),
        "endUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0 + 300)),
    }
    m2 = dict(
        meta,
        endUtc=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0 + 420)),  # +40% wall
        hostLoadEnd="9.0",
    )
    _make_lap(tmp_path, "lap1", {"soak-4bot": meta})
    _make_lap(tmp_path, "lap2", {"soak-4bot": m2})
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "OVER (40.0%) - hostLoad check" in md


def test_three_laps_table_and_worst_case_delta(tmp_path):
    """Three laps: the repeatability table must stay well-formed and both delta
    axes must report the worst lap, not just lap 2. A fixed 5-cell separator
    row and a lap[1]-vs-lap[0] actions/s delta each hid lap 3 entirely."""
    t0 = time.time()

    def at(offset: int) -> str:
        return time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(t0 + offset))

    base = {
        "scenario": "bench",
        "summary": {"pass": 16, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.2",
        "startUtc": at(0),
    }
    # Lap 2 is within tolerance, lap 3 is not: a two-lap comparison says OK.
    _make_lap(
        tmp_path, "lap1", {"bench": dict(base, endUtc=at(100), bench={"actionsPerSec": 100.0})}
    )
    _make_lap(
        tmp_path, "lap2", {"bench": dict(base, endUtc=at(105), bench={"actionsPerSec": 105.0})}
    )
    _make_lap(
        tmp_path, "lap3", {"bench": dict(base, endUtc=at(150), bench={"actionsPerSec": 150.0})}
    )
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")

    header = next(ln for ln in md.splitlines() if ln.startswith("| scenario |"))
    separator = md.splitlines()[md.splitlines().index(header) + 1]
    assert header.count("|") == separator.count("|"), (header, separator)

    assert "| bench | 100.0 | 105.0 | 150.0 | 50.0% | OVER (50.0%) - hostLoad check |" in md
    assert "delta 50.0% OVER" in md


def test_require_laps_gate(tmp_path):
    _make_lap(tmp_path, "lap1", {"bench": {"scenario": "bench", "summary": {"pass": 1, "fail": 0}}})
    out = tmp_path / "out"
    r = _run(tmp_path, out, ["--require-laps", "2"])
    assert r.returncode == 2
    assert "need 2 laps, found 1" in r.stderr


def test_apm_cell_includes_ipc_and_layer_scores(tmp_path):
    """A session summary.json with layers+ipc enriches the report cell."""
    _make_lap(
        tmp_path,
        "lap1",
        {
            "bench": {
                "scenario": "bench",
                "summary": {"pass": 16, "fail": 0},
                "bench": {"actionsPerSec": 41.0},
            }
        },
    )
    scd = tmp_path / "lap1" / "bench"
    apm = scd / "apm" / "session_x" / "summary.json"
    apm.parent.mkdir(parents=True)
    apm.write_text(
        json.dumps(
            {
                "layers": [
                    {"layer": "scheduler", "score": 50.0},
                    {"layer": "cpu", "score": 15.0, "signals": {"ipc": 2.062}},
                ]
            }
        ),
        encoding="utf-8",
    )
    (scd / "apm.log").write_text(
        "finalized ...\n>> lag diagnosis: server met its tick deadline this window\n",
        encoding="utf-8",
    )
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "server met its tick deadline this window; ipc=2.062; scheduler=50; cpu=15" in md


def test_corrupt_run_meta_skips_scenario_not_whole_lap(tmp_path):
    """A truncated run-meta.json (lap killed mid-write) must skip that one
    scenario with a warning, not crash consolidation of every lap."""
    good = {
        "scenario": "join-fast",
        "summary": {"pass": 1, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.1",
    }
    _make_lap(tmp_path, "lap1", {"join-fast": good})
    bad_dir = tmp_path / "lap1" / "wander-2bot"
    bad_dir.mkdir()
    (bad_dir / "run-meta.json").write_text('{"scenario": "wander-2bot"', encoding="utf-8")
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    assert "skipping unreadable" in r.stderr
    payload = json.loads((out / "bench-stock.json").read_text(encoding="utf-8"))
    assert set(payload["laps"]["lap1"]["scenarios"]) == {"join-fast"}


def test_unreadable_stats_is_recorded_not_silently_substituted(tmp_path):
    """stats.json is the authoritative join outcome. A corrupt one must be
    flagged in the report and the JSON, not quietly replaced by run-meta's
    older summary numbers."""
    meta = {
        "scenario": "bench",
        "summary": {"pass": 16, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.2",
        "startUtc": "2026-08-22T10:00:00Z",
        "endUtc": "2026-08-22T10:01:00Z",
    }
    _make_lap(tmp_path, "lap1", {"bench": dict(meta, bench={"actionsPerSec": 41.0})})
    (tmp_path / "lap1" / "bench" / "stats.json").write_text('{"pass": 1', encoding="utf-8")
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    assert "unreadable" in r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "stats.json unreadable for: lap1/bench" in md
    payload = json.loads((out / "bench-stock.json").read_text(encoding="utf-8"))
    assert payload["laps"]["lap1"]["scenarios"]["bench"]["statsUnreadable"] is True


def test_wall_ends_before_it_starts_is_unmeasured_not_zero(tmp_path):
    """A run whose endUtc precedes its startUtc (clock step, mis-stamped run)
    has no wall. Clamping the negative span to 0 published '0.0 s' as a
    measurement and turned the repeatability delta into a 100% OVER blamed on
    host contention."""
    meta = {
        "scenario": "bench",
        "summary": {"pass": 16, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.2",
        "startUtc": "2026-08-22T10:01:00Z",
        "endUtc": "2026-08-22T10:00:00Z",
        "bench": {"actionsPerSec": 280.0},
    }
    good = dict(meta, startUtc="2026-08-22T10:00:00Z", endUtc="2026-08-22T10:01:00Z")
    _make_lap(tmp_path, "lap1", {"bench": good})
    _make_lap(tmp_path, "lap2", {"bench": dict(meta)})
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "n/a (missing wall)" in md
    payload = json.loads((out / "bench-stock.json").read_text(encoding="utf-8"))
    assert payload["laps"]["lap2"]["scenarios"]["bench"]["wallS"] is None


def test_zone_less_stamps_are_not_a_wall(tmp_path):
    """A stamp carrying no offset names a wall time, not an instant.

    Subtracting two of them yields a span in whatever zone the writer was in,
    so the wall this publishes is the real one only on a host that happens to
    sit at UTC: on Europe/Warsaw it is short by the offset, and an hour short
    on the far side of a DST transition. bench_stock.sh writes both stamps
    with `date -u`, so a zone-less pair is evidence from a writer that is not
    this harness, and the honest reading is n/a.
    """
    base = {
        "scenario": "bench",
        "summary": {"pass": 16, "fail": 0},
        "hostLoadStart": "1.0",
        "hostLoadEnd": "1.2",
        "bench": {"actionsPerSec": 280.0},
    }
    naive = dict(base, startUtc="2026-08-22T10:00:00", endUtc="2026-08-22T10:01:00")
    # A DST fall-back pair. zdump -v -c 2026,2027 Europe/Warsaw: 2026-10-25
    # 00:59:59 UT is 02:59:59 CEST and 01:00:00 UT is 02:00:00 CET, so local
    # 02:00-02:59 happens twice. A zone-less 02:30 -> 02:45 is 15 s on the
    # first pass and 75 s on the second: the same two stamps, an hour apart,
    # and nothing in the evidence says which run it was.
    dst = dict(base, startUtc="2026-10-25T02:30:00", endUtc="2026-10-25T02:45:00")
    aware = dict(base, startUtc="2026-08-22T10:00:00Z", endUtc="2026-08-22T10:01:00Z")
    mixed = dict(base, startUtc="2026-08-22T10:00:00", endUtc="2026-08-22T10:01:00Z")
    # One lap per shape; the scenario name is the evidence dir, so each lap
    # gets its own scenario key rather than overwriting one row.
    _make_lap(tmp_path, "lap1", {"bench": aware})
    _make_lap(tmp_path, "lap2", {"naive": naive})
    _make_lap(tmp_path, "lap3", {"dst": dst})
    _make_lap(tmp_path, "lap4", {"mixed": mixed})
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    payload = json.loads((out / "bench-stock.json").read_text(encoding="utf-8"))
    laps = payload["laps"]
    assert laps["lap1"]["scenarios"]["bench"]["wallS"] == 60.0
    for lap, scenario in (("lap2", "naive"), ("lap3", "dst"), ("lap4", "mixed")):
        assert laps[lap]["scenarios"][scenario]["wallS"] is None, (
            f"{scenario} stamps published a wall from stamps that carry no zone"
        )


def test_missing_join_counts_read_as_na_not_a_python_repr(tmp_path):
    """A run-meta with no summary and no stats.json has no join counts.

    Interpolating the coerced None straight into the table published
    "None/None" as the cohort's pass/fail cell, next to a wall, an APM verdict
    and a bench window that all read n/a when the capture had nothing to say.
    A reader counting parsed table cells reads "None" as evidence that the
    value was absent, not as an unreported measurement.
    """
    _make_lap(
        tmp_path,
        "lap1",
        {"bench": {"scenario": "bench", "hostLoadStart": "1.0", "hostLoadEnd": "1.2"}},
    )
    out = tmp_path / "out"
    r = _run(tmp_path, out)
    assert r.returncode == 0, r.stderr
    md = (out / "bench-stock.md").read_text(encoding="utf-8")
    assert "None" not in md, md
    assert "| lap1 | bench | n/a |" in md, md
