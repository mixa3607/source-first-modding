# -*- coding: utf-8 -*-
"""Headless IDAPython helper to apply Il2CppDumper metadata and PE .pdata to GameAssembly.dll in IDA 9.5."""

from __future__ import annotations

import json
import re
import time
import ida_auto
import ida_bytes
import ida_funcs
import ida_name
import ida_segment
import ida_typeinf
import ida_ua
import ida_xref
import idaapi
import idc

_STATE: dict[str, object] = {}

_RE_NS = re.compile(r"^// Namespace:\s*(.*)$")
_RE_ENUM = re.compile(r"^(?:public|internal|private|protected)?\s*enum\s+([^\s/]+)\s*// TypeDefIndex:\s*\d+\s*$")
_RE_VALUE_FIELD = re.compile(r"^\tpublic\s+(\S+)\s+value__;")
_RE_ENUM_CONST = re.compile(r"^\tpublic\s+const\s+\S+\s+(\S+)\s*=\s*(-?(?:0x[0-9A-Fa-f]+|\d+));")

_ENUM_SIZES = {
    "sbyte": (1, True),
    "byte": (1, False),
    "short": (2, True),
    "ushort": (2, False),
    "int": (4, True),
    "uint": (4, False),
    "long": (8, True),
    "ulong": (8, False),
}


def _load_script_json(script_json_path: str) -> dict:
    cached = _STATE.get("script_data")
    if cached is not None and _STATE.get("script_json_path") == script_json_path:
        return cached  # type: ignore[return-value]
    with open(script_json_path, "rb") as f:
        data = json.loads(f.read().decode("utf-8"))
    _STATE["script_json_path"] = script_json_path
    _STATE["script_data"] = data
    return data


def _sanitize_ident(name: str) -> str:
    s = re.sub(r"[^A-Za-z0-9_]", "_", name)
    if s and s[0].isdigit():
        s = "_" + s
    return s


def _set_name(addr: int, name: str) -> bool:
    flags = ida_name.SN_NOWARN | ida_name.SN_NOCHECK
    if idc.set_name(addr, name, flags):
        return True
    return bool(idc.set_name(addr, f"{name}_{addr}", flags))


def _apply_type_str(addr: int, sig: str) -> bool:
    if not sig:
        return False
    if not sig.endswith(";"):
        sig += ";"
    idati = ida_typeinf.get_idati()
    tif = ida_typeinf.tinfo_t()
    if ida_typeinf.parse_decl(tif, idati, sig, ida_typeinf.PT_SIL) is None:
        return False
    return bool(ida_typeinf.apply_tinfo(addr, tif, ida_typeinf.TINFO_DEFINITE))


def _make_function(start: int, end: int) -> bool:
    next_func = idc.get_next_func(start)
    if next_func != idc.BADADDR and next_func < end:
        end = next_func
    if idc.get_func_attr(start, idc.FUNCATTR_START) == start:
        ida_funcs.del_func(start)
    if ida_funcs.add_func(start, end):
        return True
    if not ida_bytes.is_code(ida_bytes.get_flags(start)):
        ida_bytes.del_items(start, ida_bytes.DELIT_SIMPLE, 1)
        ida_ua.create_insn(start)
        if ida_funcs.add_func(start, end):
            return True
    return bool(ida_funcs.add_func(start, idc.BADADDR))


def _ensure_stdint_types() -> int:
    """Ensure basic fixed-width C types used by Il2CppDumper's il2cpp.h exist in local TIL."""
    prologue = """
    typedef signed char int8_t;
    typedef unsigned char uint8_t;
    typedef short int16_t;
    typedef unsigned short uint16_t;
    typedef int int32_t;
    typedef unsigned int uint32_t;
    typedef long long int64_t;
    typedef unsigned long long uint64_t;
    typedef long long intptr_t;
    typedef unsigned long long uintptr_t;
    typedef unsigned long long size_t;
    """
    idati = ida_typeinf.get_idati()
    need_lines: list[str] = []
    tif = ida_typeinf.tinfo_t()
    for line in prologue.strip().splitlines():
        line = line.strip()
        if not line:
            continue
        type_name = line.rstrip(";").rsplit(None, 1)[-1]
        if not tif.get_named_type(idati, type_name):
            need_lines.append(line)
    if not need_lines:
        return 0
    return int(
        ida_typeinf.parse_decls(
            idati,
            "\n".join(need_lines) + "\n",
            None,
            ida_typeinf.HTI_DCL | ida_typeinf.HTI_PAKDEF,
        )
    )


def phase_begin() -> dict[str, object]:
    ida_auto.enable_auto(False)
    return {"image_base": hex(idaapi.get_imagebase())}


