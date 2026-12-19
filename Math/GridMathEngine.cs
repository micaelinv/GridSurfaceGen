using System;
using System.Collections.Generic;
using System.IO;
using GridSurfaceGen.Models;

namespace GridSurfaceGen.Geometry
{
    /// <summary>
    /// Pure analytical cone/cylinder math and Orthogrid/Isogrid/Hexagrid cell-loop generators.
    /// No SolidWorks types. Units: mm / radians.
    ///
    /// Surface:  P(u,v) = O + t·a + R(t)·(cos u·e1 + sin u·e2),  t = marginBottom + v·(H − marginTop − marginBottom)
    /// Normal :  n(u)   = cosα·(cos u·e1 + sin u·e2) + sinα·a      (α = atan2(R1−R2, H); outward)
    ///
    /// Grid layout: cells are laid out on a nominal developed rectangle W × Hd, where
    /// W = 2π·Rm (Rm = radius at mid-domain) split into N identical columns (so the pattern is exactly
    /// 2π/N periodic and closes on the seam), and Hd = slant length of the domain. Each cell edge is then
    /// inset by ribThickness/2 measured in LOCAL physical units (arc = R(v)·du, slant = k·dv) at that
    /// edge's mid-height. Neighbouring cells share edges and use the same local radius, so the rib
    /// between them is exactly ribThickness wide even as R shrinks from R1 to R2.
    /// </summary>
    public sealed class GridMathEngine
    {
        public const double TwoPi = 2.0 * System.Math.PI;
        private static readonly double Sqrt3 = System.Math.Sqrt(3.0);

        private readonly ConeDefinition _cone;
        private readonly GridParameters _p;

        private readonly Vector3D _a, _e1, _e2;
        private readonly double _uStart, _deltaU;
        private readonly bool _isFullWrap;
        private readonly double _tStart, _tSpan;   // axial domain [tStart, tStart+tSpan]
        private readonly double _hd;               // slant length of the domain (physical height of v ∈ [0,1])
        private readonly double _rm;               // reference radius (mid-domain)
        private readonly double _wDomain;          // developed physical width = deltaU·Rm
        private double _w;                         // nominal physical column width
        private int _cols, _rows;
        private readonly double _halfRib;

        public GridMathEngine(ConeDefinition cone, GridParameters p)
        {
            if (cone == null) throw new ArgumentNullException("cone");
            if (p == null) throw new ArgumentNullException("p");
            bool useSide = p.PolygonSideMm > 0.0;
            if (useSide)
            {
                if (double.IsNaN(p.PolygonSideMm) || double.IsInfinity(p.PolygonSideMm))
                    throw new ArgumentException("PolygonSideMm must be a finite positive value.");
                if (p.PatternType == PatternType.Orthogrid && !p.OrthoSquare)
                {
                    if (double.IsNaN(p.OrthoHeightMm) || double.IsInfinity(p.OrthoHeightMm) || !(p.OrthoHeightMm > 0.0))
                        throw new ArgumentException("OrthoHeightMm must be a finite positive value when OrthoSquare is false.");
                }
            }
            else
            {
                if (p.CircumferentialCount < 3) throw new ArgumentException("CircumferentialCount (N) must be >= 3.");
                if (p.AxialRows < 1) throw new ArgumentException("AxialRows must be >= 1.");
            }
            if (!(p.RibThicknessMm >= 0)) throw new ArgumentException("RibThicknessMm must be >= 0.");
            if (!(p.TopMarginMm >= 0) || !(p.BottomMarginMm >= 0)) throw new ArgumentException("Margins must be >= 0.");
            if (p.TopMarginMm + p.BottomMarginMm >= cone.Height - 1e-9)
                throw new ArgumentException("Margins leave no axial extent.");

            _cone = cone;
            _p = p;
            _a = cone.AxisDirection;

            // Reference direction e1 (u = 0 direction), perpendicular to the axis.
            if (cone.ReferenceDirection.HasValue)
            {
                _e1 = cone.ReferenceDirection.Value;
            }
            else
            {
                Vector3D helper = System.Math.Abs(_a.X) <= System.Math.Abs(_a.Y) && System.Math.Abs(_a.X) <= System.Math.Abs(_a.Z)
                    ? new Vector3D(1, 0, 0)
                    : (System.Math.Abs(_a.Y) <= System.Math.Abs(_a.Z) ? new Vector3D(0, 1, 0) : new Vector3D(0, 0, 1));
                _e1 = (helper - _a * Vector3D.Dot(helper, _a)).Normalized();
            }
            _e2 = Vector3D.Cross(_a, _e1);   // right-handed: e1 × e2 = a

            _uStart = cone.UStart;
            _deltaU = cone.AngularSpan;
            _isFullWrap = cone.IsFullWrap;

            _tStart = p.BottomMarginMm;
            _tSpan = cone.Height - p.TopMarginMm - p.BottomMarginMm;
            _hd = _tSpan * cone.SlantLength / cone.Height;

            double rBot = cone.RadiusAt(_tStart), rTop = cone.RadiusAt(_tStart + _tSpan);
            if (System.Math.Min(rBot, rTop) < 1e-6)
                throw new ArgumentException("Cone radius vanishes inside the grid domain; increase the margin at the apex.");
            _rm = 0.5 * (rBot + rTop);
            _wDomain = (_isFullWrap ? TwoPi : _deltaU) * _rm;
            _halfRib = 0.5 * p.RibThicknessMm;

            if (useSide)
            {
                double w0 = p.PatternType == PatternType.Hexagrid ? Sqrt3 * p.PolygonSideMm : p.PolygonSideMm;
                _cols = System.Math.Max(1, (int)System.Math.Round(_wDomain / w0));
                _w = _isFullWrap ? (_wDomain / System.Math.Max(3, _cols)) : w0;
                double rowPitch = p.PatternType == PatternType.Hexagrid
                    ? (p.StaggerOddRows ? 1.5 * p.PolygonSideMm : 2.0 * p.PolygonSideMm)
                    : (p.PatternType == PatternType.Isogrid
                        ? 0.5 * Sqrt3 * p.PolygonSideMm
                        : (p.OrthoSquare ? p.PolygonSideMm : p.OrthoHeightMm));
                _rows = System.Math.Max(1, (int)System.Math.Ceiling(_hd / rowPitch));
            }
            else
            {
                _cols = p.CircumferentialCount;
                _rows = p.AxialRows;
                _w = _wDomain / p.CircumferentialCount;
            }
        }

