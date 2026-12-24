import AppKit
import WebKit
import CoreWLAN
import Foundation
import Darwin

let kAppTitle = "燕云帧率延迟小助手"

// ---------------- 小工具 ----------------
func sh(_ cmd: String) -> String {
    let p = Process()
    p.launchPath = "/bin/sh"
    p.arguments = ["-c", cmd]
    let pipe = Pipe()
    p.standardOutput = pipe
    p.standardError = pipe
    do { try p.run() } catch { return "" }
    p.waitUntilExit()
    let d = pipe.fileHandleForReading.readDataToEndOfFile()
    return String(data: d, encoding: .utf8) ?? ""
}

func jsonStr(_ o: Any) -> String {
    if let d = try? JSONSerialization.data(withJSONObject: o, options: []), let s = String(data: d, encoding: .utf8) {
        return s
    }
    return "{}"
}

func sysctlStr(_ name: String) -> String {
    var size = 0
    if sysctlbyname(name, nil, &size, nil, 0) != 0 || size <= 0 { return "" }
    var buf = [CChar](repeating: 0, count: size)
    if sysctlbyname(name, &buf, &size, nil, 0) != 0 { return "" }
    return String(cString: buf)
}

func sysctlU64(_ name: String) -> UInt64? {
    var v: UInt64 = 0
    var size = MemoryLayout<UInt64>.size
    if sysctlbyname(name, &v, &size, nil, 0) == 0 { return v }
    return nil
}

func nowMs() -> Double {
    return Double(DispatchTime.now().uptimeNanoseconds) / 1e6
}

// ---------------- TCP 延迟测试（POSIX 非阻塞 connect + poll） ----------------
func tcpPingOnce(host: String, port: Int, timeoutMs: Int) -> Double? {
    var hints = addrinfo()
    hints.ai_family = AF_UNSPEC
    hints.ai_socktype = SOCK_STREAM
    var res: UnsafeMutablePointer<addrinfo>? = nil
    if getaddrinfo(host, String(port), &hints, &res) != 0 { return nil }
    defer { if res != nil { freeaddrinfo(res) } }
    var cur = res
    while let c = cur {
        let ai = c.pointee
        cur = ai.ai_next
        let fd = socket(ai.ai_family, ai.ai_socktype, ai.ai_protocol)
        if fd < 0 { continue }
        var flags = fcntl(fd, F_GETFL, 0)
        flags |= O_NONBLOCK
        _ = fcntl(fd, F_SETFL, flags)
        let t0 = nowMs()
        let rc = connect(fd, ai.ai_addr, ai.ai_addrlen)
        var ok = false
        if rc == 0 {
            ok = true
        } else if errno == EINPROGRESS {
            var pfd = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
            let pr = poll(&pfd, 1, Int32(timeoutMs))
            if pr > 0 {
                var soErr: Int32 = 0
                var len = socklen_t(MemoryLayout<Int32>.size)
                getsockopt(fd, SOL_SOCKET, SO_ERROR, &soErr, &len)
                ok = (soErr == 0 || soErr == ECONNREFUSED)
            }
        } else if errno == ECONNREFUSED {
            ok = true
        }
        let dt = nowMs() - t0
        close(fd)
        if ok { return dt }
    }
    return nil
}

func tcping(host: String, port: Int, count: Int, timeoutMs: Int) -> [String: Any] {
    var out: [String: Any] = [:]
    let c = max(1, min(50, count))
    var rtts: [Double] = []
    var lost = 0
    for i in 0..<c {
        if let ms = tcpPingOnce(host: host, port: port, timeoutMs: timeoutMs) {
            rtts.append(ms)
        } else {
            lost += 1
        }
        if i < c - 1 { usleep(120_000) }
    }
    out["host"] = host
    out["port"] = port
    out["count"] = c
    out["lost"] = lost
    out["loss"] = (Double(lost) * 1000.0 / Double(c)).rounded() / 10.0
    if rtts.isEmpty {
        out["ok"] = false
        out["msg"] = "全部超时（目标不可达或端口被丢包）"
        return out
    }
    let sum = rtts.reduce(0, +)
    let avg = sum / Double(rtts.count)
    let mn = rtts.min() ?? 0
    let mx = rtts.max() ?? 0
    var jitSum = 0.0
    for i in 1..<rtts.count { jitSum += abs(rtts[i] - rtts[i - 1]) }
    let jit = rtts.count > 1 ? jitSum / Double(rtts.count - 1) : 0
    out["ok"] = true
    out["avg"] = (avg * 10).rounded() / 10
    out["min"] = (mn * 10).rounded() / 10
    out["max"] = (mx * 10).rounded() / 10
    out["jitter"] = (jit * 10).rounded() / 10
    out["curve"] = rtts.map { ($0 * 10).rounded() / 10 }
    return out
}

// ---------------- DNS 测速（UDP 53 自建查询包） ----------------
func dnsQueryMs(server: String, domain: String, timeoutMs: Int) -> Double? {
    var pkt: [UInt8] = []
    let id = UInt16.random(in: 1...65534)
    pkt.append(UInt8(id >> 8))
    pkt.append(UInt8(id & 0xff))
    pkt += [0x01, 0x00, 0x00, 0x01, 0, 0, 0, 0, 0, 0]
    for part in domain.split(separator: ".") {
        let b = Array(part.utf8)
        if b.count > 63 { return nil }
        pkt.append(UInt8(b.count))
        pkt += b
    }
    pkt += [0, 0, 1, 0, 1]

    let fd = socket(AF_INET, SOCK_DGRAM, 0)
    if fd < 0 { return nil }
    defer { close(fd) }
    var tv = timeval(tv_sec: timeoutMs / 1000, tv_usec: Int32((timeoutMs % 1000) * 1000))
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
    var addr = sockaddr_in()
    addr.sin_family = sa_family_t(AF_INET)
    addr.sin_port = in_port_t(53).bigEndian
    if inet_pton(AF_INET, server, &addr.sin_addr) != 1 { return nil }
    let t0 = nowMs()
    let sent = withUnsafePointer(to: &addr) { ptr -> Int in
        ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sa in
            sendto(fd, pkt, pkt.count, 0, sa, socklen_t(MemoryLayout<sockaddr_in>.size))
        }
    }
    if sent < 0 { return nil }
    var buf = [UInt8](repeating: 0, count: 512)
    let n = recvfrom(fd, &buf, 512, 0, nil, nil)
    let t1 = nowMs()
    if n < 12 { return nil }
    let rid = (UInt16(buf[0]) << 8) | UInt16(buf[1])
    if rid != id { return nil }
    return t1 - t0
}

