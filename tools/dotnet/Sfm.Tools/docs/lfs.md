# `lfs`

Pack, unpack, and diff uncompressed deterministic `.tar` archives declared under `lfs.archives` in [`config/lfs.yaml`](../../../../config/lfs.yaml).

## Usage

```sh
./tools/sfm-tools.sh lfs diff [name] [-o <path>]
./tools/sfm-tools.sh lfs pack [name] [--force] [-o <path>]
./tools/sfm-tools.sh lfs unpack [name] [--clean] [-o <path>]
```

Omit `name` to process every archive in `lfs.archives` (loaded through the standard layered config for `--tool lfs`). Each subcommand writes a JSON report to `stdout` (or `--output` / `-o`) and diagnostic logs to `stderr`.

## Subcommands and invariants

- `diff` compares each source directory with its `.tar` by relative path, size, and SHA-256. Exit `0` means all selected archives are `in-sync`; `1` means at least one is changed, missing, or an unfetched LFS pointer.
- `pack` writes a deterministic GNU tar atomically only when the source differs (unless `--force` / `-f` is passed, which also allows overwriting an unfetched LFS pointer). Refuses symbolic links and unfetched LFS pointers without `--force`.
- `unpack` refuses unfetched LFS pointers and escaping or non-regular tar entries, skips unchanged files, and removes extra files only when `--clean` is passed.
