#!/usr/bin/env python3
"""
Gate 1: EchoNote Architecture & Monolith Ratchet
Enforces:
  1. Zero native bloat / ABI collision packages (no e_sqlite3/SQLite, no Microsoft.ML.OnnxRuntime).
  2. No new >800-line production files and no net line growth in baselined monoliths.
  3. No new >150-line methods and no net growth in baselined >150-line methods.
  4. No new direct File.*/Directory.*, JsonSerializer, or async void calls in UI layers outside baseline.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path

SKIP_DIRS = {
    "bin",
    "obj",
    ".git",
    ".vs",
    "packages",
    "artifacts",
    "node_modules",
    "_qa_visual",
    "_qa_module",
    ".scratch",
}
PROD_EXTS = {".cs", ".xaml", ".axaml", ".xml"}
UI_PREFIXES = ("src/Flora/", "src/Flora.Mac/", "src/Flora.Android/")
MONOLITH_THRESHOLD = 800
METHOD_THRESHOLD = 150

FORBIDDEN_PACKAGE_PATTERNS = [
    ("e_sqlite3 / SQLite native binding", re.compile(r"\b(e_sqlite3|SQLitePCLRaw|Microsoft\.Data\.Sqlite|sqlite-net)\b", re.IGNORECASE)),
    ("Microsoft.ML.OnnxRuntime", re.compile(r"\bMicrosoft\.ML\.OnnxRuntime(?:\.[A-Za-z0-9_]+)?\b", re.IGNORECASE)),
]

TYPE_RE = re.compile(
    r"^\s*(?:(?:public|private|protected|internal|static|sealed|abstract|partial|readonly|ref|unsafe|new|file)\s+)*"
    r"(class|struct|record(?:\s+class|\s+struct)?|interface|enum)\s+([A-Za-z_]\w*)"
)
METHOD_RE = re.compile(
    r"^\s*(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|async|partial|extern|unsafe|new|readonly)\s+)*"
    r"(?:[\w<>\[\],\?\.\(\)\s]+\s+)?([A-Za-z_]\w*)\s*(?:<[^>]+>)?\s*\("
)
CONTROL_KW = {
    "if", "for", "foreach", "while", "switch", "catch", "lock", "using", "fixed",
    "checked", "unchecked", "when", "return", "new", "throw", "sizeof", "typeof",
    "nameof", "default", "delegate", "else", "where", "try", "finally",
}

FILE_IO_RE = re.compile(
    r"\b(?:File|Directory)\.(?:Read|Write|Append|Delete|Move|Copy|Exists|GetFiles|GetDirectories|Enumerate|Open|Create)"
)
JSON_RE = re.compile(r"\bJsonSerializer\.(?:Serialize|Deserialize)\b|\bJsonDocument\.Parse\b")
ASYNC_VOID_RE = re.compile(r"\basync\s+void\b")


def tokenize_cs(text: str) -> list[tuple[int, str]]:
    """Strip C# comments and string/char/raw/interpolated literals while preserving line structure."""
    n = len(text)
    i = 0
    line = 1
    lines_out: dict[int, list[str]] = defaultdict(list)
    interp_stack: list[list] = []

    def emit(ch: str) -> None:
        lines_out[line].append(ch)

    while i < n:
        c = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        nxt2 = text[i + 2] if i + 2 < n else ""

        if c == "\n":
            line += 1
            i += 1
            continue
        if c == "/" and nxt == "/":
            while i < n and text[i] != "\n":
                i += 1
            continue
        if c == "/" and nxt == "*":
            i += 2
            while i < n - 1 and not (text[i] == "*" and text[i + 1] == "/"):
                if text[i] == "\n":
                    line += 1
                i += 1
            i += 2
            continue
        if c == "'":
            i += 1
            while i < n:
                if text[i] == "\\" and i + 1 < n:
                    i += 2
                    continue
                if text[i] == "'":
                    i += 1
                    break
                if text[i] == "\n":
                    line += 1
                i += 1
            emit("''")
            continue

        # Raw string literal (""" ... """)
        j = i
        while j < n and text[j] == "$":
            j += 1
        if j < n and text[j] == '"':
            q = j
            while q < n and text[q] == '"':
                q += 1
            quote_cnt = q - j
            if quote_cnt >= 3:
                i = q
                while i < n:
                    if text[i] == "\n":
                        line += 1
                        i += 1
                        continue
                    if text[i] == '"':
                        endq = i
                        while endq < n and text[endq] == '"':
                            endq += 1
                        if endq - i >= quote_cnt:
                            i = endq
                            break
                        i = endq
                        continue
                    i += 1
                emit('""')
                continue

        is_interp = False
        is_verbatim = False
        str_start = -1
        if c == "$" and nxt == "@" and nxt2 == '"':
            is_interp, is_verbatim, str_start = True, True, i + 3
        elif c == "@" and nxt == "$" and nxt2 == '"':
            is_interp, is_verbatim, str_start = True, True, i + 3
        elif c == "$" and nxt == '"':
            is_interp, is_verbatim, str_start = True, False, i + 2
        elif c == "@" and nxt == '"':
            is_interp, is_verbatim, str_start = False, True, i + 2
        elif c == '"':
            is_interp, is_verbatim, str_start = False, False, i + 1

        if str_start != -1:
            i = str_start
            emit('""')
            if not is_interp:
                while i < n:
                    ch = text[i]
                    if ch == "\n":
                        line += 1
                        i += 1
                        continue
                    if is_verbatim:
                        if ch == '"':
                            if i + 1 < n and text[i + 1] == '"':
                                i += 2
                                continue
                            i += 1
                            break
                        i += 1
                    else:
                        if ch == "\\" and i + 1 < n:
                            i += 2
                            continue
                        if ch == '"':
                            i += 1
                            break
                        i += 1
                continue
            else:
                while i < n:
                    ch = text[i]
                    if ch == "\n":
                        line += 1
                        i += 1
                        continue
                    if is_verbatim:
                        if ch == '"':
                            if i + 1 < n and text[i + 1] == '"':
                                i += 2
                                continue
                            i += 1
                            break
                    else:
                        if ch == "\\" and i + 1 < n:
                            i += 2
                            continue
                        if ch == '"':
                            i += 1
                            break
                    if ch == "{":
                        if i + 1 < n and text[i + 1] == "{":
                            i += 2
                            continue
                        interp_stack.append([is_verbatim, 0])
                        i += 1
                        break
                    if ch == "}" and i + 1 < n and text[i + 1] == "}":
                        i += 2
                        continue
                    i += 1
                continue

        if interp_stack:
            if c == "{":
                interp_stack[-1][1] += 1
                emit(c)
                i += 1
                continue
            if c == "}":
                if interp_stack[-1][1] > 0:
                    interp_stack[-1][1] -= 1
                    emit(c)
                    i += 1
                    continue
                is_verbatim_outer = interp_stack.pop()[0]
                i += 1
                while i < n:
                    ch = text[i]
                    if ch == "\n":
                        line += 1
                        i += 1
                        continue
                    if is_verbatim_outer:
                        if ch == '"':
                            if i + 1 < n and text[i + 1] == '"':
                                i += 2
                                continue
                            i += 1
                            break
                    else:
                        if ch == "\\" and i + 1 < n:
                            i += 2
                            continue
                        if ch == '"':
                            i += 1
                            break
                    if ch == "{":
                        if i + 1 < n and text[i + 1] == "{":
                            i += 2
                            continue
                        interp_stack.append([is_verbatim_outer, 0])
                        i += 1
                        break
                    if ch == "}" and i + 1 < n and text[i + 1] == "}":
                        i += 2
                        continue
                    i += 1
                continue

        emit(c)
        i += 1

    total_lines = text.count("\n") + 1
    return [(ln, "".join(lines_out.get(ln, []))) for ln in range(1, total_lines + 1)]