def phase_parse_headers(il2cpp_h_path: str) -> dict[str, object]:
    t0 = time.monotonic()
    idati = ida_typeinf.get_idati()
    prologue_errors = _ensure_stdint_types()
    with open(il2cpp_h_path, "r", encoding="utf-8", errors="replace") as f:
        header_text = f.read()
    parse_errors = int(
        ida_typeinf.parse_decls(
            idati,
            header_text,
            None,
            ida_typeinf.HTI_DCL | ida_typeinf.HTI_PAKDEF,
        )
    )
    return {
        "prologue_errors": prologue_errors,
        "parse_errors": parse_errors,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_enums(dump_cs_path: str) -> dict[str, object]:
    t0 = time.monotonic()
    idati = ida_typeinf.get_idati()

    enums_parsed = 0
    enums_added = 0
    enums_failed = 0
    used_const_names: set[str] = set()

    current_ns = ""
    cur_enum_name: str | None = None
    cur_nbytes = 4
    cur_consts: list[tuple[str, int]] = []

    def _flush_enum() -> None:
        nonlocal enums_parsed, enums_added, enums_failed
        if cur_enum_name is None:
            return
        enums_parsed += 1
        full_raw = f"{current_ns}.{cur_enum_name}" if current_ns else cur_enum_name
        enum_c_name = _sanitize_ident(full_raw) + "_Enum"

        edt = ida_typeinf.enum_type_data_t()
        edt.set_nbytes(cur_nbytes)
        mask = (1 << (cur_nbytes * 8)) - 1
        for m_name, m_val in cur_consts:
            cname = f"{enum_c_name}__{_sanitize_ident(m_name)}"
            if cname in used_const_names:
                suffix = 1
                while f"{cname}_{suffix}" in used_const_names:
                    suffix += 1
                cname = f"{cname}_{suffix}"
            used_const_names.add(cname)
            edt.add_constant(cname, m_val & mask)

        tif = ida_typeinf.tinfo_t()
        if tif.create_enum(edt) and tif.set_named_type(idati, enum_c_name, ida_typeinf.NTF_REPLACE) == 0:
            enums_added += 1
        else:
            enums_failed += 1

    with open(dump_cs_path, "r", encoding="utf-8", errors="replace") as f:
        for raw in f:
            line = raw.rstrip("\r\n")
            if cur_enum_name is None:
                m_ns = _RE_NS.match(line)
                if m_ns:
                    current_ns = m_ns.group(1).strip()
                    continue
                m_en = _RE_ENUM.match(line)
                if m_en:
                    cur_enum_name = m_en.group(1)
                    cur_nbytes = 4
                    cur_consts = []
            else:
                if line == "}":
                    _flush_enum()
                    cur_enum_name = None
                    continue
                m_val = _RE_VALUE_FIELD.match(line)
                if m_val:
                    cur_nbytes = _ENUM_SIZES.get(m_val.group(1), (4, True))[0]
                    continue
                m_const = _RE_ENUM_CONST.match(line)
                if m_const:
                    cur_consts.append((m_const.group(1), int(m_const.group(2), 0)))

    return {
        "enums_parsed": enums_parsed,
        "enums_added": enums_added,
        "enums_failed": enums_failed,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_addresses(script_json_path: str) -> dict[str, object]:
    t0 = time.monotonic()
    image_base = idaapi.get_imagebase()
    data = _load_script_json(script_json_path)
    addresses = data.get("Addresses", [])
    created = 0
    failed = 0
    for i in range(len(addresses) - 1):
        start = image_base + addresses[i]
        end = image_base + addresses[i + 1]
        if _make_function(start, end):
            created += 1
        else:
            failed += 1
    return {
        "total": max(0, len(addresses) - 1),
        "created": created,
        "failed": failed,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_methods(script_json_path: str, start_idx: int, end_idx: int) -> dict[str, object]:
    t0 = time.monotonic()
    image_base = idaapi.get_imagebase()
    data = _load_script_json(script_json_path)
    methods = data.get("ScriptMethod", [])
    slice_methods = methods[start_idx:end_idx]

    idati = ida_typeinf.get_idati()
    named = 0
    typed = 0
    type_failed = 0
    tif = ida_typeinf.tinfo_t()

    for m in slice_methods:
        addr = image_base + m["Address"]
        if _set_name(addr, m["Name"]):
            named += 1
        sig = m.get("Signature")
        if sig:
            if not sig.endswith(";"):
                sig += ";"
            tif.clear()
            if ida_typeinf.parse_decl(tif, idati, sig, ida_typeinf.PT_SIL) is not None:
                if ida_typeinf.apply_tinfo(addr, tif, ida_typeinf.TINFO_DEFINITE):
                    typed += 1
                else:
                    type_failed += 1
            else:
                type_failed += 1

    return {
        "range": [start_idx, min(end_idx, len(methods))],
        "total_methods": len(methods),
        "named": named,
        "typed": typed,
        "type_failed": type_failed,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_strings_and_metadata(script_json_path: str) -> dict[str, object]:
    t0 = time.monotonic()
    image_base = idaapi.get_imagebase()
    data = _load_script_json(script_json_path)
    idati = ida_typeinf.get_idati()
    tif = ida_typeinf.tinfo_t()

    str_tif = ida_typeinf.tinfo_t()
    has_str_tif = ida_typeinf.parse_decl(str_tif, idati, "System_String_o *;", ida_typeinf.PT_SIL) is not None

    mi_tif = ida_typeinf.tinfo_t()
    has_mi_tif = ida_typeinf.parse_decl(mi_tif, idati, "const MethodInfo *;", ida_typeinf.PT_SIL) is not None

    strings_ok = 0
    strings_typed = 0
    for idx, s in enumerate(data.get("ScriptString", []), 1):
        addr = image_base + s["Address"]
        val = s.get("Value", "")
        if len(val) > 512:
            val = val[:512] + "..."
        idc.set_name(addr, f"StringLiteral_{idx}", ida_name.SN_NOWARN)
        idc.set_cmt(addr, val, 1)
        if has_str_tif and ida_typeinf.apply_tinfo(addr, str_tif, ida_typeinf.TINFO_DEFINITE):
            strings_typed += 1
        strings_ok += 1

    meta_named = 0
    meta_typed = 0
    meta_type_failed = 0
    for md in data.get("ScriptMetadata", []):
        addr = image_base + md["Address"]
        name = md["Name"]
        if _set_name(addr, name):
            meta_named += 1
        idc.set_cmt(addr, name, 1)
        sig = md.get("Signature")
        if sig:
            if not sig.endswith(";"):
                sig += ";"
            tif.clear()
            if ida_typeinf.parse_decl(tif, idati, sig, ida_typeinf.PT_SIL) is not None:
                if ida_typeinf.apply_tinfo(addr, tif, ida_typeinf.TINFO_DEFINITE):
                    meta_typed += 1
                else:
                    meta_type_failed += 1
            else:
                meta_type_failed += 1

    meta_methods = 0
    meta_methods_typed = 0
    meta_methods_xrefs = 0
    for mm in data.get("ScriptMetadataMethod", []):
        addr = image_base + mm["Address"]
        name = mm["Name"]
        method_rva = mm.get("MethodAddress", 0)
        _set_name(addr, name)
        idc.set_cmt(addr, name, 1)
        if has_mi_tif and ida_typeinf.apply_tinfo(addr, mi_tif, ida_typeinf.TINFO_DEFINITE):
            meta_methods_typed += 1
        if method_rva > 0:
            method_addr = image_base + method_rva
            idc.set_cmt(addr, f"{method_addr:X}", 0)
            if ida_xref.add_dref(addr, method_addr, ida_xref.dr_O):
                meta_methods_xrefs += 1
        else:
            ida_xref.del_dref(addr, image_base)
        meta_methods += 1

    return {
        "strings": strings_ok,
        "strings_typed": strings_typed,
        "metadata_named": meta_named,
        "metadata_typed": meta_typed,
        "metadata_type_failed": meta_type_failed,
        "metadata_methods": meta_methods,
        "metadata_methods_typed": meta_methods_typed,
        "metadata_methods_xrefs": meta_methods_xrefs,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_pdata_functions() -> dict[str, object]:
    t0 = time.monotonic()
    seg = ida_segment.get_segm_by_name(".pdata")
    if seg is None:
        return {"pdata_found": False, "elapsed_sec": 0.0}

    image_base = idaapi.get_imagebase()
    total = 0
    already = 0
    created = 0
    failed = 0

    ea = seg.start_ea
    while ea + 12 <= seg.end_ea:
        begin_rva = ida_bytes.get_dword(ea)
        end_rva = ida_bytes.get_dword(ea + 4)
        ea += 12
        if begin_rva == 0 or end_rva <= begin_rva:
            continue
        total += 1
        start = image_base + begin_rva
        end = image_base + end_rva
        if ida_funcs.get_func(start) is not None:
            already += 1
            continue
        if _make_function(start, end):
            created += 1
        else:
            failed += 1

    return {
        "pdata_found": True,
        "total": total,
        "already": already,
        "created": created,
        "failed": failed,
        "elapsed_sec": round(time.monotonic() - t0, 2),
    }


def phase_finish() -> dict[str, object]:
    t0 = time.monotonic()
    ida_auto.enable_auto(True)
    ida_auto.auto_wait()
    _STATE.clear()
    return {"elapsed_sec": round(time.monotonic() - t0, 2)}
