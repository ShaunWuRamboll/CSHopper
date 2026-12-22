// Grasshopper Script Instance
// Proof-of-concept Karamba3D model of the JewelRoof.cs gridshell: CHS beams, perimeter supports,
// self-weight plus a uniform area load (glazing + services) lumped to nodes, first-order analysis.
// Geometry inputs are in Rhino document units and are converted to Karamba's length unit (karamba.ini
// UnitLength / Karamba3D menu), which Karamba also uses as its internal base and preview unit.
// Keep it matching the document units (e.g. both mm) so the Karamba previews line up.
// Requires Karamba3D 3.x loaded in Rhino (CSHopper references loaded plug-in assemblies).
#region Usings
using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;

using Rhino;
using Rhino.Geometry;

using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

using KarambaCommon;
using Karamba.CrossSections;
using Karamba.Elements;
using Karamba.Geometry;
using Karamba.Loads;
using Karamba.Models;
using Karamba.Supports;
#endregion

public class Script_Instance : GH_ScriptInstance
{
    // members: all roof members (wire ring, rib and diagonal outputs into this one input).
    // supports: support points. glass: cladding mesh whose faces carry the area load.
    // diameter, thickness: circular hollow section size (mm).
    // areaLoad: uniform downward load on the glass mesh (kN/m2), shared equally between face vertices.
    // fixedSupports: true = fixed, false = pinned.
    private void RunScript(
        List<Line> members, List<Point3d> supports, Mesh glass,
        double diameter, double thickness, double areaLoad, bool fixedSupports,
        ref object model, ref double maxDisplacement, ref double steelMass, ref List<Point3d> loadedNodes, ref string info)
    {
        if (members == null || members.Count == 0)
        {
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "No members supplied.");
            return;
        }

        var docUnits = RhinoDocument != null ? RhinoDocument.ModelUnitSystem : UnitSystem.Meters;
        double toM = RhinoMath.UnitScale(docUnits, UnitSystem.Meters);

