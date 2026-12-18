using System;
using System.Collections.Generic;
using System.Globalization;
using GridSurfaceGen.Geometry;
using GridSurfaceGen.Models;

namespace GridSurfaceGen.Tests
{
    /// <summary>
    /// Console smoke test for the pure math layer (no SolidWorks).
    /// Build/run standalone, e.g.:
    ///   csc /target:exe /main:GridSurfaceGen.Tests.MathSmokeTest /out:MathSmoke.exe
    ///       Math\*.cs Models\GridParameters.cs Tests\MathSmokeTest.cs
    /// Exit code 0 = all checks passed.
    /// </summary>
    public static class MathSmokeTest
    {
        private static int _checks, _failures;

        private static void Check(bool cond, string msg)
        {
            _checks++;
            if (!cond) { _failures++; Console.WriteLine("  [FAIL] " + msg); }
        }

        public static int Main()
        {
            ConeDefinition[] cones =
            {
                new ConeDefinition(50, 50, 200, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),            // cylinder
                new ConeDefinition(80, 30, 150, new Point3D(10, -5, 3), new Vector3D(0, 0, 1)),          // tapering cone
                new ConeDefinition(30, 80, 150, new Point3D(0, 0, 0), new Vector3D(1, 2, 3)),            // widening, tilted axis
            };
            string[] names = { "cylinder", "cone R1>R2", "cone R1<R2 (tilted)" };

            for (int ci = 0; ci < cones.Length; ci++)
            {
                Console.WriteLine("=== " + names[ci] + " ===");
                TestSurface(cones[ci]);
                foreach (PatternType pt in new[] { PatternType.Orthogrid, PatternType.Isogrid, PatternType.Hexagrid })
                {
                    GridParameters gp = Make(pt, 2.0);
                    var eng = new GridMathEngine(cones[ci], gp);
                    Check(eng.PrintVerification(Console.Out), names[ci] + "/" + pt + " verification");
                    TestCounts(eng, gp);
                    TestSeamAndTiling(cones[ci], pt);
                    TestRibWidth(cones[ci], pt);
                    TestAdjacentCellRibGap(cones[ci], pt, 12);
                }
            }

            TestThickRibRejected(cones[1]);
            TestPartialFace();
            TestNonStaggered();
            TestPolygonSideRegularity();
            TestBoundaryCoverage();
            TestRectangularOrthogrid();

            Console.WriteLine();
            Console.WriteLine("Checks: {0}, failures: {1}  ->  {2}", _checks, _failures, _failures == 0 ? "ALL PASS" : "FAILED");
            return _failures == 0 ? 0 : 1;
        }

        private static GridParameters Make(PatternType pt, double rib)
        {
            return new GridParameters
            {
                PatternType = pt,
                PolygonSideMm = 0.0,
                CircumferentialCount = 12,
                AxialRows = 6,
                RibThicknessMm = rib,
                TopMarginMm = 15,
                BottomMarginMm = 10
            };
        }

