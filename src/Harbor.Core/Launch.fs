/// Quick Launch: open a shell or a coding agent on a machine, in one of its checkouts, from a
/// terminal on the device you're holding. The agent reports what its login shell can run (and
/// harbor's tmux sessions); harbor builds the ssh command. Nothing runs from here: the client runs
/// the command with its own ssh keys. Linux and macOS hosts only (the remote side is a POSIX shell).
module Harbor.Launch

open System
open System.Text
open System.Text.RegularExpressions
open System.Threading.Tasks
open Harbor.Domain

/// Programs Quick Launch offers, and what each action is called.
type Action = { Id: string; Label: string; Subtitle: string; Tool: string option }

let catalog =
    [| { Id = "shell"; Label = "Open shell"; Subtitle = "login shell in the checkout"; Tool = None }
       { Id = "codex"; Label = "New Codex CLI"; Subtitle = "OpenAI / ChatGPT"; Tool = Some "codex" }
       { Id = "claude"; Label = "New Claude CLI"; Subtitle = "Anthropic"; Tool = Some "claude" }
       { Id = "opencode"; Label = "New OpenCode"; Subtitle = "OpenCode, in the terminal"; Tool = Some "opencode" }
       { Id = "agy"; Label = "New agy"; Subtitle = "Google"; Tool = Some "agy" } |]

let private toolNames = [ "codex"; "claude"; "opencode"; "agy"; "tmux" ]

// ---- detection (agent) ----

/// The probe the login shell runs: one marked line per program it finds.
let probeScript =
    toolNames
    |> List.map (fun t -> $"p=$(command -v {t} 2>/dev/null) && printf 'HARBOR_TOOL %%s %%s\\n' {t} \"$p\"")
    |> String.concat "; "

/// Marked lines only (a login shell may print a banner); aliases and functions aren't paths.
let parseProbe (out: string) : LaunchTool[] =
    out.Split '\n'
    |> Array.choose (fun line ->
        match line.Trim().Split(' ', 3) with
        | [| "HARBOR_TOOL"; name; path |] when path.StartsWith "/" && List.contains name toolNames -> Some { Name = name; Path = path }
        | _ -> None)
    |> Array.distinctBy _.Name

let sessionFormat = "#{session_name}\t#{session_created}\t#{session_attached}\t#{pane_current_path}"

/// `tmux list-sessions -F sessionFormat`, keeping harbor's own sessions.
let parseSessions (out: string) : TermSession[] =
    out.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun line ->
        match line.Split '\t' with
        | [| name; created; attached; path |] when name.StartsWith "harbor-" ->
            match Int64.TryParse created with
            | true, secs ->
                Some { Name = name; Created = DateTimeOffset.FromUnixTimeSeconds secs; Attached = attached <> "0" && attached <> ""; Path = path }
            | _ -> None
        | _ -> None)

let loginShell () =
    match Environment.GetEnvironmentVariable "SHELL" with
    | null | "" -> "/bin/sh"
    | s -> s

/// What this machine's login shell can run. Slow-ish (a login shell starts), so once per rescan.
let detectTools () : Task<LaunchTool[]> =
    task {
        if OperatingSystem.IsWindows() then
            return [||]
        else
            match! Proc.run (TimeSpan.FromSeconds 15.) None [] [ loginShell (); "-lic"; probeScript ] with
            | Ok o -> return parseProbe o.Out
            | Error _ -> return [||]
    }

/// Harbor's tmux sessions, read fresh for every snapshot (cheap; empty when no server runs).
let sessions (tmux: string option) : Task<TermSession[]> =
    task {
        match tmux with
        | None -> return [||]
        | Some t ->
            match! Proc.run (TimeSpan.FromSeconds 3.) None [] [ t; "list-sessions"; "-F"; sessionFormat ] with
            | Ok o when o.Code = 0 -> return parseSessions o.Out
            | _ -> return [||]
    }

// ---- commands (hub, and later the tray) ----

// no = (zsh expands =cmd at a word's start), %, ~, globs or spaces
let private plain = Regex("^[A-Za-z0-9_./:@+-]+$")

/// One POSIX shell word: as is when nothing in it is special, else single-quoted with embedded
/// quotes closed, escaped and reopened.
let sq (s: string) = if plain.IsMatch s then s else "'" + s.Replace("'", "'\\''") + "'"

/// A word PowerShell passes through unchanged: as is when plain, else single-quoted, quotes doubled.
let psq (s: string) = if plain.IsMatch s then s else "'" + s.Replace("'", "''") + "'"

