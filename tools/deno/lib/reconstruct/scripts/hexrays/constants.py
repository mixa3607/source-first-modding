"""Resolve read-only .rdata constants directly from Hex-Rays cot_obj AST nodes."""

from __future__ import annotations

import math
import struct

from .ast_utils import walk_subtree

KIND_PREFIXES = ("xmmword", "ymmword", "qword", "dword", "word", "byte", "flt", "dbl", "unk", "off")


def _fmt_float(val: float) -> str:
    if math.isnan(val):
        return "NaN"
    if math.isinf(val):
        return "Infinity" if val > 0 else "-Infinity"
    return f"{val:.7g}f"


def _fmt_double(val: float) -> str:
    if math.isnan(val):
        return "NaN"
    if math.isinf(val):
        return "Infinity" if val > 0 else "-Infinity"
    return f"{val:.15g}d"


def _infer_kind(name: str, tinfo) -> str | None:
    lower = name.lower()
    for prefix in KIND_PREFIXES:
        if lower.startswith(prefix + "_"):
            return prefix
    if tinfo is not None:
        sz = tinfo.get_size() if hasattr(tinfo, "get_size") else 0
        if hasattr(tinfo, "is_floating") and tinfo.is_floating():
            return "flt" if sz == 4 else "dbl" if sz == 8 else None
        if sz == 16:
            return "xmmword"
        if sz == 8:
            return "qword"
        if sz == 4:
            return "dword"
    return None


def describe_bytes(kind: str, raw: bytes) -> str | None:
    if kind == "flt" and len(raw) >= 4:
        val = struct.unpack_from("<f", raw, 0)[0]
        bits = struct.unpack_from("<I", raw, 0)[0]
        return f"float({_fmt_float(val)}, 0x{bits:08X})"
    if kind == "dbl" and len(raw) >= 8:
        val = struct.unpack_from("<d", raw, 0)[0]
        bits = struct.unpack_from("<Q", raw, 0)[0]
        return f"double({_fmt_double(val)}, 0x{bits:016X})"
    if kind == "dword" and len(raw) >= 4:
        u32 = struct.unpack_from("<I", raw, 0)[0]
        f32 = struct.unpack_from("<f", raw, 0)[0]
        if math.isfinite(f32) and (f32 == 0.0 or 1e-6 <= abs(f32) <= 1e9):
            return f"u32=0x{u32:08X} ({_fmt_float(f32)})"
        return f"u32=0x{u32:08X} ({u32})"
    if kind == "qword" and len(raw) >= 8:
        u64 = struct.unpack_from("<Q", raw, 0)[0]
        f64 = struct.unpack_from("<d", raw, 0)[0]
        if math.isfinite(f64) and (f64 == 0.0 or 1e-6 <= abs(f64) <= 1e12):
            return f"u64=0x{u64:016X} ({_fmt_double(f64)})"
        return f"u64=0x{u64:016X}"
    if kind == "xmmword" and len(raw) >= 16:
        floats = struct.unpack_from("<4f", raw, 0)
        u32s = struct.unpack_from("<4I", raw, 0)
        if all(u in (0, 0x80000000, 0x7FFFFFFF, 0xFFFFFFFF) for u in u32s):
            return f"xmm.mask({', '.join(f'0x{u:08X}' for u in u32s)})"
        if all(math.isfinite(f) and (f == 0.0 or 1e-7 <= abs(f) <= 1e9) for f in floats):
            return f"xmm({', '.join(_fmt_float(f) for f in floats)})"
        return f"xmm.u32({', '.join(f'0x{u:08X}' for u in u32s)})"
    if kind == "word" and len(raw) >= 2:
        u16 = struct.unpack_from("<H", raw, 0)[0]
        return f"u16=0x{u16:04X} ({u16})"
    if kind == "byte" and len(raw) >= 1:
        return f"u8=0x{raw[0]:02X} ({raw[0]})"
    return None


def _size_for_kind(kind: str) -> int:
    return {
        "byte": 1,
        "word": 2,
        "dword": 4,
        "flt": 4,
        "qword": 8,
        "dbl": 8,
        "off": 8,
        "xmmword": 16,
        "ymmword": 32,
        "unk": 16,
    }.get(kind, 0)


def collect_ro_constants(cfunc, image_base: int, image_end: int, hr, ida_bytes, ida_segment, idc) -> dict[str, str]:
    """Return `{symbol_name: formatted_value}` for every read-only global referenced via cot_obj."""
    result: dict[str, str] = {}

    def on_expr(expr) -> None:
        if expr.op != hr.cot_obj:
            return
        ea = int(expr.obj_ea)
        if ea < image_base or ea >= image_end:
            return
        name = idc.get_name(ea) or ""
        if not name or name in result or name.startswith("StringLiteral_"):
            return
        seg = ida_segment.getseg(ea)
        if seg is None or (seg.perm & ida_segment.SEGPERM_WRITE):
            return
        kind = _infer_kind(name, getattr(expr, "type", None))
        if not kind:
            return
        size = _size_for_kind(kind)
        if size <= 0:
            return
        raw = ida_bytes.get_bytes(ea, size)
        if not raw:
            return
        desc = describe_bytes(kind, raw)
        if desc is not None:
            result[name] = desc

    walk_subtree(cfunc.body, hr, on_expr=on_expr)
    return result
