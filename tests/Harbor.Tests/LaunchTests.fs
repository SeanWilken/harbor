module Harbor.Tests.LaunchTests

open System
open System.IO
open Xunit
open Harbor
open Harbor.Domain

let private ssh : AccessEntry = { Kind = "ssh"; Name = None; Url = None; Host = Some "devbox"; Port = None; User = Some "dev" }

let private sh (script: string) (args: string list) =
    (Proc.run (TimeSpan.FromSeconds 10.) None [] ([ "sh"; "-c"; script; "sh" ] @ args)).Result
    |> function
        | Ok o -> o
        | Error e -> failwith e

[<Fact>]
let ``the probe keeps only marked lines with absolute paths`` () =
    let out = "Welcome!\nHARBOR_TOOL codex /home/dev/.local/bin/codex\nHARBOR_TOOL claude alias claude=x\nHARBOR_TOOL rm /bin/rm\nHARBOR_TOOL tmux /usr/bin/tmux\n"
    Assert.Equal<string list>([ "codex"; "tmux" ], Launch.parseProbe out |> Array.map _.Name |> List.ofArray)
    let s = Launch.parseSessions "harbor-app-codex-1\t1764590000\t1\t/src/app\nmine\t1764590000\t0\t/src\n"
    Assert.Equal(1, s.Length)
    Assert.True s[0].Attached

[<Fact>]
let ``a checkout path with spaces, quotes and $ survives both shells`` () =
    let root = Path.Combine(Path.GetTempPath(), $"harbor-launch-{Guid.NewGuid():N}")
    let repo = Path.Combine(root, "it's a $HOME; `x` repo")
    let tools = Path.Combine(root, "tools dir")
    Directory.CreateDirectory repo |> ignore
    Directory.CreateDirectory tools |> ignore
    try
        let tool = Path.Combine(tools, "fake agent")
        File.WriteAllText(tool, "#!/bin/sh\npwd > \"$OUT\"\n")
        File.SetUnixFileMode(tool, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        let info : LaunchInfo = { Shell = "/bin/sh"; Tools = [| { Name = "codex"; Path = tool } |]; Tmux = None; Sessions = [||] }
        let remote = Launch.remoteCommand info repo (Some info.Tools[0]) None
        // what sshd does on the host: the login shell runs the remote string
        let out = Path.Combine(root, "out")
        let r = (Proc.run (TimeSpan.FromSeconds 10.) None [ "OUT", out ] [ "sh"; "-c"; remote ]).Result
        Assert.True(Result.isOk r, $"%A{r}")
        Assert.Equal(repo, File.ReadAllText(out).Trim())
        // and the client's shell hands ssh exactly that string as its last argument
        let c = Launch.client ssh remote
        Assert.StartsWith("ssh -t dev@devbox '", c.Posix)
        let parsed = sh ("set -- " + c.Posix.Substring 4 + "; printf %s \"$3\"") []
        Assert.Equal(remote, parsed.Out)
        Assert.Contains("''", c.PowerShell) // PowerShell doubles the quote in "it's"
    finally
        Directory.Delete(root, true)

[<Fact>]
let ``with tmux every action is a fresh named session, and open ones can be attached`` () =
    let now = DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero)
    let session : TermSession = { Name = "harbor-app-claude-x"; Created = now; Attached = false; Path = "/src/app/sub" }
    let info : LaunchInfo =
        { Shell = "/bin/zsh"; Tools = [| { Name = "claude"; Path = "/home/dev/.local/bin/claude" } |]; Tmux = Some "/usr/bin/tmux"
          Sessions = [| session; { session with Name = "harbor-other"; Path = "/src/other" } |] }
    let v = Launch.view { ssh with Port = Some 2222 } info "My App" "/src/app" now 7
    let claude = v.Actions |> Array.find (fun a -> a.Id = "claude")
    Assert.True(claude.Persistent)
    Assert.Contains("new-session -s", claude.Command.Value.Posix)
    Assert.Contains("harbor-my-app-claude-261201-093000-", claude.Command.Value.Posix)
    Assert.StartsWith("ssh -t -p 2222 ", claude.Command.Value.Posix)
    Assert.False((v.Actions |> Array.find (fun a -> a.Id = "codex")).Available) // not installed there
    Assert.Equal<string list>([ "harbor-app-claude-x" ], v.Sessions |> Array.map _.Session.Name |> List.ofArray)
    Assert.Contains("attach-session -t", v.Sessions[0].Command.Posix)
    let plain = Launch.remoteCommand { info with Tmux = None } "/src/app" (Some info.Tools[0]) None
    Assert.Equal("cd /src/app && exec /bin/zsh -lic /home/dev/.local/bin/claude", plain)
    Assert.Equal("vscode://vscode-remote/ssh-remote+dev%40devbox%3A2222/src/app", v.VsCode)

