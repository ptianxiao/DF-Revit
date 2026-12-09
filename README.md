# DF Revit Bridge

A Revit 2026.5 add-in that runs a local server inside Revit, so AI clients, the DF-TBR three.js app and
Rhino can all work with the open model.

```
Claude Code / Desktop ── MCP over HTTP ──  POST localhost:48884/mcp ─┐
                                                                     ├─ same tools ─ Revit API thread
DF-TBR (three.js)     ── WebSocket ──────  ws://localhost:48884/bridge ┤
                      <─ selection, view and model changes, pushed     │
Rhino (Velocity)      ── WebSocket ──  ws://localhost:48884/bridge?role=rhino ┘
```

MCP is the door for AI clients. The browser app uses the WebSocket, because it needs pushed events and
geometry too large to pass through a model's context. An AI client can still reach the app: `app_call`
runs methods the app registers, and `send_geometry_to_app` sends geometry straight to it.

## Install

Needs the .NET 10 SDK: **Revit 2026.5 runs on .NET 10**, not the .NET 8 of earlier 2026 releases.

```powershell
./scripts/install.ps1
```

Where policy allows only signed PowerShell scripts, `node scripts/install.mjs` does the same. It finds
`dotnet` through `DOTNET_ROOT`, then `%USERPROFILE%\dotnet` (the SDK's zip, unzipped there, needs no
installer or admin rights), then the PATH.

Close Revit first when reinstalling, since it holds the DLLs open. A running Revit notices a new manifest
and offers to load it straight away, so the first install takes effect without a restart. The add-in is
unsigned, so Revit asks once; choose **Always Load**. If it fails to start, see
`%LOCALAPPDATA%\DFRevit\bridge.log`.

`.mcp.json` registers the server for Claude Code in this folder. For another client, the URL is
`http://localhost:48884/mcp`.

Claude Desktop starts only local (stdio) servers from its config, so `scripts/mcp-stdio.mjs` relays
stdin to that URL (Node 18 or later, no dependencies). Add it under `mcpServers` in
`claude_desktop_config.json` and restart Claude Desktop:

```json
"revit": { "command": "C:/Program Files/nodejs/node.exe", "args": ["C:/path/to/DF-Revit/scripts/mcp-stdio.mjs"] }
```

If Revit is not running when Claude Desktop starts, the relay answers with no tools, then tells Claude
Desktop to reload them once the add-in answers.

## Tools

| Tool | Does | AI | App |
|---|---|---|---|
| `revit_status` | Document, view, shared coordinates, connected apps | yes | yes |
| `list_categories`, `query_elements`, `get_element` | Read the model; `get_element` gives every parameter | yes | yes |
| `list_types` | Families and their types, loadable and system, by category | yes | yes |
| `list_styles` | Line styles, filled region types, text types, dimension types | yes | yes |
| `list_views` | Views (type, scale, level, template, sheet) and sheets (with their views) | yes | yes |
| `run_code` | Runs a C# method body on Revit's thread, read-only, or with `write` in one committed transaction (see below) | yes | no |
| `design_options` | The option being edited (also in `revit_status`), and every option set with its options | yes | yes |
| `set_design_option` | Switches the option being edited, or back to the Main Model (see below) | yes | yes |
| `activate_view` | Opens a view or sheet by id or name | yes | yes |
| `get_selection`, `select_elements` | Read or change Revit's selection | yes | yes |
| `export_geometry` | Meshes by category, paged | no | yes |
| `send_geometry_to_app` | Pushes meshes to the app; returns a summary | yes | yes |
| `app_call` | Runs a method the app registered | yes | yes |
| `set_parameter` | Changes a parameter, undoably. Only with `DFREVIT_ALLOW_WRITES=1` | yes | yes |

The Revit API reads the design option being edited but cannot set it, so `set_design_option` picks it in the
Design Options box on the status bar: Windows UI Automation finds the box as a control, by its items
matching the options the API lists (each set's name heads its options, so a repeated option name is told
apart by the heading above it), and the item selected with UI Automation, never by screen position or the
mouse. Only a switch `GetActiveDesignOptionId` then confirms is reported as done; in a large model Revit
takes most of a minute to switch, as it does by hand, so the call can take that long. Names are matched exactly as option set plus
option; a name that repeats or matches nothing returns candidates and switches nothing. If the box cannot be
found (hidden, or another Revit version or language) it says so and does nothing else.

`run_code` is the way in for reads the other tools do not cover. The code is compiled with Roslyn 4.6.0, the
version Rhino 8 ships, so Rhino.Inside.Revit and this add-in share one copy in Revit's process. It runs inside a
transaction (in a transaction group) that is always rolled back, so it may change the model to try something out
and nothing is kept. The code must not start transactions of its own: Revit refuses them while the bridge's is
open (a `SubTransaction` works). The code used to run in a bare transaction group and open its own transactions;
one left open when the group was rolled back broke Revit's undo and crashed Revit, which the bridge's own
transaction now rules out. When Revit runs with `DFREVIT_ALLOW_WRITES=1`, a call that gives `write` (a short name for the
change) runs the code in one transaction of that name, "DF Bridge: <name>", which is committed: its changes are kept
as one step Revit's Undo takes back, and the code must not start transactions of its own. Without the setting,
`write` is refused. Only a local program calling MCP may run it: it is not listed to browser pages (requests with
an Origin) nor callable over the WebSocket. The first call takes about half a minute while Roslyn loads; later
calls take well under a second.

## Connecting the app

Copy `client/revitBridge.ts` into the app; its header shows the use. Geometry follows the layer shape of
the app's `scripts/upload-reference.mjs`: metres, z up, internal coordinates by default, where the project's
Rhino models sit (`coordinates: "shared"` asks for shared). Each layer also has `elements`,
the index run of each Revit element, so a picked triangle leads back to its element id.

## Connecting Rhino

The Velocity plugin's `VelocityRevit` command (Velocity repository, `plugins/rhino`) pulls geometry with
`export_geometry` and follows the selection both ways. It connects with `?role=rhino`, so it is not an app:
`app_call` and `send_geometry_to_app` still reach only the browser tabs, whichever connected last.

## Settings

Environment variables, read when Revit starts:

| Variable | Default | |
|---|---|---|
| `DFREVIT_PORT` | `48884` | Use a second port to run a second Revit alongside |
| `DFREVIT_ALLOW_WRITES` | off | `1` offers `set_parameter` and `run_code`'s `write`. Off keeps the model read-only |
| `DFREVIT_ORIGINS` | | Extra allowed web origins, comma separated |

## Security and confidentiality

- It listens on localhost, and browser pages are refused unless their origin is on the list in
  `src/DFRevit.Addin/App.cs`. There is no token, so any program running as this user can call it, including
  `run_code`, which runs any C# inside Revit. Its rollback keeps the model unchanged (unless writes are on and the
  call gives `write`), but the code can still do what any program can, such as reading files.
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

`tools/RevitSession` starts and ends Revit for an install-and-test cycle without a person at the keyboard:

```powershell
dotnet build tools/RevitSession -c Release
RevitSession close                  # ends every Revit 2026 WITHOUT SAVING: test models only
node scripts/install.mjs
RevitSession open <model.rvt>       # starts Revit on it and waits until the add-in reports it
RevitSession wait <model.rvt>       # the same for a Revit already started on it
```

Give a workshared model's local copy: Revit opened from the command line opens a central itself, without
making a local copy. It presses only the expected button of a few known dialogs, through UI Automation (Always
Load for this add-in, the local copy prompts, Opening Worksets, and notices with nothing but Close), and stops
at any other dialog with its text and buttons.
