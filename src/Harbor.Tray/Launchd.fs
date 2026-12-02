/// macOS launchd: the agent's and the tray's LaunchAgents (deploy/install-mac.sh writes both), the
/// user's gui/<uid> domain, and a plain plist writer. No sudo: everything lives in ~/Library.
module Harbor.Tray.Launchd

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices

/// Labels; deploy/install-mac.sh and deploy/macos/*.plist use the same ones.
let agentLabel = "local.harbor.agent"
let trayLabel = "local.harbor.tray"

let private home () = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

let agentsDir () = Path.Combine(home (), "Library", "LaunchAgents")
let plistPath (label: string) = Path.Combine(agentsDir (), label + ".plist")

/// Where the agent's LaunchAgent sends its stdout and stderr.
let agentLog () = Path.Combine(home (), "Library", "Logs", "harbor-agent.log")

[<DllImport("libc", EntryPoint = "getuid")>]
extern uint32 private getuid()

/// gui/<uid>: the logged-in user's launchd domain, where LaunchAgents run.
let domain () = $"gui/{getuid ()}"

let launchctl (args: string list) =
    try
        let psi = ProcessStartInfo("launchctl", UseShellExecute = false)
        for a in args do psi.ArgumentList.Add a
        Process.Start psi |> ignore
    with ex ->
        eprintfn $"launchctl {args}: {ex.Message}"

let private escape (s: string) =
    s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;")

/// A LaunchAgent plist that starts `argv` at login (RunAtLoad), for an app the user sees (Aqua).
let loginItem (label: string) (argv: string list) =
    let args = argv |> List.map (fun a -> $"        <string>{escape a}</string>") |> String.concat "\n"
    String.concat "\n"
        [ """<?xml version="1.0" encoding="UTF-8"?>"""
          """<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">"""
          """<plist version="1.0">"""
          "<dict>"
          "    <key>Label</key>"
          $"    <string>{escape label}</string>"
          "    <key>ProgramArguments</key>"
          "    <array>"
          args
          "    </array>"
          // listed under the harbor app in Login Items, like deploy/macos/local.harbor.tray.plist
          "    <key>AssociatedBundleIdentifiers</key>"
          "    <array>"
          $"        <string>{trayLabel}</string>"
          "    </array>"
          "    <key>RunAtLoad</key>"
          "    <true/>"
          "    <key>ProcessType</key>"
          "    <string>Interactive</string>"
          "    <key>LimitLoadToSessionType</key>"
          "    <string>Aqua</string>"
          "</dict>"
          "</plist>"
          "" ]