        // ---- surface: radius, unit normal, orthogonality to tangents, half-angle, seam
        private static void TestSurface(ConeDefinition cone)
        {
            var eng = new GridMathEngine(cone, Make(PatternType.Orthogrid, 0));
            double alpha = cone.HalfAngle;
            double maxOrtho = 0, maxRadErr = 0, maxAxisErr = 0, maxLen = 0;
            const double h = 1e-6;
            for (int i = 0; i <= 24; i++)
                for (int j = 0; j <= 10; j++)
                {
                    double u = i * GridMathEngine.TwoPi / 24.0 + 0.123, v = j / 10.0;
                    SurfaceSample s = eng.EvaluateCone(u, v);
                    Vector3D toP = s.Point - cone.AxisOrigin;
                    double t = Vector3D.Dot(toP, cone.AxisDirection);
                    Vector3D radial = toP - cone.AxisDirection * t;
                    maxRadErr = Math.Max(maxRadErr, Math.Abs(radial.Length - cone.RadiusAt(t)));
                    maxLen = Math.Max(maxLen, Math.Abs(s.Normal.Length - 1.0));
                    // normalÂ·axis must equal sin(alpha)
                    maxAxisErr = Math.Max(maxAxisErr, Math.Abs(Vector3D.Dot(s.Normal, cone.AxisDirection) - Math.Sin(alpha)));
                    // normal âŸ‚ numerical tangents
                    Vector3D tu = (eng.EvaluateCone(u + h, v).Point - eng.EvaluateCone(u - h, v).Point) * (1 / (2 * h));
                    Vector3D tv = (eng.EvaluateCone(u, v + h).Point - eng.EvaluateCone(u, v - h).Point) * (1 / (2 * h));
                    maxOrtho = Math.Max(maxOrtho, Math.Abs(Vector3D.Dot(s.Normal, tu.Normalized())));
                    maxOrtho = Math.Max(maxOrtho, Math.Abs(Vector3D.Dot(s.Normal, tv.Normalized())));
                    // outward: radial component of normal > 0
                    Check(Vector3D.Dot(s.Normal, radial.Normalized()) > 0, "normal outward");
                }
            Console.WriteLine("  surface: radiusErr={0:E2} |n|-1={1:E2} n.axis-sinÎ±={2:E2} n.tangent={3:E2}", maxRadErr, maxLen, maxAxisErr, maxOrtho);
            Check(maxRadErr < 1e-9, "points lie on cone");
            Check(maxLen < 1e-12, "normals unit length");
            Check(maxAxisErr < 1e-12, "normal tilt equals half-angle");
            Check(maxOrtho < 1e-5, "normal perpendicular to tangents");
            if (cone.IsCylinder) Check(maxAxisErr < 1e-12 && Math.Abs(Math.Sin(alpha)) < 1e-12, "cylinder normal purely radial");

            // seam: u=0 and u=2Ï€ (and -tiny) must give bit-identical results
            for (int j = 0; j <= 4; j++)
            {
                double v = j / 4.0;
                SurfaceSample a = eng.EvaluateCone(0, v), b = eng.EvaluateCone(GridMathEngine.TwoPi, v);
                SurfaceSample c = eng.EvaluateCone(GridMathEngine.TwoPi - 1e-14, v);
                Check(a.Point.DistanceTo(b.Point) == 0 && a.Point.DistanceTo(c.Point) == 0, "seam point u=0 == u=2Ï€");
                Check((a.Normal - b.Normal).Length == 0, "seam normal u=0 == u=2Ï€");
            }
        }

        private static void TestCounts(GridMathEngine eng, GridParameters gp)
        {
            int expected = gp.PatternType == PatternType.Isogrid
                ? 2 * gp.CircumferentialCount * gp.AxialRows
                : gp.CircumferentialCount * gp.AxialRows;
            int actual = eng.GenerateCellLoops().Count;
            Check(actual == expected, gp.PatternType + " cell count " + actual + " == " + expected);
        }

        // ---- with ribThickness=0 the loops are a pure tiling: every edge shared by <=2 cells, and the whole
        // ---- edge set is invariant under a 2Ï€/N rotation (proves seam wrap has no gap/duplicate).
        private static void TestSeamAndTiling(ConeDefinition cone, PatternType pt)
        {
            GridParameters gp = Make(pt, 0.0);
            var eng = new GridMathEngine(cone, gp);
            List<CellLoop2D> cells = eng.GenerateCellLoops();
            double du = GridMathEngine.TwoPi / gp.CircumferentialCount;

            Dictionary<string, int> e0 = EdgeUsage(eng, cells, 0);
            Dictionary<string, int> e1 = EdgeUsage(eng, cells, du);

            int over = 0, boundary = 0;
            foreach (int c in e0.Values) { if (c > 2) over++; if (c == 1) boundary++; }
            Check(over == 0, pt + " no edge used by >2 cells (no overlap)");

            bool same = e0.Count == e1.Count;
            if (same) foreach (var kv in e0) { int c; if (!e1.TryGetValue(kv.Key, out c) || c != kv.Value) { same = false; break; } }
            Check(same, pt + " edge set invariant under 2Ï€/N rotation (seam closes)");
            Console.WriteLine("  tiling {0}: edges={1}, boundary edges={2}, rotation-invariant={3}", pt, e0.Count, boundary, same);
        }

