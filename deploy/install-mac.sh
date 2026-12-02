#!/usr/bin/env sh
# Install (or update) harbor-agent and the harbor menu-bar app for the current macOS user. No sudo.
#
#   deploy/install-mac.sh --hub http://100.101.1.10:7420 --code 7KQ4-M2XP
#
# Needs: .NET 10 SDK (brew install --cask dotnet-sdk), git (Xcode command line tools), Tailscale
# logged in to the hub's tailnet. It
#   - builds Harbor.app into ~/Applications: the menu-bar tray, with harbor-agent in its own helper
#     app inside (Contents/Helpers/HarborAgent.app, so macOS can grant it Local Network access;
#     symlinked from ~/.local/bin/harbor-agent), signed ad hoc (HARBOR_SIGN_IDENTITY: a Developer ID
#     instead; see docs/MACOS_SIGNING.md),
#   - writes ~/.config/harbor/config.json on the first run (kept afterwards),
#   - runs the agent as a LaunchAgent (~/Library/LaunchAgents/local.harbor.agent.plist, log in
#     ~/Library/Logs/harbor-agent.log), starts the tray at login, and (re)starts both now.
# Re-run to update, or use the tray's "Update harbor...", which runs deploy/update-mac.sh.
# Uninstall: deploy/install-mac.sh --uninstall (keeps the config).
set -eu

usage() {
    sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'
    echo "options: --hub <url>  --code <XXXX-XXXX>  --machine <name>  --roots '<dir> <dir>...'  --uninstall"
}

hub=""; code=""; machine=""; roots=""; uninstall=0
while [ $# -gt 0 ]; do
    case "$1" in
        --hub) hub=${2:?--hub needs a URL}; shift 2 ;;
        --code) code=${2:?--code needs a code}; shift 2 ;;
        --machine) machine=${2:?--machine needs a name}; shift 2 ;;
        --roots) roots=${2:?--roots needs folders}; shift 2 ;;
        --uninstall) uninstall=1; shift ;;
        -h|--help) usage; exit 0 ;;
        *) echo "unknown option: $1" >&2; usage >&2; exit 2 ;;
    esac
done

[ "$(uname -s)" = Darwin ] || { echo "install-mac.sh is for macOS; on Linux use install-hub.sh or the systemd unit" >&2; exit 1; }

repo=$(cd "$(dirname "$0")/.." && pwd)
share="$HOME/.local/share/harbor"
cfgdir="$HOME/.config/harbor"
config="$cfgdir/config.json"
agents="$HOME/Library/LaunchAgents"
agent_label=local.harbor.agent
tray_label=local.harbor.tray
agent_plist="$agents/$agent_label.plist"
tray_plist="$agents/$tray_label.plist"
app="$HOME/Applications/Harbor.app"
log="$HOME/Library/Logs/harbor-agent.log"
domain="gui/$(id -u)"

stop_all() {
    # "not loaded" / "no such process" are fine
    launchctl bootout "$domain/$agent_label" 2>/dev/null || true
    pkill -x harbor-tray 2>/dev/null || true
}

if [ "$uninstall" = 1 ]; then
    stop_all
    launchctl bootout "$domain/$tray_label" 2>/dev/null || true
    rm -f "$agent_plist" "$tray_plist" "$HOME/.local/bin/harbor-agent"
    rm -rf "$share" "$app"
    echo "harbor removed (config kept in $cfgdir, log in $log)"
    exit 0
fi

need() { command -v "$1" >/dev/null 2>&1 || { echo "$1 not found: $2" >&2; exit 1; }; }
need dotnet "install the .NET 10 SDK (brew install --cask dotnet-sdk)"
need git "install the Xcode command line tools (xcode-select --install)"
command -v tailscale >/dev/null 2>&1 || [ -d /Applications/Tailscale.app ] ||
    echo "warning: Tailscale not found; the agent needs this Mac on the hub's tailnet" >&2

