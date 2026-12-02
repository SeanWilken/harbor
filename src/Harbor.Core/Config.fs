module Harbor.Config

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization

/// How to tell whether a service is up. JSON: { "kind": "systemd", "unit": "..." } etc.
type Check =
    | Systemd of unit: string
    | SystemdUser of unit: string
    | Process of name: string
    | Port of port: int
    | Http of url: string
    | Podman of container: string
    /// A launchd job in the user's GUI domain (macOS): { "kind": "launchd", "label": "..." }.
    | Launchd of label: string

type ServiceConfig = { Name: string; Check: Check }

/// Something a role starts or stops when you switch into it. Exactly one of command (an app,
/// file or URL, opened like a double-click; skipped when a process of that name already runs),
/// unit (a systemd user unit) or process (stop only: asked to close, never killed).
type RoleAction =
    { Command: string option
      Args: string[] option
      Unit: string option
      Process: string option }

/// A role from agent config `roles`; the first one is the default.
type RoleConfig =
    { Name: string
      /// Shown on the role card; defaults to the name.
      Title: string option
      /// A sentence on what the machine is for in this role.
      Description: string option
      /// "full" | "light" | "none": outside work this machine takes while in the role. "none"
      /// also pauses harbor's own fetches and manifest rebuilds.
      Work: string
      /// "performance" | "balanced" | "power-saver"
      Power: string option
      Start: RoleAction[]
      Stop: RoleAction[] }

/// Where an agent pushes, and how often (it also pushes after every rescan).
type AgentConfig =
    { Hub: string
      PushSeconds: int
      /// Job kinds this machine will run when the hub asks. A hub can't request more than this.
      Allow: string[] }

/// Weekly recap thresholds (hub.recap).
type RecapConfig =
    { NeglectedDays: int
      DirtyDays: int
      BehindDays: int
      Weekday: DayOfWeek }

let defaultRecap = { NeglectedDays = 30; DirtyDays = 7; BehindDays = 7; Weekday = DayOfWeek.Monday }

/// A website the hub checks from outside (hub.sites): anything with a public URL, on any host.
type SiteConfig =
    { Name: string
      Url: string
      /// A free label to group by, e.g. "digitalocean".
      Provider: string option
      /// Optional health or version endpoint (absolute, or a path on Url); its version is shown.
      Health: string option
      EveryMinutes: int }

type HubConfig =
    { Database: string
      /// Tailscale logins allowed to approve/reject machines from the tailnet (loopback always can).
      Admins: string[]
      /// Tailscale logins that may read the UI and API with redacted detail; "*" = any identified
      /// tailnet user. Everyone else (except admins and loopback) gets 403.
      Viewers: string[]
      /// Also listen on this node's Tailscale addresses (same port as `listen`).
      Tailnet: bool
      /// Loopback listener for a Tailscale Serve HTTPS front end, e.g. "http://127.0.0.1:7425".
      /// Requests there are identified by Serve's Tailscale-User-Login header. Off when unset.
      ServeListen: string option
      /// The HTTPS address browsers (iPads) should open, shown as a QR in the UI. Defaults to
      /// https://<this node's MagicDNS name>:7443 when serveListen is set.
      BrowserUrl: string option
      Recap: RecapConfig
      /// tailscaled's LocalAPI socket; found automatically when unset.
      TailscaleSocket: string option
      Sites: SiteConfig[] }

type Config =
    { Listen: string
      /// This agent's name on the hub; one Tailscale node may run several agents.
      Machine: string
      Roots: string[]
      Ignore: string[]
      /// Don't descend into dot-folders below a root.
      SkipHidden: bool
      MaxDepth: int
      RescanSeconds: int
      /// `git fetch` every repo with a remote this often, so ahead/behind is current. 0 = never.
      FetchMinutes: int
      /// Rebuild the installed-software manifest this often (it is sent only when it changed); 0 = never.
      ManifestHours: int
      Services: ServiceConfig[]
      /// Desktop viewer pages and RDP hosts for this machine, shown on its card.
      Access: Domain.AccessEntry[]
      /// What this machine can be switched between; empty = no roles.
      Roles: RoleConfig[]
      Agent: AgentConfig option
      Hub: HubConfig option }

