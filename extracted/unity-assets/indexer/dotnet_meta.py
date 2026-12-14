"""Resolve Unity m_Script references for .cs scripts and Plugins/*.dll assemblies."""

from __future__ import annotations

import re
import sqlite3
import struct
from collections import defaultdict
from pathlib import Path

RE_NS = re.compile(r"^\s*namespace\s+([A-Za-z0-9_.]+)", re.M)
RE_TYPE = re.compile(
    r"^\s*(?:(?:public|internal|private|protected|abstract|sealed|static|partial|new|unsafe|readonly|ref)\s+)*(?:class|struct)\s+([A-Za-z0-9_]+)",
    re.M,
)


def md4(data: bytes) -> bytes:
    """Compute MD4 digest in pure Python (OpenSSL 3 disables MD4 by default)."""

    def lrot(x: int, n: int) -> int:
        return ((x << n) | (x >> (32 - n))) & 0xFFFFFFFF

    msg = bytearray(data)
    orig_len = len(msg) * 8
    msg.append(0x80)
    while len(msg) % 64 != 56:
        msg.append(0)
    msg += struct.pack("<Q", orig_len)

    a0, b0, c0, d0 = 0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476
    idx2 = (0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15)
    idx3 = (0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15)

    for i in range(0, len(msg), 64):
        x = struct.unpack("<16I", msg[i : i + 64])
        a, b, c, d = a0, b0, c0, d0
        for k in range(16):
            s = (3, 7, 11, 19)[k % 4]
            if k % 4 == 0:
                a = lrot((a + ((b & c) | (~b & d)) + x[k]) & 0xFFFFFFFF, s)
            elif k % 4 == 1:
                d = lrot((d + ((a & b) | (~a & c)) + x[k]) & 0xFFFFFFFF, s)
            elif k % 4 == 2:
                c = lrot((c + ((d & a) | (~d & b)) + x[k]) & 0xFFFFFFFF, s)
            else:
                b = lrot((b + ((c & d) | (~c & a)) + x[k]) & 0xFFFFFFFF, s)
        for k in range(16):
            s = (3, 5, 9, 13)[k % 4]
            xk = x[idx2[k]]
            if k % 4 == 0:
                a = lrot((a + ((b & c) | (b & d) | (c & d)) + xk + 0x5A827999) & 0xFFFFFFFF, s)
            elif k % 4 == 1:
                d = lrot((d + ((a & b) | (a & c) | (b & c)) + xk + 0x5A827999) & 0xFFFFFFFF, s)
            elif k % 4 == 2:
                c = lrot((c + ((d & a) | (d & b) | (a & b)) + xk + 0x5A827999) & 0xFFFFFFFF, s)
            else:
                b = lrot((b + ((c & d) | (c & a) | (d & a)) + xk + 0x5A827999) & 0xFFFFFFFF, s)
        for k in range(16):
            s = (3, 9, 11, 15)[k % 4]
            xk = x[idx3[k]]
            if k % 4 == 0:
                a = lrot((a + (b ^ c ^ d) + xk + 0x6ED9EBA1) & 0xFFFFFFFF, s)
            elif k % 4 == 1:
                d = lrot((d + (a ^ b ^ c) + xk + 0x6ED9EBA1) & 0xFFFFFFFF, s)
            elif k % 4 == 2:
                c = lrot((c + (d ^ a ^ b) + xk + 0x6ED9EBA1) & 0xFFFFFFFF, s)
            else:
                b = lrot((b + (c ^ d ^ a) + xk + 0x6ED9EBA1) & 0xFFFFFFFF, s)
        a0 = (a0 + a) & 0xFFFFFFFF
        b0 = (b0 + b) & 0xFFFFFFFF
        c0 = (c0 + c) & 0xFFFFFFFF
        d0 = (d0 + d) & 0xFFFFFFFF

    return struct.pack("<4I", a0, b0, c0, d0)


def unity_dll_file_id(namespace: str, class_name: str) -> int:
    """Compute Unity MonoScript fileID from (namespace, class_name) via MD4."""
    digest = md4(b"s\x00\x00\x00" + namespace.encode("utf-8") + class_name.encode("utf-8"))
    return struct.unpack("<i", digest[:4])[0]


