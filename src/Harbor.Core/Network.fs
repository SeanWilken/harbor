/// This machine's network interfaces, with each one's gateway and the gateway's hardware address
/// (what tells two networks with the same private subnet apart).
module Harbor.Network

open System
open System.IO
open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open System.Threading.Tasks
open Harbor.Domain

/// Container/VM bridges and virtual adapters say nothing about where the machine is. On macOS also
/// the Thunderbolt bridge, AirDrop (awdl, llw), the T2/Apple-silicon internal link (anpi), the
/// hotspot (ap) and tunnels (gif, stf). utun stays: Tailscale is one, found by its address.
let private virtualName =
    Regex(@"^(lo|docker|podman|veth|br-|virbr|cni|flannel|vEthernet|vmnet|VirtualBox|Loopback|bridge\d|awdl|llw|anpi|ap\d|gif|stf)", RegexOptions.IgnoreCase)

let isTailnet (ip: IPAddress) =
    match ip.AddressFamily with
    | AddressFamily.InterNetwork ->
        let b = ip.GetAddressBytes()
        b[0] = 100uy && b[1] >= 64uy && b[1] <= 127uy // 100.64.0.0/10
    | AddressFamily.InterNetworkV6 -> ip.ToString().StartsWith("fd7a:115c:a1e0:", StringComparison.OrdinalIgnoreCase)
    | _ -> false

/// `macPorts` is device -> hardware port from `networksetup -listallhardwareports` (macOS only).
let kindOn (macPorts: Map<string, string>) (name: string) (t: NetworkInterfaceType) (addrs: IPAddress seq) =
    let port = macPorts.TryFind name
    if name.StartsWith("tailscale", StringComparison.OrdinalIgnoreCase) || Seq.exists isTailnet addrs then "tailnet"
    // .NET on Linux and macOS reports Wi-Fi as Ethernet; sysfs and networksetup know better.
    elif t = NetworkInterfaceType.Wireless80211 || (OperatingSystem.IsLinux() && Directory.Exists $"/sys/class/net/{name}/wireless") then "wifi"
    elif port |> Option.exists (fun p -> p = "Wi-Fi" || p = "AirPort") then "wifi"
    elif port |> Option.exists (fun p -> p.Contains "Ethernet" || p.Contains "LAN") then "ethernet"
    elif t = NetworkInterfaceType.Ethernet || t = NetworkInterfaceType.GigabitEthernet || t = NetworkInterfaceType.FastEthernetT then "ethernet"
    else "other"

let kind (name: string) (t: NetworkInterfaceType) (addrs: IPAddress seq) = kindOn Map.empty name t addrs

/// `networksetup -listallhardwareports`: `Hardware Port: Wi-Fi` then `Device: en0` -> en0 -> Wi-Fi.
let parseHardwarePorts (out: string) : Map<string, string> =
    let re = Regex(@"^Hardware Port:\s*(.+?)\s*\r?\nDevice:\s*(\S+)", RegexOptions.Multiline)
    re.Matches out |> Seq.map (fun m -> m.Groups[2].Value, m.Groups[1].Value) |> Map.ofSeq

/// `route -n get default` -> (gateway, interface).
let parseRouteDefault (out: string) : (string * string) option =
    let field k =
        let m = Regex.Match(out, @"^\s*" + k + @":\s*(\S+)", RegexOptions.Multiline)
        if m.Success then Some m.Groups[1].Value else None
    match field "gateway", field "interface" with
    | Some g, Some i when fst (IPAddress.TryParse g) -> Some(g, i) // not `link#4`
    | _ -> None

let private normMac (s: string) = s.Replace('-', ':').ToLowerInvariant()