/// On-disk shape: every field optional, missing ones fall back to `defaults`.
type private AgentFile = { Hub: string; PushSeconds: int option; Allow: string[] option }

type private RecapFile =
    { NeglectedDays: int option
      DirtyDays: int option
      BehindDays: int option
      Weekday: string option }

let private recapOf (file: RecapFile option) : RecapConfig =
    let pick o d = Option.defaultValue d o
    match file with
    | None -> defaultRecap
    | Some r ->
        { NeglectedDays = pick r.NeglectedDays defaultRecap.NeglectedDays
          DirtyDays = pick r.DirtyDays defaultRecap.DirtyDays
          BehindDays = pick r.BehindDays defaultRecap.BehindDays
          Weekday =
            match r.Weekday with
            | None -> defaultRecap.Weekday
            | Some d ->
                match Enum.TryParse<DayOfWeek>(d, true) with
                | true, day -> day
                | _ -> failwith $"hub.recap.weekday: not a day of the week: {d}" }

type SiteFile =
    { Name: string
      Url: string
      Provider: string option
      Health: string option
      EveryMinutes: int option }

let private webUri (u: string) =
    match Uri.TryCreate(u, UriKind.Absolute) with
    | true, NonNull uri when (uri.Scheme = "https" || uri.Scheme = "http") && uri.UserInfo = "" -> Some uri
    | _ -> None

/// `dns://<server>[:port]/<name>`: a resolver, checked by asking it for <name> (default example.com).
let dnsUri (u: string) =
    match Uri.TryCreate(u, UriKind.Absolute) with
    | true, NonNull uri when uri.Scheme = "dns" && uri.Host <> "" && uri.UserInfo = "" -> Some uri
    | _ -> None

/// Names unique, URLs plain http(s) without credentials (or a dns:// resolver), health resolvable
/// against the URL, checks no more often than every minute.
let checkSites (sites: SiteFile[]) : SiteConfig[] =
    let checkedSites =
        sites
        |> Array.map (fun (s: SiteFile) ->
            if String.IsNullOrWhiteSpace s.Name then failwith "hub.sites: every site needs a name"
            let url =
                match webUri s.Url |> Option.orElse (dnsUri s.Url) with
                | Some u -> u
                | None -> failwith $"hub.sites.{s.Name}: url must be http(s) without user:password, or dns://<server>/<name>"
            if url.Scheme = "dns" && s.Health.IsSome then failwith $"hub.sites.{s.Name}: a dns:// check has no health endpoint"
            let health =
                s.Health
                |> Option.map (fun h ->
                    match Uri.TryCreate(url, h) with
                    | true, NonNull u when webUri (string u) |> Option.isSome -> string u
                    | _ -> failwith $"hub.sites.{s.Name}: health must be a path or an http(s) URL")
            ({ Name = s.Name.Trim()
               Url = string url
               Provider = s.Provider |> Option.map _.Trim() |> Option.filter ((<>) "")
               Health = health
               EveryMinutes = max 1 (defaultArg s.EveryMinutes 5) }: SiteConfig))
    match checkedSites |> Array.countBy _.Name |> Array.tryFind (fun (_, n) -> n > 1) with
    | Some(n, _) -> failwith $"hub.sites: '{n}' is listed twice"
    | None -> checkedSites

type private HubFile =
    { Database: string
      Admins: string[] option
      Viewers: string[] option
      Tailnet: bool option
      ServeListen: string option
      BrowserUrl: string option
      Recap: RecapFile option
      TailscaleSocket: string option
      Sites: SiteFile[] option }

let private sshUserOk (u: string) = Text.RegularExpressions.Regex.IsMatch(u, "^[A-Za-z0-9._-]+$")

