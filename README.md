# Landbridge v2

Multi-(model | harness | machine) agent control plane built on **MCP**, **ACP**, **Postgres**, **ElectricSQL**, and **.NET 10**.

## Architecture

| Project | Role |
|---|---|
| `src/ElectricSql` | Standalone AOT-compatible C# + `System.Reactive.Linq` client for ElectricSQL v1 Shapes (`/v1/shape` + `live_sse`). Zero ASP.NET or Landbridge dependencies. |
| `src/ElectricSql.Blazor` | `<RxView>` Razor component binding `IObservable<T>` streams cleanly to Blazor components. |
| `src/Landbridge.Contracts` | Shared AOT-clean wire envelopes, shape row DTOs, Device OAuth DTOs, and `IRunnerModule` plugin contract. |
| `src/Landbridge.Acp` | Isolated `IRunnerModule` driving ACP v1 agents over either local stdio (`StdioAcpTransport`) or concurrent outbound WebSockets (`WebSocketAcpTransport`, e.g. `grok-bot-acp`). |
| `src/Landbridge.Runner.Tunnel` | Isolated `IRunnerModule` splicing local runner TCP ports through `Landbridge.Relay`. |
| `src/Landbridge.Runner` | Self-contained `landbridged` worker daemon & local TCP forwarder (`up`, `forward`) — RFC 8628 Device Auth onboarding, capability detection, and envelope bus router. |
| `src/Landbridge.Server` | Headless ASP.NET Core control plane: Postgres ACID store, OpenIddict OAuth 2.1 + RFC 8628 Device Flow (`/oauth/*`), `/mcp/lead` + `/mcp/worker` + `/mcp/connect` (pull-is-receipt), `/runner/*` SSE/HTTP bus, in-process `remote_acp` runner host, and `/otlp/v1/traces` telemetry sink. |
| `src/Landbridge.Dashboard` | Standalone `DbContext`-free Blazor Interactive Server UI powered 100% by `ElectricSql` observables (System Topology, Fleet Capabilities, Attention Queue, Session OTel Waterfall, Settings). |
| `src/Landbridge.Classifier` | Optional standalone permission webhook (`POST /classify`), runtime-togglable between `ApproveAll` and `DenyAll` (`Deny` bubbles up as an `Ask`). |
| `src/Landbridge.Relay` | Pure authenticated two-stream WebSocket byte-splice relay. |
| `src/Landbridge.Preview` | Thin wildcard-TLS + `Host`-header HTTP preview frontend layered on top of `Landbridge.Relay`. |
| `src/Landbridge.AppHost` | .NET Aspire dev loop (`postgres` with `wal_level=logical`, `electricsql/electric`, `server`, `dashboard`, `classifier`, `relay`, `preview`). |

## Quickstart

```bash
# Start local dev stack via .NET Aspire
dotnet run --project src/Landbridge.AppHost

# Enroll and start a machine runner (opens 1-click approval in Attention Queue)
dotnet run --project src/Landbridge.Runner -- up http://127.0.0.1:5050

# Connect any Lead client (ChatGPT, Claude.ai, Claude Code, Cursor) directly over MCP OAuth — no CLI needed:
# MCP URL: http://127.0.0.1:5050/mcp/lead (or see http://127.0.0.1:5080/setup)
```

## Build & Test

```bash
dotnet build
dotnet test
```
