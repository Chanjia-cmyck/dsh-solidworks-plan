// swbuild.cs - deterministic SolidWorks part builder driven by a small plan file.
//
// Compiled by the dsh-solidworks plugin (csc v4.0.30319) against the SolidWorks
// interop assemblies that sit next to this executable. The program attaches to a
// RUNNING SolidWorks, replays the plan, and prints exactly ONE compact JSON line.
// All human-readable console output of SolidWorks is never forwarded: the model
// only needs to know whether the part is correct.
//
// Plan syntax (UTF-8, one command per line, numbers in millimetres):
//   template <prtdot path>      set the template used by "new"
//   new                         create a fresh part from the template
//   plane <front|top|right|N|name>   select a reference plane
//   face <x> <y> <z> <dx> <dy> <dz>  select a face by ray (mm)
//   top                         select the topmost face of the current body
//   sketch                      begin a sketch on the selected plane/face
//   line <x1> <y1> <z1> <x2> <y2> <z2> [c]
//   arc3 <x1> <y1> <z1> <x2> <y2> <z2> <x3> <y3> <z3>   (end, end, point-on-arc)
//   circle <x> <y> <z> <r>
//   rect <x1> <y1> <x2> <y2>
//   edge                        convert entities of the selected face (construction)
//   close                       end the sketch
//   extrude <depth> [flip]
//   cut through | cut both | cut depth <d>
//   refplane <angleDeg> [basePlane]
//   delete <featureName>
//   verify                      record body box / face counts in the result
//   focus                       bring the SolidWorks window to the front
//
// Trailing "c" on line/arc3/circle marks it construction geometry.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

