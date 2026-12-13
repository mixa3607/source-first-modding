"""Collectors for AssetRipper unity-project assets, YAML containers, and primary-content JSON."""

from __future__ import annotations

import json
import re
import sqlite3
from pathlib import Path

from .unity_yaml import (
    compact_yaml_body,
    extract_component_meta,
    extract_gameobject_fields,
    extract_transform_links,
    parse_yaml_documents,
)

BUILTIN_GUIDS = {
    "0000000000000000f000000000000000": "<unity-builtin-resources>",
    "0000000000000000e000000000000000": "<unity-builtin-extra>",
    "0000000000000000d000000000000000": "<unity-builtin-default>",
}

SKIP_ASSET_DIRS = {
    "Mesh",
    "TerrainData",
    "OcclusionCullingData",
    "NavMeshData",
    "LightProbes",
    "AnimationClip",
    "Texture2D",
    "AudioClip",
    "Cubemap",
    "Font",
    "StreamingAssets",
    "Scripts",
    "Plugins",
}

CONTAINER_EXTENSIONS = {
    ".unity": "scene",
    ".prefab": "prefab",
    ".mat": "material",
    ".rendertexture": "render_texture",
    ".controller": "controller",
    ".overridecontroller": "controller",
    ".lighting": "other_asset",
    ".mixer": "other_asset",
    ".terrainlayer": "other_asset",
    ".mask": "other_asset",
    ".flare": "other_asset",
    ".asset": "asset",
}

SETTINGS_CATEGORIES = {
    "AudioManager",
    "AudioMixerController",
    "AudioMixerGroupController",
    "AudioMixerSnapshotController",
    "BuildSettings",
    "DelayedCallManager",
    "EditorBuildSettings",
    "EditorSettings",
    "GraphicsSettings",
    "InputManager",
    "NavMeshProjectSettings",
    "Physics2DSettings",
    "PhysicsManager",
    "PlayerSettings",
    "QualitySettings",
    "RuntimeInitializeOnLoadManager",
    "ShaderNameRegistry",
    "StreamingManager",
    "TagManager",
    "TimeManager",
    "VFXManager",
}

RE_META_GUID = re.compile(r"^guid:\s*([0-9a-f]{32})\s*$", re.M)


def classify_asset(rel_path: str) -> str:
    parts = Path(rel_path).parts
    ext = Path(rel_path).suffix.lower()
    if parts and parts[0] == "ProjectSettings":
        return "settings"
    if len(parts) >= 2 and parts[0] == "Assets":
        top = parts[1]
        if ext == ".unity":
            return "scene"
        if ext == ".prefab":
            return "prefab"
        if ext == ".cs":
            return "script"
        if ext == ".dll" and top == "Plugins":
            return "plugin_dll"
        if ext == ".mat":
            return "material"
        if ext == ".rendertexture":
            return "render_texture"
        if ext == ".shader" or top == "ComputeShader":
            return "shader"
        if ext in (".controller", ".overridecontroller"):
            return "animator_controller"
        if ext == ".anim":
            return "animation"
        if ext in (".png", ".texture2d", ".jpg", ".tga", ".psd") or top in ("Texture2D", "Sprite", "Cubemap"):
            return "texture"
        if ext in (".ogg", ".wav", ".mp3") or top == "AudioClip":
            return "audio"
        if ext in (".ttf", ".otf") or top == "Font":
            return "font"
        if top == "MonoBehaviour":
            return "monobehaviour_asset"
        if top == "Mesh":
            return "mesh"
        if top in ("TerrainData", "TerrainLayer"):
            return "terrain"
        if top == "Resources":
            return "resource"
    return "other"


def is_indexed_container(rel_path: str) -> str | None:
    p = Path(rel_path)
    parts = p.parts
    ext = p.suffix.lower()
    if ext not in CONTAINER_EXTENSIONS:
        return None
    if parts[0] == "ProjectSettings":
        return "settings"
    if len(parts) >= 2 and parts[0] == "Assets":
        if parts[1] in SKIP_ASSET_DIRS:
            return None
        kind = CONTAINER_EXTENSIONS[ext]
        if kind == "asset":
            if parts[1] == "MonoBehaviour":
                return "monobehaviour_asset"
            if parts[1] == "Resources":
                return "resource_asset"
            return "other_asset"
        return kind
    return None


