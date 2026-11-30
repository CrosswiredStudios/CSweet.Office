#!/usr/bin/env bash
# The reviewed pin selects one immutable disk; publishing a candidate does not change it.
set -euo pipefail
root=$(cd -- "$(dirname -- "$0")/../.." && pwd)
output=$1
pin="$root/release/hosted-runtime-image.json"
export IMAGE_SHA256
IMAGE_SHA256=$(jq -er '.guestImageSha256 | select(test("^[0-9a-f]{64}$"))' "$pin")
parts=$(jq -er '.parts | select(type == "number" and floor == . and . >= 1 and . <= 16)' "$pin")
base="https://github.com/CrosswiredStudios/CSweet.Office/releases/download/runtime-ubuntu-${IMAGE_SHA256:0:12}"
mkdir -p "$output"
export IMAGE_URL="$base/csweet-agent-guest.vhdx" IMAGE_PARTS=''
if ((parts > 1)); then export IMAGE_URL="$IMAGE_URL.part001" IMAGE_PARTS="$parts"; fi
bash "$root/scripts/release/receive-hosted-compute-image.sh" "$output/csweet-agent-guest.vhdx"
curl --fail --location --proto '=https' --proto-redir '=https' --retry 3 \
  --max-filesize 16384 --output "$output/guest-image-profile.json" "$base/guest-image-profile.json"
jq -e --arg digest "$IMAGE_SHA256" \
  '.guestImageSha256 == $digest and .guestBrokerProtocolVersion == "1.1" and .environmentProfile == "software-development-polyglot-v1"' \
  "$output/guest-image-profile.json" >/dev/null