def strip_ctor_initializer(tail: str) -> str:
    """Strip `: base(...)` or `: this(...)` from constructor tail so lambdas inside args aren't mistaken for `=>` body."""
    s = tail.lstrip()
    if not s.startswith(":"):
        return tail
    m = re.match(r"^:\s*(?:base|this)\s*\(", s)
    if not m:
        return tail
    bal = 0
    for k in range(m.end() - 1, len(s)):
        if s[k] == "(":
            bal += 1
        elif s[k] == ")":
            bal -= 1
            if bal == 0:
                return s[k + 1 :]
    return ""


def analyze_methods(clean_lines: list[tuple[int, str]]) -> list[dict]:
    brace_depth = 0
    type_depths: list[int] = []
    pending_type: str | None = None
    methods: list[dict] = []
    active: dict | None = None
    pending_sig: tuple[str, int, int, int] | None = None

    for idx, clean in clean_lines:
        cs = clean.strip()
        opens = clean.count("{")
        closes = clean.count("}")

        if active is not None:
            brace_depth += opens - closes
            if active["mode"] == "block" and brace_depth <= active["depth"]:
                methods.append({"name": active["name"], "start": active["start"], "end": idx, "lines": idx - active["start"] + 1})
                active = None
            elif active["mode"] == "expr" and brace_depth <= active["depth"] and cs.endswith(";"):
                methods.append({"name": active["name"], "start": active["start"], "end": idx, "lines": idx - active["start"] + 1})
                active = None
            while type_depths and brace_depth < type_depths[-1]:
                type_depths.pop()
            continue

        if pending_type is not None:
            if opens > 0:
                if opens > closes:
                    type_depths.append(brace_depth + 1)
                pending_type = None
                brace_depth += opens - closes
                while type_depths and brace_depth < type_depths[-1]:
                    type_depths.pop()
                continue
            if cs.endswith(";"):
                pending_type = None

        if pending_sig is not None:
            mname, mstart, pbal, sdepth = pending_sig
            tail = clean
            if pbal > 0:
                for k, ch in enumerate(clean):
                    if ch == "(":
                        pbal += 1
                    elif ch == ")":
                        pbal -= 1
                        if pbal == 0:
                            tail = clean[k + 1 :]
                            break
            if pbal <= 0:
                tail_s = strip_ctor_initializer(tail).strip()
                if "=>" in tail_s:
                    new_depth = brace_depth + opens - closes
                    if new_depth <= sdepth and tail_s.endswith(";"):
                        methods.append({"name": mname, "start": mstart, "end": idx, "lines": idx - mstart + 1})
                    else:
                        active = {"name": mname, "start": mstart, "depth": sdepth, "mode": "expr"}
                    pending_sig = None
                elif "{" in tail_s:
                    new_depth = brace_depth + opens - closes
                    if new_depth <= sdepth:
                        methods.append({"name": mname, "start": mstart, "end": idx, "lines": idx - mstart + 1})
                    else:
                        active = {"name": mname, "start": mstart, "depth": sdepth, "mode": "block"}
                    pending_sig = None
                elif tail_s.endswith(";"):
                    pending_sig = None
                else:
                    pending_sig = (mname, mstart, 0, sdepth)
            else:
                pending_sig = (mname, mstart, pbal, sdepth)
            brace_depth += opens - closes
            while type_depths and brace_depth < type_depths[-1]:
                type_depths.pop()
            continue

        mt = TYPE_RE.match(cs)
        if mt:
            if opens > 0:
                if opens > closes:
                    type_depths.append(brace_depth + 1)
            elif not cs.endswith(";"):
                pending_type = mt.group(2)
            brace_depth += opens - closes
            while type_depths and brace_depth < type_depths[-1]:
                type_depths.pop()
            continue

        in_type_member = len(type_depths) > 0 and brace_depth == type_depths[-1]
        if in_type_member and cs and not cs.startswith("[") and not cs.startswith("using "):
            if "(" in cs and "=" not in cs.split("(", 1)[0]:
                mm = METHOD_RE.match(cs)
                if mm and mm.group(1) not in CONTROL_KW:
                    mname = mm.group(1)
                    first_p = clean.find("(")
                    pbal = 0
                    after_sig = ""
                    for k in range(first_p, len(clean)):
                        if clean[k] == "(":
                            pbal += 1
                        elif clean[k] == ")":
                            pbal -= 1
                            if pbal == 0:
                                after_sig = clean[k + 1 :]
                                break
                    sdepth = brace_depth
                    new_depth = brace_depth + opens - closes
                    if pbal > 0:
                        pending_sig = (mname, idx, pbal, sdepth)
                    else:
                        as_s = strip_ctor_initializer(after_sig).strip()
                        if "=>" in as_s:
                            if new_depth <= sdepth and as_s.endswith(";"):
                                methods.append({"name": mname, "start": idx, "end": idx, "lines": 1})
                            else:
                                active = {"name": mname, "start": idx, "depth": sdepth, "mode": "expr"}
                        elif "{" in as_s:
                            if new_depth <= sdepth:
                                methods.append({"name": mname, "start": idx, "end": idx, "lines": 1})
                            else:
                                active = {"name": mname, "start": idx, "depth": sdepth, "mode": "block"}
                        elif as_s.endswith(";"):
                            pass
                        else:
                            pending_sig = (mname, idx, 0, sdepth)
                    brace_depth = new_depth
                    while type_depths and brace_depth < type_depths[-1]:
                        type_depths.pop()
                    continue

        brace_depth += opens - closes
        while type_depths and brace_depth < type_depths[-1]:
            type_depths.pop()

    return methods


