#!/usr/bin/env bash
set -euo pipefail

usage() {
    cat <<'EOF'
Usage: ./tools/check.sh [target...] [--no-wsl]

Run repository code and documentation verification checks.

Targets (default: all):
  all       Run dotnet, jb, deno, and scripts
  dotnet    Build tools/dotnet/Sfm.slnx (Release) and run Sfm.Tools.Tests + Sfm.ShaderVerifier.Tests
  jb        Run ReSharper InspectCode (WARNING+) on Sfm.* projects in Sfm.slnx
  deno      Run Deno check, lint, fmt:check, test, docs-check, and audit
  docs      Run docs-check only
  scripts   Run bash -n, shellcheck, and Python syntax checks

Options:
  --no-wsl  Exclude Category=WslInterop tests (auto-enabled outside WSL2)
  -h, --help
EOF
}

targets=()
no_wsl=0

while (($# > 0)); do
    case "$1" in
        all|dotnet|jb|deno|docs|scripts)
            targets+=("$1")
            shift
            ;;
        --no-wsl)
            no_wsl=1
            shift
            ;;
        -h|--help)
            usage
            exit 0
            ;;
        *)
            echo "check.sh: unknown argument: $1" >&2
            usage >&2
            exit 2
            ;;
    esac
done

if ((${#targets[@]} == 0)); then
    targets=(dotnet jb deno scripts)
fi

expanded=()
for t in "${targets[@]}"; do
    if [[ "$t" == "all" ]]; then
        expanded+=(dotnet jb deno scripts)
    else
        expanded+=("$t")
    fi
done

run_dotnet=0
run_jb=0
run_deno=0
run_docs=0
run_scripts=0
for t in "${expanded[@]}"; do
    case "$t" in
        dotnet) run_dotnet=1 ;;
        jb) run_jb=1 ;;
        deno) run_deno=1 ;;
        docs) run_docs=1 ;;
        scripts) run_scripts=1 ;;
    esac
done

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

if (( no_wsl == 0 )) && ! (command -v wslpath >/dev/null 2>&1 && command -v powershell.exe >/dev/null 2>&1); then
    no_wsl=1
fi

step() {
    printf '\n=== %s ===\n' "$1" >&2
}

dotnet_built=0
ensure_vendor_dotnet() {
    local missing=()
    [[ -d "$root/vendor/asset-ripper/install/Source" ]] || missing+=("./vendor/asset-ripper/fetch.sh")
    [[ -s "$root/vendor/cpp2il/sources/LibCpp2IL/LibCpp2IL.csproj" ]] || missing+=("'git submodule update --init --depth 1 vendor/cpp2il/sources'")
    if ((${#missing[@]} > 0)); then
        echo "Missing vendor sources for Sfm.slnx; run: ${missing[*]}" >&2
        exit 1
    fi
}

if (( run_dotnet )); then
    ensure_vendor_dotnet
    step "dotnet build (Sfm.slnx, Release)"
    dotnet build "$root/tools/dotnet/Sfm.slnx" -c Release
    dotnet_built=1

    step "dotnet test (Sfm.Tools.Tests + Sfm.ShaderVerifier.Tests)"
    for test_proj in Sfm.Tools.Tests/Sfm.Tools.Tests.csproj Sfm.ShaderVerifier.Tests/Sfm.ShaderVerifier.Tests.csproj; do
        test_args=(test "$test_proj" -c Release --no-build)
        if (( no_wsl )); then
            test_args+=(-- --filter-not-trait Category=WslInterop)
        fi
        (cd "$root/tools/dotnet" && dotnet "${test_args[@]}")
    done
fi

if (( run_jb )); then
    ensure_vendor_dotnet
    if ! command -v jb >/dev/null 2>&1 && [[ -x "$HOME/.dotnet/tools/jb" ]]; then
        export PATH="$HOME/.dotnet/tools:$PATH"
    fi
    if ! command -v jb >/dev/null 2>&1; then
        echo "jb (JetBrains.ReSharper.GlobalTools) not found on PATH." >&2
        exit 1
    fi
    if (( ! dotnet_built )); then
        step "dotnet build (Sfm.slnx, Release)"
        dotnet build "$root/tools/dotnet/Sfm.slnx" -c Release
        dotnet_built=1
    fi

    step "jb inspectcode (Sfm.*, Release, WARNING+)"
    report="$(mktemp --suffix=.sarif)"
    trap 'rm -f -- "${report:-}"' EXIT
    jb inspectcode \
        --no-build \
        --no-updates \
        --properties=Configuration=Release \
        --severity=WARNING \
        --project="Sfm.*" \
        --format=Sarif \
        --output="$report" \
        "$root/tools/dotnet/Sfm.slnx"
    python3 - "$report" <<'PY'
import json, pathlib, sys
data = json.loads(pathlib.Path(sys.argv[1]).read_text(encoding="utf-8"))
results = [r for run in data.get("runs", []) for r in run.get("results", [])]
for r in results:
    locs = r.get("locations") or [{}]
    phys = locs[0].get("physicalLocation", {})
    uri = phys.get("artifactLocation", {}).get("uri", "").replace("\\", "/")
    line = phys.get("region", {}).get("startLine", 1)
    rule = r.get("ruleId", "InspectCode")
    msg = r.get("message", {}).get("text", "")
    file_path = f"tools/dotnet/{uri}" if uri and not uri.startswith("tools/dotnet/") else uri
    print(f"{file_path}:{line}: [{rule}] {msg}", file=sys.stderr)
print(f"ReSharper InspectCode findings (WARNING+): {len(results)}")
sys.exit(1 if results else 0)
PY
    rm -f -- "$report"
    report=""
fi

if (( run_deno )); then
    if (( ! dotnet_built )); then
        step "dotnet build (Sfm.Tools, Release)"
        dotnet build "$root/tools/dotnet/Sfm.Tools/Sfm.Tools.csproj" -c Release
    fi
    step "deno check / lint / fmt:check / test / docs-check / audit"
    (
        cd "$root/tools/deno"
        deno task check
        deno task lint
        deno task fmt:check
        deno task test
        deno task docs-check
        deno task audit
    )
elif (( run_docs )); then
    if (( ! dotnet_built )); then
        step "dotnet build (Sfm.Tools, Release)"
        dotnet build "$root/tools/dotnet/Sfm.Tools/Sfm.Tools.csproj" -c Release
    fi
    step "deno docs-check"
    (
        cd "$root/tools/deno"
        deno task docs-check
    )
fi

if (( run_scripts )); then
    step "bash -n / shellcheck / python3 syntax"
    mapfile -t all_sh < <(git ls-files --cached --others --exclude-standard '*.sh')
    if ((${#all_sh[@]} > 0)); then
        for sh in "${all_sh[@]}"; do
            bash -n "$sh"
        done
    fi
    mapfile -t entry_sh < <(git ls-files --cached --others --exclude-standard '*.sh' ':!tools/doctor/*.sh')
    if ((${#entry_sh[@]} > 0)); then
        shellcheck -a -x -P tools "${entry_sh[@]}"
    fi
    mapfile -t all_py < <(git ls-files --cached --others --exclude-standard '*.py')
    if ((${#all_py[@]} > 0)); then
        python3 -c '
import ast, pathlib, sys
for file in sys.argv[1:]:
    ast.parse(pathlib.Path(file).read_text(encoding="utf-8"), filename=file)
' "${all_py[@]}"
    fi
fi

printf '\nAll selected checks passed.\n' >&2
