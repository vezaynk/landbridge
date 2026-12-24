# Landbridge v2

Multi-(model | harness | machine) agent control plane built on **MCP**, **ACP**, **Postgres**, **ElectricSQL**, and **.NET 10**.

## NuGet Libraries (`LiveSet` & `ElectricSql`)

This repository also hosts the standalone, AOT-compatible **`LiveSet`** and **`ElectricSql`** libraries published to NuGet.org (zero Landbridge dependencies):

- 📖 **[LiveSet User & Connector Guide](docs/liveset-guide.md)** — quickstart, connectors, `.OnDemand()` / `.Progressive()` query pushdown, `LiveSubset` ASTs, joins, `LiveIndex`, optimistic transactions, paced mutations, Blazor hooks, and custom connector authoring.
- 📐 **[LiveSet Architecture Spec](docs/liveset-spec.md)** · **[ElectricSql.AspNetCore Spec](docs/electricsql-aspnetcore-spec.md)**
- 📦 **Packages:** [`LiveSet`](src/LiveSet/README.md) · [`LiveSet.Blazor`](src/LiveSet.Blazor/README.md) · [`LiveSet.ElectricSql`](src/LiveSet.ElectricSql/README.md) · [`LiveSet.Fetch`](src/LiveSet.Fetch/README.md) · [`LiveSet.Postgrest`](src/LiveSet.Postgrest/README.md) · [`LiveSet.Supabase`](src/LiveSet.Supabase/README.md) · [`LiveSet.BrowserStorage`](src/LiveSet.BrowserStorage/README.md) · [`ElectricSql`](src/ElectricSql/README.md) · [`ElectricSql.AspNetCore`](src/ElectricSql.AspNetCore/README.md)
- 🧪 **Samples:** [`LiveSet.TodoMvc`](samples/LiveSet.TodoMvc/README.md) · [`LiveSet.Sample`](samples/LiveSet.Sample/README.md) · [`LiveSet.Benchmarks`](benchmarks/LiveSet.Benchmarks/README.md)

## System Topology, Actors & Message Types

```mermaid
flowchart TB
    subgraph Actors["Actors & Clients"]
        Operator["Human Operator (Browser)"]
        Lead["Lead Agent (Claude, ChatGPT, Cursor, CLI)"]
        Consumer["Preview Browser / TCP Forwarder Client"]
    end

    subgraph ControlPlane["Control & Reactive State Plane"]
        Server["Landbridge.Server (OAuth 2.1, MCP, Runner Bus, OTLP)"]
        Postgres[("PostgreSQL 16+ (ACID Store + Logical WAL)")]
        Electric["ElectricSQL Sidecar (/v1/shape + live_sse)"]
        Dashboard["Landbridge.Dashboard (Blazor Reactive UI, Zero DbContext)"]
        Classifier["Landbridge.Classifier (Optional POST /classify Webhook)"]
    end

    subgraph DataPlane["Tunnel & Preview Data Plane"]
        Preview["Landbridge.Preview (Host-Header HTTP Proxy)"]
        Relay["Landbridge.Relay (Two-Stream WS Byte-Splice)"]
    end

    subgraph ExecutionFleet["Runner Execution Fleet"]
        subgraph DaemonHost["landbridged Runner Daemon"]
            AcpMod["AcpRunnerModule (IRunnerModule)"]
            TunnelMod["TunnelRunnerModule (IRunnerModule)"]
        end
        Worker["Local Worker ACP Harness (claude, codex, opencode, goose, grok)"]
        LocalPort["Worker Local Service (127.0.0.1:port)"]
        RemoteAcp["Remote ACP Endpoint (Outbound WS ACP v1)"]
    end

    %% Actor <-> Control Plane
    Lead -->|"OAuth PKCE / RFC 8628 or /mcp/connect: landbridge_start_lead_pairing, landbridge_complete_lead_pairing"| Server
    Lead -->|"MCP /mcp/lead: landbridge_create_session, landbridge_send_message (prompt|answer), landbridge_pull_messages, landbridge_watch_attention, landbridge_resolve_attention, landbridge_open_tunnel, landbridge_open_preview"| Server
    Operator -->|"OAuth Login, Consent & Device Verify (/oauth/login, /oauth/authorize, /oauth/verify)"| Server
    Operator -->|"Interactive UI"| Dashboard
    Dashboard -->|"Operator HTTP Mutations (/api/operator/*: resolve attention, rename/revoke runner, revoke scope, register remote ACP, session message, stop session, classifier settings, mint lead scope)"| Server

    %% State & Reactive Shapes
    Server -->|"EF Core ACID Writes + OpenIddict Store"| Postgres
    Postgres -->|"Logical Replication WAL"| Electric
    Electric -->|"Live Shapes: runners, scopes, sessions, session_messages, attention_items, previews, tunnels, telemetry_spans, system_settings"| Dashboard
    Electric -->|"Reactive Shape Wait (attention_items)"| Server

    %% Permission Classification
    Server -->|"Optional ClassifyRequest / ClassifyResponse (ApproveAll auto-allows; false or unhandled bubbles to Attention Queue)"| Classifier

    %% Runner Bus & ACP Execution
    Server -->|"SSE GET /runner/inbox?after_seq= RunnerEnvelope: acp.start, acp.wake, acp.permission_verdict, acp.stop, tunnel.open, tunnel.close"| DaemonHost
    DaemonHost -->|"POST /runner/outbox RunnerOutboxBatch: acp.state, acp.permission_request, acp.usage, acp.tool_span, tunnel.state"| Server
    DaemonHost -->|"OTLP Spans (/otlp/v1/traces)"| Server
    AcpMod -->|"ACP v1 Stdio JSON-RPC: initialize, session/new, session/load, session/prompt, session/cancel"| Worker
    Worker -->|"ACP v1 Notifications & RPC: session/update, session/request_permission"| AcpMod
    Server -->|"In-Process RemoteAcpDispatcher (ACP v1 over WebSocket)"| RemoteAcp

    %% Worker MCP (Pull-is-Receipt)
    Worker -->|"MCP /mcp/worker (Bearer session token): landbridge_pull_messages, landbridge_send_message (report|plan|question), landbridge_open_tunnel, landbridge_open_preview, landbridge_close_tunnel"| Server
    RemoteAcp -->|"MCP /mcp/worker (Bearer session token)"| Server

    %% Data Plane Byte-Splice
    Consumer -->|"HTTP Host: {slug}.{preview-domain}"| Preview
    Preview -->|"POST /api/preview/connect (PreviewConnectRequest / PreviewConnectResponse)"| Server
    Preview -->|"WS /tunnel (X-Landbridge-Role: consumer)"| Relay
    Consumer -->|"landbridged forward to WS /tunnel (consumer)"| Relay
    TunnelMod -->|"WS /tunnel (X-Landbridge-Role: producer)"| Relay
    TunnelMod <-->|"Raw TCP Byte-Splice"| LocalPort
    Relay -->|"POST /api/relay/validate (RelayValidateRequest / RelayValidateResponse)"| Server
```