        private static Dictionary<string, int> EdgeUsage(GridMathEngine eng, List<CellLoop2D> cells, double duShift)
        {
            var map = new Dictionary<string, int>();
            foreach (CellLoop2D c in cells)
            {
                int n = c.Vertices.Count;
                for (int i = 0; i < n; i++)
                {
                    string ka = Key(eng, c.Vertices[i], duShift), kb = Key(eng, c.Vertices[(i + 1) % n], duShift);
                    string key = string.CompareOrdinal(ka, kb) < 0 ? ka + "|" + kb : kb + "|" + ka;
                    int cnt; map.TryGetValue(key, out cnt); map[key] = cnt + 1;
                }
            }
            return map;
        }

        private static string Key(GridMathEngine eng, UV uv, double duShift)
        {
            Point3D p = eng.EvaluateCone(uv.U + duShift, uv.V).Point;
            return Q(p.X) + "," + Q(p.Y) + "," + Q(p.Z);
        }

        // quantise to 1e-4 mm with an off-grid bias so exact-looking values can't straddle a rounding boundary
        private static string Q(double x)
        {
            return ((long)Math.Floor(x * 1e4 + 0.2371)).ToString(CultureInfo.InvariantCulture);
        }

        // ---- rib width: physical gap between two neighbouring cells' shared edge == ribThickness (at edge mid-height)
        private static void TestRibWidth(ConeDefinition cone, PatternType pt)
        {
            const double rib = 2.0;
            var nominal = new GridMathEngine(cone, Make(pt, 0.0));
            var inset = new GridMathEngine(cone, Make(pt, rib));
            List<CellLoop2D> nom = nominal.GenerateCellLoops(), ins = inset.GenerateCellLoops();

            // For each nominal edge take its (u,v)-midpoint on the surface and find the minimum 3D distance to the
            // inset edge, sampled densely along its (u,v) segment. That is the true surface offset (curvature-safe) and
            // must equal ribThickness/2.
            double worst = 0;
            for (int ci = 0; ci < nom.Count; ci++)
            {
                int n = nom[ci].Vertices.Count;
                for (int i = 0; i < n; i++)
                {
                    UV a = nom[ci].Vertices[i], b = nom[ci].Vertices[(i + 1) % n];
                    Point3D m = nominal.EvaluateCone(0.5 * (a.U + b.U), 0.5 * (a.V + b.V)).Point;
                    UV c = ins[ci].Vertices[i], d = ins[ci].Vertices[(i + 1) % n];
                    double best = double.MaxValue;
                    for (int k = 0; k <= 400; k++)
                    {
                        double f = k / 400.0;
                        Point3D q = inset.EvaluateCone(c.U + f * (d.U - c.U), c.V + f * (d.V - c.V)).Point;
                        best = Math.Min(best, m.DistanceTo(q));
                    }
                    worst = Math.Max(worst, Math.Abs(best - rib / 2) / (rib / 2));
                }
            }
            Console.WriteLine("  rib offset {0}: worst relative error of half-rib = {1:P1}", pt, worst);
            Check(worst < 0.10, pt + " half-rib offset â‰ˆ ribThickness/2 (physical, within chord/curvature tolerance)");
        }

        private static Point3D Mid(Point3D a, Point3D b)
        {
            return new Point3D(0.5 * (a.X + b.X), 0.5 * (a.Y + b.Y), 0.5 * (a.Z + b.Z));
        }

        private static void TestThickRibRejected(ConeDefinition cone)
        {
            bool threw = false;
            try { new GridMathEngine(cone, Make(PatternType.Hexagrid, 200)).GenerateCellLoops(); }
            catch (InvalidOperationException) { threw = true; }
            Check(threw, "absurdly thick rib is rejected");
        }

