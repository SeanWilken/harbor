# Installing harbor

Three roles: one **hub**, **agents** on every machine, and the **tray** on desktops. All
traffic stays on the tailnet; agents only connect out.

## 1. Hub

```sh
deploy/install-pg.sh     # once: PostgreSQL in a podman quadlet
deploy/install-hub.sh    # hub + its own agent as a systemd user service, tray at login
```

`install-hub.sh` builds the UI and the hub, installs them under `~/.local/share/harbor`, copies
`harbor.json` to `~/.config/harbor/hub.json` (mode 600) on the first run, enables `harbor-hub`, and
restarts a running tray so it picks up the new build. Re-run it to update, or use the tray:

- **Update harbor…** runs `deploy/update-linux.sh` in a terminal: `git pull --ff-only` in the
  checkout recorded in `~/.local/share/harbor/install.json`, then the installer again (config kept).
- **Restart hub + agent** restarts the `harbor-hub` unit (`harbor-agent` on agent-only machines,
  where the item reads **Restart agent**). The web UI drops for a few seconds.
- **Agent log** opens a terminal following `journalctl --user -u harbor-hub`.

Optional:

- `loginctl enable-linger "$USER"`: keep the hub running when you're logged out.
- HTTPS for phones/iPads: `sudo tailscale serve --bg --https=7443 http://127.0.0.1:7425` (README).

## 2. Pair a machine

On the hub: tray → **Pair a device…**, or the web UI → Pending → **pair a device**. It shows a
one-time code (10 minutes, one use) and the hub address agents should use.

## 3. Windows (tray + agent)

Needs the .NET 10 SDK and Git (`winget install Microsoft.DotNet.SDK.10 Git.Git`) and Tailscale
logged in to the same tailnet. From a checkout of this repository:

```powershell
powershell -ExecutionPolicy Bypass -File deploy\install-windows.ps1 -Hub http://100.101.1.10:7420 -Code ABCD-EFGH
```

It builds `harbor-agent.exe` and `harbor-tray.exe` into `%LOCALAPPDATA%\harbor\bin`, writes
`%USERPROFILE%\.config\harbor\config.json` (roots: whichever of `~\source`, `~\Documents`,
`~\Developer`, `~\repos`, `C:\src` exist; pass `-Roots` to choose), adds a "harbor" shortcut to
Startup and the Start menu (to start it again after quitting) and starts the tray. The tray runs the agent hidden (no console window) and restarts it if it exits; "Agent log"
in its menu shows the agent's output. Without `-Code`, approve the machine in the hub's Pending tab,
or use the tray's **Pair with hub…** later.

Check: `& "$env:LOCALAPPDATA\harbor\bin\harbor-agent.exe" status`.

**Updates:** every agent reports its harbor build (git commit). When the hub knows newer harbor
commits (from any machine's clone, including unpushed local ones), the machine card shows "N newer"
and the tray's **Update harbor…** item adds the count. The item is always there on Windows (the hub
only learns of new commits when a machine with a clone rescans) and runs
`deploy\update-windows.ps1`: `git pull --ff-only` in the checkout the installer ran from, then the
installer again (config kept). **Sync now** (tray) and **sync** (web header, key `S`) make every
linked machine rescan and report at once, so the hub knows of a fresh commit right away; the tray
also syncs its own machine when the hub refuses it. **Restart agent** restarts the agent alone; **Quit** stops the tray
and the agent. **Start at login** toggles the Startup shortcut. **Role** (when the config declares
`roles`) switches this machine's role; see [ROLES.md](ROLES.md).

## 4. Linux machines and the Raspberry Pi (agent only)

```sh
dotnet publish src/Harbor.Agent -c Release -r linux-arm64 -o out   # linux-x64 for PCs
scp out/harbor-agent pi:~/.local/bin/
# on the machine:
harbor-agent pair ABCD-EFGH --hub http://100.101.1.10:7420 --config ~/.config/harbor/harbor.json
```

