/// The macOS collectors' parsers, against scrubbed samples of each tool's output.
module Harbor.Tests.MacOSTests

open System
open System.IO
open System.Net
open System.Net.NetworkInformation
open Xunit
open Harbor
open Harbor.Domain

[<Fact>]
let ``host_statistics ticks become busy and total like /proc/stat`` () =
    let a = Resources.cpuLoadTicks [| 100u; 50u; 800u; 50u |]
    let b = Resources.cpuLoadTicks [| 160u; 70u; 900u; 70u |]
    Assert.Equal(Some(200L, 1000L), a)
    Assert.Equal(Some 50., Resources.percent a.Value b.Value) // 100 busy of 200
    Assert.Equal(None, Resources.cpuLoadTicks [| 1u; 2u |])

[<Fact>]
let ``sysctl gives memory, load and boot time`` () =
    let s =
        Resources.parseSysctl
            "hw.memsize: 8589934592\nvm.loadavg: { 1.23 1.10 0.98 }\nkern.boottime: { sec = 1764000000, usec = 654321 } Mon Nov 24 16:00:00 2025\n"
    Assert.Equal(Some "8589934592", s.TryFind "hw.memsize")
    Assert.Equal(Some 1.23, Resources.parseVmLoadavg s["vm.loadavg"])
    Assert.Equal(Some(DateTimeOffset.FromUnixTimeSeconds 1764000000L), Resources.parseBoottime s["kern.boottime"])
    Assert.Equal(None, Resources.parseBoottime "")

let private vmStat =
    """Mach Virtual Memory Statistics: (page size of 16384 bytes)
Pages free:                                3000.
Pages active:                             90000.
Pages inactive:                           88000.
Pages speculative:                         2000.
Pages throttled:                              0.
Pages wired down:                         70000.
Pages purgeable:                           1000.
"Translation faults":                 123456789.
Pages copy-on-write:                    1234567.
"""

[<Fact>]
let ``vm_stat available is free, inactive, speculative and purgeable pages`` () =
    Assert.Equal(Some(94000L * 16384L), Resources.parseVmStat vmStat)
    Assert.Equal(None, Resources.parseVmStat "Pages free: 5.\n") // no page size, no guess

[<Fact>]
let ``ioreg HIDIdleTime is nanoseconds`` () =
    let out = "+-o IOHIDSystem  <class IOHIDSystem, id 0x100000abc, registered>\n    {\n      \"HIDIdleTime\" = 42500000000\n      \"HIDParameters\" = {}\n    }\n"
    Assert.Equal(Some 42L, Resources.parseHidIdle out)
    Assert.Equal(None, Resources.parseHidIdle "")

[<Fact>]
let ``ps comm keeps full app names with spaces`` () =
    let out =
        "    1 /sbin/launchd\n  612 /Applications/Google Chrome.app/Contents/MacOS/Google Chrome\n"
        + "  700 /Applications/Google Chrome.app/Contents/Frameworks/Google Chrome Framework.framework/Versions/1.0/Helpers/Google Chrome Helper (Renderer).app/Contents/MacOS/Google Chrome Helper (Renderer)\n"
        + " 9001 /Applications/Xcode.app/Contents/MacOS/Xcode\n"
    let m = Resources.parsePsComm out
    Assert.Equal(Some "launchd", m.TryFind 1)
    Assert.Equal(Some "Google Chrome", m.TryFind 612)
    Assert.Equal(Some "Google Chrome Helper (Renderer)", m.TryFind 700)
    Assert.Equal(Some "Xcode", m.TryFind 9001)

[<Fact>]
let ``APFS system volumes and simulator images are not disks`` () =
    for m in [ "/System/Volumes/VM"; "/System/Volumes/Preboot"; "/System/Volumes/Update"; "/private/var/vm"; "/Volumes/Recovery"
               "/Library/Developer/CoreSimulator/Volumes/iOS_23A343"; "/dev" ] do
        Assert.True(Resources.isMacSystemMount m, m)
    for m in [ "/"; "/System/Volumes/Data"; "/Volumes/External" ] do
        Assert.False(Resources.isMacSystemMount m, m)

