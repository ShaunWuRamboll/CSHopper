// Grasshopper Script Instance
// Rebuilds an analysed Karamba3D model in ETABS through the ETABS API, runs a
// linear static analysis with identical input and compares nodal displacements and reactions with Karamba.
// Everything is taken from the Karamba model itself: node coordinates, beam connectivity, cross-section
// properties (A, shear areas, I, J as general sections), material (E, G, specific weight, alpha), support
// conditions, nodal point loads and the gravity (self-weight) factor of load case LC0.
// Requires ETABS (API v2, ETABSv1.dll loaded in Rhino, e.g. via the Geometry Gym ETABS plug-in) and Karamba3D.
// ETABS is started on demand and reused for later runs; an ETABS session the user opened is never touched.
#region Usings
using System;
using System.IO;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;

using Rhino;
using Rhino.Geometry;

using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

using ETABSv1;
using Karamba.CrossSections;
using Karamba.Elements;
using Karamba.Loads;
using Karamba.Materials;
using Karamba.Models;
using Karamba.Results;
#endregion

public class Script_Instance : GH_ScriptInstance
{
    // model: analysed Karamba model. run: true to build and analyse in ETABS (slow: leave off while editing).
    // etabsExe: path to ETABS.exe (empty = ETABS 23 default). modelPath: .edb to save (empty = %TEMP%\CSHopper).
    private void RunScript(
        object model, bool run, string etabsExe, string modelPath,
        ref List<Point3d> nodes, ref List<Vector3d> karambaDisp, ref List<Vector3d> etabsDisp,
        ref List<double> difference, ref double etabsMaxDisplacement, ref double maxDifference, ref string report)
    {
        var km = model as Model;
        if (km == null && model is Karamba.GHopper.Models.GH_Model) km = ((Karamba.GHopper.Models.GH_Model)model).Value;
        if (km == null)
        {
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Connect an analysed Karamba model.");
            return;
        }
        if (!run)
        {
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Set run = true to build and analyse the model in ETABS.");
            return;
        }

        const string lc = "LC0";
        var conv = Karamba.Utilities.UnitsConversionFactory.Conv();
        Func<double, double> toM = v => conv.m().toUnit(v);
        var docUnits = RhinoDocument != null ? RhinoDocument.ModelUnitSystem : UnitSystem.Meters;
        double mToDoc = RhinoMath.UnitScale(UnitSystem.Meters, docUnits);

        var beams = km.elems.OfType<ModelBeam>().ToList();
        if (beams.Count != km.elems.Count)
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Only beam elements are transferred; other elements are ignored.");
        GravityLoad gravity;
        km.gravities.TryGetValue(lc, out gravity);
        double swFactor = gravity != null ? -gravity.force.Z : 0.0;
        if (gravity != null && (Math.Abs(gravity.force.X) > 1e-9 || Math.Abs(gravity.force.Y) > 1e-9))
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Only the vertical gravity component is transferred.");

        var timer = Stopwatch.StartNew();
        var log = new List<string>();
        var sap = GetEtabs(string.IsNullOrWhiteSpace(etabsExe)
            ? @"C:\Program Files\Computers and Structures\ETABS 23\ETABS.exe" : etabsExe);
        log.Add(string.Format("ETABS ready: {0:F1} s", timer.Elapsed.TotalSeconds));

        Check(sap.InitializeNewModel(eUnits.kN_m_C), "InitializeNewModel");
        Check(sap.File.NewBlank(), "NewBlank");

        // One storey spanning the whole roof; no diaphragms, so storeys don't affect the analysis.
        double zMin = km.nodes.Min(n => toM(n.pos.Z)), zMax = km.nodes.Max(n => toM(n.pos.Z));
        string[] storyNames = { "Roof" };
        double[] storyHeights = { Math.Max(zMax - zMin, 1.0) + 1.0 };
        bool[] isMaster = { true }, splice = { false };
        string[] similar = { "None" };
        double[] spliceHeight = { 0.0 };
        int[] colors = { 0 };
        Check(sap.Story.SetStories_2(zMin, 1, ref storyNames, ref storyHeights, ref isMaster, ref similar, ref splice, ref spliceHeight, ref colors), "SetStories_2");

        // Materials and general sections with Karamba's exact properties (converted to kN, m).
        var sectionNames = new Dictionary<CroSec, string>();
        var materialNames = new Dictionary<string, string>();
        foreach (var cs in beams.Select(b => b.crosec).Distinct())
        {
            var beamCs = cs as CroSec_Beam;
            if (beamCs == null) throw new Exception("Unsupported cross-section type: " + cs.GetType().Name);
            var mat = cs.material as FemMaterial_Isotrop;
            if (mat == null) throw new Exception("Only isotropic materials are supported (" + cs.name + ").");
            string matName;
            if (!materialNames.TryGetValue(mat.name, out matName))
            {
                matName = "K_" + mat.name;
                double e = conv.kN_m2().toUnit(mat.E()), g = conv.kN_m2().toUnit(mat.G12());
                Check(sap.PropMaterial.SetMaterial(matName, eMatType.Steel), "SetMaterial");
                Check(sap.PropMaterial.SetMPIsotropic(matName, e, e / (2.0 * g) - 1.0, mat.alphaT()), "SetMPIsotropic");
                Check(sap.PropMaterial.SetWeightAndMass(matName, 1, conv.kN_m3().toUnit(mat.gamma())), "SetWeightAndMass");
                materialNames[mat.name] = matName;
            }
            string secName = "K_" + sectionNames.Count + "_" + cs.name;
            // Depth/width only affect ETABS display; stiffness comes from the explicit properties below.
            double d = toM(2.0 * beamCs.Iyy / Math.Abs(beamCs.Wely_z_pos));
            double a = conv.m2().toUnit(beamCs.A);
            double ay = conv.m2().toUnit(beamCs.Ay), az = conv.m2().toUnit(beamCs.Az);
            double iyy = conv.m4().toUnit(beamCs.Iyy), izz = conv.m4().toUnit(beamCs.Izz), it = conv.m4().toUnit(beamCs.Ipp);
            double wy = conv.m3().toUnit(Math.Abs(beamCs.Wely_z_pos)), wz = conv.m3().toUnit(Math.Abs(beamCs.Welz_y_neg));
            double zy = conv.m3().toUnit(beamCs.Wply), zz = conv.m3().toUnit(beamCs.Wplz);
            // ETABS local 3 = Karamba local z (strong-axis bending about local y = I33 in ETABS).
            Check(sap.PropFrame.SetGeneral(secName, matName, d, d, a, az, ay, it, izz, iyy, wz, wy, zz, zy,
                Math.Sqrt(izz / a), Math.Sqrt(iyy / a), -1, "From Karamba " + cs.name, ""), "SetGeneral " + secName);
            sectionNames[cs] = secName;
        }
        log.Add(string.Format("Sections: {0}, materials: {1}", sectionNames.Count, materialNames.Count));

        var pointNames = new string[km.nodes.Count];
        for (int i = 0; i < km.nodes.Count; i++)
        {
            var p = km.nodes[i].pos;
            string name = "";
            Check(sap.PointObj.AddCartesian(toM(p.X), toM(p.Y), toM(p.Z), ref name, "N" + i, "Global", true, 0), "AddCartesian");
            pointNames[i] = name;
        }
        for (int i = 0; i < beams.Count; i++)
        {
            var b = beams[i];
            string name = "";
            Check(sap.FrameObj.AddByPoint(pointNames[b.node_inds[0]], pointNames[b.node_inds[1]], ref name, sectionNames[b.crosec], "B" + i), "AddByPoint");
        }
        log.Add(string.Format("Geometry: {0} points, {1} frames ({2:F1} s)", pointNames.Length, beams.Count, timer.Elapsed.TotalSeconds));

        foreach (var s in km.supports)
        {
            if (s.hasLocalCoosys) throw new Exception("Supports with a local coordinate system are not supported.");
            var restraint = s.Condition.Take(6).ToArray();
            Check(sap.PointObj.SetRestraint(pointNames[s.node_ind], ref restraint), "SetRestraint");
        }

        Check(sap.LoadPatterns.Add(lc, eLoadPatternType.Dead, swFactor, true), "LoadPatterns.Add");
        int pointLoads = 0;
        foreach (var pl in km.ploads.Where(l => l.LcName == lc))
        {
            if (pl.local) throw new Exception("Point loads in local coordinates are not supported.");
            double[] f =
            {
                conv.kN().toUnit(pl.force.X), conv.kN().toUnit(pl.force.Y), conv.kN().toUnit(pl.force.Z),
                conv.kNm().toUnit(pl.moment.X), conv.kNm().toUnit(pl.moment.Y), conv.kNm().toUnit(pl.moment.Z),
            };
            Check(sap.PointObj.SetLoadForce(pointNames[pl.node_ind], lc, ref f, false, "Global"), "SetLoadForce");
            pointLoads++;
        }
        log.Add(string.Format("Supports: {0}, point loads: {1}, self-weight factor: {2}", km.supports.Count, pointLoads, swFactor));

        string path = string.IsNullOrWhiteSpace(modelPath)
            ? Path.Combine(Path.GetTempPath(), "CSHopper", "Karamba_ETABS.edb") : modelPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        Check(sap.File.Save(path), "Save");
        Check(sap.Analyze.SetRunCaseFlag("", false, true), "SetRunCaseFlag(all)");
        Check(sap.Analyze.SetRunCaseFlag(lc, true, false), "SetRunCaseFlag(" + lc + ")");
        Check(sap.Analyze.RunAnalysis(), "RunAnalysis");
        log.Add(string.Format("Analysed: {0:F1} s total", timer.Elapsed.TotalSeconds));

        Check(sap.Results.Setup.DeselectAllCasesAndCombosForOutput(), "DeselectAll");
        Check(sap.Results.Setup.SetCaseSelectedForOutput(lc, true), "SetCaseSelectedForOutput");
        int count = 0;
        string[] obj = null, elm = null, cases = null, stepType = null;
        double[] stepNum = null, u1 = null, u2 = null, u3 = null, r1 = null, r2 = null, r3 = null;
        Check(sap.Results.JointDispl("All", eItemTypeElm.GroupElm, ref count, ref obj, ref elm, ref cases, ref stepType,
            ref stepNum, ref u1, ref u2, ref u3, ref r1, ref r2, ref r3), "JointDispl");
        var etabsByName = new Dictionary<string, Vector3d>();
        for (int i = 0; i < count; i++) etabsByName[obj[i]] = new Vector3d(u1[i], u2[i], u3[i]) * 1000.0;

        string[] baseCases = null, baseStep = null;
        double[] baseNum = null, fx = null, fy = null, fz = null, mx = null, my = null, mz = null;
        double gx = 0, gy = 0, gz = 0;
        Check(sap.Results.BaseReact(ref count, ref baseCases, ref baseStep, ref baseNum, ref fx, ref fy, ref fz,
            ref mx, ref my, ref mz, ref gx, ref gy, ref gz), "BaseReact");
        double etabsReaction = count > 0 ? fz[0] : double.NaN;

        // Karamba results for the same load case, in mm.
        var kDisp = KarambaDisplacements(km, lc, conv);
        double karambaReaction = KarambaVerticalReaction(km, lc, conv);

        nodes = km.nodes.Select(n => new Point3d(toM(n.pos.X) * mToDoc, toM(n.pos.Y) * mToDoc, toM(n.pos.Z) * mToDoc)).ToList();
        karambaDisp = kDisp;
        etabsDisp = pointNames.Select(n => { Vector3d v; return etabsByName.TryGetValue(n, out v) ? v : Vector3d.Unset; }).ToList();
        difference = new List<double>();
        for (int i = 0; i < kDisp.Count; i++)
            difference.Add(etabsDisp[i].IsValid ? (etabsDisp[i] - kDisp[i]).Length : double.NaN);

        var valid = difference.Where(d => !double.IsNaN(d)).ToList();
        double kMax = kDisp.Max(v => v.Length);
        etabsMaxDisplacement = etabsDisp.Where(v => v.IsValid).Select(v => v.Length).DefaultIfEmpty(double.NaN).Max();
        maxDifference = valid.DefaultIfEmpty(double.NaN).Max();
        double rms = valid.Count > 0 ? Math.Sqrt(valid.Sum(d => d * d) / valid.Count) : double.NaN;
        int kMaxNode = kDisp.FindIndex(v => v.Length == kMax);

        report = string.Join(Environment.NewLine, log.Concat(new[]
        {
            "",
            string.Format("Load case {0}: self-weight x{1} + {2} nodal loads", lc, swFactor, pointLoads),
            string.Format("{0,-26}{1,12}{2,12}{3,10}", "", "Karamba", "ETABS", "diff"),
            Row("Max |displacement| [mm]", kMax, etabsMaxDisplacement),
            Row("Uz at Karamba max node", kDisp[kMaxNode].Z, etabsDisp[kMaxNode].IsValid ? etabsDisp[kMaxNode].Z : double.NaN),
            Row("Vertical reaction [kN]", karambaReaction, etabsReaction),
            string.Format("Nodal |dK - dE|: max {0:F2} mm, RMS {1:F2} mm over {2} nodes", maxDifference, rms, valid.Count),
            "ETABS model: " + path,
        }));
    }

