"""Parse Unity YAML scenes/prefabs/assets, resolve hierarchy paths, and compact bodies."""

from __future__ import annotations

import re
from pathlib import Path

NOISE_COMPONENT_TYPES = {
    "GameObject",
    "Transform",
    "RectTransform",
    "ParticleSystem",
    "ParticleSystemRenderer",
    "MeshFilter",
    "MeshRenderer",
    "LODGroup",
    "BoxCollider",
    "MeshCollider",
    "SphereCollider",
    "CapsuleCollider",
    "CanvasRenderer",
    "LightingDataAsset",
    "LightProbes",
    "Avatar",
}

TRUNCATED_SUBBLOCKS = {
    "idRef",
    "_Keys",
    "_Values",
    "prefabs",
    "m_GlyphTable",
    "m_CharacterTable",
    "m_UsedGlyphRects",
    "m_FreeGlyphRects",
    "m_GlyphInfoList",
}

RE_DOC_HEADER = re.compile(r"^--- !u!(-?\d+) &(-?\d+)\s*$")
RE_REF = re.compile(r"\{fileID:\s*(-?\d+),\s*guid:\s*([0-9a-f]{32}),\s*type:\s*(\d+)\}")
RE_LOCAL_FID = re.compile(r"\{fileID:\s*(-?\d+)\}")
RE_KV_LINE = re.compile(r"^(\s*)([A-Za-z0-9_.@-]+|-\s*[A-Za-z0-9_.@-]+)\s*:(.*)$")


def parse_scalar(val: str) -> str:
    val = val.strip()
    if len(val) >= 2 and ((val[0] == "'" and val[-1] == "'") or (val[0] == '"' and val[-1] == '"')):
        return val[1:-1]
    return val


def parse_yaml_documents(path: Path) -> list[dict]:
    docs: list[dict] = []
    cur: dict | None = None
    lines: list[str] = []

    with path.open("r", encoding="utf-8", errors="replace") as f:
        for lineno, raw in enumerate(f, 1):
            line = raw.rstrip("\r\n")
            if line.startswith("%"):
                continue
            m = RE_DOC_HEADER.match(line)
            if m:
                if cur is not None:
                    cur["line_end"] = lineno - 1
                    cur["lines"] = lines
                    docs.append(cur)
                cur = {
                    "class_id": int(m.group(1)),
                    "file_id": int(m.group(2)),
                    "line_start": lineno,
                    "line_end": lineno,
                }
                lines = []
                continue
            if cur is not None:
                lines.append(line)
        if cur is not None:
            cur["line_end"] = cur["line_start"] + len(lines)
            cur["lines"] = lines
            docs.append(cur)

    for doc in docs:
        unity_type = "Unknown"
        for l in doc["lines"]:
            if l and not l.startswith(" ") and ":" in l:
                unity_type = l.split(":", 1)[0].strip()
                break
        doc["unity_type"] = unity_type
    return docs


def extract_gameobject_fields(doc_lines: list[str]) -> tuple[str, int | None, str | None, int | None]:
    name = ""
    layer: int | None = None
    tag: str | None = None
    is_active: int | None = None
    for l in doc_lines:
        s = l.strip()
        if s.startswith("m_Name:"):
            name = parse_scalar(s.split(":", 1)[1])
        elif s.startswith("m_Layer:"):
            try:
                layer = int(s.split(":", 1)[1].strip())
            except ValueError:
                pass
        elif s.startswith("m_TagString:"):
            tag = parse_scalar(s.split(":", 1)[1])
        elif s.startswith("m_IsActive:"):
            try:
                is_active = int(s.split(":", 1)[1].strip())
            except ValueError:
                pass
    return name, layer, tag, is_active


def extract_transform_links(doc_lines: list[str]) -> tuple[int | None, int | None]:
    go_fid: int | None = None
    father_fid: int | None = None
    for l in doc_lines:
        s = l.strip()
        if s.startswith("m_GameObject:"):
            m = RE_LOCAL_FID.search(s)
            if m:
                go_fid = int(m.group(1))
        elif s.startswith("m_Father:"):
            m = RE_LOCAL_FID.search(s)
            if m:
                val = int(m.group(1))
                father_fid = val if val != 0 else None
    return go_fid, father_fid