### Session, Isolation Doorbell & Permission Lifecycle

```mermaid
sequenceDiagram
    actor Lead as Lead Agent
    actor Op as Human Operator
    participant Srv as Landbridge.Server
    participant Pg as PostgreSQL
    participant Elec as ElectricSQL
    participant Cls as Landbridge.Classifier
    participant Acp as AcpRunnerModule
    participant Wrk as Worker ACP Agent

    Lead->>Srv: landbridge_create_session(runner_id, initial_message)
    Srv->>Pg: Insert session + lead prompt message
    Srv->>Acp: RunnerEnvelope(acp.start) + RunnerEnvelope(acp.wake)
    Acp->>Wrk: initialize + session/new (or session/load)
    Acp->>Wrk: session/prompt (BuildDoorbellPrompt with session UUID isolation key)
    Wrk->>Srv: landbridge_pull_messages() (returns prompt, stamps read_at)
    Wrk->>Srv: landbridge_send_message(kind="plan", isolation + implementation plan)
    Srv->>Pg: Insert plan_approval in attention_items
    Pg->>Elec: Logical Replication WAL
    Elec-->>Op: Live Dashboard Attention Queue update
    Lead->>Srv: landbridge_resolve_attention(decision="approve")
    Srv->>Pg: Insert answer ("Plan approved. Proceed with execution.")
    Srv->>Acp: RunnerEnvelope(acp.wake)
    Acp->>Wrk: session/prompt (BuildDoorbellPrompt with session UUID isolation key)
    Wrk->>Srv: landbridge_pull_messages() (returns answer, stamps read_at)
    Wrk->>Acp: session/request_permission(tool, input, options)
    Acp->>Srv: RunnerOutboundEvent(acp.permission_request)
    opt Classifier webhook configured
        Srv->>Cls: POST /classify (ClassifyRequest)
    end
    alt Webhook returns ClassifyResponse(approved=true)
        Cls-->>Srv: ClassifyResponse(approved=true)
        Srv->>Acp: RunnerEnvelope(acp.permission_verdict, allow)
    else Denied, webhook error/timeout, or no webhook configured
        Srv->>Pg: Insert permission_request in attention_items
        Pg->>Elec: Logical Replication WAL
        Op->>Srv: Approve or Deny in Dashboard (or Lead landbridge_resolve_attention)
        Srv->>Acp: RunnerEnvelope(acp.permission_verdict)
    end
    Acp-->>Wrk: Permission outcome
    Wrk->>Srv: landbridge_send_message(kind="report", results)
    Lead->>Srv: landbridge_pull_messages(session_id) (stamps read_at)
```