func dnsBench(domain: String, tries: Int) -> [String: Any] {
    let dom = domain.trimmingCharacters(in: .whitespaces).isEmpty ? "www.baidu.com" : domain
    let t = max(1, min(5, tries))
    let servers = ["223.5.5.5", "223.6.6.6", "119.29.29.29", "114.114.114.114", "180.76.76.76", "1.2.4.8", "8.8.8.8", "1.1.1.1"]
    let names = ["阿里 DNS", "阿里 DNS 备", "腾讯 DNSPod", "114 DNS", "百度 DNS", "CNNIC sDNS", "Google DNS", "Cloudflare"]
    var list: [[String: Any]] = []
    for i in 0..<servers.count {
        var ok: [Double] = []
        var lost = 0
        for k in 0..<t {
            if let ms = dnsQueryMs(server: servers[i], domain: dom, timeoutMs: 1500) { ok.append(ms) } else { lost += 1 }
            if k < t - 1 { usleep(30_000) }
        }
        var e: [String: Any] = ["ip": servers[i], "name": names[i], "loss": Int((Double(lost) * 100.0 / Double(t)).rounded())]
        if ok.isEmpty {
            e["ok"] = false
            e["avg"] = -1
        } else {
            let avg = ok.reduce(0, +) / Double(ok.count)
            e["ok"] = true
            e["avg"] = (avg * 10).rounded() / 10
        }
        list.append(e)
    }
    return ["ok": true, "domain": dom, "list": list]
}

// ---------------- 公网 IP ----------------
func publicIp() -> [String: Any] {
    let raw = sh("/usr/bin/curl -s --max-time 6 'http://ip-api.com/json/?fields=query,country,regionName,city,isp&lang=zh-CN'")
    if let d = raw.data(using: .utf8), let j = try? JSONSerialization.jsonObject(with: d) as? [String: Any] {
        if let ip = j["query"] as? String, !ip.isEmpty {
            let area = ((j["country"] as? String ?? "") + (j["regionName"] as? String ?? "") + (j["city"] as? String ?? "")).trimmingCharacters(in: .whitespaces)
            return ["ok": true, "ip": ip, "area": area, "isp": j["isp"] as? String ?? ""]
        }
    }
    let raw2 = sh("/usr/bin/curl -s --max-time 6 'https://api.ipify.org?format=json'")
    if let d = raw2.data(using: .utf8), let j = try? JSONSerialization.jsonObject(with: d) as? [String: Any] {
        if let ip = j["ip"] as? String, !ip.isEmpty {
            return ["ok": true, "ip": ip, "area": "", "isp": ""]
        }
    }
    return ["ok": false, "msg": "查询失败（无网络或超时）"]
}

// ---------------- 设备 / 网络信息 ----------------
func deviceInfo() -> [String: Any] {
    var d: [String: Any] = [:]
    d["model"] = sysctlStr("hw.model")
    let chip = sysctlStr("machdep.cpu.brand_string")
    d["chip"] = chip.isEmpty ? sysctlStr("hw.product") : chip
    d["os"] = ProcessInfo.processInfo.operatingSystemVersionString
    d["cores"] = ProcessInfo.processInfo.processorCount
    if let mem = sysctlU64("hw.memsize") { d["memGb"] = Int(mem / 1073741824) }
    if let scr = NSScreen.main {
        d["screen"] = "\(Int(scr.frame.width)) x \(Int(scr.frame.height)) pt"
        d["scale"] = Double(scr.backingScaleFactor)
    }
    let did = CGMainDisplayID()
    if let mode = CGDisplayCopyDisplayMode(did) {
        d["refreshRate"] = (mode.refreshRate * 10).rounded() / 10
        d["pixels"] = "\(mode.width) x \(mode.height)"
    }
    return d
}

func netInfo() -> [String: Any] {
    var d: [String: Any] = [:]
    var ssid = ""
    var rssi = 0
    var rate = 0.0
    var band = ""
    var channel = 0
    var ifname = "en0"
    let cw = CWWiFiClient.shared()
    if let iface = cw.interface() {
        if let nm = iface.interfaceName { ifname = nm }
        if let s = iface.ssid() { ssid = s }
        rssi = iface.rssiValue()
        rate = iface.transmitRate()
        if let ch = iface.wlanChannel() {
            channel = ch.channelNumber
            switch ch.channelBand {
            case .band2GHz: band = "2.4GHz"
            case .band5GHz: band = "5GHz"
            case .band6GHz: band = "6GHz"
            default: band = ""
            }
        }
    }
    if ssid.isEmpty {
        let o = sh("/usr/sbin/networksetup -getairportnetwork \(ifname) 2>/dev/null")
        if let r = o.range(of: "Current Wi-Fi Network: ") {
            ssid = String(o[r.upperBound...]).trimmingCharacters(in: .whitespacesAndNewlines)
        }
    }
    var gw = ""
    var defIface = ""
    let rt = sh("/sbin/route -n get default 2>/dev/null")
    for line in rt.split(separator: "\n") {
        let s = line.trimmingCharacters(in: .whitespaces)
        if s.hasPrefix("gateway:") { gw = s.replacingOccurrences(of: "gateway:", with: "").trimmingCharacters(in: .whitespaces) }
        if s.hasPrefix("interface:") { defIface = s.replacingOccurrences(of: "interface:", with: "").trimmingCharacters(in: .whitespaces) }
    }
    let isWifi = (!ssid.isEmpty || rssi != 0 || !band.isEmpty) && (defIface.isEmpty || defIface == ifname)
    d["type"] = isWifi ? "wifi" : (defIface.isEmpty ? "none" : "ethernet")
    d["iface"] = defIface.isEmpty ? ifname : defIface
    d["ssid"] = ssid
    d["rssi"] = rssi
    d["linkSpeed"] = (rate * 10).rounded() / 10
    d["band"] = band
    d["channel"] = channel
    let lip = sh("/usr/sbin/ipconfig getifaddr \(defIface.isEmpty ? ifname : defIface) 2>/dev/null").trimmingCharacters(in: .whitespacesAndNewlines)
    d["localIp"] = lip
    d["gateway"] = gw
    var dns: [String] = []
    let sc = sh("/usr/sbin/scutil --dns 2>/dev/null")
    for line in sc.split(separator: "\n") {
        let s = line.trimmingCharacters(in: .whitespaces)
        if s.hasPrefix("nameserver["), let idx = s.range(of: ": ") {
            let ip = String(s[idx.upperBound...]).trimmingCharacters(in: .whitespaces)
            if !ip.isEmpty && !dns.contains(ip) && dns.count < 4 { dns.append(ip) }
        }
    }
    d["dns"] = dns
    return d
}

