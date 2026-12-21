# Il2CppDumper

[c01ns/Il2CppDumper](https://github.com/c01ns/Il2CppDumper), pinned in `sources/` (`fetch.sh` and `Dockerfile` own the commit and SDK pins).

```bash
./vendor/il2cpp-dumper/fetch.sh
```

Requires Docker Buildx (no host .NET SDK needed). Applies [`patches/`](patches/) inside the build image and exports a self-contained Linux x64 publication to `install/` (keep runtime files beside `install/Il2CppDumper`). Skips existing `install/`; remove `install/` before rebuilding. Extraction: [`extracted/il2cpp-metadata/`](../../extracted/il2cpp-metadata/README.md).
