#!/usr/bin/env python3
"""Static guard for WPF theme hover/pressed/selected state color consistency.

Checks all XAML files under IdeviceGui/prototype and AppTheme.cs:
  1. SEMI_BG_REPLACE: semi-transparent overlay brushes must not replace Background on non-Overlay elements.
  2. TOOLBAR_HOVER_OPAQUE: triggers must not overwrite Background with opaque Theme_ToolbarControlHoverBrush.
  3. DIRECT_BG_OVERWRITE: hover/press triggers must use an *Overlay element instead of overwriting Background
     (allowlisted: Theme_AccentButtonStyle, Theme_GridSplitterStyle, Slider Thumb).
  4. SELECTED_REUSED_ON_HOVER_PRESS: Theme_SelectedRowBrush must not be reused on IsMouseOver/IsPressed.
  5. ACCENT_BORDER_ON_NEUTRAL: neutral hover/press triggers must not force Accent BorderBrush.
  6. HARDCODED_HEX: state triggers must not hardcode non-transparent/non-white hex colors.
  7. OVERLAY_ALPHA: AppTheme.cs overlay brush keys must stay semi-transparent (00 < AA < FF).
"""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
PROTO_DIR = ROOT / "IdeviceGui" / "prototype"
APPTHEME_CS = PROTO_DIR / "Shared" / "AppTheme.cs"

XAML_KEY_ATTR = "{http://schemas.microsoft.com/winfx/2006/xaml}Key"
XAML_NAME_ATTR = "{http://schemas.microsoft.com/winfx/2006/xaml}Name"

STATE_PROPS = {
    "IsMouseOver",
    "IsPressed",
    "IsHighlighted",
    "IsSelected",
    "IsChecked",
    "IsDragging",
}
COLOR_PROPS = {"Background", "BorderBrush", "Foreground", "Fill", "Stroke"}

OVERLAY_BRUSH_KEYS = {
    "Theme_GridRowHoverBrush",
    "Theme_MenuItemHoverBrush",
    "Theme_ControlPressedBrush",
    "Theme_JumpBarHoverBrush",
    "Theme_JumpBarPressedBrush",
}

APPTHEME_OVERLAY_KEY_NAMES = (
    "GridRowHoverBrushKey",
    "MenuItemHoverBrushKey",
    "ControlPressedBrushKey",
    "JumpBarHoverBrushKey",
    "JumpBarPressedBrushKey",
)

# Intentional solid-accent controls whose Background is allowed to swap on hover/press.
SOLID_ACCENT_ALLOWLIST = {
    ("Theme_AccentButtonStyle", "RootBorder", "Theme_AccentHoverBrush"),
    ("Theme_AccentButtonStyle", "RootBorder", "Theme_AccentPressedBrush"),
    ("Theme_GridSplitterStyle", "VerticalLine", "Theme_AccentBrush"),
    ("Theme_GridSplitterStyle", "HorizontalLine", "Theme_AccentBrush"),
    ("implicit:Slider", "InnerDot", "Theme_AccentHoverBrush"),
    ("implicit:Slider", "InnerDot", "Theme_AccentPressedBrush"),
}

DYN_RES_RE = re.compile(r"DynamicResource\s+([A-Za-z0-9_]+)")
HEX_RE = re.compile(r"^#([0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})$")


def strip_ns(tag: str) -> str:
    return tag.split("}", 1)[1] if "}" in tag else tag


def extract_res(val: str) -> str:
    m = DYN_RES_RE.search(val)
    return m.group(1) if m else val


def fmt_cond(el: ET.Element) -> str:
    t = strip_ns(el.tag)
    if t == "Trigger":
        return f"{el.attrib.get('Property')}={el.attrib.get('Value')}"
    if t == "MultiTrigger":
        cs = [
            f"{c.attrib.get('Property')}={c.attrib.get('Value')}"
            for c in el.iter()
            if strip_ns(c.tag) == "Condition"
        ]
        return " & ".join(cs)
    if t == "DataTrigger":
        return f"Data({el.attrib.get('Binding')})={el.attrib.get('Value')}"
    if t == "MultiDataTrigger":
        cs = [
            f"Data({c.attrib.get('Binding')})={c.attrib.get('Value')}"
            for c in el.iter()
            if strip_ns(c.tag) == "Condition"
        ]
        return " & ".join(cs)
    return t


def is_overlay_target(target: str) -> bool:
    return "Overlay" in target or target == "TrackBg"


