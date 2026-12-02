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

## 4b. macOS (agent only)

Needs the .NET 10 SDK (`brew install --cask dotnet-sdk`), git (Xcode or its command line tools)
and Tailscale on the hub's tailnet. From a checkout of this repository:

```sh
dotnet test tests/Harbor.Tests                  # optional: the suite runs on macOS too
deploy/install-mac.sh --hub http://100.101.1.10:7420 --code ABCD-EFGH
```

It builds `harbor-agent` for `osx-arm64` (or `osx-x64` on an Intel Mac) into
`~/.local/share/harbor/agent`, links `~/.local/bin/harbor-agent`, writes
`~/.config/harbor/harbor.json` on the first run (roots: whichever of `~/Developer`, `~/src`,
`~/repos`, `~/code` exist), and installs the LaunchAgent `local.harbor.agent` from
`deploy/harbor-agent.plist`. It runs at login, restarts after any exit, and runs at low priority.
Re-run it, or `deploy/update-mac.sh` (`git pull --ff-only`, then install), to update; the config is
kept. No sudo anywhere.

- Log: `tail -f ~/Library/Logs/harbor-agent.log`. State: `launchctl print gui/$(id -u)/local.harbor.agent`.
- Check: `harbor-agent status --config ~/.config/harbor/harbor.json`.
- One-off look without installing: `dotnet publish src/Harbor.Agent -c Release -r osx-arm64 -o out`,
  then `out/harbor-agent snapshot --config <config>` prints what a push would carry.
- **Keep roots out of `~/Desktop`, `~/Documents`, `~/Downloads` and iCloud Drive.** macOS privacy
  controls (TCC) prompt for, or silently deny, a background agent reading them. A denied folder is
  skipped, not fatal. `~/Developer` is the usual place.
- **Roles that stop apps** ask them to quit through AppleScript. The first time, macOS asks whether
  harbor-agent may control that app (System Settings → Privacy & Security → Automation).
- What macOS reports: CPU, memory (Activity Monitor's "available"), load, uptime (including sleep),
  input idle, the data volume (APFS system volumes and Xcode's simulator images are left out), Wi-Fi
  versus Ethernet, the tailnet, and Homebrew formulae and casks with their upgrades (`brew` and
  `cask`). No GPU figures (Apple's need root) and no power profiles (`pmset` needs root).
- A closed lid stops the agent; after three missed pushes the hub marks the Mac offline, which is right.

## 5. iPads and phones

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

For the agent on a Mac, see section 4b; [MACOS_PORT.md](MACOS_PORT.md) is the porting brief.

## What's not verified yet

- The Windows script and the tray on real Windows (both build for win-x64 here; neither has run on
  Windows).
- The tray icon on Raspberry Pi OS's panel.
- The `rdp://` link on iPad's Windows App, and dragging tabs to reorder on iPad Safari.
- Role actions on Windows: `powercfg /setactive` as a standard user, starting apps and `steam://` URLs
  from the agent, and closing apps by their main window.
- Quick Launch commands end to end from a Mac, iPad or Windows client (the quoting is tested
  against a real shell here; the ssh hop and tmux sessions aren't).
- The macOS agent on a real Mac. Its parsers are tested against sample output, and it builds for
  `osx-arm64`, but none of these has run on macOS yet: `host_statistics` CPU, `ioreg` idle, the
  disk filter, `networksetup`/`route` network kinds and gateway, Homebrew sets, `launchd` checks,
  role actions (`open -a`, the AppleScript quit and its Automation prompt), `install-mac.sh` and
  the LaunchAgent across logout and reboot, and the agent's memory after a day.
- The `/display/<machine>/` pass-through end to end (pairing and the signaling WebSocket) against a mounted viewer.