        public ConeDefinition Cone { get { return _cone; } }
        public bool IsFullWrap { get { return _isFullWrap; } }
        public double DomainSlantHeight { get { return _hd; } }
        public double ReferenceRadius { get { return _rm; } }
        public double NominalColumnWidth { get { return _w; } }
        public int ComputedColumnCount { get { return _cols; } }
        public int ComputedRowCount { get { return _rows; } }

        // ------------------------------------------------------------------ surface evaluation

        /// <summary>Axial distance t (mm from base along the axis) for v ∈ [0,1].</summary>
        public double AxialAt(double v) { return _tStart + v * _tSpan; }

        /// <summary>Wraps u into [0, 2π); values within 1e-12 of 2π snap to exactly 0 (seam closure).</summary>
        public static double WrapU(double u)
        {
            double w = u % TwoPi;
            if (w < 0) w += TwoPi;
            if (TwoPi - w < 1e-12) w = 0.0;
            return w;
        }

        /// <summary>Point and exact outward unit normal at (u, v). u is wrapped; v ∈ [0,1] is the grid domain.</summary>
        public SurfaceSample EvaluateCone(double u, double v)
        {
            double uw = WrapU(u);
            double cu = System.Math.Cos(uw), su = System.Math.Sin(uw);
            Vector3D radial = _e1 * cu + _e2 * su;

            double t = AxialAt(v);
            double r = _cone.RadiusAt(t);

            double dr = _cone.BaseRadius - _cone.TopRadius;
            double slant = _cone.SlantLength;
            double cosA = _cone.Height / slant;   // cos α
            double sinA = dr / slant;             // sin α (0 for a cylinder)

            SurfaceSample s;
            s.Point = _cone.AxisOrigin + _a * t + radial * r;
            s.Normal = (radial * cosA + _a * sinA).Normalized();
            return s;
        }

        private double RadiusAtV(double v) { return _cone.RadiusAt(AxialAt(v)); }

        // ------------------------------------------------------------------ cell generation (u,v)

        /// <summary>Closed (u,v) cell loops, inset by ribThickness/2 (physical). U unwrapped, CCW.</summary>
        public List<CellLoop2D> GenerateCellLoops()
        {
            var cells = new List<CellLoop2D>();
            if (_p.PolygonSideMm > 0.0)
            {
                if (_isFullWrap && System.Math.Abs(_p.PatternAngleDeg) < 1e-6)
                    BuildRegularFullWrap(cells);
                else
                    BuildRegularClipped(cells);
                if (cells.Count == 0)
                    throw new InvalidOperationException("No valid cells fit in the domain (check PolygonSideMm, RibThicknessMm, and margins).");
                return cells;
            }

            switch (_p.PatternType)
            {
                case PatternType.Orthogrid: BuildOrthogrid(cells); break;
                case PatternType.Isogrid: BuildIsogrid(cells); break;
                case PatternType.Hexagrid: BuildHexagrid(cells); break;
                default: throw new NotSupportedException("Unknown pattern type.");
            }
            return cells;
        }

        /// <summary>Cell loops evaluated on the surface: 3D vertices + outward normals.</summary>
        public List<CellLoop3D> GenerateCellLoops3D()
        {
            return GenerateCellLoops3D(GenerateCellLoops());
        }

        /// <summary>Evaluates pre-generated (u,v) cell loops on the surface without re-running lattice generation.</summary>
        public List<CellLoop3D> GenerateCellLoops3D(List<CellLoop2D> loops2)
        {
            var result = new List<CellLoop3D>();
            if (loops2 == null) return result;
            foreach (CellLoop2D c in loops2)
            {
                var l = new CellLoop3D { Pattern = c.Pattern, Row = c.Row, Column = c.Column };
                foreach (UV uv in c.Vertices)
                {
                    SurfaceSample s = EvaluateCone(uv.U, uv.V);
                    l.Vertices.Add(s.Point);
                    l.Normals.Add(s.Normal);
                }
                result.Add(l);
            }
            return result;
        }