Then edit `roots` in that config, install `deploy/harbor-agent.service` (systemd user unit; steps
inside), and `loginctl enable-linger "$USER"` on a headless machine. `harbor-agent status` shows the
tether state; on a desktop add the tray (`deploy/harbor-tray.desktop`).

## 5. macOS (agent + menu-bar app)

Needs the .NET 10 SDK (`brew install --cask dotnet-sdk`), git (`xcode-select --install`) and
Tailscale logged in to the same tailnet. From a checkout of this repository, no sudo:

```sh
deploy/install-mac.sh --hub http://100.101.1.10:7420 --code ABCD-EFGH
```

It builds `Harbor.app` into `~/Applications`, the menu-bar tray with `harbor-agent` inside it as a
helper app (`Contents/Helpers/HarborAgent.app`, linked from `~/.local/bin/harbor-agent`), writes `~/.config/harbor/config.json` on the first run
(`--roots '<dir> <dir>'` to choose; by default whichever of `~/Developer`, `~/src`, `~/repos`,
`~/Projects` exist), then starts the agent as a LaunchAgent (`local.harbor.agent`, restarted if it
exits, low priority, log in `~/Library/Logs/harbor-agent.log`) and the tray in the menu bar (no Dock
icon). Both start again at login. `--machine` sets the name; without `--code`, approve the Mac in the
hub's Pending tab.

**Local Network access.** macOS hides MAC addresses and the ARP table from a process without it, so
the hub couldn't tell this Mac's Wi-Fi from another network on the same subnet. The agent runs from
its own app bundle so that macOS can grant it: if macOS asks, allow "harbor agent" to find devices
on your local network (System Settings → Privacy & Security → Local Network); running from the
helper app was enough on the test Mac, which never asked. An ad hoc
signed build changes identity with each rebuild, so macOS may ask again after an update.

Keep `roots` out of `~/Desktop`, `~/Documents`, `~/Downloads` and iCloud Drive: macOS asks before a
background process reads those, or silently refuses.
A denied folder is skipped, not fatal.

