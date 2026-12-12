# Polson Engine

## About
Polson Engine is a standalone procedural drawing and animation engine designed for agents. It provides a sandboxed JavaScript engine 
with multiple safety constraints, a JavaScript SDK with raster and vector drawing and animation APIs and toolkits, 
and a Skia renderer which outputs image and video formats like `.webp` and `.svg` and `.mp4`. It is exposed to agents as a 
Code Mode MCP server with one main `ExecuteScript` tool, together with tools
for searching and reading the SDK reference, measuring and comparing images, and other tasks that agents need to reason about visual content
.

Multimodal agents draw and animate by reading the SDK documentation and writing code for the engine which then renders and returns the result which can be inspected visually by the agent.
Using a procedral engine allows a dual representation of visual artifacts for agents: the code is a compact, editable representation of the image or animation, and the rendered result is a visual representation of the code. This allows agents to reason about visual content in a symbolic way, and to 
make precise mutations and generate new content by modifying existing code. It also allows an easier way of maintainy stylistic consistency.


The engine does not depend on any embedded browser or GUI framework which allows it to be very lightweight and fast for rendrering.
SDK for drawing. cavas2D and Snap.svg API shapes were chosen because of just how much JavaScript code already exists for them, and how many agents are already familiar with them. The engine is designed to be used by agents, not humans, so it does not have a GUI or interactive features. It is designed to be used as a command-line tool or as a server that can be accessed over the network.

, and a command-line and HTTP server that runs scripts in a sandbox. It is

A JavaScript drawing engine, run as a command or served to an agent over the Model Context Protocol. A script draws
with a Snap.svg-style vector API (`Snap`), an HTML-canvas-style raster API (`createCanvas`), and toolkits built on them:
construction drawing (`Drawing`), logos (`Logo`), charts (`Chart`), scenes, meshes and characters (`Mesh`, `Face`,
`Character`), and motion (`Motion`, which writes animated WebP, MP4 with ffmpeg, and Synfig `.sif`). The engine renders
headlessly with Skia and returns PNG, WebP, JPEG, SVG or print PDF.

It is the drawing half of the Polson studio, without the studio: no cloud services, no design manuals, no workflows.


## Features

* canvas2D-compatible  raster drawing API
* Snap.svg-style vector drawing API
* Animation API based on SynfigStudio and EffectCraft
* Drawing, Logo, Chart, Mesh, Face, Character and Motion toolkits
* Skia renderer supports PNG, WebP, JPEG, SVG or print PDF output
* Code Mode MCP server for agent access
## Running it

One executable per platform, with nothing to install:

```
polson-engine eval drawing.js --format png --img drawing.png
polson-engine server --project-dir ./work            # MCP over stdio
polson-engine server --http --port 5100 --project-dir ./work
```

For an MCP host such as Claude Code, in its `.mcp.json`:

```json
{ "mcpServers": { "polson": { "command": "/path/to/polson-engine", "args": ["server", "--project-dir", "/path/to/work"] } } }
```

The server's tools are `ExecuteScript`, `RenderSvg`, `InspectScript`, `MeasureSvgPath`, `CompareImages`, `ScanText`,
`History`, `Recall`, `Search` and `ReadDoc`. `Search` and `ReadDoc` serve the SDK reference that is built in, so an agent
needs nothing but the server: `ReadDoc('polson://sdk/index')` is the map.

## Settings

`appsettings.json` beside the executable, if present; `appsettings.example.json` lists the keys. A blank value is unset.

- `Server:DefaultTimeoutSeconds`: the script limit (30 s; `--timeout` overrides).
- `Server:HttpPort`: the port for `--http` (`--port` overrides).
- `Tools:FFmpeg`, `Tools:Potrace`, `Tools:Blender`: paths to optional tools. Each is otherwise looked for on `PATH`, and
  a call that needs a missing one refuses and says what to install. None is bundled: ffmpeg's usual builds and potrace
  are GPL programs run as separate processes.
- `Poses:Library`, `Characters:Stock`: folders of pose clips and stock bodies for `Character`, which this package does
  not include.

Text is set in the fonts installed on the machine; a family that is missing falls back to the platform default.

## The sandbox

A script is untrusted code, and the engine treats it so whoever wrote it:

- no `eval`, no `new Function`, no reflection, and no member of any .NET library object it is handed: only the SDK's own
  members, and plain values such as colours and points;
- a time limit (30 s), a statement limit (2,000,000), a recursion limit (100) and a regular-expression timeout;
- no raster larger than 32,767 pixels a side or 268,435,456 pixels in all;
- no external reference in SVG: an image or `<use>` href to a file or a URL is not fetched. A picture goes into a
  document as an object (`paper.image(bitmap, ...)`), inlined as a data URI;
- under `server`, every file a script or a tool names is resolved inside `--project-dir` (the working directory when it
  is not given), and a path outside it is refused.

`eval` runs your own script with your own file access: it has no project directory, so it contains nothing.

These limits are per script. A script that makes many large rasters is bounded by the time limit rather than by a
memory budget, so a server open to untrusted callers should run under an operating-system memory limit too. The HTTP
transport has no authentication. It listens on localhost, answers only a loopback `Host` header, and grants CORS only to
loopback origins, so a web page cannot drive it; do not put it behind anything that exposes it beyond the machine.

## Licence

AGPL-3.0 (`LICENSE`). Running the engine as a separate program, from a shell or as an MCP server your harness talks to,
does not extend the licence to your code. If you pass the executable on, pass on the offer of its source; if you modify
it and let others use it over a network, publish your changes. Linking its libraries into your own program makes the
combination a work based on the engine. The third-party works it contains, and their licences, are in
`THIRD-PARTY-NOTICES.md`, `licenses/` and `notices/`.
