# Porting the harbor agent to macOS

A brief for the coding agent working **on the Mac itself**. The Mac in mind is an Apple-silicon
laptop with 8 GB of RAM and 256 GB of disk. Its jobs are iOS development in Xcode, which should
get as much of the machine as possible, and acting as a thin client into the other machines
(Quick Launch and VS Code over ssh). Harbor's agent should cost it almost nothing.

Read `README.md`, `docs/ROLES.md` and `docs/INSTALL.md` first. This document only covers what
differs on macOS.

## Ground rules

- **The repository is public.** Never commit hostnames, tailnet names, IPs, MACs, user names, email
  addresses, local paths or anything secret. Examples use `<mac>`, `<hub>`, `devbox`,
  `example.ts.net` and `100.101.1.x`. Before every commit, grep the staged diff for real values.
  Captured command output used as test fixtures must be scrubbed the same way.
- **Work on a branch** (`feat/macos-agent`) and open a pull request. The hub's own session commits
  to `main`, so a branch keeps the two agents from colliding. Every commit message ends with the
  co-author line the repo already uses.
- **Match the code around you.** Small composable functions; parsers as pure functions of a
  command's text output, unit-tested against captured samples (see `ResourcesTests.fs`,
  `ManifestTests.fs`). Platform branches use `OperatingSystem.IsMacOS()`, the same way the code
  already uses `IsWindows()`/`IsLinux()`.
- **No sudo, nothing system-wide.** The agent runs as the logged-in user, from a LaunchAgent.
  Anything that needs root (`pmset`, `powermetrics`) is out of scope: report it as unavailable.
- **Keep the agent lean:** no new NuGet dependencies for macOS. Shell out to the tools macOS ships
  with (`sysctl`, `vm_stat`, `ioreg`, `route`, `sw_vers`, `ps`, `launchctl`).

## Build and run

```sh
# .NET 10 SDK (Homebrew, or Microsoft's dotnet-install script)
brew install --cask dotnet-sdk
dotnet test tests/Harbor.Tests
dotnet publish src/Harbor.Agent -c Release -r osx-arm64 -o out
out/harbor-agent pair ABCD-EFGH --hub http://<hub>:7420 --config ~/.config/harbor/harbor.json
```

`dotnet publish` signs the apphost ad hoc, which Apple silicon requires. Check it with
`codesign -v out/harbor-agent`. Most tests should already pass on macOS. Fix any that assume Linux,
by gating them or making them portable; don't delete them.

## What to change, file by file

Each item says what Linux does today and what macOS needs. Until an item is done, the agent must
still run and report everything else. Missing figures are `None`, not errors.

| File | Linux today | macOS |
|---|---|---|
| `src/Harbor.Core/Resources.fs` | `/proc/stat`, `/proc/meminfo`, `/proc/loadavg`, GNOME idle over D-Bus, nvidia-smi/sysfs GPUs | below |
| `src/Harbor.Core/Network.fs` | `/proc/net/arp`, `/sys/class/net/*/wireless` | `arp -an`; Wi-Fi from `networksetup -listallhardwareports`; gateway from `route -n get default` |
| `src/Harbor.Core/Manifest.fs` | os-release, dpkg/apt, snap, flatpak | `sw_vers`, `uname -r`/`-m`; Homebrew sets below |
| `src/Harbor.Core/Roles.fs` | `powerprofilesctl`, systemd user units, `kill -TERM` | below |
| `src/Harbor.Core/Services.fs` | systemd checks | a `launchd` check kind |
| `src/Harbor.Core/AgentStatus.fs` | `~/.local/state/harbor` | keep it: the tray and CLI already look there |
| `deploy/` | systemd units, `install-hub.sh`, `update-linux.sh` | done: `install-mac.sh`, `deploy/macos/*.plist`, `update-mac.sh` (verify on the Mac) |
| `src/Harbor.Tray/*` | Linux tray, systemd control | done: launchd control, Harbor.app (verify on the Mac), see the last section |

### Resources (`Resources.fs`)

- **CPU %:** `host_statistics` isn't reachable without P/Invoke, so take
  `top -l 2 -n 0 -s 1` and parse the second sample's `CPU usage: x% user, y% sys, z% idle`. A
  P/Invoke of `host_processor_info` is acceptable if it stays small. Either way, keep the
  `Sampler`'s contract: an average since the last sample, cached for 5 s.
- **Memory:** total from `sysctl -n hw.memsize`. For available memory, parse `vm_stat` (with its
  page size from the header): free + inactive + speculative + purgeable pages. That matches what
  Activity Monitor calls available closely enough. Memory pressure
  (`sysctl kern.memorystatus_level`) is a better signal on an 8 GB Mac; if it's cheap, add it as an
  optional field rather than changing `MemPercent`'s meaning.
