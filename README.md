# CS2M / Cities: Skylines II Multiplayer 1.7.0

CS2M lets players build and manage one city together. The host shares a city snapshot, then coordinates construction, zoning, budgets, policies, simulation speed and pause.

[Подключение, синхронизация строительства и восстановление на русском](docs/construction-sync.ru.md)

[Проверка 186 обращений из трекера CSM на CS2M](docs/csm-issues.ru.md)

[Поддерживаемые моды, операции и ограничения для плейсета 12425800](docs/mod-compatibility.ru.md)

[Проверка 50 пакетов на двух профилях](docs/playset-12425800-check.ru.md)

[Пример подключения свойств ECS через CS2M.API](examples/EcsIntegration/README.md)

## Install on Windows

**Use the same CS2M 1.7.0 build on the host and every client.** Game versions, required DLCs and required mods must also match.

Before sharing the city, the host checks the client's active mods. Missing requirements block the join and appear in the join menu. Use the same gameplay mods and content on all PCs. I18n Everywhere is optional. CS2M integrations must match in both directions. Extra client mods can pass the check, but different placement rules may cause the host to reject a build.

CS2M checks code mod versions and module IDs, plus the name, size and ZIP directory hash of each required `.cok` pack. To verify every entry in playset 12425800 offline, run [Check-Playset.ps1](scripts/Check-Playset.ps1) with `-VerifyContent`.

