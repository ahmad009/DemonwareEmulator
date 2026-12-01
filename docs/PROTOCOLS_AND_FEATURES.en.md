# Protocols and Features

This document describes behavior present in the active source tree and distinguishes implemented operations from registered compatibility handlers. A service name in a dispatcher confirms only that a packet can be routed; it does not, by itself, confirm that the original backend operation is implemented. An empty-success or `SoftOk` reply is a compatibility acknowledgement and must not be interpreted as a completed operation.

## Research purpose and scope

This emulator is an independent educational and interoperability research project. The notes below are based on static inspection of the current source tree; they are not a claim of equivalence with a production backend or a statement that a client workflow was validated end to end. The project does not contact an official account, entitlement, commerce, moderation, analytics, or matchmaking provider. Use the material only for authorized study in a controlled environment. Do not treat generated identities, tickets, or tokens as credentials for a real service.

## Support terminology and response behavior

- **Explicit title mapping** means the active source maps a title identifier to a title enum or title-specific path. It is evidence of title awareness, not proof that every service used by that game is complete.
- **Implemented task** means the handler parses a request shape it recognizes and constructs a service-specific reply or updates local state. Other request shapes and task IDs may use a fallback path.
- **Local persistence** means the handler reads or writes files below the runtime data root. It does not imply synchronization with a publisher, console, or external account service.
- **In-memory state** is lost when the process exits. Matchmaking records, active connections, dashboard counters, and recent events are process-lifetime state unless a service row says otherwise.
- **Empty success** is a successful response without an operation-specific result. **SoftOk** is the compatibility reply used for a recognized fallback path. Neither confirms that a requested mutation, search, join, entitlement check, or external action happened.
- **Unverified** means the source does not establish a title-specific implementation. Generic handlers accepting a title ID are not evidence of full game compatibility.

### How to interpret the inventory

The tables are an implementation inventory, not a feature-completeness checklist. They use these evidence levels:

1. A title mapping confirms only that the source recognizes a title identifier.
2. A dispatcher entry confirms that the implementation routes a service identifier to a handler or compatibility stub.
3. A task-specific code path confirms that a known request shape has custom parsing or response logic.
4. A local file or in-memory mutation confirms only that the emulator changed its own state.
5. Client-visible behavior must be evaluated separately; handler execution alone does not prove that the client accepted the response or completed the intended workflow.

No upstream comparison or full game-by-game compatibility test is implied by these source-based descriptions. A change to a handler can also affect multiple titles because many services share dispatch and storage code.

## Game coverage

The requested catalog spans the main Call of Duty releases from Black Ops through the game associated with the IW8 generation. The names below are official game titles, not mod or project labels.

| Official game title | Evidence in the active source |
|---|---|
| Call of Duty: Black Ops | Explicit title ID `18301`; title-aware authentication, profile, and matchmaking code exists. |
| Call of Duty: Black Ops II | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Black Ops III | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Black Ops 4 | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Modern Warfare 3 | Explicit title ID `18409`; title-aware authentication and matchmaking plus selected auxiliary handlers. |
| Call of Duty: Ghosts | Explicit title ID `0x415608C0`; base session representation and selected service paths, with limited title-specific coverage. |
| Call of Duty: Advanced Warfare | Generic AES/HTTP authentication paths exist, but no explicit title mapping proving full game support; unverified. |
| Call of Duty: WWII | No explicit title mapping or title-specific handler is declared in the active source; unverified. |
| Call of Duty: Infinite Warfare | Generic AES/HTTP authentication paths exist, but no explicit title mapping proving full game support; unverified. |

The three explicitly mapped titles above are the only ones that can be confirmed from the title map in this checkout. Generic HTTP Auth3 accepting a `title_id`, or a shared service dispatcher responding to a packet, is not proof of complete title support. For each unverified title, validate its handshake, authentication, lobby, matchmaking, storage, and required service tasks with that game's client before describing it as fully supported.

## Architecture and listeners

`Demonware.Server` is the single executable and hosts the listeners and dispatchers. `Demonware.Core` contains shared networking, cryptographic, storage, monitoring, and logging primitives. The game TCP listener shares port 3074 between the two wire formats implemented in the source. It inspects the initial bytes, selects a handler once per connection, and then keeps that selection for the connection lifetime.

### Source map and request flow

| Source area | Responsibility | Research notes |
|---|---|---|
| `src/Demonware.Server/Program.cs` | Registers hosted workers and shared services | Defines which listeners are active in the combined executable. |
| `src/Demonware.Core/Net` | TCP accept loop and per-connection lifecycle | Tracks accepted clients and passes received byte buffers to the selected handler. |
| `src/Demonware.Server/ProtocolV1/Compat` | First wire path and service dispatch | Owns per-connection protocol state and dispatches to service handlers. |
| `src/Demonware.Server/ProtocolV1/Services` | First wire path service handlers | Contains task-specific local behavior and compatibility responses. |
| `src/Demonware.Server/ProtocolV2` | Alternate session framing and service dispatch | Maintains session state and routes registered service identifiers. |
| `src/Demonware.Server/Modules/Http` | Public gateway, local HTTP routes, dashboard | Separates public HTTP/TLS termination from the loopback route worker. |
| `src/Demonware.Server/Modules/Nat` | UDP address-reporting worker | Handles only the request types documented in the networking section. |
| `src/Demonware.Core/Store` | File-backed local persistence | Stores emulator-owned files; it is not a shared database or remote publisher. |
| `src/Demonware.Server/Modules/Http/DashboardState.cs` | Process telemetry aggregation | Combines listener status, request counters, client state, and selected service snapshots. |

