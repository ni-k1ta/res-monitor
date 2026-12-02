# ResMonitor

[![Release](https://img.shields.io/github/v/release/ni-k1ta/res-monitor)](https://github.com/ni-k1ta/res-monitor/releases/latest)
![Windows 11](https://img.shields.io/badge/Windows-11-0078D4?logo=windows11&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

A floating desktop widget for Windows 11 that monitors system resources, Windows services, processes, network hosts and Hyper-V virtual machines. Everything is defined in a single `config.json` that is reloaded on the fly.

## Features

- **System metrics** — CPU, RAM, disks, network throughput, uptime, with sparklines and `warn` / `crit` thresholds.
- **GPU** — load, VRAM, temperature, fan speed and power for AMD, NVIDIA and Intel, without vendor SDKs (performance counters + D3DKMT).
- **Top processes** — per-process CPU / RAM / GPU usage inside the tiles via a single `NtQuerySystemInformation` call.
- **Network checks** — ICMP, TCP, ARP and HTTP probes with fallback chains.
- **VPN bypass** — probes can be bound to the physical adapter, so hosts are checked outside a VPN/TUN tunnel (Xray, sing-box, WireGuard, ...) with identical results whether the VPN is on or off.
- **Throughput check (`flow`)** — detects connections that are cut after a few dozen kilobytes even though ping and TCP succeed.
- **Hyper-V** — VM state and guest heartbeat via WMI.
- **Services and processes** — state, memory and CPU; start / stop services from the context menu.
- **Native Windows 11 look** — DWM acrylic, system rounded corners and shadow, system accent color.
- **Docking** — snaps to screen edges and auto-hides into a thin rail or collapses into a compact strip.
- **Vertical or horizontal layout** — for the full widget and the compact strip alike; collapsing at an edge picks the edge's orientation.
- Tray icon, autostart, remembered window position, hot-reloaded configuration.

## Requirements

- Windows 11 22H2 or later (for DWM acrylic; other backdrops work on earlier builds)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)

## Installation

Download the archive from the [latest release](https://github.com/ni-k1ta/res-monitor/releases/latest), extract it and run `ResMonitor.exe`. Edit `config.json` next to the executable to configure tiles.

## Building from source

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
dotnet run                                              # run from source
powershell -ExecutionPolicy Bypass -File build.ps1      # single-file build to dist\
```

`build.ps1` produces a framework-dependent single-file executable. If a git-ignored `config.private.json` exists, it is copied to `dist\` instead of the sample `config.json`.

## Usage

| Action | Result |
| --- | --- |
| Drag the header | Move the widget; snaps to screen edges |
| Double-click the header | Hide to tray |
| Right-click the widget | Context menu: reload / open config, compact mode, edge behavior, always on top, autostart, style, background opacity |
| Click a tile with `url` | Open the URL in the default browser |
| Right-click a tile | Copy value, open page, start / stop service |
| Double-click a tile | Copy value to clipboard |
| Header buttons | Edge behavior (▯), vertical / horizontal layout (⟳), compact mode (⤡), always on top (📌), open config (⚙), hide (✕) |

## Configuration

`config.json` is located next to `ResMonitor.exe` and is reloaded automatically on change. Comments (`//`) and trailing commas are allowed. See the bundled [`config.json`](config.json) for a fully commented example.

```jsonc
{
  "refreshMs": 1000,
  "log": { "maxSizeKb": 1024, "maxAgeDays": 14, "checkIntervalMin": 60 },
  "window": {
    "width": 380,
    "columns": 2,
    "alwaysOnTop": true,
    "snapToEdges": true,
    "edgeMode": "hide",           // off | hide | compact
    "accent": "system",           // or "#7DD3FC"
    "backdrop": "acrylic",        // acrylic | clear | solid | mica | blur
    "backgroundOpacity": 0.35
  },
  "groups": [
    {
      "title": "SYSTEM",
      "tiles": [
        { "type": "cpu", "title": "CPU", "warn": 75, "crit": 90 },
        { "type": "gpu", "title": "GPU", "target": "nvidia" },
        { "type": "disk", "title": "C:", "target": "C:" }
      ]
    }
  ]
}
```

### Window options

| Field | Description |
| --- | --- |
| `refreshMs` | Global refresh interval, `250..60000` ms |
| `width` / `columns` / `opacity` | Widget width (`260..900`), tiles per row (`1..4`), content opacity (`0.4..1`) |
| `alwaysOnTop`, `snapToEdges` | Window behavior |
| `edgeMode` | Behavior when docked: `off`, `hide` (rail), `compact` (strip). Defaults to `autoHide` |
| `autoHideDelayMs`, `compactExpandDelayMs` | Hide / expand delays |
| `orientation` | `vertical` or `horizontal` layout of the widget and the compact strip (older name: `compactOrientation`). Horizontal is the vertical layout transposed: groups side by side, `columns` becomes rows. When the widget collapses at an edge it takes the edge's orientation (left/right: vertical, top/bottom: horizontal) and expands in it; docking an expanded widget keeps its layout until it collapses. The rotate button is hidden while the widget is docked |
| `accent` | `system` or a hex color |
| `backdrop`, `backgroundOpacity` | Background style and opacity |

### Tile types

| `type` | Shows | `warn`/`crit` unit | `target` |
| --- | --- | --- | --- |
| `cpu` | CPU load + top processes | % | — |
| `ram` | Memory usage + top processes | % | — |
| `gpu` | GPU load, VRAM, temperature + top processes | % | GPU name fragment or index |
| `vram` | Video memory usage | % | as `gpu` |
| `gputemp` | GPU temperature, fan, power | °C | as `gpu` |
| `disk` | Disk usage | % used | `C:` |
| `network` | Download speed | — | — |
| `service` | Windows service state | — | service name |
| `process` | Process memory and CPU | MB | process name |
| `ping` | Latency | ms | IP / host |
| `tcp` | TCP connect time | ms | `host:port` |
| `host` | Online / offline + latency | ms | IP |
| `vm` | Hyper-V VM state and heartbeat | — | VM name |
| `http` | Status code and response time | ms | URL |
| `uptime` | System uptime | — | — |

### Common tile fields

| Field | Description |
| --- | --- |
| `title` | Tile label |
| `warn` / `crit` | Warning / critical thresholds |
| `intervalMs` | Per-tile refresh interval |
| `timeoutMs` | Network check timeout |
| `expect` | Expected service state (default `Running`) |
| `via` | Network path for `ping` / `tcp` / `host`: `system` (default), `physical` (bypass VPN) or an adapter name |
| `probe` | Probe chain, first success wins: e.g. `"icmp, tcp:22, arp"`; optional `flow:<port>` |
| `flowSni`, `flowPath`, `flowBytes`, `flowStallMs`, `flowIntervalMs` | `flow` check settings |
| `top` | Number of top processes in `cpu` / `ram` / `gpu` tiles, `0..5` (default `3`) |
| `url` | Page opened on click (`http`/`https` only) |
| `color` | Sparkline color |
| `icon`, `compact` | Compact-mode icon (Segoe Fluent Icons code or short text); `false` hides the tile in compact mode |

### Monitoring hosts outside a VPN

With `"via": "physical"`, probes are bound to the physical adapter's address (and `IP_UNICAST_IF` for TCP), so traffic bypasses the VPN/TUN routing table. The adapter is chosen automatically (matching subnet, otherwise the default Ethernet/Wi-Fi adapter) or can be set explicitly.

```jsonc
{ "type": "ping", "title": "VPN", "target": "203.0.113.10", "via": "physical",
  "probe": "icmp, tcp:443", "warn": 120, "crit": 250, "intervalMs": 2000 }

{ "type": "host", "title": "HOME", "target": "192.168.1.10", "via": "physical",
  "probe": "tcp:22, icmp, arp", "intervalMs": 3000 }
```

Notes:

- Use IP addresses, not hostnames — with fake-ip DNS, names resolve to `198.18.x.x`.
- A TCP probe through a TUN interface without `via` always succeeds instantly, as the TUN stack accepts the connection itself.
- Bypass does not work if the VPN client enforces a firewall-level kill switch.

### Throughput check (`flow`)

Some VPN blocking schemes allow the handshake and ping but cut the stream after ~16–70 KB. The `flow` probe opens a TLS connection to `target:port` with SNI `flowSni` (no certificate validation, no credentials sent), requests `flowPath` and reads until `flowBytes` bytes arrive. Against a Reality server this is proxied to the real donor site, so nothing needs to be configured server-side.

```jsonc
{ "type": "ping", "title": "VPN", "target": "203.0.113.10", "via": "physical",
  "probe": "icmp, tcp:443, flow:443", "flowSni": "www.example.com", "flowPath": "/big-page" }
```

| Field | Default | Description |
| --- | --- | --- |
| `flowSni` | — (required) | Donor domain from the Reality config |
| `flowPath` | `/` | Path on the donor; must return at least `flowBytes` uncompressed |
| `flowBytes` | `150000` | Bytes required for `OK` |
| `flowStallMs` | `4000` | Silence considered a cut |
| `flowIntervalMs` | `30000` | Check interval (min `5000`) |

`flow` runs in the background only while the host is online and does not affect the latency shown. Results: `OK`; `CUT` (tile turns critical, shows where the stream stopped); `SHORT` (the donor response is too small — choose another `flowPath`).

### Hyper-V

`vm` tiles read state from WMI (`root\virtualization\v2`), independent of networking. The user must be a member of the local **Hyper-V Administrators** group (sign out and back in after adding):

```powershell
Add-LocalGroupMember -SID "S-1-5-32-578" -Member $env:USERNAME
```

## Files

| Path | Purpose |
| --- | --- |
| `config.json` (next to the exe) | Tiles and window settings |
| `%APPDATA%\ResMonitor\state.json` | Window position, docking side, toggles |
| `%APPDATA%\ResMonitor\log.txt` | Errors and diagnostics (size / age limited by the `log` section) |

Autostart is registered under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

## License

[MIT](LICENSE)