if [ -z "$hub" ] && [ -f "$config" ]; then
    hub=$(sed -n 's/.*"hub"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$config" | head -n 1)
fi
[ -n "$hub" ] || { echo "--hub is required on the first install, e.g. --hub http://100.101.1.10:7420" >&2; exit 2; }

case "$(uname -m)" in
    arm64) rid=osx-arm64 ;;
    *) rid=osx-x64 ;;
esac

echo "building harbor-agent and the tray ($rid)..."
rm -rf "$share/agent.new" "$share/tray.new"
dotnet publish "$repo/src/Harbor.Agent" -c Release -r "$rid" -o "$share/agent.new" --nologo -v q
dotnet publish "$repo/src/Harbor.Tray" -c Release -r "$rid" -o "$share/tray.new" --nologo -v q

# Harbor.app: Info.plist (LSUIElement: menu bar only), the publish output in Contents/MacOS, an icon,
# and the agent as a helper app of its own. A bare executable gets no Local Network access (every
# MAC reads 02:00:00:00:00:00); an app whose Info.plist says why it wants it does.
echo "assembling $app ..."
count=$(git -C "$repo" rev-list --count HEAD 2>/dev/null || echo 0)
bundle="$share/Harbor.app.new"
helper="$bundle/Contents/Helpers/HarborAgent.app"
rm -rf "$bundle"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources" "$helper/Contents/MacOS"
version() { sed -e "s/__VERSION__/0.$count/" -e "s/__BUILD__/$count/" "$1"; }
version "$repo/deploy/macos/Info.plist" > "$bundle/Contents/Info.plist"
version "$repo/deploy/macos/Agent-Info.plist" > "$helper/Contents/Info.plist"
printf 'APPL????' > "$bundle/Contents/PkgInfo"
printf 'APPL????' > "$helper/Contents/PkgInfo"
cp -R "$share/tray.new/." "$bundle/Contents/MacOS/"
cp "$share/agent.new/harbor-agent" "$helper/Contents/MacOS/"
rm -rf "$share/tray.new" "$share/agent.new"
# debug symbols and the crash-dump helper aren't needed to run (and createdump would need signing too)
rm -f "$bundle/Contents/MacOS/createdump" "$bundle/Contents/MacOS/"*.pdb
if command -v iconutil >/dev/null 2>&1; then
    iconset="$share/harbor.iconset"
    rm -rf "$iconset" && mkdir -p "$iconset"
    for s in 16 32 128 256 512; do
        sips -z "$s" "$s" "$repo/ui/public/icon-512.png" --out "$iconset/icon_${s}x${s}.png" >/dev/null
        d=$((s * 2)); [ "$d" -gt 512 ] && d=512
        sips -z "$d" "$d" "$repo/ui/public/icon-512.png" --out "$iconset/icon_${s}x${s}@2x.png" >/dev/null
    done
    iconutil -c icns "$iconset" -o "$bundle/Contents/Resources/harbor.icns" || echo "warning: no app icon" >&2
    rm -rf "$iconset"
fi

# Sign. Apple silicon runs nothing unsigned; ad hoc ("-") is enough for a build made on this Mac.
# With a Developer ID, sign inside-out with the hardened runtime so the result can be notarized.
identity=${HARBOR_SIGN_IDENTITY:--}
if [ "$identity" = "-" ]; then
    codesign --force --deep --sign - "$bundle"
else
    ent="$repo/deploy/macos/entitlements.plist"
    sign() { codesign --force --timestamp --options runtime --entitlements "$ent" --sign "$identity" "$@"; }
    find "$bundle/Contents/MacOS" -type f -name '*.dylib' | while read -r f; do sign "$f"; done
    sign "$helper/Contents/MacOS/harbor-agent"
    sign "$helper"
    sign "$bundle/Contents/MacOS/harbor-tray"
    sign "$bundle"
fi
codesign --verify --strict --deep "$bundle"

