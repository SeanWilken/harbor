/// Holds the latest repo scan. Repos are rescanned on a timer or on demand;
/// services, resources and networks are cheap, so they are read fresh on every snapshot.
module Harbor.Inventory

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open System.Threading.Tasks
open Harbor.Config
open Harbor.Domain

type Scanned = { Repo: Repo; Commits: LoggedCommit[] }

let private scanOne (path: string) : Task<Scanned> =
    task {
        let repo = Git.scan path
        let commits = Git.recentCommits path
        let! repo = repo
        let! commits = commits
        return { Repo = repo; Commits = commits }
    }

let scanRepos (cfg: Config) : Task<Scanned[]> =
    task {
        let paths = Discovery.find cfg.Ignore cfg.SkipHidden cfg.MaxDepth cfg.Roots
        let results = Array.zeroCreate paths.Length
        let opts = ParallelOptions(MaxDegreeOfParallelism = 8)
        do! Parallel.ForEachAsync(Array.indexed paths, opts, fun (i, p) _ ->
                ValueTask(task { let! r = scanOne p in results[i] <- r }))
        return results
    }

/// Repos worth fetching: has a remote, and isn't a worktree (it shares its main repo's refs).
let fetchable (repos: Repo[]) =
    repos |> Array.filter (fun r -> r.Remotes.Length > 0 && r.WorktreeOf.IsNone) |> Array.map _.Path

/// Why `pull` would leave this repo alone; None = it can fast-forward safely. Untracked files are
/// fine: git refuses on its own if an incoming file would overwrite one.
let pullBlocker (r: Repo) : string option =
    match r.Error, r.Branch, r.Changes with
    | Some e, _, _ -> Some e
    | _, None, _ -> Some "no branch state"
    | _, Some b, _ when b.Head.IsNone -> Some "detached HEAD"
    | _, Some b, _ when b.Upstream.IsNone -> Some "no upstream branch"
    | _, _, Some c when c.Staged + c.Unstaged + c.Conflicted > 0 -> Some "uncommitted changes"
    | _, Some b, _ when b.Ahead > 0 && b.Behind > 0 -> Some $"diverged ({b.Ahead} local, {b.Behind} upstream commits)"
    | _, Some b, _ when b.Ahead > 0 -> Some $"{b.Ahead} unpushed commit(s)"
    | _ -> None

/// What a pull did to one repo.
type PullOutcome =
    | Pulled of commits: int
    | UpToDate
    | Skipped of reason: string
    | Failed of error: string

/// Fetch, re-read the state, then fast-forward only if `pullBlocker` finds nothing in the way.
let private pullOne (path: string) : Task<PullOutcome> =
    task {
        match! Git.fetch path with
        | Error e -> return Failed $"fetch: {e}"
        | Ok() ->
            let! now = Git.scan path
            let behind = now.Branch |> Option.map _.Behind |> Option.defaultValue 0
            match pullBlocker now with
            | Some why -> return Skipped why
            | None when behind = 0 -> return UpToDate
            | None ->
                match! Git.fastForward path with
                | Ok() -> return Pulled behind
                | Error e -> return Failed e
    }

/// Release units in every scanned repo except worktrees (they'd repeat their main repo's units).
let detectUnits (scanned: Scanned[]) =
    scanned
    |> Array.filter (fun s -> s.Repo.WorktreeOf.IsNone)
    |> Array.collect (fun s -> Releases.detect (OperatingSystem.IsWindows()) s.Repo.Path)

