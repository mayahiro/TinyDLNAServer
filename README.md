# TinyDLNAServer

[日本語](README_ja.md)

TinyDLNAServer is a lightweight, portable DLNA/UPnP video server for Windows x64. Place a single executable in any folder, list your video folders in a text file, and stream original video files directly to TVs and UPnP players on your trusted home LAN.

## Highlights

- **Single portable executable**: No installer and no separate .NET runtime installation required. Configuration and logs live next to `TinyDLNAServer.exe`.
- **Quiet and lightweight**: Runs in the Windows notification area (system tray) with no main window and minimal CPU and memory overhead.
- **Direct streaming with seeking**: Streams original files over HTTP with byte-range seeking (`206 Partial Content`).
- **Multi-NIC and Hyper-V aware**: In `auto` mode, binds only to connected Windows **Private** IPv4 networks with multicast and a gateway, avoiding Hyper-V internal NAT switches while keeping eligible external virtual switches working.
- **Zero third-party runtime dependencies**: Built solely on .NET 10, ASP.NET Core Kestrel, and Win32 APIs.

## Limitations (by design)

- **Video only, no transcoding**: Your TV or player must natively support the file's container and codecs. Audio-only and image sharing are not included.
- **No extra server features**: No external subtitle serving, thumbnail generation, media database, web UI, UPnP event subscriptions (GENA), or automatic Windows startup registration.
- **No model-specific guarantee**: Built with smart TVs (such as LG webOS) and standard UPnP players in mind, but compatibility with specific TV models or firmware is not guaranteed.

## Quick start