[<Fact>]
let ``an ssh entry needs a host and a plain user name`` () =
    Assert.Equal(ssh, Config.checkAccess ssh)
    Assert.Throws<exn>(fun () -> Config.checkAccess { ssh with Host = None } |> ignore) |> ignore
    Assert.Throws<exn>(fun () -> Config.checkAccess { ssh with User = Some "x; rm -rf ~" } |> ignore) |> ignore

[<Fact>]
let ``a start request names a catalog action the host can run, and a harbor session`` () =
    let info : LaunchInfo = { Shell = "/bin/sh"; Tools = [| { Name = "codex"; Path = "/bin/codex" } |]; Tmux = Some "/usr/bin/tmux"; Sessions = [||] }
    let ok (r: Result<_, string>) = Result.isOk r
    Assert.True(ok (Launch.checkStart info { Action = "codex"; Session = "harbor-app-codex-261201-120000-00ab" }))
    Assert.True(ok (Launch.checkStart info { Action = "shell"; Session = "harbor-app-shell-1" }))
    Assert.False(ok (Launch.checkStart info { Action = "claude"; Session = "harbor-app-claude-1" }))
    Assert.False(ok (Launch.checkStart info { Action = "rm"; Session = "harbor-app-rm-1" }))
    for bad in [ "mine"; "harbor-"; "harbor-a;b"; "harbor-a b"; "harbor-A"; "harbor-a:0" ] do
        Assert.False(ok (Launch.checkStart info { Action = "shell"; Session = bad }), bad)
    Assert.False(ok (Launch.checkStart { info with Tmux = None } { Action = "shell"; Session = "harbor-app-shell-1" }))
    Assert.Equal("ssh://dev@devbox", Launch.sshLink ssh)
    Assert.Equal("ssh://devbox:2222", Launch.sshLink { ssh with User = None; Port = Some 2222 })

[<Fact>]
let ``a started session runs the tool in the checkout, detached`` () =
    match Environment.GetEnvironmentVariable "PATH" |> Option.ofObj |> Option.map (fun p -> p.Split ':' |> Array.map (fun d -> Path.Combine(d, "tmux")) |> Array.tryFind File.Exists) |> Option.flatten with
    | None -> () // no tmux on this machine
    | Some tmuxBin ->
        let root = Path.Combine(Path.GetTempPath(), $"harbor-start-{Guid.NewGuid():N}")
        let repo = Path.Combine(root, "it's a $HOME repo")
        Directory.CreateDirectory repo |> ignore
        let socket = $"harbortest{Guid.NewGuid():N}"
        try
            let out = Path.Combine(root, "out")
            let tool = Path.Combine(root, "fake agent")
            File.WriteAllText(tool, $"#!/bin/sh\npwd > '{out}'\n")
            File.SetUnixFileMode(tool, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
            // tmux on a private server, so the test never touches the user's sessions
            let wrapper = Path.Combine(root, "tmux")
            File.WriteAllText(wrapper, $"#!/bin/sh\nexec '{tmuxBin}' -L {socket} \"$@\"\n")
            File.SetUnixFileMode(wrapper, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
            let info : LaunchInfo = { Shell = "/bin/sh"; Tools = [| { Name = "codex"; Path = tool } |]; Tmux = Some wrapper; Sessions = [||] }
            let ok, msg = (Launch.start info repo { Action = "codex"; Session = "harbor-test-codex-1" }).Result
            Assert.True(ok, msg)
            let mutable tries = 0
            while not (File.Exists out) && tries < 50 do
                Threading.Thread.Sleep 100
                tries <- tries + 1
            Assert.Equal(repo, File.ReadAllText(out).Trim())
        finally
            sh $"'{tmuxBin}' -L {socket} kill-server 2>/dev/null; true" [] |> ignore
            Directory.Delete(root, true)