/// IP -> MAC from /proc/net/arp (Linux) or `arp -a` (Windows). Incomplete entries are skipped.
let parseArp (text: string) : Map<string, string> =
    let mac = Regex(@"^\s*(\d+\.\d+\.\d+\.\d+)\s+(?:0x\w+\s+0x\w+\s+)?([0-9a-fA-F]{2}(?:[:-][0-9a-fA-F]{2}){5})\b", RegexOptions.Multiline)
    mac.Matches text
    |> Seq.map (fun m -> m.Groups[1].Value, normMac m.Groups[2].Value)
    |> Seq.filter (fun (_, m) -> m <> "00:00:00:00:00:00")
    |> Map.ofSeq

/// `arp -an` on macOS: `? (192.168.1.1) at a:b:c:d:e:f on en0 ifscope [ethernet]`. macOS drops
/// leading zeros in each octet; they are put back so MACs compare with other platforms'.
let parseArpBsd (text: string) : Map<string, string> =
    let re = Regex(@"\((\d+\.\d+\.\d+\.\d+)\) at ([0-9a-fA-F]{1,2}(?::[0-9a-fA-F]{1,2}){5})\b")
    re.Matches text
    |> Seq.map (fun m -> m.Groups[1].Value, m.Groups[2].Value.Split(':') |> Array.map (fun o -> o.PadLeft(2, '0').ToLowerInvariant()) |> String.concat ":")
    |> Seq.filter (fun (_, m) -> m <> "00:00:00:00:00:00" && m <> "ff:ff:ff:ff:ff:ff")
    |> Map.ofSeq

/// Hardware address bytes -> "aa:bb:..". None when there is none, or when macOS hides it:
/// a process without Local Network access sees every MAC as 02:00:00:00:00:00.
let macAddress (bytes: byte[]) =
    match bytes |> Array.map (fun x -> x.ToString "x2") |> String.concat ":" with
    | "" | "00:00:00:00:00:00" | "02:00:00:00:00:00" -> None
    | m -> Some m

/// The kernel's ARP entries as `sysctl {CTL_NET, PF_ROUTE, 0, AF_INET, NET_RT_FLAGS, RTF_LLINFO}`
/// returns them (what `arp -an` reads): a run of rt_msghdr (92 bytes, rtm_msglen first) each
/// followed by the IPv4 sockaddr and, 4-byte aligned after it, the sockaddr_dl with the MAC.
let parseRouteDump (buf: byte[]) : Map<string, string> =
    let rec go (off: int) acc =
        if off + 92 > buf.Length then acc
        else
            let len = int (BitConverter.ToUInt16(buf, off))
            if len < 92 || off + len > buf.Length then acc
            else
                let sin = off + 92
                let sinLen = int buf[sin]
                let sdl = sin + ((sinLen + 3) &&& ~~~3)
                let entry =
                    if sinLen >= 8 && int buf[sin + 1] = int AddressFamily.InterNetwork && sdl + 8 <= off + len then
                        let nlen, alen = int buf[sdl + 5], int buf[sdl + 6]
                        let at = sdl + 8 + nlen
                        if alen = 6 && at + 6 <= off + len then
                            Some(string (IPAddress(ReadOnlySpan(buf, sin + 4, 4))), macAddress buf[at .. at + 5])
                        else None
                    else None
                let acc =
                    match entry with
                    | Some(ip, Some mac) when mac <> "ff:ff:ff:ff:ff:ff" -> Map.add ip mac acc
                    | _ -> acc
                go (off + len) acc
    go 0 Map.empty

