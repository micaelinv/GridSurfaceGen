using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using GridSurfaceGen.Geometry;
using GridSurfaceGen.Models;
using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace GridSurfaceGen.Builder
{
    public enum BuildMode { None, Sketch, Solid }

    public class BuildResult
    {
        public bool Success;
        public BuildMode Mode;
        public bool UsedFallback;
        public int CellCount;
        public string Message;
    }

    /// <summary>
    /// One-shot builder: selected cone/cylinder face -> GridMathEngine -> 3D sketch preview or real solid geometry.
    /// SolidWorks API units are METRES; GridMathEngine and the UI use MILLIMETRES. All conversion happens in
    /// <see cref="Mm"/> / <see cref="M"/>; nothing in this class mixes the two without them.
    ///
    /// Solid pipeline (all booleans in memory, FeatureManager untouched until the final commit):
    ///   Pocket : tool_i = prism_i âˆ© pocketShell   (constant-depth pocket, curved floor)   result = target âˆ’ Î£ tool_i
    ///   Rib    : ribs   = ribShell âˆ’ Î£ prism_i                                             result = target + ribs
    /// where prism_i extrudes the cell outline along the cell's average outward normal, and the shell is the
    /// frustum band between the surface offset by +free (open side) and âˆ’mat (inside the material).
    /// Any failure falls back to the 3D sketch preview.
    /// </summary>
    public sealed class GridSolidWorksBuilder
    {
        private readonly ISldWorks _app;
        private readonly StringBuilder _log = new StringBuilder();

        /// <summary>
        /// When false (default), MacroFeature Regenerate validates bodies via O(1) type, face-count, and bounding-box
        /// checks without running the ~1.7s Parasolid Check3 scan. Set true or set env var GRIDSURFACEGEN_CHECK3=1 to enable.
        /// </summary>
        public static bool EnableCheck3Validation = false;

        private static bool ShouldRunCheck3(bool forceCheck3)
        {
            if (forceCheck3 || EnableCheck3Validation) return true;
            try
            {
                string v = System.Environment.GetEnvironmentVariable("GRIDSURFACEGEN_CHECK3");
                if (!string.IsNullOrEmpty(v) && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
            catch { }
            return false;
        }

        public GridSolidWorksBuilder(ISldWorks app)
        {
            if (app == null) throw new ArgumentNullException("app");
            _app = app;
        }

        // ---- unit helpers ------------------------------------------------------------
        private static double Mm(double metres) { return metres * 1000.0; }
        private static double M(double millimetres) { return millimetres / 1000.0; }

        private void Log(string msg)
        {
            string line = "[GridSurfaceGen.Builder] " + msg;
            Debug.WriteLine(line);
            _log.AppendLine(msg);
        }

        // =========================================================================================
        // Public entry point
        // =========================================================================================
        public BuildResult Build(GridParameters p)
        {
            var res = new BuildResult { Mode = BuildMode.None };
            try
            {
                Log("============================================================");
                Log("Build started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Log(string.Format("Params: pattern={0} dir={1} side={2} mm angle={3} deg N={4} rows={5} rib={6} mm depth={7} mm topMargin={8} mm botMargin={9} mm stagger={10}",
                    p.PatternType, p.Direction, p.PolygonSideMm, p.PatternAngleDeg,
                    p.CircumferentialCount, p.AxialRows,
                    p.RibThicknessMm, p.PocketDepthMm, p.TopMarginMm, p.BottomMarginMm, p.StaggerOddRows));

                var doc = _app.ActiveDoc as IModelDoc2;
                if (doc == null || doc.GetType() != (int)swDocumentTypes_e.swDocPART)
                    return Fail(res, "Active document is not a part.");

                List<object> faces = (p.SelectedFaces != null && p.SelectedFaces.Count > 0)
                    ? p.SelectedFaces
                    : (p.SelectedFace != null ? new List<object> { p.SelectedFace } : new List<object>());
                if (faces.Count == 0) return Fail(res, "No face selected.");

                bool sketchOnly = p.PreviewSketchOnly || p.Direction == GridDirection.SketchOnly;
                int totalCells = 0;

                foreach (object faceObj in faces)
                {
                    var face = faceObj as IFace2;
                    if (face == null) continue;

                    // 1. surface -> frustum (mm)
                    bool outward;
                    ConeDefinition cone = ExtractCone(face, out outward);
                    Log(string.Format("Cone (mm): R1={0:F4} R2={1:F4} H={2:F4} u=[{3:F4},{4:F4}] fullWrap={5} origin={6} axis={7} faceNormalOutward={8}",
                        cone.BaseRadius, cone.TopRadius, cone.Height, cone.UStart, cone.UEnd, cone.IsFullWrap,
                        cone.AxisOrigin, cone.AxisDirection, outward));

                    // 2. math
                    var engine = new GridMathEngine(cone, p);
                    List<CellLoop2D> loops2 = engine.GenerateCellLoops();
                    List<CellLoop3D> loops3 = engine.GenerateCellLoops3D(loops2);
                    totalCells += loops3.Count;
                    Log("Cells generated: " + loops3.Count);

                    // 3a. sketch-only mode
                    if (sketchOnly)
                    {
                        DrawSketch(doc, engine, loops2);
                        continue;
                    }

                    // 3b. solid build (NO silent fallback / NO deleting original body on failure)
                    BuildSolid(doc, face, cone, outward, engine, p, loops2, loops3);
                }

                res.CellCount = totalCells;
                if (sketchOnly)
                    return Ok(res, BuildMode.Sketch, false, "3D sketch created (" + totalCells + " cell loops).");

                return Ok(res, BuildMode.Solid, false, "Built " + totalCells + " " +
                    (p.Direction == GridDirection.CutPocket ? "pockets" : "rib cells") + " as solid geometry.");
            }
            catch (Exception ex)
            {
                Log("ABORTED: " + ex.Message);
                Log(ex.ToString());
                return Fail(res, ex.Message + "\n\nSee Desktop\\GridSurfaceGen_build.log for details.");
            }
            finally
            {
                FlushBuildLog();
            }
        }

        private void FlushBuildLog()
        {
            try
            {
                string logPath = System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_build.log");
                File.AppendAllText(logPath, _log.ToString() + System.Environment.NewLine);
                _log.Clear();
            }
            catch
            {
                // Never mask build result/error with a log write failure.
            }
        }

        /// <summary>
        /// Pure C# preview vertex generator for immediate-mode OpenGL drawing (zero CreateWireBody / Display3 calls).
        /// Outputs flat (x0,y0,z0, x1,y1,z1, ...) line-segment coordinates in METRES offset slightly outward
        /// along the surface normal to prevent z-fighting. Returns total cell count.
        /// </summary>
        public int BuildPreviewVertices(GridParameters p, int maxStepDeg, out double[] cellVertsMeters, out double[] ringVertsMeters)
        {
            cellVertsMeters = null;
            ringVertsMeters = null;

            List<object> faces = (p.SelectedFaces != null && p.SelectedFaces.Count > 0)
                ? p.SelectedFaces
                : (p.SelectedFace != null ? new List<object> { p.SelectedFace } : new List<object>());
            if (faces.Count == 0) return 0;

            double stepRad = Math.Max(2.0, maxStepDeg) * Math.PI / 180.0;
            double ringStepRad = 12.0 * Math.PI / 180.0;
            var cellVerts = new List<double>();
            var ringVerts = new List<double>();
            int totalCells = 0;

            foreach (object faceObj in faces)
            {
                var face = faceObj as IFace2;
                if (face == null) continue;

                bool outward;
                ConeDefinition cone = ExtractCone(face, out outward);
                double sgn = outward ? 1.0 : -1.0;
                double offsetMm = Math.Max(0.2, cone.RadiusAt(0.5 * cone.Height) * 0.001);

                var engine = new GridMathEngine(cone, p);
                List<CellLoop2D> loops = engine.GenerateCellLoops();
                totalCells += loops.Count;

                foreach (CellLoop2D c in loops)
                {
                    int n = c.Vertices.Count;
                    for (int i = 0; i < n; i++)
                    {
                        UV a = c.Vertices[i], b = c.Vertices[(i + 1) % n];
                        int k = Math.Max(1, (int)Math.Ceiling(Math.Abs(b.U - a.U) / stepRad));
                        if (maxStepDeg >= 15 && k > 3) k = 3;

                        Point3D prev = EvalOffsetPoint(engine, a.U, a.V, sgn, offsetMm);
                        for (int s = 1; s <= k; s++)
                        {
                            double f = (double)s / k;
                            Point3D cur = (s == k)
                                ? EvalOffsetPoint(engine, b.U, b.V, sgn, offsetMm)
                                : EvalOffsetPoint(engine, a.U + f * (b.U - a.U), a.V + f * (b.V - a.V), sgn, offsetMm);

                            cellVerts.Add(M(prev.X)); cellVerts.Add(M(prev.Y)); cellVerts.Add(M(prev.Z));
                            cellVerts.Add(M(cur.X));  cellVerts.Add(M(cur.Y));  cellVerts.Add(M(cur.Z));
                            prev = cur;
                        }
                    }
                }

                // Top (v = 1) and bottom (v = 0) domain margin rings
                int ringSegs = Math.Max(4, (int)Math.Ceiling(cone.AngularSpan / ringStepRad));
                double[] vBounds = { 0.0, 1.0 };
                foreach (double vb in vBounds)
                {
                    Point3D prev = EvalOffsetPoint(engine, cone.UStart, vb, sgn, offsetMm);
                    for (int s = 1; s <= ringSegs; s++)
                    {
                        double u = cone.UStart + cone.AngularSpan * s / ringSegs;
                        Point3D cur = EvalOffsetPoint(engine, u, vb, sgn, offsetMm);
                        ringVerts.Add(M(prev.X)); ringVerts.Add(M(prev.Y)); ringVerts.Add(M(prev.Z));
                        ringVerts.Add(M(cur.X));  ringVerts.Add(M(cur.Y));  ringVerts.Add(M(cur.Z));
                        prev = cur;
                    }
                }
            }

            cellVertsMeters = cellVerts.ToArray();
            ringVertsMeters = ringVerts.ToArray();
            return totalCells;
        }

        private static Point3D EvalOffsetPoint(GridMathEngine engine, double u, double v, double sgn, double offsetMm)
        {
            SurfaceSample s = engine.EvaluateCone(u, v);
            return s.Point + s.Normal * (sgn * offsetMm);
        }

        /// <summary>
        /// Draws temporary wireframe preview bodies directly in the viewport (zero FeatureManager entries).
        /// Returns total cell count. Call <see cref="ClearLivePreview"/> to remove them.
        /// </summary>
        public int BuildLivePreview(GridParameters p, int maxStepDeg, List<IBody2> outWireBodies, bool redraw = true)
        {
            var doc = _app.ActiveDoc as IModelDoc2;
            var modeler = _app.GetModeler() as IModeler;
            if (doc == null || modeler == null) return 0;

            List<object> faces = (p.SelectedFaces != null && p.SelectedFaces.Count > 0)
                ? p.SelectedFaces
                : (p.SelectedFace != null ? new List<object> { p.SelectedFace } : new List<object>());
            if (faces.Count == 0) return 0;

            // Win32 COLORREF (0x00BBGGRR): Cyan for Cut/Sketch, Yellow for Add Rib
            int color = p.Direction == GridDirection.AddRib ? 0x00FFFF : 0xFFFF00;
            double stepRad = Math.Max(2.0, maxStepDeg) * Math.PI / 180.0;
            int totalCells = 0;

            foreach (object faceObj in faces)
            {
                var face = faceObj as IFace2;
                if (face == null) continue;

                bool outward;
                ConeDefinition cone = ExtractCone(face, out outward);
                var engine = new GridMathEngine(cone, p);
                List<CellLoop2D> loops = engine.GenerateCellLoops();
                totalCells += loops.Count;

                // Lightweight preview: show only up to 3 sample cells (first, middle, last) plus top/bottom margin rings
                // so Refresh completes in tens of milliseconds instead of creating hundreds of COM wire bodies.
                var sampleIndices = new List<int>();
                if (loops.Count > 0)
                {
                    sampleIndices.Add(0);
                    int mid = loops.Count / 2;
                    if (!sampleIndices.Contains(mid)) sampleIndices.Add(mid);
                    int last = loops.Count - 1;
                    if (!sampleIndices.Contains(last)) sampleIndices.Add(last);
                }

                foreach (int idx in sampleIndices)
                {
                    CellLoop2D c = loops[idx];
                    var curves = new List<DispatchWrapper>();
                    int n = c.Vertices.Count;
                    for (int i = 0; i < n; i++)
                    {
                        UV a = c.Vertices[i], b = c.Vertices[(i + 1) % n];
                        int k = Math.Max(1, (int)Math.Ceiling(Math.Abs(b.U - a.U) / stepRad));
                        if (k > 3) k = 3;
                        Point3D prev = engine.EvaluateCone(a.U, a.V).Point;
                        for (int s = 1; s <= k; s++)
                        {
                            double f = (double)s / k;
                            Point3D cur = (s == k) ? engine.EvaluateCone(b.U, b.V).Point
                                                   : engine.EvaluateCone(a.U + f * (b.U - a.U), a.V + f * (b.V - a.V)).Point;
                            AddPreviewSegment(modeler, curves, prev, cur);
                            prev = cur;
                        }
                    }
                    DisplayPreviewWire(doc, modeler, curves, color, outWireBodies);
                }

                // Top (v = 1) and bottom (v = 0) domain margin boundary curves
                double ringStepRad = 15.0 * Math.PI / 180.0;
                int ringSegs = Math.Max(4, (int)Math.Ceiling(cone.AngularSpan / ringStepRad));
                double[] vBounds = { 0.0, 1.0 };
                foreach (double vb in vBounds)
                {
                    var ringCurves = new List<DispatchWrapper>();
                    Point3D prev = engine.EvaluateCone(cone.UStart, vb).Point;
                    for (int s = 1; s <= ringSegs; s++)
                    {
                        double u = cone.UStart + cone.AngularSpan * s / ringSegs;
                        Point3D cur = engine.EvaluateCone(u, vb).Point;
                        AddPreviewSegment(modeler, ringCurves, prev, cur);
                        prev = cur;
                    }
                    DisplayPreviewWire(doc, modeler, ringCurves, 0x00FFFF, outWireBodies);
                }
            }

            if (redraw) doc.GraphicsRedraw2();
            return totalCells;
        }

        private static void AddPreviewSegment(IModeler modeler, List<DispatchWrapper> curves, Point3D prev, Point3D cur)
        {
            Vector3D d = cur - prev;
            if (d.Length <= 1e-6) return;
            Vector3D dir = d.Normalized();
            var line = modeler.CreateLine(new double[] { M(prev.X), M(prev.Y), M(prev.Z) },
                                          new double[] { dir.X, dir.Y, dir.Z }) as ICurve;
            var trimmed = line != null
                ? line.CreateTrimmedCurve2(M(prev.X), M(prev.Y), M(prev.Z), M(cur.X), M(cur.Y), M(cur.Z)) as ICurve
                : null;
            if (trimmed != null)
                curves.Add(new DispatchWrapper(trimmed));
        }

        private static void DisplayPreviewWire(IModelDoc2 doc, IModeler modeler, List<DispatchWrapper> curves,
                                               int color, List<IBody2> outWireBodies)
        {
            if (curves.Count == 0) return;
            var wire = modeler.CreateWireBody(curves.ToArray(), 0) as IBody2;
            if (wire != null)
            {
                wire.Display3(doc, color, (int)swTempBodySelectOptions_e.swTempBodySelectOptionNone);
                outWireBodies.Add(wire);
            }
        }

        public static void ClearLivePreview(IModelDoc2 doc, List<IBody2> wireBodies, bool redraw = true)
        {
            if (wireBodies == null || wireBodies.Count == 0) return;
            foreach (IBody2 b in wireBodies)
            {
                if (b == null) continue;
                try { if (doc != null) b.Hide(doc); }
                catch { }
                try { Marshal.ReleaseComObject(b); }
                catch { }
            }
            wireBodies.Clear();
            if (redraw && doc != null) doc.GraphicsRedraw2();
        }

        private BuildResult Ok(BuildResult r, BuildMode mode, bool fallback, string msg)
        {
            r.Success = true; r.Mode = mode; r.UsedFallback = fallback; r.Message = msg;
            Log(msg);
            return r;
        }

        private BuildResult Fail(BuildResult r, string msg)
        {
            r.Success = false; r.Message = msg;
            Log("FAILED: " + msg);
            return r;
        }

        // =========================================================================================
        // Surface extraction
        // =========================================================================================

        /// <summary>
        /// Reads cone/cylinder parameters and the face's UV extent. Returns a frustum in mm whose axis points
        /// toward +Y (SolidWorks "up") when possible, so "bottom" is the lower end; u-range must be a full 2Ï€.
        /// <paramref name="outward"/> is true when the face's material-outward normal points away from the axis
        /// (convex/boss face), false for a bore.
        /// </summary>
        private ConeDefinition ExtractCone(IFace2 face, out bool outward)
        {
            var surf = face.GetSurface() as ISurface;
            if (surf == null) throw new InvalidOperationException("Face has no surface.");

            double[] prm;
            if (surf.IsCone())
            {
                prm = surf.ConeParams2 as double[];
                if (prm == null || prm.Length < 6) prm = surf.ConeParams as double[];
            }
            else if (surf.IsCylinder())
                prm = surf.CylinderParams as double[];
            else
                throw new NotSupportedException("Selected face is neither a cone nor a cylinder.");

            if (prm == null || prm.Length < 6) throw new InvalidOperationException("Could not read surface parameters.");

            Point3D o = new Point3D(Mm(prm[0]), Mm(prm[1]), Mm(prm[2]));
            Vector3D a = new Vector3D(prm[3], prm[4], prm[5]).Normalized();
            if (a.Y < -1e-9) a = a * -1.0;   // bottom = lower Y

            var uvb = face.GetUVBounds() as double[];
            if (uvb == null || uvb.Length < 4) throw new InvalidOperationException("Could not read face UV bounds.");
            double uMin = uvb[0], uMax = uvb[1], vMin = uvb[2], vMax = uvb[3];
            double deltaU = uMax - uMin;
            if (deltaU <= 1e-6)
                throw new InvalidOperationException("Face has zero angular extent.");

            const int nu = 5;
            double tLo = 0, rLo = 0, tHi = 0, rHi = 0;
            for (int k = 0; k < nu; k++)
            {
                double u = uMin + deltaU * k / (nu - 1);
                double t, r;
                Project(EvalPoint(surf, u, vMin), o, a, out t, out r); tLo += t / nu; rLo += r / nu;
                Project(EvalPoint(surf, u, vMax), o, a, out t, out r); tHi += t / nu; rHi += r / nu;
            }

            double tBase = Math.Min(tLo, tHi), tTop = Math.Max(tLo, tHi);
            double r1 = tLo <= tHi ? rLo : rHi;
            double r2 = tLo <= tHi ? rHi : rLo;
            double h = tTop - tBase;
            if (h < 1e-6) throw new InvalidOperationException("Face has zero axial extent.");

            // Align GridMathEngine's u = 0 with the face's actual angular span in 3D.
            double uMid = 0.5 * (uMin + uMax);
            double vMid = 0.5 * (vMin + vMax);
            Vector3D radStart = RadialAt(EvalPoint(surf, uMin, vMid), o, a);
            Vector3D radStep = RadialAt(EvalPoint(surf, uMin + 0.05 * deltaU, vMid), o, a);
            Vector3D radEnd = RadialAt(EvalPoint(surf, uMax, vMid), o, a);
            bool ccw = Vector3D.Dot(Vector3D.Cross(radStart, radStep), a) >= 0;
            bool fullWrap = Math.Abs(deltaU - GridMathEngine.TwoPi) < 1e-4;

            double uStart = 0.0;
            double uEnd = fullWrap ? GridMathEngine.TwoPi : deltaU;
            Vector3D refDir = (fullWrap || ccw) ? radStart : radEnd;

            var cone = new ConeDefinition(r1, r2, h, o + a * tBase, a, uStart, uEnd, refDir);
            outward = IsFaceNormalOutward(face, surf, uMid, vMid, cone);
            return cone;
        }

        private static Vector3D RadialAt(Point3D p, Point3D o, Vector3D a)
        {
            Vector3D d = p - o;
            return (d - a * Vector3D.Dot(d, a)).Normalized();
        }

        private static Point3D EvalPoint(ISurface s, double u, double v)
        {
            var r = s.Evaluate(u, v, 0, 0) as double[];
            if (r == null || r.Length < 3) throw new InvalidOperationException("ISurface.Evaluate failed at (" + u + "," + v + ").");
            return new Point3D(Mm(r[0]), Mm(r[1]), Mm(r[2]));
        }

        private static void Project(Point3D p, Point3D o, Vector3D a, out double t, out double r)
        {
            Vector3D d = p - o;
            t = Vector3D.Dot(d, a);
            r = (d - a * t).Length;
        }

        /// <summary>
        /// Determines whether the face's outward solid normal points away from the cone/cylinder axis.
        /// Uses analytical ISurface.Evaluate + IFace2.FaceInSurfaceSense (0 tessellation, &lt;0.1 ms),
        /// with tessellation kept only as a fallback.
        /// </summary>
        private bool IsFaceNormalOutward(IFace2 face, ISurface surf, double uMid, double vMid, ConeDefinition cone)
        {
            try
            {
                var ev = surf.Evaluate(uMid, vMid, 0, 0) as double[];
                if (ev != null && ev.Length >= 6)
                {
                    Point3D p = new Point3D(Mm(ev[0]), Mm(ev[1]), Mm(ev[2]));
                    Vector3D surfN = new Vector3D(ev[3], ev[4], ev[5]);
                    bool opposite = face.FaceInSurfaceSense();
                    Vector3D faceN = opposite ? (surfN * -1.0) : surfN;
                    Vector3D radial = RadialAt(p, cone.AxisOrigin, cone.AxisDirection);
                    if (radial.Length > 1e-9 && faceN.Length > 1e-9)
                        return Vector3D.Dot(faceN, radial) > 0.0;
                }
            }
            catch (Exception ex) { Log("Analytical normal check failed: " + ex.Message); }

            try
            {
                var tri = face.GetTessTriangles(true) as float[];
                var nrm = face.GetTessNorms() as float[];
                if (tri != null && nrm != null && tri.Length >= 3 && nrm.Length >= 3)
                {
                    Point3D p = new Point3D(Mm(tri[0]), Mm(tri[1]), Mm(tri[2]));
                    Vector3D n = new Vector3D(nrm[0], nrm[1], nrm[2]);
                    double t, r;
                    Project(p, cone.AxisOrigin, cone.AxisDirection, out t, out r);
                    Vector3D radial = (p - cone.AxisOrigin) - cone.AxisDirection * t;
                    if (radial.Length > 1e-9) return Vector3D.Dot(n, radial) > 0;
                }
            }
            catch (Exception ex) { Log("Tessellation normal check failed: " + ex.Message); }
            Log("WARNING: could not determine face normal direction; assuming outward (boss) face.");
            return true;
        }

        // =========================================================================================
        // 3D sketch preview
        // =========================================================================================
        private void DrawSketch(IModelDoc2 doc, GridMathEngine engine, List<CellLoop2D> loops)
        {
            ISketchManager sm = doc.SketchManager;
            doc.ClearSelection2(true);
            sm.Insert3DSketch(true);
            sm.AddToDB = true;
            int segs = 0;
            try
            {
                foreach (CellLoop2D c in loops)
                {
                    int n = c.Vertices.Count;
                    for (int i = 0; i < n; i++)
                    {
                        UV a = c.Vertices[i], b = c.Vertices[(i + 1) % n];
                        // follow the surface: subdivide in u (â‰ˆ5Â° steps) so chords hug the cone
                        int k = 1 + (int)Math.Ceiling(Math.Abs(b.U - a.U) / (5.0 * Math.PI / 180.0));
                        Point3D prev = engine.EvaluateCone(a.U, a.V).Point;
                        for (int s = 1; s <= k; s++)
                        {
                            double f = (double)s / k;
                            Point3D cur = (s == k) ? engine.EvaluateCone(b.U, b.V).Point
                                                   : engine.EvaluateCone(a.U + f * (b.U - a.U), a.V + f * (b.V - a.V)).Point;
                            sm.CreateLine(M(prev.X), M(prev.Y), M(prev.Z), M(cur.X), M(cur.Y), M(cur.Z));
                            segs++;
                            prev = cur;
                        }
                    }
                }
            }
            finally
            {
                sm.AddToDB = false;
                sm.Insert3DSketch(true);   // exit sketch (toggle)
            }
            doc.GraphicsRedraw2();
            Log("3D sketch: " + segs + " segments.");
        }

        // =========================================================================================
        // Solid pipeline
        // =========================================================================================
        /// <summary>
        /// Builds the modified solid body completely in memory for MacroFeature.Regenerate.
        /// Never calls CreateFeatureFromBody3 or InsertDeleteBody2. Returns the validated IBody2,
        /// or null with <paramref name="errorMsg"/> set on failure.
        /// </summary>
        public IBody2 BuildSolidBodyInMemory(IModelDoc2 doc, GridParameters p, IBody2 explicitEditBody, out string errorMsg)
        {
            errorMsg = null;
            const int batchSize = 25;
            UserProgressBar pb = null;
            var totalSw = Stopwatch.StartNew();
            long setupMs = 0, setupBoxMs = 0, setupCopyMs = 0, setupExtractMs = 0, setupMathMs = 0;
            long shellMs = 0, prismMs = 0, intersectMs = 0, boolMs = 0, validateMs = 0;
            var prismTimings = new PrismTimings();
            int totalCells = 0;

            try
            {
                Log("============================================================");
                Log("MacroFeature Regenerate started: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                Log(string.Format("Params: pattern={0} dir={1} side={2} mm angle={3} deg rib={4} mm depth={5} mm topMargin={6} mm botMargin={7} mm stagger={8}",
                    p.PatternType, p.Direction, p.PolygonSideMm, p.PatternAngleDeg,
                    p.RibThicknessMm, p.PocketDepthMm, p.TopMarginMm, p.BottomMarginMm, p.StaggerOddRows));

                if (doc == null) throw new InvalidOperationException("Active document is null.");
                var modeler = _app.GetModeler() as IModeler;
                var mu = _app.GetMathUtility() as IMathUtility;
                if (modeler == null || mu == null) throw new InvalidOperationException("IModeler / IMathUtility unavailable.");

                List<object> faces = (p.SelectedFaces != null && p.SelectedFaces.Count > 0)
                    ? p.SelectedFaces
                    : (p.SelectedFace != null ? new List<object> { p.SelectedFace } : new List<object>());
                if (faces.Count == 0) throw new InvalidOperationException("No target face selected.");

                IBody2 origBody = explicitEditBody;
                if (origBody == null)
                {
                    var firstFace = faces[0] as IFace2;
                    if (firstFace != null) origBody = firstFace.GetBody() as IBody2;
                }
                if (origBody == null) throw new InvalidOperationException("Target body is unavailable.");

                var setupSw = Stopwatch.StartNew();
                int origFaces = origBody.GetFaceCount();
                double[] origBox = origBody.GetBodyBox() as double[];
                bool origIsTemp = false;
                try { origIsTemp = origBody.IsTemporaryBody(); } catch { }
                setupSw.Stop();
                setupBoxMs = setupSw.ElapsedMilliseconds;
                Log(string.Format("Edit body '{0}': faces={1}, isTemp={2}, bbox={3}",
                    origBody.Name, origFaces, origIsTemp, FormatBoxMm(origBox)));

                // Avoid eager Copy2(true) on the edit body; lazily copy only if a direct boolean rejects a non-temp body.
                IBody2 target = origBody;
                setupCopyMs = 0;

                bool pocket = p.Direction == GridDirection.CutPocket;
                double depth = p.PocketDepthMm;
                double overshoot = Math.Max(0.5, 0.1 * depth);
                double free = pocket ? overshoot : depth;
                double mat = pocket ? depth : overshoot;
                double reachOut = Math.Max(2.0, free + 2.0);
                double reachIn = Math.Max(2.0, mat + 2.0);

                // Pre-extract cones and cell loops for accurate progress bar count.
                var work = new List<FaceBuildWork>();
                int totalSteps = 1;
                foreach (object faceObj in faces)
                {
                    var face = faceObj as IFace2;
                    if (face == null) continue;
                    bool outward;
                    setupSw.Restart();
                    ConeDefinition cone = ExtractCone(face, out outward);
                    setupSw.Stop();
                    setupExtractMs += setupSw.ElapsedMilliseconds;

                    setupSw.Restart();
                    var engine = new GridMathEngine(cone, p);
                    List<CellLoop2D> loops2 = engine.GenerateCellLoops();
                    List<CellLoop3D> loops3 = engine.GenerateCellLoops3D(loops2);
                    setupSw.Stop();
                    setupMathMs += setupSw.ElapsedMilliseconds;

                    totalCells += loops3.Count;
                    int batches = (loops3.Count + batchSize - 1) / batchSize;
                    totalSteps += (pocket ? 0 : 1) + loops3.Count + batches + (pocket ? 0 : 1);
                    work.Add(new FaceBuildWork { Cone = cone, Outward = outward, Engine = engine, Loops2 = loops2, Loops3 = loops3 });
                }
                if (work.Count == 0) throw new InvalidOperationException("No valid conical/cylindrical faces found.");

                try
                {
                    _app.GetUserProgressBar(out pb);
                    if (pb != null) pb.Start(0, totalSteps, "GridSurfaceGen: Rebuilding MacroFeature...");
                }
                catch { pb = null; }

                setupMs = totalSw.ElapsedMilliseconds;
                int step = 0;
                var sw = new Stopwatch();
                for (int fi = 0; fi < work.Count; fi++)
                {
                    FaceBuildWork w = work[fi];
                    double sgn = w.Outward ? 1.0 : -1.0;

                    IBody2 shell = null;
                    if (!pocket)
                    {
                        if (pb != null) pb.UpdateTitle("GridSurfaceGen: Building frustum shell...");
                        sw.Restart();
                        shell = MakeShell(modeler, mu, w.Cone, w.Engine, sgn, free, mat, 0.0, 0.0);
                        sw.Stop();
                        shellMs += sw.ElapsedMilliseconds;
                        step++;
                        if (pb != null) pb.UpdateProgress(step);
                    }

                    sw.Restart();
                    List<IBody2> prisms = BuildPrismsBatched(modeler, mu, w.Engine, w.Loops2, w.Loops3,
                        sgn, reachOut, reachIn, pb, ref step, prismTimings);
                    sw.Stop();
                    prismMs += sw.ElapsedMilliseconds;

                    if (pocket)
                    {
                        long mergeMs = 0, finalCutMs = 0;
                        IBody2 fallbackSource = (fi == 0) ? origBody : (target.Copy2(true) as IBody2);
                        target = CutPocketFast(doc, modeler, mu, w.Cone, w.Engine, sgn, depth, overshoot,
                            target, fallbackSource, prisms, shell, batchSize, double.NaN, origFaces, pb, ref step, ref mergeMs, ref finalCutMs);
                        intersectMs += mergeMs;
                        boolMs += finalCutMs;
                    }
                    else
                    {
                        shell = BatchCut(shell, prisms, batchSize, "carve rib", pb, ref step, ref boolMs);
                        if (pb != null) pb.UpdateTitle("GridSurfaceGen: Adding rib lattice...");
                        sw.Restart();
                        try
                        {
                            target = BoolOp(target, shell, swBodyOperationType_e.SWBODYADD, "add rib lattice");
                        }
                        catch (Exception ex)
                        {
                            bool isTemp = false;
                            try { isTemp = target.IsTemporaryBody(); } catch { }
                            if (isTemp) throw;

                            var copySw = Stopwatch.StartNew();
                            IBody2 copied = target.Copy2(true) as IBody2;
                            copySw.Stop();
                            Log(string.Format("  Direct add rib on non-temp editBody failed ({0}); copied via Copy2(true) in {1} ms and retrying.",
                                ex.Message, copySw.ElapsedMilliseconds));
                            if (copied == null) throw;
                            target = BoolOp(copied, shell, swBodyOperationType_e.SWBODYADD, "add rib lattice");
                        }
                        sw.Stop();
                        boolMs += sw.ElapsedMilliseconds;
                        step++;
                        if (pb != null) pb.UpdateProgress(step);
                    }
                }

                if (pb != null) pb.UpdateTitle("GridSurfaceGen: Validating result body...");
                sw.Restart();
                ValidateResultBody(doc, target, p.Direction, double.NaN, origFaces, origBox, false);
                sw.Stop();
                validateMs = sw.ElapsedMilliseconds;
                step++;
                if (pb != null) pb.UpdateProgress(step);

                return target;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                Log("REGENERATE FAILED: " + ex.Message);
                Log(ex.ToString());
                return null;
            }
            finally
            {
                totalSw.Stop();
                if (pb != null)
                {
                    try { pb.End(); }
                    catch { }
                }

                double denom = totalCells > 0 ? totalCells : 1.0;
                Log("--- Regenerate timing breakdown ---");
                Log(string.Format("  Setup total           : {0} ms (bbox={1}, copy={2}, extract={3}, math={4})",
                    setupMs, setupBoxMs, setupCopyMs, setupExtractMs, setupMathMs));
                Log(string.Format("  Shell frustum         : {0} ms", shellMs));
                Log(string.Format("  (a) Prisms ({0})      : {1} ms total ({2:F2} ms/cell) [{3}]",
                    totalCells, prismMs, prismMs / denom, prismTimings.Method ?? "unknown"));
                Log(string.Format("      - curves          : {0} ms", prismTimings.CurvesMs));
                Log(string.Format("      - sheet           : {0} ms", prismTimings.SheetMs));
                Log(string.Format("      - sew             : {0} ms", prismTimings.SewMs));
                Log(string.Format("      - extrude         : {0} ms", prismTimings.ExtrudeMs));
                Log(string.Format("  (b) Tool merge        : {0} ms total ({1:F2} ms/cell)", intersectMs, intersectMs / denom));
                Log(string.Format("  (c) Final cut         : {0} ms total", boolMs));
                Log(string.Format("  Validate              : {0} ms", validateMs));
                Log(string.Format("  TOTAL                 : {0} ms", totalSw.ElapsedMilliseconds));
                FlushBuildLog();
            }
        }

        private sealed class PrismTimings
        {
            public long CurvesMs;
            public long SheetMs;
            public long SewMs;
            public long ExtrudeMs;
            public string Method;
        }

        private sealed class PrismSpec
        {
            public Point3D[] QTop;
            public Point3D[] QBot;
            public Point3D TopOrigin;
            public Vector3D D;
            public Vector3D RefDir;
            public double LengthMm;
        }

        private sealed class FaceBuildWork
        {
            public ConeDefinition Cone;
            public bool Outward;
            public GridMathEngine Engine;
            public List<CellLoop2D> Loops2;
            public List<CellLoop3D> Loops3;
        }

        private void BuildSolid(IModelDoc2 doc, IFace2 face, ConeDefinition cone, bool outward, GridMathEngine engine,
                                GridParameters p, List<CellLoop2D> loops2, List<CellLoop3D> loops3)
        {
            const int batchSize = 25;

            var modeler = _app.GetModeler() as IModeler;
            var mu = _app.GetMathUtility() as IMathUtility;
            if (modeler == null || mu == null) throw new InvalidOperationException("IModeler / IMathUtility unavailable.");

            var origBody = face.GetBody() as IBody2;
            if (origBody == null) throw new InvalidOperationException("Face has no parent body.");

            int origFaces = origBody.GetFaceCount();
            double origVolMm3 = GetBodyVolumeMm3(doc, origBody);
            Log(string.Format("Original body '{0}': faces={1}, volume={2:F2} mm^3", origBody.Name, origFaces, origVolMm3));

            var target = origBody.Copy2(true) as IBody2;   // never touch the live body until commit
            if (target == null) throw new InvalidOperationException("Body.Copy2 failed.");

            bool pocket = p.Direction == GridDirection.CutPocket;
            double sgn = outward ? 1.0 : -1.0;                        // face-outward = sgn * engine normal
            double depth = p.PocketDepthMm;
            double overshoot = Math.Max(0.5, 0.1 * depth);            // clears coplanar/coincident faces
            double free = pocket ? overshoot : depth;                 // offset on the open side
            double mat = pocket ? depth : overshoot;                  // offset into the material

            int nCells = loops3.Count;
            int batchCount = (nCells + batchSize - 1) / batchSize;
            int totalSteps = nCells + batchCount + 2;
            int step = 0;

            UserProgressBar pb = null;
            try
            {
                _app.GetUserProgressBar(out pb);
                if (pb != null)
                    pb.Start(0, totalSteps, "GridSurfaceGen: Building geometry...");
            }
            catch (Exception ex)
            {
                Log("WARNING: could not start progress bar: " + ex.Message);
                pb = null;
            }

            long shellMs = 0, prismMs = 0, intersectMs = 0, boolMs = 0, commitMs = 0;
            var prismTimings = new PrismTimings();
            var totalSw = Stopwatch.StartNew();

            try
            {
                var sw = new Stopwatch();
                IBody2 shell = null;
                if (!pocket)
                {
                    // (a) Shell frustum band
                    if (pb != null) pb.UpdateTitle("GridSurfaceGen: Building frustum shell...");
                    sw.Restart();
                    shell = MakeShell(modeler, mu, cone, engine, sgn, free, mat);
                    sw.Stop();
                    shellMs = sw.ElapsedMilliseconds;
                    Log(string.Format("Shell built in {0} ms (faces={1}, vol={2:F2} mm^3).",
                        shellMs, shell.GetFaceCount(), GetBodyVolumeMm3(doc, shell)));
                    step++;
                    if (pb != null) pb.UpdateProgress(step);
                }

                // (b) Build cell prisms (batched planar-sheet sewing with per-prism/extrude fallback)
                double reachOut = Math.Max(2.0, free + 2.0);
                double reachIn = Math.Max(2.0, mat + 2.0);
                sw.Restart();
                List<IBody2> prisms = BuildPrismsBatched(modeler, mu, engine, loops2, loops3,
                    sgn, reachOut, reachIn, pb, ref step, prismTimings);
                sw.Stop();
                prismMs = sw.ElapsedMilliseconds;

                // (c) Fast single-subtract pocket cut or rib carve
                // (d) Validate & commit
                if (pocket)
                {
                    target = CutPocketFast(doc, modeler, mu, cone, engine, sgn, depth, overshoot,
                        target, origBody, prisms, shell, batchSize, origVolMm3, origFaces, pb, ref step, ref intersectMs, ref boolMs);

                    if (pb != null) pb.UpdateTitle("GridSurfaceGen: Validating and committing body...");
                    sw.Restart();
                    Commit(doc, origBody, target, p.Direction, origVolMm3, origFaces);
                    sw.Stop();
                    commitMs = sw.ElapsedMilliseconds;
                }
                else
                {
                    shell = BatchCut(shell, prisms, batchSize, "carve rib", pb, ref step, ref boolMs);

                    if (pb != null) pb.UpdateTitle("GridSurfaceGen: Inserting rib lattice body...");
                    sw.Restart();
                    CommitRibShell(doc, origBody, shell);
                    sw.Stop();
                    commitMs = sw.ElapsedMilliseconds;
                }
                step++;
                if (pb != null) pb.UpdateProgress(step);
            }
            finally
            {
                totalSw.Stop();
                if (pb != null)
                {
                    try { pb.End(); }
                    catch { }
                }

                double denom = nCells > 0 ? nCells : 1.0;
                Log("--- Timing breakdown ---");
                Log(string.Format("  Shell frustum    : {0} ms", shellMs));
                Log(string.Format("  (a) Prisms ({0}) : {1} ms total ({2:F2} ms/cell) [{3}]",
                    nCells, prismMs, prismMs / denom, prismTimings.Method ?? "unknown"));
                Log(string.Format("      - curves     : {0} ms", prismTimings.CurvesMs));
                Log(string.Format("      - sheet      : {0} ms", prismTimings.SheetMs));
                Log(string.Format("      - sew        : {0} ms", prismTimings.SewMs));
                Log(string.Format("      - extrude    : {0} ms", prismTimings.ExtrudeMs));
                Log(string.Format("  (b) Tool merge   : {0} ms total ({1:F2} ms/cell)", intersectMs, intersectMs / denom));
                Log(string.Format("  (c) Final cut    : {0} ms total", boolMs));
                Log(string.Format("  Validate+Cmt     : {0} ms", commitMs));
                Log(string.Format("  TOTAL            : {0} ms", totalSw.ElapsedMilliseconds));
            }
        }

        /// <summary>
        /// Fast Cut Pocket path: carves all prisms out of a lightweight 6-face ribShell, subtracts that
        /// carved lattice from a slightly thicker solidBand to yield ONE single connected pocket tool,
        /// and performs ONE single MatchedBoolean4 subtract against the main body. Falls back to
        /// per-cell intersect + BatchCut if the carrier-connected tool collides or fails validation.
        /// </summary>
        private IBody2 CutPocketFast(IModelDoc2 doc, IModeler modeler, IMathUtility mu, ConeDefinition cone,
                                     GridMathEngine engine, double sgn, double depth, double overshoot,
                                     IBody2 target, IBody2 fallbackSource, List<IBody2> prisms, IBody2 pocketShell, int batchSize,
                                     double origVolMm3, int origFaces, UserProgressBar pb,
                                     ref int step, ref long mergeMs, ref long finalCutMs)
        {
            var sw = new Stopwatch();

            try
            {
                if (pb != null) pb.UpdateTitle("GridSurfaceGen: Building combined pocket tool...");
                sw.Restart();

                // Build padded ribShell so it never shares coplanar faces with solidBand during subtraction.
                double ribFree = 0.5 * overshoot;
                double ribMat = depth + 0.5;
                IBody2 ribShell = MakeShell(modeler, mu, cone, engine, sgn, ribFree, ribMat, 1.0, 0.01);

                long carveMs = 0;
                ribShell = BatchCut(ribShell, prisms, batchSize, "carve pocket lattice", pb, ref step, ref carveMs);

                // solidBand spans depth inward and 1.5*overshoot outward; subtracting carvedRibShell leaves all
                // pocket plugs joined by a thin outer carrier ring in ONE solid body.
                double bandFree = 1.5 * overshoot;
                IBody2 solidBand = MakeShell(modeler, mu, cone, engine, sgn, bandFree, depth, 0.0, 0.0);
                IBody2 combinedTool = BoolOp(solidBand, ribShell, swBodyOperationType_e.SWBODYCUT, "build combined pocket tool");

                sw.Stop();
                mergeMs += sw.ElapsedMilliseconds;
                Log(string.Format("  Combined pocket tool built in {0} ms (carve={1} ms, faces={2}).",
                    sw.ElapsedMilliseconds, carveMs, combinedTool.GetFaceCount()));

                if (pb != null) pb.UpdateTitle("GridSurfaceGen: Subtracting combined pocket tool...");
                sw.Restart();
                IBody2 next = null;
                int err = 0;
                try
                {
                    object raw = target.MatchedBoolean4((int)swBodyOperationType_e.SWBODYCUT,
                        new DispatchWrapper[] { new DispatchWrapper(combinedTool) }, 0, null, null, 0.0, out err);
                    if (err == 0)
                        next = TryPickLargestBody(raw, "single final pocket cut");
                }
                catch (Exception ex)
                {
                    Log("  Single MatchedBoolean4 threw (" + ex.Message + "); trying Operations2.");
                    err = -1;
                }

                if (next == null)
                {
                    bool isTemp = false;
                    try { isTemp = target.IsTemporaryBody(); } catch { }
                    if (!isTemp)
                    {
                        var copySw = Stopwatch.StartNew();
                        IBody2 copied = target.Copy2(true) as IBody2;
                        copySw.Stop();
                        Log(string.Format("  Direct subtract on non-temp editBody failed (err={0}); copied via Copy2(true) in {1} ms and retrying.",
                            err, copySw.ElapsedMilliseconds));
                        if (copied != null)
                        {
                            target = copied;
                            try
                            {
                                object raw = target.MatchedBoolean4((int)swBodyOperationType_e.SWBODYCUT,
                                    new DispatchWrapper[] { new DispatchWrapper(combinedTool) }, 0, null, null, 0.0, out err);
                                if (err == 0)
                                    next = TryPickLargestBody(raw, "single final pocket cut");
                            }
                            catch (Exception ex)
                            {
                                Log("  Retry MatchedBoolean4 threw (" + ex.Message + "); trying Operations2.");
                                err = -1;
                            }
                        }
                    }
                }

                if (next == null)
                {
                    Log(string.Format("  Single MatchedBoolean4 returned err={0} ({1}); trying single Operations2.",
                        err, (swBodyOperationError_e)err));
                    next = BoolOp(target, combinedTool, swBodyOperationType_e.SWBODYCUT, "single final pocket cut");
                }
                sw.Stop();
                finalCutMs += sw.ElapsedMilliseconds;
                Log(string.Format("  Single final pocket subtract completed in {0} ms.", sw.ElapsedMilliseconds));

                if (next == null || next.GetType() != (int)swBodyType_e.swSolidBody || next.GetFaceCount() <= 0)
                    throw new InvalidOperationException("Fast single-tool pocket cut produced an invalid/empty body.");
                return next;
            }
            catch (Exception ex)
            {
                Log("WARNING: Fast single-tool Cut Pocket failed (" + ex.Message + "); falling back to per-cell intersect + BatchCut.");
                IBody2 targetBackup = (fallbackSource != null) ? (fallbackSource.Copy2(true) as IBody2) : null;
                if (targetBackup == null) throw;

                if (pocketShell == null)
                    pocketShell = MakeShell(modeler, mu, cone, engine, sgn, overshoot, depth, 0.0, 0.0);

                var tools = new List<IBody2>(prisms.Count);
                sw.Restart();
                for (int ci = 0; ci < prisms.Count; ci++)
                {
                    IBody2 shellCopy = pocketShell.Copy2(true) as IBody2;
                    if (shellCopy == null) throw new InvalidOperationException("Shell Copy2 failed at cell " + ci + ".");
                    tools.Add(BoolOp(prisms[ci], shellCopy, swBodyOperationType_e.SWBODYINTERSECT, "pocket tool " + ci));
                }
                sw.Stop();
                mergeMs += sw.ElapsedMilliseconds;

                return BatchCut(targetBackup, tools, batchSize, "cut pocket fallback", pb, ref step, ref finalCutMs);
            }
        }

        private IBody2 BatchCut(IBody2 target, List<IBody2> tools, int batchSize, string label,
                                UserProgressBar pb, ref int step, ref long boolMs)
        {
            int total = tools.Count;
            int totalBatches = (total + batchSize - 1) / batchSize;

            for (int start = 0, bi = 0; start < total; start += batchSize, bi++)
            {
                int count = Math.Min(batchSize, total - start);
                if (pb != null)
                    pb.UpdateTitle(string.Format("GridSurfaceGen: {0} batch {1}/{2} ({3} tools)...", label, bi + 1, totalBatches, count));

                IBody2 backup = target.Copy2(true) as IBody2;
                var wrappers = new DispatchWrapper[count];
                for (int i = 0; i < count; i++)
                    wrappers[i] = new DispatchWrapper(tools[start + i]);

                var sw = Stopwatch.StartNew();
                int err = 0;
                object raw = null;
                try
                {
                    raw = target.MatchedBoolean4((int)swBodyOperationType_e.SWBODYCUT, wrappers, 0, null, null, 0.0, out err);
                }
                catch (Exception ex)
                {
                    Log(string.Format("  Batch {0} {1}/{2}: MatchedBoolean4 threw: {3}", label, bi + 1, totalBatches, ex.Message));
                    err = -1;
                }

                IBody2 next = null;
                if (err == 0)
                    next = TryPickLargestBody(raw, label + " batch " + (bi + 1));

                if (next != null)
                {
                    sw.Stop();
                    boolMs += sw.ElapsedMilliseconds;
                    target = next;
                    Log(string.Format("  Batch {0} {1}/{2} ({3} tools): MatchedBoolean4 OK in {4} ms", label, bi + 1, totalBatches, count, sw.ElapsedMilliseconds));
                }
                else
                {
                    string errName = ((swBodyOperationError_e)err).ToString();
                    Log(string.Format("  Batch {0} {1}/{2}: MatchedBoolean4 failed (err={3} [{4}]); falling back to 1-by-1 Operations2.",
                        label, bi + 1, totalBatches, err, errName));
                    if (backup == null) throw new InvalidOperationException("Target backup Copy2 failed before 1-by-1 fallback.");
                    target = backup;
                    for (int i = 0; i < count; i++)
                        target = BoolOp(target, tools[start + i], swBodyOperationType_e.SWBODYCUT, label + " cell " + (start + i));
                    sw.Stop();
                    boolMs += sw.ElapsedMilliseconds;
                    Log(string.Format("  Batch {0} {1}/{2}: 1-by-1 Operations2 fallback finished in {3} ms", label, bi + 1, totalBatches, sw.ElapsedMilliseconds));
                }

                step++;
                if (pb != null) pb.UpdateProgress(step);
            }

            return target;
        }

        private IBody2 TryPickLargestBody(object r, string what)
        {
            var arr = r as object[];
            if (arr == null || arr.Length == 0) return null;
            if (arr.Length == 1) return arr[0] as IBody2;

            IBody2 best = null;
            int maxFaces = -1;
            int tieCount = 0;
            for (int i = 0; i < arr.Length; i++)
            {
                var b = arr[i] as IBody2;
                if (b == null) continue;
                int fc = b.GetFaceCount();
                if (fc > maxFaces)
                {
                    maxFaces = fc;
                    best = b;
                    tieCount = 1;
                }
                else if (fc == maxFaces)
                {
                    tieCount++;
                }
            }

            if (tieCount == 1 && best != null)
            {
                Log(string.Format("WARNING: Boolean ({0}) returned {1} bodies; picking largest by face count ({2} faces).", what, arr.Length, maxFaces));
                return best;
            }

            Log(string.Format("WARNING: Boolean ({0}) returned {1} bodies (face-count tie at {2}); breaking tie by volume.", what, arr.Length, maxFaces));
            best = null;
            double bestVol = -1.0;
            for (int i = 0; i < arr.Length; i++)
            {
                var b = arr[i] as IBody2;
                if (b == null || b.GetFaceCount() != maxFaces) continue;
                double v = BodyVolumeMm3(b);
                if (double.IsNaN(v)) v = 0.0;
                if (best == null || v > bestVol)
                {
                    best = b;
                    bestVol = v;
                }
            }
            return best;
        }

        /// <summary>Runs Operations2 on <paramref name="a"/> with <paramref name="b"/>; returns the largest result body.</summary>
        private IBody2 BoolOp(IBody2 a, IBody2 b, swBodyOperationType_e op, string what)
        {
            if (a == null || b == null) throw new InvalidOperationException("Boolean (" + what + "): null operand.");
            int err = 0;
            object r = a.Operations2((int)op, b, out err);
            var arr = r as object[];
            if (err != 0 || arr == null || arr.Length == 0)
            {
                string errName = ((swBodyOperationError_e)err).ToString();
                throw new InvalidOperationException(string.Format(
                    "Boolean {0} failed (Operations2 error code {1} ({2}), results={3}).",
                    what, err, errName, arr == null ? "null" : arr.Length.ToString()));
            }
            IBody2 res = TryPickLargestBody(r, what);
            if (res == null) throw new InvalidOperationException("Boolean (" + what + "): result is not a body.");
            return res;
        }

        // ---- shell (frustum band between two offset cones, trimmed to angular span for partial faces) --
        private IBody2 MakeShell(IModeler modeler, IMathUtility mu, ConeDefinition cone, GridMathEngine engine,
                                 double sgn, double free, double mat, double axialPadMm = 0.0, double anglePadRad = 0.0)
        {
            double tA = engine.AxialAt(0.0) - axialPadMm;
            double tB = engine.AxialAt(1.0) + axialPadMm;
            double cosA = cone.Height / cone.SlantLength;

            double[] rFree = { cone.RadiusAt(tA) + sgn * free / cosA, cone.RadiusAt(tB) + sgn * free / cosA };
            double[] rMat = { cone.RadiusAt(tA) - sgn * mat / cosA, cone.RadiusAt(tB) - sgn * mat / cosA };
            double[] outer = { Math.Max(rFree[0], rMat[0]), Math.Max(rFree[1], rMat[1]) };
            double[] inner = { Math.Min(rFree[0], rMat[0]), Math.Min(rFree[1], rMat[1]) };
            if (outer[0] <= 1e-6 && outer[1] <= 1e-6) throw new InvalidOperationException("Shell radii collapse.");

            Point3D origin = cone.AxisOrigin + cone.AxisDirection * tA;
            double h = tB - tA;

            IBody2 body = MakeFrustum(modeler, origin, cone.AxisDirection, outer[0], outer[1], h);
            if (inner[0] > 1e-6 && inner[1] > 1e-6)
            {
                // Extend core 1 mm past both ends along the cone slope so end caps are never coplanar during CUT.
                double drPerMm = (inner[1] - inner[0]) / h;
                double rCore1 = Math.Max(0.0, inner[0] - drPerMm);
                double rCore2 = Math.Max(0.0, inner[1] + drPerMm);
                Point3D coreOrigin = cone.AxisOrigin + cone.AxisDirection * (tA - 1.0);
                IBody2 core = MakeFrustum(modeler, coreOrigin, cone.AxisDirection, rCore1, rCore2, h + 2.0);
                body = BoolOp(body, core, swBodyOperationType_e.SWBODYCUT, "hollow shell");
            }

            if (!cone.IsFullWrap)
            {
                double uStart = cone.UStart - anglePadRad;
                double uEnd = cone.UEnd + anglePadRad;
                if (uEnd - uStart < GridMathEngine.TwoPi - 1e-4)
                {
                    double rBig = Math.Max(outer[0], outer[1]) * 1.5 + 5.0;
                    IBody2 sector = MakeSectorPrism(modeler, mu, cone, tA - 1.0, tB + 1.0, rBig, uStart, uEnd);
                    body = BoolOp(body, sector, swBodyOperationType_e.SWBODYINTERSECT, "trim shell to angular span");
                }
            }
            return body;
        }

        private IBody2 MakeSectorPrism(IModeler modeler, IMathUtility mu, ConeDefinition cone,
                                       double tMin, double tMax, double rBig, double uStart, double uEnd)
        {
            Vector3D a = cone.AxisDirection;
            Vector3D e1 = cone.ReferenceDirection.Value;
            Vector3D e2 = Vector3D.Cross(a, e1);
            double span = uEnd - uStart;

            int segs = Math.Max(4, (int)Math.Ceiling(span / (15.0 * Math.PI / 180.0)));
            Point3D topOrigin = cone.AxisOrigin + a * tMax;
            var pts = new Point3D[segs + 2];
            pts[0] = topOrigin;
            for (int k = 0; k <= segs; k++)
            {
                double u = uStart + span * k / segs;
                pts[k + 1] = topOrigin + (e1 * Math.Cos(u) + e2 * Math.Sin(u)) * rBig;
            }
            return ExtrudePolygon(modeler, mu, pts, topOrigin, a * -1.0, e1, tMax - tMin);
        }

        /// <summary>
        /// Frustum/cylinder solid. Dimension layouts (metres): cone {origin xyz, axis xyz, baseR, topR, h},
        /// cylinder {origin xyz, axis xyz, r, h}. The result volume is checked against the analytic value so a wrong
        /// array layout is caught immediately instead of producing silent garbage.
        /// </summary>
        private IBody2 MakeFrustum(IModeler modeler, Point3D origin, Vector3D axis, double r1, double r2, double h)
        {
            r1 = Math.Max(r1, 0); r2 = Math.Max(r2, 0);
            IBody2 b;
            if (Math.Abs(r1 - r2) < 1e-9)
            {
                double[] d = { M(origin.X), M(origin.Y), M(origin.Z), axis.X, axis.Y, axis.Z, M(r1), M(h) };
                b = modeler.CreateBodyFromCyl(d) as IBody2;
            }
            else
            {
                double[] d = { M(origin.X), M(origin.Y), M(origin.Z), axis.X, axis.Y, axis.Z, M(r1), M(r2), M(h) };
                b = modeler.CreateBodyFromCone(d) as IBody2;
            }
            if (b == null) throw new InvalidOperationException("IModeler failed to create frustum body.");

            double expected = Math.PI * h / 3.0 * (r1 * r1 + r1 * r2 + r2 * r2);   // mm^3
            double vol = BodyVolumeMm3(b);
            if (!double.IsNaN(vol) && Math.Abs(vol - expected) > 0.01 * expected)
                throw new InvalidOperationException(string.Format(
                    "Frustum body volume {0:F1} mm^3 differs from expected {1:F1} mm^3 (check CreateBodyFromCone dimension layout).", vol, expected));
            return b;
        }

        private static double BodyVolumeMm3(IBody2 b)
        {
            try
            {
                var mp = b.GetMassProperties(1.0) as double[];
                if (mp != null && mp.Length > 3) return mp[3] * 1e9;   // m^3 -> mm^3
            }
            catch { }
            return double.NaN;
        }

        private double GetBodyVolumeMm3(IModelDoc2 doc, IBody2 body)
        {
            if (body == null) return double.NaN;
            double v = BodyVolumeMm3(body);
            if (!double.IsNaN(v) && v > 0.0) return v;

            try
            {
                IMassProperty mp = doc.Extension.CreateMassProperty();
                if (mp != null)
                {
                    mp.UseSystemUnits = true;
                    if (mp.AddBodies(new DispatchWrapper[] { new DispatchWrapper(body) }))
                    {
                        double mv = mp.Volume * 1e9;   // m^3 -> mm^3
                        if (!double.IsNaN(mv) && mv > 0.0) return mv;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("IMassProperty fallback failed: " + ex.Message);
            }
            return v;
        }

        // ---- cell prisms (batched planar-sheet sewing with per-prism/extrude fallback) --------------
        private static PrismSpec ComputePrismSpec(GridMathEngine engine, CellLoop2D c2, CellLoop3D c3,
                                                  double sgn, double reachOut, double reachIn)
        {
            int n = c3.Vertices.Count;

            // average face-outward normal and centroid (mm)
            Vector3D dSum = new Vector3D(0, 0, 0);
            double cx = 0, cy = 0, cz = 0, cu = 0, cv = 0;
            for (int i = 0; i < n; i++)
            {
                dSum = dSum + c3.Normals[i] * sgn;
                cx += c3.Vertices[i].X / n; cy += c3.Vertices[i].Y / n; cz += c3.Vertices[i].Z / n;
                cu += c2.Vertices[i].U / n; cv += c2.Vertices[i].V / n;
            }
            Vector3D d = dSum.Normalized();
            Point3D cen = new Point3D(cx, cy, cz);

            // s-range of the surface patch along d (vertices, edge midpoints, centroid)
            double sMin = double.MaxValue, sMax = double.MinValue;
            Action<Point3D> acc = delegate(Point3D q)
            {
                double s = Vector3D.Dot(q - cen, d);
                if (s < sMin) sMin = s;
                if (s > sMax) sMax = s;
            };
            for (int i = 0; i < n; i++)
            {
                acc(c3.Vertices[i]);
                UV a = c2.Vertices[i], b = c2.Vertices[(i + 1) % n];
                acc(engine.EvaluateCone(0.5 * (a.U + b.U), 0.5 * (a.V + b.V)).Point);
            }
            acc(engine.EvaluateCone(cu, cv).Point);

            double sTop = sMax + reachOut;
            double sBot = sMin - reachIn;
            double len = sTop - sBot;

            Vector3D helper = Math.Abs(d.X) < 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 1, 0);
            Vector3D b1 = (helper - d * Vector3D.Dot(helper, d)).Normalized();

            var qTop = new Point3D[n];
            for (int i = 0; i < n; i++)
            {
                Point3D v = c3.Vertices[i];
                double s = Vector3D.Dot(v - cen, d);
                qTop[i] = v + d * (sTop - s);
            }

            // Guarantee CCW winding when viewed from +d so all cap/side normals point strictly outward.
            Vector3D area2 = new Vector3D(0, 0, 0);
            for (int i = 1; i < n - 1; i++)
                area2 = area2 + Vector3D.Cross(qTop[i] - qTop[0], qTop[i + 1] - qTop[0]);
            if (Vector3D.Dot(area2, d) < 0.0)
                Array.Reverse(qTop);

            var qBot = new Point3D[n];
            Vector3D stepVec = d * (-len);
            for (int i = 0; i < n; i++)
                qBot[i] = qTop[i] + stepVec;

            return new PrismSpec
            {
                QTop = qTop,
                QBot = qBot,
                TopOrigin = cen + d * sTop,
                D = d,
                RefDir = b1,
                LengthMm = len
            };
        }

        private static IBody2 MakePlanarSheet(IModeler modeler, Point3D[] pts, Vector3D normal, PrismTimings timings)
        {
            int n = pts.Length;
            var curves = new DispatchWrapper[n];
            Stopwatch subSw = timings != null ? Stopwatch.StartNew() : null;
            for (int i = 0; i < n; i++)
            {
                Point3D a = pts[i], b = pts[(i + 1) % n];
                Vector3D edge = b - a;
                if (edge.Length <= 1e-9)
                    throw new InvalidOperationException("Degenerate zero-length polygon edge in MakePlanarSheet.");
                Vector3D dir = edge.Normalized();
                var line = modeler.CreateLine(new double[] { M(a.X), M(a.Y), M(a.Z) }, new double[] { dir.X, dir.Y, dir.Z }) as ICurve;
                if (line == null) throw new InvalidOperationException("IModeler.CreateLine failed.");
                var trimmed = line.CreateTrimmedCurve2(M(a.X), M(a.Y), M(a.Z), M(b.X), M(b.Y), M(b.Z)) as ICurve;
                if (trimmed == null) throw new InvalidOperationException("CreateTrimmedCurve2 failed.");
                curves[i] = new DispatchWrapper(trimmed);
            }
            if (timings != null)
            {
                subSw.Stop();
                timings.CurvesMs += subSw.ElapsedMilliseconds;
                subSw.Restart();
            }

            Vector3D rawRef = pts[1] - pts[0];
            rawRef = rawRef - normal * Vector3D.Dot(rawRef, normal);
            if (rawRef.Length < 1e-9)
            {
                Vector3D helper = Math.Abs(normal.X) < 0.9 ? new Vector3D(1, 0, 0) : new Vector3D(0, 1, 0);
                rawRef = helper - normal * Vector3D.Dot(helper, normal);
            }
            Vector3D refDir = rawRef.Normalized();

            var plane = modeler.CreatePlanarSurface2(
                new double[] { M(pts[0].X), M(pts[0].Y), M(pts[0].Z) },
                new double[] { normal.X, normal.Y, normal.Z },
                new double[] { refDir.X, refDir.Y, refDir.Z }) as ISurface;
            if (plane == null) throw new InvalidOperationException("CreatePlanarSurface2 failed.");

            var sheet = plane.CreateTrimmedSheet4(curves, true) as IBody2;
            if (sheet == null) throw new InvalidOperationException("CreateTrimmedSheet4 failed (outline not closed/planar?).");
            if (timings != null)
            {
                subSw.Stop();
                timings.SheetMs += subSw.ElapsedMilliseconds;
            }
            return sheet;
        }

        private static List<IBody2> BuildPrismSheets(IModeler modeler, PrismSpec spec, PrismTimings timings)
        {
            int n = spec.QTop.Length;
            var sheets = new List<IBody2>(n + 2);

            // Top cap (+D)
            sheets.Add(MakePlanarSheet(modeler, spec.QTop, spec.D, timings));

            // Bottom cap (-D), reversed winding
            var qBotRev = new Point3D[n];
            for (int i = 0; i < n; i++)
                qBotRev[i] = spec.QBot[n - 1 - i];
            sheets.Add(MakePlanarSheet(modeler, qBotRev, spec.D * -1.0, timings));

            // Side walls (outward normal = (qTop[j] - qTop[i]) x D)
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                var quad = new Point3D[] { spec.QTop[i], spec.QBot[i], spec.QBot[j], spec.QTop[j] };
                Vector3D sideN = Vector3D.Cross(spec.QTop[j] - spec.QTop[i], spec.D).Normalized();
                sheets.Add(MakePlanarSheet(modeler, quad, sideN, timings));
            }
            return sheets;
        }

        private static List<IBody2> TrySewSheetsToSolids(IModeler modeler, List<IBody2> sheets, double tolMeters, out int sewErr)
        {
            var solids = new List<IBody2>();
            sewErr = (int)swSheetSewingError_e.swBadArgument;
            if (sheets == null || sheets.Count == 0) return solids;

            var wrappers = new DispatchWrapper[sheets.Count];
            for (int i = 0; i < sheets.Count; i++)
                wrappers[i] = new DispatchWrapper(sheets[i]);

            object raw = modeler.CreateBodiesFromSheets2(wrappers, (int)swSheetSewingOption_e.swSewToSolid, tolMeters, ref sewErr);
            if (raw == null && sewErr == (int)swSheetSewingError_e.swBadArgument)
            {
                var rawSheets = new object[sheets.Count];
                for (int i = 0; i < sheets.Count; i++)
                    rawSheets[i] = sheets[i];
                raw = modeler.CreateBodiesFromSheets2(rawSheets, (int)swSheetSewingOption_e.swSewToSolid, tolMeters, ref sewErr);
            }

            var arr = raw as object[];
            if (arr != null)
            {
                for (int i = 0; i < arr.Length; i++)
                {
                    var b = arr[i] as IBody2;
                    if (b != null && b.GetType() == (int)swBodyType_e.swSolidBody && b.GetFaceCount() >= 5)
                        solids.Add(b);
                }
            }
            return solids;
        }

        /// <summary>
        /// Builds all cell prisms via 3-tier strategy:
        ///   Tier 1: single batched CreateBodiesFromSheets2 call for all prism face sheets.
        ///   Tier 2: per-prism CreateBodiesFromSheets2 call.
        ///   Tier 3: per-cell ExtrudePolygon fallback.
        /// </summary>
        private List<IBody2> BuildPrismsBatched(IModeler modeler, IMathUtility mu, GridMathEngine engine,
                                                List<CellLoop2D> loops2, List<CellLoop3D> loops3,
                                                double sgn, double reachOut, double reachIn,
                                                UserProgressBar pb, ref int step, PrismTimings timings)
        {
            const double sewTolMeters = 1e-5; // 0.01 mm
            int nCells = loops3.Count;
            var specs = new PrismSpec[nCells];
            var perPrismSheets = new List<IBody2>[nCells];
            var allSheets = new List<IBody2>(nCells * 8);

            // Phase A: build planar sheets for all prism caps and walls
            var pbSw = Stopwatch.StartNew();
            if (pb != null)
                pb.UpdateTitle(string.Format("GridSurfaceGen: Building sheets for {0} prisms...", nCells));

            for (int ci = 0; ci < nCells; ci++)
            {
                PrismSpec spec = ComputePrismSpec(engine, loops2[ci], loops3[ci], sgn, reachOut, reachIn);
                specs[ci] = spec;
                List<IBody2> sheets = BuildPrismSheets(modeler, spec, timings);
                perPrismSheets[ci] = sheets;
                allSheets.AddRange(sheets);

                if (pb != null && (ci == nCells - 1 || pbSw.ElapsedMilliseconds >= 250))
                {
                    pb.UpdateTitle(string.Format("GridSurfaceGen: Building sheets {0}/{1}...", ci + 1, nCells));
                    pbSw.Restart();
                }
            }

            // Phase B — Tier 1: one batched CreateBodiesFromSheets2 call for ALL prisms
            if (pb != null)
                pb.UpdateTitle(string.Format("GridSurfaceGen: Sewing {0} prisms ({1} sheets)...", nCells, allSheets.Count));

            var sewSw = Stopwatch.StartNew();
            int sewErr = 0;
            List<IBody2> solids = null;
            try
            {
                solids = TrySewSheetsToSolids(modeler, allSheets, sewTolMeters, out sewErr);
            }
            catch (Exception ex)
            {
                Log("WARNING: Tier 1 batched CreateBodiesFromSheets2 threw (" + ex.Message + ").");
                sewErr = (int)swSheetSewingError_e.swUnspecifiedError;
                solids = new List<IBody2>();
            }
            sewSw.Stop();
            timings.SewMs += sewSw.ElapsedMilliseconds;

            if (sewErr == (int)swSheetSewingError_e.swSewingOk && solids.Count == nCells)
            {
                timings.Method = "batched-sew-1call";
                Log(string.Format("  Prisms sewn in 1 batched CreateBodiesFromSheets2 call: {0} solids ({1} sheets) in {2} ms.",
                    solids.Count, allSheets.Count, sewSw.ElapsedMilliseconds));
                step += nCells;
                if (pb != null) pb.UpdateProgress(step);
                return solids;
            }

            Log(string.Format("WARNING: Tier 1 batched sew returned err={0} ({1}), solids={2}/{3} in {4} ms; trying per-prism sew / extrude fallback.",
                sewErr, (swSheetSewingError_e)sewErr, solids.Count, nCells, sewSw.ElapsedMilliseconds));

            // Phase C — Tier 2 (per-prism sew) + Tier 3 (per-cell ExtrudePolygon fallback)
            var result = new List<IBody2>(nCells);
            int perPrismSewCount = 0;
            int extrudeFallbackCount = 0;
            pbSw.Restart();

            for (int ci = 0; ci < nCells; ci++)
            {
                IBody2 body = null;
                try
                {
                    sewSw.Restart();
                    int cellErr = 0;
                    List<IBody2> one = TrySewSheetsToSolids(modeler, perPrismSheets[ci], sewTolMeters, out cellErr);
                    sewSw.Stop();
                    timings.SewMs += sewSw.ElapsedMilliseconds;

                    if (cellErr == (int)swSheetSewingError_e.swSewingOk && one.Count == 1)
                    {
                        body = one[0];
                        perPrismSewCount++;
                    }
                }
                catch
                {
                    sewSw.Stop();
                    timings.SewMs += sewSw.ElapsedMilliseconds;
                }

                if (body == null)
                {
                    PrismSpec spec = specs[ci];
                    body = ExtrudePolygon(modeler, mu, spec.QTop, spec.TopOrigin, spec.D * -1.0, spec.RefDir, spec.LengthMm, timings);
                    extrudeFallbackCount++;
                }

                result.Add(body);
                step++;
                if (pb != null && (ci == 0 || ci == nCells - 1 || pbSw.ElapsedMilliseconds >= 250))
                {
                    pb.UpdateTitle(string.Format("GridSurfaceGen: Building prism {0}/{1}...", ci + 1, nCells));
                    pb.UpdateProgress(step);
                    pbSw.Restart();
                }
            }

            timings.Method = extrudeFallbackCount == 0
                ? "per-prism-sew"
                : string.Format("sew({0})+extrude({1})", perPrismSewCount, extrudeFallbackCount);
            Log(string.Format("  Prisms fallback complete: per-prism-sew={0}, extrude={1}, total={2}.",
                perPrismSewCount, extrudeFallbackCount, nCells));
            return result;
        }

        private static string FormatBoxMm(double[] box)
        {
            if (box == null || box.Length < 6) return "unavailable";
            double dx = (box[3] - box[0]) * 1000.0;
            double dy = (box[4] - box[1]) * 1000.0;
            double dz = (box[5] - box[2]) * 1000.0;
            return string.Format("{0:F1} x {1:F1} x {2:F1} mm", dx, dy, dz);
        }

        private static IBody2 ExtrudePolygon(IModeler modeler, IMathUtility mu, Point3D[] pts,
                                             Point3D planeOrigin, Vector3D extrudeDir, Vector3D refDir, double lengthMm,
                                             PrismTimings timings = null)
        {
            int n = pts.Length;
            var curves = new DispatchWrapper[n];
            Stopwatch subSw = timings != null ? Stopwatch.StartNew() : null;
            for (int i = 0; i < n; i++)
            {
                Point3D a = pts[i], b = pts[(i + 1) % n];
                Vector3D dir = (b - a).Normalized();
                var line = modeler.CreateLine(new double[] { M(a.X), M(a.Y), M(a.Z) }, new double[] { dir.X, dir.Y, dir.Z }) as ICurve;
                if (line == null) throw new InvalidOperationException("IModeler.CreateLine failed.");
                var trimmed = line.CreateTrimmedCurve2(M(a.X), M(a.Y), M(a.Z), M(b.X), M(b.Y), M(b.Z)) as ICurve;
                if (trimmed == null) throw new InvalidOperationException("CreateTrimmedCurve2 failed.");
                curves[i] = new DispatchWrapper(trimmed);
            }
            if (timings != null)
            {
                subSw.Stop();
                timings.CurvesMs += subSw.ElapsedMilliseconds;
                subSw.Restart();
            }

            var plane = modeler.CreatePlanarSurface2(
                new double[] { M(planeOrigin.X), M(planeOrigin.Y), M(planeOrigin.Z) },
                new double[] { extrudeDir.X, extrudeDir.Y, extrudeDir.Z },
                new double[] { refDir.X, refDir.Y, refDir.Z }) as ISurface;
            if (plane == null) throw new InvalidOperationException("CreatePlanarSurface2 failed.");

            var sheet = plane.CreateTrimmedSheet4(curves, true) as IBody2;
            if (sheet == null) throw new InvalidOperationException("CreateTrimmedSheet4 failed (outline not closed/planar?).");
            if (timings != null)
            {
                subSw.Stop();
                timings.SheetMs += subSw.ElapsedMilliseconds;
                subSw.Restart();
            }

            var vec = mu.CreateVector(new double[] { extrudeDir.X, extrudeDir.Y, extrudeDir.Z }) as IMathVector;
            var solid = modeler.CreateExtrudedBody((Body2)sheet, (MathVector)vec, M(lengthMm)) as IBody2;
            if (solid == null) throw new InvalidOperationException("IModeler.CreateExtrudedBody failed.");

            if (solid.GetFaceCount() < n + 2)
                throw new InvalidOperationException("Extruded body has too few faces (degenerate profile).");
            if (timings != null)
            {
                subSw.Stop();
                timings.ExtrudeMs += subSw.ElapsedMilliseconds;
            }
            return solid;
        }

        // ---- validation & commit ---------------------------------------------------------------------
        private void ValidateResultBody(IModelDoc2 doc, IBody2 result, GridDirection dir,
                                        double origVolMm3, int origFaces, double[] origBox = null, bool checkVolume = true)
        {
            if (result == null)
                throw new InvalidOperationException("Result body validation failed: body is null.");

            int bodyType = result.GetType();
            if (bodyType != (int)swBodyType_e.swSolidBody)
                throw new InvalidOperationException(string.Format(
                    "Result body validation failed: expected swSolidBody (0), got {0} ({1}).",
                    bodyType, (swBodyType_e)bodyType));

            int faceCount = result.GetFaceCount();
            if (faceCount <= 0)
                throw new InvalidOperationException("Result body validation failed: face count is " + faceCount + ".");

            if (ShouldRunCheck3(checkVolume))
            {
                IFaultEntity faults = result.Check3;
                int faultCount = faults != null ? faults.Count : 0;
                Log(string.Format("Result Check3: faultCount={0}, faces={1} (orig={2})", faultCount, faceCount, origFaces));
                if (faultCount > 0)
                {
                    var codes = new List<string>();
                    int limit = Math.Min(5, faultCount);
                    for (int i = 0; i < limit; i++)
                    {
                        int fc = faults.get_ErrorCode(i);
                        codes.Add(string.Format("{0} ({1})", fc, (swFaultEntityErrorCode_e)fc));
                    }
                    throw new InvalidOperationException(string.Format(
                        "Result body validation failed: Check3 reported {0} fault(s): {1}.",
                        faultCount, string.Join(", ", codes.ToArray())));
                }
            }
            else
            {
                Log(string.Format("Result Check3: skipped (fast mode; set GRIDSURFACEGEN_CHECK3=1 to enable), faces={0} (orig={1})",
                    faceCount, origFaces));
            }

            if (origBox != null && origBox.Length == 6)
            {
                double[] resBox = result.GetBodyBox() as double[];
                if (resBox == null || resBox.Length < 6)
                    throw new InvalidOperationException("Result body validation failed: GetBodyBox returned null/invalid.");

                double odx = (origBox[3] - origBox[0]) * 1000.0;
                double ody = (origBox[4] - origBox[1]) * 1000.0;
                double odz = (origBox[5] - origBox[2]) * 1000.0;
                double dx = (resBox[3] - resBox[0]) * 1000.0;
                double dy = (resBox[4] - resBox[1]) * 1000.0;
                double dz = (resBox[5] - resBox[2]) * 1000.0;
                Log(string.Format("Result bbox (mm): {0:F1} x {1:F1} x {2:F1} (orig: {3:F1} x {4:F1} x {5:F1})",
                    dx, dy, dz, odx, ody, odz));

                if (dx <= 0.0 || dy <= 0.0 || dz <= 0.0)
                    throw new InvalidOperationException("Result body validation failed: non-positive bounding box span.");

                double[] oSpans = { odx, ody, odz };
                double[] rSpans = { dx, dy, dz };
                string[] axes = { "X", "Y", "Z" };
                for (int i = 0; i < 3; i++)
                {
                    if (oSpans[i] <= 0.0) continue;
                    if (dir == GridDirection.CutPocket)
                    {
                        if (rSpans[i] < oSpans[i] * 0.5 || rSpans[i] > oSpans[i] * 1.05 + 10.0)
                            throw new InvalidOperationException(string.Format(
                                "Result body validation failed for Cut Pocket: {0} span ({1:F1} mm) out of sane range vs original ({2:F1} mm).",
                                axes[i], rSpans[i], oSpans[i]));
                    }
                    else if (dir == GridDirection.AddRib)
                    {
                        if (rSpans[i] < oSpans[i] * 0.95 - 10.0 || rSpans[i] > oSpans[i] * 2.0 + 250.0)
                            throw new InvalidOperationException(string.Format(
                                "Result body validation failed for Add Rib: {0} span ({1:F1} mm) out of sane range vs original ({2:F1} mm).",
                                axes[i], rSpans[i], oSpans[i]));
                    }
                }
            }

            if (checkVolume)
            {
                double newVol = GetBodyVolumeMm3(doc, result);
                Log(string.Format("Result volume: {0:F2} mm^3 (orig={1:F2} mm^3)", newVol, origVolMm3));
                if (double.IsNaN(newVol) || newVol <= 0.0)
                    throw new InvalidOperationException(string.Format(
                        "Result body validation failed: invalid volume ({0}).", newVol));

                if (origVolMm3 > 0.0)
                {
                    if (dir == GridDirection.CutPocket && !(newVol < origVolMm3 && newVol > origVolMm3 * 0.5))
                        throw new InvalidOperationException(string.Format(
                            "Result body validation failed for Cut Pocket: new volume ({0:F2} mm^3) must be between 50% and 100% of original ({1:F2} mm^3).",
                            newVol, origVolMm3));
                    if (dir == GridDirection.AddRib && !(newVol > origVolMm3 && newVol < origVolMm3 * 2.5))
                        throw new InvalidOperationException(string.Format(
                            "Result body validation failed for Add Rib: new volume ({0:F2} mm^3) must be between 100% and 250% of original ({1:F2} mm^3).",
                            newVol, origVolMm3));
                }
            }
        }

        /// <summary>
        /// Validates the resulting body thoroughly BEFORE inserting Imported body, then verifies the inserted
        /// feature and body BEFORE removing the original body. Handles in-place merge/update when
        /// afterCount == beforeCount and never deletes the original body on failure.
        /// </summary>
        private void Commit(IModelDoc2 doc, IBody2 origBody, IBody2 result, GridDirection dir, double origVolMm3, int origFaces)
        {
            var part = doc as IPartDoc;
            if (part == null) throw new InvalidOperationException("Document is not a part.");

            ValidateResultBody(doc, result, dir, origVolMm3, origFaces);

            int expectedFaces = result.GetFaceCount();
            double expectedVol = GetBodyVolumeMm3(doc, result);

            string origName = origBody.Name;
            var beforeArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            int beforeCount = beforeArr == null ? 0 : beforeArr.Length;
            var beforeNames = new HashSet<string>();
            if (beforeArr != null)
            {
                foreach (object o in beforeArr)
                {
                    var b = o as IBody2;
                    if (b != null) beforeNames.Add(b.Name);
                }
            }
            Log(string.Format("Commit: original body '{0}', solid body count before insert={1}.", origName, beforeCount));

            IFeature feat = part.CreateFeatureFromBody3(result.Copy(), false, (int)swCreateFeatureBodyOpts_e.swCreateFeatureBodyCheck) as IFeature;
            if (feat == null)
                throw new InvalidOperationException("CreateFeatureFromBody3 returned null; original body left untouched.");

            bool isWarn = false;
            int featErr = feat.GetErrorCode2(out isWarn);
            Log(string.Format("Inserted feature '{0}': errorCode={1}, isWarning={2}.", feat.Name, featErr, isWarn));

            var afterArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            int afterCount = afterArr == null ? 0 : afterArr.Length;
            if (afterCount == beforeCount)
            {
                Log("Body count unchanged after insert; running EditRebuild3() and re-querying.");
                doc.EditRebuild3();
                afterArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
                afterCount = afterArr == null ? 0 : afterArr.Length;
            }

            IBody2 orig = null;
            IBody2 newBody = null;
            IBody2 matchedBody = null;
            if (afterArr != null)
            {
                foreach (object o in afterArr)
                {
                    var b = o as IBody2;
                    if (b == null) continue;
                    if (b.Name == origName) orig = b;
                    if (!beforeNames.Contains(b.Name)) newBody = b;

                    if (afterCount != beforeCount + 1)
                    {
                        int bf = b.GetFaceCount();
                        double bv = GetBodyVolumeMm3(doc, b);
                        Log(string.Format("  Body '{0}': faces={1}, vol={2:F2} mm^3", b.Name, bf, bv));

                        bool volMatch = !double.IsNaN(bv) && expectedVol > 0.0 &&
                                        Math.Abs(bv - expectedVol) <= 0.01 * expectedVol;
                        bool faceMatch = Math.Abs(bf - expectedFaces) <= Math.Max(1, (int)(0.01 * expectedFaces)) ||
                                         bf >= origFaces;
                        if (volMatch && faceMatch)
                            matchedBody = b;
                    }
                }
            }

            // In-place merge/update case: CreateFeatureFromBody3 succeeded cleanly and body count stayed the same.
            if (afterCount == beforeCount && (featErr == 0 || isWarn) && matchedBody != null)
            {
                Log(string.Format(
                    "SolidWorks merged/updated body '{0}' in place (expected faces={1}, vol={2:F2} mm^3). Skipping Delete Body.",
                    matchedBody.Name, expectedFaces, expectedVol));
                doc.ClearSelection2(true);
                doc.GraphicsRedraw2();
                return;
            }

            int newFaces = newBody != null ? newBody.GetFaceCount() : 0;
            double newVol = newBody != null ? GetBodyVolumeMm3(doc, newBody) : double.NaN;
            Log(string.Format("Post-insert check: afterCount={0} (expected {1}), newBody='{2}', faces={3}, vol={4:F2} mm^3.",
                afterCount, beforeCount + 1, newBody != null ? newBody.Name : "null", newFaces, newVol));

            if ((featErr != 0 && !isWarn) || afterCount != beforeCount + 1 || newBody == null ||
                newFaces <= 0 || double.IsNaN(newVol) || newVol <= 0.0)
            {
                throw new InvalidOperationException(string.Format(
                    "Post-insert verification failed (feat='{0}', err={1}, isWarn={2}, bodies={3}->{4}, newFaces={5}, newVol={6:F2} mm^3). Original body '{7}' was NOT deleted.",
                    feat.Name, featErr, isWarn, beforeCount, afterCount, newFaces, newVol, origName));
            }

            if (orig == null)
            {
                Log("WARNING: original body '" + origName + "' not found after insert; skipping Delete Body.");
            }
            else
            {
                doc.ClearSelection2(true);
                if (!orig.Select2(false, null))
                    throw new InvalidOperationException("Could not select the original body for deletion.");
                var del = doc.FeatureManager.InsertDeleteBody2(false);
                if (del == null)
                    Log("WARNING: Delete Body feature was not created; original body still present.");
                else
                    Log("Delete Body feature created for original body '" + origName + "'.");
            }

            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
        }

        /// <summary>
        /// Inserts the carved rib shell directly as its own standalone solid body (Options = 0),
        /// never deleting the original body, then optionally combines it into the original body.
        /// </summary>
        private void CommitRibShell(IModelDoc2 doc, IBody2 origBody, IBody2 shell)
        {
            var part = doc as IPartDoc;
            if (part == null) throw new InvalidOperationException("Document is not a part.");

            if (shell == null)
                throw new InvalidOperationException("Rib shell validation failed: body is null.");
            int bodyType = shell.GetType();
            if (bodyType != (int)swBodyType_e.swSolidBody)
                throw new InvalidOperationException(string.Format(
                    "Rib shell validation failed: expected swSolidBody (0), got {0} ({1}).",
                    bodyType, (swBodyType_e)bodyType));
            int shellFaces = shell.GetFaceCount();
            if (shellFaces <= 0)
                throw new InvalidOperationException("Rib shell validation failed: face count is " + shellFaces + ".");

            IFaultEntity faults = shell.Check3;
            int faultCount = faults != null ? faults.Count : 0;
            Log(string.Format("Rib shell Check3: faultCount={0}, faces={1}", faultCount, shellFaces));
            if (faultCount > 0)
            {
                var codes = new List<string>();
                int limit = Math.Min(5, faultCount);
                for (int i = 0; i < limit; i++)
                {
                    int fc = faults.get_ErrorCode(i);
                    codes.Add(string.Format("{0} ({1})", fc, (swFaultEntityErrorCode_e)fc));
                }
                throw new InvalidOperationException(string.Format(
                    "Rib shell validation failed: Check3 reported {0} fault(s): {1}.",
                    faultCount, string.Join(", ", codes.ToArray())));
            }

            double shellVol = GetBodyVolumeMm3(doc, shell);
            Log(string.Format("Rib shell volume: {0:F2} mm^3", shellVol));
            if (double.IsNaN(shellVol) || shellVol <= 0.0)
                throw new InvalidOperationException(string.Format(
                    "Rib shell validation failed: invalid volume ({0}).", shellVol));

            var beforeArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            int beforeCount = beforeArr == null ? 0 : beforeArr.Length;
            var beforeNames = new HashSet<string>();
            if (beforeArr != null)
            {
                foreach (object o in beforeArr)
                {
                    var b = o as IBody2;
                    if (b != null) beforeNames.Add(b.Name);
                }
            }

            IFeature feat = part.CreateFeatureFromBody3(shell.Copy(), false, 0) as IFeature;
            if (feat == null)
                throw new InvalidOperationException("CreateFeatureFromBody3 returned null for rib shell; original body left untouched.");

            bool isWarn = false;
            int featErr = feat.GetErrorCode2(out isWarn);
            Log(string.Format("Inserted rib shell feature '{0}': errorCode={1}, isWarning={2}.", feat.Name, featErr, isWarn));
            if (featErr != 0 && !isWarn)
                throw new InvalidOperationException(string.Format(
                    "Rib shell feature '{0}' reported errorCode={1}. Original body left untouched.", feat.Name, featErr));

            var afterArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
            int afterCount = afterArr == null ? 0 : afterArr.Length;
            if (afterCount == beforeCount)
            {
                Log("Body count unchanged after rib shell insert; running EditRebuild3() and re-querying.");
                doc.EditRebuild3();
                afterArr = part.GetBodies2((int)swBodyType_e.swSolidBody, false) as object[];
                afterCount = afterArr == null ? 0 : afterArr.Length;
            }

            IBody2 ribBody = null;
            if (afterArr != null)
            {
                foreach (object o in afterArr)
                {
                    var b = o as IBody2;
                    if (b != null && !beforeNames.Contains(b.Name))
                        ribBody = b;
                }
            }

            if (ribBody != null)
            {
                int rf = ribBody.GetFaceCount();
                double rv = GetBodyVolumeMm3(doc, ribBody);
                Log(string.Format("Standalone rib body '{0}' inserted: faces={1}, vol={2:F2} mm^3 (bodies {3}->{4}).",
                    ribBody.Name, rf, rv, beforeCount, afterCount));

                // Optional Combine/Add into the original body; if it fails, leave the valid standalone rib body intact.
                try
                {
                    var combine = doc.FeatureManager.InsertCombineFeature(
                        (int)swBodyOperationType_e.SWBODYADD,
                        (Body2)origBody,
                        new DispatchWrapper[] { new DispatchWrapper(ribBody) });
                    if (combine == null)
                        Log("WARNING: InsertCombineFeature returned null; standalone rib body '" + ribBody.Name + "' kept.");
                    else
                        Log("Combined rib body '" + ribBody.Name + "' into '" + origBody.Name + "' as '" + combine.Name + "'.");
                }
                catch (Exception ex)
                {
                    Log("WARNING: InsertCombineFeature threw (" + ex.Message + "); standalone rib body '" + ribBody.Name + "' kept.");
                }
            }
            else
            {
                Log(string.Format("WARNING: Could not identify standalone rib body after insert (bodies {0}->{1}). Skipping Combine.",
                    beforeCount, afterCount));
            }

            doc.ClearSelection2(true);
            doc.GraphicsRedraw2();
        }

        /// <summary>Log text accumulated during the last Build call.</summary>
        public string LogText { get { return _log.ToString(); } }
    }
}