def extract_component_meta(doc_lines: list[str]) -> tuple[int | None, str | None, int | None, str | None, int | None]:
    go_fid: int | None = None
    name: str | None = None
    enabled: int | None = None
    script_guid: str | None = None
    script_fid: int | None = None
    for l in doc_lines:
        s = l.strip()
        if go_fid is None and s.startswith("m_GameObject:"):
            m = RE_LOCAL_FID.search(s)
            if m:
                val = int(m.group(1))
                go_fid = val if val != 0 else None
        elif name is None and s.startswith("m_Name:"):
            v = parse_scalar(s.split(":", 1)[1])
            if v:
                name = v
        elif enabled is None and s.startswith("m_Enabled:"):
            try:
                enabled = int(s.split(":", 1)[1].strip())
            except ValueError:
                pass
        elif script_guid is None and s.startswith("m_Script:"):
            m = RE_REF.search(s)
            if m:
                script_fid = int(m.group(1))
                script_guid = m.group(2)
        if go_fid is not None and name is not None and enabled is not None and script_guid is not None:
            break
    return go_fid, name, enabled, script_guid, script_fid


def _extract_refs(doc_lines: list[str], is_es3: bool) -> list[tuple[str, str, int]]:
    refs: list[tuple[str, str, int]] = []
    key_stack: list[tuple[int, str]] = []
    skip_indent: int | None = None

    for l in doc_lines:
        stripped = l.lstrip(" ")
        indent = len(l) - len(stripped)
        if skip_indent is not None:
            if stripped and indent <= skip_indent and not stripped.startswith("-"):
                skip_indent = None
            else:
                continue

        mk = RE_KV_LINE.match(l)
        if mk:
            key = mk.group(2).lstrip("- ").strip()
            while key_stack and key_stack[-1][0] >= indent:
                key_stack.pop()
            key_stack.append((indent, key))
            if is_es3 and key in ("idRef", "_Keys", "_Values", "prefabs"):
                skip_indent = indent
                continue

        if "guid:" in l:
            field_path = ".".join(k for _, k in key_stack[-3:]) if key_stack else ""
            for mf in RE_REF.finditer(l):
                refs.append((field_path, mf.group(2), int(mf.group(1))))
    return refs


def compact_yaml_body(
    doc_lines: list[str],
    doc_line_start: int,
    unity_type: str,
    script_name: str | None,
) -> tuple[str | None, list[tuple[str, str, int]]]:
    """Return compacted yaml_body (None for noise types) and extracted (field, guid, file_id) refs."""
    is_es3 = script_name is not None and script_name.endswith("ES3ReferenceMgr")
    refs = _extract_refs(doc_lines, is_es3)
    if unity_type in NOISE_COMPONENT_TYPES:
        return None, refs

    out_lines: list[str] = []
    skip_indent: int | None = None
    skip_count = 0
    skip_start = 0
    block_indent: int | None = None
    block_start = 0
    block_lines: list[str] = []

    def flush_skip(end_line: int) -> None:
        nonlocal skip_indent, skip_count
        if skip_indent is not None and skip_count > 0:
            pad = " " * (skip_indent + 2)
            out_lines.append(f"{pad}# [truncated {skip_count} lines; see source lines {skip_start}..{end_line}]")
        skip_indent = None
        skip_count = 0

    def flush_block(end_line: int) -> None:
        nonlocal block_indent, block_lines
        if block_indent is None:
            return
        if len(block_lines) > 250:
            out_lines.extend(block_lines[:12])
            pad = " " * (block_indent + 2)
            out_lines.append(
                f"{pad}# [truncated {len(block_lines) - 12} lines; see source lines {block_start + 12}..{end_line}]"
            )
        else:
            out_lines.extend(block_lines)
        block_indent = None
        block_lines = []

    for offset, l in enumerate(doc_lines, 1):
        abs_line = doc_line_start + offset
        stripped = l.lstrip(" ")
        indent = len(l) - len(stripped)

        if skip_indent is not None:
            if not stripped or indent > skip_indent or (indent == skip_indent and stripped.startswith("-")):
                skip_count += 1
                continue
            flush_skip(abs_line - 1)

        if block_indent is not None:
            if not stripped or indent > block_indent or (indent == block_indent and stripped.startswith("-")):
                block_lines.append(l)
                continue
            flush_block(abs_line - 1)

        mk = RE_KV_LINE.match(l)
        if mk:
            key = mk.group(2).lstrip("- ").strip()
            rest = mk.group(3).strip()
            if (is_es3 and key in ("idRef", "_Keys", "_Values", "prefabs")) or (
                key in TRUNCATED_SUBBLOCKS and rest == ""
            ):
                out_lines.append(l)
                skip_indent = indent
                skip_count = 0
                skip_start = abs_line + 1
                continue
            if rest == "" and indent >= 2:
                out_lines.append(l)
                block_indent = indent
                block_start = abs_line + 1
                block_lines = []
                continue

        out_lines.append(l)

    end_abs = doc_line_start + len(doc_lines)
    flush_skip(end_abs)
    flush_block(end_abs)
    return "\n".join(out_lines), refs