        // Nominal polygons are authored in physical-ish developed coords (x along circumference, y along slant)
        // and converted to (u,v):  u = x / Rm,  v = y / Hd.

        private void Add(List<CellLoop2D> cells, int row, int col, double[] xy)
        {
            var c = new CellLoop2D { Pattern = _p.PatternType, Row = row, Column = col };
            for (int i = 0; i < xy.Length; i += 2)
                c.Vertices.Add(new UV(_uStart + xy[i] / _rm, xy[i + 1] / _hd));
            c.Vertices = Inset(c.Vertices);
            cells.Add(c);
        }

        private void BuildOrthogrid(List<CellLoop2D> cells)
        {
            int n = _p.CircumferentialCount, rows = _p.AxialRows;
            double h = _hd / rows;
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < n; c++)
                {
                    double x0 = c * _w, x1 = (c + 1) * _w, y0 = r * h, y1 = (r + 1) * h;
                    Add(cells, r, c, new[] { x0, y0, x1, y0, x1, y1, x0, y1 });
                }
        }

        private void BuildIsogrid(List<CellLoop2D> cells)
        {
            // Triangles with base w on the hoop lines; alternate rows shifted by w/2 so the ±60° (equilateral
            // when h = w·√3/2) diagonals run continuously across rows.
            int n = _p.CircumferentialCount, rows = _p.AxialRows;
            double h = _hd / rows;
            double wTot = n * _w;
            for (int r = 0; r < rows; r++)
            {
                double y0 = r * h, y1 = (r + 1) * h;
                bool stagger = _p.StaggerOddRows && (r % 2 == 1);
                if (_isFullWrap)
                {
                    double o = stagger ? 0.5 : 0.0;
                    for (int i = 0; i < n; i++)
                    {
                        double xl = (i + o) * _w;
                        Add(cells, r, 2 * i, new[] { xl, y0, xl + _w, y0, xl + 0.5 * _w, y1 });
                        Add(cells, r, 2 * i + 1, new[] { xl + _w, y0, xl + 1.5 * _w, y1, xl + 0.5 * _w, y1 });
                    }
                }
                else if (!stagger)
                {
                    int col = 0;
                    Add(cells, r, col++, new[] { 0.0, y0, 0.5 * _w, y1, 0.0, y1 });
                    for (int i = 0; i < n; i++)
                        Add(cells, r, col++, new[] { i * _w, y0, (i + 1) * _w, y0, (i + 0.5) * _w, y1 });
                    for (int i = 0; i < n - 1; i++)
                        Add(cells, r, col++, new[] { (i + 1) * _w, y0, (i + 1.5) * _w, y1, (i + 0.5) * _w, y1 });
                    Add(cells, r, col++, new[] { wTot, y0, wTot, y1, wTot - 0.5 * _w, y1 });
                }
                else
                {
                    int col = 0;
                    Add(cells, r, col++, new[] { 0.0, y0, 0.5 * _w, y0, 0.0, y1 });
                    for (int i = 0; i < n; i++)
                        Add(cells, r, col++, new[] { (i + 0.5) * _w, y0, (i + 1) * _w, y1, i * _w, y1 });
                    for (int i = 0; i < n - 1; i++)
                        Add(cells, r, col++, new[] { (i + 0.5) * _w, y0, (i + 1.5) * _w, y0, (i + 1) * _w, y1 });
                    Add(cells, r, col++, new[] { wTot - 0.5 * _w, y0, wTot, y0, wTot, y1 });
                }
            }
        }

        private void BuildHexagrid(List<CellLoop2D> cells)
        {
            // Pointy-top hexagons: flat-to-flat width = w (so N fit the angular span),
            // vertex-to-vertex height hh, row pitch 0.75·hh when staggered (odd rows shifted by w/2),
            // or non-overlapping row pitch hh when staggering is disabled.
            int n = _p.CircumferentialCount, rows = _p.AxialRows;
            double hh = _p.StaggerOddRows
                ? _hd / (0.75 * (rows - 1) + 1.0)
                : _hd / rows;
            double hw = 0.5 * _w;
            double wTot = n * _w;
            for (int r = 0; r < rows; r++)
            {
                double cy = _p.StaggerOddRows
                    ? 0.5 * hh + r * 0.75 * hh
                    : (r + 0.5) * hh;
                bool stagger = _p.StaggerOddRows && (r % 2 == 1);
                if (_isFullWrap || !stagger)
                {
                    double o = stagger ? 0.5 : 0.0;
                    for (int c = 0; c < n; c++)
                    {
                        double cx = (c + 0.5 + o) * _w;
                        Add(cells, r, c, new[]
                        {
                            cx,      cy - 0.5 * hh,
                            cx + hw, cy - 0.25 * hh,
                            cx + hw, cy + 0.25 * hh,
                            cx,      cy + 0.5 * hh,
                            cx - hw, cy + 0.25 * hh,
                            cx - hw, cy - 0.25 * hh
                        });
                    }
                }
                else
                {
                    int col = 0;
                    Add(cells, r, col++, new[]
                    {
                        0.0, cy - 0.5 * hh,
                        hw,  cy - 0.25 * hh,
                        hw,  cy + 0.25 * hh,
                        0.0, cy + 0.5 * hh
                    });
                    for (int c = 0; c < n - 1; c++)
                    {
                        double cx = (c + 1.0) * _w;
                        Add(cells, r, col++, new[]
                        {
                            cx,      cy - 0.5 * hh,
                            cx + hw, cy - 0.25 * hh,
                            cx + hw, cy + 0.25 * hh,
                            cx,      cy + 0.5 * hh,
                            cx - hw, cy + 0.25 * hh,
                            cx - hw, cy - 0.25 * hh
                        });
                    }
                    Add(cells, r, col++, new[]
                    {
                        wTot,      cy - 0.5 * hh,
                        wTot,      cy + 0.5 * hh,
                        wTot - hw, cy + 0.25 * hh,
                        wTot - hw, cy - 0.25 * hh
                    });
                }
            }
        }

