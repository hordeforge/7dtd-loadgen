#!/usr/bin/env python3
"""Render the line-coverage badge SVG from a Cobertura XML report."""

from __future__ import annotations

import sys
import xml.etree.ElementTree as ET
from pathlib import Path


def colour(pct: int) -> str:
    if pct >= 90:
        return "#4c1"
    if pct >= 75:
        return "#97ca00"
    if pct >= 60:
        return "#dfb317"
    if pct >= 40:
        return "#fe7d37"
    return "#e05d44"


def badge(pct: int, fill: str) -> str:
    lw, vw = 64, 36
    return f"""<svg xmlns="http://www.w3.org/2000/svg" width="{lw + vw}" height="20" role="img" \
aria-label="coverage: {pct}%">
<title>coverage: {pct}%</title>
<linearGradient id="s" x2="0" y2="100%"><stop offset="0" stop-color="#bbb" \
stop-opacity=".1"/><stop offset="1" stop-opacity=".1"/></linearGradient>
<clipPath id="r"><rect width="{lw + vw}" height="20" rx="3" fill="#fff"/></clipPath>
<g clip-path="url(#r)"><rect width="{lw}" height="20" fill="#555"/>\
<rect x="{lw}" width="{vw}" height="20" fill="{fill}"/>\
<rect width="{lw + vw}" height="20" fill="url(#s)"/></g>
<g fill="#fff" text-anchor="middle" font-family="Verdana,Geneva,DejaVu Sans,sans-serif" \
font-size="11"><text x="{lw / 2}" y="14">coverage</text>\
<text x="{lw + vw / 2}" y="14">{pct}%</text></g>
</svg>
"""


def main(argv: list[str]) -> int:
    if any(a in ("-h", "--help") for a in argv[1:]):
        print(f"{__doc__}\n\nusage: {argv[0]} COBERTURA_XML OUTPUT.svg")
        return 0
    if len(argv) != 3:
        print(f"usage: {argv[0]} COBERTURA_XML OUTPUT.svg", file=sys.stderr)
        return 2
    try:
        root = ET.parse(argv[1]).getroot()
    except (OSError, ET.ParseError) as e:
        # A skipped or truncated coverage step must name the file and cause,
        # not die with a traceback inside the badge job.
        print(f"ERROR: cannot read cobertura XML {argv[1]}: {e}", file=sys.stderr)
        return 2
    # A missing line-rate means the coverage step produced nothing, which is
    # not 0% coverage: defaulting to "0" would publish a green badge for a run
    # that measured nothing.
    rate = root.get("line-rate")
    if rate is None:
        print(f"ERROR: {argv[1]} has no line-rate attribute", file=sys.stderr)
        return 2
    try:
        pct = round(float(rate) * 100)
    except ValueError:
        print(f"ERROR: {argv[1]} has no usable line-rate ({rate!r})", file=sys.stderr)
        return 2
    # Explicit UTF-8: a C-locale runner must not get a platform-default codec.
    Path(argv[2]).write_text(badge(pct, colour(pct)), encoding="utf-8", newline="\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