1. **Download and place the executable**
   - Download `TinyDLNAServer.exe` from the GitHub Releases page (optionally verify its SHA-256 hash against `SHA256SUMS.txt`).
   - Put `TinyDLNAServer.exe` in a trusted, writable folder (for example, `C:\Tools\TinyDLNAServer\`) and double-click it.
   - On first launch, TinyDLNAServer creates an empty-share `config.jsonc` and a `logs` folder in the same directory, then adds an icon to the Windows notification area.

2. **Add your video folders**
   - Right-click the tray icon and choose **設定ファイルを開く** (Open config file). If Windows has no app associated with `.jsonc`, TinyDLNAServer opens it in Notepad.
   - Keep the generated `serverUuid` as-is (changing it can cause TVs to show duplicate servers), and add one or more folders to `shares`. You can use `/` instead of `\\` in Windows paths.

   ```jsonc
   {
     "friendlyName": "TinyDLNAServer",
     "serverUuid": "keep-the-generated-uuid-here",
     "shares": [
       // Add the folders you want to share on your LAN
       { "id": "videos", "name": "Videos", "path": "D:/Videos" }
     ],
     "network": {
       "port": 8200,
       "mode": "auto"
     }
   }
   ```

3. **Reload and play on your TV**
   - Save `config.jsonc`, right-click the tray icon, and choose **設定を再読み込み** (Reload config).
   - Check the top status line in the tray menu to confirm the listening IP address, port, and video count.
   - If Windows Defender Firewall prompts you, allow access **only on Private networks**.
   - Open your TV or UPnP player's media server list on the same network and select **TinyDLNAServer**.

## Security notice

- **Anyone on the permitted network can browse and download shared videos.** TinyDLNAServer has no authentication or encryption.
- Share only folders intended for your trusted home LAN, and keep `TinyDLNAServer.exe` in a trusted writable folder.
- Default ports are **UDP 1900** (IPv4 SSDP discovery) and **TCP 8200** (HTTP streaming). Never forward these ports to the internet.
- Only one instance per installation folder is intended.

## Tray menu and status

The tray menu is displayed in Japanese:

| Item | Action |
| --- | --- |
| Status line (top) | Shows current state, listening address, and indexed video count. |
| **メディアを再スキャン** | Rescans the currently loaded share folders. |
| **設定を再読み込み** | Re-reads `config.jsonc` and applies changes. Invalid edits leave the running configuration active. |
| **設定ファイルを開く** | Opens `config.jsonc` with the associated app, falling back to Notepad if `.jsonc` is unassociated. |
| **ログフォルダを開く** | Opens the `logs` folder (creating it if needed). |
| **終了** | Announces departure (`ssdp:byebye`), stops streaming, and exits. |

Common status labels:

- **稼働中**: Serving normally on all selected adapters.
- **一部稼働**: Serving on a subset of adapters after a transient bind failure.
- **自動検出制限あり**: An `explicit` address is on loopback or a non-multicast adapter. HTTP remains available, multicast discovery is skipped on that address, and unicast search is answered when UDP 1900 is available.
- **ネットワーク待機中**: No eligible network adapter is currently available (for example, all active LANs are set to Public).
- **エラー**: Startup or reload failed. Check `logs/tinydlnaserver.log`.

## Troubleshooting

- **The server does not appear on the TV**
  - In `auto` mode, Windows adapters set to **Public** or **Domain** are excluded for safety, and the tray shows **ネットワーク待機中**. Set your home LAN profile to **Private** in Windows Settings, or switch `network.mode` to `"explicit"` and specify your LAN IP or adapter name.
  - Ensure Windows Defender Firewall permits UDP 1900 and TCP 8200 on Private networks, and verify your router/Wi-Fi does not block multicast or enable AP isolation.
  - Open **ログフォルダを開く** and inspect `tinydlnaserver.log` to see every detected adapter and why it was selected or skipped.
- **A video appears in the list but will not play (or has no audio)**
  - Files are streamed without transcoding. Confirm the TV or player natively supports the file's container and video/audio codecs.
- **An external USB drive was reconnected**
  - Share paths missing when config was loaded are skipped. After reconnecting the drive, choose **設定を再読み込み**.
- **Notifications do not appear**
  - Fatal startup errors and duplicate-launch warnings show a dialog. Errors after startup use tray notifications and logs; if Windows suppresses notifications, check the tray status line and `logs/tinydlnaserver.log`.
- **Console diagnostics**
  - Run `TinyDLNAServer.exe --console` from PowerShell or Command Prompt to view live logs in the console. Press `Ctrl+C` to stop.

## Configuration reference (`config.jsonc`)

`config.jsonc` accepts `//` and `/* */` comments and trailing commas. Unknown keys, duplicate keys, and invalid values fail validation without stopping an already-running server.

### Basic settings

| Key | Default | Description |
| --- | --- | --- |
| `friendlyName` | `"TinyDLNAServer"` | Server name shown on TVs and players (1-255 valid XML characters). |
| `serverUuid` | Generated UUID v4 | Stable UPnP device UUID. If omitted, derived deterministically from the host name and executable directory. |
| `shares` | `[]` | Array of `{ "name", "path", "id"? }`. `name` and resolved `path` must be unique. Relative paths resolve from the executable directory. Optional unique `id` defaults to a hash of the normalized path; keep IDs stable so bookmarks stay valid. |

### Network settings (`network`)

| Key | Default | Description |
| --- | --- | --- |
| `network.port` | `8200` | HTTP port (`1`-`65535`). Changing the port restarts the listener and interrupts playback. |
| `network.mode` | `"auto"` | `"auto"` selects active, multicast-capable IPv4 adapters with a gateway whose connected Windows network profiles are all **Private** (including eligible Hyper-V external switches). `"explicit"` selects only `bindAddresses` or `interfaces`. |
| `network.bindAddresses` | `[]` | IPv4 addresses to bind in `"explicit"` mode. **Bypasses Private profile and gateway checks.** Wildcards (`0.0.0.0`), broadcast, multicast, and link-local (`169.254.0.0/16`) addresses are rejected. |
| `network.interfaces` | `[]` | Adapter names to bind in `"explicit"` mode (for example, `["Ethernet", "vEthernet (External)"]`). **Bypasses Private profile and gateway checks.** |
| `network.excludeInterfaces` | `[]` | Adapter names to exclude in `"auto"` mode. |
| `network.allowedCidrs` | `[]` | Extra IPv4 CIDRs allowed in addition to each bound adapter's own subnet (for multi-VLAN homes). `/0` is rejected. |

### Media, limits, and logging

| Key | Default | Description |
| --- | --- | --- |
| `media.watchFileSystem` | `true` | Automatically rescan shares when files change. |
| `media.hideEmptyFolders` | `true` | Hide subfolders that contain no supported videos. |
| `media.followSymlinks` | `false` | Must remain `false`. A share root itself may resolve through a link, while nested reparse points are skipped. Traversal depth is capped at 32 levels. |
| `media.extensions` | `[]` | Empty enables all supported extensions; specify a subset such as `["mp4", "mkv"]` to restrict indexing. |
| `limits.maxConcurrentConnections` | `64` | Maximum concurrent HTTP connections (`1`-`1024`). |
| `limits.maxConcurrentMediaStreams` | `16` | Maximum simultaneous video streams (`1`-`256`). Full pool returns HTTP `503`. |
| `limits.maxConcurrentBrowseRequests` | `8` | Maximum simultaneous SOAP `Browse` requests (`1`-`256`). Overflow or queue timeout returns HTTP `503`. |
| `logging.level` | `"Information"` | `Debug`, `Information`, `Warning`, or `Error`. Logs may include local IP addresses and file paths. |
| `logging.maxFileSizeMb` | `5` | Rotation size threshold in MiB (`1`-`1024`). |
| `logging.maxRetainedFiles` | `3` | Total log files retained including the active file (`1`-`100`). |

## Supported formats and protocol behavior

- **Supported extensions**: `.mp4`, `.m4v`, `.mkv`, `.ts`, `.m2ts`, `.mts`, `.mpg`, `.mpeg`, `.avi`, `.mov`, `.webm`, `.wmv`.
- **UPnP / HTTP**: Implements `MediaServer:1` (`ContentDirectory:1`, `ConnectionManager:1`). Device description, service descriptions, icons, and videos support both `GET` and `HEAD`. Video responses default `transferMode.dlna.org` to `Streaming` and echo a single `Interactive` or `Background` request (all modes share the same limits and priority).
- **Safe reload and network changes**: Removing a share or changing its root immediately interrupts active streams from that share. Network changes briefly disconnect clients while access eligibility is re-evaluated. If a restart fails after changing the access boundary, the server stops safely with the tray remaining available rather than rolling back to wider access.

## For developers

Requires the **.NET 10 SDK**. The application uses only the ASP.NET Core shared framework and has no third-party runtime packages.

### Build, test, and format check

```sh
dotnet build TinyDLNAServer.slnx -c Release
dotnet test TinyDLNAServer.slnx -c Release
dotnet format whitespace TinyDLNAServer.slnx --no-restore --verify-no-changes
```

The test project invokes a standalone test runner through MSBuild; check the printed pass count and exit code. On macOS and Linux, the app runs in console mode and requires `network.mode: "explicit"` for networking.

### Publish Windows x64 binaries

- **Native AOT single executable (run on Windows with C++ Desktop Build Tools and Windows SDK)**:

  ```sh
  dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size -o artifacts/native
  ```

- **Trimmed single-file cross-build from macOS (for local testing)**:

  ```sh
  dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/win-x64
  ```

### CI and releases

- [.github/workflows/verify.yml](.github/workflows/verify.yml) builds, tests, and checks formatting across macOS, Linux, and Windows on branch pushes and pull requests, and runs the Windows Native AOT smoke test ([tests/WindowsSmoke.ps1](tests/WindowsSmoke.ps1)).
- Pushing a semantic version tag matching `v*` (for example `v1.0.0` or `v0.1.0-rc.1`) triggers [.github/workflows/release.yml](.github/workflows/release.yml), which verifies the build/tests/format, publishes the Windows x64 Native AOT `TinyDLNAServer.exe` with embedded version metadata, runs `WindowsSmoke.ps1`, generates `SHA256SUMS.txt`, and creates a **Draft GitHub Release** with both files attached.

### Device and performance verification

When testing on Windows and a real TV, verify discovery on the intended adapter, folder browsing, playback, seeking, a long pause and resume, disappearance after exit, and tray icon recovery after restarting Explorer. With `logging.level` set to `"Debug"`, the log records startup timestamps, per-scan memory samples, and allocation/handle counters every 100 media requests.

## License

[MIT](LICENSE)
