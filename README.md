# Demonware Server

A .NET 9 server application that combines the game-service listeners, HTTP gateway, local storage, STUN responder, and administration dashboard in one process. Its handlers emulate selected Call of Duty backend flows using local state. A registered route or successful compatibility reply does not establish complete support for a game or the corresponding upstream service.

## Educational and research purpose

This project is maintained solely for education, protocol interoperability research, and controlled study of client/server behavior. It is an independent emulator and is not an official service, does not connect to an official account or entitlement provider, and is not affiliated with or endorsed by the game publishers. Research should be limited to systems, captures, and accounts that the researcher is authorized to examine, preferably in an isolated local test environment. Do not use it to access another person's account, impersonate a production service, evade access controls, or disrupt a third-party network.

The checked-in documentation describes what the current source actually does and marks incomplete or unverified behavior. It should be read as an implementation study, not as a guarantee of compatibility, security, availability, or production readiness. No official credentials, user data, or production service access are supplied by this project.

## License and responsible use

This project is intended solely for education, interoperability research, and controlled analysis of client/server behavior. Use it only with systems, software, and data that you own or are expressly authorized to examine. Do not use it to access accounts or services without permission, impersonate a production backend, bypass access controls, or interfere with third-party networks. Users are responsible for complying with applicable laws, service terms, and the rights of others.

This repository currently does not include a `LICENSE` file, so it does not identify a specific open-source license. This responsible-use statement explains the project's purpose; it is not itself a license grant and does not replace a license. Before copying, modifying, or redistributing the code, consult the license file if one is added by the copyright holder.

## Game title mappings

The active source explicitly maps these titles:

- **Call of Duty: Black Ops** — title ID `18301`.
- **Call of Duty: Modern Warfare 3** — title ID `18409`.
- **Call of Duty: Ghosts** — title ID `0x415608C0`.

The requested catalog from Black Ops through Infinite Warfare, including titles without an explicit mapping in this checkout, is recorded in the [protocol and features guide](docs/PROTOCOLS_AND_FEATURES.en.md). Generic authentication accepting a title ID is not equivalent to verified title-specific support.

## Server components

- `src/Demonware.Server` contains the host process, listener workers, request routing, protocol dispatch, service handlers, and dashboard assets.
- `src/Demonware.Core` contains shared networking, cryptographic helpers, file-backed storage, listener health tracking, and logging primitives.
- `docs/PROTOCOLS_AND_FEATURES.en.md` describes the implementation evidence, supported task areas, route behavior, data layout, and runtime caveats.

The game TCP listener shares port `3074` and chooses a handler from the initial connection data. UDP `3074` is used for the implemented address-reporting requests. Public HTTP and HTTPS are handled by a gateway that forwards requests to a private loopback HTTP router.

## Default ports

| Port | Transport | Listener | Bind / purpose |
|---:|---|---|---|
| 3074 | TCP | Game services | All interfaces; shared game protocol entry point. |
| 3074 | UDP | STUN/NAT report | UDP address-reporting requests. |
| 80 | TCP | HTTP gateway | All interfaces; game routes and dashboard redirect. |
| 443 | TCP | HTTPS gateway | All interfaces; TLS-protected HTTP routes and dashboard. |
| 18080 | TCP | HTTP backend | Loopback only; internal route handling. |
| 18081 | TCP | HTTP backend fallback | Loopback only; used when the preferred backend port cannot bind. |

Port and certificate defaults are defined in `src/Demonware.Server/appsettings.json`. Ports below 1024 may require elevated binding privileges on Windows. Firewall rules are needed when accepting connections from other devices.

## Administration dashboard

The dashboard is served at `https://localhost/dashboard/`. It provides views for server overview, TCP connections, published matchmaking sessions, local storage, leaderboards, game activity, network/listener state, and administration. The dashboard reports process-local telemetry; counters and recent events reset when the process restarts.

Dashboard API requests require an `Authorization: Bearer <token>` header. The token can be configured with `Dashboard:Token` or `DEMONWARE_DASHBOARD_TOKEN`; otherwise, the server creates `data/admin/dashboard-token.txt` on first run. Keep the token and local TLS certificate private. The default certificate is generated at `data/auth3-local.pfx` and is not trusted by public certificate authorities.

## Runtime data

The server stores mutable data under `data/` relative to the application base directory. It creates folders for publisher files, user files, profiles, key records, event records, and fileshare content. Matchmaking and active connection state are process-local. Runtime data, generated certificates, dashboard tokens, logs, and client files should remain outside source control.

Publisher content used by handlers, when present, is kept under runtime `data/pub/`. This folder is runtime state rather than a source-controlled release package.

## Build and run from source

Requirements: .NET 9 SDK. From the repository root:

```powershell
dotnet restore DemonwareEmulator.sln
dotnet build DemonwareEmulator.sln -c Release
dotnet run --project src/Demonware.Server -c Release
```

After startup, open `https://localhost/dashboard/`. Allow TCP `3074`, UDP `3074`, TCP `80`, and TCP `443` through the host firewall as appropriate. If the public ports are already in use, configure alternate values in `appsettings.json` before launching.

## Implementation guide

See [Protocols and Features](docs/PROTOCOLS_AND_FEATURES.en.md) for per-service behavior, HTTP routes, listener details, response semantics, and the distinction between explicitly mapped and unverified games.
