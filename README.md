# CS2M / Cities: Skylines II Multiplayer 1.3.6

CS2M lets players build and manage one city together. The host shares a city snapshot, then coordinates construction, zoning, budgets, policies, simulation speed and pause.

[Подключение, синхронизация строительства и восстановление на русском](docs/construction-sync.ru.md)

## Install on Windows

**Use the same CS2M 1.3.6 build on the host and every client.** Game versions, required DLCs and required mods must also match.

Before sharing the city, the host checks the client's list of active code mods. Missing requirements block the join and appear in the join menu. All active host `IMod` entries are required except CS2M itself and recognized client-only mods (currently I18NEverywhere). Extra code mods on the client can pass this check. A tool that changes placement rules may let a client attempt a build that the host rejects. CS2M API integrations must match in both directions. The check compares identifiers. It skips file versions, settings and asset-only packs. Use the same gameplay mods and content on all PCs.

1. Save the host's city to a separate slot and close the game. If upgrading manually, move the old `CS2M` folder outside `Mods`.
2. Extract the entire `CS2M` folder from `CS2M-1.3.6-win-x64.zip` into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`. Check that `CS2M.dll` and `CS2M.Updater.exe` are directly inside `Mods\CS2M`.
3. The host loads a city, opens **Multiplayer** from the pause menu, sets a name, port (default `4230`) and optional password, then clicks **Start server**.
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

### Map transfer

1. The client looks for matching 32 KiB blocks in memory and on disk. A bounded search can recover data shifted by a few bytes or spread across two old blocks. The client verifies the length and SHA-256 before reusing a block. The city cache in `ModsData\CS2M\world-download-v1.bin` holds up to 256 MiB and expires after 24 hours.
2. The client splits the missing blocks across up to eight TCP connections. If a transfer stops after some blocks arrive, the client can make two more attempts. Each retry requests only unverified blocks. If TCP is unavailable, stalls without progress or fails a checksum, the host sends the remaining blocks over UDP. The mod adjusts the number of reliable channels to the connection, up to 24 on high-latency routes.
3. For non-loopback connections, the host keeps the last snapshot of up to 96 MiB in memory until the server stops or the next transfer replaces it. If both peers support frame patches and the client has that exact snapshot in its disk cache, an additional TCP connection can transfer changes to compressed frames. The client rebuilds those frames locally and verifies each complete block against the new manifest. Any remaining blocks follow the normal transfer path.
4. The host allows 180 seconds for snapshot preparation, 120 seconds without transfer progress and 180 seconds for the client to open the city once the outgoing queue drains.

The progress panel tracks time spent waiting for the host, reading the cache, receiving data, opening the map and starting the simulation. It shows the transfer method, reused bytes, network payload and remaining map data. Speed measures payload received per second. The time estimate uses the rate at which the client verifies map data. A first join or a heavily changed save may require a full download.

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
- Click **Resync** below chat or type `/resync` to request missing edits and compare the city with the host in the background. A successful check keeps the city open. If the history has expired or recovery times out, a notification precedes a full reload from the host. Check the progress panel for queued edits and a three-second summary after loading.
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
.\scripts\package-release.ps1 -Configuration Release -Version 1.3.6
```

### Linux or macOS

```bash
./scripts/package-release.sh 1.3.6
```

## License

See [LICENSE](LICENSE) for the MIT license.
