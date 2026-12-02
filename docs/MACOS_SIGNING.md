# Signing and notarizing harbor on macOS

`deploy/install-mac.sh` builds harbor on the Mac that runs it, so the default needs nothing from
Apple. This page says why, and what changes if harbor is ever handed to a Mac as a download.

## The default: ad hoc, built here

Apple silicon refuses to run any code without a signature, but an **ad hoc** signature (`codesign
--sign -`, no certificate) is enough. `dotnet publish` already signs the agent's apphost ad hoc; the
installer re-signs both after assembling them:

```sh
codesign --force --deep --sign - ~/.local/share/harbor/Harbor.app.new
codesign --force --sign - ~/.local/share/harbor/agent.new/harbor-agent
codesign --verify --strict ~/Applications/Harbor.app      # check by hand
```

Gatekeeper never looks at this build. It only checks files carrying the `com.apple.quarantine`
attribute, which browsers, Mail and AirDrop add to downloads. Files written by `dotnet`, `cp` and
`git` on this Mac don't get it, so no "unidentified developer" dialog appears and nothing needs
notarizing.

What you will see anyway:

- **"Background Items Added"** (macOS 13 and later): a notification when the installer writes the
  two LaunchAgents. They are listed in System Settings → General → Login Items & Extensions under
  "Allow in the Background", by executable name (`harbor-agent`, `harbor-tray`), since an ad hoc
  signature carries no developer name. Switching `harbor-agent` off there stops the agent at the
  next login. The tray's own **Start at login** item does the same for the tray.
- **Privacy prompts (TCC)** are tied to the signature. An ad hoc signature changes with every build,
  so a permission granted to one build (for example Full Disk Access, if a root is under
  `~/Documents`) is asked for again after an update. Keeping roots outside the protected folders
  avoids this entirely; see INSTALL.md.

## With a Developer ID

Set `HARBOR_SIGN_IDENTITY` to the certificate's name and the installer signs with it instead,
inside-out and with the **hardened runtime**, which notarization requires:

```sh
security find-identity -v -p codesigning        # lists "Developer ID Application: <name> (<TEAMID>)"
HARBOR_SIGN_IDENTITY="Developer ID Application: <name> (<TEAMID>)" deploy/install-mac.sh
```

It signs each `.dylib` in `Harbor.app/Contents/MacOS`, then `harbor-tray`, then the bundle, then
`harbor-agent`, all with `--options runtime --timestamp` and `deploy/macos/entitlements.plist`.
The hardened runtime blocks things .NET depends on, so the entitlements allow them back:

| Entitlement | Why |
|---|---|
| `com.apple.security.cs.allow-jit` | the JIT writes and runs machine code |
| `com.apple.security.cs.allow-unsigned-executable-memory` | parts of the runtime still map memory executable without `MAP_JIT` |
| `com.apple.security.cs.disable-library-validation` | the runtime, Skia and HarfBuzz dylibs are signed by their own publishers, not your team |

This is why the tray isn't published as a single file on macOS (`Harbor.Tray.fsproj`): a single
file unpacks its native libraries to a cache folder at start-up, where they aren't covered by the
bundle's signature. The plain publish output lives in `Contents/MacOS` and is signed in place.

A Developer ID needs a paid Apple Developer Program membership (99 USD a year). A free "Apple
Development" certificate from Xcode signs, but Gatekeeper treats it like ad hoc for downloads.

## Notarizing, for a download

Only needed if harbor is distributed as a file someone downloads (a zip or dmg from a release
page). Once per Mac, store an app-specific password (appleid.apple.com → Sign-In and Security) in
the keychain:

```sh
xcrun notarytool store-credentials harbor-notary --apple-id <apple-id> --team-id <TEAMID>
```

Then, after a signed build:

```sh
cd ~/Applications
ditto -c -k --keepParent Harbor.app Harbor.zip
xcrun notarytool submit Harbor.zip --keychain-profile harbor-notary --wait
xcrun stapler staple Harbor.app                    # attach the ticket for offline checks
spctl --assess --type execute -vv Harbor.app       # "source=Notarized Developer ID"
```

If the submission is rejected, `xcrun notarytool log <submission-id> --keychain-profile
harbor-notary` names each file at fault: usually a dylib signed without `--options runtime` or
`--timestamp`.

`harbor-agent` on its own is a bare executable, and a ticket can't be stapled to one. Notarize it
inside the zip (or a pkg or dmg) it ships in; Gatekeeper then finds the ticket online on first run.

A distributed build would also need a real bundle identifier in place of the `local.harbor.*`
labels (in `deploy/macos/Info.plist`, the plists, `src/Harbor.Tray/Launchd.fs` and the
installer), and an installer that doesn't need the SDK. Neither exists yet: harbor is built where it
runs.

## Not verified yet

None of this has run on a Mac. The tray and agent were built for `osx-arm64` on Linux and checked as
Mach-O binaries, and the plists pass `xmllint`. `codesign`, `notarytool`, `launchctl` and the
Avalonia menu-bar icon are untested.