        private static void TestPartialFace()
        {
            double span = 119.1 * Math.PI / 180.0;
            Vector3D refDir = new Vector3D(0, 1, 0);
            ConeDefinition[] partials =
            {
                new ConeDefinition(100, 100, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, refDir),
                new ConeDefinition(120, 70, 200, new Point3D(5, 0, 0), new Vector3D(0, 1, 0), 0.0, span, new Vector3D(1, 0, 0))
            };

            foreach (ConeDefinition c in partials)
            {
                Check(!c.IsFullWrap, "partial cone IsFullWrap == false");
                foreach (PatternType pt in new[] { PatternType.Orthogrid, PatternType.Isogrid, PatternType.Hexagrid })
                {
                    GridParameters gp = Make(pt, 2.0);
                    gp.CircumferentialCount = 6;
                    var eng = new GridMathEngine(c, gp);
                    Check(eng.PrintVerification(Console.Out), "partial/" + pt + " verification");
                    foreach (CellLoop2D loop in eng.GenerateCellLoops())
                        foreach (UV uv in loop.Vertices)
                            Check(uv.U > c.UStart && uv.U < c.UEnd, "partial/" + pt + " vertex strictly inside (uStart, uEnd)");
                    TestAdjacentCellRibGap(c, pt, 6);
                }
            }

            // Verify ReferenceDirection aligns u = uStart with refDir
            var engRef = new GridMathEngine(partials[0], Make(PatternType.Orthogrid, 2.0));
            SurfaceSample s0 = engRef.EvaluateCone(0.0, 0.5);
            Check(Vector3D.Dot(s0.Normal, refDir) > 0.999999, "ReferenceDirection aligns u=0 with refDir");
        }

        // ---- adjacent cell rib gap: distance between neighbouring cells across every shared edge == ribThickness
        private static void TestAdjacentCellRibGap(ConeDefinition cone, PatternType pt, int nCols)
        {
            const double rib = 2.0;
            GridParameters gp0 = Make(pt, 0.0);
            gp0.CircumferentialCount = nCols;
            GridParameters gpR = Make(pt, rib);
            gpR.CircumferentialCount = nCols;

            var nominal = new GridMathEngine(cone, gp0);
            var inset = new GridMathEngine(cone, gpR);
            List<CellLoop2D> nom = nominal.GenerateCellLoops();
            List<CellLoop2D> ins = inset.GenerateCellLoops();

            var shared = new Dictionary<string, List<int[]>>();
            for (int ci = 0; ci < nom.Count; ci++)
            {
                int n = nom[ci].Vertices.Count;
                for (int i = 0; i < n; i++)
                {
                    string ka = Key(nominal, nom[ci].Vertices[i], 0);
                    string kb = Key(nominal, nom[ci].Vertices[(i + 1) % n], 0);
                    string key = string.CompareOrdinal(ka, kb) < 0 ? ka + "|" + kb : kb + "|" + ka;
                    List<int[]> list;
                    if (!shared.TryGetValue(key, out list))
                    {
                        list = new List<int[]>();
                        shared[key] = list;
                    }
                    list.Add(new[] { ci, i });
                }
            }

            int checkedEdges = 0;
            double worstRelErr = 0.0;
            foreach (var kv in shared)
            {
                if (kv.Value.Count != 2) continue;
                int c1 = kv.Value[0][0], e1 = kv.Value[0][1];
                int c2 = kv.Value[1][0], e2 = kv.Value[1][1];

                UV na = nom[c1].Vertices[e1], nb = nom[c1].Vertices[(e1 + 1) % nom[c1].Vertices.Count];
                Point3D m = nominal.EvaluateCone(0.5 * (na.U + nb.U), 0.5 * (na.V + nb.V)).Point;

                double d1 = MinDistToEdge(inset, ins[c1], e1, m);
                double d2 = MinDistToEdge(inset, ins[c2], e2, m);
                double gap = d1 + d2;
                double relErr = Math.Abs(gap - rib) / rib;
                if (relErr > worstRelErr) worstRelErr = relErr;
                checkedEdges++;
            }

            Check(checkedEdges > 0, pt + " found shared interior edges for rib gap check");
            Console.WriteLine("  adjacent rib gap {0} (fullWrap={1}): shared={2}, worst rel err={3:P1}",
                pt, cone.IsFullWrap, checkedEdges, worstRelErr);
            Check(worstRelErr < 0.10, pt + " adjacent cell rib gap equals ribThickness within tolerance");
        }

