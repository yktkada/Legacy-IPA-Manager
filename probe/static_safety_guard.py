# -*- coding: utf-8 -*-
"""静态安全与并发守卫（规则 R18.4）：低误报静态模式检查。

扫描范围：IdeviceGui/ 下全部 .cs 源码（排除 bin/、obj/）。
检查 4 条高置信度规则：
  R18.4-1  finally 块中用 `if (...disposed...)` 条件门控 `.Release()`（或提前 return 跳过 Release）
  R18.4-2  实现 Dispose/DisposeAsync 的类型中存在非 volatile `bool _disposed` 字段（未使用 Interlocked/int _disposed）
  R18.4-3  同分支内先用 `File.Exists` / `Directory.Exists` 短路，再检查 `GetAttributes` / `ReparsePoint`
  R18.4-4  MainViewModel.cs 中未跟踪的 `Task.Run(...)` 直接访问 `_db` 或 `_deviceProfiles`
           （允许通过 TrackBackgroundDbTask / _settingsWriteGate 或显式注释豁免）

豁免注释（写在命中行或其上一行）：
  // static-safety-ignore: R18.4-X

用法：
  python probe/static_safety_guard.py              # 有命中返回退出码 1
  python probe/static_safety_guard.py --strict     # 严格模式（同默认，有命中返回 1）
  python probe/static_safety_guard.py --warn-only  # 告警模式（打印 WARN，返回退出码 0）
"""
from __future__ import annotations

import argparse
import io
import re
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SCAN_ROOT = ROOT / "IdeviceGui"
SKIP_DIRS = {"bin", "obj"}

IGNORE_RE = re.compile(r"static-safety-ignore\s*:\s*([A-Z0-9.,\s-]+)", re.IGNORECASE)


@dataclass(frozen=True)
class Finding:
    rule: str
    rel_path: str
    line: int
    message: str
    snippet: str


def _skip_raw_string(text: str, out: list[str], i: int, dollar_count: int) -> int:
    """跳过原始字符串 \"\"\"...\"\"\" 或插值原始字符串 $...\"\"\"...\"\"\"，保留偏移与换行。"""
    n = len(text)
    if dollar_count > 0:
        out.append(" " * dollar_count)
        i += dollar_count
    quote_len = 3
    while i + quote_len < n and text[i + quote_len] == '"':
        quote_len += 1
    out.append(" " * quote_len)
    i += quote_len
    end_marker = '"' * quote_len
    open_hole = "{" * dollar_count if dollar_count > 0 else ""
    close_hole = "}" * dollar_count if dollar_count > 0 else ""
    while i < n:
        if text[i : i + quote_len] == end_marker:
            out.append(" " * quote_len)
            return i + quote_len
        if dollar_count > 0 and text[i : i + dollar_count] == open_hole:
            # 连续更多 { 时，只有最后 dollar_count 个开启插值洞
            brace_run = dollar_count
            while i + brace_run < n and text[i + brace_run] == "{":
                brace_run += 1
            out.append(" " * brace_run)
            i += brace_run
            i = _strip_interpolation_hole(text, out, i, close_hole)
            continue
        out.append("\n" if text[i] == "\n" else " ")
        i += 1
    return i


def _skip_interpolated_string(text: str, out: list[str], i: int, verbatim: bool) -> int:
    """跳过 C# 插值字符串 $\"...\"、@$\"...\"、$@\"...\"，插值洞内递归按 C# 词法解析。"""
    n = len(text)
    # 跳过前缀 $" 或 @$" / $@"
    prefix_len = 3 if verbatim else 2
    out.append(" " * prefix_len)
    i += prefix_len
    while i < n:
        ch = text[i]
        nxt = text[i + 1] if i + 1 < n else ""
        if ch == "{":
            if nxt == "{":
                out.append("  ")
                i += 2
                continue
            # 外层插值分隔符置换为空格，保持外层括号深度与字符偏移
            out.append(" ")
            i = _strip_interpolation_hole(text, out, i + 1, "}")
            continue
        if ch == "}":
            if nxt == "}":
                out.append("  ")
                i += 2
                continue
            out.append(" ")
            i += 1
            continue
        if verbatim:
            if ch == '"':
                if nxt == '"':
                    out.append("  ")
                    i += 2
                    continue
                out.append(" ")
                return i + 1
            out.append("\n" if ch == "\n" else " ")
            i += 1
        else:
            if ch == "\\" and i + 1 < n:
                out.append("  " if nxt != "\n" else " \n")
                i += 2
                continue
            if ch == '"':
                out.append(" ")
                return i + 1
            out.append("\n" if ch == "\n" else " ")
            i += 1
    return i