        // ------------------------------------------------------------------ regular side-length generators

        private struct XY
        {
            public readonly double X, Y;
            public XY(double x, double y) { X = x; Y = y; }
        }

        private void BuildRegularFullWrap(List<CellLoop2D> cells)
        {
            double s = _p.PolygonSideMm;
            double orthoH = _p.OrthoSquare ? s : _p.OrthoHeightMm;
            double w0 = _p.PatternType == PatternType.Hexagrid ? Sqrt3 * s : s;
            int nCols = System.Math.Max(3, (int)System.Math.Round(_wDomain / w0));
            double wEff = _wDomain / nCols;
            double scale = wEff / w0;
            double sEff = s * scale;
            _cols = nCols;
            _w = wEff;

            var rowSet = new HashSet<int>();

            if (_p.PatternType == PatternType.Orthogrid)
            {
                double cellH = orthoH * scale;
                int nRows = System.Math.Max(1, (int)System.Math.Floor(_hd / cellH + 1e-9));
                double yOff = 0.5 * (_hd - nRows * cellH);
                int rStart = yOff > 1e-6 ? -2 : -2;
                int rEnd = nRows + 1;
                for (int r = rStart; r <= rEnd; r++)
                {
                    double y0 = yOff + r * cellH, y1 = y0 + cellH;
                    for (int c = 0; c < nCols; c++)
                    {
                        double x0 = c * wEff, x1 = (c + 1) * wEff;
                        if (AddRegularPoly(cells, r, c, new[] { x0, y0, x1, y0, x1, y1, x0, y1 }, false, true))
                            rowSet.Add(r);
                    }
                }
            }
            else if (_p.PatternType == PatternType.Isogrid)
            {
                double cellH = 0.5 * Sqrt3 * sEff;
                int nRows = System.Math.Max(1, (int)System.Math.Floor(_hd / cellH + 1e-9));
                double yOff = 0.5 * (_hd - nRows * cellH);
                for (int r = -2; r <= nRows + 1; r++)
                {
                    double y0 = yOff + r * cellH, y1 = y0 + cellH;
                    bool stagger = _p.StaggerOddRows && (((r % 2) + 2) % 2 == 1);
                    double o = stagger ? 0.5 : 0.0;
                    for (int i = 0; i < nCols; i++)
                    {
                        double xl = (i + o) * wEff;
                        if (AddRegularPoly(cells, r, 2 * i, new[] { xl, y0, xl + wEff, y0, xl + 0.5 * wEff, y1 }, false, true))
                            rowSet.Add(r);
                        if (AddRegularPoly(cells, r, 2 * i + 1, new[] { xl + wEff, y0, xl + 1.5 * wEff, y1, xl + 0.5 * wEff, y1 }, false, true))
                            rowSet.Add(r);
                    }
                }
            }
            else
            {
                double cellH = 2.0 * sEff;
                double rowPitch = _p.StaggerOddRows ? 1.5 * sEff : 2.0 * sEff;
                int nRows = System.Math.Max(1, (int)System.Math.Floor((_hd - cellH) / rowPitch + 1e-9) + 1);
                double totalH = (nRows - 1) * rowPitch + cellH;
                double yOff = 0.5 * (_hd - totalH);
                double hw = 0.5 * wEff;
                for (int r = -2; r <= nRows + 1; r++)
                {
                    double cy = yOff + sEff + r * rowPitch;
                    bool stagger = _p.StaggerOddRows && (((r % 2) + 2) % 2 == 1);
                    double o = stagger ? 0.5 : 0.0;
                    for (int c = 0; c < nCols; c++)
                    {
                        double cx = (c + 0.5 + o) * wEff;
                        if (AddRegularPoly(cells, r, c, new[]
                        {
                            cx,      cy - sEff,
                            cx + hw, cy - 0.5 * sEff,
                            cx + hw, cy + 0.5 * sEff,
                            cx,      cy + sEff,
                            cx - hw, cy + 0.5 * sEff,
                            cx - hw, cy - 0.5 * sEff
                        }, false, true))
                            rowSet.Add(r);
                    }
                }
            }

            _rows = rowSet.Count;
        }

