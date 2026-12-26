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
  audit               Audit scenes, materials, AnimationClips, AudioMixers, XR settings, and wiring
  repair-audio-mixers Remove exposed AudioMixer parameters targeting missing audio effect plugins
  fix-dynamic-fonts   Restore cleared Alpha8 atlases on dynamic TMP_FontAsset assets and material presets
  smoke-test        Run automated PlayMode smoke test across subsystems and scenes
  build           Build Windows Mono player (default: x64 -> Builds/StandaloneWindows64; BUILD_ARCH=x86 -> Builds/StandaloneWindows)
  build-il2cpp    Build Windows IL2CPP player (default: x64 -> Builds/StandaloneWindows64-IL2CPP; BUILD_ARCH=x86 -> Builds/StandaloneWindows-IL2CPP)
  open            Launch Unity Editor GUI
  status          Show running Unity Editor processes for this project and lockfile state
  stop            Stop running Unity Editor processes for this project

Environment overrides (also loaded from Tools/.env if present; caller env wins):
  UNITY_EXE       Path to Unity.exe (required; WSL or Windows path)
  BUILD_ARCH      Target Windows architecture for 'build' / 'build-il2cpp': x64 (default) or x86
  BUILD_DIR       Output directory for 'build' / 'build-il2cpp' (default: <repo>/Builds/StandaloneWindows64[-IL2CPP] or StandaloneWindows[-IL2CPP])
  LOGS_DIR        Output directory for batch/editor logs (default: <repo>/Logs)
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

if [[ -f "$SCRIPT_DIR/.env" ]]; then
  _caller_unity_exe="${UNITY_EXE:-}"
  _caller_build_arch="${BUILD_ARCH:-}"
  _caller_build_dir="${BUILD_DIR:-}"
  _caller_logs_dir="${LOGS_DIR:-}"
  set -a
  # shellcheck disable=SC1090
  source <(tr -d '\r' < "$SCRIPT_DIR/.env")
  set +a
  [[ -n "$_caller_unity_exe" ]] && UNITY_EXE="$_caller_unity_exe"
  [[ -n "$_caller_build_arch" ]] && BUILD_ARCH="$_caller_build_arch"
  [[ -n "$_caller_build_dir" ]] && BUILD_DIR="$_caller_build_dir"
  [[ -n "$_caller_logs_dir" ]] && LOGS_DIR="$_caller_logs_dir"
fi

UNITY_VERSION="$(awk -F': ' '/^m_EditorVersion:/ { gsub(/\r/, "", $2); print $2; exit }' "$REPO_ROOT/ProjectSettings/ProjectVersion.txt")"
if [[ "${UNITY_EXE:-}" == [A-Za-z]:* ]]; then
  UNITY_EXE="$(wslpath -u "$UNITY_EXE")"
fi

if [[ -z "${UNITY_EXE:-}" || ! -f "$UNITY_EXE" ]]; then
  echo "Unity ${UNITY_VERSION} executable not found. Set UNITY_EXE in environment or $SCRIPT_DIR/.env." >&2
  exit 1
fi

WIN_UNITY_EXE="$(wslpath -w "$UNITY_EXE")"
WIN_PROJECT="$(wslpath -w "$REPO_ROOT")"
WSL_LOG_DIR="${LOGS_DIR:-$REPO_ROOT/Logs}"

prepare_log_dir() {
  mkdir -p "$WSL_LOG_DIR"
  WIN_LOG_DIR="$(wslpath -w "$WSL_LOG_DIR")"
}