def _strip_interpolation_hole(text: str, out: list[str], i: int, close_marker: str) -> int:
    """按 C# 词法剥离插值表达式 {...} 内部注释/字符串，遇到匹配闭标记返回。"""
    n = len(text)
    brace_depth = 0
    close_len = len(close_marker)
    while i < n:
        ch = text[i]
        if brace_depth == 0 and text[i : i + close_len] == close_marker:
            out.append(" " * close_len)
            return i + close_len
        if ch == "{":
            brace_depth += 1
            out.append("{")
            i += 1
            continue
        if ch == "}":
            if brace_depth > 0:
                brace_depth -= 1
                out.append("}")
                i += 1
                continue
        i = _strip_one_token(text, out, i)
    return i


def _strip_one_token(text: str, out: list[str], i: int) -> int:
    n = len(text)
    ch = text[i]
    nxt = text[i + 1] if i + 1 < n else ""

    # 单行注释 //
    if ch == "/" and nxt == "/":
        out.append("  ")
        i += 2
        while i < n and text[i] != "\n":
            out.append(" ")
            i += 1
        return i

    # 多行注释 /* ... */
    if ch == "/" and nxt == "*":
        out.append("  ")
        i += 2
        while i < n:
            if text[i] == "*" and i + 1 < n and text[i + 1] == "/":
                out.append("  ")
                return i + 2
            out.append("\n" if text[i] == "\n" else " ")
            i += 1
        return i

    # 插值原始字符串 $..."""..."""
    if ch == "$":
        dollar_count = 1
        while i + dollar_count < n and text[i + dollar_count] == "$":
            dollar_count += 1
        if text[i + dollar_count : i + dollar_count + 3] == '"""':
            return _skip_raw_string(text, out, i, dollar_count)
        if dollar_count == 1:
            if nxt == "@" and i + 2 < n and text[i + 2] == '"':
                return _skip_interpolated_string(text, out, i, verbatim=True)
            if nxt == '"':
                return _skip_interpolated_string(text, out, i, verbatim=False)

    # 逐字插值字符串 @$"..." 或逐字字符串 @"..."
    if ch == "@":
        if nxt == "$" and i + 2 < n and text[i + 2] == '"':
            return _skip_interpolated_string(text, out, i, verbatim=True)
        if nxt == '"':
            out.append("  ")
            i += 2
            while i < n:
                c = text[i]
                if c == '"':
                    if i + 1 < n and text[i + 1] == '"':
                        out.append("  ")
                        i += 2
                        continue
                    out.append(" ")
                    return i + 1
                out.append("\n" if c == "\n" else " ")
                i += 1
            return i

    # 原始字符串 """..."""
    if ch == '"' and text[i : i + 3] == '"""':
        return _skip_raw_string(text, out, i, dollar_count=0)

    # 普通字符串 "..."
    if ch == '"':
        out.append(" ")
        i += 1
        while i < n:
            c = text[i]
            if c == "\\" and i + 1 < n:
                out.append("  " if text[i + 1] != "\n" else " \n")
                i += 2
                continue
            if c == '"':
                out.append(" ")
                return i + 1
            out.append("\n" if c == "\n" else " ")
            i += 1
        return i

    # 字符字面量 '...'
    if ch == "'":
        out.append(" ")
        i += 1
        while i < n:
            c = text[i]
            if c == "\\" and i + 1 < n:
                out.append("  " if text[i + 1] != "\n" else " \n")
                i += 2
                continue
            if c == "'":
                out.append(" ")
                return i + 1
            out.append("\n" if c == "\n" else " ")
            i += 1
        return i

    out.append(ch)
    return i + 1