1. Save the host's city to a separate slot and close the game. If upgrading manually, move the old `CS2M` folder outside `Mods`.
2. Extract the entire `CS2M` folder from `CS2M-1.7.0-win-x64.zip` into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`. Check that `CS2M.dll` and `CS2M.Updater.exe` are directly inside `Mods\CS2M`.
3. Wait for the host's city to finish loading. Open **Multiplayer** from the pause menu, set a name, port (default `4230`) and optional password, then click **Start server**.
4. Clients open **Multiplayer** from the main menu, choose distinct names and enter the host's IP and port in separate fields.

**Updates on Windows.** The Multiplayer menu checks the latest stable GitHub release from `Drist-Inc/cities-skylines-2-multiplayer`. Select **Download and update after exit**, wait for the package to be verified and close the game normally. Start it again once installation finishes. Builders can override `CS2M_UPDATE_REPOSITORY` with another trusted `owner/repository` or set it to `off` for manual installation.

## Connecting

Allow **UDP and TCP on the same port number** in the host firewall. UDP is required for joining and gameplay. TCP is optional and carries the city snapshot. Players enter just one port.

| Network | Address for clients |
| --- | --- |
| LAN | Host's local IP |
| Radmin VPN or Hamachi | Host's virtual IP in the same VPN network |
| Public IP | Host's public IP. If a router handles NAT, forward `4230/UDP` and `4230/TCP` (or your chosen port) to the host PC. With carrier-grade NAT, use a VPN. |

### Saved servers

In the join menu, enter the IP, port, player name and optional password. Click **Save server** to store the entry. Joining alone does not save it. Under **Saved servers**, click **Connect** to use an entry or **Forget** to delete it. Saving the same IP and port again replaces the existing entry.

The list holds up to 32 entries. Windows DPAPI encrypts the full list for the current Windows user in `ModsData\CS2M\servers.dat`. If Windows data protection is unavailable, enter the connection details manually.

### Edits made with other mods

The host orders edits from supported tools in the construction journal. A command describes the operation, the selected network IDs and their previous state. The display name does not select a handler. The author also receives the host's decision. A changed target can cause the host to reject the whole gesture.

| Tool interface | Operations implemented in 1.7.0 |
| --- | --- |
| Move It 0.5.16 | Final poses of registered objects, nodes, road curves and surfaces, including undo and redo. Up to 512 targets including connected segments. |
| Tree Controller 1.7.6 | Species, age and decoration of up to 128 existing trees per edit. No whole-map edits or conversions between trees and bushes. |
| Anarchy 1.8.1 | Prevent override and transform locks on selected objects, including brush operations. |

The [mod compatibility list in Russian](docs/mod-compatibility.ru.md) covers all 10 integrations, including Traffic, Road Builder and Traffic Marking Painter. It also lists standard tools, local features, simulation mods and content packs. Test each action on both peers before using it on an important city.

### Map transfer

1. The host can send an optional city key before the block manifest. Normal saves and city renames preserve this key. The client looks for matching 32 KiB blocks in memory and on disk, including data shifted across old block boundaries. It checks each block's length and SHA-256 against the current manifest.
2. For non-loopback connections, the host stores the last eligible snapshot of up to 96 MiB on disk for each city and player name. If both peers have the same base snapshot and support frame patches, the host can send changes to compressed frames over TCP, even after a restart. The client rebuilds and verifies the blocks locally.
3. The client splits the missing blocks across up to eight TCP connections. If a transfer stops after some blocks arrive, the client can make two more attempts. Each retry requests only unverified blocks. If TCP is unavailable, stalls without progress or fails a checksum, the host sends the remaining blocks over UDP. The mod adjusts the number of reliable channels to the connection, up to 24 on high-latency routes.
4. The host allows 180 seconds for snapshot preparation, 120 seconds without transfer progress and 180 seconds for the client to open the city once the outgoing queue drains.

Disk caches under `ModsData\CS2M\world-cache-v2` do not expire. The `client` and `host` folders each have a 512 MiB budget and a 64-file limit. CS2M evicts the least recently used files first. The client stores up to 256 MiB per city. When a city cache is empty, the client imports verified matches from `ModsData\CS2M\world-download-v1.bin`. It keeps that file for hosts that omit the city key.

The progress panel tracks time spent waiting for the host, reading the cache, receiving data, opening the map and starting the simulation. It shows the transfer method, reused bytes, network payload and remaining map data. Speed measures payload received per second. The time estimate uses the rate at which the client verifies map data. If no cached data matches, the client downloads the full snapshot.

## Playing together

Returning to the main menu ends the session. Clients can connect again without restarting the game. A host returning to the main menu stops the server.

- Close the build tool and **Alt + left-click** the map to place a pin for 3 seconds. In **Multiplayer → Markers**, adjust the colors and sizes of your own and other players' pins, off-screen arrows and sound for both local and remote pins.
- Each remote cursor and its label appear as one on-screen element. Under **Multiplayer → Cursors**, enter up to 24 characters in **Your label** or leave it blank to use your player name. Click a teammate's name in chat or **Go to cursor** in the **Co-op** panel to move the camera.
- Colored previews show up to 14 road segments, utilities and rotated lots. Other supported construction and demolition previews use up to 144 shapes. Large selections are simplified. Modded tools may omit these previews.
- Click the signal bars beside chat and resync to see ping, pending edits, pause reason and the last 100 construction events. Jump to a known edit location or a detected mismatch. While open, the panel shows the host's population, treasury, transport lines, service buildings, electricity, water, sewage and garbage production. Utility bars show demand relative to available capacity. Delayed or duplicate replies expire after four seconds.
- Remote actions can wait up to three frames for the previous tool to clear and up to three for a new preview to appear. Each phase runs once. An explicit error from the game still rejects the action.

### Save your own copy as a client

Open **Co-op → City totals from host** and click **Save local copy**. This creates a separate save of the city as it currently appears on your computer. Find `CS2M-<date>-<time>-<suffix>` in **Load Game**. The file stays in your local profile. It does not change the host's city or upload anything to the cloud.

If the simulation is busy or edits are awaiting confirmation, wait for the queue to clear and synchronization to finish, then try again.

## Synchronization and recovery

- The host orders placement, network and area edits, route changes, upgrades and removal. Clients apply these edits after confirmation. A changed target may require a new click.
- If an edit is missing, the client first requests the gap in the host's history. The host keeps up to 512 edits or 16 MiB.
- While a client loads the map, the host queues subsequent changes for that client. The first 16 MiB or 8,192 packets stay in memory, whichever limit is reached first. Further packets go into a temporary file of up to 128 MiB. If the file fills up or storage fails, the host prepares a fresh snapshot. Clients apply queued edits in batches before they can build or demolish.
- After two consecutive mismatches at the same revision, the client compares groups of 128 network IDs with the host. It checks road shape and endpoints, looks for local objects missing an ID and repairs unambiguous matches. It may retry a skipped road, object or area creation once if that action accounts for all missing IDs at the latest revision. This retry excludes demolition and upgrades.
- A persistent discrepancy can trigger a warning. Background checks continue while you play. **A mismatch alone does not trigger a full city reload.**
- After a temporary connection loss, the client retries after 2, 5, 10 and 20 seconds. Rejoining the same running host session under the same player name lets you return to your previous camera view and review unconfirmed edits. The client asks the host about pending requests. Only missing or rejected edits can be retried manually, after the target is checked again. An unknown outcome never triggers an automatic demolition.
- After a game crash, restart and reconnect manually. The previous camera view and pending requests are kept in memory and are lost on exit.
- Chat keeps the latest 200 messages in memory. Scrolling up pauses automatic scrolling. An automatic reconnect to the same city session preserves the conversation and draft.
- Click **Resync** below chat or type `/resync` or `/sync` to request missing edits and compare the city with the host in the background. A successful check keeps the city open. If the history has expired or recovery times out, a notification precedes a full reload from the host. Check the progress panel for queued edits and a three-second summary after loading.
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

Before tagging a release, run `node scripts/check-release-version.cjs X.Y.Z --set` and commit the version changes with the code. Run the same command without `--set` to verify the source versions against the intended tag.

### Windows PowerShell

```powershell
.\scripts\package-release.ps1 -Configuration Release -Version 1.7.0
```

### Linux or macOS

```bash
./scripts/package-release.sh 1.7.0
```

## License

See [LICENSE](LICENSE) for the MIT license.