def collect_assets(up_root: Path) -> tuple[list[tuple[str | None, str, str, str, int]], dict[str, str], dict[str, str]]:
    meta_guids: dict[str, str] = {}
    raw_rows: list[tuple[str, str, str, int]] = []

    for top_name in ("Assets", "ProjectSettings"):
        top_dir = up_root / top_name
        if not top_dir.is_dir():
            continue
        for p in top_dir.rglob("*"):
            if not p.is_file():
                continue
            rel = p.relative_to(up_root).as_posix()
            if p.suffix.lower() == ".meta":
                m = RE_META_GUID.search(p.read_text(encoding="utf-8", errors="replace"))
                if m:
                    meta_guids[rel[:-5]] = m.group(1)
                continue
            raw_rows.append((rel, p.name, classify_asset(rel), p.stat().st_size))

    rows: list[tuple[str | None, str, str, str, int]] = []
    guid_to_path: dict[str, str] = {}
    seen_guids: set[str] = set()
    for rel, name, kind, sz in sorted(raw_rows, key=lambda r: r[0]):
        guid = meta_guids.get(rel)
        if guid is not None:
            if guid in seen_guids:
                guid = None
            else:
                seen_guids.add(guid)
                guid_to_path[guid] = rel
        rows.append((guid, rel, name, kind, sz))
    return rows, meta_guids, guid_to_path


def load_layers(pc_assets: Path) -> dict[int, str]:
    layers: dict[int, str] = {}
    tag_json = pc_assets / "TagManager" / "TagManager.json"
    if tag_json.is_file():
        tm = json.loads(tag_json.read_text(encoding="utf-8", errors="replace"))
        for idx, lname in enumerate(tm.get("m_Layers", [])):
            if lname:
                layers[idx] = lname
    return layers