def strip_cs_comments_and_strings(text: str) -> str:
    """将 C# 注释与字符串字面量替换为空格（含插值字符串递归词法），严格保留换行符与字符偏移。"""
    n = len(text)
    out: list[str] = []
    i = 0
    while i < n:
        i = _strip_one_token(text, out, i)
    return "".join(out)


def find_matching_delim(text: str, open_pos: int, open_ch: str, close_ch: str) -> int:
    depth = 0
    n = len(text)
    i = open_pos
    while i < n:
        c = text[i]
        if c == open_ch:
            depth += 1
        elif c == close_ch:
            depth -= 1
            if depth == 0:
                return i
        i += 1
    return -1


def line_of(text: str, pos: int) -> int:
    return text.count("\n", 0, pos) + 1


def is_ignored(raw_lines: list[str], line_no: int, rule: str) -> bool:
    for idx in (line_no - 1, line_no - 2):
        if 0 <= idx < len(raw_lines):
            m = IGNORE_RE.search(raw_lines[idx])
            if m:
                tokens = {t.strip().upper() for t in re.split(r"[,\s]+", m.group(1)) if t.strip()}
                if rule.upper() in tokens or "ALL" in tokens:
                    return True
    return False


def snippet_at(raw_lines: list[str], line_no: int) -> str:
    if 1 <= line_no <= len(raw_lines):
        return raw_lines[line_no - 1].strip()[:120]
    return ""


# ── Rule 1: finally 块内 `if (...disposed...)` 条件门控 `.Release()` ──────────

FINALLY_RE = re.compile(r"\bfinally\s*\{")
IF_KW_RE = re.compile(r"\bif\s*\(")
DISPOSED_TOKEN_RE = re.compile(r"\b_?disposed\b|\bIsDisposed\b", re.IGNORECASE)
RELEASE_CALL_RE = re.compile(r"\.Release\s*\(")


def check_rule1_finally_conditional_release(
    rel_path: str, code: str, raw_lines: list[str]
) -> list[Finding]:
    findings: list[Finding] = []
    for fm in FINALLY_RE.finditer(code):
        brace_open = fm.end() - 1
        brace_close = find_matching_delim(code, brace_open, "{", "}")
        if brace_close < 0:
            continue
        body = code[brace_open : brace_close + 1]
        if not RELEASE_CALL_RE.search(body):
            continue

        # 情况 A：if (...disposed...) { ... .Release(...) ... } 或单句 if (!disposed) sem.Release();
        for im in IF_KW_RE.finditer(body):
            cond_open = im.end() - 1
            cond_close = find_matching_delim(body, cond_open, "(", ")")
            if cond_close < 0:
                continue
            cond = body[cond_open + 1 : cond_close]
            if not DISPOSED_TOKEN_RE.search(cond):
                continue

            # 取 if 后的受控分支
            rest_idx = cond_close + 1
            while rest_idx < len(body) and body[rest_idx].isspace():
                rest_idx += 1
            if rest_idx >= len(body):
                continue

            if body[rest_idx] == "{":
                blk_end = find_matching_delim(body, rest_idx, "{", "}")
                branch = body[rest_idx : blk_end + 1] if blk_end >= 0 else body[rest_idx:]
            else:
                semi = body.find(";", rest_idx)
                branch = body[rest_idx : semi + 1] if semi >= 0 else body[rest_idx:]

            hit_pos = None
            rm = RELEASE_CALL_RE.search(branch)
            if rm:
                hit_pos = brace_open + rest_idx + rm.start()
            elif re.search(r"\breturn\s*;", branch):
                # 情况 B：if (_disposed) return; 后续存在 .Release(
                if RELEASE_CALL_RE.search(body[rest_idx + len(branch) :]):
                    hit_pos = brace_open + im.start()

            if hit_pos is not None:
                ln = line_of(code, hit_pos)
                if not is_ignored(raw_lines, ln, "R18.4-1"):
                    findings.append(
                        Finding(
                            "R18.4-1",
                            rel_path,
                            ln,
                            "finally 块中以 disposed 条件门控 .Release()，可能导致信号量泄漏或并发竞争",
                            snippet_at(raw_lines, ln),
                        )
                    )
    return findings


# ── Rule 2: 实现 Dispose/DisposeAsync 的类型中存在非 volatile bool _disposed ──