- **Load:** `sysctl -n vm.loadavg` → `{ 1.23 1.10 0.98 }`.
- **Uptime:** `sysctl -n kern.boottime` → `{ sec = 1764..., usec = ... }`.
- **Input idle:** `ioreg -c IOHIDSystem -d 4`, `HIDIdleTime` in nanoseconds. Roles and the UI use
  idle to say "in use", so this one matters.
- **GPU:** leave it empty. Apple GPU utilisation needs `powermetrics` (root) or private APIs.
- **Disks:** `DriveInfo` works, but filter APFS system volumes (`/System/Volumes/*`, `/Volumes/Recovery`,
  `/private/var/vm`) so the data volume shows once.
- **Top processes:** `Process.GetProcesses()` works, but `ProcessName` is truncated on macOS. If
  names look wrong, use `ps -Ao pid=,comm=` and take the bundle or executable name.

### Network (`Network.fs`)

- `NetworkInterface` works. Classify `utun*` with a `100.64.0.0/10` address as tailnet (`isTailnet`
  already does this by address), `en0` by `networksetup -listallhardwareports` (Wi-Fi or Ethernet),
  and add `bridge`, `awdl`, `llw`, `anpi`, `ap` and `gif`/`stf` to the virtual-name filter.
- ARP: `arp -an` → `? (192.168.1.1) at aa:bb:… on en0 ifscope [ethernet]`. Add a parser beside
  `parseArp` and test it with a scrubbed sample.

### Manifest (`Manifest.fs`)

- `os ()`: `Id = "macos"`, `Version` and `PrettyName` from `sw_vers` (`macOS 26.1`), kernel
  `uname -r`, arch `uname -m`.
- Package sets: `brew list --formula --versions` (manager `brew`), `brew list --cask --versions`
  (manager `cask`), upgrades from `brew outdated --json=v2`. Skip sets whose tool is missing, as
  snap and flatpak already are. Homebrew is slow, but this runs in the manifest loop (hours apart),
  so that's fine. Don't call `softwareupdate`: it's slow and can need the network for minutes.

### Roles (`Roles.fs`) and the Mac's roles

- **Power:** `pmset` needs root, so there's no power profile. Make `power` on macOS a no-op that
  reports `power: not available on macOS` as an applied line that doesn't count as failed.
  Otherwise every switch raises a `role_failed` alert.
- **Start:** `command` already opens like a double-click. On macOS use `open -a <App>` for app names
  and `open <url>` for URLs. Skip it when the app already runs, as on other platforms.
- **Stop:** ask apps to quit, never kill them. For a GUI app that means
  `osascript -e 'tell application "<App>" to quit'`, which lets Xcode or a browser save state.
  Fall back to `kill -TERM` for plain processes. Match by app name, not truncated process name.
- **Units:** `unit` means systemd; on macOS refuse it with a clear message, or map it to a launchd
  label (`launchctl kickstart`/`kill`) if that's simple. Say which in `docs/ROLES.md`.

Suggested roles for this Mac, in its own config (not committed):

```json
"roles": [
  { "name": "client", "work": "light",
    "description": "Thin client: shells and editors run on other machines." },
  { "name": "xcode", "work": "none",
    "description": "iOS development; everything else gets out of Xcode's way.",
    "start": [ { "command": "Xcode" } ],
    "stop": [ { "process": "Docker" }, { "process": "Google Chrome" } ] }
]
```

`work: none` already makes harbor pause its own fetches and package scans. Check that it does on
macOS, since that's the point of the `xcode` role.

### Services (`Services.fs`, `Config.fs`)

Add `{ "kind": "launchd", "label": "…" }`: `launchctl print gui/$(id -u)/<label>`, running when it
reports `state = running`. Add it to the `Check` union, `describe` and the config tests.

### Releases and Quick Launch

- `Releases.fs` needs nothing. Without podman or docker it reports no running containers. Don't
  install a container runtime on this Mac: there isn't the memory for one.
- `Launch.fs` is POSIX and should work as is: the login shell is zsh, and tools are found with
  `zsh -lic`. Check that `/etc/zprofile`'s `path_helper` and Homebrew's `shellenv` put tools on PATH
  in that probe. Add an `ssh` access entry so other devices can launch here:
  `{ "kind": "ssh", "host": "<mac>", "user": "<login>" }` (System Settings → General → Sharing →
  Remote Login).

## Installing as a LaunchAgent

`deploy/install-mac.sh` (no sudo):