func powerState() -> [String: Any] {
    let g = sh("/usr/bin/pmset -g 2>/dev/null")
    var low = "未知"
    var mode = "未知"
    for line in g.split(separator: "\n") {
        let s = line.trimmingCharacters(in: .whitespaces)
        if s.hasPrefix("lowpowermode") {
            let parts = s.split(separator: " ")
            if parts.count >= 2 { low = parts[1] == "1" ? "已开启" : "已关闭" }
        }
        if s.hasPrefix("powermode") {
            let parts = s.split(separator: " ")
            if parts.count >= 2 {
                if parts[1] == "2" { mode = "高性能" } else if parts[1] == "1" { mode = "低功耗" } else { mode = "自动" }
            }
        }
    }
    return ["lowPower": low, "mode": mode]
}

// ---------------- 自动刷线（pf 防火墙临时拦截游戏服务器 IP） ----------------
let kRelayDir = NSHomeDirectory() + "/Library/Application Support/YanYunHelper"
let kRelayHelperPath = kRelayDir + "/relay_root.sh"
let kRelayCmdPath = kRelayDir + "/relay_cmd"
let kRelayStatePath = kRelayDir + "/relay_state"

let kRelayHelperScript = """
#!/bin/bash
# 临时刷线助手：按命令文件里的指令用 pf 锚点拦截 / 放行目标 IP；空闲 15 分钟或收到 stop 自动清理退出
CMD="__CMD__"
STATE="__STATE__"
ANCHOR="com.apple.yanyun_relay"
last_line=""
last_active=$(date +%s)
while true; do
  if [ -f "$CMD" ]; then
    line=$(head -n1 "$CMD" 2>/dev/null | tr -d '\\r')
    if [ -n "$line" ] && [ "$line" != "$last_line" ]; then
      last_line="$line"
      kind=$(echo "$line" | awk '{print $1}')
      ip=$(echo "$line" | awk '{print $2}')
      if [ "$kind" = "block" ] && [ -n "$ip" ]; then
        printf 'block drop quick from any to %s\\n' "$ip" | /sbin/pfctl -a "$ANCHOR" -f - >/dev/null 2>&1
        /sbin/pfctl -E >/dev/null 2>&1
        echo "blocked $ip" > "$STATE"
        last_active=$(date +%s)
      elif [ "$kind" = "unblock" ]; then
        echo "" | /sbin/pfctl -a "$ANCHOR" -f - >/dev/null 2>&1
        echo "unblocked" > "$STATE"
        last_active=$(date +%s)
      elif [ "$kind" = "nice" ] && [ -n "$ip" ]; then
        /usr/bin/renice -n -10 -p "$ip" >/dev/null 2>&1
        last_active=$(date +%s)
        echo "nice $ip" > "$STATE"
      elif [ "$kind" = "nice0" ] && [ -n "$ip" ]; then
        /usr/bin/renice -n 0 -p "$ip" >/dev/null 2>&1
        last_active=$(date +%s)
        echo "nice0 $ip" > "$STATE"
      elif [ "$kind" = "keepalive" ]; then
        last_active=$(date +%s)
      elif [ "$kind" = "stop" ]; then
        echo "" | /sbin/pfctl -a "$ANCHOR" -f - >/dev/null 2>&1
        echo "stopped" > "$STATE"
        exit 0
      fi
    fi
  fi
  now=$(date +%s)
  if [ $((now - last_active)) -gt 900 ]; then
    echo "" | /sbin/pfctl -a "$ANCHOR" -f - >/dev/null 2>&1
    echo "timeout" > "$STATE"
    exit 0
  fi
  sleep 0.2
done
"""

func ensureRelayFiles() {
    let fm = FileManager.default
    try? fm.createDirectory(atPath: kRelayDir, withIntermediateDirectories: true, attributes: nil)
    let script = kRelayHelperScript.replacingOccurrences(of: "__CMD__", with: kRelayCmdPath).replacingOccurrences(of: "__STATE__", with: kRelayStatePath)
    try? script.write(toFile: kRelayHelperPath, atomically: true, encoding: .utf8)
    _ = sh("/bin/chmod 755 '\(kRelayHelperPath)'")
    if !fm.fileExists(atPath: kRelayCmdPath) { fm.createFile(atPath: kRelayCmdPath, contents: Data()) }
    _ = sh("/bin/chmod 666 '\(kRelayCmdPath)'")
}

func writeRelayCmd(_ s: String) {
    try? (s + "\n").write(toFile: kRelayCmdPath, atomically: true, encoding: .utf8)
}

func findGameEndpoint() -> (ip: String, port: Int)? {
    var pids: [String] = []
    let pg = sh("/usr/bin/pgrep -fil 'yysls|Where Winds Meet|wwm' 2>/dev/null")
    for line in pg.split(separator: "\n") {
        let s = String(line).trimmingCharacters(in: .whitespaces)
        if let first = s.split(separator: " ").first { pids.append(String(first)) }
    }
    var counts: [String: Int] = [:]
    var map: [String: (String, Int)] = [:]
    for pid in pids {
        let out = sh("/usr/sbin/lsof -nP -a -p \(pid) -i 2>/dev/null")
        for line in out.split(separator: "\n") {
            guard let arrow = line.range(of: "->") else { continue }
            let rest = String(line[arrow.upperBound...]).trimmingCharacters(in: .whitespaces)
            let tok = rest.split(separator: " ").first.map(String.init) ?? rest
            let parts = tok.split(separator: ":")
            guard parts.count == 2, let p = Int(parts[1]) else { continue }
            let ip = String(parts[0])
            if ip.contains("[") || ip.contains(":") { continue }
            if ip == "127.0.0.1" || ip.hasPrefix("10.") || ip.hasPrefix("192.168.") || ip.hasPrefix("172.16.") || ip.hasPrefix("172.17.") || ip.hasPrefix("172.18.") || ip.hasPrefix("172.19.") || ip.hasPrefix("172.2") || ip.hasPrefix("172.3") || ip.hasPrefix("169.254.") { continue }
            if p == 443 || p == 80 || p == 53 { continue }
            let k = "\(ip):\(p)"
            counts[k] = (counts[k] ?? 0) + 1
            map[k] = (ip, p)
        }
    }
    guard let best = counts.sorted(by: { $0.value > $1.value }).first else { return nil }
    return map[best.key]
}

func findGamePid() -> String {
    let pg = sh("/usr/bin/pgrep -fil 'yysls|Where Winds Meet|wwm' 2>/dev/null")
    for line in pg.split(separator: "\n") {
        let s = String(line).trimmingCharacters(in: .whitespaces)
        if let first = s.split(separator: " ").first { return String(first) }
    }
    return ""
}