TYPE_DECL_RE = re.compile(
    r"\b(?:class|struct|record)\s+([A-Za-z_][A-Za-z0-9_]*)\b([^{;]*)\{"
)
DISPOSE_IMPL_RE = re.compile(r"\b(?:void\s+Dispose\s*\(|ValueTask\s+DisposeAsync\s*\()")
BOOL_DISPOSED_FIELD_RE = re.compile(
    r"(?m)^(?P<indent>[ \t]*)(?P<mods>(?:(?:private|protected|internal|public|readonly|static|volatile)\s+)*)bool\s+(?P<name>_disposed)\b"
)
INT_DISPOSED_RE = re.compile(r"\bint\s+_disposed\b")
INTERLOCKED_DISPOSED_RE = re.compile(r"\bInterlocked\.\w+\s*\([^)]*_disposed\b")


def _strip_nested_type_bodies(body: str) -> str:
    """将类型体 body（含首尾 `{` `}`）中所有嵌套类型声明的花括号体替换为空格（保留换行与偏移）。"""
    chars = list(body)
    # 从 body[1:-1] 开始扫描，避免把自身当成嵌套类型
    pos = 1
    end_limit = len(body) - 1
    while pos < end_limit:
        m = TYPE_DECL_RE.search(body, pos, end_limit)
        if not m:
            break
        nested_open = m.end() - 1
        nested_close = find_matching_delim(body, nested_open, "{", "}")
        if nested_close < 0:
            break
        for idx in range(m.start(), nested_close + 1):
            if chars[idx] != "\n":
                chars[idx] = " "
        pos = nested_close + 1
    return "".join(chars)


def check_rule2_nonvolatile_disposed(
    rel_path: str, code: str, raw_lines: list[str]
) -> list[Finding]:
    findings: list[Finding] = []
    if "_disposed" not in code:
        return findings

    for tm in TYPE_DECL_RE.finditer(code):
        header = tm.group(2)
        brace_open = tm.end() - 1
        brace_close = find_matching_delim(code, brace_open, "{", "}")
        if brace_close < 0:
            continue
        body = code[brace_open : brace_close + 1]
        # 仅检查当前类型自身成员，排除嵌套 class/struct/record 内部的实现与 _disposed 声明
        own_body = _strip_nested_type_bodies(body)

        implements_dispose = bool(
            re.search(r"\bI(?:Async)?Disposable\b", header) or DISPOSE_IMPL_RE.search(own_body)
        )
        if not implements_dispose:
            continue
        if INT_DISPOSED_RE.search(own_body) or INTERLOCKED_DISPOSED_RE.search(own_body):
            continue

        for fm in BOOL_DISPOSED_FIELD_RE.finditer(own_body):
            rel_start = fm.start("name")
            prefix = own_body[:rel_start]
            depth = prefix.count("{") - prefix.count("}")
            if depth != 1:
                continue
            mods = fm.group("mods") or ""
            if re.search(r"\bvolatile\b", mods):
                continue
            ln = line_of(code, brace_open + rel_start)
            if not is_ignored(raw_lines, ln, "R18.4-2"):
                findings.append(
                    Finding(
                        "R18.4-2",
                        rel_path,
                        ln,
                        f"类型 {tm.group(1)} 实现 Dispose/DisposeAsync，但 bool _disposed 未标记 volatile（或改用 int + Interlocked）",
                        snippet_at(raw_lines, ln),
                    )
                )
    return findings


# ── Rule 3: 同分支 File.Exists / Directory.Exists 短路在 GetAttributes/ReparsePoint 之前 ──

EXISTS_CALL_RE = re.compile(r"\b(?:File|Directory)\.Exists\s*\(")
ATTR_OR_REPARSE_RE = re.compile(r"\b(?:File|Directory)\.GetAttributes\s*\(|\bReparsePoint\b")


