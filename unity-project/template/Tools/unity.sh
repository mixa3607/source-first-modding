#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"

usage() {
  cat <<'EOF'
Usage: ./Tools/unity.sh <command>

Commands:
  compile         Run Unity in batchmode and report C# compiler errors/warnings
  verify-shaders    Check all project shaders for Unity shader compiler errors
  audit             Audit scenes, materials, AnimatorController masks, AnimationClips, and wiring
  fix-dynamic-fonts Restore cleared Alpha8 atlases on dynamic TMP_FontAsset assets and material presets
  smoke-test        Run automated PlayMode smoke test across subsystems and scenes
  build           Build StandaloneWindows64 Mono player (Builds/StandaloneWindows64)
  build-il2cpp    Build StandaloneWindows64 IL2CPP player (Builds/StandaloneWindows64-IL2CPP)
  open            Launch Unity Editor GUI with Unity MCP enabled
  status          Show running Unity Editor processes for this project and lockfile state
  stop            Stop running Unity Editor processes for this project

Environment overrides:
  UNITY_EXE       Path to Unity.exe (auto-detected from ProjectSettings/ProjectVersion.txt)
  BUILD_DIR       Output directory for 'build' (default: <repo>/Builds/StandaloneWindows64)
  LOGS_DIR        Output directory for batch/editor logs (default: <repo>/Logs)
  UNITY_MCP_PORT  Unity MCP HTTP port for 'open' (default: 18080)
EOF
}

cmd="${1:-}"
case "$cmd" in
  -h|--help|"")
    usage
    [[ -n "$cmd" ]] && exit 0 || exit 2
    ;;
esac
shift || true

UNITY_VERSION="$(awk -F': ' '/^m_EditorVersion:/ { gsub(/\r/, "", $2); print $2; exit }' "$REPO_ROOT/ProjectSettings/ProjectVersion.txt")"
if [[ -z "${UNITY_EXE:-}" ]]; then
  for candidate in \
    "/mnt/c/Program Files/Unity/Hub/Editor/${UNITY_VERSION}/Editor/Unity.exe" \
    "/mnt/d/Program Files/Unity/Hub/Editor/${UNITY_VERSION}/Editor/Unity.exe"; do
    if [[ -f "$candidate" ]]; then
      UNITY_EXE="$candidate"
      break
    fi
  done
fi

if [[ -z "${UNITY_EXE:-}" || ! -f "$UNITY_EXE" ]]; then
  echo "Unity ${UNITY_VERSION} executable not found. Set UNITY_EXE=/path/to/Unity.exe." >&2
  exit 1
fi

WIN_UNITY_EXE="$(wslpath -w "$UNITY_EXE")"
WIN_PROJECT="$(wslpath -w "$REPO_ROOT")"
WSL_LOG_DIR="${LOGS_DIR:-$REPO_ROOT/Logs}"
WSL_BUILD_DIR="${BUILD_DIR:-$REPO_ROOT/Builds/StandaloneWindows64}"
MCP_PORT="${UNITY_MCP_PORT:-18080}"

prepare_log_dir() {
  mkdir -p "$WSL_LOG_DIR"
  WIN_LOG_DIR="$(wslpath -w "$WSL_LOG_DIR")"
}

find_unity_pids() {
  local escaped="${WIN_PROJECT//\'/\'\'}"
  powershell.exe -NoProfile -NonInteractive -InputFormat None -Command "
    \$ErrorActionPreference = 'Stop'
    Get-CimInstance Win32_Process -Filter \"Name = 'Unity.exe'\" |
      Where-Object { \$_.CommandLine -like '*${escaped}*' } |
      ForEach-Object { \$_.ProcessId }
  " </dev/null | tr -d '\r' | sed '/^$/d'
}

ensure_editor_stopped() {
  local pids
  pids="$(find_unity_pids || true)"
  if [[ -n "$pids" ]]; then
    echo "Unity Editor is already running for $WIN_PROJECT (PID: $pids). Close or stop it first." >&2
    exit 1
  fi
}

