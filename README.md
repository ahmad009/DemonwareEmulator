# Demonware Server

A single .NET 9 server process for the implemented Call of Duty service flows. It multiplexes the supported game TCP wire formats on port 3074, serves HTTP and HTTPS, provides STUN, and includes a web dashboard.

## Games identified in the active source

- **Call of Duty: Black Ops** — title ID `18301`.
- **Call of Duty: Modern Warfare 3** — title ID `18409`.
- **Call of Duty: Ghosts** — title ID `0x415608C0`.

The source also contains generic AES and HTTP authentication paths used by newer clients. Those handlers can accept title IDs from requests, but that alone does not establish full, title-specific support through **Call of Duty: Infinite Warfare**. The three listed games are the ones explicitly mapped in the active source; newer titles should be considered partial/unverified until validated with their clients. See [the detailed protocol and feature guide](docs/PROTOCOLS_AND_FEATURES.md).

## Ports

- TCP 3074 — game services
- UDP 3074 — STUN
- TCP 80 — HTTP
- TCP 443 — HTTPS
- TCP 18080/18081 — private loopback gateway backend

## Projects

- `src/Demonware.Server` — server executable and protocol/service handlers.
- `src/Demonware.Core` — networking, crypto, storage, monitoring, and logging primitives.

## Build and run

```powershell
dotnet restore DemonwareEmulator.sln
dotnet build DemonwareEmulator.sln -c Release
dotnet run --project src/Demonware.Server -c Release
```