func tcpingAvg(host: String, port: Int, count: Int) -> Double {
    var ok: [Double] = []
    for i in 0..<max(1, count) {
        if let ms = tcpPingOnce(host: host, port: port, timeoutMs: 800) { ok.append(ms) }
        if i < count - 1 { usleep(80_000) }
    }
    if ok.isEmpty { return -1 }
    return ((ok.reduce(0, +) / Double(ok.count)) * 10).rounded() / 10
}

func netOptimizeState() -> [String: Any] {
    var d: [String: Any] = [:]
    let aw = sh("/sbin/ifconfig awdl0 2>/dev/null")
    d["awdl"] = aw.isEmpty ? "不存在" : (aw.contains("status: active") ? "已启用" : "已关闭")
    let px = sh("/usr/sbin/scutil --proxy 2>/dev/null")
    var on = false
    for line in px.split(separator: "\n") {
        let s = line.trimmingCharacters(in: .whitespaces)
        if (s.hasPrefix("HTTPEnable") || s.hasPrefix("HTTPSEnable") || s.hasPrefix("SOCKSEnable")) && s.hasSuffix(": 1") { on = true }
    }
    d["proxy"] = on ? "已启用（建议关掉）" : "未启用"
    // IPv6
    let info = sh("/usr/sbin/networksetup -getinfo Wi-Fi 2>/dev/null")
    var ipv6 = "未知"
    for line in info.split(separator: "\n") {
        let s = line.trimmingCharacters(in: .whitespaces)
        if s.hasPrefix("IPv6:") { ipv6 = s.replacingOccurrences(of: "IPv6:", with: "").trimmingCharacters(in: .whitespaces) }
    }
    d["ipv6"] = ipv6
    // TCP delayed ack
    let da = sh("/usr/sbin/sysctl -n net.inet.tcp.delayed_ack 2>/dev/null").trimmingCharacters(in: .whitespacesAndNewlines)
    d["delayedAck"] = da.isEmpty ? "未知" : (da == "0" ? "已关闭 (0)" : "默认 (\(da))")
    // App Nap
    let an = sh("/usr/bin/defaults read NSGlobalDomain NSAppSleepDisabled 2>/dev/null").trimmingCharacters(in: .whitespacesAndNewlines)
    d["appNap"] = an == "1" ? "已关闭 App Nap" : "默认（开启）"
    // reduce motion / transparency
    let rm = sh("/usr/bin/defaults read com.apple.universalaccess reduceMotion 2>/dev/null").trimmingCharacters(in: .whitespacesAndNewlines)
    d["motion"] = rm == "1" ? "已开启（减少动态）" : "默认"
    // Spotlight
    let md = sh("/usr/bin/mdutil -s / 2>/dev/null")
    var spot = "未知"
    if md.contains("Indexing disabled") || md.contains("Indexing and searching disabled") { spot = "已关闭" }
    else if md.contains("Indexing enabled") { spot = "已开启" }
    d["spotlight"] = spot
    return d
}

func mtuProbe(host: String) -> [String: Any] {
    func ok(_ s: Int) -> Bool {
        let out = sh("/sbin/ping -c 1 -W 800 -D -s \(s) \(host) 2>/dev/null")
        return out.contains("bytes from")
    }
    var lo = 1200, hi = 1472, bestOk = 0
    if ok(hi) { return ["ok": true, "mtu": hi + 28] }
    for _ in 0..<9 {
        let mid = (lo + hi) / 2
        if ok(mid) { bestOk = mid; lo = mid + 1 } else { hi = mid - 1 }
        if lo > hi { break }
    }
    if bestOk == 0 { return ["ok": false, "msg": "探测失败（目标可能禁 ping 或路径限制）"] }
    return ["ok": true, "mtu": bestOk + 28]
}

// ---------------- 浮层（悬浮延迟窗） ----------------
final class OverlayPanel: NSPanel {
    override var canBecomeKey: Bool { return false }
    override var canBecomeMain: Bool { return false }
}

final class OverlayView: NSView {
    weak var panel: OverlayPanel?
    var startMouse = NSPoint.zero
    var startOrigin = NSPoint.zero
    var moved = false
    override func mouseDown(with event: NSEvent) {
        startMouse = NSEvent.mouseLocation
        startOrigin = panel?.frame.origin ?? .zero
        moved = false
    }
    override func mouseDragged(with event: NSEvent) {
        let m = NSEvent.mouseLocation
        let dx = m.x - startMouse.x
        let dy = m.y - startMouse.y
        if abs(dx) > 3 || abs(dy) > 3 { moved = true }
        if moved { panel?.setFrameOrigin(NSPoint(x: startOrigin.x + dx, y: startOrigin.y + dy)) }
    }
    override func mouseUp(with event: NSEvent) {
        if !moved { NotificationCenter.default.post(name: Notification.Name("YYOverlayTap"), object: nil) }
    }
    override func draw(_ dirtyRect: NSRect) {
        NSColor(calibratedRed: 0.04, green: 0.055, blue: 0.075, alpha: 0.86).setFill()
        NSBezierPath(roundedRect: bounds, xRadius: 10, yRadius: 10).fill()
    }
}

// ---------------- App 主体 ----------------
final class AppDelegate: NSObject, NSApplicationDelegate, WKScriptMessageHandler, WKNavigationDelegate, WKUIDelegate {
    var window: NSWindow!
    var web: WKWebView!
    var overlay: OverlayPanel?
    var overlayLabel: NSTextField?
    var overlayTimer: Timer?
    var overlayHost = "223.5.5.5"
    var overlayPort = 443
    var relayRunning = false
    var relayStop = false
    var relayThread: Thread?
    var pinIp = UserDefaults.standard.string(forKey: "yy_pin_ip") ?? ""
    var pinPort = UserDefaults.standard.integer(forKey: "yy_pin_port")
    var pinMs = UserDefaults.standard.double(forKey: "yy_pin_ms")
    var guardEnabled = false
    var guardTimer: Timer?
    var guardLastAction = Date.distantPast
    var prioEnabled = false
    var prioTimer: Timer?
    var lastNice = ""