def iter_files(root: Path, exts: set[str]):
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = sorted(d for d in dirnames if d not in SKIP_DIRS)
        for fn in sorted(filenames):
            p = Path(dirpath) / fn
            if p.suffix.lower() in exts:
                yield p


def collect_metrics(repo: Path) -> dict:
    monoliths: dict[str, int] = {}
    methods_gt_150: dict[str, dict[str, int]] = {}
    ui_file_io: dict[str, int] = {}
    ui_json: dict[str, int] = {}
    ui_async_void: dict[str, int] = {}
    package_violations: list[str] = []

    # 1. Check project/props files across the entire repo for forbidden native dependencies
    for p in iter_files(repo, {".csproj", ".props", ".targets", ".config"}):
        if p.suffix.lower() == ".config" and p.name.lower() != "packages.config":
            continue
        rel = p.relative_to(repo).as_posix()
        txt = p.read_text(encoding="utf-8-sig", errors="replace")
        for label, rx in FORBIDDEN_PACKAGE_PATTERNS:
            for m in rx.finditer(txt):
                package_violations.append(f"{rel}: forbidden dependency '{m.group(0)}' ({label})")

    # 2. Scan production source files under src/
    src_dir = repo / "src"
    for p in iter_files(src_dir, PROD_EXTS):
        rel = p.relative_to(repo).as_posix()
        text = p.read_text(encoding="utf-8-sig", errors="replace")
        line_count = len(text.splitlines())
        if line_count > MONOLITH_THRESHOLD:
            monoliths[rel] = line_count

        if p.suffix.lower() != ".cs":
            continue

        clean_lines = tokenize_cs(text)
        methods = analyze_methods(clean_lines)
        big = [m for m in methods if m["lines"] > METHOD_THRESHOLD]
        if big:
            name_counts: Counter[str] = Counter()
            entry: dict[str, int] = {}
            for m in sorted(big, key=lambda x: x["start"]):
                name = m["name"]
                name_counts[name] += 1
                key = name if name_counts[name] == 1 else f"{name}#{name_counts[name]}"
                entry[key] = m["lines"]
            methods_gt_150[rel] = entry

        if rel.startswith(UI_PREFIXES):
            fio = jsn = av = 0
            for _, clean in clean_lines:
                if FILE_IO_RE.search(clean):
                    fio += 1
                if JSON_RE.search(clean):
                    jsn += 1
                if ASYNC_VOID_RE.search(clean):
                    av += 1
            if fio:
                ui_file_io[rel] = fio
            if jsn:
                ui_json[rel] = jsn
            if av:
                ui_async_void[rel] = av

    return {
        "thresholds": {
            "monolith_lines": MONOLITH_THRESHOLD,
            "method_lines": METHOD_THRESHOLD,
        },
        "monoliths_gt_800": dict(sorted(monoliths.items())),
        "methods_gt_150": dict(sorted(methods_gt_150.items())),
        "ui_file_io": dict(sorted(ui_file_io.items())),
        "ui_json": dict(sorted(ui_json.items())),
        "ui_async_void": dict(sorted(ui_async_void.items())),
        "package_violations": package_violations,
    }


