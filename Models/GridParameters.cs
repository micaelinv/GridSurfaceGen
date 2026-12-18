using System.Collections.Generic;

namespace GridSurfaceGen.Models
{
    public enum PatternType
    {
        Hexagrid = 0,
        Isogrid = 1,
        Orthogrid = 2
    }

    public enum GridDirection
    {
        CutPocket = 0,
        AddRib = 1,
        SketchOnly = 2
    }

    public enum PreviewMode
    {
        FastLive = 0,
        SketchOnly = 1,
        Off = 2
    }

    /// <summary>Plain data holder for PropertyManager page inputs. All lengths in millimetres.</summary>
    public class GridParameters
    {
        public GridParameters()
        {
            PatternType = PatternType.Hexagrid;
            Direction = GridDirection.CutPocket;
            PreviewMode = PreviewMode.FastLive;
            EvenSpacingAround = true;
            StaggerOddRows = true;
            PolygonSideMm = 40.0;
            OrthoSquare = true;
            OrthoHeightMm = 40.0;
            PatternAngleDeg = 0.0;
            CircumferentialCount = 12;
            AxialRows = 6;
            RibThicknessMm = 2.0;
            PocketDepthMm = 3.0;
            TopMarginMm = 10.0;
            BottomMarginMm = 10.0;
            SelectedFaces = new List<object>();
        }

        public PatternType PatternType { get; set; }
        public GridDirection Direction { get; set; }
        public PreviewMode PreviewMode { get; set; }

        public bool EvenSpacingAround { get; set; }
        public bool StaggerOddRows { get; set; }

        /// <summary>Primary sizing control: polygon side length (or Orthogrid width) in mm (0 or less falls back to legacy N x rows).</summary>
        public double PolygonSideMm { get; set; }
        /// <summary>When true, Orthogrid cells are squares (height = PolygonSideMm).</summary>
        public bool OrthoSquare { get; set; }
        /// <summary>Orthogrid axial cell height in mm when OrthoSquare is false.</summary>
        public double OrthoHeightMm { get; set; }
        /// <summary>Pattern rotation angle in degrees (-180 to 180) in developed physical space.</summary>
        public double PatternAngleDeg { get; set; }

        /// <summary>Legacy circumferential cell count (N), used when PolygonSideMm &lt;= 0.</summary>
        public int CircumferentialCount { get; set; }
        /// <summary>Legacy axial row count, used when PolygonSideMm &lt;= 0.</summary>
        public int AxialRows { get; set; }

        public double RibThicknessMm { get; set; }
        /// <summary>Pocket depth / rib height.</summary>
        public double PocketDepthMm { get; set; }
        public double TopMarginMm { get; set; }
        public double BottomMarginMm { get; set; }

        /// <summary>When true, only draw the cell loops as a 3D sketch (no solid booleans).</summary>
        public bool PreviewSketchOnly { get; set; }

        public int SelectedFaceCount { get; set; }
        /// <summary>First selected face (SolidWorks IFace2 COM object), or null.</summary>
        public object SelectedFace { get; set; }
        /// <summary>All selected faces (SolidWorks IFace2 COM objects).</summary>
        public List<object> SelectedFaces { get; set; }
    }
}
