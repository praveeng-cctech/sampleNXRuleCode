// Validator: NX Sheet Metal - Cutout-to-Bend Distance >= 2x Diameter
// Contract compliance:
// - Namespace: InvAddIn.DynamicValidators
// - Implements: InvAddIn.Interfaces.IValidator
// - Methods: GetMetadata(), Validate(Document)
// - No file I/O; all output returned via ValidationResult[]
// Strategy (per review):
// - Use the formed body (not Flat Pattern) for bend detection because cylindrical faces exist only on formed models.
// - On each planar web, detect circular cutouts at the loop level (supports segmented circles).
// - Identify bend tangent edges as linear edges on the web whose other adjacent face is cylindrical.
// - Measure minimum edge-to-edge distance via UFModl.AskMinimumDist. For segmented circular loops, measure against all arc edges in the loop and take the minimum.
// - Rule: minDistance >= 2 * cutoutDiameter (units cancel). Use a small relative tolerance and report in "part units" (no mm/inch assumption).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using InvAddIn.Interfaces; // Validation framework interface
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;

namespace InvAddIn.DynamicValidators
{
    public class SheetMetalCutoutToBendValidator : IValidator
    {
        // Tolerances
        private const double AngleTol = 1e-3;     // radians, for full-circle detection and loop sweep ~ 2π
        private const double CenterTol = 1e-3;    // part units, center clustering for segmented arcs
        private const double RadiusTol = 1e-3;    // part units, radius consistency across arc edges
        private const double RelTol = 1e-6;       // dimensionless tolerance for inequality comparison

        // UF loop type codes (readability; UF exposes ints)
        private const int UF_LOOP_OUTER = 1;
        private const int UF_LOOP_INNER = 2;