    private static cOAPI _etabs;
    private static string _etabsExe;

    // Starts (or reuses) an ETABS instance owned by this script.
    private cSapModel GetEtabs(string exe)
    {
        if (_etabs != null && _etabsExe == exe)
        {
            try
            {
                var existing = _etabs.SapModel;
                existing.GetModelIsLocked();
                return existing;
            }
            catch { _etabs = null; }
        }
        if (!File.Exists(exe)) throw new FileNotFoundException("ETABS.exe not found", exe);
        cHelper helper = new Helper();
        var etabs = helper.CreateObject(exe);
        Check(etabs.ApplicationStart(), "ApplicationStart");
        _etabs = etabs;
        _etabsExe = exe;
        return etabs.SapModel;
    }

    private static void Check(int ret, string call)
    {
        if (ret != 0) throw new Exception("ETABS API call failed: " + call + " (return " + ret + ")");
    }

    private static string Row(string label, double k, double e)
    {
        double pct = Math.Abs(k) > 1e-9 ? (e - k) / Math.Abs(k) * 100.0 : double.NaN;
        return string.Format("{0,-26}{1,12:F2}{2,12:F2}{3,9:F2}%", label, k, e, pct);
    }

    private static List<Vector3d> KarambaDisplacements(Model km, string lc, Karamba.Utilities.UnitsConversionFactory conv)
    {
        List<List<Karamba.Geometry.Vector3>> trans, rot;
        List<List<Karamba.Loads.Combination.LoadCase>> lcs;
        List<List<int>> lcInds;
        List<Karamba.Geometry.Point3> pos;
        var ids = Enumerable.Range(0, km.nodes.Count).ToList();
        NodeDisplacements.solve(km, lc, ids, out trans, out rot, out lcs, out lcInds, out pos);
        double toMm = conv.mm().toUnit(1.0);
        // trans is indexed [node][load-case result]; take the first result for the requested case.
        return trans.Select(t => new Vector3d(t[0].X, t[0].Y, t[0].Z) * toMm).ToList();
    }

    private static double KarambaVerticalReaction(Model km, string lc, Karamba.Utilities.UnitsConversionFactory conv)
    {
        IEnumerable<Karamba.Geometry.Vector3> forces, moments;
        IEnumerable<Reaction.NodeReaction> reactions;
        var logger = new Karamba.Utilities.MessageLogger();
        Reaction.solve(km, lc, Enumerable.Empty<int>(), out forces, out moments, out reactions, logger);
        return forces.Sum(f => conv.kN().toUnit(f.Z));
    }
}