[<Fact>]
let ``arp -an fills in macOS's dropped leading zeros`` () =
    let out =
        "? (192.168.1.1) at a:b:c:d:e:f on en0 ifscope [ethernet]\n"
        + "? (192.168.1.20) at (incomplete) on en0 ifscope [ethernet]\n"
        + "? (192.168.1.255) at ff:ff:ff:ff:ff:ff on en0 ifscope [ethernet]\n"
        + "? (224.0.0.251) at 1:0:5e:0:0:fb on en0 ifscope permanent [ethernet]\n"
    let m = Network.parseArpBsd out
    Assert.Equal(Some "0a:0b:0c:0d:0e:0f", m.TryFind "192.168.1.1")
    Assert.False(m.ContainsKey "192.168.1.20")
    Assert.False(m.ContainsKey "192.168.1.255")
    Assert.Equal(Some "01:00:5e:00:00:fb", m.TryFind "224.0.0.251")

/// One rt_msghdr + sockaddr_inarp + sockaddr_dl, as the kernel lays out an ARP entry.
let private arpEntry (ip: byte[]) (mac: byte[]) =
    let sdl = Array.concat [ [| 20uy; 18uy (* AF_LINK *); 4uy; 0uy; 6uy (* IFT_ETHER *); 3uy (* "en0" *); byte mac.Length; 0uy |]; "en0"B; mac; Array.zeroCreate 3 ]
    let sin = Array.concat [ [| 16uy; 2uy (* AF_INET *); 0uy; 0uy |]; ip; Array.zeroCreate 8 ]
    let len = 92 + sin.Length + sdl.Length
    let hdr = Array.zeroCreate<byte> 92
    BitConverter.GetBytes(uint16 len).CopyTo(hdr, 0)
    Array.concat [ hdr; sin; sdl ]

[<Fact>]
let ``the kernel's ARP dump gives IP to MAC`` () =
    let buf =
        Array.concat
            [ arpEntry [| 192uy; 168uy; 1uy; 1uy |] [| 0x0auy; 0x0buy; 0x0cuy; 0x0duy; 0x0euy; 0x0fuy |]
              arpEntry [| 192uy; 168uy; 1uy; 20uy |] [||] // incomplete: no address yet
              arpEntry [| 192uy; 168uy; 1uy; 255uy |] (Array.create 6 0xffuy) ]
    let m = Network.parseRouteDump buf
    Assert.Equal(Some "0a:0b:0c:0d:0e:0f", m.TryFind "192.168.1.1")
    Assert.Equal(1, m.Count)
    Assert.True((Network.parseRouteDump buf[.. 100]).IsEmpty) // cut short

[<Fact>]
let ``a MAC macOS hides is no MAC`` () =
    Assert.Equal(Some "0a:1b:2c:3d:4e:5f", Network.macAddress [| 0x0auy; 0x1buy; 0x2cuy; 0x3duy; 0x4euy; 0x5fuy |])
    Assert.Equal(None, Network.macAddress [| 2uy; 0uy; 0uy; 0uy; 0uy; 0uy |])
    Assert.Equal(None, Network.macAddress [||])

[<Fact>]
let ``networksetup ports say which interface is Wi-Fi`` () =
    let out =
        "\nHardware Port: Ethernet Adapter (en4)\nDevice: en4\nEthernet Address: aa:bb:cc:dd:ee:01\n\n"
        + "Hardware Port: Wi-Fi\nDevice: en0\nEthernet Address: aa:bb:cc:dd:ee:02\n\n"
        + "Hardware Port: Thunderbolt Bridge\nDevice: bridge0\nEthernet Address: aa:bb:cc:dd:ee:03\n\nVLAN Configurations\n===================\n"
    let ports = Network.parseHardwarePorts out
    Assert.Equal(Some "Wi-Fi", ports.TryFind "en0")
    let lan = [ IPAddress.Parse "192.168.1.10" ]
    Assert.Equal("wifi", Network.kindOn ports "en0" NetworkInterfaceType.Ethernet lan)
    Assert.Equal("ethernet", Network.kindOn ports "en4" NetworkInterfaceType.Ethernet lan)
    Assert.Equal("tailnet", Network.kindOn ports "utun4" NetworkInterfaceType.Unknown [ IPAddress.Parse "100.101.1.7" ])

[<Fact>]
let ``route -n get default gives the gateway and its interface`` () =
    let out = "   route to: default\ndestination: default\n       mask: default\n    gateway: 192.168.1.1\n  interface: en0\n      flags: <UP,GATEWAY,DONE,STATIC,PRCLONING,GLOBAL>\n"
    Assert.Equal(Some("192.168.1.1", "en0"), Network.parseRouteDefault out)
    Assert.Equal(None, Network.parseRouteDefault "    gateway: link#14\n  interface: utun4\n")

