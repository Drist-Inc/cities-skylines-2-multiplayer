# CS2M — Cities: Skylines II Multiplayer

Co-op multiplayer mod for **Cities: Skylines II** using a listen-server architecture over LiteNetLib (UDP), MessagePack serialization, and unified Unity DOTS/ECS synchronization.

## Features

- **Multiplayer Networking & Fast World Transfer**
  - Direct connect (LAN / IP / VPN) and NAT hole-punching fallback on UDP port `4230` (configurable), optional server password, and multi-player server relay.
  - Separate gameplay and cursor channels. City downloads use one to four reliable channels, depending on latency and loss. Each 32 KiB block uses LZ4 only when it reduces the payload.
  - If a download is interrupted, reconnect to the same address and port (or token) within five minutes without closing the game. The client keeps one partial save in memory and reuses blocks whose index, length and SHA-256 match the host's new snapshot.
  - The simulation pauses during joins. Translations are loaded directly from `lang/*.json`.
- **Unified ECS World & Tool Synchronization**
  - Captures and replays `CreationDefinition` actions natively through the game's `Modification` + `ApplyTool` pipeline with server-authoritative `NetId` bindings (`NetworkEntityRegistrySystem`).
  - Synchronizes roads, highways, bridges, tunnels, transit tracks, pipes, power lines, upgrades, buildings, sub-upgrades, props, trees, bulldozing, zoning/dezoning, districts/areas, transit routes, and terrain brushes.
- **Full City Management Synchronization**
  - Taxes (area, residential job level, commercial/industrial/office resources), service budgets, service fees, loans, development tree unlocks, map tile purchases, city/district/building/route policies (including ticket prices, vehicle counts, building toggles, emptying, day/night schedules), service district assignments, transit vehicle models, route colors/deletion, and custom names.
- **Simulation, UX & Desync Recovery**
  - Synchronized game speed/pause, frame-lead throttling, authoritative treasury and weather/climate sync, in-game chat, live remote player cursors via `OverlayRenderSystem`, periodic `O(N)` world checksum checks, and live `/resync` chat command.

## Installation (Windows)

Install the same build on the host and all clients. The 1.1.0 map protocol requires all players to update together.

1. Download the latest `CS2M-*-win-x64.zip` from Releases.
2. Extract the `CS2M` folder into:
   ```text
   %USERPROFILE%\AppData\LocalLow\Colossal Order\Cities Skylines II\Mods\CS2M
   ```
3. Launch **Cities: Skylines II** — no additional mod dependencies are required.
4. Ensure UDP port `4230` (or your chosen port) is allowed through Windows Firewall on the host machine.

## Building from Source

### Prerequisites
- [.NET 8 SDK](https://dotnet.microsoft.com/) (targets `net472` for the mod and `net8.0;net472` for tests)
- [Node.js 20+](https://nodejs.org/) for `CS2M.UI`
- Local installation of **Cities: Skylines II** (for `Cities2_Data/Managed/*.dll` reference assemblies)

### Configure Managed Assembly Path
Pass `-p:CSII_MANAGED_PATH="..."` to `dotnet build`, or create a gitignored `Directory.Build.props.user` in the repository root:

```xml
<Project>
  <PropertyGroup>
    <CSII_MANAGED_PATH>C:\Program Files (x86)\Steam\steamapps\common\Cities Skylines II\Cities2_Data\Managed</CSII_MANAGED_PATH>
  </PropertyGroup>
</Project>
```

### Build, Test & Package

**Windows (PowerShell):**
```powershell
.\scripts\package-release.ps1 -Configuration Release -Version 1.1.0
```

**Linux / macOS (cross-compile & test):**
```bash
dotnet build CS2M.sln -c Release -p:SkipUIBuild=true
dotnet test CS2M.Test/CS2M.Test.csproj -c Release -f net8.0 --no-build
./scripts/package-release.sh 1.1.0
```

## License

MIT License — see [LICENSE](LICENSE).
