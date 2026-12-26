# CS2M / Cities: Skylines II Multiplayer 1.3.1

CS2M lets players build and manage one city together. The host shares a city snapshot, then coordinates construction, zoning, budgets, policies, simulation speed and pause.

[Подключение, синхронизация строительства и восстановление на русском](docs/construction-sync.ru.md)

## Install on Windows

**Use the same CS2M 1.3.1 build on the host and every client.** Game versions, required DLCs and required mods must also match.

Before sharing the city, the host checks the client's list of active code mods. Missing requirements block the join and appear in the join menu. All active host `IMod` entries are required except CS2M itself and recognized client-only mods (currently I18NEverywhere). CS2M API integrations must match in both directions. The check compares identifiers, not installed file versions, settings or asset-only packs. Use the same gameplay mods and content on all PCs.

1. Save the host's city to a separate slot and close the game. If upgrading manually, move the old `CS2M` folder outside `Mods`.
2. Extract the entire `CS2M` folder from `CS2M-1.3.1-win-x64.zip` into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`. Check that `CS2M.dll` and `CS2M.Updater.exe` are directly inside `Mods\CS2M`.
3. The host loads a city, opens **Multiplayer** from the pause menu, sets a name, port (default `4230`) and optional password, then clicks **Start server**.
4. Clients open **Multiplayer** from the main menu, choose distinct names and enter the host's IP and port in separate fields.

**Updates on Windows.** The default build makes no update requests. For builds that support updates, set the build environment variable `CS2M_UPDATE_REPOSITORY` to a trusted GitHub `owner/repository` before building or packaging. The menu checks the latest stable release only. Players confirm installation and exit the game before files are replaced. Builds without a configured repository use manual ZIP installation.

## Connecting

Allow **UDP and TCP on the same port number** in the host firewall. UDP is required for joining and gameplay. The host offers TCP for the map download. If TCP is unavailable or drops, the client requests the remaining blocks over UDP. Players enter just one port.

| Network | Address for clients |
| --- | --- |
| LAN | Host's local IP |
| Radmin VPN or Hamachi | Host's virtual IP in the same VPN network |
| Public IP | Host's public IP. If a router handles NAT, forward `4230/UDP` and `4230/TCP` (or your chosen port) to the host PC. With carrier-grade NAT, use a VPN. |

Both transports share a local cache of 32 KiB blocks. The client matches length and SHA-256 even when a block moves within the next snapshot. A fresh save can still change every block. The cache under `ModsData\CS2M\world-download-v1.bin` contains city data, uses up to 256 MiB and expires after 24 hours.

The host allows 180 seconds to prepare a snapshot and another 180 seconds for the client to open the city after the transfer. During the download, 90 seconds without progress triggers a timeout. A slow download can continue as long as it keeps progressing.

## Playing together

- Close the build tool and **Alt + left-click** the map to place a pin for 3 seconds. Click a teammate's name in chat or **Go to cursor** in the **Co-op** panel to move the camera.
- Colored previews show up to 14 road segments, utilities and rotated lots. Other supported construction and demolition previews use up to 144 shapes. Large selections are simplified. Modded tools may omit these previews.
- Click the signal bars beside chat and resync to see ping, pending edits, pause reason and the last 100 construction events. Jump to a known edit location or a detected mismatch. While open, the panel shows the host's population, treasury, transport lines, service buildings, electricity, water, sewage and garbage production. Utility bars show demand relative to available capacity. Delayed or duplicate replies expire after four seconds.
- Remote actions can wait up to three frames for the previous tool to clear and up to three for a new preview to appear. Each phase runs once. An explicit error from the game still rejects the action.

### Save your own copy as a client

Open **Co-op → City totals from host** and click **Save local copy**. This creates a separate save of the city as it currently appears on your computer. Find `CS2M-<date>-<time>-<suffix>` in **Load Game**. The file stays in your local profile. It does not change the host's city or upload anything to the cloud.

If the simulation is busy or edits are awaiting confirmation, wait for the queue to clear and synchronization to finish, then try again.

## Synchronization and recovery

- Both players use the host's ordered queue for object placement, network construction, upgrades and removal. Clients keep the preview until submission and apply only confirmed edits. A changed target may require a new click. The host keeps up to 512 edits or 16 MiB. A separate 16 MiB queue per loading client holds changes after the snapshot. Overflow disconnects that client.
- If two complete surveys of an idle revision still show a missing object or material geometry drift after local repairs, the client can request a fresh snapshot automatically. This interrupts play while the city reloads. Automatic requests are limited to one per revision and one per two minutes.
- After two consecutive mismatches at matching revisions, clients compare sectors of 128 network IDs with the host. Checks include road shape and endpoints. The mod can repair unambiguous object bindings. It may retry one skipped road or building creation once if that action explains every missing ID at the latest revision. This retry excludes demolition and upgrades.
- After a temporary connection loss, the client retries after 2, 5, 10 and 20 seconds. After a game crash, restart and reconnect manually.
- If an edit is still missing, stop building and check the host's city first. If it is correct, the client can click the circular **Resync** arrow below chat or type `/resync`. **Reloading the host's snapshot can discard unconfirmed local edits.**
- If the host crashes, open **Multiplayer → Host backups** from the main menu. Choose a compatible copy, confirm **Open backup**, save the city under a new name and start the server again. The host keeps up to three local snapshots (256 MiB each) under `ModsData\CS2M\HostRecovery`. Automatic saves typically run every five minutes. Changes since the snapshot may be lost.

**Target history.** To check whether a queued edit still refers to the same object, the host tracks affected IDs separately from the replay journal. This history covers up to 4,112 revisions or 65,536 changes to targets, whichever limit is reached first. If the required history has expired, select the target again.

For diagnostics, choose **Export logs** in the host or join menu on each machine. The ZIP includes `Logs\CS2M-Desync.txt` when available. Review logs for chat messages, player names, IP addresses and local paths before sharing.

## Build from source

Use the [.NET 8 SDK](https://dotnet.microsoft.com/), [Node.js 20+](https://nodejs.org/) and the game's local `Cities2_Data/Managed` reference assemblies. Set the `CSII_MANAGED_PATH` environment variable or create a local `Directory.Build.props.user` in the repository root.

```xml
<Project>
  <PropertyGroup>
    <CSII_MANAGED_PATH>C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed</CSII_MANAGED_PATH>
  </PropertyGroup>
</Project>
```

The packaging scripts build the mod, updater and UI, run the tests and write the Windows ZIP to `dist`. Windows runs the `net8.0` and `net472` suites. Linux and macOS run `net8.0`.

### Windows PowerShell

```powershell
.\scripts\package-release.ps1 -Configuration Release -Version 1.3.1
```

### Linux or macOS

```bash
./scripts/package-release.sh 1.3.1
```

## License

See [LICENSE](LICENSE) for the MIT license.