def read_dotnet_typedefs(dll_path: Path) -> list[tuple[str, str]]:
    """Read (namespace, type_name) rows from a .NET assembly's #~ TypeDef table."""
    data = dll_path.read_bytes()
    if len(data) < 0x40 or data[:2] != b"MZ":
        return []
    pe_off = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe_off : pe_off + 4] != b"PE\x00\x00":
        return []
    num_sec = struct.unpack_from("<H", data, pe_off + 6)[0]
    opt_sz = struct.unpack_from("<H", data, pe_off + 20)[0]
    magic = struct.unpack_from("<H", data, pe_off + 24)[0]
    dd_off = pe_off + 24 + (96 if magic == 0x10B else 112)
    com_rva = struct.unpack_from("<I", data, dd_off + 14 * 8)[0]
    if not com_rva:
        return []

    sec_off = pe_off + 24 + opt_sz
    secs = []
    for i in range(num_sec):
        vsz, va, rsz, rptr = struct.unpack_from("<4I", data, sec_off + i * 40 + 8)
        secs.append((va, max(vsz, rsz), rptr))

    def rva2off(rva: int) -> int:
        for va, sz, rptr in secs:
            if va <= rva < va + sz:
                return rptr + (rva - va)
        raise ValueError(f"RVA out of range: {rva:#x}")

    meta_rva = struct.unpack_from("<I", data, rva2off(com_rva) + 8)[0]
    meta_off = rva2off(meta_rva)
    if data[meta_off : meta_off + 4] != b"BSJB":
        return []
    ver_len = struct.unpack_from("<I", data, meta_off + 12)[0]
    pos = meta_off + 16 + ver_len + 2
    n_streams = struct.unpack_from("<H", data, pos)[0]
    pos += 2
    streams: dict[str, tuple[int, int]] = {}
    for _ in range(n_streams):
        soff, ssz = struct.unpack_from("<2I", data, pos)
        pos += 8
        end = data.index(b"\x00", pos)
        sname = data[pos:end].decode("ascii", errors="replace")
        pos = ((end + 1) + 3) & ~3
        streams[sname] = (meta_off + soff, ssz)

    if "#Strings" not in streams or "#~" not in streams:
        return []
    str_off, _ = streams["#Strings"]

    def get_str(idx: int) -> str:
        if idx == 0:
            return ""
        end = data.index(b"\x00", str_off + idx)
        return data[str_off + idx : end].decode("utf-8", errors="replace")

    t_off, _ = streams["#~"]
    heap_sizes = data[t_off + 6]
    str_idx_sz = 4 if (heap_sizes & 1) else 2
    guid_idx_sz = 4 if (heap_sizes & 2) else 2
    valid_mask = struct.unpack_from("<Q", data, t_off + 8)[0]
    p = t_off + 24
    counts: dict[int, int] = {}
    for tid in range(64):
        if (valid_mask >> tid) & 1:
            counts[tid] = struct.unpack_from("<I", data, p)[0]
            p += 4

    def coded_sz(tag_bits: int, tids: list[int]) -> int:
        limit = 1 << (16 - tag_bits)
        return 4 if any(counts.get(t, 0) >= limit for t in tids) else 2

    def tbl_sz(tid: int) -> int:
        return 4 if counts.get(tid, 0) >= 65536 else 2

    if 0 in counts:
        p += counts[0] * (2 + str_idx_sz + 3 * guid_idx_sz)
    if 1 in counts:
        p += counts[1] * (coded_sz(2, [0, 1, 0x1A, 0x23]) + 2 * str_idx_sz)

    result: list[tuple[str, str]] = []
    if 2 in counts:
        ext_sz = coded_sz(2, [2, 1, 0x1B])
        row_sz = 4 + 2 * str_idx_sz + ext_sz + tbl_sz(4) + tbl_sz(6)
        fmt = "<I" if str_idx_sz == 4 else "<H"
        for i in range(counts[2]):
            rp = p + i * row_sz + 4
            name_i = struct.unpack_from(fmt, data, rp)[0]
            ns_i = struct.unpack_from(fmt, data, rp + str_idx_sz)[0]
            result.append((get_str(ns_i), get_str(name_i)))
    return result


def collect_scripts(
    up_root: Path,
    meta_guids: dict[str, str],
    il2cpp_db: Path | None,
) -> tuple[list[tuple[str, int, str, str, str, str, str]], dict[tuple[str, int], str]]:
    """Build script rows and (guid, file_id) -> full_name lookup for .cs and Plugins/*.dll."""
    rows: list[tuple[str, int, str, str, str, str, str]] = []
    lookup: dict[tuple[str, int], str] = {}

    scripts_dir = up_root / "Assets" / "Scripts"
    if scripts_dir.is_dir():
        seen_cs_guids: set[str] = set()
        for cs in sorted(scripts_dir.rglob("*.cs")):
            rel = cs.relative_to(up_root).as_posix()
            guid = meta_guids.get(rel)
            if not guid or guid in seen_cs_guids:
                continue
            seen_cs_guids.add(guid)
            asm = cs.relative_to(scripts_dir).parts[0]
            txt = cs.read_text(encoding="utf-8", errors="replace")
            m_ns = RE_NS.search(txt)
            ns = m_ns.group(1) if m_ns else ""
            m_ty = RE_TYPE.search(txt)
            cls = m_ty.group(1) if m_ty else cs.stem
            full = f"{ns}.{cls}" if ns else cls
            rows.append((guid, 11500000, asm, ns, cls, full, rel))
            lookup[(guid, 11500000)] = full

    il2cpp_types: dict[str, list[tuple[str, str]]] = defaultdict(list)
    if il2cpp_db and il2cpp_db.is_file():
        iconn = sqlite3.connect(f"file:{il2cpp_db}?mode=ro", uri=True)
        try:
            for img, ns, name in iconn.execute("SELECT image, namespace, name FROM types"):
                il2cpp_types[img].append((ns, name))
        finally:
            iconn.close()

    plugins_dir = up_root / "Assets" / "Plugins"
    if plugins_dir.is_dir():
        for dll in sorted(plugins_dir.rglob("*.dll")):
            rel = dll.relative_to(up_root).as_posix()
            guid = meta_guids.get(rel)
            if not guid:
                continue
            asm = dll.stem
            type_list = il2cpp_types.get(dll.name) or read_dotnet_typedefs(dll)
            seen_fids: set[int] = set()
            for ns, name in type_list:
                if not name or name.startswith("<"):
                    continue
                fid = unity_dll_file_id(ns, name)
                if fid in seen_fids:
                    continue
                seen_fids.add(fid)
                full = f"{ns}.{name}" if ns else name
                rows.append((guid, fid, asm, ns, name, full, rel))
                lookup[(guid, fid)] = full

    return rows, lookup