At a high level, the host starts the configured workers; an incoming connection is accepted and tracked; the game TCP path is selected once and decoded by its session handler; recognized service/task pairs are delegated to service code; that code may create a local response, mutate local data, or use a compatibility fallback; finally the dashboard records selected connection and task metadata. HTTP requests follow the public gateway, loopback route worker, and path/host dispatch chain. These steps describe source organization, not a substitute for examining each handler's exact behavior.

### TCP protocol selection

The router buffers initial data so detection does not rely on TCP packet boundaries:

1. A client hello with size `0xC8` is checked for the expected second 32-bit value before selecting the AES session path.
2. Recognized `0xAB` records with types `0x82` or `0x85` can also select that path.
3. Other data is routed to the 3DES-compatible service handler.
4. The selected path is stored in connection state; later frames are not re-probed.

This multiplexes the implemented formats on one port. It does not imply that every game using either format is fully supported.

### Listener inventory

| Listener | Transport and default bind | Purpose | Important behavior |
|---|---|---|---|
| Game service | TCP `3074`, all interfaces | Shared game-service entry point | Selects a wire handler from initial connection data and retains that choice for the connection. |
| STUN/NAT report | UDP `3074` | Responds to supported address and NAT-report request types | The report port defaults to `3074`; reported addresses depend on the receiving interface and configuration. |
| Public HTTP gateway | TCP `80`, all interfaces | Plain HTTP game routes and gateway requests | Dashboard paths redirect to HTTPS; game API paths continue through HTTP. |
| Public HTTPS gateway | TCP `443`, all interfaces | TLS-protected HTTP routes and dashboard | Uses a generated local certificate by default. Clients must trust/configure that certificate if they validate it. |
| HTTP backend | TCP `18080`, loopback only; fallback `18081` | Internal request router behind the public gateway | Not intended to be exposed as a public listener. |

Ports are read from `src/Demonware.Server/appsettings.json`. A host firewall, another process bound to the same port, or insufficient privileges can prevent startup. The listener registry reports process bind state; it does not test reachability from the public internet.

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

The service contains task handlers for session creation, update, deletion, lookup by ID, session search, invitations, performance data, player counts, paged search, entity lookup, and two-pass search. Black Ops and Modern Warfare 3 have title-specific session structures and filters. Ghosts uses a minimal base session representation. Search results depend on filters, title IDs, and published in-memory records. Session publication is not a shared search queue: a dashboard session count does not prove that a remote search ran, returned that session, or completed a join. Session and lobby state is process-local, and a durable matchmaking lifecycle is not implemented.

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

These IDs are registered compatibility routes rather than proof of backend behavior. The same qualification applies to services whose table row lists only selected task handling. AES matchmaking currently does not maintain a shared queue or a complete create/search/join state machine.

## HTTP and HTTPS

`PublicGatewayWorker` listens on the configured public HTTP and HTTPS ports and forwards decrypted requests to the private loopback HTTP backend. The backend first tries port `18080`, then `18081` if the preferred bind is unavailable. The public listener preserves the original authority and request scheme in forwarding headers so the backend can route by game hostname. Game HTTP routes remain available on port `80`; dashboard and dashboard API requests made over HTTP redirect to HTTPS. The default certificate path is `data/auth3-local.pfx`, relative to the application base directory unless configured as an absolute path. The generated certificate is local and is not publicly trusted.

The gateway limits JSON request bodies to 256 KiB and admits up to 16 concurrent routed requests; requests arriving after those slots are occupied receive `503 Server busy`. The fileshare upload limit is 64 MiB. These are implementation settings, not claims about upstream service limits.

### HTTP route map

| Request path or route family | Handler | Current behavior |
|---|---|---|
| `GET /health`, `GET /healthz` | Health/Auth3 service | Returns a health response. |
| `POST .../auth...` or an Auth3 host | Auth3 service | Parses supported JSON fields and returns the local authentication response. An empty POST probe can receive an empty `200` response. |
| `/v1.0/tokens/lsg...` | LSG token handler | Returns a local token-exchange response derived from the supplied ticket or local fallback state; no remote account provider is used. |
| `/dashboard` and `/dashboard/*` | Dashboard static-file handler | Serves the known UI assets (`index.html`, `app.js`, and `style.css`); other asset paths return `404`. Requests require `GET`. |
| `/api/dashboard/*` | Dashboard API | Requires a bearer token. Supported endpoints cover status, files, publisher listing, leaderboards, and disconnecting a tracked connection. Other endpoint names return `404`. |
| `/fileshare/*` or fileshare host | Local fileshare handler | Supports `GET`, `PUT`, and `POST` in the runtime fileshare directory; rejects traversal and reparse-point paths and enforces the upload limit. |
| Umbrella/Uno-style paths | Compatibility route | Returns lightweight local compatibility responses; no external service is contacted. |
| Other paths | Gateway fallback | Returns a simple gateway response. |