        // Karamba's internal base length is its UnitLength setting (karamba.ini or the Karamba3D menu):
        // toolkit coordinates, displacements and mass are all expressed in that base, so convert in and out.
        var conv = Karamba.Utilities.UnitsConversionFactory.Conv();
        string karambaLength = conv.base_length.unit;
        var karambaUnits = new Dictionary<string, UnitSystem>(StringComparer.OrdinalIgnoreCase)
        {
            { "m", UnitSystem.Meters }, { "cm", UnitSystem.Centimeters }, { "mm", UnitSystem.Millimeters },
            { "ft", UnitSystem.Feet }, { "in", UnitSystem.Inches },
        };
        UnitSystem karambaUnit;
        if (!karambaUnits.TryGetValue(karambaLength ?? string.Empty, out karambaUnit))
        {
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Unsupported Karamba length unit '" + karambaLength + "'.");
            return;
        }
        if (karambaUnit != docUnits)
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, string.Format(
                "Karamba works in '{0}' but the Rhino document is in {1}; results are correct but Karamba previews will be scaled. Use matching units.",
                karambaLength, docUnits));
        double toK = RhinoMath.UnitScale(docUnits, karambaUnit);
        double mToK = RhinoMath.UnitScale(UnitSystem.Meters, karambaUnit);
        Func<Point3d, Point3> kp = p => new Point3(p.X * toK, p.Y * toK, p.Z * toK);

        var k3d = new Toolkit();
        var logger = new Karamba.Utilities.MessageLogger();

        double dCm = Math.Max(diameter, 10.0) / 10.0;
        double tCm = Math.Min(Math.Max(thickness, 1.0) / 10.0, dCm / 2.0);
        var crosec = k3d.CroSec.CircularHollow(dCm, tCm, null, "CHS", string.Format("CHS {0:F1}x{1:F1}", diameter, thickness));

        var lines = members.Where(l => l.IsValid && l.Length > RhinoMath.ZeroTolerance)
                           .Select(l => new Line3(kp(l.From), kp(l.To))).ToList();
        var ids = Enumerable.Repeat("roof", lines.Count).ToList();
        var crosecs = Enumerable.Repeat((CroSec)crosec, lines.Count).ToList();
        List<Point3> nodes;
        var beams = k3d.Part.LineToBeam(lines, ids, crosecs, logger, out nodes);

        var conditions = fixedSupports ? k3d.Support.SupportFixedConditions : k3d.Support.SupportHingedConditions;
        var supportList = (supports ?? new List<Point3d>()).Select(p => k3d.Support.Support(kp(p), conditions)).ToList();

        var loads = new List<Load> { k3d.Load.GravityLoad(new Vector3(0, 0, -1)) };
        var nodalForce = new Dictionary<int, double>();
        var meshNodes = new List<Point3d>();
        double loadedArea = 0.0;
        if (glass != null && areaLoad > 0.0)
        {
            var m = glass.DuplicateMesh();
            m.Transform(Transform.Scale(Point3d.Origin, toM));
            for (int f = 0; f < m.Faces.Count; f++)
            {
                var face = m.Faces[f];
                var pts = new List<Point3d> { m.Vertices[face.A], m.Vertices[face.B], m.Vertices[face.C] };
                var vi = new List<int> { face.A, face.B, face.C };
                if (face.IsQuad) { pts.Add(m.Vertices[face.D]); vi.Add(face.D); }
                double area = 0.5 * Vector3d.CrossProduct(pts[1] - pts[0], pts[2] - pts[0]).Length;
                if (face.IsQuad) area += 0.5 * Vector3d.CrossProduct(pts[2] - pts[0], pts[3] - pts[0]).Length;
                loadedArea += area;
                foreach (int v in vi)
                {
                    double share;
                    nodalForce.TryGetValue(v, out share);
                    nodalForce[v] = share + areaLoad * area / vi.Count;
                }
            }
            foreach (var kv in nodalForce)
            {
                Point3d p = m.Vertices[kv.Key];
                loads.Add(k3d.Load.PointLoad(new Point3(p.X * mToK, p.Y * mToK, p.Z * mToK), new Vector3(0, 0, -kv.Value)));
                meshNodes.Add(glass.Vertices[kv.Key]);
            }
        }

        string assembleInfo, assembleMsg;
        double mass;
        Point3 cog;
        bool runtimeWarning;
        var assembled = k3d.Model.AssembleModel(beams, supportList, loads,
            out assembleInfo, out mass, out cog, out assembleMsg, out runtimeWarning);

        IReadOnlyList<double> maxDisp = null, gravityForce, energy;
        string analysisWarning = null;
        var analysed = assembled;
        // Trial/free Karamba licences cap beam count; the native solver crashes instead of reporting it.
        var licence = Karamba.Licenses.License.licenseType();
        bool limitedLicence = licence == feb.LicenseType.lic_trial || licence == feb.LicenseType.lic_free;
        bool analysable = !limitedLicence || beams.Count <= TrialBeamLimit;
        if (analysable)
            analysed = k3d.Algorithms.AnalyzeThI(assembled, out maxDisp, out gravityForce, out energy, out analysisWarning);
        else
            Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, string.Format(
                "Not analysed: Karamba3D {0} licence allows {1} beams, model has {2}. The assembled model is still output.",
                licence, TrialBeamLimit, beams.Count));

        foreach (var msg in new[] { assembleMsg, analysisWarning }.Concat((logger.ErrorsAndWarnings() ?? string.Empty).Split('\n')))
            if (!string.IsNullOrWhiteSpace(msg))
                Component.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, msg.Trim());

        double dispMm = maxDisp != null && maxDisp.Count > 0
            ? maxDisp[0] * RhinoMath.UnitScale(karambaUnit, UnitSystem.Millimeters) : double.NaN;
        double massT = conv.kg().toUnit(mass) / 1000.0;

        model = new Karamba.GHopper.Models.GH_Model(analysed);
        maxDisplacement = dispMm;
        steelMass = massT;
        loadedNodes = meshNodes;
        double span = EstimateSpan(supports, toM);
        info = string.Join(Environment.NewLine, new[]
        {
            string.Format("Beams: {0}, nodes: {1}, supports: {2} ({3})", beams.Count, nodes.Count, supportList.Count, fixedSupports ? "fixed" : "pinned"),
            string.Format("Section: {0} (Karamba default steel)", crosec.name),
            string.Format("Loads: self-weight + {0:F2} kN/m2 on {1:F0} m2 = {2:F0} kN lumped to {3} nodes", areaLoad, loadedArea, nodalForce.Values.Sum(), nodalForce.Count),
            string.Format("Steel mass: {0:F0} t", massT),
            string.Format("Units: document {0}, Karamba '{1}'", docUnits, karambaLength),
            analysable ? string.Format("Max displacement (LC0): {0:F1} mm", dispMm) : string.Format("Not analysed (Karamba {0} licence, {1}-beam limit)", licence, TrialBeamLimit),
            dispMm > 0 && span > 0 ? string.Format("Deflection: span/{0:F0} (span = {1:F0} m, short plan dimension)", span * 1000.0 / dispMm, span) : "Deflection ratio: n/a",
        });
    }

    private const int TrialBeamLimit = 20;

    // Shortest plan dimension of the support ring, used as a rough span for the deflection ratio.
    private static double EstimateSpan(List<Point3d> supports, double toM)
    {
        if (supports == null || supports.Count < 2) return 0.0;
        var bb = new BoundingBox(supports);
        return Math.Min(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y) * toM;
    }
}