/// display entries need an http(s) URL, rdp and ssh entries a host; anything else is a config error.
let checkAccess (a: Domain.AccessEntry) : Domain.AccessEntry =
    let isWeb (u: string) =
        match Uri.TryCreate(u, UriKind.Absolute) with
        | true, NonNull uri -> uri.Scheme = "https" || uri.Scheme = "http"
        | _ -> false
    match a.Kind with
    | "display" when a.Url |> Option.exists isWeb -> { a with Url = a.Url |> Option.map _.TrimEnd('/') }
    | "display" -> failwith "access: a \"display\" entry needs an http(s) \"url\""
    | "rdp" when a.Host |> Option.exists (String.IsNullOrWhiteSpace >> not) -> a
    | "rdp" -> failwith "access: an \"rdp\" entry needs a \"host\""
    | "ssh" when a.Host |> Option.exists (String.IsNullOrWhiteSpace >> not) && a.User |> Option.forall sshUserOk -> a
    | "ssh" when a.Host |> Option.exists (String.IsNullOrWhiteSpace >> not) -> failwith "access: an \"ssh\" user is letters, digits, '.', '_' or '-'"
    | "ssh" -> failwith "access: an \"ssh\" entry needs a \"host\""
    | k -> failwith $"access: unknown kind '{k}' (display, rdp or ssh)"

/// On-disk role; checkRoles turns it into a RoleConfig.
type RoleFile =
    { Name: string
      Title: string option
      Description: string option
      Work: string
      Power: string option
      Start: RoleAction[] option
      Stop: RoleAction[] option }

let workLevels = [| "full"; "light"; "none" |]
let powerProfiles = [| "performance"; "balanced"; "power-saver" |]
let isRoleName (s: string) = Text.RegularExpressions.Regex.IsMatch(s, "^[a-z0-9][a-z0-9-]{0,31}$")

let private checkAction (role: string) (stopping: bool) (a: RoleAction) =
    let set = [ a.Command.IsSome; a.Unit.IsSome; a.Process.IsSome ] |> List.filter id |> List.length
    let where = if stopping then "stop" else "start"
    if set <> 1 then failwith $"roles.{role}.{where}: each entry needs exactly one of command, unit or process"
    if stopping && a.Command.IsSome then failwith $"roles.{role}.stop: use process or unit, not command"
    if not stopping && a.Process.IsSome then failwith $"roles.{role}.start: use command or unit, not process"
    a

/// Names are lowercase and unique, work and power from the fixed lists, actions well formed.
let checkRoles (roles: RoleFile[]) : RoleConfig[] =
    roles
    |> Array.map (fun (r: RoleFile) ->
        if not (isRoleName r.Name) then failwith $"roles: '{r.Name}' isn't a role name (lowercase a-z, 0-9, -)"
        if not (Array.contains r.Work workLevels) then failwith $"roles.{r.Name}.work: full, light or none"
        r.Power |> Option.iter (fun p -> if not (Array.contains p powerProfiles) then failwith $"roles.{r.Name}.power: performance, balanced or power-saver")
        ({ Name = r.Name
           Title = r.Title |> Option.map _.Trim() |> Option.filter ((<>) "")
           Description = r.Description |> Option.map _.Trim() |> Option.filter ((<>) "")
           Work = r.Work
           Power = r.Power
           Start = r.Start |> Option.defaultValue [||] |> Array.map (checkAction r.Name false)
           Stop = r.Stop |> Option.defaultValue [||] |> Array.map (checkAction r.Name true) }: RoleConfig))
    |> fun (rs: RoleConfig[]) ->
        match rs |> Array.countBy _.Name |> Array.tryFind (fun (_, n) -> n > 1) with
        | Some(name, _) -> failwith $"roles: '{name}' is declared twice"
        | None -> rs

type private ConfigFile =
    { Listen: string option
      Machine: string option
      Roots: string[] option
      Ignore: string[] option
      SkipHidden: bool option
      MaxDepth: int option
      RescanSeconds: int option
      FetchMinutes: int option
      ManifestHours: int option
      Services: ServiceConfig[] option
      Access: Domain.AccessEntry[] option
      Roles: RoleFile[] option
      Agent: AgentFile option
      Hub: HubFile option }