### Protocol & Message Reference

| Surface | Transport & Auth | Message / Tool / Shape Types |
|---|---|---|
| **OAuth 2.1 & Device Flow** (`/oauth/*`) | HTTPS + PKCE (`S256`), RFC 7591 Dynamic Client Registration, RFC 8628 Device Flow, CSRF-protected Static SSR Razor views | `POST /oauth/register`, `GET/POST /oauth/login`, `GET/POST /oauth/authorize`, `POST /oauth/device`, `GET/POST /oauth/verify`, `POST /oauth/token` |
| **Bootstrap MCP** (`/mcp/connect`) | Streamable HTTP MCP (unauthenticated bootstrap wrapper over local RFC 8628 endpoints) | `landbridge_start_lead_pairing`, `landbridge_complete_lead_pairing` |
| **Lead MCP** (`/mcp/lead`, `/mcp/lead/k/<token>`) | Streamable HTTP MCP (`Bearer` OAuth access token or `lbr_` token with `lead` role) | `landbridge_bind_scope`, `landbridge_list_runners`, `landbridge_create_session`, `landbridge_send_message` (`prompt \| answer`), `landbridge_pull_messages`, `landbridge_list_attention`, `landbridge_watch_attention`, `landbridge_resolve_attention`, `landbridge_stop_session`, `landbridge_open_tunnel`, `landbridge_open_preview`, `landbridge_close_tunnel` |
| **Worker MCP** (`/mcp/worker`) | Streamable HTTP MCP (`Bearer` per-session worker token) | `landbridge_pull_messages`, `landbridge_send_message` (`report \| plan \| question`), `landbridge_open_tunnel`, `landbridge_open_preview`, `landbridge_close_tunnel` |
| **Runner Bus** (`GET /runner/inbox`, `POST /runner/outbox`) | Server-Sent Events (`GET /runner/inbox?after_seq=`) + HTTP POST batch with `ack_up_to_seq` returning server-authoritative `RunnerOutboxResponse` (`Bearer` `runner` token) | **Inbound `RunnerEnvelope`:** `acp.start`, `acp.wake`, `acp.permission_verdict`, `acp.stop`, `tunnel.open`, `tunnel.close` · **Outbound `RunnerOutboundEvent`:** `acp.state`, `acp.permission_request`, `acp.usage`, `acp.tool_span`, `tunnel.state` |
| **ACP v1 Harness Link** (`Landbridge.Acp`) | JSON-RPC 2.0 over local child `stdio` or outbound `wss://` | `initialize`, `authenticate` (lazy on `-32000`), `session/new`, `session/load`, `session/set_config_option`, `session/set_mode`, `session/prompt`, `session/cancel`, `session/update`, `session/request_permission` |
| **Classifier Webhook** (`POST /classify`) | Optional HTTP JSON webhook | `ClassifyRequest` → `ClassifyResponse` (`approved: bool`) |
| **Reactive Shapes** (`ElectricSql`) | HTTP `/v1/shape` + `live_sse` (`ELECTRIC_SECRET` authenticated in production) | `runners`, `scopes`, `sessions`, `session_messages`, `attention_items`, `previews`, `tunnels`, `telemetry_spans`, `system_settings` |
| **Data-Plane Auth** (`/api/preview/connect`, `/api/relay/validate`) | Internal HTTP JSON endpoints on `Landbridge.Server` | `PreviewConnectRequest` → `PreviewConnectResponse`, `RelayValidateRequest` → `RelayValidateResponse` |
| **Relay Byte-Splice** (`WS /tunnel`) | Dual-role WebSocket (`X-Landbridge-Tunnel-Id`, `X-Landbridge-Grant`, `X-Landbridge-Role: producer \| consumer`) | Raw bidirectional TCP/HTTP byte stream |

## Workspace Projects