        private void BuildRegularClipped(List<CellLoop2D> cells)
        {
            double s = _p.PolygonSideMm;
            double orthoH = _p.OrthoSquare ? s : _p.OrthoHeightMm;
            double maxCell = System.Math.Max(s, orthoH);
            double cxDom = 0.5 * _wDomain, cyDom = 0.5 * _hd;
            double halfDiag = 0.5 * System.Math.Sqrt(_wDomain * _wDomain + _hd * _hd) + 3.0 * maxCell;
            double theta = _p.PatternAngleDeg * System.Math.PI / 180.0;
            double cosT = System.Math.Cos(theta), sinT = System.Math.Sin(theta);

            var rowSet = new HashSet<int>();
            var colSet = new HashSet<int>();

            if (_p.PatternType == PatternType.Orthogrid)
            {
                _w = s;
                int cMin = (int)System.Math.Floor(-halfDiag / s) - 3;
                int cMax = (int)System.Math.Ceiling(halfDiag / s) + 3;
                int rMin = (int)System.Math.Floor(-halfDiag / orthoH) - 3;
                int rMax = (int)System.Math.Ceiling(halfDiag / orthoH) + 3;
                for (int r = rMin; r <= rMax; r++)
                {
                    double py0 = r * orthoH, py1 = py0 + orthoH;
                    for (int c = cMin; c <= cMax; c++)
                    {
                        double px0 = c * s, px1 = px0 + s;
                        if (AddRotatedClipped(cells, r, c, new[] { px0, py0, px1, py0, px1, py1, px0, py1 }, cosT, sinT, cxDom, cyDom))
                        { rowSet.Add(r); colSet.Add(c); }
                    }
                }
            }
            else if (_p.PatternType == PatternType.Isogrid)
            {
                _w = s;
                double h = 0.5 * Sqrt3 * s;
                int rMin = (int)System.Math.Floor(-halfDiag / h) - 3;
                int rMax = (int)System.Math.Ceiling(halfDiag / h) + 3;
                int iMin = (int)System.Math.Floor(-halfDiag / s) - 3;
                int iMax = (int)System.Math.Ceiling(halfDiag / s) + 3;
                for (int r = rMin; r <= rMax; r++)
                {
                    double py0 = r * h, py1 = py0 + h;
                    bool stagger = _p.StaggerOddRows && (((r % 2) + 2) % 2 == 1);
                    double o = stagger ? 0.5 * s : 0.0;
                    for (int i = iMin; i <= iMax; i++)
                    {
                        double xl = i * s + o;
                        if (AddRotatedClipped(cells, r, 2 * i, new[] { xl, py0, xl + s, py0, xl + 0.5 * s, py1 }, cosT, sinT, cxDom, cyDom))
                        { rowSet.Add(r); colSet.Add(2 * i); }
                        if (AddRotatedClipped(cells, r, 2 * i + 1, new[] { xl + s, py0, xl + 1.5 * s, py1, xl + 0.5 * s, py1 }, cosT, sinT, cxDom, cyDom))
                        { rowSet.Add(r); colSet.Add(2 * i + 1); }
                    }
                }
            }
            else
            {
                double w0 = Sqrt3 * s;
                double hw = 0.5 * w0;
                double rowPitch = _p.StaggerOddRows ? 1.5 * s : 2.0 * s;
                _w = w0;
                int rMin = (int)System.Math.Floor(-halfDiag / rowPitch) - 3;
                int rMax = (int)System.Math.Ceiling(halfDiag / rowPitch) + 3;
                int cMin = (int)System.Math.Floor(-halfDiag / w0) - 3;
                int cMax = (int)System.Math.Ceiling(halfDiag / w0) + 3;
                for (int r = rMin; r <= rMax; r++)
                {
                    double cy = r * rowPitch;
                    bool stagger = _p.StaggerOddRows && (((r % 2) + 2) % 2 == 1);
                    double o = stagger ? 0.5 * w0 : 0.0;
                    for (int c = cMin; c <= cMax; c++)
                    {
                        double cx = c * w0 + o;
                        double[] pts =
                        {
                            cx,      cy - s,
                            cx + hw, cy - 0.5 * s,
                            cx + hw, cy + 0.5 * s,
                            cx,      cy + s,
                            cx - hw, cy + 0.5 * s,
                            cx - hw, cy - 0.5 * s
                        };
                        if (AddRotatedClipped(cells, r, c, pts, cosT, sinT, cxDom, cyDom))
                        { rowSet.Add(r); colSet.Add(c); }
                    }
                }
            }

            _rows = rowSet.Count;
            _cols = colSet.Count;
        }

        private bool AddRegularPoly(List<CellLoop2D> cells, int row, int col, double[] xy, bool clipX, bool clipY)
        {
            var poly = new List<XY>(xy.Length / 2);
            for (int i = 0; i < xy.Length; i += 2)
                poly.Add(new XY(xy[i], xy[i + 1]));
            return FinalizeAndAdd(cells, row, col, poly, clipX, clipY);
        }