def check_rule3_exists_before_reparse(
    rel_path: str, code: str, raw_lines: list[str]
) -> list[Finding]:
    findings: list[Finding] = []
    if "Exists" not in code or ("GetAttributes" not in code and "ReparsePoint" not in code):
        return findings

    reported_lines: set[int] = set()
    for em in EXISTS_CALL_RE.finditer(code):
        call_open = em.end() - 1
        call_close = find_matching_delim(code, call_open, "(", ")")
        if call_close < 0:
            continue
        arg = code[call_open + 1 : call_close].strip()
        if not arg:
            continue

        # 仅取包含该 Exists 的同一局部语句块作为候选窗口（向后最多 15 行，不跨出外层 `}`）
        ln_exists = line_of(code, em.start())
        tail_start = call_close + 1
        # 找到同一局部块终点（遇到净深度 < 0 的 `}` 即停止）
        depth = 0
        end_pos = min(len(code), tail_start + 1200)
        scan_end = tail_start
        while scan_end < end_pos:
            ch = code[scan_end]
            if ch == "{":
                depth += 1
            elif ch == "}":
                if depth == 0:
                    break
                depth -= 1
            scan_end += 1
        window = code[tail_start:scan_end]
        # 过滤不同路径变量导致的误报：遍历窗口内全部 GetAttributes/ReparsePoint 命中
        arg_tokens = re.findall(r"[A-Za-z_][A-Za-z0-9_]*", arg)
        key_var = arg_tokens[-1] if arg_tokens else ""
        matched = False
        for am in ATTR_OR_REPARSE_RE.finditer(window):
            ln_attr = line_of(code, tail_start + am.start())
            if ln_attr - ln_exists > 15:
                break
            attr_line_start = code.rfind("\n", 0, tail_start + am.start()) + 1
            attr_line_end = code.find("\n", tail_start + am.start())
            if attr_line_end < 0:
                attr_line_end = len(code)
            attr_line = code[attr_line_start:attr_line_end]

            same_cond = ln_attr == ln_exists
            same_var = bool(key_var) and bool(re.search(rf"\b{re.escape(key_var)}\b", window[: am.end() + 80]))
            if same_cond or same_var or (key_var and re.search(rf"\b{re.escape(key_var)}\b", attr_line)):
                matched = True
                break
        if not matched:
            continue

        if ln_exists in reported_lines or is_ignored(raw_lines, ln_exists, "R18.4-3"):
            continue
        reported_lines.add(ln_exists)
        findings.append(
            Finding(
                "R18.4-3",
                rel_path,
                ln_exists,
                "同分支内先调用 File/Directory.Exists 短路，再进行 GetAttributes/ReparsePoint 检查（悬空符号链接可能被放行）",
                snippet_at(raw_lines, ln_exists),
            )
        )
    return findings


# ── Rule 4: MainViewModel.cs 中未跟踪的 Task.Run 直接访问 _db / _deviceProfiles ──

TASK_RUN_RE = re.compile(r"\bTask\.Run\s*\(")
DB_OR_PROFILES_RE = re.compile(r"\b(?:_db|_deviceProfiles)\b")
TRACK_CALL_RE = re.compile(r"\bTrackBackgroundDbTask\s*\(")
SETTINGS_GATE_WAIT_RE = re.compile(r"\b_settingsWriteGate\.Wait(?:Async)?\s*\(")
DB_ALIAS_ASSIGN_RE = re.compile(
    r"\b(?:var|[A-Za-z_][A-Za-z0-9_<>,.\s?]*)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(?:_db|_deviceProfiles)\b"
)
DB_ALIAS_PATTERN_RE = re.compile(
    r"\b(?:_db|_deviceProfiles)\s+is\s+(?:\{\s*\}|[A-Za-z_][A-Za-z0-9_<>.]*)\s+([A-Za-z_][A-Za-z0-9_]*)\b"
)
DB_ALIAS_PARAM_RE = re.compile(r"\b(?:AppDatabase|DeviceProfileDatabase)\??\s+([A-Za-z_][A-Za-z0-9_]*)\b")
RESERVED_ALIAS_NAMES = {"var", "if", "is", "not", "null", "new", "return", "await", "true", "false"}