    func applicationDidFinishLaunching(_ notification: Notification) {
        NSApp.setActivationPolicy(.regular)
        buildMenu()
        let cfg = WKWebViewConfiguration()
        let ucc = WKUserContentController()
        ucc.add(self, name: "native")
        cfg.userContentController = ucc
        web = WKWebView(frame: .zero, configuration: cfg)
        web.navigationDelegate = self
        web.uiDelegate = self
        web.setValue(false, forKey: "drawsBackground")
        let rect = NSRect(x: 0, y: 0, width: 1180, height: 800)
        window = NSWindow(contentRect: rect, styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.title = kAppTitle
        window.appearance = NSAppearance(named: .darkAqua)
        window.backgroundColor = NSColor(calibratedRed: 0.04, green: 0.055, blue: 0.075, alpha: 1)
        window.contentView = web
        window.minSize = NSSize(width: 900, height: 640)
        window.center()
        window.makeKeyAndOrderFront(nil)
        if let url = Bundle.main.url(forResource: "index", withExtension: "html") {
            web.loadFileURL(url, allowingReadAccessTo: url.deletingLastPathComponent())
        }
        NSApp.activate(ignoringOtherApps: true)
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { return true }

    func applicationWillTerminate(_ notification: Notification) {
        relayStop = true
        writeRelayCmd("stop")
    }

    // ---------- JS alert / confirm 原生弹框 ----------
    func webView(_ webView: WKWebView, runJavaScriptAlertPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping () -> Void) {
        let al = NSAlert()
        al.messageText = kAppTitle
        al.informativeText = message
        al.addButton(withTitle: "好")
        if let w = window { al.beginSheetModal(for: w) { _ in completionHandler() } } else { al.runModal(); completionHandler() }
    }

    func webView(_ webView: WKWebView, runJavaScriptConfirmPanelWithMessage message: String, initiatedByFrame frame: WKFrameInfo, completionHandler: @escaping (Bool) -> Void) {
        let al = NSAlert()
        al.messageText = "请确认"
        al.informativeText = message
        al.addButton(withTitle: "我已知晓，继续")
        al.addButton(withTitle: "取消")
        if let w = window {
            al.beginSheetModal(for: w) { r in completionHandler(r == .alertFirstButtonReturn) }
        } else {
            let r = al.runModal()
            completionHandler(r == .alertFirstButtonReturn)
        }
    }

    func buildMenu() {
        let main = NSMenu()
        let appItem = NSMenuItem()
        main.addItem(appItem)
        let appMenu = NSMenu()
        appItem.submenu = appMenu
        appMenu.addItem(withTitle: "退出 \(kAppTitle)", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let editItem = NSMenuItem()
        main.addItem(editItem)
        let editMenu = NSMenu(title: "编辑")
        editItem.submenu = editMenu
        editMenu.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        NSApp.mainMenu = main
    }

    // ---------- JS 桥 ----------
    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let body = message.body as? [String: Any], let m = body["m"] as? String else { return }
        let cb = body["cb"] as? String ?? ""
        switch m {
        case "device":
            send(cb, jsonStr(deviceInfo()))
        case "net":
            send(cb, jsonStr(netInfo()))
        case "powerState":
            send(cb, jsonStr(powerState()))
        case "tcping":
            let host = body["host"] as? String ?? ""
            let port = body["port"] as? Int ?? 443
            let count = body["count"] as? Int ?? 10
            DispatchQueue.global().async {
                let r = tcping(host: host, port: port, count: count, timeoutMs: 1000)
                DispatchQueue.main.async { self.send(cb, jsonStr(r)) }
            }
        case "dnsBench":
            let dom = body["domain"] as? String ?? "www.baidu.com"
            let tries = body["tries"] as? Int ?? 3
            DispatchQueue.global().async {
                let r = dnsBench(domain: dom, tries: tries)
                DispatchQueue.main.async { self.send(cb, jsonStr(r)) }
            }
        case "publicIp":
            DispatchQueue.global().async {
                let r = publicIp()
                DispatchQueue.main.async { self.send(cb, jsonStr(r)) }
            }
        case "metalHud":
            let on = body["on"] as? Bool ?? false
            _ = sh(on ? "/bin/launchctl setenv MTL_HUD_ENABLED 1" : "/bin/launchctl unsetenv MTL_HUD_ENABLED")
            send(cb, jsonStr(["ok": true, "on": on]))
        case "setDns":
            let ip = body["ip"] as? String ?? ""
            let cmd = ip.isEmpty
                ? "/usr/sbin/networksetup -setdnsservers Wi-Fi Empty 2>&1 || /usr/sbin/networksetup -setdnsservers AirPort Empty 2>&1"
                : "/usr/sbin/networksetup -setdnsservers Wi-Fi \(ip) 2>&1 || /usr/sbin/networksetup -setdnsservers AirPort \(ip) 2>&1"
            adminShell(cmd) { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "powerOn":
            let cmd = "/usr/bin/pmset -b lowpowermode 0 2>/dev/null; /usr/bin/pmset -c lowpowermode 0 2>/dev/null; /usr/bin/pmset -a powermode 2 2>/dev/null; echo done"
            adminShell(cmd) { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "overlayStart":
            overlayHost = body["host"] as? String ?? "223.5.5.5"
            overlayPort = body["port"] as? Int ?? 443
            startOverlay()
            send(cb, jsonStr(["ok": true]))
        case "overlayStop":
            stopOverlay()
            send(cb, jsonStr(["ok": true]))
        case "openSettings":
            openSettings(body["which"] as? String ?? "")
            send(cb, jsonStr(["ok": true]))
        case "saveReport":
            saveReport(body["text"] as? String ?? "", cb)
        case "relayStart":
            let bs = body["blockSec"] as? Int ?? 4
            let gs = body["gapSec"] as? Int ?? 12
            let rd = body["rounds"] as? Int ?? 0
            let aw = body["autoWindow"] as? Int ?? 20
            var am = 0.0
            if let v = body["autoMargin"] as? Double { am = v } else if let v = body["autoMargin"] as? Int { am = Double(v) }
            let ap = body["autoPin"] as? Bool ?? true
            let mh = body["host"] as? String ?? ""
            let mp = body["port"] as? Int ?? 0
            beginRelay(blockSec: bs, gapSec: gs, rounds: rd, autoWindow: aw, autoMargin: am, autoPin: ap, manualHost: mh, manualPort: mp)
            send(cb, jsonStr(["ok": true]))
        case "relayStop":
            relayStop = true
            writeRelayCmd("stop")
            send(cb, jsonStr(["ok": true]))
        case "findGame":
            if let e = findGameEndpoint() { send(cb, jsonStr(["ok": true, "ip": e.ip, "port": e.port])) } else { send(cb, jsonStr(["ok": false])) }
        case "flushDns":
            adminShell("/usr/bin/dscacheutil -flushcache 2>/dev/null; /usr/bin/killall -HUP mDNSResponder 2>/dev/null; echo ok") { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "awdl":
            let on = body["on"] as? Bool ?? false
            adminShell(on ? "/sbin/ifconfig awdl0 up 2>&1; echo ok" : "/sbin/ifconfig awdl0 down 2>&1; echo ok") { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "proxyOff":
            adminShell("/usr/sbin/networksetup -setwebproxystate Wi-Fi off 2>&1; /usr/sbin/networksetup -setsecurewebproxystate Wi-Fi off 2>&1; /usr/sbin/networksetup -setsocksfirewallproxystate Wi-Fi off 2>&1; echo ok") { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "netState":
            send(cb, jsonStr(netOptimizeState()))
        case "ipv6":
            let on = body["on"] as? Bool ?? true
            let cmd = on ? "/usr/sbin/networksetup -setv6automatic Wi-Fi 2>&1; echo ok" : "/usr/sbin/networksetup -setv6off Wi-Fi 2>&1; echo ok"
            adminShell(cmd) { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "delayedAck":
            let on = body["on"] as? Bool ?? true
            adminShell("/usr/sbin/sysctl -w net.inet.tcp.delayed_ack=\(on ? "3" : "0") >/dev/null 2>&1; echo ok") { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "appNap":
            let off = body["off"] as? Bool ?? true
            _ = sh(off ? "/usr/bin/defaults write NSGlobalDomain NSAppSleepDisabled -bool true" : "/usr/bin/defaults delete NSGlobalDomain NSAppSleepDisabled 2>/dev/null")
            send(cb, jsonStr(["ok": true]))
        case "reduceMotion":
            let on = body["on"] as? Bool ?? true
            _ = sh(on ? "/usr/bin/defaults write com.apple.universalaccess reduceMotion -bool true; /usr/bin/defaults write com.apple.universalaccess reduceTransparency -bool true" : "/usr/bin/defaults write com.apple.universalaccess reduceMotion -bool false; /usr/bin/defaults write com.apple.universalaccess reduceTransparency -bool false")
            send(cb, jsonStr(["ok": true]))
        case "spotlight":
            let off = body["off"] as? Bool ?? true
            adminShell(off ? "/usr/bin/mdutil -a -i off 2>&1; echo ok" : "/usr/bin/mdutil -a -i on 2>&1; echo ok") { ok, out in self.send(cb, jsonStr(["ok": ok, "msg": out])) }
        case "pinCurrent":
            if let e = findGameEndpoint() {
                let ms = tcpingAvg(host: e.ip, port: e.port, count: 4)
                pinIp = e.ip; pinPort = e.port; pinMs = ms
                UserDefaults.standard.set(e.ip, forKey: "yy_pin_ip")
                UserDefaults.standard.set(e.port, forKey: "yy_pin_port")
                UserDefaults.standard.set(ms, forKey: "yy_pin_ms")
                send(cb, jsonStr(["ok": true, "ip": e.ip, "port": e.port, "ms": ms]))
            } else { send(cb, jsonStr(["ok": false])) }
        case "pinClear":
            pinIp = ""; pinPort = 0; pinMs = -1
            UserDefaults.standard.removeObject(forKey: "yy_pin_ip")
            UserDefaults.standard.removeObject(forKey: "yy_pin_port")
            UserDefaults.standard.removeObject(forKey: "yy_pin_ms")
            send(cb, jsonStr(["ok": true]))
        case "pinState":
            send(cb, jsonStr(["ip": pinIp, "port": pinPort, "ms": pinMs, "guard": guardEnabled]))
        case "guardSet":
            let on = body["on"] as? Bool ?? false
            setGuard(on)
            send(cb, jsonStr(["ok": true, "on": guardEnabled]))
        case "prioSet":
            let on = body["on"] as? Bool ?? false
            setPrio(on)
            send(cb, jsonStr(["ok": true, "on": prioEnabled]))
        case "gamePid":
            send(cb, jsonStr(["pid": findGamePid()]))
        case "trace":
            let h = body["host"] as? String ?? ""
            if h.isEmpty { send(cb, jsonStr(["ok": false, "msg": "没有目标 IP"])) }
            else { adminShell("/usr/sbin/traceroute -n -q 1 -w 1 -m 18 \(h) 2>&1") { ok, out in self.send(cb, jsonStr(["ok": ok, "text": out])) } }
        case "mtuProbe":
            let h = body["host"] as? String ?? ""
            if h.isEmpty { send(cb, jsonStr(["ok": false, "msg": "没有目标 IP"])) }
            else {
                DispatchQueue.global().async {
                    let r = mtuProbe(host: h)
                    DispatchQueue.main.async { self.send(cb, jsonStr(r)) }
                }
            }
        default:
            break
        }
    }

    // ---------- 自动刷线 ----------
    func emitRelay(_ d: [String: Any]) {
        let js = "window.__event && window.__event('relay', \(jsonStr(d)))"
        DispatchQueue.main.async {
            self.web.evaluateJavaScript(js, completionHandler: nil)
        }
    }

    func beginRelay(blockSec: Int, gapSec: Int, rounds: Int, autoWindow: Int, autoMargin: Double, autoPin: Bool, manualHost: String, manualPort: Int) {
        if relayRunning { emitRelay(["type": "log", "msg": "已经在刷线中"]); return }
        let mh = manualHost.trimmingCharacters(in: .whitespaces)
        if mh.isEmpty && findGameEndpoint() == nil {
            emitRelay(["type": "log", "msg": "没找到游戏线路连接：请先进入游戏到角色界面（游戏需在运行），或在下面手填游戏服务器 IP:端口"])
            emitRelay(["type": "done"])
            return
        }
        ensureRelayFiles()
        emitRelay(["type": "phase", "phase": "starting", "round": 0])
        let cmd = "nohup /bin/bash '\(kRelayHelperPath)' >/dev/null 2>&1 & echo started"
        adminShell(cmd) { ok, _ in
            if !ok {
                self.emitRelay(["type": "log", "msg": "未获得管理员授权：需要输入一次开机密码来创建临时拦截规则"])
                self.emitRelay(["type": "done"])
                return
            }
            self.relayStop = false
            self.relayRunning = true
            let th = Thread { self.relayLoop(blockSec: blockSec, gapSec: gapSec, rounds: rounds, autoWindow: autoWindow, autoMargin: autoMargin, autoPin: autoPin, manualHost: mh, manualPort: manualPort) }
            th.start()
            self.relayThread = th
        }
    }

    func relayLoop(blockSec: Int, gapSec: Int, rounds: Int, autoWindow: Int, autoMargin: Double, autoPin: Bool, manualHost: String, manualPort: Int) {
        var n = 0
        var hist: [Double] = []
        while !relayStop {
            if rounds > 0 && n >= rounds { break }
            n += 1
            writeRelayCmd("keepalive")
            var ep: (ip: String, port: Int)? = nil
            if !manualHost.isEmpty { ep = (manualHost, manualPort > 0 ? manualPort : 21308) } else { ep = findGameEndpoint() }
            guard let first = ep else {
                emitRelay(["type": "log", "msg": "第 \(n) 轮：找不到游戏线路连接，停止"])
                break
            }
            emitRelay(["type": "phase", "phase": "measuring", "round": n, "ip": first.ip, "port": first.port])
            let before = tcpingAvg(host: first.ip, port: first.port, count: 4)
            emitRelay(["type": "measure", "round": n, "ip": first.ip, "port": first.port, "ms": before])
            writeRelayCmd("block \(first.ip)")
            emitRelay(["type": "phase", "phase": "blocking", "round": n, "ip": first.ip, "sec": blockSec])
            for _ in 0..<(blockSec * 10) { if relayStop { break }; usleep(100_000) }
            writeRelayCmd("unblock")
            if relayStop { break }
            emitRelay(["type": "phase", "phase": "wait", "round": n, "sec": gapSec])
            for _ in 0..<(gapSec * 10) { if relayStop { break }; usleep(100_000) }
            if relayStop { break }
            var ep2: (ip: String, port: Int)? = nil
            if !manualHost.isEmpty { ep2 = (manualHost, manualPort > 0 ? manualPort : 21308) } else { ep2 = findGameEndpoint() }
            let nip = ep2?.ip ?? first.ip
            let nport = ep2?.port ?? first.port
            let after = tcpingAvg(host: nip, port: nport, count: 4)
            let changed = (ep2 != nil && ep2!.ip != first.ip)
            var best = -1.0
            var minPrev = -1.0
            if !hist.isEmpty {
                let w = autoWindow > 0 ? autoWindow : hist.count
                let slice = hist.suffix(w)
                if !slice.isEmpty { minPrev = slice.min() ?? -1 }
            }
            if after > 0 {
                hist.append(after)
                if hist.count > 1 { best = hist.min() ?? -1 }
            }
            emitRelay(["type": "result", "round": n, "ip": nip, "port": nport, "after": after, "best": best, "changed": changed, "minPrev": minPrev])
            if autoWindow > 0 && after > 0 && minPrev > 0 && after <= minPrev - autoMargin {
                emitRelay(["type": "log", "msg": "达到前 \(autoWindow) 轮最低：\(after) ms（前 \(autoWindow) 轮最低 \(minPrev) ms，达标幅度 \(autoMargin) ms）→ 自动停止"])
                if autoPin {
                    self.pinIp = nip; self.pinPort = nport; self.pinMs = after
                    UserDefaults.standard.set(nip, forKey: "yy_pin_ip")
                    UserDefaults.standard.set(nport, forKey: "yy_pin_port")
                    UserDefaults.standard.set(after, forKey: "yy_pin_ms")
                    emitRelay(["type": "pin", "ip": nip, "port": nport, "ms": after])
                }
                break
            }
        }
        writeRelayCmd("stop")
        relayRunning = false
        emitRelay(["type": "done"])
    }

    // ---------- 固定节点守护 / 游戏优先级守护 ----------
    func setGuard(_ on: Bool) {
        if on {
            if pinIp.isEmpty { emitRelay(["type": "log", "msg": "还没锁定线路：请先点「锁定当前线路」"]); return }
            ensureRelayFiles()
            emitRelay(["type": "log", "msg": "正在启动固定节点守护（需要一次开机密码）…"])
            let cmd = "nohup /bin/bash '\(kRelayHelperPath)' >/dev/null 2>&1 & echo started"
            adminShell(cmd) { ok, _ in
                if !ok {
                    self.emitRelay(["type": "log", "msg": "未获得管理员授权，固定节点守护未开启"])
                    self.guardEnabled = false
                    self.emitRelay(["type": "guard", "on": false])
                    return
                }
                self.guardEnabled = true
                self.guardLastAction = Date.distantPast
                self.guardTimer?.invalidate()
                self.guardTimer = Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { [weak self] _ in self?.guardTick() }
                self.emitRelay(["type": "log", "msg": "固定节点守护已开启：每 5 秒检查一次线路，不是固定节点就拦截 4 秒让它切回（冷却 60 秒；对局中也会切，打对局请先关掉）"])
                self.emitRelay(["type": "guard", "on": true])
            }
        } else {
            guardEnabled = false
            guardTimer?.invalidate()
            guardTimer = nil
            emitRelay(["type": "log", "msg": "固定节点守护已关闭"])
            emitRelay(["type": "guard", "on": false])
            if !prioEnabled && !relayRunning { writeRelayCmd("stop") }
        }
    }

    func guardTick() {
        if !guardEnabled || pinIp.isEmpty || relayRunning { return }
        writeRelayCmd("keepalive")
        guard let ep = findGameEndpoint() else { return }
        if ep.ip == pinIp { return }
        let now = Date()
        if now.timeIntervalSince(guardLastAction) < 60 { return }
        guardLastAction = now
        emitRelay(["type": "log", "msg": "固定节点守护：发现线路变成 \(ep.ip):\(ep.port)（固定的是 \(pinIp):\(pinPort)），拦截 4 秒让它切回…"])
        writeRelayCmd("block \(ep.ip)")
        DispatchQueue.global().asyncAfter(deadline: .now() + 4) { writeRelayCmd("unblock") }
    }

    func setPrio(_ on: Bool) {
        if on {
            ensureRelayFiles()
            emitRelay(["type": "log", "msg": "正在启动游戏优先级守护（需要一次开机密码）…"])
            let cmd = "nohup /bin/bash '\(kRelayHelperPath)' >/dev/null 2>&1 & echo started"
            adminShell(cmd) { ok, _ in
                if !ok {
                    self.emitRelay(["type": "log", "msg": "未获得管理员授权，优先级守护未开启"])
                    self.prioEnabled = false
                    return
                }
                self.prioEnabled = true
                self.lastNice = ""
                self.prioTimer?.invalidate()
                self.prioTimer = Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { [weak self] _ in self?.prioTick() }
                self.prioTick()
                self.emitRelay(["type": "log", "msg": "游戏优先级守护已开启：游戏运行时自动把 yysls 进程 nice 调到 -10"])
            }
        } else {
            prioEnabled = false
            prioTimer?.invalidate()
            prioTimer = nil
            let pid = findGamePid()
            if !pid.isEmpty { writeRelayCmd("nice0 \(pid)") }
            emitRelay(["type": "log", "msg": "游戏优先级守护已关闭，游戏进程优先级已恢复"])
            if !guardEnabled && !relayRunning { writeRelayCmd("stop") }
        }
    }

    func prioTick() {
        if !prioEnabled || relayRunning { return }
        writeRelayCmd("keepalive")
        let pid = findGamePid()
        if pid.isEmpty { return }
        let cmd = "nice \(pid)"
        if cmd == lastNice { return }
        lastNice = cmd
        writeRelayCmd(cmd)
        emitRelay(["type": "log", "msg": "已把游戏进程（PID \(pid)）优先级调到 -10"])
    }

    func send(_ cb: String, _ json: String) {
        let js = "window.__native && window.__native('\(cb)', \(json))"
        DispatchQueue.main.async {
            self.web.evaluateJavaScript(js, completionHandler: nil)
        }
    }

    func adminShell(_ cmd: String, _ done: @escaping (Bool, String) -> Void) {
        DispatchQueue.global().async {
            let esc = cmd.replacingOccurrences(of: "\\", with: "\\\\").replacingOccurrences(of: "\"", with: "\\\"")
            let p = Process()
            p.launchPath = "/usr/bin/osascript"
            p.arguments = ["-e", "do shell script \"\(esc)\" with administrator privileges"]
            let pipe = Pipe()
            p.standardOutput = pipe
            p.standardError = pipe
            do { try p.run() } catch {
                DispatchQueue.main.async { done(false, "启动失败") }
                return
            }
            p.waitUntilExit()
            let out = String(data: pipe.fileHandleForReading.readDataToEndOfFile(), encoding: .utf8) ?? ""
            DispatchQueue.main.async { done(p.terminationStatus == 0, out.trimmingCharacters(in: .whitespacesAndNewlines)) }
        }
    }

    func openSettings(_ which: String) {
        var arg = "x-apple.systempreferences:com.apple.systempreferences"
        if which == "wifi" { arg = "x-apple.systempreferences:com.apple.wifi-settings-extension" }
        else if which == "display" { arg = "x-apple.systempreferences:com.apple.Displays-Settings.extension" }
        else if which == "battery" { arg = "x-apple.systempreferences:com.apple.Battery-Settings.extension" }
        else if which == "network" { arg = "x-apple.systempreferences:com.apple.Network-Settings.extension" }
        _ = sh("/usr/bin/open '\(arg)' 2>/dev/null || /usr/bin/open -b com.apple.systempreferences")
    }

    func saveReport(_ text: String, _ cb: String) {
        let f = DateFormatter()
        f.dateFormat = "yyyyMMdd_HHmmss"
        let name = "燕云诊断报告_\(f.string(from: Date())).txt"
        let dir = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
        let path = (dir?.appendingPathComponent(name).path) ?? ("/tmp/" + name)
        do {
            try text.write(toFile: path, atomically: true, encoding: .utf8)
            _ = sh("/usr/bin/open -R '\(path)'")
            send(cb, jsonStr(["ok": true, "path": path]))
        } catch {
            send(cb, jsonStr(["ok": false, "msg": "写入失败"]))
        }
    }

    // ---------- 悬浮延迟窗 ----------
    func startOverlay() {
        stopOverlay()
        let label = NSTextField(labelWithString: "延迟 --")
        label.textColor = NSColor(calibratedRed: 0.43, green: 0.91, blue: 0.71, alpha: 1)
        label.font = NSFont.systemFont(ofSize: 14, weight: .medium)
        label.backgroundColor = .clear
        label.isBezeled = false
        label.drawsBackground = false
        label.isEditable = false
        label.sizeToFit()
        let padX: CGFloat = 14, padY: CGFloat = 8
        let w = label.frame.width + padX * 2
        let h = label.frame.height + padY * 2
        let panel = OverlayPanel(contentRect: NSRect(x: 0, y: 0, width: w, height: h), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = true
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary]
        panel.ignoresMouseEvents = false
        let v = OverlayView(frame: NSRect(x: 0, y: 0, width: w, height: h))
        v.panel = panel
        label.frame.origin = NSPoint(x: padX, y: padY)
        v.addSubview(label)
        panel.contentView = v
        if let scr = NSScreen.main {
            let fr = scr.visibleFrame
            panel.setFrameOrigin(NSPoint(x: fr.maxX - w - 16, y: fr.maxY - h - 16))
        }
        panel.orderFrontRegardless()
        overlay = panel
        overlayLabel = label
        NotificationCenter.default.addObserver(self, selector: #selector(onOverlayTap), name: Notification.Name("YYOverlayTap"), object: nil)
        updateOverlayText()
        overlayTimer = Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { [weak self] _ in
            self?.updateOverlayText()
        }
    }

    func updateOverlayText() {
        let host = overlayHost
        let port = overlayPort
        DispatchQueue.global().async {
            let r = tcping(host: host, port: port, count: 3, timeoutMs: 900)
            let ok = r["ok"] as? Bool ?? false
            let avg = r["avg"] as? Double ?? 0
            DispatchQueue.main.async {
                guard let label = self.overlayLabel else { return }
                if ok {
                    label.stringValue = "延迟 \(Int(avg.rounded())) ms"
                    let col: NSColor = avg > 80 ? NSColor(calibratedRed: 1.0, green: 0.72, blue: 0.47, alpha: 1) : NSColor(calibratedRed: 0.43, green: 0.91, blue: 0.71, alpha: 1)
                    label.textColor = col
                } else {
                    label.stringValue = "延迟 超时"
                    label.textColor = NSColor(calibratedRed: 1.0, green: 0.55, blue: 0.55, alpha: 1)
                }
                label.sizeToFit()
                if let panel = self.overlay {
                    let w = label.frame.width + 28
                    let h = label.frame.height + 16
                    var fr = panel.frame
                    let topRight = NSPoint(x: fr.maxX, y: fr.maxY)
                    fr.size = NSSize(width: w, height: h)
                    fr.origin = NSPoint(x: topRight.x - w, y: topRight.y - h)
                    panel.setFrame(fr, display: true)
                    label.frame.origin = NSPoint(x: 14, y: 8)
                }
            }
        }
    }

    @objc func onOverlayTap() {
        stopOverlay()
    }

    func stopOverlay() {
        overlayTimer?.invalidate()
        overlayTimer = nil
        NotificationCenter.default.removeObserver(self, name: Notification.Name("YYOverlayTap"), object: nil)
        overlay?.orderOut(nil)
        overlay = nil
        overlayLabel = nil
    }
}

let app = NSApplication.shared
let delegate = AppDelegate()
app.delegate = delegate
app.run()
