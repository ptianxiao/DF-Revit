# DF Revit Bridge

A Revit 2026.5 add-in that runs a local server inside Revit, so AI clients and the DF-TBR three.js app
can both work with the open model.

```
Claude Code / Desktop ── MCP over HTTP ──  POST localhost:48884/mcp ─┐
                                                                     ├─ same tools ─ Revit API thread
DF-TBR (three.js)     ── WebSocket ──────  ws://localhost:48884/bridge ┘
                      <─ selection, view and model changes, pushed
```

MCP is the door for AI clients. The browser app uses the WebSocket, because it needs pushed events and
geometry too large to pass through a model's context. An AI client can still reach the app: `app_call`
runs methods the app registers, and `send_geometry_to_app` sends geometry straight to it.

## Install

Needs the .NET 10 SDK: **Revit 2026.5 runs on .NET 10**, not the .NET 8 of earlier 2026 releases.

```powershell
./scripts/install.ps1
```

Close Revit first when reinstalling, since it holds the DLLs open. A running Revit notices a new manifest
and offers to load it straight away, so the first install takes effect without a restart. The add-in is
unsigned, so Revit asks once; choose **Always Load**. If it fails to start, see
`%LOCALAPPDATA%\DFRevit\bridge.log`.

`.mcp.json` registers the server for Claude Code in this folder. For another client, the URL is
`http://localhost:48884/mcp`.

## Tools

| Tool | Does | AI | App |
|---|---|---|---|
| `revit_status` | Document, view, shared coordinates, connected apps | yes | yes |
| `list_categories`, `query_elements`, `get_element` | Read the model | yes | yes |
| `get_selection`, `select_elements` | Read or change Revit's selection | yes | yes |
| `export_geometry` | Meshes by category, paged | no | yes |
| `send_geometry_to_app` | Pushes meshes to the app; returns a summary | yes | yes |
| `app_call` | Runs a method the app registered | yes | yes |
| `set_parameter` | Changes a parameter, undoably. Only with `DFREVIT_ALLOW_WRITES=1` | yes | yes |

## Connecting the app

Copy `client/revitBridge.ts` into the app; its header shows the use. Geometry follows the layer shape of
the app's `scripts/upload-reference.mjs`: metres, z up, shared coordinates. Each layer also has `elements`,
the index run of each Revit element, so a picked triangle leads back to its element id.

## Settings

Environment variables, read when Revit starts:

| Variable | Default | |
|---|---|---|
| `DFREVIT_PORT` | `48884` | Use a second port to run a second Revit alongside |
| `DFREVIT_ALLOW_WRITES` | off | `1` offers `set_parameter`. Off keeps the model read-only |
| `DFREVIT_ORIGINS` | | Extra allowed web origins, comma separated |

## Security and confidentiality

- It listens on localhost, and browser pages are refused unless their origin is on the list in
  `src/DFRevit.Addin/App.cs`. There is no token, so any program running as this user can call it.
- What an AI client's tool calls return (names, parameters) goes to that client's model provider. Geometry
  is kept out: `export_geometry` is not offered over MCP. DF-TBR's rules limit what may leave the project;
  keep them in mind when pointing an AI client at a project model.

## Testing

```powershell
dotnet test tests/DFRevit.Bridge.Tests   # no Revit needed
node scripts/e2e.ts 48885                # needs a Revit with a model open on that port
```

`e2e.ts` changes Revit's selection, and a Comments value if writes are on. Run it against a scratch copy of
a sample model, in a second Revit started with `DFREVIT_PORT=48885`, not against a project model.