def _find_enclosing_block(code: str, pos: int) -> tuple[int, int]:
    """向上查找包含 pos 的最外层方法体/局部块（返回开闭花括号下标；找不到则返回全文本）。"""
    # 沿字符向前统计括号深度，记录所有未闭合的 `{`
    stack: list[int] = []
    for i in range(pos):
        ch = code[i]
        if ch == "{":
            stack.append(i)
        elif ch == "}" and stack:
            stack.pop()
    if not stack:
        return (0, len(code))
    open_brace = stack[-1]
    close_brace = find_matching_delim(code, open_brace, "{", "}")
    if close_brace < 0:
        return (open_brace, len(code))
    return (open_brace, close_brace)


def _find_enclosing_block_chain(code: str, pos: int) -> list[tuple[int, int]]:
    """返回从最内层到最外层包含 pos 的全部 `{ ... }` 块区间。"""
    stack: list[int] = []
    for i in range(pos):
        ch = code[i]
        if ch == "{":
            stack.append(i)
        elif ch == "}" and stack:
            stack.pop()
    blocks: list[tuple[int, int]] = []
    for open_brace in reversed(stack):
        close_brace = find_matching_delim(code, open_brace, "{", "}")
        if close_brace >= pos:
            blocks.append((open_brace, close_brace))
    return blocks


def _is_wrapped_in_track_call(tm_pos: int, track_spans: list[tuple[int, int]]) -> bool:
    return any(open_p < tm_pos < close_p for open_p, close_p in track_spans)


def _is_guarded_by_settings_gate(code: str, tm_pos: int) -> bool:
    """检查 tm_pos 是否位于当前方法/外层块内 _settingsWriteGate.Wait(...) 之后的受控区间。"""
    blocks = _find_enclosing_block_chain(code, tm_pos)
    for open_b, _ in blocks:
        # 跳过过宽的类型/命名空间体，只检查局部语句块（遇到方法签名特征前）
        prefix = code[open_b:tm_pos]
        if SETTINGS_GATE_WAIT_RE.search(prefix):
            # 确保没有在同一块内于 tm_pos 之前已经出现 _settingsWriteGate.Release()
            rel_idx = prefix.rfind("_settingsWriteGate.Release")
            wait_idx = max(m.start() for m in SETTINGS_GATE_WAIT_RE.finditer(prefix))
            if rel_idx < wait_idx:
                return True
        # 仅检查当前最内层块与直接外层块（如 try/if），不跨方法体
        if len(blocks) > 2 and (open_b, _) == blocks[1]:
            break
    return False


def _collect_db_aliases(code: str, tm_pos: int) -> set[str]:
    """收集包含 tm_pos 的局部块及直接外层方法参数中的 _db / _deviceProfiles 局部变量别名。"""
    aliases: set[str] = set()
    blocks = _find_enclosing_block_chain(code, tm_pos)
    # 只向上回溯最多 3 层块（防止跨到类级别），覆盖常见 if/try/foreach 与方法体
    scope_blocks = blocks[:3]
    for open_b, _ in scope_blocks:
        seg = code[open_b:tm_pos]
        for m in DB_ALIAS_ASSIGN_RE.finditer(seg):
            name = m.group(1)
            if name not in RESERVED_ALIAS_NAMES:
                aliases.add(name)
        for m in DB_ALIAS_PATTERN_RE.finditer(seg):
            name = m.group(1)
            if name not in RESERVED_ALIAS_NAMES:
                aliases.add(name)
        # 检查紧邻块 `{` 之前的参数列表（方法/局部函数签名）
        sig_start = max(0, open_b - 240)
        sig = code[sig_start:open_b]
        paren_close = sig.rfind(")")
        if paren_close >= 0:
            paren_open = sig.rfind("(", 0, paren_close)
            if paren_open >= 0:
                params = sig[paren_open + 1 : paren_close]
                for pm in DB_ALIAS_PARAM_RE.finditer(params):
                    name = pm.group(1)
                    if name not in RESERVED_ALIAS_NAMES:
                        aliases.add(name)
    return aliases