def check_triggers(
    rel: str,
    owner: str,
    scope: str,
    triggers_el: ET.Element,
    findings: list[str],
) -> None:
    for trig in triggers_el:
        tt = strip_ns(trig.tag)
        if tt not in ("Trigger", "MultiTrigger", "DataTrigger", "MultiDataTrigger"):
            continue
        cond = fmt_cond(trig)
        if not any(p in cond for p in STATE_PROPS):
            continue
        is_hover_or_press = any(p in cond for p in ("IsMouseOver", "IsPressed", "IsHighlighted"))
        for setter in trig:
            if strip_ns(setter.tag) != "Setter":
                continue
            prop = setter.attrib.get("Property", "")
            val = setter.attrib.get("Value", "")
            target = setter.attrib.get("TargetName", "<self>")
            if prop not in COLOR_PROPS:
                continue
            res = extract_res(val)

            if prop == "Background" and res in OVERLAY_BRUSH_KEYS and not is_overlay_target(target):
                findings.append(f"[SEMI_BG_REPLACE] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={res}")
            if prop == "Background" and res == "Theme_ToolbarControlHoverBrush" and not is_overlay_target(target):
                findings.append(f"[TOOLBAR_HOVER_OPAQUE] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={res}")
            if (
                is_hover_or_press
                and prop == "Background"
                and not is_overlay_target(target)
                and (owner, target, res) not in SOLID_ACCENT_ALLOWLIST
            ):
                findings.append(f"[DIRECT_BG_OVERWRITE] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={res}")
            if is_hover_or_press and res == "Theme_SelectedRowBrush":
                findings.append(
                    f"[SELECTED_REUSED_ON_HOVER_PRESS] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={res}"
                )
            if is_hover_or_press and prop == "BorderBrush" and "Accent" in res:
                findings.append(
                    f"[ACCENT_BORDER_ON_NEUTRAL] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={res}"
                )
            if HEX_RE.match(val) and val.upper() not in ("#00FFFFFF", "#FFFFFFFF", "#FF000000"):
                findings.append(f"[HARDCODED_HEX] {rel} | {scope}:{owner} | {cond} -> {target}.{prop}={val}")


def walk_element(rel: str, el: ET.Element, current_style: str | None, findings: list[str]) -> None:
    tag = strip_ns(el.tag)
    style_owner = current_style
    if tag == "Style":
        style_owner = el.attrib.get(XAML_KEY_ATTR) or f"implicit:{el.attrib.get('TargetType', '?')}"
        for ch in el:
            if strip_ns(ch.tag) == "Style.Triggers":
                check_triggers(rel, style_owner, "Style", ch, findings)
    elif tag == "ControlTemplate":
        owner = (
            el.attrib.get(XAML_KEY_ATTR)
            or current_style
            or f"template:{el.attrib.get('TargetType', '?')}"
        )
        for ch in el:
            if strip_ns(ch.tag) == "ControlTemplate.Triggers":
                check_triggers(rel, owner, "ControlTemplate", ch, findings)
    for ch in el:
        walk_element(rel, ch, style_owner, findings)


def check_apptheme_overlay_alphas(findings: list[str]) -> None:
    if not APPTHEME_CS.is_file():
        findings.append(f"[OVERLAY_ALPHA] missing file: {APPTHEME_CS}")
        return
    text = APPTHEME_CS.read_text(encoding="utf-8")
    for m in re.finditer(r"Set\(resources,\s*(\w+),\s*([^;]+)\);", text):
        key_name, expr = m.group(1), m.group(2)
        if key_name not in APPTHEME_OVERLAY_KEY_NAMES:
            continue
        hexes = re.findall(r'"(#[0-9A-Fa-f]{6,8})"', expr)
        if not hexes:
            findings.append(f"[OVERLAY_ALPHA] AppTheme.cs | {key_name} has no literal hex: {expr.strip()}")
            continue
        for hx in hexes:
            if len(hx) != 9:
                findings.append(f"[OVERLAY_ALPHA] AppTheme.cs | {key_name} must be #AARRGGBB (got {hx})")
                continue
            alpha = int(hx[1:3], 16)
            if alpha <= 0 or alpha >= 255:
                findings.append(
                    f"[OVERLAY_ALPHA] AppTheme.cs | {key_name} must be semi-transparent 00<AA<FF (got {hx})"
                )


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Verify WPF theme hover/pressed/selected state color consistency.")
    parser.add_argument("--warn-only", action="store_true", help="Print findings without failing exit code.")
    args = parser.parse_args(argv)

    findings: list[str] = []
    scanned_files = 0
    for xaml in sorted(PROTO_DIR.rglob("*.xaml")):
        if "\\obj\\" in str(xaml) or "\\bin\\" in str(xaml):
            continue
        rel = xaml.relative_to(ROOT).as_posix()
        try:
            tree = ET.parse(xaml)
        except Exception as exc:
            findings.append(f"[PARSE_ERROR] {rel}: {exc}")
            continue
        scanned_files += 1
        walk_element(rel, tree.getroot(), None, findings)

    check_apptheme_overlay_alphas(findings)

    print(f"=== [theme_state_guard] scanned={scanned_files} xaml, hits={len(findings)} ===")
    for item in findings:
        print(f"  {item}")

    if findings:
        if args.warn_only:
            print("-> theme_state_guard: WARN")
            return 0
        print("-> theme_state_guard: FAIL")
        return 1
    print("-> theme_state_guard: PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
