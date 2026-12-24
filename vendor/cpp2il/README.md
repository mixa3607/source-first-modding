# Cpp2IL

[Cpp2IL recovery fork](https://github.com/mixa3607/Cpp2IL) with IL recovery and offline `--native-hints` (schema v2), pinned in `sources/` (`fetch.sh` and `Dockerfile` own the commit and SDK pins).

```bash
./vendor/cpp2il/fetch.sh
```

Requires Docker Buildx (no host .NET SDK needed). Installs a self-contained Linux x64 `Cpp2IL` binary into `install/`. Remove `install/` before rebuilding after a pin bump.

`Cpp2IL --output-as dll_il_recovery` emits `recovery-report.json` beside recovered assemblies (consumed by [`sfm-tools reconstruct triage`](../../tools/dotnet/Sfm.Tools/docs/reconstruct.md#reconstruct-triage)). Extraction: [`extracted/cpp2il/`](../../extracted/cpp2il/README.md).