def check_rule4_mainvm_untracked_task_run(
    rel_path: str, code: str, raw_lines: list[str]
) -> list[Finding]:
    if Path(rel_path).name != "MainViewModel.cs":
        return []
    findings: list[Finding] = []
    # 预先算出所有 TrackBackgroundDbTask(...) 调用参数区间，避免盲查前 240 字符误豁免
    track_spans: list[tuple[int, int]] = []
    for trm in TRACK_CALL_RE.finditer(code):
        tr_open = trm.end() - 1
        tr_close = find_matching_delim(code, tr_open, "(", ")")
        if tr_close >= 0:
            track_spans.append((tr_open, tr_close))

    for tm in TASK_RUN_RE.finditer(code):
        open_paren = tm.end() - 1
        close_paren = find_matching_delim(code, open_paren, "(", ")")
        if close_paren < 0:
            continue
        body = code[open_paren : close_paren + 1]
        touches_db = bool(DB_OR_PROFILES_RE.search(body))
        if not touches_db:
            aliases = _collect_db_aliases(code, tm.start())
            if aliases:
                alias_re = re.compile(r"\b(?:" + "|".join(re.escape(a) for a in sorted(aliases)) + r")\b")
                touches_db = bool(alias_re.search(body))
        if not touches_db:
            continue

        ln = line_of(code, tm.start())
        if is_ignored(raw_lines, ln, "R18.4-4"):
            continue

        if _is_wrapped_in_track_call(tm.start(), track_spans):
            continue
        if _is_guarded_by_settings_gate(code, tm.start()):
            continue

        findings.append(
            Finding(
                "R18.4-4",
                rel_path,
                ln,
                "MainViewModel.cs 中未跟踪的 Task.Run 直接访问 _db 或 _deviceProfiles（含局部别名；请经 TrackBackgroundDbTask / _settingsWriteGate 管理生命周期）",
                snippet_at(raw_lines, ln),
            )
        )
    return findings


def iter_cs_files(scan_root: Path) -> list[Path]:
    if not scan_root.is_dir():
        raise FileNotFoundError(f"扫描根目录不存在：{scan_root}")
    result: list[Path] = []
    for path in sorted(scan_root.rglob("*.cs")):
        if any(part in SKIP_DIRS for part in path.parts):
            continue
        result.append(path)
    return result


def scan_all(scan_root: Path = SCAN_ROOT) -> list[Finding]:
    findings: list[Finding] = []
    cs_files = iter_cs_files(scan_root)
    if not cs_files:
        raise FileNotFoundError(f"扫描目录下未发现任何 .cs 文件：{scan_root}")
    for path in cs_files:
        rel = path.relative_to(ROOT).as_posix() if path.is_relative_to(ROOT) else path.as_posix()
        raw = io.open(path, encoding="utf-8-sig", errors="replace").read()
        raw_lines = raw.splitlines()
        code = strip_cs_comments_and_strings(raw)

        findings.extend(check_rule1_finally_conditional_release(rel, code, raw_lines))
        findings.extend(check_rule2_nonvolatile_disposed(rel, code, raw_lines))
        findings.extend(check_rule3_exists_before_reparse(rel, code, raw_lines))
        findings.extend(check_rule4_mainvm_untracked_task_run(rel, code, raw_lines))
    return findings


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="静态安全与并发守卫（规则 R18.4）")
    ap.add_argument("--warn-only", action="store_true", help="告警模式：命中只打印 WARN，退出码 0")
    ap.add_argument("--strict", action="store_true", help="严格模式：命中打印 FAIL，退出码 1（默认）")
    args = ap.parse_args(argv)
    warn_only = args.warn_only and not args.strict

    print("=== [static_safety_guard] 静态安全与并发体检（规则 R18.4）===")
    try:
        findings = scan_all(SCAN_ROOT)
    except FileNotFoundError as ex:
        print(f"FAIL：{ex}")
        return 2
    if not findings:
        print("PASS：全部 4 条 R18.4 规则零命中。")
        return 0

    by_rule: dict[str, int] = {}
    for f in findings:
        by_rule[f.rule] = by_rule.get(f.rule, 0) + 1
    summary = ", ".join(f"{k}={v}" for k, v in sorted(by_rule.items()))
    tag = "WARN" if warn_only else "FAIL"
    print(f"{tag}：{len(findings)} 处命中（{summary}）：")
    for f in findings:
        print(f"  - [{f.rule}] {f.rel_path}:{f.line}: {f.message}")
        if f.snippet:
            print(f"      {f.snippet}")
    return 0 if warn_only else 1


if __name__ == "__main__":
    raise SystemExit(main())