type Store(cfg: Config) =
    let gate = new SemaphoreSlim(1, 1)
    let fetchGate = new SemaphoreSlim(1, 1)
    let sampler = Resources.Sampler()
    let mutable manifest: Manifest option = None
    let mutable scanned: Scanned[] = [||]
    let mutable units: ReleaseUnit[] = [||]
    let mutable tools: LaunchTool[] = [||]
    let mutable fetchErrors: Map<string, string> = Map.empty
    let mutable nextScan = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable machine =
        { Hostname = Environment.MachineName
          Os = Manifest.description ()
          ScannedAt = DateTimeOffset.MinValue
          ScanMs = 0L
          Roots = [||] }

    member _.Config = cfg

    /// Completes when the scan after this call finishes (the agent pushes then).
    member _.NextScan: Task = nextScan.Task

    /// Concurrent callers wait for the scan in flight rather than starting another.
    member _.Rescan() : Task<unit> =
        task {
            do! gate.WaitAsync()
            try
                let sw = Stopwatch.StartNew()
                let! r = scanRepos cfg
                scanned <- r
                units <- detectUnits r
                let! t = Launch.detectTools ()
                tools <- t
                machine <-
                    { machine with
                        ScannedAt = DateTimeOffset.Now
                        ScanMs = sw.ElapsedMilliseconds
                        Roots = cfg.Roots |> Array.filter Directory.Exists }
                let done' = nextScan
                nextScan <- TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                done'.TrySetResult() |> ignore
            finally
                gate.Release() |> ignore
        }

    member private _.Tmux = tools |> Array.tryFind (fun t -> t.Name = "tmux") |> Option.map _.Path

    member private this.LaunchInfo(sessions) =
        if OperatingSystem.IsWindows() then None
        else Some { Shell = Launch.loginShell (); Tools = tools |> Array.filter (fun t -> t.Name <> "tmux"); Tmux = this.Tmux; Sessions = sessions }

    member this.Snapshot() : Task<Snapshot> =
        task {
            let services = Services.checkAll cfg.Services
            let resources = sampler.Sample()
            let networks = Network.interfaces ()
            let! services = services
            let! resources = resources
            let! networks = networks
            let running = if units.Length = 0 then Task.FromResult [||] else Releases.containers ()
            let repos = scanned |> Array.map (fun s -> { s.Repo with FetchError = fetchErrors.TryFind s.Repo.Path })
            let! running = running
            let! sessions = Launch.sessions this.Tmux
            return
                { Machine = machine
                  Repos = repos
                  Services = services
                  Resources = Some resources
                  Networks = Some networks
                  Access = (if cfg.Access.Length = 0 then None else Some cfg.Access)
                  Role = None // the agent adds it (Roles.Controller)
                  Releases = Some(Releases.withRunning running units)
                  Launch = this.LaunchInfo sessions }
        }

    /// Fetch one repo (by path) or every fetchable repo, then rescan so ahead/behind reflects it.
    /// Returns the failures; Error if the path isn't a fetchable repo on this machine.
    member this.Fetch(path: string option) : Task<Result<(string * string)[], string>> =
        task {
            let candidates = fetchable (scanned |> Array.map _.Repo)
            let targets =
                match path with
                | None -> Ok candidates
                | Some p when Array.contains p candidates -> Ok [| p |]
                | Some p -> Error $"not a fetchable repo here: {p}"
            match targets with
            | Error e -> return Error e
            | Ok targets ->
                do! fetchGate.WaitAsync()
                try
                    let results = Array.zeroCreate targets.Length
                    let opts = ParallelOptions(MaxDegreeOfParallelism = 4)
                    do! Parallel.ForEachAsync(Array.indexed targets, opts, fun (i, p) _ ->
                            ValueTask(task { let! r = Git.fetch p in results[i] <- (p, r) }))
                    for p, r in results do
                        fetchErrors <-
                            match r with
                            | Ok() -> fetchErrors.Remove p
                            | Error e -> fetchErrors.Add(p, e)
                    do! this.Rescan()
                    return Ok(results |> Array.choose (fun (p, r) -> match r with Error e -> Some(p, e) | Ok() -> None))
                finally
                    fetchGate.Release() |> ignore
        }

    /// Fetch, then fast-forward one repo (by path) or every repo with a remote, only where nothing local
    /// would be lost: clean tree, on a branch with an upstream, no unpushed commits. Rescans after.
    member this.Pull(path: string option) : Task<Result<(string * PullOutcome)[], string>> =
        task {
            let withRemote = scanned |> Array.filter (fun s -> s.Repo.Remotes.Length > 0) |> Array.map _.Repo.Path
            let targets =
                match path with
                | None -> Ok withRemote
                | Some p when Array.contains p withRemote -> Ok [| p |]
                | Some p -> Error $"not a repo with a remote here: {p}"
            match targets with
            | Error e -> return Error e
            | Ok targets ->
                do! fetchGate.WaitAsync()
                try
                    let results = Array.zeroCreate targets.Length
                    let opts = ParallelOptions(MaxDegreeOfParallelism = 4)
                    do! Parallel.ForEachAsync(Array.indexed targets, opts, fun (i, p) _ ->
                            ValueTask(task {
                                let! outcome = pullOne p
                                results[i] <- (p, outcome) }))
                    do! this.Rescan()
                    return Ok results
                finally
                    fetchGate.Release() |> ignore
        }

    /// Run a release on one repo's unit, re-detecting that repo's units first: the request is
    /// checked against what is on disk now, not what the last scan saw.
    member _.Release(path: string option, arg: string option) : Task<bool * string> =
        task {
            match path, arg |> Option.map Releases.decode with
            | Some p, Some(Ok req) when scanned |> Array.exists (fun s -> s.Repo.Path = p) ->
                match Releases.check (Releases.detect (OperatingSystem.IsWindows()) p) req with
                | Ok(u, steps) -> return! Releases.run u req.Profile steps
                | Error e -> return false, e
            | Some p, Some(Ok _) -> return false, $"{p} is not a repo harbor scans here"
            | _, Some(Error e) -> return false, e
            | _ -> return false, "a release names a repo path and a request"
        }

    /// Start a Quick Launch action in a detached tmux session, in one of the scanned repos.
    member this.Launch(path: string option, arg: string option) : Task<bool * string> =
        task {
            match path, arg |> Option.map Launch.decodeStart, this.LaunchInfo [||] with
            | _, _, None -> return false, "starting sessions needs a Linux or macOS host"
            | Some p, Some(Ok req), Some info when scanned |> Array.exists (fun s -> s.Repo.Path = p) -> return! Launch.start info p req
            | Some p, Some(Ok _), _ -> return false, $"{p} is not a repo harbor scans here"
            | _, Some(Error e), _ -> return false, e
            | _ -> return false, "a launch names a repo path and an action"
        }

    /// The latest installed-software manifest, once built.
    member _.Manifest = manifest

    member _.RefreshManifest() : Task<Manifest> =
        task {
            let! m = Harbor.Manifest.collect (scanned |> Array.map _.Repo)
            manifest <- Some m
            return m
        }

    member _.Commits: RepoCommits[] =
        scanned |> Array.map (fun s -> { Path = s.Repo.Path; Commits = s.Commits })