1. `dotnet publish src/Harbor.Agent -c Release -r osx-arm64` into a helper app inside the tray's,
   `Harbor.app/Contents/Helpers/HarborAgent.app` (`deploy/macos/Agent-Info.plist`), with a symlink
   from `~/.local/bin/harbor-agent`. Not a bare executable: macOS only grants Local Network access to
   an app whose Info.plist has `NSLocalNetworkUsageDescription`, and without it every MAC reads
   `02:00:00:00:00:00` and the ARP table is empty, for the agent and for any `arp` it runs (so the
   agent reads the table in process, through `sysctl`).
2. Write `~/Library/LaunchAgents/<reverse-dns>.harbor.agent.plist` from a template in `deploy/`:
   `ProgramArguments` = the agent and `--config ~/.config/harbor/harbor.json`, `RunAtLoad`,
   `KeepAlive`, `ProcessType = Background`, `LowPriorityIO`, `Nice = 10`, and logs in
   `~/Library/Logs/harbor-agent.log`. Expand `~` in the script: launchd doesn't.
3. `launchctl bootout gui/$(id -u)/<label>` (ignore "not loaded"), then `launchctl bootstrap
   gui/$(id -u) <plist>`.
4. Write `~/.local/share/harbor/install.json` (`{ repo, installedAt }`), as the Linux installer
   does, so the tray's Update item can find the checkout later.

`deploy/update-mac.sh`: `git pull --ff-only`, then `install-mac.sh`, matching `update-linux.sh`.

### macOS gotchas

- **Privacy prompts (TCC):** a background agent that reads `~/Desktop`, `~/Documents`,
  `~/Downloads` or iCloud Drive triggers permission prompts, or is silently denied. Keep `roots`
  outside them (`~/Developer`, `~/src`). Say so in `INSTALL.md`, and make a denied folder a scan
  error on that root, not a crash.
- **Memory budget:** measure the agent's footprint in Activity Monitor after a day. It should stay
  well under 100 MB. Use workstation, non-concurrent GC (`<ServerGarbageCollection>false`,
  `<ConcurrentGarbageCollection>false`, or `DOTNET_GCHeapHardLimit` in the plist) if it doesn't.
  Keep `rescanSeconds` and `maxDepth` modest on this machine.
- **Sleep:** a closed lid stops the agent. The hub then raises `offline` after three missed pushes,
  which is correct. Don't fight it with `caffeinate`.
- **Xcode's disk use:** DerivedData, simulator runtimes and device support fill 256 GB fast. The
  disks figure must be right, since that's how the user sees it coming.

## Done means

- [ ] `dotnet test` passes on macOS and on Linux (CI or the hub's machine). New parsers have tests
      with scrubbed samples.
- [ ] The Mac pairs, shows **online**, and reports CPU, memory, load, uptime, idle, disks, network
      (tailnet, Wi-Fi) and a manifest with Homebrew packages.
- [ ] Switching to `xcode` opens Xcode and quits the listed apps gracefully. The applied lines
      contain no failures, and harbor's own fetches pause.
- [ ] A `launchd` service check works.
- [ ] Quick Launch from another device opens a shell in a checkout on the Mac.
- [ ] The agent survives logout/login and a reboot (LaunchAgent), and `harbor-agent status` works.
- [ ] `docs/INSTALL.md` has a macOS section; "What's not verified yet" says what wasn't tested.
- [ ] The staged diff has no real names, addresses or paths.

## The tray

Written but not yet run on a Mac (see `docs/MACOS_SIGNING.md` for signing):
- `Launchd.fs`: the `local.harbor.agent` and `local.harbor.tray` labels, the `gui/<uid>` domain;
- `AgentControl.fs`: restart via `launchctl kickstart -k gui/<uid>/local.harbor.agent`, the log via
  Terminal running `tail -f ~/Library/Logs/harbor-agent.log` (a `.command` file, so no Automation
  permission is asked for);
- `Autostart.fs`: the tray's own LaunchAgent, written or removed (launchd reads it at login);
- `Update.fs`: run `update-mac.sh` in Terminal;
- `Program.fs`: `open` for URLs, and no Dock icon (`MacOSPlatformOptions.ShowInDock = false`);
- `deploy/macos/Info.plist`: `LSUIElement` for `~/Applications/Harbor.app`, which `install-mac.sh`
  assembles from the tray's publish output (not a single file on macOS);
- the tray fills its one `NativeMenu` in place: Avalonia on macOS throws when a tray icon is given a
  second one.

To check on the Mac: the anchor shows in the menu bar and changes colour, the menu opens, nothing
appears in the Dock or the app switcher, and each item above does what it says.