        private static double MinDistToEdge(GridMathEngine eng, CellLoop2D loop, int edgeIdx, Point3D m)
        {
            UV c = loop.Vertices[edgeIdx];
            UV d = loop.Vertices[(edgeIdx + 1) % loop.Vertices.Count];
            double best = double.MaxValue;
            for (int k = 0; k <= 200; k++)
            {
                double f = k / 200.0;
                Point3D q = eng.EvaluateCone(c.U + f * (d.U - c.U), c.V + f * (d.V - c.V)).Point;
                double dist = m.DistanceTo(q);
                if (dist < best) best = dist;
            }
            return best;
        }

        private static void TestNonStaggered()
        {
            Console.WriteLine("=== non-staggered rows ===");
            double span = 119.1 * Math.PI / 180.0;
            ConeDefinition[] cones =
            {
                new ConeDefinition(80, 30, 150, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new ConeDefinition(100, 100, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0))
            };
            foreach (ConeDefinition c in cones)
            {
                foreach (PatternType pt in new[] { PatternType.Orthogrid, PatternType.Isogrid, PatternType.Hexagrid })
                {
                    GridParameters gp = Make(pt, 2.0);
                    gp.StaggerOddRows = false;
                    gp.CircumferentialCount = c.IsFullWrap ? 12 : 6;
                    var eng = new GridMathEngine(c, gp);
                    Check(eng.PrintVerification(Console.Out), "non-staggered/" + pt + "/full=" + c.IsFullWrap + " verification");

                    if (pt == PatternType.Hexagrid)
                    {
                        double row0MaxV = double.MinValue, row1MinV = double.MaxValue;
                        foreach (CellLoop2D loop in eng.GenerateCellLoops())
                        {
                            foreach (UV uv in loop.Vertices)
                            {
                                if (loop.Row == 0 && uv.V > row0MaxV) row0MaxV = uv.V;
                                if (loop.Row == 1 && uv.V < row1MinV) row1MinV = uv.V;
                            }
                        }
                        Check(row0MaxV < row1MinV, "non-staggered Hexagrid rows do not overlap vertically");
                    }
                }
            }
        }