/// On by default: fetch only touches remote-tracking refs, and pull only fast-forwards a clean
/// branch with nothing unpushed, so neither can lose local work. diff only reads, but sends code
/// (a commit or uncommitted changes, never untracked files' contents) to the hub, where only admins
/// see it. Set agent.allow to narrow it, e.g. ["fetch", "pull"].
let defaultAllow = [| "fetch"; "pull"; "diff" |]

let private home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

let defaults: Config =
    { Listen = "http://127.0.0.1:7420"
      Machine = Environment.MachineName.ToLowerInvariant()
      Roots = [| home |]
      Ignore = [| "node_modules"; ".cache"; ".local"; ".cargo"; ".nuget"; ".npm"; "snap"; ".venv"; "venv"; "target"; "bin"; "obj"; "dist" |]
      SkipHidden = true
      MaxDepth = 5
      RescanSeconds = 600
      FetchMinutes = 1440
      ManifestHours = 24
      Services = [||]
      Access = [||]
      Roles = [||]
      Agent = None
      Hub = None }

let jsonOptions =
    JsonFSharpOptions
        .Default()
        .WithUnionInternalTag()
        .WithUnionNamedFields()
        .WithUnionTagName("kind")
        .WithUnionTagNamingPolicy(JsonNamingPolicy.CamelCase)
        .WithUnionUnwrapFieldlessTags()
        .WithSkippableOptionFields()
        .ToJsonSerializerOptions()
    |> fun o ->
        o.PropertyNamingPolicy <- JsonNamingPolicy.CamelCase
        o.ReadCommentHandling <- JsonCommentHandling.Skip
        o.AllowTrailingCommas <- true
        o

let private expand (p: string) =
    if p = "~" then home
    elif p.StartsWith "~/" then Path.Combine(home, p[2..])
    else p

/// First existing of: explicit path, ./harbor.json, ~/.config/harbor/config.json.
let candidates (explicitPath: string option) =
    [ yield! Option.toList explicitPath
      "harbor.json"
      Path.Combine(home, ".config", "harbor", "config.json") ]

let load (explicitPath: string option) : Result<Config * string option, string> =
    match candidates explicitPath |> List.tryFind File.Exists with
    | None when explicitPath.IsSome -> Error $"config not found: {explicitPath.Value}"
    | None -> Ok(defaults, None)
    | Some path ->
        try
            let f =
                match JsonSerializer.Deserialize<ConfigFile>(File.ReadAllText path, jsonOptions) with
                | null -> failwith "empty config"
                | f -> f
            let pick o d = Option.defaultValue d o
            let c: Config =
                { Listen = pick f.Listen defaults.Listen
                  Machine = pick f.Machine defaults.Machine
                  Roots = pick f.Roots defaults.Roots |> Array.map expand
                  Ignore = pick f.Ignore defaults.Ignore
                  SkipHidden = pick f.SkipHidden defaults.SkipHidden
                  MaxDepth = pick f.MaxDepth defaults.MaxDepth
                  RescanSeconds = pick f.RescanSeconds defaults.RescanSeconds
                  FetchMinutes = pick f.FetchMinutes defaults.FetchMinutes
                  ManifestHours = pick f.ManifestHours defaults.ManifestHours
                  Services = pick f.Services defaults.Services
                  Access = pick f.Access [||] |> Array.map checkAccess
                  Roles = pick f.Roles [||] |> checkRoles
                  Agent =
                    f.Agent
                    |> Option.map (fun a ->
                        { Hub = a.Hub.TrimEnd '/'
                          PushSeconds = pick a.PushSeconds 300
                          Allow = pick a.Allow defaultAllow })
                  Hub =
                    f.Hub
                    |> Option.map (fun h ->
                        { Database = h.Database
                          Admins = pick h.Admins [||]
                          Viewers = pick h.Viewers [||]
                          Tailnet = pick h.Tailnet true
                          ServeListen = h.ServeListen
                          BrowserUrl = h.BrowserUrl |> Option.map (fun u -> u.TrimEnd '/')
                          Recap = recapOf h.Recap
                          TailscaleSocket = h.TailscaleSocket
                          Sites = h.Sites |> Option.defaultValue [||] |> checkSites }) }
            Ok(c, Some path)
        with ex ->
            Error $"{path}: {ex.Message}"
