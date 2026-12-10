#!/bin/bash
# Rule 18: the HIPC protocol version is defined on both sides and must match; then a live ipc_hello round-trip.
ROOT=$(cd "$(dirname "$0")/.." && pwd)
cpp=$(sed -nE 's/^#define HIPC_PROTOCOL_VERSION ([0-9]+).*/\1/p' "$ROOT/Editor/intern/engine-host/hz_ipc.h")
cs=$(sed -nE 's/.*const int HipcProtocolVersion = ([0-9]+);.*/\1/p' "$ROOT/Editor/app/Core/HENGINEController.cs")
[ -n "$cpp" ] && [ "$cpp" = "$cs" ] || { echo "FAIL: HIPC version C++=$cpp C#=$cs"; exit 1; }
core="$ROOT/Editor/app/Bridge/Binaries/linux-x64/HENGINECore"
[ -x "$core" ] || { echo "PASS (versions match: $cpp; HENGINECore not built, round-trip skipped)"; exit 0; }
reply=$(echo "{\"type\": \"ipc_hello\", \"protocol\": $cpp}" | timeout 5 "$core" 2>/dev/null | grep -m1 '"type": "hello"')
echo "$reply" | grep -q "\"protocol\": $cpp" && echo "$reply" | grep -q '"ipc_attach_viewport"' \
  && echo "PASS (protocol $cpp, round-trip OK)" || { echo "FAIL: reply was: $reply"; exit 1; }