        private static void TestPolygonSideRegularity()
        {
            Console.WriteLine("=== PolygonSideMm regularity & PatternAngleDeg ===");
            double span = 119.1 * Math.PI / 180.0;
            ConeDefinition[] cones =
            {
                new ConeDefinition(150, 150, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new ConeDefinition(180, 120, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new ConeDefinition(200, 200, 350, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0)),
                new ConeDefinition(220, 140, 350, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0))
            };

            const double side = 40.0;
            foreach (ConeDefinition c in cones)
            {
                foreach (PatternType pt in new[] { PatternType.Hexagrid, PatternType.Isogrid, PatternType.Orthogrid })
                {
                    int expectedVerts = pt == PatternType.Hexagrid ? 6 : (pt == PatternType.Isogrid ? 3 : 4);

                    // Nominal (rib=0) regularity + full-wrap seam closure
                    var gp0 = new GridParameters
                    {
                        PatternType = pt,
                        PolygonSideMm = side,
                        PatternAngleDeg = 0.0,
                        RibThicknessMm = 0.0,
                        TopMarginMm = 10.0,
                        BottomMarginMm = 10.0
                    };
                    var eng0 = new GridMathEngine(c, gp0);
                    List<CellLoop2D> loops0 = eng0.GenerateCellLoops();
                    Check(eng0.PrintVerification(Console.Out), "regular/" + pt + "/full=" + c.IsFullWrap + "/rib=0 verification");

                    int interiorCount = 0;
                    double worstRatio = 1.0;
                    foreach (CellLoop2D cell in loops0)
                    {
                        if (cell.Vertices.Count != expectedVerts) continue;
                        bool interior = true;
                        double minE = double.MaxValue, maxE = 0.0;
                        for (int i = 0; i < cell.Vertices.Count; i++)
                        {
                            UV a = cell.Vertices[i], b = cell.Vertices[(i + 1) % cell.Vertices.Count];
                            if (a.V <= 0.02 || a.V >= 0.98)
                            { interior = false; break; }
                            if (!c.IsFullWrap && (a.U <= c.UStart + 1e-5 || a.U >= c.UEnd - 1e-5))
                            { interior = false; break; }
                            double dx = (b.U - a.U) * eng0.ReferenceRadius;
                            double dy = (b.V - a.V) * eng0.DomainSlantHeight;
                            double e = Math.Sqrt(dx * dx + dy * dy);
                            if (e < minE) minE = e;
                            if (e > maxE) maxE = e;
                        }
                        if (!interior) continue;
                        interiorCount++;
                        double ratio = maxE / minE;
                        if (ratio > worstRatio) worstRatio = ratio;
                    }
                    Check(interiorCount > 0, "regular/" + pt + "/full=" + c.IsFullWrap + " has interior unclipped cells");
                    Console.WriteLine("  regular {0} (full={1}, cyl={2}): cols={3} rows={4} interior={5} max/min edge={6:F5}",
                        pt, c.IsFullWrap, c.IsCylinder, eng0.ComputedColumnCount, eng0.ComputedRowCount, interiorCount, worstRatio);
                    Check(worstRatio < 1.02, "regular/" + pt + " developed edges equal length (max/min < 1.02)");

                    if (c.IsFullWrap)
                    {
                        double du = GridMathEngine.TwoPi / eng0.ComputedColumnCount;
                        Dictionary<string, int> e0 = EdgeUsage(eng0, loops0, 0);
                        Dictionary<string, int> e1 = EdgeUsage(eng0, loops0, du);
                        bool same = e0.Count == e1.Count;
                        if (same) foreach (var kv in e0) { int cnt; if (!e1.TryGetValue(kv.Key, out cnt) || cnt != kv.Value) { same = false; break; } }
                        Check(same, "regular/" + pt + " full-wrap seam closes (invariant under 2pi/cols)");
                    }

                    // Inset (rib=2.0) checks
                    var gpR = new GridParameters
                    {
                        PatternType = pt,
                        PolygonSideMm = side,
                        PatternAngleDeg = 0.0,
                        RibThicknessMm = 2.0,
                        TopMarginMm = 10.0,
                        BottomMarginMm = 10.0
                    };
                    var engR = new GridMathEngine(c, gpR);
                    List<CellLoop2D> loopsR = engR.GenerateCellLoops();
                    Check(engR.PrintVerification(Console.Out), "regular/" + pt + "/full=" + c.IsFullWrap + "/rib=2 verification");

                    if (!c.IsFullWrap)
                    {
                        foreach (CellLoop2D cell in loopsR)
                            foreach (UV uv in cell.Vertices)
                            {
                                Check(uv.U > c.UStart && uv.U < c.UEnd, "regular partial/" + pt + " U strictly inside (uStart, uEnd)");
                                Check(uv.V > 0.0 && uv.V < 1.0, "regular partial/" + pt + " V strictly inside (0, 1)");
                            }
                    }

                    if (c.IsCylinder)
                    {
                        double worstInsetRatio = 1.0;
                        foreach (CellLoop2D cell in loopsR)
                        {
                            if (cell.Vertices.Count != expectedVerts) continue;
                            bool interior = true;
                            double minE = double.MaxValue, maxE = 0.0;
                            for (int i = 0; i < cell.Vertices.Count; i++)
                            {
                                UV a = cell.Vertices[i], b = cell.Vertices[(i + 1) % cell.Vertices.Count];
                                if (a.V <= 0.05 || a.V >= 0.95)
                                { interior = false; break; }
                                if (!c.IsFullWrap && (a.U <= c.UStart + 0.02 || a.U >= c.UEnd - 0.02))
                                { interior = false; break; }
                                double dx = (b.U - a.U) * engR.ReferenceRadius;
                                double dy = (b.V - a.V) * engR.DomainSlantHeight;
                                double e = Math.Sqrt(dx * dx + dy * dy);
                                if (e < minE) minE = e;
                                if (e > maxE) maxE = e;
                            }
                            if (!interior) continue;
                            double ratio = maxE / minE;
                            if (ratio > worstInsetRatio) worstInsetRatio = ratio;
                        }
                        Check(worstInsetRatio < 1.02, "regular inset/" + pt + " cylinder edges equal length (max/min < 1.02)");
                    }
                }
            }

            // Rotation angle checks: 30 deg Hexagrid (flat-top), 45 deg Orthogrid (diamond), -22.5 deg Isogrid
            ConeDefinition rotCone = new ConeDefinition(200, 200, 350, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0));
            PatternType[] rotPatterns = { PatternType.Hexagrid, PatternType.Orthogrid, PatternType.Isogrid };
            double[] rotAngles = { 30.0, 45.0, -22.5 };
            for (int k = 0; k < rotPatterns.Length; k++)
            {
                var gpRot = new GridParameters
                {
                    PatternType = rotPatterns[k],
                    PolygonSideMm = side,
                    PatternAngleDeg = rotAngles[k],
                    RibThicknessMm = 2.0,
                    TopMarginMm = 10.0,
                    BottomMarginMm = 10.0
                };
                var engRot = new GridMathEngine(rotCone, gpRot);
                Check(engRot.PrintVerification(Console.Out), "rotated/" + rotPatterns[k] + "@" + rotAngles[k] + " verification");

                if (rotPatterns[k] == PatternType.Hexagrid)
                {
                    bool foundHorizontalEdge = false;
                    foreach (CellLoop2D cell in engRot.GenerateCellLoops())
                    {
                        if (cell.Vertices.Count != 6) continue;
                        for (int i = 0; i < 6; i++)
                        {
                            UV a = cell.Vertices[i], b = cell.Vertices[(i + 1) % 6];
                            double dx = Math.Abs((b.U - a.U) * engRot.ReferenceRadius);
                            double dy = Math.Abs((b.V - a.V) * engRot.DomainSlantHeight);
                            if (dx > 10.0 && dy < 1e-4) { foundHorizontalEdge = true; break; }
                        }
                        if (foundHorizontalEdge) break;
                    }
                    Check(foundHorizontalEdge, "Hexagrid at 30 deg has horizontal (flat-top) edges");
                }
            }
        }

