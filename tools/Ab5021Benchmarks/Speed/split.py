"""Slice 11 diagnosis: non-durable inserts per variant of the library, and the split of their time. Hosted CI only.

usage: split.py --programs DIR --out DIR --plan plan.json [--memory]

plan: {"rounds": 5, "cells": [["insert_1_collection", 1], ...], "variants": {"name": {"program": "after", "diag": "nohint", "syncs": 2, "durable": false}}}
"""
import argparse
import json
import os
from pathlib import Path
import statistics
import subprocess
import time


def median(values):
    return statistics.median(values) if values else 0


def number(value):
    return f"{value:,.0f}" if abs(value) >= 100 else f"{value:.1f}" if abs(value) >= 10 else f"{value:.2f}"


def report(out, plan, rows, failures, disks):
    lines = [f"## Split: {os.environ.get('SPLIT_NAME', '')}", "", f"Commits: before {os.environ.get('SPEED_SHA_BEFORE')}, after {os.environ.get('SPEED_SHA_AFTER')}",
             f"8 KB append and flush, start and end, median us: {disks}", ""]
    lines += [f"- {text}" for text in failures]
    base = plan["base"]
    for workload, callers in plan["cells"]:
        cell = rows.get((workload, callers), {})
        lines += ["", f"### {workload}, {callers} callers", "",
                  f"| variant | inserts/s | spread | vs {base} (rounds paired) | median us | p99 us | processors | contentions per insert | disk MB/s | last checkpoint ms |",
                  "|---|--:|--:|--:|--:|--:|--:|--:|--:|--:|"]
        for name in plan["variants"]:
            runs = cell.get(name, {})
            if not runs:
                continue
            t = [r["throughput"] for r in runs.values()]
            rates = [r["opsPerSecond"] for r in t]
            pairs = [runs[i]["throughput"]["opsPerSecond"] / cell[base][i]["throughput"]["opsPerSecond"] for i in runs if i in cell.get(base, {})]
            quotient = f"{median(pairs):.2f} [{min(pairs):.2f}-{max(pairs):.2f}]" if pairs else "-"
            lines.append(f"| {name} | {number(median(rates))} | {number(min(rates))}-{number(max(rates))} | {quotient} | {number(median([r['medianUs'] for r in t]))} | "
                         f"{number(median([r['p99Us'] for r in t]))} | {median([r['cpuSeconds'] / r['seconds'] for r in t]):.2f} | "
                         f"{median([r['lockContentions'] / max(1, r['succeeded']) for r in t]):.2f} | "
                         f"{number(median([r['diskMegabytes'] / r['throughput']['seconds'] for r in runs.values()]))} | {number(median([r['lastCheckpointMs'] for r in runs.values()]))} |")
        timed = [name for name in plan["variants"] if any(any(v[1] for v in r["parts"].values()) for r in cell.get(name, {}).values())]
        if timed:
            parts = list(next(iter(cell[timed[0]].values()))["parts"])
            lines += ["", "Microseconds per insert, summed over all callers (calls per insert). Wall time per insert = callers / rate.", "",
                      "| part | " + " | ".join(timed) + " |", "|---|" + "--:|" * len(timed)]
            wall = " | ".join(number(median([1e6 * callers / r["throughput"]["opsPerSecond"] for r in cell[n].values()])) for n in timed)
            lines.append(f"| (wall) | {wall} |")
            for part in parts:
                values = []
                for name in timed:
                    runs = cell[name].values()
                    per = lambda index: median([r["parts"][part][index] / max(1, r["throughput"]["succeeded"]) for r in runs])
                    values.append(f"{per(0):.2f} ({per(1):.3g})")
                lines.append(f"| {part} | " + " | ".join(values) + " |")
    (out / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")


def main():
    if os.environ.get("GITHUB_ACTIONS") != "true":
        raise RuntimeError("Measurements are restricted to GitHub Actions; do not run locally")
    parser = argparse.ArgumentParser()
    parser.add_argument("--programs", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--plan", required=True, type=Path)
    parser.add_argument("--memory", action="store_true")
    args = parser.parse_args()
    plan = json.loads(args.plan.read_text(encoding="utf-8"))
    raw = args.out / "raw"
    raw.mkdir(parents=True)
    environment = dict(os.environ, DOTNET_TieredCompilation="0", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if args.memory:
        memory = Path("/dev/shm/litedb-speed")
        memory.mkdir()
        environment["TMPDIR"] = str(memory)
    started = time.monotonic()
    rows, failures, disks = {}, [], []

    def child(name, variant, arguments):
        program = "SpeedV5.dll" if variant["program"] == "v5" else "SpeedV6.dll"
        child_environment = dict(environment, LITEDB_DIAG=variant.get("diag", ""))
        if "syncs" in variant:
            child_environment["SPEED_SYNCS"] = str(variant["syncs"])
        path = raw / f"{name}.json"
        done = subprocess.run(["dotnet", str(args.programs / variant["program"] / program), *arguments, "--out", str(path)],
                              env=child_environment, capture_output=True, text=True, timeout=300)
        if done.returncode:
            print(name, done.stdout, done.stderr, flush=True)
            failures.append(f"{name}: exit code {done.returncode}")
            return None
        return json.loads(path.read_text(encoding="utf-8"))

    def disk():
        result = child(f"disk{len(disks)}", dict(program="after"), ["--disk"])
        disks.append(result and round(result["medianUs"]))

    disk()
    names = list(plan["variants"])
    for number_ in range(plan["rounds"]):
        cells = plan["cells"] if number_ % 2 == 0 else plan["cells"][::-1]
        shift = number_ * 3 % len(names)
        for workload, callers in cells:
            for name in names[shift:] + names[:shift]:
                if time.monotonic() - started > 50 * 60:
                    failures.append(f"round {number_ + 1} {workload} {callers} {name}: skipped, time budget")
                    continue
                variant = plan["variants"][name]
                result = child(f"r{number_ + 1}-{name}-{workload}-{callers}", variant,
                               ["--workload", workload, "--callers", str(callers), "--style", "threads"] + (["--durable"] if variant.get("durable") else []))
                if result:
                    inner = result["result"]
                    for text in inner["throughput"]["violations"] + list(inner["throughput"]["failures"]):
                        failures.append(f"round {number_ + 1} {workload} {callers} {name}: {text}")
                    rows.setdefault((workload, callers), {}).setdefault(name, {})[number_] = inner
        report(args.out, plan, rows, failures, disks)
    disk()
    report(args.out, plan, rows, failures, disks)


if __name__ == "__main__":
    main()
