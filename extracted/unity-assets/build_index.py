#!/usr/bin/env python3
"""Build unity-assets.sqlite from AssetRipper outputs (unity-project and primary-content)."""

from __future__ import annotations

import argparse
import os
import sqlite3
import tempfile
from pathlib import Path

from indexer.collectors import (
    collect_assets,
    index_containers,
    index_resources,
    index_settings,
    index_shaders,
    load_layers,
)
from indexer.dotnet_meta import collect_scripts
from indexer.schema import POST_INDEX_SQL, SCHEMA_SQL


def build_sqlite(data_dir: Path, out_path: Path, il2cpp_db: Path | None) -> dict[str, int]:
    up_root = data_dir / "unity-project" / "ExportedProject"
    pc_assets = data_dir / "primary-content" / "Assets"
    if not up_root.is_dir():
        raise FileNotFoundError(f"Missing unity-project ExportedProject at {up_root}")

    asset_rows, meta_guids, guid_to_path = collect_assets(up_root)
    script_rows, script_lookup = collect_scripts(up_root, meta_guids, il2cpp_db)
    layer_names = load_layers(pc_assets)

    out_path.parent.mkdir(parents=True, exist_ok=True)
    fd, tmp_name = tempfile.mkstemp(prefix=".unity-assets.", suffix=".sqlite", dir=out_path.parent)
    os.close(fd)
    tmp_path = Path(tmp_name)

    try:
        conn = sqlite3.connect(tmp_path)
        conn.execute("PRAGMA journal_mode = OFF")
        conn.execute("PRAGMA synchronous = OFF")
        conn.execute("PRAGMA temp_store = MEMORY")
        conn.executescript(SCHEMA_SQL)

        conn.executemany(
            "INSERT INTO assets (guid, asset_path, name, kind, byte_size) VALUES (?, ?, ?, ?, ?)",
            asset_rows,
        )
        asset_id_by_path: dict[str, int] = {}
        asset_id_by_guid: dict[str, int] = {}
        for aid, guid, apath in conn.execute("SELECT id, guid, asset_path FROM assets"):
            asset_id_by_path[apath] = aid
            if guid:
                asset_id_by_guid[guid] = aid

        conn.executemany(
            "INSERT INTO scripts (guid, file_id, assembly, namespace, class_name, full_name, script_path) VALUES (?, ?, ?, ?, ?, ?, ?)",
            script_rows,
        )
        conn.executemany("INSERT INTO layers (layer_index, name) VALUES (?, ?)", sorted(layer_names.items()))

        containers, gameobjects, components, asset_refs = index_containers(
            conn,
            up_root,
            asset_rows,
            asset_id_by_path,
            asset_id_by_guid,
            guid_to_path,
            script_lookup,
            layer_names,
        )
        resources = index_resources(conn, up_root, pc_assets)
        shaders = index_shaders(conn, data_dir, pc_assets)
        settings = index_settings(conn, data_dir, pc_assets)

        conn.executescript(POST_INDEX_SQL)

        counts = {
            "assets": len(asset_rows),
            "scripts": len(script_rows),
            "containers": containers,
            "gameobjects": gameobjects,
            "components": components,
            "asset_refs": asset_refs,
            "resources": resources,
            "shaders": shaders,
            "settings": settings,
        }
        conn.executemany(
            "INSERT INTO meta (key, value) VALUES (?, ?)",
            [(f"count_{k}", str(v)) for k, v in counts.items()],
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
    here = Path(__file__).resolve().parent
    default_dir = here / "output"
    default_il2cpp = here.parent / "il2cpp-metadata" / "output" / "il2cpp.sqlite"

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "data_dir",
        nargs="?",
        type=Path,
        default=default_dir,
        help="Directory containing unity-project/ and primary-content/ (default: ./output)",
    )
    parser.add_argument(
        "-o",
        "--output",
        type=Path,
        default=None,
        help="Output SQLite path (default: <data_dir>/unity-assets.sqlite)",
    )
    parser.add_argument(
        "--il2cpp-db",
        type=Path,
        default=default_il2cpp,
        help="Optional il2cpp.sqlite for fast plugin type lookup (falls back to PE metadata)",
    )
    args = parser.parse_args()
    data_dir = args.data_dir.resolve()
    out_path = (args.output or (data_dir / "unity-assets.sqlite")).resolve()
    counts = build_sqlite(data_dir, out_path, args.il2cpp_db.resolve() if args.il2cpp_db else None)
    print(f"Built {out_path} ({out_path.stat().st_size / (1024 * 1024):.1f} MiB): {counts}")


if __name__ == "__main__":
    main()
