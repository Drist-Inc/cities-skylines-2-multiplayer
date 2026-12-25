# CS2M — Cities: Skylines II Multiplayer 1.2.1

CS2M lets players build and manage one city together. The host runs the city and shares construction, zoning, budgets, policies, simulation speed and pause over UDP. In-game chat, colored cursors and temporary road and building previews help players coordinate.

[Подключение, синхронизация строительства и восстановление на русском](docs/construction-sync.ru.md)

## Install on Windows

**Update the host and every client to the same 1.2.1 build.** Game versions and the sets of required DLCs and mods must also match.

1. Back up the host's city and close the game.
2. Extract the `CS2M` folder from `CS2M-1.2.1-win-x64.zip` into `%USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods`. Check that the DLL is at `Mods\CS2M\CS2M.dll`.
3. Start the game. The host loads a city and opens **Multiplayer** from the pause menu. Set a name, UDP port (default `4230`) and optional password, then start the server.
4. Clients open **Multiplayer** from the main menu. Use distinct player names and enter the host's IP and UDP port in separate fields.

CS2M connects directly without a NAT traversal API. Allow incoming traffic on the chosen UDP port in the host firewall.

| Network | Address for clients |
| --- | --- |
| LAN | Host's local IP |
| Radmin VPN or Hamachi | Host's virtual IP in the same VPN network |
| Public IP | Host's public IP. If a router handles NAT, forward the UDP port to the host PC. With carrier-grade NAT, use a VPN. |

## Synchronization and recovery

- Moving cursors use smoothing. A road preview shows up to 14 segments in the player's color and expires if updates stop. Building previews show the rotated lot and its front edge. Only a separate construction action can change the city.
- The host numbers construction actions and keeps a rolling journal limited to 512 entries and 16 MiB. Clients request missing revisions and compare the object registry in the background at matching revisions. On a mismatch the client compares pages of host IDs and requests details for missing bindings. It will only bind an existing unregistered entity when the match is unique. A separate 16 MiB queue per joining client holds edits made during loading. Overflow disconnects that client.
- City downloads use one to four reliable channels and 32 KiB blocks, with LZ4 when smaller. A local disk cache of up to 256 MiB survives restarts. On the next download, the client discards cache files older than 24 hours and reuses blocks matching the host's index, length and SHA-256.
- After network loss during play or download, the client makes up to four reconnect attempts with successive delays of 2, 5, 10 and 20 seconds. After a game crash, restart and reconnect manually.
- If construction diverges or history runs out, stop building and click **Resync** using the circular arrow just below the client's chat icon or type `/resync`. **Reloading the host's city discards unconfirmed local edits.** Check the result before rebuilding anything. Keep separate host saves in case the host's city is already affected.

For diagnostics, choose **Export logs** in the host or join menu and select a local ZIP destination. Review the logs for player names, IP addresses and file paths before sharing.

## Build from source

Use the [.NET 8 SDK](https://dotnet.microsoft.com/), [Node.js 20+](https://nodejs.org/) and the game's local `Cities2_Data/Managed` reference assemblies. Set the `CSII_MANAGED_PATH` environment variable or create a local `Directory.Build.props.user` in the repository root.

```xml
<Project>
  <PropertyGroup>
    <CSII_MANAGED_PATH>C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed</CSII_MANAGED_PATH>
  </PropertyGroup>
</Project>
```

The packaging scripts build the mod and UI, run the tests and write the Windows ZIP to `dist`. Windows runs the `net8.0` and `net472` suites. Linux and macOS run `net8.0`.

### Windows PowerShell

```powershell
.\scripts\package-release.ps1 -Configuration Release -Version 1.2.1
```

### Linux or macOS

```bash
./scripts/package-release.sh 1.2.1
```

## License

MIT License — see [LICENSE](LICENSE).
