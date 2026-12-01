# Demonware Server

A single .NET 9 server process for the implemented Call of Duty service flows. It multiplexes the supported game TCP wire formats on port 3074, serves HTTP and HTTPS, provides STUN, and includes a web dashboard.

## Games identified in the active source

- **Call of Duty: Black Ops** — title ID `18301`.
- **Call of Duty: Modern Warfare 3** — title ID `18409`.
- **Call of Duty: Ghosts** — title ID `0x415608C0`.

The requested catalog from Black Ops through Infinite Warfare is listed in the [English protocol and feature guide](docs/PROTOCOLS_AND_FEATURES.en.md). Only the three games above have explicit title mappings in the active source; generic AES or HTTP authentication paths do not prove complete title-specific support.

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
