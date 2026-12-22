// Grasshopper Script Instance
// Proof-of-concept parametric model of a toroidal steel gridshell roof,
// inspired by Jewel Changi Airport (Singapore). Default dimensions are approximate, not survey data.
// All inputs are in metres; output geometry is scaled to the Rhino document's model units.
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
#endregion

public class Script_Instance : GH_ScriptInstance
{
    // length/width: plan extents of the elliptical footprint (m).
    // oculusRadius, oculusOffsetX/Y: the "Rain Vortex" opening (m).
    // eaveHeight, crownHeight, oculusHeight: roof profile heights (m).
    // crownPosition: normalised radial position (0 = oculus, 1 = perimeter) of the highest ring.
    // ribs, rings: grid density. ringBias > 0 concentrates rings near the oculus.
    // gridType: 0 = quad + alternating diagonals, 1 = lamella (staggered triangles), 2 = diagrid.
    // massPerMetre: assumed average steel section mass (kg/m) for a tonnage estimate.
    private void RunScript(
        double length, double width,
        double oculusRadius, double oculusOffsetX, double oculusOffsetY,
        double eaveHeight, double crownHeight, double oculusHeight, double crownPosition,
        int ribs, int rings, double ringBias, int gridType, double massPerMetre,
        ref List<Point3d> nodes, ref List<Line> ringMembers, ref List<Line> ribMembers, ref List<Line> diagonalMembers,
        ref Mesh glass, ref List<Point3d> supports, ref Curve oculusRing, ref Curve perimeterRing, ref string info)
    {
        double a = Math.Max(length, 1.0) / 2.0;
        double b = Math.Max(width, 1.0) / 2.0;
        int nU = Math.Max(ribs, 6);
        int nV = Math.Max(rings, 2);
        bool staggered = gridType == 1 || gridType == 2;
        if (staggered) nV += nV % 2;
        double tc = Math.Min(Math.Max(crownPosition, 0.05), 0.95);
        double rO = Math.Min(Math.Max(oculusRadius, 0.5), 0.8 * Math.Min(a, b));

        Func<double, double> heightAt = t => t <= tc
            ? oculusHeight + (crownHeight - oculusHeight) * Math.Sin(0.5 * Math.PI * t / tc)
            : eaveHeight + (crownHeight - eaveHeight) * Math.Cos(0.5 * Math.PI * (t - tc) / (1.0 - tc));

        Func<int, double> ringT = i =>
        {
            double s = (double)i / nV;
            return ringBias > 1e-6 ? (Math.Pow(1.0 + ringBias, s) - 1.0) / ringBias : s;
        };

        // Plan position blends from the oculus circle (t = 0) to the elliptical perimeter (t = 1).
        Func<double, double, Point3d> pointAt = (theta, t) =>
        {
            double ix = oculusOffsetX + rO * Math.Cos(theta), iy = oculusOffsetY + rO * Math.Sin(theta);
            double ox = a * Math.Cos(theta), oy = b * Math.Sin(theta);
            return new Point3d(ix + (ox - ix) * t, iy + (oy - iy) * t, heightAt(t));
        };

        // Lamella and diagrid stagger every other ring by half a bay.
        var grid = new Point3d[nV + 1, nU];
        for (int i = 0; i <= nV; i++)
        {
            double t = ringT(i);
            double shift = staggered && i % 2 == 1 ? 0.5 : 0.0;
            for (int j = 0; j < nU; j++)
                grid[i, j] = pointAt(2.0 * Math.PI * (j + shift) / nU, t);
        }

        Func<int, int> wrap = j => ((j % nU) + nU) % nU;
        Func<int, int, int> vid = (i, j) => i * nU + wrap(j);

        var mesh = new Mesh();
        var nodeList = new List<Point3d>();
        for (int i = 0; i <= nV; i++)
            for (int j = 0; j < nU; j++)
            {
                mesh.Vertices.Add(grid[i, j]);
                nodeList.Add(grid[i, j]);
            }

        var ringLines = new List<Line>();
        var ribLines = new List<Line>();
        var diagLines = new List<Line>();

        for (int i = 0; i <= nV; i++)
        {
            if (gridType == 2 && i != 0 && i != nV) continue;
            for (int j = 0; j < nU; j++)
                ringLines.Add(new Line(grid[i, j], grid[i, wrap(j + 1)]));
        }

        for (int i = 0; i < nV; i++)
        {
            for (int j = 0; j < nU; j++)
            {
                if (gridType == 0)
                {
                    ribLines.Add(new Line(grid[i, j], grid[i + 1, j]));
                    if ((i + j) % 2 == 0)
                    {
                        diagLines.Add(new Line(grid[i, j], grid[i + 1, wrap(j + 1)]));
                        mesh.Faces.AddFace(vid(i, j), vid(i, j + 1), vid(i + 1, j + 1));
                        mesh.Faces.AddFace(vid(i, j), vid(i + 1, j + 1), vid(i + 1, j));
                    }
                    else
                    {
                        diagLines.Add(new Line(grid[i, wrap(j + 1)], grid[i + 1, j]));
                        mesh.Faces.AddFace(vid(i, j), vid(i, j + 1), vid(i + 1, j));
                        mesh.Faces.AddFace(vid(i, j + 1), vid(i + 1, j + 1), vid(i + 1, j));
                    }
                }
                else
                {
                    // Even ring node j sits between odd-ring nodes j-1 and j; odd ring node j between even nodes j and j+1.
                    int left = i % 2 == 0 ? j - 1 : j;
                    int right = i % 2 == 0 ? j : j + 1;
                    diagLines.Add(new Line(grid[i, j], grid[i + 1, wrap(left)]));
                    diagLines.Add(new Line(grid[i, j], grid[i + 1, wrap(right)]));
                    if (gridType == 1)
                    {
                        mesh.Faces.AddFace(vid(i, j), vid(i + 1, right), vid(i + 1, left));
                        mesh.Faces.AddFace(vid(i, j), vid(i, j + 1), vid(i + 1, right));
                    }
                }
            }
        }

        if (gridType == 2)
        {
            // Diamond panels between rings i-1 and i+1; edge half-diamonds become triangles.
            for (int i = 0; i <= nV; i++)
                for (int j = 0; j < nU; j++)
                {
                    int mid = i % 2 == 0 ? j : j + 1;
                    if (i == 0)
                        mesh.Faces.AddFace(vid(i, j), vid(i, j + 1), vid(i + 1, mid));
                    else if (i == nV)
                        mesh.Faces.AddFace(vid(i, j), vid(i - 1, mid), vid(i, j + 1));
                    else
                        mesh.Faces.AddFace(vid(i, j), vid(i - 1, mid), vid(i, j + 1), vid(i + 1, mid));
                }
        }

        mesh.Normals.ComputeNormals();
        mesh.Compact();

        var supportPts = new List<Point3d>();
        var oculusPts = new List<Point3d>();
        var perimeterPts = new List<Point3d>();
        for (int j = 0; j <= nU; j++)
        {
            if (j < nU) supportPts.Add(grid[nV, j]);
            oculusPts.Add(grid[0, wrap(j)]);
            perimeterPts.Add(grid[nV, wrap(j)]);
        }

        var allMembers = ringLines.Concat(ribLines).Concat(diagLines).ToList();
        double totalLength = allMembers.Sum(l => l.Length);
        double minLen = allMembers.Min(l => l.Length);
        double maxLen = allMembers.Max(l => l.Length);
        var areaProps = AreaMassProperties.Compute(mesh);
        double glassArea = areaProps != null ? areaProps.Area : 0.0;

        // Inputs and statistics are in metres; output geometry is scaled to the Rhino document's units.
        var docUnits = RhinoDocument != null ? RhinoDocument.ModelUnitSystem : UnitSystem.Meters;
        double unitScale = RhinoMath.UnitScale(UnitSystem.Meters, docUnits);
        var toDoc = Transform.Scale(Point3d.Origin, unitScale);
        Func<Point3d, Point3d> scalePt = p => { p.Transform(toDoc); return p; };
        Func<Line, Line> scaleLine = l => { l.Transform(toDoc); return l; };
        mesh.Transform(toDoc);
        var oculusCrv = new PolylineCurve(oculusPts);
        var perimeterCrv = new PolylineCurve(perimeterPts);
        oculusCrv.Transform(toDoc);
        perimeterCrv.Transform(toDoc);

        nodes = nodeList.Select(scalePt).ToList();
        ringMembers = ringLines.Select(scaleLine).ToList();
        ribMembers = ribLines.Select(scaleLine).ToList();
        diagonalMembers = diagLines.Select(scaleLine).ToList();
        glass = mesh;
        supports = supportPts.Select(scalePt).ToList();
        oculusRing = oculusCrv;
        perimeterRing = perimeterCrv;
        info = string.Join(Environment.NewLine, new[]
        {
            string.Format("Units: inputs/stats in m; geometry scaled x{0:G6} to document units ({1})", unitScale, docUnits),
            "Grid type: " + (gridType == 0 ? "Quad + diagonal" : gridType == 1 ? "Lamella" : "Diagrid"),
            string.Format("Nodes: {0}", nodeList.Count),
            string.Format("Members: {0} (rings {1}, ribs {2}, diagonals {3})", allMembers.Count, ringLines.Count, ribLines.Count, diagLines.Count),
            string.Format("Member length: min {0:F2} m, max {1:F2} m, total {2:F0} m", minLen, maxLen, totalLength),
            string.Format("Glass panels: {0}, area {1:F0} m2", mesh.Faces.Count, glassArea),
            string.Format("Steel estimate: {0:F0} t @ {1:F0} kg/m", totalLength * massPerMetre / 1000.0, massPerMetre),
            string.Format("Perimeter supports: {0}", supportPts.Count)
        });
    }
}
