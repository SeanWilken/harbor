#!/usr/bin/env sh
# Install (or update) harbor-agent on this Mac as a LaunchAgent. No sudo.
#   deploy/install-mac.sh --hub http://<hub>:7420 --code ABCD-EFGH    # first install
#   deploy/install-mac.sh                                             # rebuild and restart, config kept
# Needs: the .NET 10 SDK (brew install --cask dotnet-sdk), git, and Tailscale on the hub's tailnet.
# Installs into ~/.local/share/harbor/agent with a link at ~/.local/bin/harbor-agent, config in
# ~/.config/harbor/harbor.json, log in ~/Library/Logs/harbor-agent.log.
# Uninstall: launchctl bootout gui/$(id -u)/local.harbor.agent, then delete the plist in
# ~/Library/LaunchAgents, ~/.local/share/harbor and the config.
set -eu
repo=$(cd "$(dirname "$0")/.." && pwd)
label=local.harbor.agent
share="$HOME/.local/share/harbor"
bin="$share/agent"
cfgdir="$HOME/.config/harbor"
config="$cfgdir/harbor.json"
plist="$HOME/Library/LaunchAgents/$label.plist"
log="$HOME/Library/Logs/harbor-agent.log"
domain="gui/$(id -u)"

hub=""
code=""
while [ $# -gt 0 ]; do
    case "$1" in
        --hub) hub="${2%/}"; shift 2 ;;
        --code) code="$2"; shift 2 ;;
        *) echo "usage: $0 [--hub http://<hub>:7420] [--code ABCD-EFGH]" >&2; exit 2 ;;
    esac
done

command -v dotnet >/dev/null 2>&1 || { echo "dotnet not found: brew install --cask dotnet-sdk" >&2; exit 1; }
command -v tailscale >/dev/null 2>&1 || [ -d /Applications/Tailscale.app ] \
    || echo "warning: Tailscale not found; the agent needs this Mac on the hub's tailnet" >&2

case "$(uname -m)" in
    arm64) rid=osx-arm64 ;;
    *) rid=osx-x64 ;;
esac

echo "building harbor-agent ($rid)..."
rm -rf "$bin.new"
dotnet publish "$repo/src/Harbor.Agent" -c Release -r "$rid" -o "$bin.new" --nologo -v q
# dotnet signs the apphost ad hoc; Apple silicon won't run it otherwise
codesign -v "$bin.new/harbor-agent"

if [ -f "$config" ]; then
    echo "keeping config $config"
    [ -z "$hub" ] || echo "note: --hub is ignored with an existing config; edit agent.hub there" >&2
else
    [ -n "$hub" ] || { echo "--hub is required on the first install, e.g. --hub http://100.101.1.10:7420" >&2; exit 2; }
    mkdir -p "$cfgdir"
    # Folders a background agent may read without privacy prompts: not Desktop, Documents,
    # Downloads or iCloud Drive (see docs/INSTALL.md).
    roots=""
    for r in "$HOME/Developer" "$HOME/src" "$HOME/repos" "$HOME/code"; do
        [ -d "$r" ] && roots="$roots${roots:+, }\"$r\""
    done
    [ -n "$roots" ] || echo "warning: none of ~/Developer, ~/src, ~/repos, ~/code exist; edit roots in $config" >&2
    cat > "$config" <<JSON
{
  "roots": [ $roots ],
  "ignore": [ "node_modules", ".cache", ".local", ".cargo", ".nuget", ".npm", ".venv", "venv", "target", "bin", "obj", "dist",
              "DerivedData", "Pods", ".build", "Library" ],
  "maxDepth": 4,
  "agent": { "hub": "$hub" }
}
JSON
    chmod 600 "$config"
    echo "wrote $config (roots: ${roots:-none})"
fi

launchctl bootout "$domain/$label" 2>/dev/null || true
rm -rf "$bin" && mv "$bin.new" "$bin"
mkdir -p "$HOME/.local/bin" "$HOME/Library/LaunchAgents" "$HOME/Library/Logs"
ln -sf "$bin/harbor-agent" "$HOME/.local/bin/harbor-agent"

if [ -n "$code" ]; then
    "$bin/harbor-agent" pair "$code" --config "$config"
fi

sed -e "s|@LABEL@|$label|g" -e "s|@AGENT@|$bin/harbor-agent|g" -e "s|@CONFIG@|$config|g" -e "s|@LOG@|$log|g" \
    "$repo/deploy/harbor-agent.plist" > "$plist"
plutil -lint -s "$plist"
launchctl bootstrap "$domain" "$plist"

# where this install came from, for the tray's "Update harbor..." later
printf '{ "repo": "%s", "installedAt": "%s" }\n' "$repo" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$share/install.json"

sleep 2
echo "harbor-agent: $(launchctl print "$domain/$label" 2>/dev/null | sed -n 's/^[[:space:]]*state = //p' | head -1)"
echo "log:    tail -f $log"
echo "status: harbor-agent status --config $config"
