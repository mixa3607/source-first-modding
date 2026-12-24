# Kuna (IL2CPP fork)

[Kuna IL2CPP fork](https://github.com/mixa3607/kuna-il2cpp) providing native x64 analysis, `native-hints.json` (schema v2) export for `Cpp2IL`, IL2CPP-aware decompilation, SSA fact extraction, and a persistent NDJSON server (`kuna serve`), pinned in `sources/` (`fetch.sh` and `Dockerfile` own the commit and Rust toolchain pins).

```bash
./vendor/kuna/fetch.sh
```

Requires Docker Buildx (no host Rust toolchain needed). Installs a self-contained Linux x64 `kuna` binary (with embedded SLEIGH specs) into `install/`. Remove `install/` before rebuilding after a pin bump.

Used by [`extracted/cpp2il/`](../../extracted/cpp2il/README.md) (`kuna il2cpp hints`) and [`mcp-reconstruct`](../../tools/deno/mcp-reconstruct/README.md) (`kuna serve`).