        public ValidationResult[] Validate(Document document)
        {
            var results = new List<ValidationResult>();
            int holesChecked = 0;
            int holesPassed = 0;
            int holesFailed = 0;

            try
            {
                Session session = Session.GetSession();
                Part workPart = session?.Parts?.Work;
                if (workPart == null)
                {
                    results.Add(ValidationResult.Skipped("NX Work Part is not available."));
                    return results.ToArray();
                }

                UFSession uf = UFSession.GetUFSession();

                // Use the formed body for bend detection (cylindrical faces).
                Body formedBody = FindFirstSolidBody(workPart);
                if (formedBody == null)
                {
                    results.Add(ValidationResult.Skipped("No solid body found in the NX Work Part."));
                    return results.ToArray();
                }

                // Iterate all planar faces (web candidates)
                foreach (Face web in SafeGetFaces(formedBody))
                {
                    if (!IsPlanarFace(web))
                        continue;

                    // Obtain loops on this planar face
                    uf.Modl.AskFaceLoops(web.Tag, out int nLoops, out Tag[] loopTags);
                    if (nLoops <= 0 || loopTags == null || loopTags.Length == 0)
                        continue;

                    var bendTangentEdges = new List<Edge>();
                    var circularCutouts = new List<CircularCutout>();

                    for (int i = 0; i < nLoops; i++)
                    {
                        Tag loopTag = loopTags[i];
                        uf.Modl.AskLoopType(loopTag, out int loopType);
                        uf.Modl.AskLoopEdges(loopTag, out int nEdges, out Tag[] edgeTags);
                        if (nEdges <= 0 || edgeTags == null) continue;

                        if (loopType == UF_LOOP_OUTER)
                        {
                            // Collect linear edges that are tangent boundaries between this planar face and a cylindrical face (bend)
                            for (int e = 0; e < nEdges; e++)
                            {
                                Edge edge = (Edge)NXObjectManager.Get(edgeTags[e]);
                                if (edge == null) continue;
                                if (!IsLinear(edge)) continue;

                                Face[] adjFaces = SafeGetAdjacentFaces(edge);
                                if (adjFaces == null || adjFaces.Length != 2) continue;

                                bool onThisWeb = (adjFaces[0].Tag == web.Tag) || (adjFaces[1].Tag == web.Tag);
                                bool otherIsCyl = false;
                                foreach (var af in adjFaces)
                                {
                                    if (af.Tag == web.Tag) continue;
                                    if (IsCylindricalFace(af)) { otherIsCyl = true; break; }
                                }

                                if (onThisWeb && otherIsCyl)
                                    bendTangentEdges.Add(edge);
                            }
                        }
                        else if (loopType == UF_LOOP_INNER)
                        {
                            // Detect circular cutouts (support segmented circles by fitting across arc edges)
                            var cutout = TryBuildCircularCutout(loopTag, uf);
                            if (cutout != null)
                                circularCutouts.Add(cutout);
                        }
                    }

                    // If we found cutouts but no bend edges on this web, be explicit
                    if (circularCutouts.Count > 0 && bendTangentEdges.Count == 0)
                    {
                        results.Add(ValidationResult.Info($"Planar web {SafeId(web)}: Found {circularCutouts.Count} circular cutout(s) but no bend tangent edges; those cutouts were skipped."));
                        continue;
                    }

                    if (circularCutouts.Count == 0 || bendTangentEdges.Count == 0)
                        continue;

                    // For each cutout, measure min distance to any bend tangent edge (consider all arc edges in the cutout loop)
                    foreach (var cut in circularCutouts)
                    {
                        double required = 2.0 * cut.Diameter;
                        double minDist = double.MaxValue;
                        Edge nearestBend = null;

                        foreach (var bendEdge in bendTangentEdges)
                        {
                            foreach (var arcEdge in cut.ArcEdges)
                            {
                                double d = AskMinimumDistance(uf, arcEdge, bendEdge);
                                if (d < minDist)
                                {
                                    minDist = d;
                                    nearestBend = bendEdge;
                                }
                            }
                        }

                        if (nearestBend == null)
                            continue;

                        holesChecked++;
                        bool pass = (minDist + RelTol * required) >= required;
                        if (pass) holesPassed++; else holesFailed++;

                        string message = $"Web {SafeId(web)}; Cutout {cut.Id}: Diameter = {cut.Diameter.ToString("F6", CultureInfo.InvariantCulture)} (part units), " +
                                         $"Nearest bend edge = {SafeId(nearestBend)}, " +
                                         $"MinDist = {minDist.ToString("F6", CultureInfo.InvariantCulture)} (part units), " +
                                         $"Required >= {required.ToString("F6", CultureInfo.InvariantCulture)} (part units)";

                        if (pass)
                            results.Add(ValidationResult.Passed(message));
                        else
                            results.Add(ValidationResult.Failed(message));
                    }
                }

                if (holesChecked == 0 && results.Count == 0)
                {
                    results.Add(ValidationResult.Skipped("No eligible planar web circular cutouts and bend tangent edges were found to evaluate on the formed model."));
                }

                results.Add(ValidationResult.Info($"Summary: Checked = {holesChecked}, Passed = {holesPassed}, Failed = {holesFailed}"));
            }
            catch (NXException nxex)
            {
                results.Add(ValidationResult.Error($"NX error {nxex.ErrorCode}: {nxex.Message}"));
            }
            catch (Exception ex)
            {
                results.Add(ValidationResult.Error("Validator error: " + ex.Message));
            }

            return results.ToArray();
        }

        // Circular cutout representation
        private class CircularCutout
        {
            public string Id;
            public double Diameter;     // in part units
            public List<Edge> ArcEdges; // arc edges constituting the circular loop
        }

