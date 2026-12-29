#!/usr/bin/env bash
# Builds cx_dlss.dll (native/dlss/cxdlss.cpp plus NGX's static library, /MT) into <out dir> and copies NVIDIA's signed
# release runtime nvngx_dlss.dll beside it, under MSVC in Git Bash inside a VS x64 developer shell (cl on PATH).
# build-win-native.sh calls it; it also runs on its own. The SDK comes from DLSS_SDK (tools/paths.py) and never enters
# this tree. Without a complete SDK it builds nothing, clears a stale DLL and exits 0: the build ships no DLSS.
# Usage: native/dlss/build-dlss.sh [out dir, default build]
set -euo pipefail
cd "$(dirname "$0")/../.."
OUT=${1:-build}
mkdir -p "$OUT"
rm -f "$OUT/cx_dlss.dll" "$OUT/nvngx_dlss.dll" "$OUT/dlss_sdk.txt" "$OUT/cxdlss.obj"
SDK=$(python tools/paths.py DLSS_SDK 2>/dev/null || true)
NGX_LIB="$SDK/lib/Windows_x86_64/x64/nvsdk_ngx_s.lib"
NGX_RT="$SDK/lib/Windows_x86_64/rel/nvngx_dlss.dll"
VKH=build/deps/Vulkan-Headers-vulkan-sdk-1.4.363.0/include
if [ -z "$SDK" ] || [ ! -f "$NGX_LIB" ] || [ ! -f "$NGX_RT" ] || [ ! -f "$SDK/include/nvsdk_ngx_vk.h" ]; then
  echo ">> no complete DLSS SDK (DLSS_SDK unset, or its lib, rel runtime or headers missing): this build ships no NVIDIA DLSS" >&2
  exit 0
fi
[ -f "$VKH/vulkan/vulkan.h" ] || { echo "!! $VKH is missing: build-win-native.sh fetches it for FSR first" >&2; exit 1; }
# MSVC's linker sits beside cl (a bare "link" in Git Bash is coreutils' link). LIB and LINK are MSVC's own
# environment (the library path, extra linker options), so no variable here takes either name.
LINKER="$(dirname "$(command -v cl)")/link.exe"
[ -f "$LINKER" ] || { echo "!! no MSVC link.exe beside cl ($LINKER)" >&2; exit 1; }
echo ">> building cx_dlss.dll (NVIDIA DLSS Super Resolution, MSVC) from $SDK"
# -Brepro on both: no timestamp in the image, so the same sources and SDK give the same bytes.
cl -nologo -c -std:c++17 -O2 -MT -EHsc -DNDEBUG -Brepro -I"$SDK/include" -I"$VKH" native/dlss/cxdlss.cpp -Fo"$OUT/cxdlss.obj"
"$LINKER" -nologo -dll -Brepro -out:"$OUT/cx_dlss.dll" "$OUT/cxdlss.obj" "$NGX_LIB" advapi32.lib user32.lib
cp "$NGX_RT" "$OUT/nvngx_dlss.dll"
printf '%s\n' "$SDK" > "$OUT/dlss_sdk.txt"
echo ">> cx_dlss.dll and the release nvngx_dlss.dll are in $OUT/"