case "$cmd" in
  compile)
    ensure_editor_stopped
    prepare_log_dir
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE" "$UNITY_EXE" \
        -batchmode \
        -nographics \
        -quit \
        -projectPath "$WIN_PROJECT" \
        -logFile "$WIN_LOG_DIR\\batch-compile.log"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    errs="$(grep -cE 'error CS[0-9]+:' "$WSL_LOG_DIR/batch-compile.log" || true)"
    warns="$(grep -cE 'warning CS[0-9]+:' "$WSL_LOG_DIR/batch-compile.log" || true)"
    echo "compile_summary: errors=$errs warnings=$warns"
    if [[ "$errs" -gt 0 ]]; then
      grep -E 'error CS[0-9]+:' "$WSL_LOG_DIR/batch-compile.log" | head -n 40 || true
    fi
    exit "$unity_rc"
    ;;
  verify-shaders)
    ensure_editor_stopped
    prepare_log_dir
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE" "$UNITY_EXE" \
        -batchmode \
        -nographics \
        -quit \
        -projectPath "$WIN_PROJECT" \
        -executeMethod SfmBuildTools.VerifyShaders \
        -logFile "$WIN_LOG_DIR\\verify-shaders.log"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    grep "\[SfmVerifyShaders\]" "$WSL_LOG_DIR/verify-shaders.log" || true
    exit "$unity_rc"
    ;;
  audit)
    ensure_editor_stopped
    prepare_log_dir
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE" "$UNITY_EXE" \
        -batchmode \
        -nographics \
        -quit \
        -projectPath "$WIN_PROJECT" \
        -executeMethod SfmBuildTools.AuditProject \
        -logFile "$WIN_LOG_DIR\\audit-project.log"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    grep "\[SfmAudit\]" "$WSL_LOG_DIR/audit-project.log" || true
    exit "$unity_rc"
    ;;
  fix-dynamic-fonts)
    ensure_editor_stopped
    prepare_log_dir
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE" "$UNITY_EXE" \
        -batchmode \
        -nographics \
        -quit \
        -projectPath "$WIN_PROJECT" \
        -executeMethod SfmBuildTools.FixDynamicFonts \
        -logFile "$WIN_LOG_DIR\\fix-dynamic-fonts.log"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    grep "\[SfmFixDynamicFonts\]" "$WSL_LOG_DIR/fix-dynamic-fonts.log" || true
    exit "$unity_rc"
    ;;
  smoke-test)
    ensure_editor_stopped
    prepare_log_dir
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE" timeout 300 "$UNITY_EXE" \
        -batchmode \
        -projectPath "$WIN_PROJECT" \
        -executeMethod SfmBuildTools.RunPlayModeSmokeTest \
        -logFile "$WIN_LOG_DIR\\smoke-playmode.log"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    grep "\[SfmSmoke\]" "$WSL_LOG_DIR/smoke-playmode.log" || true
    exit "$unity_rc"
    ;;
  build|build-il2cpp)
    ensure_editor_stopped
    if [[ "$cmd" == "build-il2cpp" ]]; then
      build_method="SfmBuildTools.BuildWindows64Il2Cpp"
      build_log_name="build-win64-il2cpp.log"
      target_wsl_build_dir="${BUILD_DIR:-$REPO_ROOT/Builds/StandaloneWindows64-IL2CPP}"
    else
      build_method="SfmBuildTools.BuildWindows64"
      build_log_name="build-win64.log"
      target_wsl_build_dir="$WSL_BUILD_DIR"
    fi
    prepare_log_dir
    mkdir -p "$target_wsl_build_dir"
    target_win_build_dir="$(wslpath -w "$target_wsl_build_dir")"
    set +e
    (
      cd "$REPO_ROOT"
      UNITY_MCP_DISABLE=1 SFM_BUILD_DIR="$target_win_build_dir" \
        WSLENV="${WSLENV:+$WSLENV:}UNITY_MCP_DISABLE:SFM_BUILD_DIR" "$UNITY_EXE" \
        -batchmode \
        -nographics \
        -quit \
        -projectPath "$WIN_PROJECT" \
        -executeMethod "$build_method" \
        -logFile "$WIN_LOG_DIR\\${build_log_name}"
    )
    unity_rc=$?
    set -e
    echo "unity_exit_code=$unity_rc" >&2
    grep -E "\[SfmBuild\]|\[SfmSceneFix\]|Error building Player|BuildFailedException|Shader error" "$WSL_LOG_DIR/$build_log_name" | head -n 40 || true
    exit "$unity_rc"
    ;;
  open)
    pids="$(find_unity_pids || true)"
    if [[ -n "$pids" ]]; then
      echo "Unity Editor is already running for $WIN_PROJECT (PID: $pids)."
      exit 0
    fi
    prepare_log_dir
    ps_win_project="${WIN_PROJECT//\'/\'\'}"
    ps_win_log_dir="${WIN_LOG_DIR//\'/\'\'}"
    ps_win_unity_exe="${WIN_UNITY_EXE//\'/\'\'}"
    powershell.exe -NoProfile -NonInteractive -InputFormat None -Command "
      \$ErrorActionPreference = 'Stop'
      \$env:SEE_MASK_NOZONECHECKS = '1'
      \$args = @(
        '-projectPath', '${ps_win_project}',
        '-logFile', '${ps_win_log_dir}\\editor.log',
        '-UNITY_MCP_CONNECTION_MODE=Custom',
        '-UNITY_MCP_CLOUD_URL=http://127.0.0.1:$MCP_PORT',
        '-UNITY_MCP_AUTH_OPTION=none',
        '-UNITY_MCP_TRANSPORT=streamableHttp',
        '-UNITY_MCP_KEEP_CONNECTED=true',
        '-UNITY_MCP_START_SERVER=true'
      )
      \$p = Start-Process -FilePath '${ps_win_unity_exe}' -WorkingDirectory '${ps_win_project}' -ArgumentList \$args -PassThru
      \$p.Id
    " </dev/null | tr -d '\r'
    ;;
  status)
    pids="$(find_unity_pids || true)"
    lock="absent"
    [[ -e "$REPO_ROOT/Temp/UnityLockfile" ]] && lock="present"
    echo "project=$WIN_PROJECT"
    echo "unity_version=$UNITY_VERSION"
    echo "lockfile=$lock"
    echo "running_pids=$(if [[ -n "$pids" ]]; then echo "$pids" | paste -sd, -; else echo none; fi)"
    ;;
  stop)
    pids="$(find_unity_pids || true)"
    if [[ -z "$pids" ]]; then
      echo "No Unity Editor process running for $WIN_PROJECT."
    else
      for pid in $pids; do
        powershell.exe -NoProfile -NonInteractive -Command "Stop-Process -Id $pid -Force" </dev/null
        echo "Stopped Unity PID $pid"
      done
    fi
    ;;
  *)
    echo "Unknown command: $cmd" >&2
    usage >&2
    exit 2
    ;;
esac
