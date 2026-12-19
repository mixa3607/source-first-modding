"""Clean Hex-Rays pseudocode rendering using live Ctree AST passes."""

from __future__ import annotations

import json
import re

from .ast_utils import call_target_name, unwrap_cast, walk_subtree
from .constants import collect_ro_constants
from .ctree_passes import describe_sse_call, match_vtable_call, prune_ctree_boilerplate

_STRING_LITERAL_RE = re.compile(r"\bStringLiteral_(\d+)\b")


def _collect_line_annotations(cfunc, helpers: dict, hr, idc) -> tuple[dict[int, list[str]], set[int], dict[int, str]]:
    """Map printed line numbers (0-based) to SSE annotations, indirect-call lines, and throw replacements."""
    sse_by_line: dict[int, list[str]] = {}
    indirect_lines: set[int] = set()
    throws_by_line: dict[int, str] = {}

    null_ref = helpers.get("nullReference")
    idx_oor = helpers.get("indexOutOfRange")

    def _line_of(item) -> int | None:
        try:
            coords = cfunc.find_item_coords(item)
            if coords and len(coords) >= 2 and coords[1] >= 0:
                return int(coords[1])
        except Exception:
            pass
        return None

    def on_expr(expr) -> None:
        if expr.op != hr.cot_call:
            return
        line = _line_of(expr)
        if line is None:
            return
        sse = describe_sse_call(expr, hr, idc)
        if sse:
            sse_by_line.setdefault(line, [])
            if sse not in sse_by_line[line]:
                sse_by_line[line].append(sse)
        callee_name = call_target_name(expr, hr, idc)
        if null_ref and callee_name == null_ref:
            throws_by_line[line] = "/* throw NullRef */;"
        elif idx_oor and callee_name == idx_oor:
            throws_by_line[line] = "/* throw IndexOutOfRange */;"
        elif callee_name is None:
            inner = unwrap_cast(expr.x, hr)
            if inner is not None and inner.op == hr.cot_var and match_vtable_call(expr, hr) is None:
                indirect_lines.add(line)

    walk_subtree(cfunc.body, hr, on_expr=on_expr)
    return sse_by_line, indirect_lines, throws_by_line


def _annotate_line_symbols(line: str, ro_constants: dict[str, str], string_comments: dict[str, str]) -> str:
    for sym, desc in ro_constants.items():
        if sym in line and f"{sym} /*" not in line:
            line = re.sub(rf"\b{re.escape(sym)}\b", f"{sym} /* {desc} */", line)
    for sym, text in string_comments.items():
        if sym in line and f"{sym} /*" not in line:
            line = re.sub(rf"\b{re.escape(sym)}\b", f"{sym} /* {json.dumps(text)} */", line)
    return line


def _collect_string_comments(cfunc, hr, idc) -> dict[str, str]:
    result: dict[str, str] = {}

    def on_expr(expr) -> None:
        if expr.op != hr.cot_obj:
            return
        name = idc.get_name(expr.obj_ea) or ""
        if name.startswith("StringLiteral_") and name not in result:
            cmt = idc.get_cmt(expr.obj_ea, 1)
            if cmt:
                result[name] = cmt

    walk_subtree(cfunc.body, hr, on_expr=on_expr)
    return result


def strip_hdrlines(lines: list[str], hdrlines: int) -> list[str]:
    """Drop Hex-Rays local-variable declaration preamble using exact cfunc.hdrlines."""
    if hdrlines <= 0 or hdrlines >= len(lines):
        return lines
    brace_idx = next((i for i, l in enumerate(lines[:hdrlines]) if l.lstrip().startswith("{")), -1)
    if brace_idx < 0:
        return lines
    return lines[: brace_idx + 1] + [""] + lines[hdrlines:]


def _try_rewrite_vtable_calls(cfunc, hr, ida_lines) -> int:
    """Rewrite verified IL2CPP vtable cot_call nodes in-place into clean `recv->Method(args)` helpers."""
    rewritten = 0

    def on_expr(expr) -> None:
        nonlocal rewritten
        matched = match_vtable_call(expr, hr)
        if matched is None:
            return
        slot, name, _ = matched
        display = f"vtable_{slot}_unknown" if name == "unknown" else name
        try:
            recv_text = ida_lines.tag_remove(expr.a[0].print1(None)).strip()
            if not recv_text:
                return
            helper_expr = hr.create_helper(True, expr.x.type, f"{recv_text}->{display}")
            if helper_expr is None:
                return
            helper_expr.thisown = False
            expr.x = helper_expr
            # Drop first arg (recv) and last arg (MethodInfo*).
            expr.a.pop_back()
            expr.a.erase(expr.a.begin())
            rewritten += 1
        except Exception:
            pass

    walk_subtree(cfunc.body, hr, on_expr=on_expr)
    return rewritten


def decompile_clean(db, ea: int, image_base: int, image_end: int, helpers: dict) -> dict[str, str]:
    import ida_bytes
    import ida_funcs
    import ida_hexrays
    import ida_lines
    import ida_segment
    import idc

    func = db.functions.get_at(ea)
    if not func and ida_funcs.add_func(ea):
        func = db.functions.get_at(ea)
    name = (db.functions.get_name(func) if func else None) or hex(ea)

    cfunc = ida_hexrays.decompile(ea)
    if cfunc is None:
        raise ValueError(f"Hex-Rays returned None for {hex(ea)}")

    pruned = prune_ctree_boilerplate(cfunc, helpers, ida_hexrays, idc)
    vtable_rewritten = _try_rewrite_vtable_calls(cfunc, ida_hexrays, ida_lines)
    if pruned > 0 or vtable_rewritten > 0:
        cfunc.refresh_func_ctext()

    ro_constants = collect_ro_constants(cfunc, image_base, image_end, ida_hexrays, ida_bytes, ida_segment, idc)
    string_comments = _collect_string_comments(cfunc, ida_hexrays, idc)
    sse_by_line, indirect_lines, throws_by_line = _collect_line_annotations(cfunc, helpers, ida_hexrays, idc)

    raw_lines = [ida_lines.tag_remove(sl.line) for sl in cfunc.get_pseudocode()]
    out_lines: list[str] = []
    for idx, line in enumerate(raw_lines):
        if idx in throws_by_line:
            indent = line[: len(line) - len(line.lstrip())]
            out_lines.append(f"{indent}{throws_by_line[idx]}")
            continue

        cleaned = line.replace(", method: nullptr)", ")").replace("(method: nullptr)", "()")
        cleaned = _annotate_line_symbols(cleaned, ro_constants, string_comments)
        if idx in indirect_lines:
            cleaned = re.sub(r"\b(v\d+\()", r"/* indirect */ \1", cleaned, count=1)
        if idx in sse_by_line:
            cleaned = f"{cleaned} {' '.join(sse_by_line[idx])}"
        out_lines.append(cleaned)

    compacted = strip_hdrlines(out_lines, int(getattr(cfunc, "hdrlines", 0)))
    text = re.sub(r"\n{3,}", "\n\n", "\n".join(compacted)).strip()
    return {"name": name, "text": text}