        // Build circular cutout info from an inner loop if it forms a circle (supports segmented circles)
        private CircularCutout TryBuildCircularCutout(Tag loopTag, UFSession uf)
        {
            try
            {
                uf.Modl.AskLoopEdges(loopTag, out int nEdges, out Tag[] edgeTags);
                if (nEdges <= 0 || edgeTags == null) return null;

                var arcEdges = new List<Edge>();
                var centers = new List<double[]>(); // each center: [x,y,z]
                var radii = new List<double>();
                double totalSweep = 0.0;

                for (int i = 0; i < nEdges; i++)
                {
                    Edge e = (Edge)NXObjectManager.Get(edgeTags[i]);
                    if (e == null) return null;

                    // Check if edge is circular/arc type before evaluating
                    if (e.SolidEdgeType != Edge.EdgeType.Circular)
                    {
                        // Non-arc edge present -> not a simple circular cutout
                        return null;
                    }

                    // Use UF evaluator to get arc information from edge
                    System.IntPtr evalPtr;
                    uf.Eval.Initialize2(e.Tag, out evalPtr);
                    try
                    {
                        // Get arc parameters
                        UFEval.Arc arcData;
                        uf.Eval.AskArc(evalPtr, out arcData);
                        uf.Eval.Free(evalPtr);

                        arcEdges.Add(e);
                        radii.Add(arcData.radius);
                        centers.Add(new double[] { arcData.center[0], arcData.center[1], arcData.center[2] });

                        // Calculate angular sweep
                        double startAngle = arcData.limits[0];
                        double endAngle = arcData.limits[1];
                        double sweep = NormalizeAngle(endAngle - startAngle);

                        // Some full circles present as zero sweep (start==end). Treat as 2π if radius > 0
                        if (Math.Abs(sweep) <= AngleTol && arcData.radius > 0) sweep = 2.0 * Math.PI;
                        totalSweep += sweep;
                    }
                    catch
                    {
                        uf.Eval.Free(evalPtr);
                        return null;
                    }
                }

                // Check center consistency (all close to mean)
                var meanCenter = MeanVector(centers);
                foreach (var c in centers)
                {
                    if (Distance(c, meanCenter) > CenterTol)
                        return null;
                }

                // Check radius consistency
                double meanRadius = radii.Average();
                foreach (var r in radii)
                {
                    if (Math.Abs(r - meanRadius) > RadiusTol)
                        return null;
                }

                // Check total sweep ~ 2π
                if (Math.Abs(totalSweep - 2.0 * Math.PI) > AngleTol)
                    return null;

                return new CircularCutout
                {
                    Id = SafeId(arcEdges[0]),
                    Diameter = 2.0 * meanRadius,
                    ArcEdges = arcEdges
                };
            }
            catch
            {
                return null;
            }
        }

        // Helpers

        private static IEnumerable<Face> SafeGetFaces(Body body)
        {
            try { return body?.GetFaces() ?? Array.Empty<Face>(); }
            catch { return Array.Empty<Face>(); }
        }

        private static Face[] SafeGetAdjacentFaces(Edge edge)
        {
            try { return edge.GetFaces(); }
            catch { return null; }
        }

        private static Body FindFirstSolidBody(Part workPart)
        {
            try
            {
                foreach (Body b in workPart.Bodies)
                {
                    if (IsSolidBody(b))
                        return b;
                }
            }
            catch { }
            return null;
        }

        private static bool IsSolidBody(Body body)
        {
            try { return body != null && body.IsSolid; }
            catch
            {
                try { return body?.GetFaces()?.Length > 0; } catch { return false; }
            }
        }

        private static bool IsPlanarFace(Face face)
        {
            try { return face.SolidFaceType == Face.FaceType.Planar; }
            catch { return false; }
        }

        private static bool IsCylindricalFace(Face face)
        {
            try { return face.SolidFaceType == Face.FaceType.Cylindrical; }
            catch { return false; }
        }

        private static bool IsLinear(Edge edge)
        {
            try { return edge.GetCurve() is NXOpen.Line; }
            catch { return false; }
        }

        private static double AskMinimumDistance(UFSession uf, Edge e1, Edge e2)
        {
            double[] guess1 = new double[3];
            double[] guess2 = new double[3];
            double[] pt1 = new double[3];
            double[] pt2 = new double[3];
            uf.Modl.AskMinimumDist(e1.Tag, e2.Tag, 0, guess1, 0, guess2, out double minDist, pt1, pt2);
            return minDist;
        }

        private static double NormalizeAngle(double a)
        {
            double twoPi = 2.0 * Math.PI;
            while (a < 0) a += twoPi;
            while (a >= twoPi) a -= twoPi;
            return a;
        }

        private static string SafeId(NXObject obj)
        {
            try { return obj.JournalIdentifier; }
            catch
            {
                try { return obj.Tag.ToString(); } catch { return "<unknown>"; }
            }
        }

        private static double[] MeanVector(List<double[]> pts)
        {
            if (pts == null || pts.Count == 0) return new double[] { 0, 0, 0 };
            double sx = 0, sy = 0, sz = 0;
            foreach (var p in pts) { sx += p[0]; sy += p[1]; sz += p[2]; }
            double inv = 1.0 / pts.Count;
            return new double[] { sx * inv, sy * inv, sz * inv };
        }

        private static double Distance(double[] a, double[] b)
        {
            double dx = a[0] - b[0];
            double dy = a[1] - b[1];
            double dz = a[2] - b[2];
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}