# Class Polish CLI

Runs parallel OpenCode workers against reconstructed C# files to produce declarative, IL-verified `plan.json` files
containing local/parameter renames and concise cross-class XML `<summary>` comments.

## Prerequisites

- Deno 2.9 or newer and `diff` on `PATH`.
- Pinned [OpenCode](../../../vendor/opencode/README.md) binary installed via `./vendor/opencode/fetch.sh`.
- Materialized [reconstructed C#](../../../extracted/reconstructed-cs/README.md) dataset
  (`extracted/reconstructed-cs/output/<assembly>/<assembly>.csproj`).
- A Release build of [Sfm.Tools](../../dotnet/Sfm.Tools/README.md).
- Provider definitions and credentials under `opencode.providers` and `opencode.env` in gitignored `game.local.yaml`
  (see [`game.local.example.yaml`](../../../game.local.example.yaml)).

## Run

Polish specific files:

```sh
cd tools/deno/class-polish
deno task run \
  --set 'classPolish.files=[Game/Scripts/Base/GameEvent.cs]' \
  --set classPolish.concurrency=2
```

Polish every non-generated file in the target assembly (optionally narrowed by segment-boundary relative path prefixes):

```sh
cd tools/deno/class-polish
deno task run \
  --set classPolish.all=true \
  --set 'classPolish.includePrefixes=[GameCore]' \
  --set 'classPolish.excludePrefixes=[GameCore/Generated]' \
  --set classPolish.concurrency=24 \
  --set classPolish.verifyConcurrency=4
```

`includePrefixes` and `excludePrefixes` apply only when `classPolish.all=true` (cannot be combined with explicit
`files`), match on path-segment boundaries (so `GameCore` matches `GameCore/Level.cs` and `GameCore/Sub/Foo.cs` but not
`GameCoreV2/Level.cs`), and apply `excludePrefixes` after `includePrefixes`.

Uses the standard `--tool class-polish` config layers ([`config.md`](../../dotnet/Sfm.Tools/docs/config.md),
[`deno-conventions.md`](../../../docs/deno-conventions.md)), with defaults in [`appsettings.yaml`](appsettings.yaml).
When `classPolish.project` is `null`, it defaults to
`<datasets.reconstructedRoot>/<classPolish.assembly>/<classPolish.assembly>.csproj`.

Exit codes: `0` when every task passes, `1` when any task fails or is aborted, `2` on invalid arguments or startup
validation error.

## Contract and isolation

- One shared `opencode serve` instance runs per batch inside a single private work directory with `N = concurrency`
  reusable slots (`slot-0` .. `slot-(N-1)`). Worker clients connect via `opencode run --server` using an ephemeral
  `OPENCODE_SERVER_PASSWORD`.
- Each slot has its own agent (`polish-k`) whose permissions allow editing only `slot-k/plan.json` and calling only its
  own MCP endpoint (`polish_k_verify_plan`), while reading the clean target assembly tree read-only.
- All `Sfm.Tools polish inspect` and `polish apply` invocations are throttled by `verifyConcurrency` to cap Roslyn peak
  memory independently of LLM worker concurrency.
- Empty plans (`{ "renames": [], "comments": [] }`) are valid and pass cleanly when a file needs no changes.
- Set `classPolish.renameObfuscatedPrivateMembers: true` in `config/class-polish.yaml` (not only a per-run `--config`
  file) on obfuscated assemblies so `./extracted/polished-cs/extract.sh` passes `--rename-obfuscated-private-members`
  during materialization.
- Export passed plans into the dataset layer via `./tools/sfm-tools.sh polish export`. Verify tool changes with
  `./tools/check.sh deno`.