run_ps() {
  local script="$1"
  local full_script
  full_script=$(cat <<PS_EOF
\$ErrorActionPreference = 'Stop'
\$ProgressPreference = 'SilentlyContinue'
\$__sfmUtf8 = [System.Text.UTF8Encoding]::new(\$false)
[Console]::InputEncoding = \$__sfmUtf8
[Console]::OutputEncoding = \$__sfmUtf8
\$OutputEncoding = \$__sfmUtf8
${script}
PS_EOF
  )
  local encoded
  encoded="$(printf '%s' "$full_script" | iconv -f UTF-8 -t UTF-16LE | base64 -w 0)"
  (
    [[ "$PWD" != /mnt/* && -d /mnt/c ]] && cd /mnt/c
    powershell.exe -NoProfile -NonInteractive -InputFormat None -EncodedCommand "$encoded" </dev/null
  ) | tr -d '\r'
}

find_unity_pids() {
  local escaped="${WIN_PROJECT//\'/\'\'}"
  run_ps "
    \$target = '${escaped}'.TrimEnd('\')
    \$pattern = '(?i)-projectPath\s+\"?(' + [Regex]::Escape(\$target) + ')\\\\?\"?(?:\s|\$)'
    Get-CimInstance Win32_Process -Filter \"Name = 'Unity.exe'\" |
      Where-Object { \$_.CommandLine -match \$pattern } |
      ForEach-Object { \$_.ProcessId }
  " | sed '/^$/d'
}

ensure_editor_stopped() {
  local pids
  pids="$(find_unity_pids || true)"
  if [[ -n "$pids" ]]; then
    echo "Unity Editor is already running for $WIN_PROJECT (PID: $pids). Close or stop it first." >&2
    exit 1
  fi
}

run_unity_batch() {
  local log_name="$1"
  local timeout_sec="$2"
  shift 2

  ensure_editor_stopped
  prepare_log_dir

  local cmd_prefix=()
  if ((timeout_sec > 0)); then
    cmd_prefix=(timeout -k 5 "$timeout_sec")
  fi

  local wslenv_val="${WSLENV:-}"
  if [[ -n "${SFM_BUILD_DIR:-}" ]]; then
    wslenv_val="${wslenv_val:+$wslenv_val:}SFM_BUILD_DIR"
  fi
  if [[ -n "${SFM_EXE_NAME:-}" ]]; then
    wslenv_val="${wslenv_val:+$wslenv_val:}SFM_EXE_NAME"
  fi

  set +e
  (
    cd "$REPO_ROOT"
    WSLENV="$wslenv_val" "${cmd_prefix[@]}" "$UNITY_EXE" \
      -batchmode \
      -disable-assembly-updater \
      -projectPath "$WIN_PROJECT" \
      "$@" \
      -logFile "$WIN_LOG_DIR\\${log_name}" </dev/null
  )
  unity_rc=$?
  set -e
  echo "unity_exit_code=$unity_rc" >&2
}

case "$cmd" in
  compile)
    run_unity_batch "batch-compile.log" 0 -nographics -quit
    err_pattern="error CS[0-9]+:|Assembly has reference to non-existent assembly|Assembly '[^']+' has cyclic references|Assembly with name '[^']+' already exists|Assembly definition file '[^']+' has invalid|(PrecompiledAssembly|AssemblyDefinition)Exception:"
    errs="$(grep -cE "$err_pattern" "$WSL_LOG_DIR/batch-compile.log" || true)"
    warns="$(grep -cE 'warning CS[0-9]+:' "$WSL_LOG_DIR/batch-compile.log" || true)"
    echo "compile_summary: errors=$errs warnings=$warns"
    if [[ "$errs" -gt 0 ]]; then
      grep -m 40 -E "$err_pattern" "$WSL_LOG_DIR/batch-compile.log" || true
    fi
    exit "$unity_rc"
    ;;
  verify-shaders)
    run_unity_batch "verify-shaders.log" 0 -nographics -quit -executeMethod SfmBuildTools.VerifyShaders
    grep "\[SfmVerifyShaders\]" "$WSL_LOG_DIR/verify-shaders.log" || true
    exit "$unity_rc"
    ;;
  audit)
    run_unity_batch "audit-project.log" 0 -nographics -quit -executeMethod SfmBuildTools.AuditProject
    grep "\[SfmAudit\]" "$WSL_LOG_DIR/audit-project.log" || true
    exit "$unity_rc"
    ;;
  repair-audio-mixers)
    run_unity_batch "repair-audio-mixers.log" 0 -nographics -quit -executeMethod SfmBuildTools.RepairAudioMixers
    grep "\[SfmRepairAudioMixers\]" "$WSL_LOG_DIR/repair-audio-mixers.log" || true
    exit "$unity_rc"
    ;;
  fix-dynamic-fonts)
    run_unity_batch "fix-dynamic-fonts.log" 0 -nographics -quit -executeMethod SfmBuildTools.FixDynamicFonts
    grep "\[SfmFixDynamicFonts\]" "$WSL_LOG_DIR/fix-dynamic-fonts.log" || true
    exit "$unity_rc"
    ;;
  smoke-test)
    run_unity_batch "smoke-playmode.log" 300 -executeMethod SfmBuildTools.RunPlayModeSmokeTest
    grep "\[SfmSmoke\]" "$WSL_LOG_DIR/smoke-playmode.log" || true
    exit "$unity_rc"
    ;;
  build|build-il2cpp)
    build_arch="${BUILD_ARCH:-x64}"
    case "$build_arch" in
      x64)
        build_subdir="StandaloneWindows64"
        build_method_prefix="BuildWindows64"
        build_log_prefix="build-win64"
        unity_build_target="Win64"
        ;;
      x86)
        build_subdir="StandaloneWindows"
        build_method_prefix="BuildWindows32"
        build_log_prefix="build-win32"
        unity_build_target="Win"
        ;;
      *)
        echo "Invalid BUILD_ARCH '$build_arch'. Expected 'x64' or 'x86'." >&2
        exit 2
        ;;
    esac
    if [[ "$cmd" == "build-il2cpp" ]]; then
      build_method="SfmBuildTools.${build_method_prefix}Il2Cpp"
      build_log_name="${build_log_prefix}-il2cpp.log"
      build_suffix="-IL2CPP"
    else
      build_method="SfmBuildTools.${build_method_prefix}"
      build_log_name="${build_log_prefix}.log"
      build_suffix=""
    fi
    target_wsl_build_dir="${BUILD_DIR:-$REPO_ROOT/Builds/${build_subdir}${build_suffix}}"
    mkdir -p "$target_wsl_build_dir"
    SFM_BUILD_DIR="$(wslpath -w "$target_wsl_build_dir")"
    export SFM_BUILD_DIR
    run_unity_batch "$build_log_name" 0 -nographics -quit -buildTarget "$unity_build_target" -executeMethod "$build_method"
    grep -m 40 -E "\[SfmBuildHooks\]|\[SfmSceneFix\]|Error building Player|BuildFailedException|Shader error" "$WSL_LOG_DIR/$build_log_name" || true
    grep "\[SfmBuild\]" "$WSL_LOG_DIR/$build_log_name" || true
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
    run_ps "
      \$env:SEE_MASK_NOZONECHECKS = '1'
      \$args = @(
        '-disable-assembly-updater',
        '-projectPath', '${ps_win_project}',
        '-logFile', '${ps_win_log_dir}\\editor.log'
      )
      \$p = Start-Process -FilePath '${ps_win_unity_exe}' -WorkingDirectory '${ps_win_project}' -ArgumentList \$args -PassThru
      \$p.Id
    "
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
        run_ps "Stop-Process -Id $pid -Force"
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