Route selection considers both the URL path and forwarded host. Auth paths are checked before the broad `/v1.0` Uno-style fallback so nested Auth3 paths are routed to authentication.

### Auth3

`POST /v1.0/.../auth/` and matching authentication hosts are routed to Auth3. The handler reads a JSON object; supported inputs include string-valued `title_id`, `iv_seed`, and `extra_data`, where `extra_data` is itself JSON text and may contain a Base64 token. It constructs a local response containing the next authentication task, result code, client and server ticket fields, account type, crossplay/login-queue flags, and LSG endpoint field. Ticket creation uses local session-key configuration and the request IV seed. Malformed JSON or an empty probe is handled with an empty `200` response for compatibility; short or absent tokens are logged and follow local fallback behavior. This is an emulator response, not verification against a live identity provider.

### LSG tokens and tickets

Requests under `/v1.0/tokens/lsg...` accept the supported ticket, initial-vector seed, and title fields and return token aliases (`token`, `access_token`, and `accessToken`), bearer token type, expiry fields, and title ID. The current handler derives its response from the request ticket when present or local fallback key material otherwise; it does not contact an upstream identity service and does not verify a real account or entitlement.

### Other HTTP routes

- `GET /health` and `GET /healthz`: HTTP health response.
- `/dashboard` and static files: administration UI.
- `/api/dashboard/*`: dashboard status and actions.
- Fileshare routes: local file handling with a configured upload limit.
- Recognized Umbrella/Uno-style paths: lightweight compatibility responses.
- Other paths: gateway's default response.

## STUN and networking

The UDP listener parses supported request types `30` (mapped IP/port query) and `20` (NAT/report query) and responds with types `31` and `21`, respectively. The mapped endpoint is based on the datagram's observed remote endpoint. The NAT/report reply uses a local interface address selected for routing to the remote peer and the configured report port. Other datagram types are ignored. This is limited address reporting; it does not create port mappings or bypass router, NAT, or firewall restrictions. TCP connection and selected protocol/task state are recorded for dashboard visibility.

## Local storage and runtime state

`FileStore` writes runtime data below `data/` relative to the application base directory. Its constructor creates the `pub`, `files`, `profiles`, `keys`, `events`, and `fileshare` directories. User-file records include an owner ID and payload; profile records include the user ID, profile integer, and opaque profile blob; key records are keyed by a 64-bit hash; event records are timestamped binary files. The fileshare uses a separate directory tree. Persistence is local to this process installation; some matchmaking and connection state is in-memory only. A missing file is a normal not-found case and may be represented as an empty or unsuccessful service result depending on the handler.

Publisher content used by handlers, when present, belongs under runtime `data/pub/`. Runtime data, generated certificates, dashboard tokens, logs, and client/game files must not be committed.

## Dashboard and administration

Static UI files are under `src/Demonware.Server/wwwroot/dashboard`. Pages cover Overview, Connections, Lobbies, Storage & publisher, Leaderboards, Game activity, Network, and Administration. The dashboard reads process telemetry and local store data; it is not a durable analytics service. Recent HTTP events and audit entries are capped at 200 items in memory; request and task counters reset on process restart.

Dashboard APIs require an `Authorization: Bearer ...` token. Token selection order is `Dashboard:Token` configuration, `DEMONWARE_DASHBOARD_TOKEN`, then a generated token stored at `data/admin/dashboard-token.txt`; tokens shorter than 32 characters are rejected. The status view can show uptime, recent HTTP request counts, tracked TCP clients, selected game task counts, session records, listener state, storage counts, and leaderboard snapshots. The file browser is limited to supported local storage folders and at most 1,000 top-level files per listing. Disconnect actions apply to currently tracked TCP clients and require a reason. Some `Reachable` values reflect handler/session state rather than an active network probe. The dashboard explicitly reports that a matchmaking search queue is unavailable.

## Logging and configuration

The server uses its own concise logger and clears default host logging providers for the public gateway. Listener ports and the TLS certificate path are in `src/Demonware.Server/appsettings.json`; environment and command-line configuration can override standard .NET configuration values. Listener health is exposed to the dashboard and describes local bind/start state, not client-side reachability. Keep runtime data, the dashboard bearer token, and the private certificate out of source control.

## Build and run

```powershell
dotnet restore DemonwareEmulator.sln
dotnet build DemonwareEmulator.sln -c Release
dotnet run --project src/Demonware.Server -c Release
```

On Windows, binding ports below 1024 may require appropriate privileges. Allow TCP/UDP 3074 and TCP 80/443 in the firewall as needed. After startup, the dashboard is at `https://localhost/dashboard/`.