module private Bsd =
    [<DllImport("libc", SetLastError = true)>]
    extern int sysctl(int[] name, uint32 namelen, byte[] oldp, unativeint& oldlenp, nativeint newp, unativeint newlen)

    /// The size query: no buffer.
    [<DllImport("libc", EntryPoint = "sysctl", SetLastError = true)>]
    extern int sysctlSize(int[] name, uint32 namelen, nativeint oldp, unativeint& oldlenp, nativeint newp, unativeint newlen)

    /// In process rather than through `arp`: macOS answers a helper tool with an empty table when
    /// Local Network access belongs to the app that started it.
    let arp () =
        try
            let mib = [| 4 (* CTL_NET *); 17 (* PF_ROUTE *); 0; 2 (* AF_INET *); 2 (* NET_RT_FLAGS *); 0x400 (* RTF_LLINFO *) |]
            let mutable size = 0un
            if sysctlSize(mib, 6u, 0n, &size, 0n, 0un) <> 0 || size = 0un then Map.empty
            else
                let buf = Array.zeroCreate<byte> (int size + 1024) // room for entries added in between
                let mutable got = unativeint buf.Length
                if sysctl(mib, 6u, buf, &got, 0n, 0un) <> 0 then Map.empty
                else parseRouteDump buf[.. int got - 1]
        with _ ->
            Map.empty

let private tool (argv: string list) : Task<string option> =
    task {
        match! Proc.run (TimeSpan.FromSeconds 5.) None [ "LC_ALL", "C" ] argv with
        | Ok o when o.Code = 0 -> return Some o.Out
        | _ -> return None
    }

let private arpTable () : Task<Map<string, string>> =
    task {
        if OperatingSystem.IsMacOS() then
            match Bsd.arp () with
            | m when not m.IsEmpty -> return m
            | _ ->
                let! o = tool [ "arp"; "-an" ]
                return o |> Option.map parseArpBsd |> Option.defaultValue Map.empty
        elif OperatingSystem.IsWindows() then
            match! Proc.run (TimeSpan.FromSeconds 5.) None [] [ "arp"; "-a" ] with
            | Ok o when o.Code = 0 -> return parseArp o.Out
            | _ -> return Map.empty
        else
            return (try parseArp (File.ReadAllText "/proc/net/arp") with _ -> Map.empty)
    }

let private macOf (n: NetworkInterface) = macAddress (n.GetPhysicalAddress().GetAddressBytes())

/// Up, non-virtual interfaces that have at least one address.
let interfaces () : Task<NetInterface[]> =
    task {
        let! arp = arpTable ()
        let mac = OperatingSystem.IsMacOS()
        let! ports = if mac then tool [ "networksetup"; "-listallhardwareports" ] else Task.FromResult None
        let! route = if mac then tool [ "route"; "-n"; "get"; "default" ] else Task.FromResult None
        let ports = ports |> Option.map parseHardwarePorts |> Option.defaultValue Map.empty
        let route = route |> Option.bind parseRouteDefault
        return
            NetworkInterface.GetAllNetworkInterfaces()
            |> Array.filter (fun n ->
                n.OperationalStatus = OperationalStatus.Up
                && n.NetworkInterfaceType <> NetworkInterfaceType.Loopback
                && not (virtualName.IsMatch n.Name))
            |> Array.choose (fun n ->
                try
                    let props = n.GetIPProperties()
                    let addrs =
                        props.UnicastAddresses
                        |> Seq.filter (fun a -> not a.Address.IsIPv6LinkLocal)
                        |> Array.ofSeq
                    if addrs.Length = 0 then None
                    else
                        let gateway =
                            props.GatewayAddresses
                            |> Seq.map (fun g -> g.Address)
                            |> Seq.tryFind (fun a -> a.AddressFamily = AddressFamily.InterNetwork && not (a.Equals IPAddress.Any))
                            |> Option.map string
                            // .NET may not see a Mac's gateways; the routing table does.
                            |> Option.orElse (route |> Option.filter (fun (_, i) -> i = n.Name) |> Option.map fst)
                        Some
                            { Name = n.Name
                              Kind = kindOn ports n.Name n.NetworkInterfaceType (addrs |> Seq.map _.Address)
                              Mac = macOf n
                              Addresses = addrs |> Array.map (fun a -> { Address = string a.Address; PrefixLength = a.PrefixLength })
                              Gateway = gateway
                              GatewayMac = gateway |> Option.bind arp.TryFind }
                with _ ->
                    None)
    }
