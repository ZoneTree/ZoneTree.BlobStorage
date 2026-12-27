#!/usr/bin/env python3
"""Rebuild the README throughput chart from the checked-in Linux measurements."""

import csv
from pathlib import Path
from statistics import median

DOCS = Path(__file__).resolve().parents[1] / "docs"
WHITE, MUTED = "#f5f7ff", "#b9c9e6"
UPLOAD, DOWNLOAD = "#b29aff", "#50dcff"


def rates(suite, sizes, suffix, metric):
    with (DOCS / "benchmarks" / f"{suite}-linux-x64.csv").open() as source:
        rows = list(csv.DictReader(source))
    for size in sizes:
        for operation, color in (("upload", UPLOAD), ("download", DOWNLOAD)):
            values = [float(row[metric]) for row in rows
                      if row["operation"] == operation + suffix and int(row["bytes"]) == size]
            yield color, median(values)


def overview():
    svg = ['<svg xmlns="http://www.w3.org/2000/svg" width="1060" height="366" viewBox="0 0 1060 366" '
           'role="img" aria-labelledby="title description" font-family="Inter, Arial, sans-serif">',
           '<title id="title">Blob transfers over loopback TCP</title>',
           '<desc id="description">Median throughput for batched small blobs and individual large blobs. '
           'Each panel has its own scale. Downloads use warm caches. The final WAL sync is timed separately.</desc>',
           '<defs><linearGradient id="bg" x2="1" y2="1"><stop stop-color="#142448"/>'
           '<stop offset="1" stop-color="#090e28"/></linearGradient></defs>',
           '<rect width="1060" height="366" rx="20" fill="url(#bg)"/>']

    def label(x, y, value, size, color=WHITE, weight=600, anchor="start"):
        svg.append(f'<text x="{x}" y="{y}" fill="{color}" font-weight="{weight}" '
                   f'font-size="{size}" text-anchor="{anchor}">{value}</text>')

    label(36, 49, "Blob transfers over loopback TCP", 29, weight=700)
    label(36, 80, "Native AOT   ·   16 workers   ·   One connection   ·   Median of three rounds", 18, MUTED, 400)
    for x, name, color in ((763, "Upload", UPLOAD), (889, "Download", DOWNLOAD)):
        svg.append(f'<circle cx="{x}" cy="42" r="6" fill="{color}"/>')
        label(x + 15, 49, name, 18)
    svg.append('<path d="M36 105H1024 M530 132V330" stroke="#354669"/>')
    panels = [
        (36, "Batch calls", "blobs/s", ("1 KiB", "4 KiB"),
         rates("inline", [1024, 4096], "-many", "ops_per_sec")),
        (564, "Individual calls", "MiB/s", ("1 MiB", "4 MiB"),
         rates("native-aot", [1024**2, 4 * 1024**2], "", "mib_per_sec")),
    ]
    for x, title, unit, sizes, series in panels:
        label(x, 149, title, 23, weight=700)
        label(x + 460, 149, unit, 19, MUTED, anchor="end")
        data = list(series)
        peak = max(value for _, value in data)
        for i, size in enumerate(sizes):
            label(x, 209 + i * 87, size, 19)
        for i, (color, value) in enumerate(data):
            y = 181 + (i // 2) * 87 + (i % 2) * 30
            for width, fill in ((264, "#253658"), (264 * value / peak, color)):
                svg.append(f'<rect x="{x + 76}" y="{y}" width="{width:.2f}" height="15" rx="5" fill="{fill}"/>')
            label(x + 460, y + 14, f"{value:,.0f}", 19, color, 700, "end")
    return "\n".join(svg + ["</svg>", ""])


if __name__ == "__main__":
    (DOCS / "images" / "readme-overview.svg").write_text(overview(), encoding="utf-8")
