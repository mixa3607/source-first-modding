# `config`

Read and inspect the repository's layered YAML configuration anchored at [`game.yaml`](../../../../game.yaml).

## Layer precedence

Layers are loaded in order (later layers win):

```mermaid
flowchart LR
    defaults["1. tools/deno/{tool}/appsettings.yaml (or --defaults)"] --> game["2. game.yaml"]
    game --> toolCfg["3. config/{tool}.yaml"]
    toolCfg --> gameLocal["4. game.local.yaml"]
    gameLocal --> toolLocal["5. config/{tool}.local.yaml"]
    toolLocal -. Deno CLI .-> cliCfg["--config path"]
    cliCfg -. Deno CLI .-> cliSet["--set path=value"]
```

1. `tools/deno/<tool>/appsettings.yaml` (when `--tool` is passed; replaced by `--defaults <path>` when specified)
2. `game.yaml` (required; also serves as the repository root marker)
3. `config/<tool>.yaml` (optional, when `--tool` is passed)
4. `game.local.yaml` (optional, gitignored; skipped with `--no-local`)
5. `config/<tool>.local.yaml` (optional, gitignored, when `--tool` is passed; skipped with `--no-local`)

Merge rules:

- YAML mappings merge recursively by key; sequences replace earlier sequences wholesale; `null` overrides earlier values.
- Empty or comment-only YAML files are treated as empty mappings (`{}`).
- Duplicate YAML mapping keys, multi-document files, non-mapping roots, escaping `--tool` names, and symbolic links inside repository config paths are rejected.

## Commands

### `config root`

```sh
./tools/sfm-tools.sh config root [--from <dir>]
```

Prints the absolute repository root directory containing `game.yaml` (searching upward from `--from` or the current working directory).

### `config get`

```sh
./tools/sfm-tools.sh config get <selector> \
  [--tool <name>] \
  [--defaults <path>] \
  [--no-local] \
  [--format raw|json|yaml] \
  [--default <value>] \
  [--explain] \
  [--repo-root <dir>]
```

- Selector syntax supports dot keys, optional leading `.`, zero-based array indices (`items[0]`), and quoted keys containing special characters (`packages["com.unity.ugui"]`).
- Default `--format` is `raw`: prints scalars unquoted and scalar arrays one item per line (an empty array `[]` produces empty output with exit code `0`). Objects, `null` array elements, nested arrays, and array elements containing newlines fail in `raw` mode (use `--format json` or `--format yaml`).
- `--explain` prints the per-layer resolution trace instead of only the effective value.

### `config dump`

```sh
./tools/sfm-tools.sh config dump \
  [--tool <name>] \
  [--defaults <path>] \
  [--no-local] \
  [--format yaml|json] \
  [--explain] \
  [--repo-root <dir>]
```

Prints the full merged configuration (default `--format yaml`). Rejects `--format raw`.

## Exit codes

- `0` — command succeeded (including empty scalar arrays in `raw` and `--default` fallbacks).
- `1` — key not found, value is `null` (without `--default`), or value cannot be represented in `raw` format.
- `2` — invalid arguments, invalid selector or `--tool` name, missing `game.yaml`, missing explicit `--defaults`, invalid YAML, or symlink violation.