/// A tmux session name from the repo and the tool, unique per call ('.' and ':' aren't allowed).
let sessionName (repo: string) (action: string) (at: DateTimeOffset) (salt: int) =
    let slug = Regex.Replace(repo.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-')
    let slug = if slug = "" then "repo" else slug.Substring(0, min 24 slug.Length)
    $"harbor-{slug}-{action}-{at:``yyMMdd-HHmmss``}-{salt % 0x10000:x4}"

/// What runs on the host: cd into the checkout and replace the ssh shell with the program, run
/// through the login shell (PATH from the user's profile, e.g. node for codex).
let remoteCommand (info: LaunchInfo) (path: string) (tool: LaunchTool option) (tmuxSession: string option) =
    let program =
        match tool with
        | Some t -> [ sq info.Shell; "-lic"; sq (sq t.Path) ]
        | None -> [ sq info.Shell; "-l" ]
    match tmuxSession, info.Tmux with
    | Some name, Some tmux -> String.Join(" ", [ "exec"; sq tmux; "new-session"; "-s"; sq name; "-c"; sq path ] @ program)
    | _ -> String.Join(" ", [ "cd"; sq path; "&&"; "exec" ] @ program)

let attachCommand (tmux: string) (name: string) = $"exec {sq tmux} attach-session -t {sq name}"

/// ssh's destination and port options from an "ssh" access entry.
let target (ssh: AccessEntry) =
    let host = defaultArg ssh.Host ""
    let dest = match ssh.User with Some u -> $"{u}@{host}" | None -> host
    let port = match ssh.Port with Some p when p <> 22 -> [ "-p"; string p ] | _ -> []
    dest, port

/// The client-side command, for a POSIX shell (macOS, Linux) and for PowerShell (Windows).
type ClientCommand = { Posix: string; PowerShell: string }

let client (ssh: AccessEntry) (remote: string) : ClientCommand =
    let dest, port = target ssh
    let head = String.Join(" ", [ "ssh"; "-t" ] @ port)
    { Posix = $"{head} {sq dest} {sq remote}"; PowerShell = $"{head} {psq dest} {psq remote}" }

/// VS Code's Remote-SSH link for a folder: opens on whichever device clicks it.
let vscodeLink (ssh: AccessEntry) (path: string) =
    let dest, _ = target ssh
    let dest = match ssh.Port with Some p when p <> 22 -> $"{dest}:{p}" | _ -> dest
    let segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries) |> Array.map Uri.EscapeDataString
    $"vscode://vscode-remote/ssh-remote+{Uri.EscapeDataString dest}/{String.Join('/', segments)}"

type LaunchAction =
    { Id: string
      Label: string
      Subtitle: string
      /// False when the host doesn't have the program; the action is shown, not offered.
      Available: bool
      /// A fresh tmux session (persists when the client disconnects) when the host has tmux.
      Persistent: bool
      Command: ClientCommand option }

type SessionView = { Session: TermSession; Command: ClientCommand }

type LaunchView =
    { Destination: string
      Actions: LaunchAction[]
      VsCode: string
      Tmux: bool
      Sessions: SessionView[] }

/// Everything Quick Launch shows for one checkout on one machine.
let view (ssh: AccessEntry) (info: LaunchInfo) (repoName: string) (path: string) (now: DateTimeOffset) (salt: int) : LaunchView =
    let found name = info.Tools |> Array.tryFind (fun t -> t.Name = name)
    let actions =
        catalog
        |> Array.mapi (fun i a ->
            let tool = a.Tool |> Option.bind found
            let available = a.Tool.IsNone || tool.IsSome
            let session = info.Tmux |> Option.map (fun _ -> sessionName repoName a.Id now (salt + i))
            { Id = a.Id
              Label = a.Label
              Subtitle = a.Subtitle
              Available = available
              Persistent = session.IsSome
              Command = if available then Some(client ssh (remoteCommand info path tool session)) else None })
    let inRepo (s: TermSession) = s.Path = path || s.Path.StartsWith(path.TrimEnd('/') + "/")
    { Destination = fst (target ssh)
      Actions = actions
      VsCode = vscodeLink ssh path
      Tmux = info.Tmux.IsSome
      Sessions =
        match info.Tmux with
        | Some tmux ->
            info.Sessions |> Array.filter inRepo |> Array.sortByDescending _.Created
            |> Array.map (fun s -> { Session = s; Command = client ssh (attachCommand tmux s.Name) })
        | None -> [||] }
