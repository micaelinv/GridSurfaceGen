using System;
using System.Collections.Generic;
using GridSurfaceGen.Models;

// NOTE: namespace is "Geometry" (not "Math") on purpose: a namespace GridSurfaceGen.Math
// would shadow System.Math for every file inside the GridSurfaceGen.* namespaces.
// This file set has ZERO SolidWorks dependencies. Units: millimetres, radians.
namespace GridSurfaceGen.Geometry
{
    public struct Vector3D
    {
        public readonly double X, Y, Z;
        public Vector3D(double x, double y, double z) { X = x; Y = y; Z = z; }

        public double Length { get { return System.Math.Sqrt(X * X + Y * Y + Z * Z); } }
        public bool IsFinite { get { return IsOk(X) && IsOk(Y) && IsOk(Z); } }
        private static bool IsOk(double d) { return !double.IsNaN(d) && !double.IsInfinity(d); }

        public Vector3D Normalized()
        {
            double l = Length;
            if (l < 1e-300) throw new InvalidOperationException("Cannot normalize a zero-length vector.");
            return new Vector3D(X / l, Y / l, Z / l);
        }

        public static double Dot(Vector3D a, Vector3D b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
        public static Vector3D Cross(Vector3D a, Vector3D b)
        {
            return new Vector3D(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }
        public static Vector3D operator +(Vector3D a, Vector3D b) { return new Vector3D(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static Vector3D operator -(Vector3D a, Vector3D b) { return new Vector3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Vector3D operator *(Vector3D a, double s) { return new Vector3D(a.X * s, a.Y * s, a.Z * s); }
        public static Vector3D operator *(double s, Vector3D a) { return a * s; }

        public override string ToString() { return string.Format("({0:F6}, {1:F6}, {2:F6})", X, Y, Z); }
    }

    public struct Point3D
    {
        public readonly double X, Y, Z;
        public Point3D(double x, double y, double z) { X = x; Y = y; Z = z; }

        public bool IsFinite { get { return new Vector3D(X, Y, Z).IsFinite; } }
        public double DistanceTo(Point3D o)
        {
            return (this - o).Length;
        }

        public static Vector3D operator -(Point3D a, Point3D b) { return new Vector3D(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Point3D operator +(Point3D p, Vector3D v) { return new Point3D(p.X + v.X, p.Y + v.Y, p.Z + v.Z); }

        public override string ToString() { return string.Format("({0:F4}, {1:F4}, {2:F4})", X, Y, Z); }
    }

    /// <summary>Surface parameter pair: U = circumferential angle (rad), V = axial fraction in [0,1].</summary>
    public struct UV
    {
        public readonly double U, V;
        public UV(double u, double v) { U = u; V = v; }
        public override string ToString() { return string.Format("(u={0:F6}, v={1:F6})", U, V); }
    }

    /// <summary>Point + exact outward unit normal on the cone surface.</summary>
    public struct SurfaceSample
    {
        public Point3D Point;
        public Vector3D Normal;
    }

    /// <summary>
    /// Closed cell loop in (u,v) space, counter-clockwise. U is UNWRAPPED (may exceed 2π for cells
    /// that straddle the seam) so the polygon stays a simple polygon; 3D evaluation wraps it to [0,2π).
    /// The loop is implicitly closed: the first vertex is NOT repeated at the end.
    /// </summary>
    public class CellLoop2D
    {
        public PatternType Pattern;
        public int Row;
        public int Column;
        public List<UV> Vertices = new List<UV>();
    }

    /// <summary>Closed cell loop on the surface: vertices plus the outward normal at each vertex.</summary>
    public class CellLoop3D
    {
        public PatternType Pattern;
        public int Row;
        public int Column;
        public List<Point3D> Vertices = new List<Point3D>();
        public List<Vector3D> Normals = new List<Vector3D>();
    }

    /// <summary>Analytical frustum (R1 == R2 gives a cylinder). Axis runs from base (t=0) to top (t=Height).</summary>
    public class ConeDefinition
    {
        public double BaseRadius { get; private set; }
        public double TopRadius { get; private set; }
        public double Height { get; private set; }
        public Point3D AxisOrigin { get; private set; }
        public Vector3D AxisDirection { get; private set; }   // unit
        public double UStart { get; private set; }
        public double UEnd { get; private set; }
        /// <summary>Optional unit radial direction at u = 0 (aligns engine u with a CAD surface).</summary>
        public Vector3D? ReferenceDirection { get; private set; }

        public ConeDefinition(double baseRadius, double topRadius, double height,
                              Point3D axisOrigin, Vector3D axisDirection,
                              double uStart = 0.0, double uEnd = 2.0 * System.Math.PI,
                              Vector3D? referenceDirection = null)
        {
            if (!(baseRadius >= 0) || !(topRadius >= 0) || (baseRadius <= 0 && topRadius <= 0))
                throw new ArgumentException("Radii must be >= 0 and not both zero.");
            if (!(height > 0)) throw new ArgumentException("Height must be > 0.");
            if (!(uEnd > uStart) || uEnd - uStart > 2.0 * System.Math.PI + 1e-6)
                throw new ArgumentException("Invalid angular span [uStart, uEnd].");
            BaseRadius = baseRadius;
            TopRadius = topRadius;
            Height = height;
            AxisOrigin = axisOrigin;
            AxisDirection = axisDirection.Normalized();
            UStart = uStart;
            UEnd = uEnd;
            if (referenceDirection.HasValue)
            {
                Vector3D r = referenceDirection.Value;
                r = r - AxisDirection * Vector3D.Dot(r, AxisDirection);
                ReferenceDirection = r.Normalized();
            }
        }

        public double AngularSpan { get { return UEnd - UStart; } }
        public bool IsFullWrap { get { return System.Math.Abs(AngularSpan - 2.0 * System.Math.PI) < 1e-4; } }
        public bool IsCylinder { get { return System.Math.Abs(BaseRadius - TopRadius) < 1e-12; } }

        /// <summary>Slant length of the full frustum generatrix.</summary>
        public double SlantLength
        {
            get { double dr = BaseRadius - TopRadius; return System.Math.Sqrt(Height * Height + dr * dr); }
        }

        /// <summary>Half-angle α (rad); positive when the radius shrinks toward the top.</summary>
        public double HalfAngle { get { return System.Math.Atan2(BaseRadius - TopRadius, Height); } }

        public double RadiusAt(double t) { return BaseRadius + (TopRadius - BaseRadius) * (t / Height); }
    }
}
