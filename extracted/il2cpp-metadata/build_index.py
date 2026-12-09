#!/usr/bin/env python3
"""Build il2cpp.sqlite from Il2CppDumper outputs (script.json, stringliteral.json, dump.cs)."""

from __future__ import annotations

import argparse
import bisect
import json
import os
import re
import sqlite3
import tempfile
from pathlib import Path

IMAGE_BASE = 0x180000000

RE_IMAGE = re.compile(r"^// Image (\d+): (.+?) - (\d+)\s*$")
RE_NAMESPACE = re.compile(r"^// Namespace: (.*)$")
RE_TYPEDEF = re.compile(r"^(.+?)\s*// TypeDefIndex: (\d+)\s*$")
RE_TYPE_KIND = re.compile(
    r"\b(class|struct|enum|interface)\s+([^\s:{<]+(?:<[^>]+>)?(?:\.[^\s:{<]+(?:<[^>]+>)?)*)"
)
RE_RVA = re.compile(
    r"^\t// RVA: (-?0x[0-9A-Fa-f]+|-?\d+) Offset: (-?0x[0-9A-Fa-f]+|-?\d+)(?: VA: (0x[0-9A-Fa-f]+))?(?: Slot: (\d+))?\s*$"
)
RE_FIELD = re.compile(r"^\t([^/].*?);\s*(?://\s*(0x[0-9A-Fa-f]+))?\s*$")


def parse_int_auto(text: str | None) -> int | None:
    if text is None:
        return None
    val = int(text, 0)
    return None if val < 0 else val


def parse_dump_cs(path: Path, image_base: int) -> tuple[list[tuple], list[tuple], list[tuple], list[tuple]]:
    images: list[tuple[int, str, int]] = []
    image_starts: list[int] = []
    image_names: list[str] = []

    types: list[tuple] = []
    fields: list[tuple] = []
    methods: list[tuple] = []

    current_ns = ""
    current_type_id = 0
    in_fields = False
    in_methods = False
    pending_rva: tuple[int | None, int | None, int | None, int | None] | None = None

    with path.open("r", encoding="utf-8", errors="replace") as f:
        for lineno, raw in enumerate(f, 1):
            line = raw.rstrip("\r\n")

            if not line:
                continue

            m_img = RE_IMAGE.match(line)
            if m_img:
                idx = int(m_img.group(1))
                name = m_img.group(2)
                start_td = int(m_img.group(3))
                images.append((idx, name, start_td))
                image_starts.append(start_td)
                image_names.append(name)
                continue

            m_ns = RE_NAMESPACE.match(line)
            if m_ns:
                current_ns = m_ns.group(1).strip()
                continue

            if not line.startswith("\t"):
                if line == "{":
                    continue
                if line == "}":
                    current_type_id = 0
                    in_fields = False
                    in_methods = False
                    pending_rva = None
                    continue

                m_td = RE_TYPEDEF.match(line)
                if m_td:
                    decl = m_td.group(1).strip()
                    td_idx = int(m_td.group(2))
                    m_kind = RE_TYPE_KIND.search(decl)
                    kind = m_kind.group(1) if m_kind else ""
                    tname = m_kind.group(2) if m_kind else decl

                    img_pos = bisect.bisect_right(image_starts, td_idx) - 1
                    img_name = image_names[img_pos] if img_pos >= 0 else ""

                    current_type_id = len(types) + 1
                    types.append((current_type_id, td_idx, img_name, current_ns, kind, tname, decl, lineno))
                    in_fields = False
                    in_methods = False
                    pending_rva = None
                    continue

            if current_type_id == 0:
                continue

            stripped = line.strip()
            if stripped == "// Fields":
                in_fields = True
                in_methods = False
                pending_rva = None
                continue
            if stripped in ("// Methods", "// Properties"):
                in_fields = False
                in_methods = stripped == "// Methods"
                pending_rva = None
                continue

            m_rva = RE_RVA.match(line)
            if m_rva:
                rva = parse_int_auto(m_rva.group(1))
                foff = parse_int_auto(m_rva.group(2))
                va = parse_int_auto(m_rva.group(3))
                if va is None and rva is not None:
                    va = image_base + rva
                slot = int(m_rva.group(4)) if m_rva.group(4) is not None else None
                pending_rva = (rva, foff, va, slot)
                continue

            if pending_rva is not None and line.startswith("\t") and not stripped.startswith("//") and not stripped.startswith("["):
                rva, foff, va, slot = pending_rva
                decl = stripped.removesuffix(" { }").strip()
                rva_hex = f"0x{rva:X}" if rva is not None else None
                va_hex = f"0x{va:X}" if va is not None else None
                methods.append((current_type_id, rva, rva_hex, foff, va, va_hex, slot, decl, lineno))
                pending_rva = None
                continue

            if in_fields:
                m_fld = RE_FIELD.match(line)
                if m_fld:
                    decl = m_fld.group(1).strip()
                    off_hex = m_fld.group(2)
                    off_val = int(off_hex, 16) if off_hex else None
                    # Split "... <type> <name>" or "... <name> = <val>"
                    lhs = decl.split("=", 1)[0].strip()
                    parts = lhs.rsplit(None, 1)
                    if len(parts) == 2:
                        ftype, fname = parts[0], parts[1]
                    else:
                        ftype, fname = "", lhs
                    tokens = ftype.split()
                    is_static = 1 if "static" in tokens else 0
                    is_const = 1 if "const" in tokens else 0
                    fields.append((current_type_id, fname, ftype, off_val, off_hex, is_static, is_const, decl, lineno))

    return images, types, fields, methods