        private bool AddRotatedClipped(List<CellLoop2D> cells, int row, int col, double[] pxy,
                                       double cosT, double sinT, double cxDom, double cyDom)
        {
            var poly = new List<XY>(pxy.Length / 2);
            for (int i = 0; i < pxy.Length; i += 2)
            {
                double px = pxy[i], py = pxy[i + 1];
                poly.Add(new XY(cxDom + px * cosT - py * sinT, cyDom + px * sinT + py * cosT));
            }
            return FinalizeAndAdd(cells, row, col, poly, true, true);
        }

        private bool FinalizeAndAdd(List<CellLoop2D> cells, int row, int col, List<XY> poly, bool clipX, bool clipY)
        {
            if (clipX && clipY)
                poly = ClipToRect(poly, 0.0, _wDomain, 0.0, _hd);
            else if (clipY)
                poly = ClipToYRange(poly, 0.0, _hd);

            poly = DedupeXY(poly, 1e-5);
            if (poly.Count < 3) return false;

            double area2 = 0.0;
            for (int i = 0; i < poly.Count; i++)
            {
                XY a = poly[i], b = poly[(i + 1) % poly.Count];
                area2 += a.X * b.Y - b.X * a.Y;
            }
            if (System.Math.Abs(area2) < 2e-4) return false;
            if (area2 < 0.0) poly.Reverse();

            var uvPoly = new List<UV>(poly.Count);
            for (int i = 0; i < poly.Count; i++)
                uvPoly.Add(new UV(_uStart + poly[i].X / _rm, poly[i].Y / _hd));

            List<UV> inset;
            if (!TryInset(uvPoly, 0.05, out inset)) return false;

            cells.Add(new CellLoop2D { Pattern = _p.PatternType, Row = row, Column = col, Vertices = inset });
            return true;
        }

        private static List<XY> ClipToRect(List<XY> poly, double xMin, double xMax, double yMin, double yMax)
        {
            poly = ClipHalfPlane(poly, 1.0, 0.0, -xMin);
            poly = ClipHalfPlane(poly, -1.0, 0.0, xMax);
            poly = ClipHalfPlane(poly, 0.0, 1.0, -yMin);
            poly = ClipHalfPlane(poly, 0.0, -1.0, yMax);
            return poly;
        }

        private static List<XY> ClipToYRange(List<XY> poly, double yMin, double yMax)
        {
            poly = ClipHalfPlane(poly, 0.0, 1.0, -yMin);
            poly = ClipHalfPlane(poly, 0.0, -1.0, yMax);
            return poly;
        }

        /// <summary>Sutherland-Hodgman clip keeping ax + by + c >= 0.</summary>
        private static List<XY> ClipHalfPlane(List<XY> poly, double a, double b, double c)
        {
            var output = new List<XY>(poly.Count + 1);
            int n = poly.Count;
            if (n == 0) return output;

            XY prev = poly[n - 1];
            double dp = a * prev.X + b * prev.Y + c;
            for (int i = 0; i < n; i++)
            {
                XY cur = poly[i];
                double dc = a * cur.X + b * cur.Y + c;
                bool pIn = dp >= 0.0, cIn = dc >= 0.0;
                if (cIn)
                {
                    if (!pIn)
                    {
                        double t = dp / (dp - dc);
                        output.Add(new XY(prev.X + t * (cur.X - prev.X), prev.Y + t * (cur.Y - prev.Y)));
                    }
                    output.Add(cur);
                }
                else if (pIn)
                {
                    double t = dp / (dp - dc);
                    output.Add(new XY(prev.X + t * (cur.X - prev.X), prev.Y + t * (cur.Y - prev.Y)));
                }
                prev = cur;
                dp = dc;
            }
            return output;
        }

        private static List<XY> DedupeXY(List<XY> poly, double tol)
        {
            var res = new List<XY>(poly.Count);
            double tol2 = tol * tol;
            for (int i = 0; i < poly.Count; i++)
            {
                XY cur = poly[i];
                if (res.Count > 0)
                {
                    XY last = res[res.Count - 1];
                    double dx = cur.X - last.X, dy = cur.Y - last.Y;
                    if (dx * dx + dy * dy < tol2) continue;
                }
                res.Add(cur);
            }
            while (res.Count > 1)
            {
                XY first = res[0], last = res[res.Count - 1];
                double dx = first.X - last.X, dy = first.Y - last.Y;
                if (dx * dx + dy * dy < tol2) res.RemoveAt(res.Count - 1);
                else break;
            }
            return res;
        }

        // ------------------------------------------------------------------ rib-width inset

        /// <summary>
        /// Insets a CCW (u,v) polygon by ribThickness/2 in local physical units. Each edge is offset along its
        /// physical inward normal using the radius at that edge's mid-height; consecutive offset lines are
        /// intersected (lines stay straight in (u,v) because the local metric is a constant diagonal scale).
        /// </summary>
        private List<UV> Inset(List<UV> poly)
        {
            List<UV> res;
            if (!TryInset(poly, 0.0, out res))
                throw new InvalidOperationException("ribThickness is too large for the cell size (cell collapses).");
            return res;
        }