def index_containers(
    conn: sqlite3.Connection,
    up_root: Path,
    asset_rows: list[tuple[str | None, str, str, str, int]],
    asset_id_by_path: dict[str, int],
    asset_id_by_guid: dict[str, int],
    guid_to_path: dict[str, str],
    script_lookup: dict[tuple[str, int], str],
    layer_names: dict[int, str],
) -> tuple[int, int, int, int]:
    container_count = go_total = comp_total = ref_total = 0

    for _, rel, _, _, _ in asset_rows:
        ckind = is_indexed_container(rel)
        if not ckind:
            continue
        docs = parse_yaml_documents(up_root / rel)
        if not docs:
            continue

        go_raw: dict[int, tuple[str, int | None, str | None, int | None, int]] = {}
        tr_to_go: dict[int, int] = {}
        tr_to_father: dict[int, int | None] = {}
        for doc in docs:
            ut = doc["unity_type"]
            if ut == "GameObject":
                name, layer, tag, active = extract_gameobject_fields(doc["lines"])
                go_raw[doc["file_id"]] = (name, layer, tag, active, doc["line_start"])
            elif ut in ("Transform", "RectTransform"):
                go_fid, father_fid = extract_transform_links(doc["lines"])
                if go_fid is not None:
                    tr_to_go[doc["file_id"]] = go_fid
                tr_to_father[doc["file_id"]] = father_fid

        go_parent_go = {
            go_fid: (tr_to_go.get(tr_to_father[tr_fid]) if tr_to_father.get(tr_fid) else None)
            for tr_fid, go_fid in tr_to_go.items()
        }
        hierarchy_cache: dict[int, str] = {}

        def get_hierarchy(go_fid: int) -> str:
            if go_fid in hierarchy_cache:
                return hierarchy_cache[go_fid]
            visited: set[int] = set()
            parts: list[str] = []
            cur: int | None = go_fid
            while cur is not None and cur in go_raw and cur not in visited:
                visited.add(cur)
                parts.append(go_raw[cur][0] or f"<{cur}>")
                cur = go_parent_go.get(cur)
            path_str = "/".join(reversed(parts))
            hierarchy_cache[go_fid] = path_str
            return path_str

        container_id = conn.execute(
            "INSERT INTO containers (asset_id, asset_path, kind, gameobject_count, component_count) VALUES (?, ?, ?, ?, ?)",
            (asset_id_by_path[rel], rel, ckind, len(go_raw), len(docs)),
        ).lastrowid
        assert container_id is not None
        container_count += 1

        go_id_by_fid: dict[int, int] = {}
        for go_fid, (gname, glayer, gtag, gactive, gline) in go_raw.items():
            lname = layer_names.get(glayer, "") if glayer is not None else None
            gid = conn.execute(
                """
                INSERT INTO gameobjects (container_id, file_id, name, parent_file_id, hierarchy_path, layer, layer_name, tag, is_active, line_start)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (container_id, go_fid, gname, go_parent_go.get(go_fid), get_hierarchy(go_fid), glayer, lname, gtag, gactive, gline),
            ).lastrowid
            assert gid is not None
            go_id_by_fid[go_fid] = gid
            go_total += 1

        pending_refs: list[tuple[int, int, str, str, int, int | None, str | None, str | None]] = []
        for doc in docs:
            ut = doc["unity_type"]
            fid = doc["file_id"]
            if ut == "GameObject":
                go_id = go_id_by_fid.get(fid)
                cname = go_raw[fid][0]
                enabled = sguid = sfid = sname = None
            else:
                go_fid, cname, enabled, sguid, sfid = extract_component_meta(doc["lines"])
                go_id = go_id_by_fid.get(go_fid) if go_fid is not None else None
                sname = script_lookup.get((sguid, sfid)) if (sguid and sfid is not None) else None
                if sname is None and sguid:
                    sname = guid_to_path.get(sguid)

            yaml_body, refs = compact_yaml_body(doc["lines"], doc["line_start"], ut, sname)
            comp_id = conn.execute(
                """
                INSERT INTO components (container_id, file_id, go_id, class_id, unity_type, script_guid, script_file_id, script_name, name, enabled, line_start, line_end, yaml_body)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
                """,
                (container_id, fid, go_id, doc["class_id"], ut, sguid, sfid, sname, cname, enabled, doc["line_start"], doc["line_end"], yaml_body),
            ).lastrowid
            assert comp_id is not None
            comp_total += 1

            for field_path, tguid, tfid in refs:
                pending_refs.append((
                    container_id,
                    comp_id,
                    field_path,
                    tguid,
                    tfid,
                    asset_id_by_guid.get(tguid),
                    guid_to_path.get(tguid) or BUILTIN_GUIDS.get(tguid),
                    script_lookup.get((tguid, tfid)),
                ))

        if pending_refs:
            conn.executemany(
                """
                INSERT INTO asset_refs (container_id, component_id, field_name, target_guid, target_file_id, target_asset_id, target_path, target_script_name)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                """,
                pending_refs,
            )
            ref_total += len(pending_refs)

    return container_count, go_total, comp_total, ref_total


def index_resources(conn: sqlite3.Connection, up_root: Path, pc_assets: Path) -> int:
    res_by_stem: dict[str, str] = {}
    res_dir = up_root / "Assets" / "Resources"
    if res_dir.is_dir():
        for p in res_dir.rglob("*"):
            if p.is_file() and p.suffix.lower() != ".meta":
                rel = p.relative_to(res_dir)
                res_by_stem[rel.with_suffix("").as_posix().lower()] = f"Assets/Resources/{rel.as_posix()}"

    rm_path = pc_assets / "ResourceManager" / "ResourceManager.json"
    if not rm_path.is_file():
        return 0
    rm = json.loads(rm_path.read_text(encoding="utf-8", errors="replace"))
    rows = [
        (rpath, str(ref.get("m_Collection", "")), int(ref.get("m_PathID", 0)), res_by_stem.get(rpath.lower()))
        for rpath, ref in rm.get("m_Container", {}).items()
    ]
    conn.executemany(
        "INSERT INTO resources (resource_path, collection, path_id, asset_path) VALUES (?, ?, ?, ?)",
        rows,
    )
    return len(rows)


def index_shaders(conn: sqlite3.Connection, data_dir: Path, pc_assets: Path) -> int:
    candidates: list[Path] = []
    shader_dir = pc_assets / "Shader"
    if shader_dir.is_dir():
        candidates.extend(sorted(shader_dir.glob("*.json")))
    resources_dir = pc_assets / "Resources"
    if resources_dir.is_dir():
        candidates.extend(sorted(resources_dir.rglob("*.json")))
    if not candidates:
        return 0
    rows = []
    for sp in candidates:
        try:
            sd = json.loads(sp.read_text(encoding="utf-8", errors="replace"))
        except json.JSONDecodeError:
            continue
        if not isinstance(sd, dict) or not isinstance(sd.get("m_ParsedForm"), dict):
            continue
        pf = sd["m_ParsedForm"]
        rows.append((
            pf.get("m_Name") or sd.get("m_Name") or sp.stem,
            sp.relative_to(data_dir).as_posix(),
            pf.get("m_FallbackName") or "",
            len(pf.get("m_SubShaders", [])),
            json.dumps(pf.get("m_KeywordNames", []), ensure_ascii=False),
            json.dumps(pf.get("m_PropInfo", {}).get("m_Props", []), ensure_ascii=False),
            json.dumps(pf.get("m_Dependencies", []), ensure_ascii=False),
        ))
    conn.executemany(
        "INSERT INTO shaders (name, json_path, fallback_name, subshader_count, keywords_json, properties_json, dependencies_json) VALUES (?, ?, ?, ?, ?, ?, ?)",
        rows,
    )
    return len(rows)


def index_settings(conn: sqlite3.Connection, data_dir: Path, pc_assets: Path) -> int:
    if not pc_assets.is_dir():
        return 0
    rows = []
    for cat in sorted(SETTINGS_CATEGORIES):
        cdir = pc_assets / cat
        if not cdir.is_dir():
            continue
        for jp in sorted(cdir.glob("*.json")):
            rows.append((cat, jp.stem, jp.relative_to(data_dir).as_posix(), jp.read_text(encoding="utf-8", errors="replace")))
    conn.executemany(
        "INSERT INTO settings (category, name, json_path, json_body) VALUES (?, ?, ?, ?)",
        rows,
    )
    return len(rows)