        private static void TestBoundaryCoverage()
        {
            Console.WriteLine("=== Boundary coverage (top & bottom margins) ===");
            double span = 119.1 * Math.PI / 180.0;
            ConeDefinition[] cones =
            {
                new ConeDefinition(150, 150, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new ConeDefinition(200, 200, 350, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0))
            };
            double[] angles = { 0.0, 30.0, 45.0 };

            foreach (ConeDefinition c in cones)
            {
                foreach (PatternType pt in new[] { PatternType.Hexagrid, PatternType.Isogrid, PatternType.Orthogrid })
                {
                    foreach (double ang in angles)
                    {
                        if (c.IsFullWrap && ang != 0.0) continue;

                        var gp = new GridParameters
                        {
                            PatternType = pt,
                            PolygonSideMm = 40.0,
                            PatternAngleDeg = ang,
                            RibThicknessMm = 2.0,
                            TopMarginMm = 10.0,
                            BottomMarginMm = 10.0
                        };
                        var eng = new GridMathEngine(c, gp);
                        List<CellLoop2D> loops = eng.GenerateCellLoops();
                        Check(eng.PrintVerification(Console.Out), string.Format("coverage/{0}/full={1}/ang={2} verification", pt, c.IsFullWrap, ang));

                        // Divide the angular span into 5 slices; EVERY slice must have a cell touching near v=0 and v=1.
                        double sliceW = c.AngularSpan / 5.0;
                        double minVGlobal = 1.0, maxVGlobal = 0.0;
                        for (int s = 0; s < 5; s++)
                        {
                            double uLo = c.UStart + s * sliceW;
                            double uHi = uLo + sliceW;
                            double sMinV = 1.0, sMaxV = 0.0;
                            foreach (CellLoop2D cell in loops)
                            {
                                double cu = 0.0, vMin = 1.0, vMax = 0.0;
                                foreach (UV uv in cell.Vertices)
                                {
                                    cu += uv.U;
                                    if (uv.V < vMin) vMin = uv.V;
                                    if (uv.V > vMax) vMax = uv.V;
                                }
                                cu /= cell.Vertices.Count;
                                if (cu >= uLo - 1e-6 && cu <= uHi + 1e-6)
                                {
                                    if (vMin < sMinV) sMinV = vMin;
                                    if (vMax > sMaxV) sMaxV = vMax;
                                }
                            }
                            if (sMinV < minVGlobal) minVGlobal = sMinV;
                            if (sMaxV > maxVGlobal) maxVGlobal = sMaxV;
                            Check(sMinV < 0.08, string.Format("coverage/{0}/full={1}/ang={2}/slice={3} fills bottom (minV={4:F4})", pt, c.IsFullWrap, ang, s, sMinV));
                            Check(sMaxV > 0.92, string.Format("coverage/{0}/full={1}/ang={2}/slice={3} fills top (maxV={4:F4})", pt, c.IsFullWrap, ang, s, sMaxV));
                        }
                        Console.WriteLine("  coverage {0} (full={1}, ang={2}): cells={3}, minV={4:F4}, maxV={5:F4}",
                            pt, c.IsFullWrap, ang, loops.Count, minVGlobal, maxVGlobal);
                    }
                }
            }
        }