        /// <summary>
        /// Insets a convex CCW (u,v) polygon by ribThickness/2 in local physical units using
        /// iterative Sutherland-Hodgman half-plane clipping. Properly collapses tiny stub edges
        /// created by domain clipping without discarding valid large partial boundary cells.
        /// </summary>
        private bool TryInset(List<UV> poly, double minEdgeMm, out List<UV> result)
        {
            result = null;
            if (poly == null || poly.Count < 3) return false;

            if (_halfRib <= 0)
            {
                var copy = new List<UV>(poly);
                copy = DedupeUVPhysical(copy, minEdgeMm > 0.0 ? minEdgeMm : 1e-6);
                if (copy.Count < 3) return false;
                if (minEdgeMm > 0.0 && PhysicalAreaMm2(copy) < 0.5) return false;
                result = copy;
                return true;
            }

            var cur = new List<UV>(poly);
            int n = poly.Count;

            // Fast exact path: consecutive offset-line intersections preserve 1:1 vertex order with poly.
            bool fastOk = true;
            var p0Arr = new UV[n];
            var dirArr = new UV[n];
            for (int i = 0; i < n; i++)
            {
                UV a = poly[i], b = poly[(i + 1) % n];
                double rLocal = RadiusAtV(0.5 * (a.V + b.V));
                double dxp = (b.U - a.U) * rLocal;
                double dyp = (b.V - a.V) * _hd;
                double len = System.Math.Sqrt(dxp * dxp + dyp * dyp);
                if (len < 1e-12) { fastOk = false; break; }
                double nx = -dyp / len, ny = dxp / len;
                p0Arr[i] = new UV(a.U + _halfRib * nx / rLocal, a.V + _halfRib * ny / _hd);
                dirArr[i] = new UV(b.U - a.U, b.V - a.V);
            }
            if (fastOk)
            {
                var fastRes = new List<UV>(n);
                for (int i = 0; i < n; i++)
                {
                    int k = (i + n - 1) % n;
                    double den = dirArr[k].U * dirArr[i].V - dirArr[k].V * dirArr[i].U;
                    double qx = p0Arr[i].U - p0Arr[k].U, qy = p0Arr[i].V - p0Arr[k].V;
                    if (System.Math.Abs(den) < 1e-14)
                        fastRes.Add(p0Arr[i]);
                    else
                    {
                        double s = (qx * dirArr[i].V - qy * dirArr[i].U) / den;
                        fastRes.Add(new UV(p0Arr[k].U + s * dirArr[k].U, p0Arr[k].V + s * dirArr[k].V));
                    }
                }
                for (int i = 0; i < n; i++)
                {
                    UV a = fastRes[i], b = fastRes[(i + 1) % n];
                    if ((b.U - a.U) * dirArr[i].U + (b.V - a.V) * dirArr[i].V <= 0) { fastOk = false; break; }
                }
                if (fastOk && (minEdgeMm <= 0.0 || (!HasShortEdge(fastRes, minEdgeMm) && PhysicalAreaMm2(fastRes) >= 0.5)))
                {
                    result = fastRes;
                    return true;
                }
            }

            // Fallback for clipped boundary polygons with stub edges: iterative Sutherland-Hodgman half-plane clip.
            for (int i = 0; i < n; i++)
            {
                UV a = poly[i], b = poly[(i + 1) % n];
                double rLocal = RadiusAtV(0.5 * (a.V + b.V));
                double dxp = (b.U - a.U) * rLocal;     // physical arc component
                double dyp = (b.V - a.V) * _hd;        // physical slant component
                double len = System.Math.Sqrt(dxp * dxp + dyp * dyp);
                if (len < 1e-9) continue;

                double nx = -dyp / len, ny = dxp / len;  // inward unit normal for CCW polygon
                double p0u = a.U + _halfRib * nx / rLocal;
                double p0v = a.V + _halfRib * ny / _hd;

                // Keep half-plane: nx * rLocal * (u - p0u) + ny * _hd * (v - p0v) >= 0
                cur = ClipUVHalfPlane(cur, nx * rLocal, ny * _hd, -(nx * rLocal * p0u + ny * _hd * p0v));
                if (cur.Count < 3) return false;
            }

            cur = DedupeUVPhysical(cur, minEdgeMm > 0.0 ? minEdgeMm : 1e-5);
            if (cur.Count < 3) return false;

            double area = PhysicalAreaMm2(cur);
            if (area <= 1e-6) return false;
            if (minEdgeMm > 0.0)
            {
                if (area < 0.5) return false;
                if (HasShortEdge(cur, minEdgeMm)) return false;
            }

            result = cur;
            return true;
        }

        private static List<UV> ClipUVHalfPlane(List<UV> poly, double a, double b, double c)
        {
            var output = new List<UV>(poly.Count + 1);
            int n = poly.Count;
            if (n == 0) return output;

            UV prev = poly[n - 1];
            double dp = a * prev.U + b * prev.V + c;
            for (int i = 0; i < n; i++)
            {
                UV cur = poly[i];
                double dc = a * cur.U + b * cur.V + c;
                bool pIn = dp >= 0.0, cIn = dc >= 0.0;
                if (cIn)
                {
                    if (!pIn)
                    {
                        double t = dp / (dp - dc);
                        output.Add(new UV(prev.U + t * (cur.U - prev.U), prev.V + t * (cur.V - prev.V)));
                    }
                    output.Add(cur);
                }
                else if (pIn)
                {
                    double t = dp / (dp - dc);
                    output.Add(new UV(prev.U + t * (cur.U - prev.U), prev.V + t * (cur.V - prev.V)));
                }
                prev = cur;
                dp = dc;
            }
            return output;
        }

