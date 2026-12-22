# Copilot instructions for CSHopper

CSHopper is a Grasshopper (Rhino 8) component that live-compiles a `.cs` script file edited in
VS Code. Scripts follow the `GH_ScriptInstance` / `RunScript(...)` template. The inputs and outputs
are derived from the `RunScript` signature, so `ref` parameters become outputs. Every loaded Rhino
plug-in assembly (Karamba3D, `ETABSv1`, ...) is referenced automatically
(`src/CSHopper.Core/ScriptCompiler.cs`).

## Standard structural workflow

For a structural proof of concept, follow [docs/Karamba-ETABS-Workflow.md](../docs/Karamba-ETABS-Workflow.md):

1. A geometry script (e.g. `examples/JewelRoof.cs`).
2. A Karamba3D model script (template: `examples/JewelRoofKaramba.cs`).
3. `templates/KarambaToEtabs.cs`. It rebuilds an analysed beam-only Karamba model (load case
   LC0) in ETABS via the ETABS API and compares the results. Copy it for a project and adapt
   the load case or supported model features only when needed; do not write a new exporter
   from scratch. The ETABS API (`ETABSv1.dll`) comes from the Geometry Gym ETABS
   plug-in loaded in Rhino.

Rules that matter:

- Keep the Rhino document unit and the Karamba length unit the same (mm). Karamba's length unit
  is also its internal base unit, so convert with `Karamba.Utilities.UnitsConversionFactory.Conv()`.
  Never assume m. Karamba cross-section factories take cm.
- Never attach to a user-opened ETABS session. Start a dedicated instance with
  `Helper.CreateObject(exe)`. Gate the slow ETABS run behind a `run` toggle that is false by default.

## Driving Rhino from Copilot (Rhino MCP, port 10500)

- `run_csharp` is the most reliable tool. Inside it, access Karamba and ETABS types by reflection,
  and fully qualify Grasshopper types.
- A CSHopper component's compile errors are in the private `_compiled` field
  (`ScriptCompileResult.Errors`). Runtime messages are cleared on re-solve. To point a component
  at a file, call the private `SetScriptPath(path)` by reflection.
- If `get_viewport_image` returns blank frames, use `view.CaptureToBitmap(...)` instead.
- Start long Grasshopper solves (such as an ETABS run) with `doc.ScheduleSolution(...)` so the MCP
  call returns, then poll.

## Building

- `dotnet build src\CSHopper\CSHopper.csproj -c Debug` builds and deploys the plug-in. Close Rhino first.
- To run the TestHarness, set `$env:DOTNET_ROLL_FORWARD='Major'`.
