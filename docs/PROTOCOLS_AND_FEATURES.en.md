# Protocols and Features

This document describes behavior present in the active source tree. A registered handler does not imply that every task implements the behavior of the original backend. Some unsupported tasks intentionally receive an empty-success or compatibility response; those cases are called out below.

## Game coverage

The requested catalog spans the main Call of Duty releases from Black Ops through the game associated with the IW8 generation. The names below are official game titles, not mod or project labels.

| Official game title | Evidence in the active source |
|---|---|
| Call of Duty: Black Ops | Explicit title ID `18301`; title-aware authentication, profile, and matchmaking code exists. |
| Call of Duty: Black Ops II | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Black Ops III | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Black Ops 4 | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Modern Warfare 2 | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Modern Warfare 3 | Explicit title ID `18409`; title-aware authentication and matchmaking plus selected auxiliary handlers. |
| Call of Duty: Ghosts | Explicit title ID `0x415608C0`; base session representation and selected service paths, with limited title-specific coverage. |
| Call of Duty: Advanced Warfare | Generic AES/HTTP authentication paths exist, but no explicit title mapping proving full game support; unverified. |
| Call of Duty: WWII | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Infinite Warfare | Generic AES/HTTP authentication paths exist, but no explicit title mapping proving full game support; unverified. |

The three explicitly mapped titles above are the only ones that can be confirmed from the title map in this checkout. Generic HTTP Auth3 accepting a `title_id`, or a shared service dispatcher responding to a packet, is not proof of complete title support. For each unverified title, validate its handshake, authentication, lobby, matchmaking, storage, and required service tasks with that game's client before describing it as fully supported.

## Architecture and listeners

`Demonware.Server` is the single executable and hosts the listeners and dispatchers. `Demonware.Core` contains shared networking, cryptographic, storage, monitoring, and logging primitives. The game TCP listener shares port 3074 between the two wire formats implemented in the source. It inspects the initial bytes, selects a handler once per connection, and then keeps that selection for the connection lifetime.

### TCP protocol selection

The router buffers initial data so detection does not rely on TCP packet boundaries:

1. A client hello with size `0xC8` is checked for the expected second 32-bit value before selecting the AES session path.
2. Recognized `0xAB` records with types `0x82` or `0x85` can also select that path.
3. Other data is routed to the 3DES-compatible service handler.
4. The selected path is stored in connection state; later frames are not re-probed.

This multiplexes the implemented formats on one port. It does not imply that every game using either format is fully supported.

### 3DES-compatible wire path

This handler uses compatible bit/byte buffers and reads service/task/message metadata from each frame. Encrypted service packets are decrypted and dispatched through `ProtocolV1/Compat/DWRouter.cs`; service handlers are under `ProtocolV1/Services`. Authentication and ticket helpers provide local ticket flows. Unknown encrypted services can receive SoftOk responses for client compatibility; SoftOk does not execute the requested service operation.

Implemented service areas include:

| Service ID | Area | Implemented behavior and limits |
|---:|---|---|
| 28 | Authentication | Client/server authentication messages and ticket creation; server authentication has a local fallback. |
| 7 | Lobby | Lobby packet handling and connection probes. |
| 6 | Messaging | Selected message operations and acknowledgements. |
| 21 | Matchmaking | Create/update/delete, find by ID, find sessions, invites, performance submit/get, player count updates, paged find, entity lookup, and two-pass lookup for recognized tasks. Filtering and serialization depend on title. |
| 18 | Bandwidth | Compatibility replies; not a full throughput-test backend. |
| 10 | Storage | Selected user and publisher file get/set/remove/list operations. |
| 23 | Counter | Increment and total queries. |
| 12 (encrypted) | Title utilities | Selected operations including time; other tasks may get empty replies. |
| 8 | Profiles | Limited profile read/write handling. |
| 27 | DML/region | Local/static region information and selected network-address behavior. |
| 38 | Anti-cheat | Packet handler and acknowledgements; this is not a detection backend. |
| 86 | Relay | Relay credentials and ticket-based credential paths for recognized tasks. |
| 67 | Event log | Selected event ingestion and local persistence. |
| 4 and 19 (encrypted) | Statistics | Write/delete/entity/rank/pivot operations according to task ID and handler. |
| 29 (encrypted) | Mail | Selected task responses; not a complete mail service. |
| 50 (encrypted) | Content streaming | Metadata, file listing, transfer, and copy operations for recognized tasks. |
| 52 (encrypted) | Tags | Selected tag operations. |
| 68 (encrypted) | Rich presence | Limited compatibility replies. |
| 15 (encrypted) | Key archive | Selected key/value record reads and writes. |
| 36 (encrypted) | Account linking | Selected acknowledgements; no external account service is contacted. |
| 58 | Pooled storage | Mostly SoftOk compatibility behavior; full pooled storage is not implemented. |

#### Matchmaking details

The service contains task handlers for session creation, update, deletion, lookup by ID, session search, invitations, performance data, player counts, paged search, entity lookup, and two-pass search. Black Ops and Modern Warfare 3 have title-specific session structures and filters. Ghosts uses a minimal base session representation. Search results depend on filters, title IDs, and published in-memory records. Two records shown in the dashboard do not by themselves mean the clients matched or joined.

### AES session path

`ProtocolV2/V2Session.cs` handles the hello/session state, key material, authenticated encrypted records, task framing, transaction IDs, and service replies. `V2Keys.cs` manages key material and `V2Services.cs` dispatches service tasks. Typed writers cover byte, boolean, 32/64-bit integers, float, string, and blob fields.

