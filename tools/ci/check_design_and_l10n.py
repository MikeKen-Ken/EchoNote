#!/usr/bin/env python3
"""
Gate 3: EchoNote Design Token, WCAG 2.1 AA, Icon/Hardcoded-Color & 5-Locale Localization Gate.
- Always enforces 5-locale .resx & Android strings.xml parity + placeholders + Android layout binding.
- Automatically enforces tokens.json parity, WCAG 2.1 AA, and 0 hardcoded color escapes once
  src/Flora.Core/Design/tokens.json lands (W2-M1), or immediately with --strict.
- Automatically enforces 0 raw Emoji and 1.5px icon stroke normalization once
  src/Flora/FloraIcons.cs lands (W2-M2), or immediately with --strict.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Tuple

SKIP_DIRS = {"bin", "obj", ".git", ".vs", "packages", "artifacts", "node_modules", "_qa_visual", "_qa_module"}

THEME_SOURCE_FILES = {
    "src/Flora/Theme.cs",
    "src/Flora/App.xaml",
    "src/Flora.Mac/Palette.cs",
    "src/Flora.Mac/App.axaml",
    "src/Flora.Android/Resources/values/colors.xml",
    "src/Flora.Android/Resources/values-night/colors.xml",
    "src/Flora.Android/Resources/values/styles.xml",
    "src/Flora.Android/Resources/values-night/styles.xml",
}

EMOJI_SET = {"🎙", "🔇", "⏸", "▶", "⏹", "🔴", "🟢", "⚠", "✨", "🔍", "📌", "📎", "📋", "📝", "🔊"}

RESX_FILES = [
    "Strings.resx",
    "Strings.en.resx",
    "Strings.zh-TW.resx",
    "Strings.ja.resx",
    "Strings.ko.resx",
]

ANDROID_STRING_DIRS = [
    "values",
    "values-en",
    "values-zh-rTW",
    "values-ja",
    "values-ko",
]


@dataclass(frozen=True)
class RGBA:
    r: int
    g: int
    b: int
    a: int = 255

    def hex_rgb(self) -> str:
        return f"#{self.r:02X}{self.g:02X}{self.b:02X}"

    def hex_argb(self) -> str:
        return self.hex_rgb() if self.a == 255 else f"#{self.a:02X}{self.r:02X}{self.g:02X}{self.b:02X}"


def parse_hex(h: str) -> RGBA:
    s = h.strip().lstrip("#")
    if len(s) == 6:
        return RGBA(int(s[0:2], 16), int(s[2:4], 16), int(s[4:6], 16), 255)
    if len(s) == 8:
        return RGBA(int(s[2:4], 16), int(s[4:6], 16), int(s[6:8], 16), int(s[0:2], 16))
    raise ValueError(f"Unsupported hex color: {h}")


def composite_over(fg: RGBA, bg: RGBA, extra_opacity: float = 1.0) -> RGBA:
    alpha = (fg.a / 255.0) * extra_opacity
    r = round(fg.r * alpha + bg.r * (1.0 - alpha))
    g = round(fg.g * alpha + bg.g * (1.0 - alpha))
    b = round(fg.b * alpha + bg.b * (1.0 - alpha))
    return RGBA(r, g, b, 255)


def rel_luminance(c: RGBA) -> float:
    def lin(v: int) -> float:
        s = v / 255.0
        return s / 12.92 if s <= 0.03928 else ((s + 0.055) / 1.055) ** 2.4

    return 0.2126 * lin(c.r) + 0.7152 * lin(c.g) + 0.0722 * lin(c.b)


def contrast_ratio(c1: RGBA, c2: RGBA) -> float:
    l1, l2 = rel_luminance(c1), rel_luminance(c2)
    hi, lo = (l1, l2) if l1 >= l2 else (l2, l1)
    return (hi + 0.05) / (lo + 0.05)


# ---------------------------------------------------------------------------
# 1. Localization Checks
# ---------------------------------------------------------------------------
def extract_csharp_placeholders(text: str) -> list[str]:
    return sorted(set(re.findall(r"(?<!\{)\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}(?!\})", text)))


def extract_android_placeholders(text: str) -> list[str]:
    c_fmt = re.findall(r"%(?:\d+\$)?[-+# 0,(]*\d*(?:\.\d+)?[sdifuxXeEgGc]", text)
    brace_fmt = re.findall(r"(?<!\{)\{(\d+)(?:,[^}:]+)?(?::[^}]+)?\}(?!\})", text)
    return sorted(c_fmt) + sorted(brace_fmt)


def check_localization(repo: Path, failures: list[str]) -> None:
    # A. 5-locale .resx parity & placeholders
    loc_dir = repo / "src/Flora.Core/Localization"
    base_map: Dict[str, str] = {}
    for fn in RESX_FILES:
        p = loc_dir / fn
        if not p.exists():
            failures.append(f"[L10N-RESX] Missing file: {p.relative_to(repo).as_posix()}")
            continue
        tree = ET.parse(p)
        seen: set[str] = set()
        cur: Dict[str, str] = {}
        for el in tree.getroot().findall("data"):
            name = el.attrib.get("name", "")
            if not name:
                continue
            if name in seen:
                failures.append(f"[L10N-RESX] Duplicate key '{name}' in {fn}")
            seen.add(name)
            val = el.findtext("value") or ""
            if not val.strip():
                failures.append(f"[L10N-RESX] Blank value for '{name}' in {fn}")
            cur[name] = val

        if fn == RESX_FILES[0]:
            base_map = cur
        else:
            missing = sorted(set(base_map) - set(cur))
            extra = sorted(set(cur) - set(base_map))
            if missing:
                failures.append(f"[L10N-RESX] {fn} missing {len(missing)} key(s): {missing[:5]}")
            if extra:
                failures.append(f"[L10N-RESX] {fn} has {len(extra)} extra key(s): {extra[:5]}")
            for k in set(base_map) & set(cur):
                bp = extract_csharp_placeholders(base_map[k])
                cp = extract_csharp_placeholders(cur[k])
                if bp != cp:
                    failures.append(f"[L10N-RESX] Placeholder mismatch in {fn} key '{k}': base={bp} vs {cp}")

    # B. 5-locale Android strings.xml parity & placeholders
    res_dir = repo / "src/Flora.Android/Resources"
    and_base: Dict[str, str] = {}
    for dname in ANDROID_STRING_DIRS:
        p = res_dir / dname / "strings.xml"
        if not p.exists():
            failures.append(f"[L10N-ANDROID] Missing file: {p.relative_to(repo).as_posix()}")
            continue
        tree = ET.parse(p)
        seen = set()
        cur = {}
        for el in tree.getroot().findall("string"):
            name = el.attrib.get("name", "")
            if not name:
                continue
            if name in seen:
                failures.append(f"[L10N-ANDROID] Duplicate key '{name}' in {dname}/strings.xml")
            seen.add(name)
            val = "".join(el.itertext())
            if not val.strip():
                failures.append(f"[L10N-ANDROID] Blank value for '{name}' in {dname}/strings.xml")
            cur[name] = val

        if dname == ANDROID_STRING_DIRS[0]:
            and_base = cur
        else:
            missing = sorted(set(and_base) - set(cur))
            extra = sorted(set(cur) - set(and_base))
            if missing:
                failures.append(f"[L10N-ANDROID] {dname}/strings.xml missing {len(missing)} key(s): {missing[:5]}")
            if extra:
                failures.append(f"[L10N-ANDROID] {dname}/strings.xml has {len(extra)} extra key(s): {extra[:5]}")
            for k in set(and_base) & set(cur):
                bp = extract_android_placeholders(and_base[k])
                cp = extract_android_placeholders(cur[k])
                if bp != cp:
                    failures.append(f"[L10N-ANDROID] Placeholder mismatch in {dname}/strings.xml key '{k}': base={bp} vs {cp}")

    # C. Android OS surface XMLs (widgets / shortcuts) must use @string/...
    os_xmls = list((res_dir / "layout").glob("widget_*.xml")) + list((res_dir / "xml").glob("shortcuts.xml"))
    for p in sorted(os_xmls):
        rel = p.relative_to(repo).as_posix()
        txt = p.read_text(encoding="utf-8-sig")
        for idx, ln in enumerate(txt.splitlines(), 1):
            for m in re.finditer(r'android:(text|hint|contentDescription|shortcutShortLabel|shortcutLongLabel)="([^"]*)"', ln):
                val = m.group(2)
                if val and not val.startswith("@string/") and not val.startswith("@null"):
                    failures.append(f"[L10N-ANDROID-XML] {rel}:{idx}: hardcoded {m.group(1)}=\"{val}\" (must use @string/...)")

    # D. Android layout XMLs: any element with hardcoded UI text must either use @string/... or bind Resource.Id.<id> in C#
    android_cs = "\n".join(
        p.read_text(encoding="utf-8-sig", errors="replace")
        for p in (repo / "src/Flora.Android").rglob("*.cs")
        if not any(x in SKIP_DIRS for x in p.parts)
    )
    bound_ids = set(re.findall(r"Resource\.Id\.([A-Za-z0-9_]+)", android_cs))
    for p in sorted((res_dir / "layout").glob("*.xml")):
        rel = p.relative_to(repo).as_posix()
        lines = p.read_text(encoding="utf-8-sig").splitlines()
        cur_id: Optional[str] = None
        for idx, ln in enumerate(lines, 1):
            idm = re.search(r'android:id="@\+id/([^"]+)"', ln)
            if idm:
                cur_id = idm.group(1)
            for m in re.finditer(r'android:(text|hint|contentDescription)="([^"]*)"', ln):
                val = m.group(2)
                if not val or val.startswith("@string/") or val.startswith("@null") or val.startswith("?"):
                    continue
                # Ignore pure symbols / numeric placeholders like 00:00, 1x, -10s, 100%
                if not re.search(r"[\u4e00-\u9fffA-Za-z]{2,}", val):
                    continue
                if not cur_id or cur_id not in bound_ids:
                    failures.append(f"[L10N-ANDROID-UNBOUND] {rel}:{idx}: hardcoded {m.group(1)}=\"{val}\" without C# Resource.Id binding or @string/...")
            if "/>" in ln or "</" in ln:
                cur_id = None


# ---------------------------------------------------------------------------
# 2. Design Tokens, WCAG AA & Platform Parity Checks
# ---------------------------------------------------------------------------
def load_tokens_json(path: Path) -> Tuple[Dict[str, str], Dict[str, str], List[str], List[str]]:
    data = json.loads(path.read_text(encoding="utf-8-sig"))

    # Support either { "Light": {...}, "Dark": {...}, "Speakers": ... } or { "themes": { "Light": ..., "Dark": ... } }
    themes = data.get("themes", data)
    light_raw = themes.get("Light") or themes.get("light") or data.get("Light") or data.get("light") or {}
    dark_raw = themes.get("Dark") or themes.get("dark") or data.get("Dark") or data.get("dark") or {}

    def normalize_map(raw: dict) -> Dict[str, str]:
        out: Dict[str, str] = {}
        for k, v in raw.items():
            if isinstance(v, str) and v.startswith("#"):
                out[k] = v.upper()
            elif isinstance(v, dict) and isinstance(v.get("hex"), str):
                out[k] = v["hex"].upper()
        return out

    def extract_speakers(raw_spk) -> List[str]:
        if isinstance(raw_spk, list):
            res = []
            for item in raw_spk:
                if isinstance(item, str) and item.startswith("#"):
                    res.append(item.upper())
                elif isinstance(item, list) and len(item) >= 2 and isinstance(item[1], str):
                    res.append(item[1].upper())
                elif isinstance(item, dict):
                    hx = item.get("hex") or item.get("color")
                    if isinstance(hx, str):
                        res.append(hx.upper())
            return res
        return []

    spk_node = data.get("Speakers") or data.get("speakers") or data.get("proposed_speakers") or {}
    if isinstance(spk_node, dict):
        spk_l = extract_speakers(spk_node.get("Light") or spk_node.get("light") or [])
        spk_d = extract_speakers(spk_node.get("Dark") or spk_node.get("dark") or [])
    else:
        spk_l = spk_d = []

    return normalize_map(light_raw), normalize_map(dark_raw), spk_l, spk_d


def verify_wcag(light: Dict[str, str], dark: Dict[str, str], spk_l: List[str], spk_d: List[str], failures: list[str]) -> None:
    text_pairs = [
        ("Ink", "Surface"),
        ("Ink", "Ground"),
        ("Ink", "SurfaceAlt"),
        ("Ink", "FieldBg"),
        ("Muted", "Surface"),
        ("Muted", "Ground"),
        ("Muted", "SurfaceAlt"),
        ("Faint", "Surface"),
        ("Faint", "Ground"),
        ("Faint", "FieldBg"),
        ("Primary", "Surface"),
        ("Primary", "PrimarySoft"),
        ("OnPrimaryText", "PrimaryBtnBg"),
        ("OnPrimaryText", "PrimaryBtnHover"),
        ("OnAirText", "Surface"),
        ("OnAirText", "OnAirSoft"),
        ("OnPrimaryText", "OnAirBtnBg"),
        ("OnPrimaryText", "OnAirBtnHover"),
        ("WarnText", "Surface"),
        ("WarnText", "WarnBg"),
        ("DangerText", "Surface"),
        ("DangerText", "DangerBg"),
        ("OnPrimaryText", "DangerBtnBg"),
        ("OnPrimaryText", "DangerBtnHover"),
        ("SearchHighlightText", "SearchHighlight"),
    ]
    ui_pairs = [
        ("ControlBorder", "Surface"),
        ("ControlBorder", "FieldBg"),
        ("StarGold", "Surface"),
    ]

    for mode_name, pal, spks in [("Light", light, spk_l), ("Dark", dark, spk_d)]:
        for fg, bg in text_pairs:
            if fg not in pal or bg not in pal:
                failures.append(f"[TOKENS-MISSING] {mode_name} missing token '{fg}' or '{bg}' in tokens.json")
                continue
            fg_c = parse_hex(pal[fg])
            bg_c = parse_hex(pal[bg])
            if bg_c.a < 255:
                bg_c = composite_over(bg_c, parse_hex(pal.get("Surface", "#FFFFFF" if mode_name == "Light" else "#1A1D29")))
            if fg_c.a < 255:
                fg_c = composite_over(fg_c, bg_c)
            ratio = contrast_ratio(fg_c, bg_c)
            if ratio < 4.5:
                failures.append(f"[WCAG-AA-FAIL] {mode_name} {fg}({pal[fg]}) on {bg}({pal[bg]}) = {ratio:.2f}:1 (<4.5:1)")

        for fg, bg in ui_pairs:
            if fg not in pal or bg not in pal:
                failures.append(f"[TOKENS-MISSING] {mode_name} missing UI token '{fg}' or '{bg}' in tokens.json")
                continue
            ratio = contrast_ratio(parse_hex(pal[fg]), parse_hex(pal[bg]))
            if ratio < 3.0:
                failures.append(f"[WCAG-UI-FAIL] {mode_name} {fg}({pal[fg]}) on {bg}({pal[bg]}) = {ratio:.2f}:1 (<3.0:1)")

        if len(spks) < 6:
            failures.append(f"[TOKENS-SPEAKERS] {mode_name} expected 6 speaker colors, found {len(spks)}")
        elif "Surface" in pal:
            surf = parse_hex(pal["Surface"])
            for idx, hx in enumerate(spks, 1):
                ratio = contrast_ratio(parse_hex(hx), surf)
                if ratio < 4.5:
                    failures.append(f"[WCAG-SPK-FAIL] {mode_name} Speaker{idx}({hx}) on Surface({pal['Surface']}) = {ratio:.2f}:1 (<4.5:1)")


def parse_android_colors_xml(path: Path) -> Dict[str, str]:
    pat = re.compile(r'<color\s+name="([^"]+)">(#[0-9A-Fa-f]{6,8})</color>')
    out: Dict[str, str] = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        m = pat.search(line)
        if m:
            out[m.group(1)] = m.group(2).upper()
    return out


def parse_cs_theme_tokens(path: Path, is_mac: bool) -> Tuple[Dict[str, str], Dict[str, str], bool]:
    text = path.read_text(encoding="utf-8-sig")
    if "tokens.json" in text or "DesignTokens" in text:
        return {}, {}, True

    light: Dict[str, str] = {}
    dark: Dict[str, str] = {}
    if is_mac:
        pat_rgb = re.compile(
            r'(\w+)\.Color\s*=\s*dark\s*\?\s*C\(0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2})\)\s*:\s*C\(0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2})\)'
        )
    else:
        pat_rgb = re.compile(
            r'Set\((\w+),\s*dark\s*\?\s*C\(0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2})\)\s*:\s*C\(0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2}),\s*0x([0-9A-Fa-f]{2})\)\)'
        )
    for m in pat_rgb.finditer(text):
        name = m.group(1)
        dark[name] = f"#{m.group(2).upper()}{m.group(3).upper()}{m.group(4).upper()}"
        light[name] = f"#{m.group(5).upper()}{m.group(6).upper()}{m.group(7).upper()}"
    return light, dark, False


def check_platform_parity(repo: Path, light: Dict[str, str], dark: Dict[str, str], failures: list[str]) -> None:
    # Windows Theme.cs
    win_l, win_d, win_dynamic = parse_cs_theme_tokens(repo / "src/Flora/Theme.cs", is_mac=False)
    # Mac Palette.cs
    mac_l, mac_d, mac_dynamic = parse_cs_theme_tokens(repo / "src/Flora.Mac/Palette.cs", is_mac=True)
    # Android colors.xml
    and_l = parse_android_colors_xml(repo / "src/Flora.Android/Resources/values/colors.xml")
    and_d = parse_android_colors_xml(repo / "src/Flora.Android/Resources/values-night/colors.xml")

    core_map = [
        ("Ground", "Ground", "Ground", "flora_ground"),
        ("Surface", "Surface", "Surface", "flora_surface"),
        ("SurfaceAlt", "SurfaceAlt", "SurfaceAlt", "flora_surface_alt"),
        ("Ink", "Ink", "Ink", "flora_ink"),
        ("Muted", ("Muted", "Grey"), ("Muted", "Grey"), "flora_muted"),
        ("Faint", ("Faint", "Grey2"), ("Faint", "Grey2"), "flora_faint"),
        ("Line", "Line", "Line", "flora_line"),
        ("ControlBorder", "ControlBorder", "ControlBorder", "flora_control_border"),
        ("Primary", "Primary", "Primary", "flora_primary"),
        ("PrimaryBtnBg", "PrimaryBtnBg", "PrimaryBtnBg", "flora_primary_btn_bg"),
        ("PrimarySoft", "PrimarySoft", "PrimarySoft", "flora_primary_soft"),
        ("OnAirText", ("OnAirText", "OnAir"), ("OnAirText", "OnAir"), "flora_on_air"),
        ("OnAirBtnBg", "OnAirBtnBg", "OnAirBtnBg", "flora_on_air_btn_bg"),
        ("OnAirSoft", "OnAirSoft", "OnAirSoft", "flora_on_air_soft"),
        ("WarnText", "WarnText", "WarnText", "flora_warn_text"),
        ("WarnBg", "WarnBg", "WarnBg", "flora_warn_bg"),
        ("DangerText", ("DangerText", "Danger"), ("DangerText", "Danger"), "flora_danger"),
        ("DangerBg", "DangerBg", "DangerBg", "flora_danger_bg"),
        ("OnPrimaryText", "OnPrimaryText", "OnPrimaryText", "flora_on_primary"),
    ]

    def resolve_any(d: Dict[str, str], keys) -> Optional[str]:
        if isinstance(keys, str):
            return d.get(keys)
        for k in keys:
            if k in d:
                return d[k]
        return None

    for mode, t_pal, w_pal, m_pal, a_pal in [
        ("Light", light, win_l, mac_l, and_l),
        ("Dark", dark, win_d, mac_d, and_d),
    ]:
        for t_k, w_k, m_k, a_k in core_map:
            tv = t_pal.get(t_k)
            if not tv:
                continue
            if not win_dynamic:
                wv = resolve_any(w_pal, w_k)
                if wv != tv:
                    failures.append(f"[PARITY-WIN] {mode} {t_k}: tokens.json={tv} vs Theme.cs={wv or 'MISSING'}")
            if not mac_dynamic:
                mv = resolve_any(m_pal, m_k)
                if mv != tv:
                    failures.append(f"[PARITY-MAC] {mode} {t_k}: tokens.json={tv} vs Palette.cs={mv or 'MISSING'}")
            av = a_pal.get(a_k)
            if av != tv:
                failures.append(f"[PARITY-ANDROID] {mode} {t_k} ({a_k}): tokens.json={tv} vs colors.xml={av or 'MISSING'}")

    # Check zero textColor=@color/flora_surface bug in Android layouts
    for p in sorted((repo / "src/Flora.Android/Resources/layout").glob("*.xml")):
        for idx, ln in enumerate(p.read_text(encoding="utf-8-sig").splitlines(), 1):
            if 'android:textColor="@color/flora_surface"' in ln:
                failures.append(f"[ANDROID-BTN-TEXT] {p.relative_to(repo).as_posix()}:{idx} uses @color/flora_surface as textColor")


def iter_ui_files(repo: Path):
    for root in (repo / "src/Flora", repo / "src/Flora.Mac", repo / "src/Flora.Android"):
        for p in sorted(root.rglob("*")):
            if not p.is_file() or p.suffix.lower() not in {".cs", ".xaml", ".axaml", ".xml"}:
                continue
            if any(part in SKIP_DIRS for part in p.parts):
                continue
            rel = p.relative_to(repo).as_posix()
            if rel.endswith("/strings.xml"):
                continue
            yield rel, p


def check_hardcoded_colors(repo: Path, failures: list[str]) -> None:
    patterns = [
        ("hex", re.compile(r'["\'>=:\s](#(?:[0-9A-Fa-f]{8}|[0-9A-Fa-f]{6}|[0-9A-Fa-f]{3}))(?=["\'<\s,;)\]}])')),
        ("color_rgb", re.compile(r'Color\.(?:FromRgb|FromArgb|Rgb|Argb|Parse|ParseColor)\s*\([^)]+\)')),
        ("colors_static", re.compile(r'\b(?:Colors|Brushes)\.(?!Transparent\b)[A-Z][A-Za-z0-9]+')),
        ("android_color", re.compile(r'@android:color/[a-zA-Z0-9_]+')),
    ]
    escapes = []
    for rel, path in iter_ui_files(repo):
        if rel in THEME_SOURCE_FILES:
            continue
        text = path.read_text(encoding="utf-8-sig", errors="replace")
        for idx, line in enumerate(text.splitlines(), 1):
            stripped = line.strip()
            if stripped.startswith("//") or stripped.startswith("<!--") or stripped.startswith("///"):
                continue
            for kind, pat in patterns:
                for m in pat.finditer(line):
                    token = m.group(1) if kind == "hex" else m.group(0)
                    if kind == "hex" and "&#x" in line[max(0, m.start() - 3) : m.start() + 3]:
                        continue
                    if token.startswith("#") and len(token) < 4:
                        continue
                    escapes.append(f"{rel}:{idx}: {token}")
    if escapes:
        failures.append(f"[HARDCODED-COLOR] Found {len(escapes)} hardcoded color escape(s) outside theme files; first 10: {escapes[:10]}")


def check_icons_and_strokes(repo: Path, failures: list[str]) -> None:
    emoji_pat = re.compile("|".join(re.escape(s) for s in EMOJI_SET))
    emoji_hits = []
    for rel, path in iter_ui_files(repo):
        text = path.read_text(encoding="utf-8-sig", errors="replace")
        for idx, line in enumerate(text.splitlines(), 1):
            stripped = line.strip()
            if stripped.startswith("//") or stripped.startswith("<!--") or stripped.startswith("///"):
                continue
            for m in emoji_pat.finditer(line):
                emoji_hits.append(f"{rel}:{idx}: '{m.group(0)}'")
    if emoji_hits:
        failures.append(f"[RAW-EMOJI] Found {len(emoji_hits)} raw Emoji/pictograph literal(s); first 10: {emoji_hits[:10]}")

    # Check Mac StrokeThickness and Android vector strokeWidth normalized to 1.5
    bad_strokes = []
    for p in sorted((repo / "src/Flora.Mac").rglob("*")):
        if not p.is_file() or p.suffix not in (".axaml", ".cs") or any(x in SKIP_DIRS for x in p.parts):
            continue
        rel = p.relative_to(repo).as_posix()
        for idx, line in enumerate(p.read_text(encoding="utf-8-sig", errors="replace").splitlines(), 1):
            for m in re.finditer(r'StrokeThickness[=":\s]+([0-9.]+)', line):
                if m.group(1) not in ("1.5", "1.50"):
                    bad_strokes.append(f"{rel}:{idx}: StrokeThickness={m.group(1)}")
    for p in sorted((repo / "src/Flora.Android/Resources/drawable").glob("ic_*.xml")):
        rel = p.relative_to(repo).as_posix()
        txt = p.read_text(encoding="utf-8-sig")
        for m in re.finditer(r'android:strokeWidth="([0-9.]+)"', txt):
            if m.group(1) not in ("1.5", "1.50"):
                bad_strokes.append(f"{rel}: strokeWidth={m.group(1)}")
    if bad_strokes:
        failures.append(f"[ICON-STROKE] Non-1.5px icon stroke(s): {bad_strokes[:10]}")


def main() -> int:
    parser = argparse.ArgumentParser(description="EchoNote Design System & Localization CI Gate")
    parser.add_argument("--repo", type=Path, default=Path(__file__).resolve().parents[2], help="Repo root path")
    parser.add_argument("--strict", action="store_true", help="Fail even if tokens.json or FloraIcons.cs is not present yet")
    args = parser.parse_args()

    repo = args.repo.resolve()
    failures: list[str] = []

    # 1. Localization (always enforced)
    check_localization(repo, failures)

    # 2. Design tokens, WCAG AA & hardcoded color escapes (enforced once tokens.json lands or --strict)
    tokens_path = repo / "src/Flora.Core/Design/tokens.json"
    if tokens_path.exists():
        light, dark, spk_l, spk_d = load_tokens_json(tokens_path)
        verify_wcag(light, dark, spk_l, spk_d, failures)
        check_platform_parity(repo, light, dark, failures)
        check_hardcoded_colors(repo, failures)
        design_status = "checked"
    elif args.strict:
        failures.append("[TOKENS-MISSING] src/Flora.Core/Design/tokens.json is missing (--strict)")
        design_status = "missing-strict-fail"
    else:
        print("[INFO] src/Flora.Core/Design/tokens.json not found yet (pending W2-M1); skipping token/WCAG/color-escape gate.")
        design_status = "skipped-pending-w2m1"

    # 3. Icon & Emoji normalization (enforced once FloraIcons.cs lands or --strict)
    icons_path = repo / "src/Flora/FloraIcons.cs"
    if icons_path.exists():
        check_icons_and_strokes(repo, failures)
        icon_status = "checked"
    elif args.strict:
        check_icons_and_strokes(repo, failures)
        icon_status = "checked-strict"
    else:
        print("[INFO] src/Flora/FloraIcons.cs not found yet (pending W2-M2); skipping Emoji/stroke-width gate.")
        icon_status = "skipped-pending-w2m2"

    print(f"Design & L10n Gate Summary: l10n=checked, design={design_status}, icons={icon_status}, failures={len(failures)}")
    if failures:
        print("\nFAILED:", file=sys.stderr)
        for f in failures:
            print(f"  - {f}", file=sys.stderr)
        return 1

    print("PASS: Design & Localization Gate passed.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
