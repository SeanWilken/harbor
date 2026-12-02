#!/usr/bin/env sh
# Update harbor-agent on this Mac: fast-forward the checkout it was installed from, then re-run the
# installer (rebuild, keep config, restart the LaunchAgent).
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
echo "Updating $repo ..."
if ! git -C "$repo" pull --ff-only; then
    echo "git pull --ff-only failed (local changes or diverged?); resolve in $repo and re-run" >&2
    exit 1
fi
"$repo/deploy/install-mac.sh"
echo "Done."