        private static void TestRectangularOrthogrid()
        {
            Console.WriteLine("=== Rectangular Orthogrid ===");
            double span = 119.1 * Math.PI / 180.0;
            ConeDefinition[] cones =
            {
                new ConeDefinition(150, 150, 300, new Point3D(0, 0, 0), new Vector3D(0, 0, 1)),
                new ConeDefinition(200, 200, 350, new Point3D(0, 0, 0), new Vector3D(0, 0, 1), 0.0, span, new Vector3D(1, 0, 0))
            };

            foreach (ConeDefinition c in cones)
            {
                var gp = new GridParameters
                {
                    PatternType = PatternType.Orthogrid,
                    PolygonSideMm = 60.0,
                    OrthoSquare = false,
                    OrthoHeightMm = 20.0,
                    PatternAngleDeg = 0.0,
                    RibThicknessMm = 0.0,
                    TopMarginMm = 10.0,
                    BottomMarginMm = 10.0
                };
                var eng = new GridMathEngine(c, gp);
                List<CellLoop2D> loops = eng.GenerateCellLoops();
                Check(eng.PrintVerification(Console.Out), "rectOrtho/full=" + c.IsFullWrap + " verification");

                int interiorFound = 0;
                double worstAspectErr = 0.0;
                foreach (CellLoop2D cell in loops)
                {
                    if (cell.Vertices.Count != 4) continue;
                    double minU = double.MaxValue, maxU = double.MinValue;
                    double minV = double.MaxValue, maxV = double.MinValue;
                    foreach (UV uv in cell.Vertices)
                    {
                        if (uv.U < minU) minU = uv.U;
                        if (uv.U > maxU) maxU = uv.U;
                        if (uv.V < minV) minV = uv.V;
                        if (uv.V > maxV) maxV = uv.V;
                    }
                    // Skip cells clipped vertically or horizontally
                    if (minV <= 1e-4 || maxV >= 1.0 - 1e-4) continue;
                    if (!c.IsFullWrap && (minU <= c.UStart + 1e-4 || maxU >= c.UEnd - 1e-4)) continue;

                    double w = (maxU - minU) * eng.ReferenceRadius;
                    double h = (maxV - minV) * eng.DomainSlantHeight;
                    double aspect = w / h;
                    double err = Math.Abs(aspect - 3.0) / 3.0;
                    if (err > worstAspectErr) worstAspectErr = err;
                    interiorFound++;
                }
                Console.WriteLine("  rectOrtho (full={0}): interior={1}, worst aspect err vs 3:1 = {2:P2}", c.IsFullWrap, interiorFound, worstAspectErr);
                Check(interiorFound > 0, "rectOrtho/full=" + c.IsFullWrap + " has interior cells");
                Check(worstAspectErr < 0.02, "rectOrtho/full=" + c.IsFullWrap + " interior aspect ratio is 3:1");
            }
        }
    }
}

