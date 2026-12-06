# ResMonitor

![Windows 11](https://img.shields.io/badge/Windows-11-0078D4?logo=windows11&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)
[![Release](https://img.shields.io/github/v/release/ni-k1ta/res-monitor)](https://github.com/ni-k1ta/res-monitor/releases/latest)
[![License: freeware](https://img.shields.io/badge/License-freeware-blue.svg)](LICENSE)

A small floating widget for Windows 11 that keeps an eye on your PC and the things around it: CPU, memory, GPU, disks and network, Windows services and processes, your servers and VPN, and Hyper-V virtual machines. Everything it shows is set in one `config.json`, and changes apply as soon as you save the file.

<p>
  <img src="screenshots/widget-vertical.png" width="300" alt="Widget, vertical layout">
  <img src="screenshots/compact-vertical.png" width="54" alt="Compact strip, vertical">
</p>
<img src="screenshots/widget-horizontal.png" width="740" alt="Widget, horizontal layout">
<img src="screenshots/compact-horizontal.png" width="545" alt="Compact strip at the top edge">

[![Download from GitHub](https://img.shields.io/badge/GitHub-download-2AABEE?style=for-the-badge&logo=github&logoColor=white)](https://github.com/ni-k1ta/res-monitor/releases/latest)

## Features

- **System**: CPU, RAM, disks, network speed and uptime, with charts and warning / critical colors. The busiest processes are listed right in the CPU, RAM and GPU tiles.
- **GPU**: load, video memory and temperature for AMD, NVIDIA and Intel cards, no vendor tools needed.
- **Servers and VPN**: ping, TCP, ARP and HTTP checks. Hosts can be checked past the VPN tunnel, so the result is the same with the VPN on or off. A throughput check notices connections that answer ping but break when real data flows.
- **Hyper-V**: state and heartbeat of your virtual machines.
- **Services and processes**: state, memory and CPU; start or stop a service from the tile's menu.
- **Windows 11 look**: acrylic background, system accent color, rounded corners.
- **Screen edges**: drag the widget to an edge and it can hide into a thin rail or shrink to a strip of values, and comes back when you point at it.
- **Vertical or horizontal**: one button turns the widget and the strip; at an edge they follow its direction.
- Tray icon, start with Windows, remembers its place.

## Installation

1. Install the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) if you don't have it.
2. Download `ResMonitor-v#.#.#-win-x64.zip` from the [latest release](https://github.com/ni-k1ta/res-monitor/releases/latest), extract it anywhere and run `ResMonitor.exe`.

Requires Windows 11. A newer version is installed the same way: replace `ResMonitor.exe` and keep your `config.json`.

## Using it

| Action | Result |
| --- | --- |
| Drag the header | Move the widget; it snaps to screen edges |
| Header buttons | Behavior at edges, vertical / horizontal, compact strip, always on top, open settings, hide to tray |
| Right-click the widget | Menu: compact mode, layout, edge behavior, autostart, style, background transparency |
| Click a tile with a `url` | Open that page in the browser |
| Right-click a tile | Copy value, open page, start / stop a service |

## Settings

`config.json` lies next to `ResMonitor.exe`. The file from the archive is a working example with a comment on every option; edit it and save, the widget picks up the changes right away.

Tile types: `cpu`, `ram`, `gpu`, `vram`, `gputemp`, `disk`, `network`, `uptime`, `service`, `process`, `ping`, `tcp`, `host`, `http`, `vm`. Each tile takes a `title`, and where it fits a `target` (disk, service, host, URL or VM name), `warn` / `crit` thresholds and its own `intervalMs`.

```jsonc
{ "type": "ping", "title": "VPN",  "target": "203.0.113.10", "via": "physical", "warn": 120, "crit": 250 }
{ "type": "host", "title": "HOME", "target": "192.168.1.10", "via": "physical", "probe": "tcp:22, icmp, arp" }
{ "type": "vm",   "title": "DEV",  "target": "dev-vm" }
```

- `"via": "physical"` checks a host past the VPN. Use IP addresses: with a VPN's fake-ip DNS, host names resolve to placeholder addresses.
- Hyper-V tiles need your account in the local **Hyper-V Administrators** group (sign out and back in after adding it):
  `Add-LocalGroupMember -SID "S-1-5-32-578" -Member $env:USERNAME` in an administrator PowerShell.

## Privacy

ResMonitor has no servers and sends nothing about you anywhere. It only contacts the hosts and pages you list in `config.json`, to check them. Window position and toggles are kept in `%APPDATA%\ResMonitor\state.json`, a small diagnostics log in `%APPDATA%\ResMonitor\log.txt`; delete that folder to remove them.

## Support

ResMonitor is free. If it saved you a few trips to Task Manager, you can support the author: [ni-k1ta.github.io/support](https://ni-k1ta.github.io/support/).

## License

ResMonitor is free to download and use: [ni-k1ta Freeware License](LICENSE). Publishing the app anywhere else, or changed versions of it, needs written permission from the author.

Third-party components are listed in [licenses](licenses/README.md).