def build_sqlite(data_dir: Path, out_path: Path) -> dict[str, int]:
    script_json_path = data_dir / "script.json"
    dump_cs_path = data_dir / "dump.cs"
    stringliteral_path = data_dir / "stringliteral.json"

    for required in (script_json_path, dump_cs_path):
        if not required.is_file():
            raise FileNotFoundError(f"Missing required input: {required}")

    with script_json_path.open("r", encoding="utf-8") as f:
        script_data = json.load(f)

    # Detect image base from first VA in dump.cs if available.
    image_base = IMAGE_BASE
    with dump_cs_path.open("r", encoding="utf-8", errors="replace") as f:
        for line in f:
            m = RE_RVA.match(line.rstrip("\r\n"))
            if m and m.group(1) and m.group(3):
                rva = parse_int_auto(m.group(1))
                va = parse_int_auto(m.group(3))
                if rva is not None and va is not None and va > rva:
                    image_base = va - rva
                    break

    images, types, fields, dump_methods = parse_dump_cs(dump_cs_path, image_base)

    script_methods = script_data.get("ScriptMethod", [])
    script_strings = script_data.get("ScriptString", [])
    script_metadata = script_data.get("ScriptMetadata", [])
    script_metadata_methods = script_data.get("ScriptMetadataMethod", [])
    addresses = script_data.get("Addresses", [])

    if not script_strings and stringliteral_path.is_file():
        with stringliteral_path.open("r", encoding="utf-8") as f:
            raw_sl = json.load(f)
        script_strings = [
            {"Address": int(item["address"], 16), "Value": item["value"]}
            for item in raw_sl
        ]

    # Map start_rva -> primary name for function_ranges
    rva_to_name: dict[int, str] = {}
    for m in script_methods:
        rva_to_name.setdefault(int(m["Address"]), m["Name"])

    fd, tmp_name = tempfile.mkstemp(prefix=".il2cpp.", suffix=".sqlite", dir=str(out_path.parent))
    os.close(fd)
    tmp_path = Path(tmp_name)

    try:
        conn = sqlite3.connect(str(tmp_path))
        conn.execute("PRAGMA journal_mode = OFF")
        conn.execute("PRAGMA synchronous = OFF")
        conn.execute("PRAGMA temp_store = MEMORY")

        conn.executescript(
            """
            CREATE TABLE meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );

            CREATE TABLE images (
                image_index INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                start_typedef INTEGER NOT NULL
            );

            CREATE TABLE types (
                id INTEGER PRIMARY KEY,
                typedef_index INTEGER UNIQUE NOT NULL,
                image TEXT NOT NULL,
                namespace TEXT NOT NULL,
                kind TEXT NOT NULL,
                name TEXT NOT NULL,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );

            CREATE TABLE fields (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                type_id INTEGER NOT NULL,
                name TEXT NOT NULL,
                type_name TEXT NOT NULL,
                offset INTEGER,
                offset_hex TEXT,
                is_static INTEGER NOT NULL,
                is_const INTEGER NOT NULL,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );

            CREATE TABLE dump_methods (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                type_id INTEGER NOT NULL,
                rva INTEGER,
                rva_hex TEXT,
                file_offset INTEGER,
                va INTEGER,
                va_hex TEXT,
                slot INTEGER,
                declaration TEXT NOT NULL,
                dump_line INTEGER NOT NULL
            );

            CREATE TABLE script_methods (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                rva INTEGER NOT NULL,
                rva_hex TEXT NOT NULL,
                va INTEGER NOT NULL,
                va_hex TEXT NOT NULL,
                name TEXT NOT NULL,
                signature TEXT NOT NULL,
                type_signature TEXT NOT NULL
            );

            CREATE TABLE function_ranges (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                start_rva INTEGER NOT NULL,
                end_rva INTEGER NOT NULL,
                start_va INTEGER NOT NULL,
                end_va INTEGER NOT NULL,
                name TEXT
            );

            CREATE TABLE strings (
                id INTEGER PRIMARY KEY,
                rva INTEGER NOT NULL,
                rva_hex TEXT NOT NULL,
                va INTEGER NOT NULL,
                va_hex TEXT NOT NULL,
                value TEXT NOT NULL
            );

            CREATE TABLE script_metadata (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                rva INTEGER NOT NULL,
                rva_hex TEXT NOT NULL,
                va INTEGER NOT NULL,
                va_hex TEXT NOT NULL,
                name TEXT NOT NULL,
                signature TEXT
            );

            CREATE TABLE script_metadata_methods (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                rva INTEGER NOT NULL,
                rva_hex TEXT NOT NULL,
                va INTEGER NOT NULL,
                va_hex TEXT NOT NULL,
                name TEXT NOT NULL,
                method_rva INTEGER NOT NULL,
                method_va INTEGER NOT NULL
            );
            """
        )

        conn.executemany("INSERT INTO images VALUES (?, ?, ?)", images)
        conn.executemany("INSERT INTO types VALUES (?, ?, ?, ?, ?, ?, ?, ?)", types)
        conn.executemany(
            "INSERT INTO fields (type_id, name, type_name, offset, offset_hex, is_static, is_const, declaration, dump_line) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)",
            fields,
        )
        conn.executemany(
            "INSERT INTO dump_methods (type_id, rva, rva_hex, file_offset, va, va_hex, slot, declaration, dump_line) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)",
            dump_methods,
        )

        conn.executemany(
            "INSERT INTO script_methods (rva, rva_hex, va, va_hex, name, signature, type_signature) VALUES (?, ?, ?, ?, ?, ?, ?)",
            (
                (
                    int(m["Address"]),
                    f"0x{int(m['Address']):X}",
                    image_base + int(m["Address"]),
                    f"0x{image_base + int(m['Address']):X}",
                    m["Name"],
                    m.get("Signature", ""),
                    m.get("TypeSignature", ""),
                )
                for m in script_methods
            ),
        )

        if len(addresses) >= 2:
            conn.executemany(
                "INSERT INTO function_ranges (start_rva, end_rva, start_va, end_va, name) VALUES (?, ?, ?, ?, ?)",
                (
                    (
                        int(addresses[i]),
                        int(addresses[i + 1]),
                        image_base + int(addresses[i]),
                        image_base + int(addresses[i + 1]),
                        rva_to_name.get(int(addresses[i])),
                    )
                    for i in range(len(addresses) - 1)
                ),
            )

        conn.executemany(
            "INSERT INTO strings (id, rva, rva_hex, va, va_hex, value) VALUES (?, ?, ?, ?, ?, ?)",
            (
                (
                    idx,
                    int(s["Address"]),
                    f"0x{int(s['Address']):X}",
                    image_base + int(s["Address"]),
                    f"0x{image_base + int(s['Address']):X}",
                    s["Value"],
                )
                for idx, s in enumerate(script_strings, 1)
            ),
        )

        conn.executemany(
            "INSERT INTO script_metadata (rva, rva_hex, va, va_hex, name, signature) VALUES (?, ?, ?, ?, ?, ?)",
            (
                (
                    int(md["Address"]),
                    f"0x{int(md['Address']):X}",
                    image_base + int(md["Address"]),
                    f"0x{image_base + int(md['Address']):X}",
                    md["Name"],
                    md.get("Signature"),
                )
                for md in script_metadata
            ),
        )

        conn.executemany(
            "INSERT INTO script_metadata_methods (rva, rva_hex, va, va_hex, name, method_rva, method_va) VALUES (?, ?, ?, ?, ?, ?, ?)",
            (
                (
                    int(mm["Address"]),
                    f"0x{int(mm['Address']):X}",
                    image_base + int(mm["Address"]),
                    f"0x{image_base + int(mm['Address']):X}",
                    mm["Name"],
                    int(mm["MethodAddress"]),
                    image_base + int(mm["MethodAddress"]),
                )
                for mm in script_metadata_methods
            ),
        )

        conn.executescript(
            """
            CREATE INDEX idx_types_ns_name ON types(namespace, name);
            CREATE INDEX idx_types_name ON types(name);
            CREATE INDEX idx_fields_type_id ON fields(type_id);
            CREATE INDEX idx_fields_name ON fields(name);
            CREATE INDEX idx_dump_methods_type_id ON dump_methods(type_id);
            CREATE INDEX idx_dump_methods_rva ON dump_methods(rva);
            CREATE INDEX idx_script_methods_rva ON script_methods(rva);
            CREATE INDEX idx_script_methods_va ON script_methods(va);
            CREATE INDEX idx_script_methods_name ON script_methods(name);
            CREATE INDEX idx_function_ranges_rva ON function_ranges(start_rva, end_rva);
            CREATE INDEX idx_function_ranges_va ON function_ranges(start_va, end_va);
            CREATE INDEX idx_strings_rva ON strings(rva);
            CREATE INDEX idx_script_metadata_rva ON script_metadata(rva);
            CREATE INDEX idx_script_metadata_name ON script_metadata(name);
            CREATE INDEX idx_script_metadata_methods_rva ON script_metadata_methods(rva);
            CREATE INDEX idx_script_metadata_methods_mrva ON script_metadata_methods(method_rva);

            CREATE VIRTUAL TABLE fts_types USING fts5(namespace, name, declaration, content='types', content_rowid='id');
            INSERT INTO fts_types(fts_types) VALUES ('rebuild');

            CREATE VIRTUAL TABLE fts_script_methods USING fts5(name, signature, content='script_methods', content_rowid='id');
            INSERT INTO fts_script_methods(fts_script_methods) VALUES ('rebuild');

            CREATE VIRTUAL TABLE fts_dump_methods USING fts5(declaration, content='dump_methods', content_rowid='id');
            INSERT INTO fts_dump_methods(fts_dump_methods) VALUES ('rebuild');

            CREATE VIRTUAL TABLE fts_strings USING fts5(value, content='strings', content_rowid='id');
            INSERT INTO fts_strings(fts_strings) VALUES ('rebuild');
            """
        )

        counts = {
            "images": len(images),
            "types": len(types),
            "fields": len(fields),
            "dump_methods": len(dump_methods),
            "script_methods": len(script_methods),
            "function_ranges": max(0, len(addresses) - 1),
            "strings": len(script_strings),
            "script_metadata": len(script_metadata),
            "script_metadata_methods": len(script_metadata_methods),
        }

        conn.executemany(
            "INSERT INTO meta (key, value) VALUES (?, ?)",
            [
                ("image_base", str(image_base)),
                ("image_base_hex", f"0x{image_base:X}"),
                *((f"count_{k}", str(v)) for k, v in counts.items()),
            ],
        )

        conn.commit()
        conn.close()
        os.replace(tmp_path, out_path)
        return counts
    except Exception:
        if tmp_path.exists():
            tmp_path.unlink()
        raise


def main() -> None:
    default_dir = Path(__file__).resolve().parent / "output"
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "data_dir",
        nargs="?",
        type=Path,
        default=default_dir,
        help="Directory containing script.json, stringliteral.json, and dump.cs (default: ./output)",
    )
    parser.add_argument(
        "-o",
        "--output",
        type=Path,
        default=None,
        help="Output SQLite path (default: <data_dir>/il2cpp.sqlite)",
    )
    args = parser.parse_args()
    data_dir = args.data_dir.resolve()
    out_path = (args.output or (data_dir / "il2cpp.sqlite")).resolve()
    counts = build_sqlite(data_dir, out_path)
    print(f"Built {out_path} ({out_path.stat().st_size / (1024 * 1024):.1f} MiB): {counts}")


if __name__ == "__main__":
    main()
