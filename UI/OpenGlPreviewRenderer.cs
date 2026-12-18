using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SolidWorks.Interop.sldworks;

namespace GridSurfaceGen.UI
{
    /// <summary>
    /// Lightweight immediate-mode OpenGL preview renderer hooked into ModelView.BufferSwapNotify.
    /// Uses an immutable <see cref="PreviewFrame"/> snapshot swapped atomically so the render
    /// callback never observes torn vertex arrays. Zero CreateWireBody / Display3 COM calls.
    /// </summary>
    internal sealed class OpenGlPreviewRenderer
    {
        private const uint GL_LINES = 0x0001;
        private const uint GL_LIGHTING = 0x0B50;
        private const uint GL_TEXTURE_2D = 0x0DE1;
        private const uint GL_LINE_SMOOTH = 0x0B20;
        private const uint GL_DEPTH_TEST = 0x0B71;

        private const uint GL_ALL_ATTRIB_BITS = 0x000FFFFF;

        private static readonly string PreviewLogPath =
            System.Environment.ExpandEnvironmentVariables(@"%USERPROFILE%\Desktop\GridSurfaceGen_preview.log");

        [DllImport("opengl32.dll")]
        private static extern void glPushAttrib(uint mask);

        [DllImport("opengl32.dll")]
        private static extern void glPopAttrib();

        [DllImport("opengl32.dll")]
        private static extern void glPushMatrix();

        [DllImport("opengl32.dll")]
        private static extern void glPopMatrix();

        [DllImport("opengl32.dll")]
        private static extern void glEnable(uint cap);

        [DllImport("opengl32.dll")]
        private static extern void glDisable(uint cap);

        [DllImport("opengl32.dll")]
        private static extern void glLineWidth(float width);

        [DllImport("opengl32.dll")]
        private static extern void glColor3f(float red, float green, float blue);

        [DllImport("opengl32.dll")]
        private static extern void glBegin(uint mode);

        [DllImport("opengl32.dll")]
        private static extern void glEnd();

        [DllImport("opengl32.dll")]
        private static extern void glVertex3d(double x, double y, double z);

        private sealed class PreviewFrame
        {
            public readonly double[] CellVerts;
            public readonly double[] RingVerts;
            public readonly bool IsAddRib;
            public readonly int Generation;

            public PreviewFrame(double[] cellVerts, double[] ringVerts, bool isAddRib, int generation)
            {
                CellVerts = cellVerts;
                RingVerts = ringVerts;
                IsAddRib = isAddRib;
                Generation = generation;
            }
        }

        private ModelView _view;
        private volatile PreviewFrame _frame;
        private int _generation;
        private int _drawCount;
        private long _lastDrawLogTicks;

        public bool IsAttached { get { return _view != null; } }
        public int Generation { get { return Volatile.Read(ref _generation); } }
        public int DrawCount { get { return Volatile.Read(ref _drawCount); } }

        public void Attach(IModelDoc2 doc)
        {
            if (doc == null) return;
            var mv = doc.ActiveView as ModelView;
            if (mv == null) return;
            if (object.ReferenceEquals(_view, mv)) return;

            DetachViewOnly();
            _view = mv;
            _view.BufferSwapNotify += OnBufferSwapNotify;
        }

        public void SetGeometry(double[] cellVertsMeters, double[] ringVertsMeters, bool isAddRib)
        {
            int gen = Interlocked.Increment(ref _generation);
            bool hasCells = cellVertsMeters != null && cellVertsMeters.Length >= 6;
            bool hasRings = ringVertsMeters != null && ringVertsMeters.Length >= 6;
            _frame = (hasCells || hasRings)
                ? new PreviewFrame(cellVertsMeters, ringVertsMeters, isAddRib, gen)
                : null;
        }

        public void Clear()
        {
            Interlocked.Increment(ref _generation);
            _frame = null;
        }

        public void Detach()
        {
            Clear();
            DetachViewOnly();
        }

        private void DetachViewOnly()
        {
            ModelView v = _view;
            _view = null;
            if (v == null) return;
            try
            {
                v.BufferSwapNotify -= OnBufferSwapNotify;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("[GridSurfaceGen.GL] Unhook BufferSwapNotify failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Runs inside SolidWorks' OpenGL render context right before buffer swap.
        /// MUST NOT call any SolidWorks API, touch UI controls, or unsubscribe itself.
        /// </summary>
        private int OnBufferSwapNotify()
        {
            PreviewFrame frame = _frame;
            if (frame == null) return 0;

            double[] cells = frame.CellVerts;
            double[] rings = frame.RingVerts;
            if ((cells == null || cells.Length < 6) && (rings == null || rings.Length < 6))
                return 0;

            int drawNum = Interlocked.Increment(ref _drawCount);

            long nowTicks = Stopwatch.GetTimestamp();
            long prevTicks = Interlocked.Read(ref _lastDrawLogTicks);
            double elapsedSec = prevTicks == 0 ? 999.0 : (double)(nowTicks - prevTicks) / Stopwatch.Frequency;
            if (drawNum == 1 || (drawNum % 10 == 0 && elapsedSec >= 0.5) || elapsedSec >= 1.5)
            {
                Interlocked.Exchange(ref _lastDrawLogTicks, nowTicks);
                try
                {
                    File.AppendAllText(PreviewLogPath,
                        string.Format("{0:HH:mm:ss.fff} GL BufferSwapNotify draw #{1} (gen={2}){3}",
                            DateTime.Now, drawNum, frame.Generation, System.Environment.NewLine));
                }
                catch { }
            }

            glPushAttrib(GL_ALL_ATTRIB_BITS);
            glPushMatrix();
            try
            {
                glDisable(GL_LIGHTING);
                glDisable(GL_TEXTURE_2D);
                glEnable(GL_DEPTH_TEST);
                glEnable(GL_LINE_SMOOTH);

                if (cells != null && cells.Length >= 6)
                {
                    glLineWidth(1.8f);
                    if (frame.IsAddRib)
                        glColor3f(1.0f, 1.0f, 0.0f);   // Yellow for Add Rib
                    else
                        glColor3f(0.0f, 1.0f, 1.0f);   // Cyan for Cut Pocket / Sketch

                    glBegin(GL_LINES);
                    int count = cells.Length - (cells.Length % 6);
                    for (int i = 0; i < count; i += 3)
                        glVertex3d(cells[i], cells[i + 1], cells[i + 2]);
                    glEnd();
                }

                if (rings != null && rings.Length >= 6)
                {
                    glLineWidth(2.2f);
                    if (frame.IsAddRib)
                        glColor3f(0.0f, 0.85f, 1.0f);  // Cyan accent for margin rings
                    else
                        glColor3f(1.0f, 0.75f, 0.0f);  // Gold/orange accent for margin rings

                    glBegin(GL_LINES);
                    int count = rings.Length - (rings.Length % 6);
                    for (int i = 0; i < count; i += 3)
                        glVertex3d(rings[i], rings[i + 1], rings[i + 2]);
                    glEnd();
                }
            }
            catch
            {
                // Keep OpenGL render callback safe.
            }
            finally
            {
                glPopMatrix();
                glPopAttrib();
            }

            return 0;
        }
    }
}
