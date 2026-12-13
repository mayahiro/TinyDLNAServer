# TinyDLNAServer

[日本語](README_ja.md)

TinyDLNAServer shares video folders on a trusted LAN. It runs in the Windows notification area and streams the original files over HTTP. A UPnP player can discover the server, browse folders, and seek using byte ranges. The player must support the file's container and codecs.

The distribution target is a portable Windows x64 executable. LG webOS is the primary target for device testing. Compatibility with specific TV models is unverified.

## Set up a share

1. Put `TinyDLNAServer.exe` in a writable folder and start it. The Japanese tray icon menu is available by right-clicking. The first launch creates `config.jsonc` next to the executable with a new UUID and no shares.
2. Choose **設定ファイルを開く** (open configuration) or open the file in a UTF-8 text editor. The menu uses the associated application. If Windows reports no association for `.jsonc`, the server tries Notepad. Keep the generated `serverUuid`. Replace the empty `shares` array with a folder you want every allowed client to be able to read.

   ```json
   [
     { "id": "videos", "name": "Videos", "path": "D:/Videos" }
   ]
   ```

3. Save the file and choose **設定を再読み込み** (reload). Check the tray status for the listening address and video count. On the same network, open the media server list on the TV and select **TinyDLNAServer**.
4. If Windows Firewall prompts you, allow access only on trusted private networks. Discovery uses IPv4 SSDP on UDP 1900 and streaming uses TCP 8200 by default. Check that the network permits multicast between the devices. Do not forward these ports to the internet.

**Anyone within the permitted network can browse and read the shared videos.** There is no authentication or encryption. Only share folders controlled by trusted users. The executable directory must also be trusted and writable. One instance per installation directory is intended.

## Configuration

The generated file accepts comments and trailing commas. Unknown keys and invalid values fail validation. A rejected configuration leaves the running configuration active. Check the tray and logs after reloading.

| Setting | Behavior |
| --- | --- |
| `friendlyName`, `serverUuid` | Display name and device identity. Omission of the UUID derives an identity from the host and installation path. |
| `shares` | Each entry requires a unique `name` and `path`. Relative paths start at the executable directory. Optional unique `id` defaults to a hash of the normalized path. Keep IDs stable and avoid reusing an ID for another library. |
| `network.mode` | `auto` selects active, multicast-capable Private IPv4 interfaces with a gateway, including eligible Hyper-V external switches. Only connected profiles count. All must be Private. A public, domain or unknown profile excludes the adapter. `excludeInterfaces` removes named adapters in auto mode. |
| `network.bindAddresses`, `network.interfaces` | In `explicit` mode either list selects active local IPv4 addresses. **This bypasses the profile and gateway checks.** Wildcards, multicast and link-local addresses are rejected. |
| `network.allowedCidrs` | Adds IPv4 networks to the default same-subnet policy for HTTP and SSDP. Leave empty unless you intend to grant access across subnets. The /0 prefix is rejected. |
| `network.port` | HTTP port from 1 to 65535. Changing the port interrupts playback. |
| `media` | `watchFileSystem` and `hideEmptyFolders` default to true. `followSymlinks` must be false. A share root may resolve through a link. Nested reparse points are skipped. Directory traversal is limited to 32 levels. |
| `media.extensions` | Empty selects all supported extensions. A subset such as `["mp4", "mkv"]` limits discovery. |
| `limits` | `maxConcurrentConnections` defaults to 64 (1-1024), `maxConcurrentMediaStreams` to 16 and `maxConcurrentBrowseRequests` to 8 (each 1-256). A full stream pool or a full or expired Browse queue returns HTTP 503. |
| `logging` | `level` accepts Debug, Information (default), Warning or Error. `maxFileSizeMb` defaults to 5 (1-1024 MiB) and `maxRetainedFiles` to 3 (1-100 including the active log). Logs may contain network addresses and file paths. |

Supported extensions are MP4, M4V, MKV, TS, M2TS, MTS, MPG, MPEG, AVI, MOV, WebM and WMV. There is no transcoding, external subtitle service, or UPnP event subscription (GENA). Clients that require events may need to reopen the server or may be incompatible.

The device description, service descriptions and icons support `GET` and `HEAD`. Video responses use `Streaming` by default and honor a single `Interactive` or `Background` request in `transferMode.dlna.org`. All modes use the same transfer limits and priority.

## Operation and troubleshooting

- **メディアを再スキャン** rescans the current roots. Missing roots are skipped at load time. Reload the configuration after reconnecting a drive.
- **ログフォルダを開く** opens `logs`, creating it if needed. Review `tinydlnaserver.log` for adapter decisions, port conflicts and scan counts. **ネットワーク待機中** means no eligible network was found. A network change interrupts active connections while access is rechecked.
- **自動検出制限あり** means an explicitly selected address is on loopback or an adapter without multicast support. HTTP stays available on that address. The server skips multicast discovery there but answers unicast searches when UDP is available. Other eligible adapters still advertise the server.
- The tray shows a dialog for a fatal startup error or a duplicate launch. After startup, check the tray status and logs if Windows suppresses notifications.
- Removing a share or changing its root interrupts its streams. A failed restart after a change to the access boundary leaves the server stopped. Correct the configuration and reload. The tray remains available.
- **終了** stops the server. For diagnostics, `TinyDLNAServer.exe --console` runs in console mode. Stop with Ctrl+C. No startup registration is installed.

## Build and verify

Use the .NET 10 SDK. The application uses the ASP.NET Core shared framework and has no third-party runtime packages. The SDK may need the platform and trimming packs for publishing.

```sh
dotnet build TinyDLNAServer.slnx -c Release
dotnet test TinyDLNAServer.slnx -c Release
dotnet format whitespace TinyDLNAServer.slnx --no-restore --verify-no-changes
```

The test project runs a standalone suite through MSBuild. Check its printed pass count and exit status. The suite uses temporary files and loopback HTTP. It tries to reserve UDP 1900 on loopback to exercise startup while that port is busy. Development runs on macOS and Linux use the console and require explicit bindings for networking.

For a Windows x64 Native AOT build, use a Windows machine with the C++ desktop build tools and Windows SDK.

```sh
dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 -p:PublishAot=true -p:OptimizationPreference=Size -o artifacts/native
```

To check the Windows single-file package from macOS, use the trimmed build.

```sh
dotnet publish src/TinyDLNAServer.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o artifacts/win-x64
```

For a device check, verify discovery on the intended adapter, browsing, playback, seeking, a long pause and resume, and disappearance after exit. On Windows, also verify the icon returns after Explorer restarts. With Debug logging, record startup timestamps, per-scan memory samples and the allocation and handle counters logged every 100 media requests. Compare independent runs with 1,000, 10,000 and 100,000 videos and repeat seeks using the same 4K source. The peak working set covers the process lifetime.

## License

[MIT](LICENSE)