def check_ratchet(repo: Path, baseline_path: Path) -> int:
    if not baseline_path.exists():
        print(f"ERROR: Baseline file not found: {baseline_path}", file=sys.stderr)
        return 1

    baseline = json.loads(baseline_path.read_text(encoding="utf-8"))
    current = collect_metrics(repo)
    failures: list[str] = []

    # 1. Forbidden native dependencies
    for v in current["package_violations"]:
        failures.append(f"[NATIVE-BLOAT] {v}")

    # 1b. Single version source in Directory.Build.props
    props_path = repo / "Directory.Build.props"
    if not props_path.exists():
        failures.append("[VERSION-SOURCE] Missing Directory.Build.props")
    else:
        props_txt = props_path.read_text(encoding="utf-8-sig")
        for prop in ("Version", "ApplicationDisplayVersion", "ApplicationVersion"):
            if not re.search(rf"<{prop}\b[^>]*>[^<]+</{prop}>", props_txt):
                failures.append(f"[VERSION-SOURCE] Directory.Build.props missing <{prop}>")
        for csproj_rel in ("src/Flora/Flora.csproj", "src/Flora.Mac/Flora.Mac.csproj", "src/Flora.Android/Flora.Android.csproj"):
            cp = repo / csproj_rel
            if cp.exists():
                ctxt = cp.read_text(encoding="utf-8-sig")
                for prop in ("Version", "ApplicationDisplayVersion", "ApplicationVersion"):
                    if re.search(rf"<{prop}\b[^>]*>[^<]+</{prop}>", ctxt):
                        failures.append(f"[VERSION-SOURCE] {csproj_rel} must inherit <{prop}> from Directory.Build.props")

    # 2. Monoliths > 800L
    base_mono = baseline.get("monoliths_gt_800", {})
    for rel, lines in current["monoliths_gt_800"].items():
        if rel not in base_mono:
            failures.append(f"[NEW-MONOLITH] {rel}: {lines}L (>{MONOLITH_THRESHOLD}L, not in baseline)")
        elif lines > base_mono[rel]:
            failures.append(f"[MONOLITH-GREW] {rel}: {lines}L > baseline {base_mono[rel]}L (+{lines - base_mono[rel]}L)")

    # 3. Methods > 150L
    base_methods = baseline.get("methods_gt_150", {})
    for rel, meths in current["methods_gt_150"].items():
        base_file_meths = base_methods.get(rel, {})
        for mkey, mlines in meths.items():
            if mkey not in base_file_meths:
                failures.append(f"[NEW-LONG-METHOD] {rel}::{mkey} = {mlines}L (>{METHOD_THRESHOLD}L)")
            elif mlines > base_file_meths[mkey]:
                failures.append(f"[LONG-METHOD-GREW] {rel}::{mkey} = {mlines}L > baseline {base_file_meths[mkey]}L (+{mlines - base_file_meths[mkey]}L)")

    # 4. UI layer boundary ratchets
    for metric_key, tag in [
        ("ui_file_io", "UI-FILE-IO"),
        ("ui_json", "UI-JSON"),
        ("ui_async_void", "UI-ASYNC-VOID"),
    ]:
        base_map = baseline.get(metric_key, {})
        for rel, cnt in current[metric_key].items():
            allowed = base_map.get(rel, 0)
            if cnt > allowed:
                failures.append(f"[{tag}] {rel}: {cnt} > baseline {allowed} (+{cnt - allowed})")

    print(
        f"Arch Ratchet Summary: monoliths={len(current['monoliths_gt_800'])}, "
        f"files_with_>150L_methods={len(current['methods_gt_150'])}, "
        f"ui_file_io={sum(current['ui_file_io'].values())}, "
        f"ui_json={sum(current['ui_json'].values())}, "
        f"ui_async_void={sum(current['ui_async_void'].values())}, "
        f"package_violations={len(current['package_violations'])}"
    )

    if failures:
        print(f"\nFAILED ({len(failures)} ratchet violation(s)):", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1

    print("PASS: No architectural ratchet regressions detected.")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="EchoNote Architecture Ratchet CI Gate")
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[2], help="Repo root path")
    parser.add_argument("--baseline", type=Path, default=Path(__file__).resolve().parent / "arch-baseline.json", help="Baseline JSON path")
    parser.add_argument("--update-baseline", action="store_true", help="Rewrite arch-baseline.json from current repo state")
    args = parser.parse_args()

    repo = args.repo.resolve()
    if args.update_baseline:
        metrics = collect_metrics(repo)
        if metrics["package_violations"]:
            print("ERROR: Cannot update baseline with forbidden package violations:", file=sys.stderr)
            for v in metrics["package_violations"]:
                print(f"  - {v}", file=sys.stderr)
            return 1
        out_data = {k: v for k, v in metrics.items() if k != "package_violations"}
        args.baseline.write_text(json.dumps(out_data, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"Updated baseline at {args.baseline}")
        return 0

    return check_ratchet(repo, args.baseline)


if __name__ == "__main__":
    raise SystemExit(main())
