// Validator: NX Sheet Metal - Bend Inner Radius == Material Thickness
// Strategy: obtain sheet thickness (mm), enumerate bends, read inside radius, compare, report

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NXOpen;
using NXOpen.Features;
using NXOpen.UF;

namespace NXSheetMetalValidators
{
    public class BendInnerRadiusValidator
    {
        // Tolerances
        private const double ToleranceMm = 0.01;  // default tolerance in mm

        public class ValidationResult
        {
            public string Status { get; set; }
            public string Message { get; set; }

            public static ValidationResult Passed(string message) => new ValidationResult { Status = "Passed", Message = message };
            public static ValidationResult Failed(string message) => new ValidationResult { Status = "Failed", Message = message };
            public static ValidationResult Skipped(string message) => new ValidationResult { Status = "Skipped", Message = message };
            public static ValidationResult Info(string message) => new ValidationResult { Status = "Info", Message = message };
            public static ValidationResult Error(string message) => new ValidationResult { Status = "Error", Message = message };
        }

        public ValidationResult[] Validate()
        {
            var results = new List<ValidationResult>();
            int bendsChecked = 0;
            int bendsPassed = 0;
            int bendsFailed = 0;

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

                // Step 1: Initialize config - allow override by expression if present
                double toleranceMm = ToleranceMm;
                if (TryGetToleranceFromExpressions(workPart, out double tolExpr) && tolExpr > 0)
                    toleranceMm = tolExpr;

                // Step 2: Determine sheet metal thickness (mm)
                if (!TryGetSheetMetalThicknessMm(workPart, uf, out double thicknessMm, out string thicknessSource))
                {
                    results.Add(ValidationResult.Error("Unable to determine sheet metal thickness. Aborting validation."));
                    return results.ToArray();
                }

                results.Add(ValidationResult.Info($"Sheet Thickness: {thicknessMm.ToString("F4", CultureInfo.InvariantCulture)} mm [Source: {thicknessSource}]"));
                results.Add(ValidationResult.Info($"Tolerance: {toleranceMm.ToString("F4", CultureInfo.InvariantCulture)} mm"));

                // Step 3: Collect bends
                var bendTags = new HashSet<Tag>();
                string bendCollectLog = CollectBendCandidates(workPart, uf, bendTags);
                if (!string.IsNullOrWhiteSpace(bendCollectLog))
                    results.Add(ValidationResult.Info(bendCollectLog));

                // Steps 4-6: Evaluate each bend inside radius
                foreach (var tag in bendTags)
                {
                    var obj = NXObjectManager.Get(tag) as NXObject;
                    string name = SafeGetObjectName(obj);
                    string bendId = !string.IsNullOrEmpty(name) ? name : tag.ToString();

                    double innerRadius = double.NaN;
                    string radiusSource = string.Empty;

                    // 4: Try UF SMD bend data
                    try
                    {
                        UFSmd.BendData bendData;
                        uf.Smd.AskBendData(tag, out bendData);
                        innerRadius = bendData.radius; // mm
                        radiusSource = "UFSmd.AskBendData.radius";
                    }
                    catch
                    {
                        // ignore and try other ways
                    }

                    // 5: Try feature expressions if still unknown
                    if (double.IsNaN(innerRadius) && obj is Feature feat)
                    {
                        if (TryGetRadiusFromFeatureExpressions(feat, out double rx))
                        {
                            innerRadius = rx;
                            radiusSource = "Feature.Expressions";
                        }
                    }

                    // 6: Geometry fallback on feature faces
                    if (double.IsNaN(innerRadius) && obj is Feature featForGeo)
                    {
                        if (TryGetMinCylindricalFaceRadius(uf, featForGeo, out double rg))
                        {
                            innerRadius = rg;
                            radiusSource = "Geometry:CylindricalFaces.MinRadius";
                        }
                    }

                    // 6 (alt): Geometry scan on owning bodies if still unknown
                    if (double.IsNaN(innerRadius) && obj != null)
                    {
                        if (TryGetMinCylindricalRadiusNearObject(uf, obj, out double rg2))
                        {
                            innerRadius = rg2;
                            radiusSource = "Geometry:NearbyCylinders.MinRadius";
                        }
                    }

                    // Skip if radius could not be determined
                    if (double.IsNaN(innerRadius))
                    {
                        results.Add(ValidationResult.Info($"Bend {bendId}: Could not determine inner radius; skipped."));
                        continue;
                    }

                    // 7: Validate and record
                    bendsChecked++;
                    double deviation = Math.Abs(innerRadius - thicknessMm);
                    bool pass = deviation <= toleranceMm;
                    
                    if (pass) bendsPassed++; else bendsFailed++;

                    string message = $"Bend {bendId}: Inner Radius = {innerRadius.ToString("F6", CultureInfo.InvariantCulture)} mm, " +
                                     $"Thickness = {thicknessMm.ToString("F6", CultureInfo.InvariantCulture)} mm, " +
                                     $"Deviation = {deviation.ToString("F6", CultureInfo.InvariantCulture)} mm, " +
                                     $"Source = {radiusSource}";

                    if (pass)
                        results.Add(ValidationResult.Passed(message));
                    else
                        results.Add(ValidationResult.Failed(message));
                }

                if (bendsChecked == 0)
                {
                    results.Add(ValidationResult.Skipped("No bends found in this part using UF SMD or feature scan."));
                }

                results.Add(ValidationResult.Info($"Summary: Checked = {bendsChecked}, Passed = {bendsPassed}, Failed = {bendsFailed}"));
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

        // Determine sheet metal thickness using prioritized approach
        private static bool TryGetSheetMetalThicknessMm(Part workPart, UFSession uf, out double thicknessMm, out string source)
        {
            thicknessMm = double.NaN;
            source = string.Empty;

            var candidates = new List<double>();

            // 2.1: From sheet metal bodies via UFSmd.AskModelThickness
            try
            {
                foreach (var body in workPart.Bodies)
                {
                    try
                    {
                        uf.Smd.AskModelThickness(body.Tag, out double t);
                        if (t > 0.0)
                            candidates.Add(t);
                    }
                    catch { }
                }
            }
            catch { }

            if (candidates.Count > 0)
            {
                thicknessMm = FindModalValue(candidates, 1e-3);
                source = "UFSmd.AskModelThickness (bodies)";
                return true;
            }

            // 2.2: From expressions on the part (common names)
            try
            {
                var names = new[] { "Thickness", "THICKNESS", "SheetMetalThickness", "MaterialThickness" };
                foreach (var expr in workPart.Expressions.ToArray())
                {
                    if (names.Any(n => string.Equals(expr.Name, n, StringComparison.OrdinalIgnoreCase)))
                    {
                        double v = expr.Value;
                        if (v > 0)
                        {
                            thicknessMm = v;
                            source = "Part.Expression:" + expr.Name;
                            return true;
                        }
                    }
                }
            }
            catch { }

            // 2.4: Infer from geometry by sampling bend inner/outer radii differences
            try
            {
                if (TryInferThicknessFromGeometry(workPart, uf, out double inferred))
                {
                    thicknessMm = inferred;
                    source = "Inferred:OuterMinusInnerRadius (modal)";
                    return true;
                }
            }
            catch { }

            return false;
        }

        // Try tolerance override via expression on part
        private static bool TryGetToleranceFromExpressions(Part workPart, out double tolMm)
        {
            tolMm = double.NaN;
            try
            {
                var names = new[] { "ValidationTolMm", "BendRadiusTolMm", "Tol_BendRadiusEqThickness" };
                foreach (var expr in workPart.Expressions.ToArray())
                {
                    if (names.Any(n => string.Equals(expr.Name, n, StringComparison.OrdinalIgnoreCase)))
                    {
                        double v = expr.Value;
                        if (v > 0)
                        {
                            tolMm = v;
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static string CollectBendCandidates(Part workPart, UFSession uf, HashSet<Tag> outSet)
        {
            var log = new List<string>();

            // 3A: UF SMD list bends
            try
            {
                uf.Smd.ListBends(workPart.Tag, out Tag[] bendTags);
                if (bendTags != null)
                {
                    foreach (var t in bendTags)
                        outSet.Add(t);
                    log.Add($"UFSmd.ListBends found: {bendTags.Length}");
                }
            }
            catch (Exception ex)
            {
                log.Add("UFSmd.ListBends failed: " + ex.Message);
            }

            // 3B: Feature scan for bend-related types
            try
            {
                string[] keys = new[] { "BEND", "EDGE_BEND", "SHEET_METAL_BEND", "FLANGE", "JOG", "HEM" };
                foreach (Feature feat in workPart.Features)
                {
                    string ftype = string.Empty;
                    try { ftype = feat.FeatureType ?? string.Empty; } catch { }
                    if (keys.Any(k => ftype.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        outSet.Add(feat.Tag);
                    }
                }
                log.Add("Feature scan added bend-related feature tags.");
            }
            catch (Exception ex)
            {
                log.Add("Feature scan failed: " + ex.Message);
            }

            return string.Join(" | ", log);
        }

        // Heuristic: find a radius expression on the feature
        private static bool TryGetRadiusFromFeatureExpressions(Feature feat, out double radius)
        {
            radius = double.NaN;
            try
            {
                var exprs = feat.GetExpressions();
                if (exprs != null && exprs.Length > 0)
                {
                    foreach (var e in exprs)
                    {
                        string n = e.Name ?? string.Empty;
                        if (n.IndexOf("inside", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            n.IndexOf("radius", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (e.Value > 0)
                            {
                                radius = e.Value;
                                return true;
                            }
                        }
                    }
                    // fall back to any 'radius' name
                    foreach (var e in exprs)
                    {
                        string n = e.Name ?? string.Empty;
                        if (n.IndexOf("radius", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (e.Value > 0)
                            {
                                radius = e.Value;
                                return true;
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        // Geometry fallback: min cylindrical face radius on a feature's faces
        private static bool TryGetMinCylindricalFaceRadius(UFSession uf, Feature feat, out double minRadius)
        {
            minRadius = double.NaN;
            try
            {
                var faces = feat.GetFaces();
                var radii = new List<double>();
                foreach (var f in faces)
                {
                    try
                    {
                        // Prefer quick filter via Face.FaceType if available
                        if (f.SolidFaceType == Face.FaceType.Cylindrical)
                        {
                            if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                                radii.Add(r);
                        }
                    }
                    catch
                    {
                        // Fallback through UF if SolidFaceType not reliable
                        if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                            radii.Add(r);
                    }
                }
                if (radii.Count > 0)
                {
                    minRadius = radii.Min();
                    return true;
                }
            }
            catch { }
            return false;
        }

        // Geometry: min cylindrical radius across bodies of the owning part (broader fallback)
        private static bool TryGetMinCylindricalRadiusNearObject(UFSession uf, NXObject obj, out double minRadius)
        {
            minRadius = double.NaN;
            try
            {
                Part part = obj.OwningPart;
                foreach (var body in part.Bodies)
                {
                    if (TryGetMinCylindricalRadiusOnBody(uf, body, out double r))
                    {
                        if (double.IsNaN(minRadius) || r < minRadius) minRadius = r;
                    }
                }
                return !double.IsNaN(minRadius);
            }
            catch { }
            return false;
        }

        private static bool TryGetMinCylindricalRadiusOnBody(UFSession uf, Body body, out double minRadius)
        {
            minRadius = double.NaN;
            try
            {
                var faces = body.GetFaces();
                var radii = new List<double>();
                foreach (var f in faces)
                {
                    try
                    {
                        if (f.SolidFaceType == Face.FaceType.Cylindrical)
                        {
                            if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                                radii.Add(r);
                        }
                    }
                    catch
                    {
                        if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                            radii.Add(r);
                    }
                }
                if (radii.Count > 0)
                {
                    minRadius = radii.Min();
                    return true;
                }
            }
            catch { }
            return false;
        }

        // UF-based cylinder radius query
        private static bool TryAskCylFaceRadius(UFSession uf, Face face, out double radius)
        {
            radius = double.NaN;
            try
            {
                UFModl.Sfacedata fd;
                uf.Modl.AskFaceData(face.Tag, out fd);
                // Typically cylinder type is 6; some managed wrappers expose enum for type
                int typeInt = 0;
                try { typeInt = (int)fd.type; } catch { }
                if (typeInt == 6 || face.SolidFaceType == Face.FaceType.Cylindrical)
                {
                    // 'radius' field is valid for cylindrical faces
                    try
                    {
                        double r = fd.radius;
                        if (r > 0 && r < 1e6)
                        {
                            radius = r;
                            return true;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        // Infer thickness as modal difference between paired cylinder radii
        private static bool TryInferThicknessFromGeometry(Part part, UFSession uf, out double inferredMm)
        {
            inferredMm = double.NaN;
            var diffs = new List<double>();
            try
            {
                foreach (var body in part.Bodies)
                {
                    var radii = new List<double>();
                    foreach (var f in body.GetFaces())
                    {
                        try
                        {
                            if (f.SolidFaceType == Face.FaceType.Cylindrical)
                            {
                                if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                                    radii.Add(r);
                            }
                        }
                        catch
                        {
                            if (TryAskCylFaceRadius(uf, f, out double r) && r > 0)
                                radii.Add(r);
                        }
                    }
                    if (radii.Count >= 2)
                    {
                        radii.Sort();
                        for (int i = 1; i < radii.Count; ++i)
                        {
                            double diff = radii[i] - radii[i - 1];
                            if (diff > 1e-3 && diff < 50) // reasonable sheet thickness range
                                diffs.Add(diff);
                        }
                    }
                }
                if (diffs.Count > 0)
                {
                    inferredMm = FindModalValue(diffs, 1e-3);
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static double FindModalValue(List<double> values, double binWidth)
        {
            if (values == null || values.Count == 0) return double.NaN;
            values.Sort();
            double bestVal = values[0];
            int bestCount = 1;
            int i = 0;
            while (i < values.Count)
            {
                double start = values[i];
                int count = 1;
                int j = i + 1;
                while (j < values.Count && Math.Abs(values[j] - start) <= binWidth)
                {
                    count++; j++;
                }
                if (count > bestCount)
                {
                    bestCount = count; bestVal = start;
                }
                i = j;
            }
            return bestVal;
        }

        private static string SafeGetObjectName(NXObject nx)
        {
            try
            {
                if (nx is Feature f && !string.IsNullOrEmpty(f.Name)) return f.Name;
            }
            catch { }
            try
            {
                if (nx != null && !string.IsNullOrEmpty(nx.JournalIdentifier)) return nx.JournalIdentifier;
            }
            catch { }
            return string.Empty;
        }

        private static string SafeId(NXObject obj)
        {
            try { return obj.JournalIdentifier; }
            catch
            {
                try { return obj.Tag.ToString(); } catch { return "<unknown>"; }
            }
        }
    }
}