| Project | Role |
|---|---|
| `src/ElectricSql` | Standalone AOT-compatible C# + `System.Reactive.Linq` client for ElectricSQL v1 Shapes (`/v1/shape` + `live_sse`). Zero ASP.NET or Landbridge dependencies. |
| `src/ElectricSql.AspNetCore` | ASP.NET Core authorizing shape proxy for ElectricSQL. |
| `src/LiveSet` | AOT-compatible reactive relational state layer (`LiveTable`, `LiveStream`, `LiveIndex`, `LeftJoin`/`InnerJoin`, optimistic transactions, `ReactiveVar<T>`). |
| `src/LiveSet.Blazor` | Blazor integration for LiveSet (`LiveComponentBase`, `LiveBinder`, `LiveQuery`/`LiveRow`/`LiveValue` hooks, auth identity, prerender seeding). |
| `src/LiveSet.ElectricSql` | ElectricSQL connector for LiveSet (`Electric(...)`, `ITxFence<ulong>` read-your-writes handoff, `AddElectricBrowserVisibility` for Blazor WebAssembly). |
| `src/LiveSet.BrowserStorage` | Local tables persisted in `localStorage`, `sessionStorage`, or IndexedDB with cross-tab sync. |
| `src/LiveSet.Fetch` | Pull/polling table connector with shared per-partition fetches and post-mutation revalidation. |
| `src/LiveSet.Postgrest` | PostgREST connector for LiveSet, on top of `LiveSet.Fetch`: filters, order and pages applied by the server, saves without handlers. |
| `src/LiveSet.Supabase` | Supabase connector for LiveSet: PostgREST snapshots and writes, Realtime `postgres_changes`, query subsets, per-user RLS access. |
| `src/Landbridge.Contracts` | Shared AOT-clean wire envelopes, shape row DTOs, Device OAuth DTOs, and `IRunnerModule` plugin contract. |
| `src/Landbridge.Acp` | Isolated `IRunnerModule` driving ACP v1 agents over either local stdio (`StdioAcpTransport`) or concurrent outbound WebSockets (`WebSocketAcpTransport`, e.g. `grok-bot-acp`). |
| `src/Landbridge.Runner.Tunnel` | Isolated `IRunnerModule` splicing local runner TCP ports through `Landbridge.Relay`. |
| `src/Landbridge.Runner` | Self-contained `landbridged` worker daemon & local TCP forwarder (`up`, `forward`) — RFC 8628 Device Auth onboarding, explicit `runner.json` harness configuration, and envelope bus router. |
| `src/Landbridge.Server` | Headless ASP.NET Core control plane: Postgres ACID store, OpenIddict OAuth 2.1 + RFC 8628 Device Flow (`/oauth/*`), `/mcp/lead` + `/mcp/worker` + `/mcp/connect` (pull-is-receipt), `/runner/*` SSE/HTTP bus, in-process `remote_acp` runner host, and `/otlp/v1/traces` telemetry sink. |
| `src/Landbridge.Dashboard` | Standalone `DbContext`-free Blazor Interactive Server UI powered by `LiveSet` + `ElectricSql` shapes (System Topology, Fleet Capabilities, Attention Queue, Session OTel Waterfall, Settings, txid-fenced optimistic mutations) + Static SSR login view. |
| `src/Landbridge.Classifier` | Optional standalone permission webhook (`POST /classify`), defaulting to `ApproveAll` and runtime-togglable between `ApproveAll` and `DenyAll` (`Deny` or unhandled bubbles up as an `Ask`). |
| `src/Landbridge.Relay` | Pure authenticated two-stream WebSocket byte-splice relay. |
| `src/Landbridge.Preview` | Thin wildcard-TLS + `Host`-header HTTP preview frontend layered on top of `Landbridge.Relay`. |
| `src/Landbridge.AppHost` | .NET Aspire dev & deployment model (`postgres` with `wal_level=logical`, `electricsql/electric`, `server`, `dashboard`, `classifier`, `relay`, `preview`, plus GHCR + Docker Compose publishing). |

## Quickstart

```bash
# Start local dev stack via .NET Aspire
dotnet run --project src/Landbridge.AppHost

# Enroll and start a machine runner (opens 1-click approval in Attention Queue)
dotnet run --project src/Landbridge.Runner -- up http://127.0.0.1:5050

# Connect any Lead client (ChatGPT, Claude.ai, Claude Code, Cursor) directly over MCP OAuth — no CLI needed:
# MCP URL: http://127.0.0.1:5050/mcp/lead (or see http://127.0.0.1:5080/setup)
```

## Container Publishing & Deployment

`Landbridge.AppHost` models both **OCI image pushes to GHCR** (`AddContainerRegistry`) and **Docker Compose artifact generation** (`AddDockerComposeEnvironment`), automated in `.github/workflows/deploy-dokku.yml` (which uploads Compose artifacts and rolls out `@sha256` image digests to Dokku via `dokku git:from-image`):

```bash
# Generate production Docker Compose + .env template in ./aspire-output
aspire publish -o ./aspire-output --non-interactive

# Build and push all 5 service images (server, dashboard, classifier, relay, preview) to GHCR
aspire do push --non-interactive
```

## Build & Test

```bash
dotnet build
dotnet test
```