internal static class SwBuild
{
    private static ISldWorks sw;
    private static ModelDoc2 doc;
    private static FeatureManager fm;
    private static SketchManager skm;
    private static string templatePath = @"C:\ProgramData\SOLIDWORKS\SOLIDWORKS 2020\templates\gb_part.prtdot";
    private static string lastSketch;
    private static readonly List<string> notes = new List<string>();
    private static bool inSketch;
    private static bool createdDocInRun;
    private static double[] frameOrigin = new double[] { 0, 0, 0 };
    private static double[] frameX = new double[] { 1, 0, 0 };
    private static double[] frameY = new double[] { 0, 1, 0 };
    private static double[] frameZ = new double[] { 0, 0, 1 };

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length < 1)
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"no plan file\"}");
            return 2;
        }

        string[] plan;
        try
        {
            plan = File.ReadAllLines(args[0], Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Console.WriteLine("{\"ok\":false,\"error\":" + Q("cannot read plan: " + ex.Message) + "}");
            return 2;
        }

        try
        {
            sw = (ISldWorks)Marshal.GetActiveObject("SldWorks.Application");
        }
        catch (Exception)
        {
            Console.WriteLine("{\"ok\":false,\"error\":\"solidworks-not-running\"}");
            return 3;
        }

        doc = sw.ActiveDoc as ModelDoc2;
        bool ok = true;
        string failure = null;
        long started = System.Environment.TickCount;

        foreach (string raw in plan)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (line.StartsWith("template ")) { templatePath = line.Substring(9).Trim().Trim('"'); continue; }
            if (!Execute(line, ref failure))
            {
                ok = false;
                break;
            }
        }

        if (inSketch) { try { skm.InsertSketch(true); inSketch = false; } catch { } }

        if (ok) { try { Verify(); } catch (Exception ex) { notes.Add("verify-failed: " + ex.Message); } }

        var sb = new StringBuilder();
        sb.Append('{').Append("\"ok\":").Append(ok ? "true" : "false");
        if (!ok && failure != null) sb.Append(",\"error\":").Append(Q(failure));
        if (doc != null)
        {
            try { sb.Append(",\"document\":").Append(Q(doc.GetTitle())); } catch { }
            try { sb.Append(",\"features\":").Append(CountFeatures()); } catch { }
        }
        if (!ok && failure == "solidworks-not-ready") { Console.WriteLine(sb.Append('}').ToString()); return 4; }
        if (notes.Count > 0)
        {
            sb.Append(",\"checks\":[");
            for (int i = 0; i < notes.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Q(notes[i]));
            }
            sb.Append(']');
        }
        sb.Append(",\"elapsedSeconds\":").Append(((System.Environment.TickCount - started) / 1000.0).ToString("0.0", CultureInfo.InvariantCulture));
        sb.Append('}');
        Console.WriteLine(sb.ToString());
        return ok ? 0 : 1;
    }

    private static bool Execute(string line, ref string failure)
    {
        string[] t = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string op = t[0].ToLowerInvariant();
        try
        {
            switch (op)
            {
                case "new": return NewDoc(ref failure);
            case "closeall": return CloseAll(ref failure);
            case "reset": return Reset(ref failure);
                case "plane": return SelectPlane(t.Length > 1 ? t[1] : "top", ref failure);
                case "face": return SelectFaceByRay(t, ref failure);
                case "top": return SelectTopFace(ref failure);
                case "sketch": return BeginSketch(ref failure);
                case "line": return Line(t, ref failure);
                case "arc3": return Arc3(t, ref failure);
                case "circle": return Circle(t, ref failure);
                case "circle-w": return CircleWorld(t, ref failure);
                case "rect": return Rect(t, ref failure);
                case "edge": return UseEdge(ref failure);
                case "close": return EndSketch(ref failure);
                case "extrude": return Extrude(t, ref failure);
                case "cut": return Cut(t, ref failure);
            case "cutb": return CutRaw(t, ref failure);
                case "refplane": return RefPlane(t, ref failure);
                case "delete": return Delete(t, ref failure);
                case "planes": DumpPlanes(); return true;
                case "tree": DumpTree(); return true;
                case "dump": DumpFaces(); return true;
                case "verify": Verify(); return true;
                case "focus": return Focus(ref failure);
            case "view": return ViewCommand(t, ref failure);
                default: failure = "unknown-plan-command: " + op; return false;
            }
        }
        catch (Exception ex)
        {
            failure = op + " failed: " + ex.Message;
            return false;
        }
    }

    private static bool NewDoc(ref string failure)
    {
        if (createdDocInRun) { failure = "one-document-per-plan: drop the second new (use reset to rebuild in place)"; return false; }
        if (!File.Exists(templatePath)) { failure = "template-not-found: " + templatePath; return false; }
        doc = sw.NewDocument(templatePath, 0, 0, 0) as ModelDoc2;
        if (doc == null) { failure = "could-not-create-part"; return false; }
        BindServices();
        return true;
    }

    private static void BindServices()
    {
        fm = (FeatureManager)doc.FeatureManager;
        skm = (SketchManager)doc.SketchManager;
        inSketch = false;
        lastSketch = null;
    }

    private static ModelDoc2 Doc(ref string failure)
    {
        if (doc == null)
        {
            doc = sw.ActiveDoc as ModelDoc2;
            if (doc == null) { failure = "solidworks-not-ready"; return null; }
            BindServices();
        }
        if (fm == null) BindServices();
        return doc;
    }

    private static List<string> PlaneNames()
    {
        var names = new List<string>();
        Feature f = (Feature)doc.FirstFeature();
        while (f != null)
        {
            try { if (f.GetTypeName2() == "RefPlane") names.Add(f.Name); } catch { }
            f = (Feature)f.GetNextFeature();
        }
        return names;
    }

    private static string ResolvePlane(string token)
    {
        var names = PlaneNames();
        string lower = token.ToLowerInvariant();
        if (lower == "front" || lower == "0") return names.Count > 0 ? names[0] : null;
        if (lower == "top" || lower == "1") return names.Count > 1 ? names[1] : null;
        if (lower == "right" || lower == "2") return names.Count > 2 ? names[2] : null;
        foreach (string n in names) if (n == token) return n;
        foreach (string n in names) if (n.ToLowerInvariant().Contains(lower)) return n;
        return null;
    }

    private static bool CloseAll(ref string failure)
    {
        if (sw == null)
        {
            try { sw = (ISldWorks)Marshal.GetActiveObject("SldWorks.Application"); }
            catch { failure = "SolidWorks is not running"; return false; }
        }
        sw.CloseAllDocuments(true);
        doc = null;
        createdDocInRun = false;
        notes.Add("closeall: every open document was closed without saving");
        return true;
    }

    private static bool Reset(ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        List<string> planeNames = PlaneNames();
        for (int guard = 0; guard < 400; guard++)
        {
            Feature last = (Feature)doc.FeatureByPositionReverse(0);
            if (last == null) break;
            string type = "";
            try { type = last.GetTypeName2(); } catch { }
            if (type == "RefPlane" && planeNames.Count > 0 && (last.Name == planeNames[0] || last.Name == planeNames[1] || last.Name == planeNames[2])) break;
            if (type == "OriginProfileFeature") break;
            if (!last.Select2(false, 0)) { failure = "reset-could-not-select: " + last.Name; return false; }
            doc.EditDelete();
        }
        doc.ClearSelection2(true);
        notes.Add("reset: part cleared back to the default planes, still one document");
        return true;
    }
    private static bool SelectPlane(string token, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        string name = ResolvePlane(token);
        if (name == null) { failure = "no-plane-named: " + token; return false; }
        if (!doc.Extension.SelectByID2(name, "PLANE", 0, 0, 0, false, 0, null, 0))
        {
            failure = "could-not-select-plane: " + name;
            return false;
        }
        Feature pf = FindFeature(name);
        if (pf != null) CaptureFrame(pf);
        return true;
    }

    private static void CaptureFrame(Feature f)
    {
        try
        {
            RefPlane rp = (RefPlane)f.GetSpecificFeature2();
            if (rp == null) return;
            MathVector rx = null, ry = null, rz = null, rt = null;
            double sc = 1;
            ((MathTransform)rp.Transform).IGetData(ref rx, ref ry, ref rz, ref rt, ref sc);
            double[] a = (double[])rx.ArrayData;
            double[] b = (double[])ry.ArrayData;
            double[] c = (double[])rz.ArrayData;
            frameX = Norm(new double[] { a[0], b[0], c[0] });
            frameY = Norm(new double[] { a[1], b[1], c[1] });
            frameZ = Norm(new double[] { a[2], b[2], c[2] });
            if (rt != null)
            {
                double[] d = (double[])rt.ArrayData;
                frameOrigin = new double[] { d[0], d[1], d[2] };
            }
        }
        catch { }
    }

    private static double[] Norm(double[] v)
    {
        double len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
        if (len < 1e-12) return v;
        return new double[] { v[0] / len, v[1] / len, v[2] / len };
    }

    private static double Dot(double[] a, double[] b)
    {
        return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    }

    private static bool CircleWorld(string[] t, ref string failure)
    {
        if (t.Length < 5) { failure = "circle-w needs x y z r (mm)"; return false; }
        double[] p = new double[] { N(t[1]), N(t[2]), N(t[3]) };
        double[] q = new double[] { p[0] - frameOrigin[0], p[1] - frameOrigin[1], p[2] - frameOrigin[2] };
        double u = Dot(q, frameX);
        double v = Dot(q, frameY);
        double r = N(t[4]);
        SketchSegment seg = skm.CreateCircleByRadius(u, v, 0, r);
        if (seg == null) { failure = "circle-not-created"; return false; }
        return true;
    }
    private static bool SelectFaceByRay(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 7) { failure = "face needs x y z dx dy dz (mm)"; return false; }
        double x = N(t[1]), y = N(t[2]), z = N(t[3]);
        double dx = N(t[4]), dy = N(t[5]), dz = N(t[6]);
        if (!doc.Extension.SelectByRay(x, y, z, dx, dy, dz, 0.0005, (int)swSelectType_e.swSelFACES, false, 0, 0))
        {
            failure = "no-face-under-ray";
            return false;
        }
        return true;
    }

    private static double[] Box()
    {
        if (doc == null) return null;
        object bodies = ((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false);
        object[] arr = bodies as object[];
        if (arr == null || arr.Length == 0) return null;
        return (double[])((Body2)arr[0]).GetBodyBox();
    }

    private static bool SelectTopFace(ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        double[] b = Box();
        if (b == null) { failure = "no-solid-body"; return false; }
        double cx = (b[0] + b[3]) / 2.0;
        double cz = (b[2] + b[5]) / 2.0;
        double top = Math.Max(b[1], b[4]) + 0.01;
        if (!doc.Extension.SelectByRay(cx, top, cz, 0, -1, 0, 0.0005, (int)swSelectType_e.swSelFACES, false, 0, 0))
        {
            failure = "no-top-face";
            return false;
        }
        return true;
    }

    private static bool BeginSketch(ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        skm.InsertSketch(true);
        inSketch = true;
        return true;
    }

    private static void MarkConstruction(SketchSegment seg, string[] t)
    {
        if (seg == null) return;
        if (t.Length > 0 && t[t.Length - 1].ToLowerInvariant() == "c") seg.ConstructionGeometry = true;
    }

    private static bool Line(string[] t, ref string failure)
    {
        if (t.Length < 7) { failure = "line needs x1 y1 z1 x2 y2 z2"; return false; }
        SketchSegment seg = skm.CreateLine(N(t[1]), N(t[2]), N(t[3]), N(t[4]), N(t[5]), N(t[6]));
        if (seg == null) { failure = "line-not-created"; return false; }
        MarkConstruction(seg, t);
        return true;
    }

    private static bool Arc3(string[] t, ref string failure)
    {
        if (t.Length < 10) { failure = "arc3 needs x1 y1 z1 x2 y2 z2 x3 y3 z3"; return false; }
        SketchSegment seg = skm.Create3PointArc(N(t[1]), N(t[2]), N(t[3]), N(t[4]), N(t[5]), N(t[6]), N(t[7]), N(t[8]), N(t[9]));
        if (seg == null) { failure = "arc-not-created"; return false; }
        MarkConstruction(seg, t);
        return true;
    }

    private static bool Circle(string[] t, ref string failure)
    {
        if (t.Length < 5) { failure = "circle needs x y z r"; return false; }
        SketchSegment seg = skm.CreateCircleByRadius(N(t[1]), N(t[2]), N(t[3]), N(t[4]));
        if (seg == null) { failure = "circle-not-created"; return false; }
        MarkConstruction(seg, t);
        return true;
    }

    private static bool Rect(string[] t, ref string failure)
    {
        if (t.Length < 5) { failure = "rect needs x1 y1 x2 y2"; return false; }
        double x1 = N(t[1]), y1 = N(t[2]), x2 = N(t[3]), y2 = N(t[4]);
        skm.CreateLine(x1, y1, 0, x2, y1, 0);
        skm.CreateLine(x2, y1, 0, x2, y2, 0);
        skm.CreateLine(x2, y2, 0, x1, y2, 0);
        skm.CreateLine(x1, y2, 0, x1, y1, 0);
        return true;
    }

    private static bool UseEdge(ref string failure)
    {
        object result = skm.SketchUseEdge2(true);
        // The converted boundary must be construction geometry, otherwise the outer
        // contour joins the profile and the extrude fails. SketchUseEdge2's return
        // value is not reliable across versions, so mark every segment that exists
        // right now (before the plan adds its own circles).
        int marked = 0;
        try
        {
            Sketch active = skm.ActiveSketch;
            object segments = active != null ? active.GetSketchSegments() : null;
            object[] arr = segments as object[];
            if (arr != null)
            {
                foreach (object o in arr)
                {
                    SketchSegment s = o as SketchSegment;
                    if (s != null) { s.ConstructionGeometry = true; marked++; }
                }
            }
        }
        catch { }
        if (marked == 0 && result == null) { failure = "convert-entities-found-nothing (select a face first)"; return false; }
        return true;
    }

    private static bool EndSketch(ref string failure)
    {
        skm.InsertSketch(true);
        inSketch = false;
        Feature last = (Feature)doc.FeatureByPositionReverse(0);
        lastSketch = last != null ? last.Name : null;
        if (lastSketch == null) { failure = "sketch-not-found"; return false; }
        return true;
    }

    private static bool SelectLastSketch(ref string failure)
    {
        if (lastSketch == null) { failure = "no-sketch (call sketch ... close first)"; return false; }
        if (!doc.Extension.SelectByID2(lastSketch, "SKETCH", 0, 0, 0, false, 0, null, 0))
        {
            failure = "could-not-select-sketch: " + lastSketch;
            return false;
        }
        return true;
    }

    private static void DumpPlanes()
    {
        Feature f = (Feature)doc.FirstFeature();
        while (f != null)
        {
            string type = "";
            try { type = f.GetTypeName2(); } catch { }
            if (type == "RefPlane")
            {
                try
                {
                    RefPlane rp = (RefPlane)f.GetSpecificFeature2();
                    MathTransform mt = (MathTransform)rp.Transform;
                    MathVector rx = null, ry = null, rz = null, rt = null;
                    double sc = 1;
                    mt.IGetData(ref rx, ref ry, ref rz, ref rt, ref sc);
                    notes.Add("plane " + f.Name + " rows " + V(rx) + " / " + V(ry) + " / " + V(rz) + " / " + V(rt));
                }
                catch (Exception ex) { notes.Add("plane " + f.Name + " err " + ex.Message); }
            }
            f = (Feature)f.GetNextFeature();
        }
    }

    private static string V(MathVector v)
    {
        if (v == null) return "(null)";
        double[] a = (double[])v.ArrayData;
        return string.Format(CultureInfo.InvariantCulture, "({0:0.##},{1:0.##},{2:0.##})", a[0] * 1000, a[1] * 1000, a[2] * 1000);
    }

    private static void DumpTree()
    {
        Feature f = (Feature)doc.FirstFeature();
        int i = 0;
        while (f != null)
        {
            string type = "";
            try { type = f.GetTypeName2(); } catch { }
            notes.Add("f" + (i++) + " " + type + " " + f.Name);
            f = (Feature)f.GetNextFeature();
        }
    }

    private static void DumpFaces()
    {
        object bodies = ((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false);
        object[] arr = bodies as object[];
        if (arr == null || arr.Length == 0) { notes.Add("no-body"); return; }
        Body2 body = (Body2)arr[0];
        object[] fs = body.GetFaces() as object[];
        if (fs == null) return;
        int i = 0;
        foreach (object o in fs)
        {
            try
            {
                Surface s = (Surface)((Face2)o).GetSurface();
                double[] c = s.CylinderParams as double[];
                double[] pf = s.PlaneParams as double[];
                if (c != null && c.Length >= 7 && Math.Abs(c[6]) > 1e-9)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, "face{0} cyl r={1:0.##} p=({2:0.#},{3:0.#},{4:0.#}) ax=({5:0.##},{6:0.##},{7:0.##})",
                        i, c[6] * 1000, c[0] * 1000, c[1] * 1000, c[2] * 1000, c[3], c[4], c[5]));
                }
                else if (pf != null && pf.Length >= 6)
                {
                    notes.Add(string.Format(CultureInfo.InvariantCulture, "face{0} plane n=({1:0.##},{2:0.##},{3:0.##}) p=({4:0.#},{5:0.#},{6:0.#})",
                        i, pf[0], pf[1], pf[2], pf[3] * 1000, pf[4] * 1000, pf[5] * 1000));
                }
            }
            catch { }
            i++;
        }
    }

    private static bool Extrude(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 2) { failure = "extrude needs depth (mm)"; return false; }
        bool flipWanted = t.Length > 2 && t[2].ToLowerInvariant() == "flip";
        double depth = N(t[1]);
        Feature f = null;
        bool[] sds = { true, true, true, false };
        bool[] flips = { flipWanted, !flipWanted, flipWanted, !flipWanted };
        bool[] dirs = { false, false, true, true };
        for (int i = 0; i < 4 && f == null; i++)
        {
            if (!SelectLastSketch(ref failure)) return false;
            f = fm.FeatureExtrusion3(sds[i], flips[i], dirs[i], (int)swEndConditions_e.swEndCondBlind, 0,
                depth, 0, false, false, false, false, 0, 0, false, false, false, false, true, true, true, 0, 0, false);
        }
        if (f == null) { failure = "extrude-failed (profile may be open or self-intersecting)"; return false; }
        return true;
    }

    private static bool Cut(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 2) { failure = "cut needs through | both | depth"; return false; }
        string mode = t[1].ToLowerInvariant();
        int t1 = 0, t2 = 0;
        double d1 = 0, d2 = 0;
        if (mode == "through") { t1 = (int)swEndConditions_e.swEndCondThroughAll; }
        else if (mode == "both") { t1 = (int)swEndConditions_e.swEndCondThroughAll; t2 = (int)swEndConditions_e.swEndCondThroughAll; }
        else if (mode == "depth")
        {
            if (t.Length < 3) { failure = "cut depth needs a depth"; return false; }
            d1 = N(t[2]);
        }
        else { failure = "unknown-cut-mode: " + mode; return false; }
        Feature f = null;
        // Through-both needs Sd=false: the other flag sets cut one wall only.
        bool[] sds = { false, false, true, true };
        bool[] flips = { false, false, false, true };
        bool[] dirs = { false, true, false, true };
        for (int i = 0; i < 4 && f == null; i++)
        {
            doc.ClearSelection2(true);
            if (!SelectLastSketch(ref failure)) return false;
            f = fm.FeatureCut4(sds[i], flips[i], dirs[i], t1, t2, d1, d2, false, false, false, false, 0, 0,
                false, false, false, false, false, true, true, false, false, false, 0, 0, false, true);
        }
        if (f == null) { failure = "cut-failed (profile may not reach the solid)"; return false; }
        return true;
    }

    private static bool CutRaw(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 4) { failure = "cutb needs sd flip dir"; return false; }
        bool sd = t[1] == "1";
        bool flip = t[2] == "1";
        bool dir = t[3] == "1";
        int through = (int)swEndConditions_e.swEndCondThroughAll;
        doc.ClearSelection2(true);
        if (!SelectLastSketch(ref failure)) return false;
        Feature f = fm.FeatureCut4(sd, flip, dir, through, through, 0, 0, false, false, false, false, 0, 0,
            false, false, false, false, false, true, true, false, false, false, 0, 0, false, true);
        if (f == null) { failure = "cutb-failed"; return false; }
        notes.Add("cutb " + (sd ? 1 : 0) + (flip ? 1 : 0) + (dir ? 1 : 0) + " ok");
        return true;
    }
    private static string EnsureYAxis(ref string failure)
    {
        Feature f = (Feature)doc.FirstFeature();
        while (f != null)
        {
            try
            {
                if (f.GetTypeName2() == "RefAxis") return f.Name;
            }
            catch { }
            f = (Feature)f.GetNextFeature();
        }
        var planes = PlaneNames();
        if (planes.Count < 3) { failure = "cannot-build-axis"; return null; }
        doc.ClearSelection2(true);
        if (!doc.Extension.SelectByID2(planes[0], "PLANE", 0, 0, 0, false, 0, null, 0)) { failure = "axis: front-plane"; return null; }
        if (!doc.Extension.SelectByID2(planes[2], "PLANE", 0, 0, 0, true, 0, null, 0)) { failure = "axis: right-plane"; return null; }
        if (!doc.InsertAxis2(true)) { failure = "axis-not-created"; return null; }
        Feature axis = (Feature)doc.FeatureByPositionReverse(0);
        return axis != null ? axis.Name : null;
    }

    private static Feature FindFeature(string name)
    {
        Feature f = (Feature)doc.FirstFeature();
        while (f != null)
        {
            try { if (f.Name == name) return f; } catch { }
            f = (Feature)f.GetNextFeature();
        }
        return null;
    }

    private static double[] PlaneNormal()
    {
        Feature f = (Feature)doc.FeatureByPositionReverse(0);
        if (f == null) return null;
        try
        {
            RefPlane rp = (RefPlane)f.GetSpecificFeature2();
            if (rp == null) return null;
            MathTransform mt = (MathTransform)rp.Transform;
            MathVector rx = null, ry = null, rz = null, rt = null;
            double sc = 1;
            mt.IGetData(ref rx, ref ry, ref rz, ref rt, ref sc);
            double[] a = (double[])rx.ArrayData;
            double[] b = (double[])ry.ArrayData;
            double[] c = (double[])rz.ArrayData;
            return new double[] { a[2], b[2], c[2] };
        }
        catch { return null; }
    }

    private static bool RefPlane(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 2) { failure = "refplane needs angleDeg [basePlane]"; return false; }
        double deg = double.Parse(t[1], CultureInfo.InvariantCulture);
        string baseToken = t.Length > 2 ? t[2] : "right";
        string axisName = EnsureYAxis(ref failure);
        if (axisName == null) return false;
        string baseName = ResolvePlane(baseToken);
        if (baseName == null) { failure = "no-plane-named: " + baseToken; return false; }
        Feature axisF = FindFeature(axisName);
        if (axisF == null) { failure = "refplane: axis"; return false; }
        double rad = deg * Math.PI / 180.0;
        int angle = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Angle;
        int coincident = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Coincident;
        int perp = (int)swRefPlaneReferenceConstraints_e.swRefPlaneReferenceConstraint_Perpendicular;
        string[] bases = new string[] { baseName, ResolvePlane("front"), ResolvePlane("top") };
        int[][] marks = new int[][] { new int[] { 0, 1 }, new int[] { 1, 0 } };
        int[][] constraints = new int[][]
        {
            new int[] { angle, coincident }, new int[] { coincident, angle },
            new int[] { angle, 0 }, new int[] { perp, coincident }
        };
        for (int bi = 0; bi < bases.Length; bi++)
        {
            string bn = bases[bi];
            if (bn == null) continue;
            Feature baseF = FindFeature(bn);
            if (baseF == null) continue;
            for (int mi = 0; mi < marks.Length; mi++)
            {
                for (int ci = 0; ci < constraints.Length; ci++)
                {
                    doc.ClearSelection2(true);
                    Feature first = mi == 0 ? baseF : axisF;
                    Feature second = mi == 0 ? axisF : baseF;
                    if (!first.Select2(false, marks[mi][0])) continue;
                    if (!second.Select2(true, marks[mi][1])) continue;
                    int c1 = constraints[ci][0];
                    int c2 = constraints[ci][1];
                    double v1 = c1 == angle ? rad : 0;
                    double v2 = c2 == angle ? rad : 0;
                    object created = fm.InsertRefPlane(c1, v1, c2, v2, 0, 0);
                    if (created == null) { notes.Add("refplane try " + bn + " m" + marks[mi][0] + marks[mi][1] + " c" + c1 + "/" + c2 + " -> null"); continue; }
                    double[] normal = Norm(PlaneNormal());
                    string tag = normal == null ? "(none)" : string.Format(CultureInfo.InvariantCulture, "({0:0.##},{1:0.##},{2:0.##})", normal[0], normal[1], normal[2]);
                    notes.Add("refplane try " + bn + " m" + marks[mi][0] + marks[mi][1] + " c" + c1 + "/" + c2 + " -> " + tag);
                    if (normal != null && Math.Abs(normal[1]) < 0.05)
                    {
                        double want = Math.Cos(rad);
                        double wantZ = Math.Sin(rad);
                        double d = Math.Abs(normal[0]) * want + Math.Abs(normal[2]) * wantZ;
                        if (d > 0.99) return true;
                    }
                    Feature made = (Feature)doc.FeatureByPositionReverse(0);
                    if (made != null && made.Name != bn && made.Name != axisName)
                    {
                        doc.Extension.SelectByID2(made.Name, "BODYFEATURE", 0, 0, 0, false, 0, null, 0);
                        doc.EditDelete();
                    }
                }
            }
        }
        failure = "refplane-angle-not-applied";
        return false;
    }
    private static bool ViewCommand(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 2) { failure = "view needs a name such as *Isometric or *Top"; return false; }
        try
        {
            doc.ShowNamedView2(t[1], -1);
            doc.ViewZoomtofit2();
        }
        catch (Exception e) { failure = "view-failed: " + e.Message; return false; }
        return true;
    }
    private static bool Delete(string[] t, ref string failure)
    {
        if (Doc(ref failure) == null) return false;
        if (t.Length < 2) { failure = "delete needs a feature name"; return false; }
        if (!doc.Extension.SelectByID2(t[1], "BODYFEATURE", 0, 0, 0, false, 0, null, 0)) { failure = "feature-not-found: " + t[1]; return false; }
        doc.EditDelete();
        return true;
    }

    private static bool Focus(ref string failure)
    {
        if (doc == null) { failure = "nothing-open"; return false; }
        IntPtr h = IntPtr.Zero;
        foreach (System.Diagnostics.Process p in System.Diagnostics.Process.GetProcessesByName("SLDWORKS"))
        {
            if (p.MainWindowHandle != IntPtr.Zero) { h = p.MainWindowHandle; break; }
        }
        if (h == IntPtr.Zero) { failure = "no-main-window"; return false; }
        ShowWindow(h, 9);
        SetForegroundWindow(h);
        return true;
    }

    private static void Verify()
    {
        if (doc == null) return;
        double[] b = Box();
        if (b == null) { notes.Add("no-solid-body"); return; }
        notes.Add(string.Format(CultureInfo.InvariantCulture, "bbox-mm {0:0.##} {1:0.##} {2:0.##} {3:0.##} {4:0.##} {5:0.##}",
            b[0] * 1000, b[1] * 1000, b[2] * 1000, b[3] * 1000, b[4] * 1000, b[5] * 1000));
        object bodies = ((PartDoc)doc).GetBodies2((int)swBodyType_e.swSolidBody, false);
        object[] arr = bodies as object[];
        if (arr == null || arr.Length == 0) return;
        Body2 body = (Body2)arr[0];
        object faces = body.GetFaces();
        object[] fs = faces as object[];
        int cylinders = 0;
        var radii = new List<string>();
        if (fs != null)
        {
            foreach (object o in fs)
            {
                try
                {
                    Surface s = (Surface)((Face2)o).GetSurface();
                    double[] c = s.CylinderParams as double[];
                    if (c != null && c.Length >= 7)
                    {
                        cylinders++;
                        radii.Add((c[6] * 1000).ToString("0.##", CultureInfo.InvariantCulture));
                    }
                }
                catch { }
            }
            notes.Add("faces " + fs.Length + " cylinders " + cylinders + (radii.Count > 0 ? " radii-mm " + string.Join(",", radii) : ""));
        }
    }

    private static int CountFeatures()
    {
        int n = 0;
        Feature f = (Feature)doc.FirstFeature();
        while (f != null)
        {
            string type = "";
            try { type = f.GetTypeName2(); } catch { }
            if (type != "RefPlane" && type != "RefAxis" && type != "OriginProfileFeature" && !type.Contains("Folder") && type != "History")
            {
                n++;
            }
            f = (Feature)f.GetNextFeature();
        }
        return n;
    }

    private static double N(string token)
    {
        return double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture) / 1000.0;
    }

    private static string Q(string value)
    {
        if (value == null) return "\"\"";
        var sb = new StringBuilder("\"");
        foreach (char c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 32 || c > 126) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.Append('"').ToString();
    }
}