What the agent reports on a Mac: CPU, memory (Activity Monitor's "available"), load, uptime
(including sleep), input idle, the data volume (APFS system volumes and Xcode's simulator images are
left out), Wi-Fi versus Ethernet, the tailnet, and Homebrew formulae and casks with their upgrades
(`brew` and `cask` sets). There are no GPU figures (Apple's need root) and no power profiles (`pmset`
needs root): a role's `power` is noted as unavailable, not failed. Roles that stop apps ask them to
quit through AppleScript, and the first time macOS asks whether harbor-agent may control that app
(System Settings → Privacy & Security → Automation). Services can check a LaunchAgent with
`{ "kind": "launchd", "label": "…" }`. A closed lid stops the agent, and after three missed pushes
the hub marks the Mac offline, which is right.

To look before installing: `dotnet test tests/Harbor.Tests`, then
`dotnet publish src/Harbor.Agent -c Release -r osx-arm64 -o out` and
`out/harbor-agent snapshot --config <config>` prints what a push would carry.

The tray works as on Linux: **Update harbor…** runs `deploy/update-mac.sh` in Terminal
(`git pull --ff-only`, then the installer again, config kept), **Restart agent** is `launchctl
kickstart -k`, **Agent log** follows the log file in Terminal, and **Start at login** writes or
removes `~/Library/LaunchAgents/local.harbor.tray.plist`. `deploy/install-mac.sh --uninstall`
removes everything but the config.

Check: `harbor-agent status`, `launchctl print gui/$(id -u)/local.harbor.agent`. Builds are signed
ad hoc, which is all a Mac needs for code built on it; [MACOS_SIGNING.md](MACOS_SIGNING.md) covers
Developer ID signing and notarization.

## 6. iPads and phones

Harbor and each machine's desktop viewer are separate Home Screen apps.

1. On the hub, once: `sudo tailscale serve --bg --https=7443 http://127.0.0.1:7425` (needs
   `"serveListen": "http://127.0.0.1:7425"` in the hub config). The hub derives its HTTPS address,
   `https://<hub>.<tailnet>.ts.net:7443`; set `hub.browserUrl` to override it.
2. In harbor, the header's **on iPad** shows that address as a QR code and checks that it answers.
3. On the iPad: Tailscale signed in to the same tailnet, scan the code, Share → **Add to Home Screen**.
   Your Tailscale login decides what you see (`hub.admins`: everything; `hub.viewers`: read-only).

**Desktop view and Remote control** come from each machine's own config:

```json
"access": [
  { "kind": "display", "url": "https://<machine>.<tailnet>.ts.net" },
  { "kind": "rdp", "host": "<machine>" },
  { "kind": "ssh", "host": "<machine>", "user": "<login>" }
]
```

`display` links to a desktop viewer page (e.g. DisplayOverInternet's receiver), which pairs each
device itself with a one-time code from that machine. The same dialog shows a QR per viewer.

**One app for every machine.** The hub also serves each viewer at
`https://<hub>.<tailnet>.ts.net:7443/display/<machine>/`, passing requests through with the path
unchanged; media still goes straight between the iPad and the machine. The viewer must be mounted
there (DisplayOverInternet: `"mount": { "path": "/display/<machine>", "origins": ["https://<hub>.<tailnet>.ts.net:7443"] }`
in its `config/poc.json`). When it answers, Desktop view says "through harbor" and opens inside the
harbor app, so the pairing lives in harbor's Home Screen app. The hub forwards only to a `display`
URL on that machine's own tailnet name, never logs or keeps the viewer's cookie or pairing request,
and treats a pairing made directly and one made through harbor as two separate devices.

Agents pick up config edits by themselves: they check the file every few seconds and restart when it
changes to something that loads. `rdp` opens Windows App (Remote Desktop) with that host;
Windows asks for its own sign-in, and the PC needs Remote Desktop turned on (Windows Pro).

`ssh` adds a Terminal tile (an `ssh://` link: Terminal on a Mac, Blink or Termius on iPad) and
**Quick Launch** on that machine's repos: open a repo row to copy a command that starts a shell,
Codex, Claude, OpenCode or agy in that checkout, or open it in VS Code (Remote - SSH). The command
runs in your own terminal with your device's ssh keys; harbor never holds a key or opens a session.
Use OpenSSH with keys only (no passwords). With tmux on the host, each launch is a new tmux session
that survives a closed laptop, and the repo row lists them to reconnect. Linux and macOS hosts only.
The first connection asks you to confirm the host's key: check it before you accept.

**macOS:** see section 5; [MACOS_PORT.md](MACOS_PORT.md) is the porting brief.

## What's not verified yet

- The Windows script and the tray on real Windows (both build for win-x64 here; neither has run on
  Windows).
- The tray icon on Raspberry Pi OS's panel.
- The `rdp://` link on iPad's Windows App, and dragging tabs to reorder on iPad Safari.
- Role actions on Windows: `powercfg /setactive` as a standard user, starting apps and `steam://` URLs
  from the agent, and closing apps by their main window.
- Quick Launch commands end to end from a Mac, iPad or Windows client (the quoting is tested
  against a real shell here; the ssh hop and tmux sessions aren't).
- On macOS, these have run on a Mac: `install-mac.sh`, both LaunchAgents, ad hoc `codesign`,
  Harbor.app in the menu bar, pairing, the agent's readings (MAC and gateway MAC included, from the
  helper app), a `launchd` service check, `harbor-agent status`, and Quick Launch over ssh into the
  Mac. Not yet: the `xcode` role switch (`open -a` and the AppleScript quit), coming back after a
  logout or reboot, the tray's Restart, Log, Update and Start at login items, Developer ID signing
  and notarization, and memory use after a day.
- The `/display/<machine>/` pass-through end to end (pairing and the signaling WebSocket) against a mounted viewer.
