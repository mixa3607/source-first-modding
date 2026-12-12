# Cpp2IL

[Cpp2IL recovery fork](https://github.com/mixa3607/Cpp2IL) with improved
IL recovery and support for offline IDA hints. The pinned sources are in
the `sources/` submodule.

Requires Bash, Git, Docker Buildx, and a running Docker daemon. The build needs
network access to GitHub, Microsoft Container Registry, and NuGet feeds,
including `nuget.samboy.dev`.

```bash
./vendor/cpp2il/fetch.sh
```

`fetch.sh` installs a self-contained Linux x64 `Cpp2IL` and the same revision's
IDA hints exporter. No host .NET SDK or runtime is needed. Move an existing
`install/` aside before rebuilding with a different revision.

Extraction: [`extracted/cpp2il/`](../../extracted/cpp2il/README.md).

## Quality analyzer (optional)

After `fetch.sh` initializes `sources/`, the fork includes `sources/utils/measure.py` (`--report-only`) for assembly-wide decompilation quality scorecards (`NoteDecompilerIssue`, `goto_IL`, silent semantic corruption patterns, and Roslyn error counts) used during Stage 2 triage.

## Update

Set `repo`, `ref`, and `commit` in `fetch.sh`, and commit the matching `sources/`
gitlink. Keep `.gitmodules` aligned if changing the repository or branch.
SDK and image digest pins live in `Dockerfile`.

Regenerate affected datasets separately after replacing the tool.