stop_all
sleep 1
rm -rf "$share/agent" # where earlier installs kept a bare harbor-agent
mkdir -p "$HOME/Applications"
rm -rf "$app" && mv "$bundle" "$app"
mkdir -p "$HOME/.local/bin" "$agents" "$HOME/Library/Logs"
agent="$app/Contents/Helpers/HarborAgent.app/Contents/MacOS/harbor-agent"
ln -sf "$agent" "$HOME/.local/bin/harbor-agent"

# JSON string escaping for paths and names
js() { printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'; }

if [ -f "$config" ]; then
    echo "keeping existing config $config"
else
    # Not ~/Desktop, ~/Documents or ~/Downloads: macOS asks before a background process reads those.
    [ -n "$roots" ] || roots="$HOME/Developer $HOME/src $HOME/repos $HOME/Projects"
    [ -n "$machine" ] || machine=$(scutil --get LocalHostName 2>/dev/null || hostname -s)
    machine=$(printf '%s' "$machine" | tr '[:upper:]' '[:lower:]')
    list=""
    for r in $roots; do
        [ -d "$r" ] || continue
        list="$list${list:+, }\"$(js "$r")\""
    done
    [ -n "$list" ] || echo "warning: none of the roots exist ($roots); edit roots in $config" >&2
    mkdir -p "$cfgdir"
    cat > "$config" <<JSON
{
  "machine": "$(js "$machine")",
  "roots": [$list],
  "ignore": ["node_modules", "Library", ".cache", "DerivedData", "Pods", ".build", ".venv", "target", "bin", "obj", "dist"],
  "skipHidden": true,
  "maxDepth": 4,
  "agent": { "hub": "$(js "${hub%/}")" }
}
JSON
    echo "wrote $config (roots: ${list:-none})"
fi

# keep the log from growing without bound (newsyslog needs root)
if [ -f "$log" ] && [ "$(wc -c < "$log")" -gt 10000000 ]; then mv "$log" "$log.1"; fi

# fill a plist template: launchd doesn't expand ~ or $HOME. Values are XML-escaped, then escaped
# for sed's replacement text.
xq() { printf '%s' "$1" | sed -e 's/&/\&amp;/g' -e 's/</\&lt;/g' -e 's/>/\&gt;/g' -e 's/[\\|&]/\\&/g'; }
fill() {
    sed -e "s|__AGENT__|$(xq "$agent")|g" -e "s|__CONFIG__|$(xq "$config")|g" \
        -e "s|__LOG__|$(xq "$log")|g" -e "s|__HOME__|$(xq "$HOME")|g" \
        -e "s|__TRAY__|$(xq "$app/Contents/MacOS/harbor-tray")|g" "$1"
}
fill "$repo/deploy/macos/$agent_label.plist" > "$agent_plist"
fill "$repo/deploy/macos/$tray_label.plist" > "$tray_plist"
plutil -lint -s "$agent_plist" "$tray_plist"

# where this install came from, for the tray's "Update harbor..."
printf '{ "repo": "%s", "config": "%s", "installedAt": "%s" }\n' \
    "$(js "$repo")" "$(js "$config")" "$(date -u +%Y-%m-%dT%H:%M:%SZ)" > "$share/install.json"

if [ -n "$code" ]; then
    "$agent" pair "$code" --config "$config"
fi

# right after a bootout launchd can still be tearing the old job down ("Input/output error")
tries=0
until launchctl bootstrap "$domain" "$agent_plist" 2>/dev/null; do
    tries=$((tries + 1))
    [ "$tries" -lt 5 ] || { launchctl bootstrap "$domain" "$agent_plist"; exit 1; }
    sleep 1
done
echo "harbor-agent: started ($agent_label). Log: tail -f $log"

# The tray's LaunchAgent starts it at the next login; start it now as well
open "$app"
echo "tray: started (menu bar); it turns green once the hub accepts this Mac (within a minute with a code)"
echo "check any time: harbor-agent status --config $config"
