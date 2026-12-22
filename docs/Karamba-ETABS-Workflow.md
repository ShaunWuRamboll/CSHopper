# Workflow: parametric geometry → Karamba3D → ETABS

The standard CSHopper pipeline for a structural proof of concept: generate the geometry in a
script, analyse it in Karamba3D, then rebuild the *same* analysed model in ETABS and compare the
results. It was first used on the Jewel Changi-style gridshell roof
([`examples/JewelRoof.gh`](../examples/JewelRoof.gh)). In that model, ETABS 23 matched Karamba to
1e-9 mm over 2,214 nodes and gave the same total reaction, 47,856 kN.

```
[Geometry script] --members/supports/loads--> [Karamba script] --model--> [ETABS script] --report--> Panel
                                                                       runEtabs (Boolean toggle, default false)
```

| Step | Script | Reuse for a new project |
|---|---|---|
| 1. Geometry | [`examples/JewelRoof.cs`](../examples/JewelRoof.cs) | Write a new one; output lines, support points and load surfaces. |
| 2. Karamba model | [`examples/JewelRoofKaramba.cs`](../examples/JewelRoofKaramba.cs) | Copy and adapt the sections, supports and loads. Keep the unit handling as it is. |
| 3. ETABS transfer and comparison | [`templates/KarambaToEtabs.cs`](../templates/KarambaToEtabs.cs) | Copy into the project scripts folder and adapt only if the model uses unsupported features. It reads model data from the Karamba output. Set `modelPath` per project. |

## Prerequisites

- Rhino 8 with Grasshopper, the CSHopper component, and Karamba3D 3.x with a licence. Without the
  pro licence, large models are refused.
- ETABS installed. The default path is `C:\Program Files\Computers and Structures\ETABS 23\ETABS.exe`;
  set the `etabsExe` input for any other version.
- The **Geometry Gym ETABS plug-in** (ggRhinoETABS) installed. When Rhino starts it loads
  `ETABSv1.dll`, which the ETABS script compiles against. CSHopper references every loaded plug-in
  assembly (`ScriptCompiler.cs`). If the plug-in isn't loaded, `using ETABSv1;` fails to compile.

## Units (the most common source of error)

- Use the same length unit in the Rhino document and in Karamba (Karamba3D menu → Physical Units →
  Geometry Input Units, or `UnitLength` in `karamba.ini`). **mm** is used for both.
- Karamba's chosen length unit is also its **internal base unit**: with mm, E is in kN/mm²,
  displacements are in mm and mass is in t. Never hard-code a unit. Convert with
  `Karamba.Utilities.UnitsConversionFactory.Conv()` (`m()`, `kN_m2()`, `kg()`, ... `.toUnit(x)`)
  and read `conv.base_length.unit`.
- Karamba cross-section factories such as `CircularHollow` take cm whatever the length unit is.
- The ETABS model is always built in kN, m, °C.

## What the ETABS script transfers

- Nodes, beam elements, supports (global DOF restraints) and nodal point loads (forces and
  moments) of load case **LC0**.
- The vertical component of LC0's gravity, as the load pattern's self-weight multiplier.
- Cross-sections as ETABS **general sections**, using Karamba's exact A, shear areas, I and J.
  ETABS local axis 3 is mapped to Karamba local z. The material is isotropic: E, ν (from G),
  unit weight and α.

**Not transferred yet** (extend the copied `KarambaToEtabs.cs` when a project needs them):

- Shells and other non-beam elements. The script warns and skips them.
- Load cases other than LC0, line, area and element loads, and load combinations.
- Beam end releases and joints, eccentricities, and beam orientation. Orientation is harmless
  for CHS, but must be added for I and box sections.
- Supports with a local coordinate system, loads in local coordinates, and non-isotropic
  materials. The script throws an error for these.

## Running it

1. Wire the Karamba `model` output into the ETABS script's `model` input. Then wire a Boolean
   toggle into `run` and a panel to `report`. The Jewel Roof definition ships with the
   template source embedded and wired up. For live editing, point the ETABS component at
   your local copy of `templates/KarambaToEtabs.cs`.
2. Leave `run` set to false while editing geometry. Set it to true to build, analyse and compare.
   On the Jewel roof (2,214 nodes, 6,478 members) this took about 65 s: 23 s to start ETABS, 40 s
   to build the model, and the rest to analyse.
3. ETABS is started by the script and reused for later runs. **It never attaches to an ETABS
   session you opened yourself**, because `InitializeNewModel` would wipe that model.
4. The `.edb` model is saved to `modelPath`, or `%TEMP%\CSHopper\Karamba_ETABS.edb` if it's empty.
   You can open it in ETABS for design checks.
5. Save the `.gh` with the toggle off, so opening the file doesn't launch ETABS.

The report compares the maximum |displacement|, Uz at the Karamba max node, the total vertical
reaction, and the maximum and RMS nodal displacement difference. When the inputs are identical,
expect differences under 0.1%. Larger differences usually mean a unit, shear-area or
section-axis mapping problem.

## Possible next steps

- Compare member forces: ETABS `Results.FrameForce` against Karamba beam forces.
- Transfer more load cases and combinations, then run ETABS steel design.
- For very large models (more than about 20k members), add objects in bulk through ETABS
  `DatabaseTables` instead of one API call per object.
