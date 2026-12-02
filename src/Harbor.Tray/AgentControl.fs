/// The tray's "Restart agent" and "Agent log": the agent it supervises (Windows, --agent), else the
/// harbor systemd user unit that runs it (Linux: harbor-hub runs the hub and its agent together),
/// else the agent's LaunchAgent (macOS, deploy/install-mac.sh).
module Harbor.Tray.AgentControl

open System
open System.Diagnostics
open System.IO

type Control =
    { RestartLabel: string
      Restart: unit -> unit
      ShowLog: unit -> unit }

let supervised (a: Supervisor.Agent) (openUrl: string -> unit) =
    { RestartLabel = "Restart agent"
      Restart = a.Restart
      ShowLog = fun () -> openUrl a.Log }

let private unitDir () =
    Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".config", "systemd", "user")

/// The installed unit that runs this machine's agent; the hub's comes first, since it runs `both`.
let installedUnit () : string option =
    if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then None
    else [ "harbor-hub"; "harbor-agent" ] |> List.tryFind (fun u -> File.Exists(Path.Combine(unitDir (), u + ".service")))

let private systemctl (args: string list) =
    try
        let psi = ProcessStartInfo("systemctl", UseShellExecute = false)
        for a in "--user" :: args do psi.ArgumentList.Add a
        Process.Start psi |> ignore
    with ex ->
        eprintfn $"systemctl {args}: {ex.Message}"

let ofUnit (unitName: string) =
    { RestartLabel = if unitName = "harbor-hub" then "Restart hub + agent" else "Restart agent"
      Restart = fun () -> systemctl [ "restart"; unitName ]
      ShowLog = fun () -> Update.inTerminal [ "journalctl"; "--user"; "-u"; unitName; "-n"; "200"; "-f" ] }

/// The agent's LaunchAgent, when deploy/install-mac.sh installed it.
let installedLaunchAgent () : string option =
    if OperatingSystem.IsMacOS() && File.Exists(Launchd.plistPath Launchd.agentLabel) then Some Launchd.agentLabel
    else None

/// `kickstart -k` restarts the agent in place (launchd's KeepAlive would also bring a killed one back).
let ofLaunchAgent (label: string) =
    { RestartLabel = "Restart agent"
      Restart = fun () -> Launchd.launchctl [ "kickstart"; "-k"; $"{Launchd.domain ()}/{label}" ]
      ShowLog = fun () -> Update.inTerminal [ "tail"; "-n"; "200"; "-f"; Launchd.agentLog () ] }

/// What this machine's tray controls when it doesn't supervise the agent itself.
let installed () : Control option =
    match installedLaunchAgent () with
    | Some label -> Some(ofLaunchAgent label)
    | None -> installedUnit () |> Option.map ofUnit
