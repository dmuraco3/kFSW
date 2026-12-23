#!/usr/bin/env bash
set -euo pipefail

# Builds the kwasm_native Rust cdylib for Linux x64 or macOS x64.
# Note: KSP 1.12.5 on macOS runs as x86_64 under Rosetta 2 on Apple Silicon,
# so the default target on Darwin is x86_64-apple-darwin (never aarch64).

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
NATIVE_CRATE_DIR="${REPO_ROOT}/src/kWASM.Native"

detect_default_target() {
  case "$(uname -s)" in
    Linux)
      echo "x86_64-unknown-linux-gnu"
      ;;
    Darwin)
      # KSP 1.12.5 runs under Rosetta 2 on Apple Silicon -> must be x86_64-apple-darwin
      echo "x86_64-apple-darwin"
      ;;
    MINGW*|MSYS*|CYGWIN*)
      echo "x86_64-pc-windows-msvc"
      ;;
    *)
      echo "Unsupported host OS '$(uname -s)'; pass --target explicitly." >&2
      exit 1
      ;;
  esac
}

get_lib_name() {
  case "$1" in
    *-windows-*)
      echo "kwasm_native.dll"
      ;;
    *-apple-darwin)
      echo "libkwasm_native.dylib"
      ;;
    *)
      echo "libkwasm_native.so"
      ;;
  esac
}

usage() {
  cat <<'EOF'
Usage: scripts/build-native.sh [OPTIONS]

Options:
  --target <triple>     Rust target triple (defaults: x86_64-unknown-linux-gnu on Linux,
                        x86_64-apple-darwin on macOS for KSP 1.12.5 Rosetta 2)
  --profile <profile>   Cargo profile: 'release' (default) or 'debug'
  --test                Run `cargo test --locked` in src/kWASM.Native before building
  --copy-to-gamedata    Copy built library to GameData/kFSW/Plugins/PluginData/x86_64/
  -h, --help            Show this help message
EOF
}

TARGET="$(detect_default_target)"
PROFILE="release"
RUN_TESTS=false
COPY_TO_GAMEDATA=false

while [[ $# -gt 0 ]]; do
  case "$1" in
    --target)
      [[ $# -ge 2 ]] || { echo "Error: --target requires a value." >&2; exit 1; }
      TARGET="$2"
      shift 2
      ;;
    --target=*)
      TARGET="${1#*=}"
      shift
      ;;
    --profile)
      [[ $# -ge 2 ]] || { echo "Error: --profile requires a value." >&2; exit 1; }
      PROFILE="$2"
      shift 2
      ;;
    --profile=*)
      PROFILE="${1#*=}"
      shift
      ;;
    --test)
      RUN_TESTS=true
      shift
      ;;
    --copy-to-gamedata)
      COPY_TO_GAMEDATA=true
      shift
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      echo "Unknown option: $1" >&2
      usage >&2
      exit 1
      ;;
  esac
done

case "${PROFILE}" in
  release|debug)
    ;;
  *)
    echo "Error: --profile must be 'release' or 'debug' (got '${PROFILE}')." >&2
    exit 1
    ;;
esac

LIB_NAME="$(get_lib_name "${TARGET}")"

if [[ ! -d "${NATIVE_CRATE_DIR}" ]]; then
  echo "Error: native crate directory not found: ${NATIVE_CRATE_DIR}" >&2
  exit 1
fi

pushd "${NATIVE_CRATE_DIR}" >/dev/null
if [[ "${RUN_TESTS}" == "true" ]]; then
  echo "Running kwasm_native tests..."
  cargo test --locked
fi

CARGO_ARGS=(build --locked --target "${TARGET}")
if [[ "${PROFILE}" == "release" ]]; then
  CARGO_ARGS+=(--release)
fi

echo "Building kwasm_native (${PROFILE}, target=${TARGET})..."
cargo "${CARGO_ARGS[@]}"
popd >/dev/null

BUILT_PATH="${NATIVE_CRATE_DIR}/target/${TARGET}/${PROFILE}/${LIB_NAME}"
if [[ ! -f "${BUILT_PATH}" ]]; then
  echo "Error: expected built library was not found at: ${BUILT_PATH}" >&2
  exit 1
fi

echo "Built: ${BUILT_PATH}"

if [[ "${PROFILE}" == "release" ]]; then
  RELEASE_STAGE_DIR="${NATIVE_CRATE_DIR}/target/release"
  mkdir -p "${RELEASE_STAGE_DIR}"
  cp -f "${BUILT_PATH}" "${RELEASE_STAGE_DIR}/${LIB_NAME}"
  echo "Staged for kWASM.csproj: ${RELEASE_STAGE_DIR}/${LIB_NAME}"
fi

if [[ "${COPY_TO_GAMEDATA}" == "true" ]]; then
  GAMEDATA_PLUGIN_DIR="${REPO_ROOT}/GameData/kFSW/Plugins/PluginData/x86_64"
  mkdir -p "${GAMEDATA_PLUGIN_DIR}"
  cp -f "${BUILT_PATH}" "${GAMEDATA_PLUGIN_DIR}/${LIB_NAME}"
  echo "Copied to GameData: ${GAMEDATA_PLUGIN_DIR}/${LIB_NAME}"
fi