        private List<UV> DedupeUVPhysical(List<UV> poly, double minEdgeMm)
        {
            var res = new List<UV>(poly.Count);
            for (int i = 0; i < poly.Count; i++)
            {
                UV cur = poly[i];
                if (res.Count > 0)
                {
                    UV last = res[res.Count - 1];
                    double rLocal = RadiusAtV(0.5 * (cur.V + last.V));
                    double dx = (cur.U - last.U) * rLocal;
                    double dy = (cur.V - last.V) * _hd;
                    if (System.Math.Sqrt(dx * dx + dy * dy) < minEdgeMm) continue;
                }
                res.Add(cur);
            }
            while (res.Count > 1)
            {
                UV first = res[0], last = res[res.Count - 1];
                double rLocal = RadiusAtV(0.5 * (first.V + last.V));
                double dx = (first.U - last.U) * rLocal;
                double dy = (first.V - last.V) * _hd;
                if (System.Math.Sqrt(dx * dx + dy * dy) < minEdgeMm) res.RemoveAt(res.Count - 1);
                else break;
            }
            return res;
        }

        private double PhysicalAreaMm2(List<UV> poly)
        {
            double area2 = 0.0;
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                UV a = poly[i], b = poly[(i + 1) % n];
                double rA = RadiusAtV(a.V), rB = RadiusAtV(b.V);
                area2 += (a.U * rA) * (b.V * _hd) - (b.U * rB) * (a.V * _hd);
            }
            return 0.5 * area2;
        }

        private bool HasShortEdge(List<UV> poly, double minEdgeMm)
        {
            int n = poly.Count;
            for (int i = 0; i < n; i++)
            {
                UV a = poly[i], b = poly[(i + 1) % n];
                double rLocal = RadiusAtV(0.5 * (a.V + b.V));
                double dxp = (b.U - a.U) * rLocal;
                double dyp = (b.V - a.V) * _hd;
                if (System.Math.Sqrt(dxp * dxp + dyp * dyp) < minEdgeMm) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ verification output

        /// <summary>
        /// Prints cell count, the first cell's 3D vertices and normals, and checks every loop for NaN/Inf,
        /// zero-length edges (including the closing edge) and a duplicated closing point.
        /// Returns true if all checks pass.
        /// </summary>
        public bool PrintVerification(TextWriter w)
        {
            const double zeroTol = 1e-9;
            List<CellLoop3D> cells = GenerateCellLoops3D();
            bool ok = true;

            w.WriteLine("Pattern={0}  side={1} mm  angle={2} deg  cols={3}  rows={4}  rib={5} mm  R1={6} R2={7} H={8}",
                _p.PatternType, _p.PolygonSideMm, _p.PatternAngleDeg, _cols, _rows, _p.RibThicknessMm,
                _cone.BaseRadius, _cone.TopRadius, _cone.Height);
            w.WriteLine("  Cell count: {0}", cells.Count);

            if (cells.Count > 0)
            {
                CellLoop3D f = cells[0];
                w.WriteLine("  First cell (row {0}, col {1}), {2} vertices:", f.Row, f.Column, f.Vertices.Count);
                for (int i = 0; i < f.Vertices.Count; i++)
                    w.WriteLine("    V{0}: {1}   N: {2}", i, f.Vertices[i], f.Normals[i]);
            }

            int nanCount = 0, zeroEdges = 0, dupClose = 0, badNormals = 0;
            double minEdge = double.MaxValue;
            foreach (CellLoop3D c in cells)
            {
                int n = c.Vertices.Count;
                if (n < 3) { ok = false; continue; }
                for (int i = 0; i < n; i++)
                {
                    if (!c.Vertices[i].IsFinite || !c.Normals[i].IsFinite) { nanCount++; continue; }
                    if (System.Math.Abs(c.Normals[i].Length - 1.0) > 1e-9) badNormals++;
                    double e = c.Vertices[i].DistanceTo(c.Vertices[(i + 1) % n]);   // (i+1)%n covers closing edge
                    if (e < minEdge) minEdge = e;
                    if (e < zeroTol) zeroEdges++;
                }
                if (c.Vertices[0].DistanceTo(c.Vertices[n - 1]) < zeroTol) dupClose++;
            }

            w.WriteLine("  NaN/Inf values: {0}", nanCount);
            w.WriteLine("  Zero-length edges: {0}  (min edge = {1:F6} mm)", zeroEdges, minEdge);
            w.WriteLine("  Duplicate closing points: {0}", dupClose);
            w.WriteLine("  Non-unit normals: {0}", badNormals);

            if (nanCount > 0 || zeroEdges > 0 || dupClose > 0 || badNormals > 0) ok = false;
            w.WriteLine("  RESULT: {0}", ok ? "PASS" : "FAIL");
            return ok;
        }
    }
}
