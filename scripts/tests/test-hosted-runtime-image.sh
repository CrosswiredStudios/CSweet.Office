#!/usr/bin/env bash
set -euo pipefail
root=$(cd -- "$(dirname -- "$0")/../.." && pwd)
fixture=$(mktemp -d)
trap 'rm -rf -- "$fixture"' EXIT
mkdir -p "$fixture/repo/scripts/release" "$fixture/repo/release" "$fixture/server" "$fixture/bin"
cp "$root/scripts/release/"{receive-hosted-runtime-image.sh,receive-hosted-compute-image.sh} "$fixture/repo/scripts/release/"
printf 'registered runtime image\n' > "$fixture/server/csweet-agent-guest.vhdx"
digest=$(sha256sum "$fixture/server/csweet-agent-guest.vhdx" | cut -d ' ' -f1)
jq -n --arg d "$digest" '{guestImageSha256:$d,parts:1}' > "$fixture/repo/release/hosted-runtime-image.json"
jq -n --arg d "$digest" '{guestImageSha256:$d,guestBrokerProtocolVersion:"1.1",environmentProfile:"software-development-polyglot-v1"}' > "$fixture/server/guest-image-profile.json"
export SERVER="$fixture/server" TAG="runtime-ubuntu-${digest:0:12}"
cat > "$fixture/bin/curl" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
while (($#)); do
    case "$1" in
        --output) output=$2; shift 2 ;;
        https://*) url=$1; shift ;;
        *) shift ;;
    esac
done
file=${url##*/}
[[ $url == "https://github.com/CrosswiredStudios/CSweet.Office/releases/download/$TAG/$file" ]]
cp "$SERVER/$file" "$output"
SH
chmod +x "$fixture/bin/curl"
export PATH="$fixture/bin:$PATH"
receive="$fixture/repo/scripts/release/receive-hosted-runtime-image.sh"
bash "$receive" "$fixture/valid"
cmp "$fixture/server/csweet-agent-guest.vhdx" "$fixture/valid/csweet-agent-guest.vhdx"
jq '.guestBrokerProtocolVersion="2.0"' "$fixture/server/guest-image-profile.json" > "$fixture/profile"
mv "$fixture/profile" "$fixture/server/guest-image-profile.json"
if bash "$receive" "$fixture/incompatible"; then echo 'Accepted incompatible guest protocol' >&2; exit 1; fi
jq '.guestBrokerProtocolVersion="1.1"' "$fixture/server/guest-image-profile.json" > "$fixture/profile"
mv "$fixture/profile" "$fixture/server/guest-image-profile.json"
printf 'different bytes\n' > "$fixture/server/csweet-agent-guest.vhdx"
if bash "$receive" "$fixture/corrupt"; then echo 'Accepted an unpinned disk' >&2; exit 1; fi
echo 'Verified runtime download, protocol rejection and disk digest rejection.'