[<Fact>]
let ``sw_vers and uname name the Mac's OS`` () =
    let sw = Manifest.parseSwVers "ProductName:\t\tmacOS\nProductVersion:\t\t26.1\nBuildVersion:\t\t25B78\n"
    Assert.Equal("macOS 26.1", Manifest.macName sw)
    Assert.Equal("macOS 26.1 (a)", Manifest.macName (sw.Add("ProductVersionExtra", "(a)")))
    Assert.Equal(Some "25.1.0", Manifest.darwinKernel "Darwin 25.1.0\n")
    Assert.Equal(None, Manifest.darwinKernel "macOS 26.1") // .NET's OSDescription
    Assert.Equal(Some "25.1.0", Manifest.darwinKernel "Darwin 25.1.0 Darwin Kernel Version 25.1.0: Mon Oct 20 19:34:05 PDT 2025; root:xnu-12377.41.6~2/RELEASE_ARM64_T8103")
    Assert.Equal(None, Manifest.darwinKernel "Linux 6.8.0-50-generic #51-Ubuntu SMP")

[<Fact>]
let ``brew lists take the linked version`` () =
    let ps = Manifest.parseBrewList "git 2.51.0\nnode 22.11.0 24.1.0\nopenssl@3 3.6.0\nlonely\n"
    Assert.Equal<Package[]>(
        [| { Name = "git"; Version = "2.51.0" }; { Name = "node"; Version = "24.1.0" }
           { Name = "openssl@3"; Version = "3.6.0" }; { Name = "lonely"; Version = "" } |],
        ps)

[<Fact>]
let ``brew outdated json gives formula and cask upgrades`` () =
    let json =
        """{ "formulae": [ { "name": "git", "installed_versions": ["2.50.1"], "current_version": "2.51.0", "pinned": false } ],
             "casks": [ { "name": "visual-studio-code", "installed_versions": "1.104.0", "current_version": "1.105.1" } ] }"""
    let f, c = Manifest.parseBrewOutdated json
    Assert.Equal<Upgrade[]>([| { Name = "git"; From = "2.50.1"; To = "2.51.0" } |], f)
    Assert.Equal<Upgrade[]>([| { Name = "visual-studio-code"; From = "1.104.0"; To = "1.105.1" } |], c)
    Assert.Equal<Upgrade[] * Upgrade[]>(([||], [||]), Manifest.parseBrewOutdated "not json")

[<Fact>]
let ``launchctl print state is the job's own`` () =
    let out = "gui/501/com.example.web = {\n\tactive count = 1\n\tpath = <home>/Library/LaunchAgents/com.example.web.plist\n\tstate = running\n\n\tendpoints = {\n\t\t\"com.example.web.sock\" = {\n\t\t\tstate = active\n\t\t}\n\t}\n}\n"
    Assert.Equal(Some "running", Services.parseLaunchctlState out)
    Assert.Equal(Some "not running", Services.parseLaunchctlState "x = {\n\tstate = not running\n}\n")
    Assert.Equal("launchd com.example.web", Services.describe (Config.Launchd "com.example.web"))

[<Fact>]
let ``a launchd service check loads from config`` () =
    let path = Path.Combine(Path.GetTempPath(), $"harbor-launchd-{Guid.NewGuid():N}.json")
    File.WriteAllText(path, """{ "services": [ { "name": "web", "check": { "kind": "launchd", "label": "com.example.web" } } ] }""")
    try
        match Config.load (Some path) with
        | Ok(c, _) -> Assert.Equal(Config.Launchd "com.example.web", c.Services[0].Check)
        | Error e -> failwith e
    finally
        File.Delete path

[<Fact>]
let ``mac roles open apps by name and ask them to quit by argument`` () =
    Assert.Equal<string list>([ "open"; "-a"; "Xcode" ], Roles.macOpen "Xcode")
    Assert.Equal<string list>([ "open"; "/Applications/Xcode.app" ], Roles.macOpen "/Applications/Xcode.app")
    Assert.Equal<string list>([ "open"; "https://example.com" ], Roles.macOpen "https://example.com")
    // the app name is passed as argv, so a name can't change the script
    Assert.DoesNotContain(Roles.macQuitScript, fun (a: string) -> a.Contains "Docker")
    Assert.Equal("on run argv", Roles.macQuitScript[2])