| Service ID | Area | Specific handlers | Current limits |
|---:|---|---|---|
| 10 and 58 | Storage / pooled storage | Selected publisher listing/fetch, user-file upload/fetch, and metadata tasks. | Some tasks return SoftOk or local not-found; not all request shapes are covered. |
| 80 | Marketplace | Selected task parsing and replies in `V2Marketplace`. | Not a complete store, entitlement, or real purchase backend. |
| 15 | Key archive / object store | Selected local data reads and writes. | Only implemented task shapes are handled. |
| 21, 138, 145 | Matchmaking | Limited performance/session responses. | No complete shared queue or durable create/search/join lifecycle; many tasks return empty success. |
| 8 | Profiles | Limited profile tasks. | Full profile schema and lifecycle are not guaranteed. |
| 67 | Event log | Task 2 payload persistence to local storage. | No external event pipeline or analytics backend. |
| 12 | Title utilities | Time and selected utility response. | Other tasks may receive empty success. |
| 27 | DML | Static region response for selected task IDs. | Not dynamic geo/network configuration. |
| 18 | Bandwidth | Empty-success response. | No actual bandwidth test. |
| Other registered services | Multiple | Empty-success compatibility response. | Registration is not full service implementation. |

Registered empty-success service IDs include `3, 4, 19, 23, 28, 29, 36, 38, 50, 52, 63, 65, 68, 81, 82, 91, 95, 96, 103, 104, 125, 139, 193, 195`. Unknown task IDs commonly fall back to empty success as well.

## HTTP and HTTPS

`PublicGatewayWorker` listens on the public HTTP and HTTPS ports and forwards requests to a private loopback HTTP backend on port 18080, with 18081 as fallback. Game HTTP routes remain available on port 80. Dashboard requests over HTTP redirect to HTTPS. A local certificate is generated under runtime data by default; it is not publicly trusted.

### Auth3

`POST /v1.0/.../auth/` and matching authentication hosts are routed to Auth3. JSON fields include `title_id`, `iv_seed`, authentication task, and identity data in `extra_data`. The handler constructs an authentication response with the next task number, result code, a TripleDES-encrypted client ticket, server ticket, and expected aliases. User ID is derived from a valid supplied token or a stable hash fallback based on the provided/offline identity. An empty authentication probe may receive an empty HTTP 200 response.

### LSG tokens and tickets

Requests under `/v1.0/tokens/lsg...` validate the presented ticket against a locally stored receipt and return token/identity fields when accepted. This is local emulation, not a real account provider.

### Other HTTP routes

- `GET /health` and `GET /healthz`: HTTP health response.
- `/dashboard` and static files: administration UI.
- `/api/dashboard/*`: dashboard status and actions.
- Fileshare routes: local file handling with a configured upload limit.
- Recognized Umbrella/Uno-style paths: lightweight compatibility responses.
- Other paths: gateway's default response.

## STUN and networking

UDP 3074 parses STUN binding requests and creates mapped-address replies. The reported address/port depends on configuration and available network information. STUN cannot bypass router, NAT, or firewall restrictions. TCP connection and protocol state are recorded for dashboard visibility.

## Local storage and runtime state

`FileStore` writes runtime data below `data/` relative to the application base directory. Used categories include publisher files, user files, profiles, key records, event records, and fileshare content. Persistence varies by service; some matchmaking and connection state is in-memory only.

Repository-root `pub/` is the published application package. It is distinct from runtime `data/pub/`, which contains publisher content. To reconstruct the split Bouncy Castle dependency before launching the package, run `powershell -ExecutionPolicy Bypass -File pub/assemble-publish.ps1`. Runtime data, generated certificates, dashboard tokens, logs, and client/game files must not be committed.

## Dashboard and administration

Static UI files are under `src/Demonware.Server/wwwroot/dashboard`. Pages cover Overview, Connections, Lobbies, Storage & publisher, Leaderboards, Game activity, Network, and Administration. The dashboard reads process telemetry and local store data; it is not a durable analytics service.

Dashboard APIs require a bearer token. On first run, the server writes one under `data/admin/dashboard-token.txt`; keep that file private. The UI can show connections, tasks, listener state, selected storage data, and disconnect tracked TCP clients. Some Reachable values reflect handler state rather than a live network probe. The dashboard explicitly reports that a matchmaking search queue is unavailable.

## Logging and configuration

The server uses its own concise logger and clears default host logging providers. Listener ports and related settings are in `src/Demonware.Server/appsettings.json`. Listener health is exposed to the dashboard.

## Build and run

```powershell
dotnet restore DemonwareEmulator.sln
dotnet build DemonwareEmulator.sln -c Release
dotnet run --project src/Demonware.Server -c Release
```

On Windows, binding ports below 1024 may require appropriate privileges. Allow TCP/UDP 3074 and TCP 80/443 in the firewall as needed. After startup, the dashboard is at `https://localhost/dashboard/`.

## Known limitations

1. Service/task coverage is selective. Empty success and SoftOk do not mean the requested backend operation completed.
2. Only explicit title mappings and handlers are confirmed by the active source. Generic HTTP title acceptance does not prove complete game compatibility.
3. AES matchmaking is not a complete shared queue with a durable create/search/join lifecycle.
4. No official account, entitlement, commerce, or moderation backend is contacted.
5. STUN cannot alter NAT or firewall policy.
6. The default local TLS certificate is not trusted by public clients.

