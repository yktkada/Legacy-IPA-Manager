# -*- coding: utf-8 -*-
"""方案 B 本地化静态检查工具（docs/11）。

检查两件事：
1. 默认模式：检查 `IdeviceGui` 与 `IdeviceIndex` 的 `Resources/Strings.resx`、
   `Resources/Strings.zh-CN.resx` 与 `Resources/Strings.cs`：
   - 无重复键
   - `.resx` 与 `.zh-CN.resx` 键集合 1:1 一致
   - 无空值
   - 格式占位符 `{0}` / `{1}` 等集合一致
   - `Strings.cs` 导出的 `public static string` 属性与 `.resx` 键集合 1:1 一致
   - 中性英文 `Strings.resx` 不含中文字符（仅白名单 `Settings_Layout_Language_ZhCn` 例外）
   - 无未引用键（扫描工程 `.xaml` / `.cs`，排除 `Resources/Strings.cs`）
2. `--scan-ui` 模式：扫描两个工程的非注释含中文行（`.xaml` / `.cs`），输出每文件计数。

用法：
    python probe/l10n_check.py
    python probe/l10n_check.py --scan-ui
"""
from __future__ import annotations

import argparse
import os
import re
import sys
import xml.etree.ElementTree as ET

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

PROJECTS = [
    ("IdeviceGui", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceGui")),
    ("IdeviceIndex", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceIndex")),
    ("CyDownloadRefresh", os.path.join(ROOT, "IdeviceGui", "prototype", "CyDownloadRefresh")),
    ("IdeviceWeb", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceWeb")),
    ("IdeviceUpdater", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceUpdater")),
    ("LimCli", os.path.join(ROOT, "IdeviceGui", "prototype", "LimCli")),
]

# Core 工程仅参与 --scan-ui 非注释中文行统计（内部日志按约定保持中文，不阻断门禁）。
CORE_PROJECTS = [
    ("IdeviceGui.Core", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceGui.Core")),
    ("CyDownload.Core", os.path.join(ROOT, "IdeviceGui", "prototype", "CyDownload.Core")),
    ("IdeviceIndex.Core", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceIndex.Core")),
    ("SHSHChecker.Core", os.path.join(ROOT, "IdeviceGui", "prototype", "SHSHChecker.Core")),
    ("IdeviceShared.Core", os.path.join(ROOT, "IdeviceGui", "prototype", "IdeviceShared.Core")),
]

PLACEHOLDER_RE = re.compile(r"\{(\d+)(?:[^}]*)\}")
PROP_RE = re.compile(r"public\s+static\s+string\s+([A-Za-z_][A-Za-z0-9_]*)\s*=>")
IDENT_RE = re.compile(r"\b[A-Za-z_][A-Za-z0-9_]*\b")
CJK_RE = re.compile(r"[\u4e00-\u9fff]")
COMMENT_RE = re.compile(r"^\s*(//|///|<!--|\*)")
EN_CJK_ALLOWLIST = {"Settings_Layout_Language_ZhCn"}


def parse_resx(path: str) -> tuple[dict[str, str], list[str]]:
    errors: list[str] = []
    if not os.path.isfile(path):
        return {}, [f"缺少资源文件: {path}"]
    try:
        tree = ET.parse(path)
    except ET.ParseError as exc:
        return {}, [f"XML 解析失败 {path}: {exc}"]

    entries: dict[str, str] = {}
    root = tree.getroot()
    for data in root.findall("data"):
        name = data.attrib.get("name", "").strip()
        if not name:
            errors.append(f"{path}: 存在空 name 的 <data>")
            continue
        if name in entries:
            errors.append(f"{path}: 重复键 {name}")
            continue
        val_elem = data.find("value")
        val = "" if val_elem is None or val_elem.text is None else val_elem.text
        if val.strip() == "":
            errors.append(f"{path}: 键 {name} 值为空")
        entries[name] = val
    return entries, errors


def parse_strings_cs(path: str) -> tuple[set[str], list[str]]:
    if not os.path.isfile(path):
        return set(), [f"缺少访问器文件: {path}"]
    with open(path, "r", encoding="utf-8-sig") as f:
        text = f.read()
    props = PROP_RE.findall(text)
    seen: set[str] = set()
    errors: list[str] = []
    for p in props:
        if p in seen:
            errors.append(f"{path}: 重复属性 {p}")
        seen.add(p)
    return seen, errors


def placeholders(text: str) -> set[str]:
    # Ignore escaped {{ or }} by stripping pairs first
    cleaned = text.replace("{{", "").replace("}}", "")
    return set(PLACEHOLDER_RE.findall(cleaned))


def collect_referenced_identifiers(proj_dir: str, strings_cs_path: str) -> set[str]:
    norm_strings_cs = os.path.normpath(strings_cs_path)
    tokens: set[str] = set()
    for dirpath, dirnames, filenames in os.walk(proj_dir):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for fname in filenames:
            if not fname.endswith((".xaml", ".cs")):
                continue
            full = os.path.normpath(os.path.join(dirpath, fname))
            if full == norm_strings_cs:
                continue
            with open(full, "r", encoding="utf-8-sig", errors="ignore") as f:
                tokens.update(IDENT_RE.findall(f.read()))
    return tokens


def check_project(name: str, proj_dir: str) -> tuple[list[str], int, int, int]:
    res_dir = os.path.join(proj_dir, "Resources")
    en_path = os.path.join(res_dir, "Strings.resx")
    zh_path = os.path.join(res_dir, "Strings.zh-CN.resx")
    cs_path = os.path.join(res_dir, "Strings.cs")

    errors: list[str] = []
    en_map, e1 = parse_resx(en_path)
    zh_map, e2 = parse_resx(zh_path)
    cs_props, e3 = parse_strings_cs(cs_path)
    errors.extend(e1 + e2 + e3)

    en_keys = set(en_map.keys())
    zh_keys = set(zh_map.keys())

    for k in sorted(en_keys - zh_keys):
        errors.append(f"[{name}] Strings.zh-CN.resx 缺少键: {k}")
    for k in sorted(zh_keys - en_keys):
        errors.append(f"[{name}] Strings.resx 缺少键: {k}")

    for k in sorted(en_keys & zh_keys):
        p_en = placeholders(en_map[k])
        p_zh = placeholders(zh_map[k])
        if p_en != p_zh:
            errors.append(f"[{name}] 键 {k} 占位符不一致: en={sorted(p_en)}, zh={sorted(p_zh)}")

    for k in sorted(en_keys - cs_props):
        errors.append(f"[{name}] Strings.cs 缺少属性: {k}")
    for k in sorted(cs_props - en_keys):
        errors.append(f"[{name}] Strings.cs 多出未知属性（不在 .resx 中）: {k}")

    cjk_leaks = 0
    for k in sorted(en_keys):
        if CJK_RE.search(en_map[k]) and k not in EN_CJK_ALLOWLIST:
            cjk_leaks += 1
            errors.append(f"[{name}] Strings.resx 含未允许中文字符: {k}={en_map[k]!r}")

    referenced = collect_referenced_identifiers(proj_dir, cs_path)
    unused_count = 0
    for k in sorted(en_keys - referenced):
        unused_count += 1
        errors.append(f"[{name}] Strings.resx 存在未引用键: {k}")

    return errors, len(en_keys), unused_count, cjk_leaks


def scan_ui() -> None:
    for name, proj_dir in PROJECTS + CORE_PROJECTS:
        suffix = " (Core 信息统计)" if (name, proj_dir) in CORE_PROJECTS else ""
        print(f"=== {name} 非注释含中文行统计{suffix} ===")
        total = 0
        rows: list[tuple[int, str]] = []
        for dirpath, dirnames, filenames in os.walk(proj_dir):
            dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
            for fname in filenames:
                if not fname.endswith((".xaml", ".cs")):
                    continue
                full = os.path.join(dirpath, fname)
                with open(full, "r", encoding="utf-8-sig", errors="ignore") as f:
                    cnt = sum(1 for line in f if CJK_RE.search(line) and not COMMENT_RE.match(line))
                if cnt > 0:
                    rel = os.path.relpath(full, proj_dir)
                    rows.append((cnt, rel))
                    total += cnt
        for cnt, rel in sorted(rows, reverse=True):
            print(f"  {cnt:4d}  {rel}")
        print(f"  合计: {len(rows)} 文件, {total} 行")


def check_xaml_xmlns() -> list[str]:
    """禁止 XAML 子元素内联 xmlns:（除非根元素已声明同名前缀），防止 WPF 运行期 XamlParseException（P3-10）。"""
    proto_dir = os.path.join(ROOT, "IdeviceGui", "prototype")
    errors: list[str] = []
    if not os.path.isdir(proto_dir):
        return errors

    for dirpath, dirnames, filenames in os.walk(proto_dir):
        dirnames[:] = [d for d in dirnames if d not in ("bin", "obj")]
        for fname in filenames:
            if not fname.endswith(".xaml"):
                continue
            full = os.path.join(dirpath, fname)
            rel = os.path.relpath(full, ROOT).replace("\\", "/")
            try:
                root_prefixes: set[str] = set()
                depth = 0
                for event, item in ET.iterparse(full, events=("start", "end", "start-ns")):
                    if event == "start-ns":
                        prefix, _ = item
                        if depth == 0:
                            root_prefixes.add(prefix)
                        elif prefix not in root_prefixes:
                            errors.append(
                                f"[{rel}] 子元素出现内联 xmlns:{prefix}，但根元素未声明同名前缀（WPF 运行时可能抛 XamlParseException）"
                            )
                    elif event == "start":
                        depth += 1
                    elif event == "end":
                        depth -= 1
            except ET.ParseError as exc:
                errors.append(f"[{rel}] XAML XML 解析失败: {exc}")
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description="检查方案 B 本地化资源一致性")
    parser.add_argument("--scan-ui", action="store_true", help="扫描未迁移的含中文 UI/代码行")
    args = parser.parse_args()

    all_errors: list[str] = []
    counts: list[str] = []
    total_unused = 0
    total_cjk_leaks = 0
    for name, proj_dir in PROJECTS:
        errs, key_count, unused_count, cjk_leaks = check_project(name, proj_dir)
        all_errors.extend(errs)
        total_unused += unused_count
        total_cjk_leaks += cjk_leaks
        counts.append(f"{name}={key_count} 键")

    all_errors.extend(check_xaml_xmlns())

    print("本地化资源检查: " + ", ".join(counts) + f"（未引用键={total_unused}, 英文资源中文泄漏={total_cjk_leaks}）")
    if args.scan_ui:
        scan_ui()

    if all_errors:
        print(f"FAIL: 发现 {len(all_errors)} 个问题")
        for err in all_errors:
            print("  - " + err)
        return 1

    print(f"PASS: {len(PROJECTS)} 个工程 .resx 与 Strings.cs 一致，无重复键/空值/占位符偏差/未引用键/英文中文泄漏/XAML 内联 xmlns")
    return 0


if __name__ == "__main__":
    sys.exit(main())
