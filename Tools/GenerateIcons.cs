using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace GridSurfaceGen.Tools
{
    internal enum IconState
    {
        Regular,
        Suppressed,
        Highlighted
    }

    internal static class GenerateIcons
    {
        private static int Main(string[] args)
        {
            string projectRoot = args.Length > 0
                ? args[0]
                : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\.."));

            string srcIconsDir = Path.Combine(projectRoot, "Resources", "Icons");
            string binIconsDir = Path.Combine(projectRoot, "bin", "x64", "Debug", "Resources", "Icons");
            Directory.CreateDirectory(srcIconsDir);
            Directory.CreateDirectory(binIconsDir);

            string[] outDirs = { srcIconsDir, binIconsDir };

            // 1. CommandManager high-DPI transparent PNGs (20, 32, 40, 64, 96, 128)
            int[] cmdSizes = { 20, 32, 40, 64, 96, 128 };
            foreach (int sz in cmdSizes)
            {
                using (Bitmap bmp = RenderIcon(sz, IconState.Regular, false))
                {
                    SaveToAll(bmp, outDirs, "GridSurface_" + sz + ".png", ImageFormat.Png);
                }
            }

            // 2. FeatureManager transparent PNG variants (16, 20, 32)
            int[] featPngSizes = { 16, 20, 32 };
            foreach (int sz in featPngSizes)
            {
                using (Bitmap bmp = RenderIcon(sz, IconState.Regular, false))
                {
                    SaveToAll(bmp, outDirs, "FeatureIcon_" + sz + ".png", ImageFormat.Png);
                }
            }

            // 3. FeatureManager 24-bit BMPs (SolidWorks 9-element high-DPI InsertMacroFeature3 contract)
            int[] featBmpSizes = { 20, 32, 40 };
            IconState[] states = { IconState.Regular, IconState.Suppressed, IconState.Highlighted };
            string[] suffixes = { "reg", "sup", "hi" };
            foreach (int sz in featBmpSizes)
            {
                for (int si = 0; si < states.Length; si++)
                {
                    using (Bitmap bmp = RenderIcon(sz, states[si], true))
                    {
                        SaveToAll(bmp, outDirs, string.Format("FeatureIcon_{0}_{1}.bmp", sz, suffixes[si]), ImageFormat.Bmp);
                    }
                }
            }

            Console.WriteLine("Generated 18 icon assets into:");
            Console.WriteLine("  " + srcIconsDir);
            Console.WriteLine("  " + binIconsDir);

            // 4. Optional custom Tools -> Add-Ins icon converted from Resources\Icons\addin_source.png
            GenerateAddInIcon(srcIconsDir, outDirs);
            return 0;
        }

        private static void GenerateAddInIcon(string srcIconsDir, string[] outDirs)
        {
            string sourcePath = Path.Combine(srcIconsDir, "addin_source.png");
            if (!File.Exists(sourcePath))
            {
                Console.WriteLine("Skipped Add-Ins icon: not found at " + sourcePath);
                return;
            }

            using (Image src = Image.FromFile(sourcePath))
            using (Bitmap b16 = ResamplePreserveAlpha(src, 16))
            using (Bitmap b32 = ResamplePreserveAlpha(src, 32))
            {
                byte[] icoBytes = BuildPngMultiIcon(new Bitmap[] { b16, b32 });
                foreach (string d in outDirs)
                    File.WriteAllBytes(Path.Combine(d, "GridSurfaceGen_AddIn.ico"), icoBytes);

                using (Bitmap bmp16 = CompositeOnWhite(b16))
                {
                    SaveToAll(bmp16, outDirs, "GridSurfaceGen_AddIn.bmp", ImageFormat.Bmp);
                }
            }

            Console.WriteLine("Generated GridSurfaceGen_AddIn.ico (16x16, 32x32) and GridSurfaceGen_AddIn.bmp (16x16) from addin_source.png");
        }

        private static Bitmap ResamplePreserveAlpha(Image src, int size)
        {
            // Fit inside square canvas preserving aspect ratio and centering with transparency.
            double scale = Math.Min((double)size / src.Width, (double)size / src.Height);
            int drawW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int drawH = Math.Max(1, (int)Math.Round(src.Height * scale));
            int offX = (size - drawW) / 2;
            int offY = (size - drawH) / 2;

            var dst = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(dst))
            {
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                using (ImageAttributes attrs = new ImageAttributes())
                {
                    attrs.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(src, new Rectangle(offX, offY, drawW, drawH),
                        0, 0, src.Width, src.Height, GraphicsUnit.Pixel, attrs);
                }
            }
            return dst;
        }

        private static Bitmap CompositeOnWhite(Bitmap argb)
        {
            var bmp = new Bitmap(argb.Width, argb.Height, PixelFormat.Format24bppRgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.DrawImageUnscaled(argb, 0, 0);
            }
            return bmp;
        }

        private static byte[] BuildPngMultiIcon(Bitmap[] frames)
        {
            int count = frames.Length;
            byte[][] pngs = new byte[count][];
            for (int i = 0; i < count; i++)
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    frames[i].Save(ms, ImageFormat.Png);
                    pngs[i] = ms.ToArray();
                }
            }

            using (MemoryStream ico = new MemoryStream())
            using (BinaryWriter bw = new BinaryWriter(ico))
            {
                // ICONDIR header (6 bytes)
                bw.Write((ushort)0);           // reserved
                bw.Write((ushort)1);           // type = 1 (icon)
                bw.Write((ushort)count);       // image count

                int offset = 6 + 16 * count;
                for (int i = 0; i < count; i++)
                {
                    int w = frames[i].Width;
                    int h = frames[i].Height;
                    bw.Write((byte)(w >= 256 ? 0 : w));
                    bw.Write((byte)(h >= 256 ? 0 : h));
                    bw.Write((byte)0);                 // color palette count
                    bw.Write((byte)0);                 // reserved
                    bw.Write((ushort)1);               // color planes
                    bw.Write((ushort)32);              // bits per pixel
                    bw.Write((uint)pngs[i].Length);    // image byte size
                    bw.Write((uint)offset);            // file offset
                    offset += pngs[i].Length;
                }

                for (int i = 0; i < count; i++)
                    bw.Write(pngs[i]);

                return ico.ToArray();
            }
        }

        private static void SaveToAll(Bitmap bmp, string[] dirs, string fileName, ImageFormat fmt)
        {
            foreach (string d in dirs)
            {
                string path = Path.Combine(d, fileName);
                bmp.Save(path, fmt);
            }
        }

        private static Bitmap RenderIcon(int targetSize, IconState state, bool bmpChromaWhite)
        {
            // Render at 4x supersampling for crisp anti-aliased edges and clean downsampling.
            int ss = targetSize <= 20 ? 8 : 4;
            int hi = targetSize * ss;

            using (Bitmap canvas = new Bitmap(hi, hi, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(canvas))
                {
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.Clear(Color.Transparent);

                    DrawConicalGrid(g, hi, targetSize, state);
                }

                Bitmap final = new Bitmap(targetSize, targetSize, bmpChromaWhite ? PixelFormat.Format24bppRgb : PixelFormat.Format32bppArgb);
                if (!bmpChromaWhite)
                {
                    using (Graphics g = Graphics.FromImage(final))
                    {
                        g.SmoothingMode = SmoothingMode.HighQuality;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.CompositingQuality = CompositingQuality.HighQuality;
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.Clear(Color.Transparent);
                        g.DrawImage(canvas, new Rectangle(0, 0, targetSize, targetSize),
                            new Rectangle(0, 0, hi, hi), GraphicsUnit.Pixel);
                    }
                }
                else
                {
                    // Downsample into ARGB first, then alpha-threshold onto pure white (255,255,255)
                    // so SolidWorks chroma-keying leaves zero pale halo on dark FeatureManager trees.
                    using (Bitmap argb = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(argb))
                        {
                            g.SmoothingMode = SmoothingMode.HighQuality;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.CompositingQuality = CompositingQuality.HighQuality;
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.Clear(Color.Transparent);
                            g.DrawImage(canvas, new Rectangle(0, 0, targetSize, targetSize),
                                new Rectangle(0, 0, hi, hi), GraphicsUnit.Pixel);
                        }

                        for (int y = 0; y < targetSize; y++)
                        {
                            for (int x = 0; x < targetSize; x++)
                            {
                                Color c = argb.GetPixel(x, y);
                                if (c.A < 110)
                                    final.SetPixel(x, y, Color.White);
                                else
                                    final.SetPixel(x, y, Color.FromArgb(255, c.R, c.G, c.B));
                            }
                        }
                    }
                }
                return final;
            }
        }

        private static void DrawConicalGrid(Graphics g, float s, int targetSize, IconState state)
        {
            // Palette inspired by SWPlugIns: crisp metallic blue + silver/grey + high-contrast outline
            Color bodyLight, bodyMid, bodyDark, bodyShadow, bodyRim, outlineColor, pocketFill, ribColor;
            Color rimLight, rimDark, boreDark, boreLight;

            if (state == IconState.Suppressed)
            {
                bodyLight = Color.FromArgb(255, 200, 208, 218);
                bodyMid = Color.FromArgb(255, 152, 162, 174);
                bodyDark = Color.FromArgb(255, 110, 120, 132);
                bodyShadow = Color.FromArgb(255, 76, 84, 94);
                bodyRim = Color.FromArgb(255, 132, 142, 154);
                outlineColor = Color.FromArgb(255, 58, 66, 76);
                pocketFill = Color.FromArgb(100, 52, 60, 70);
                ribColor = Color.FromArgb(235, 232, 238, 244);
                rimLight = Color.FromArgb(255, 224, 230, 236);
                rimDark = Color.FromArgb(255, 136, 146, 158);
                boreDark = Color.FromArgb(255, 58, 65, 74);
                boreLight = Color.FromArgb(255, 96, 106, 118);
            }
            else if (state == IconState.Highlighted)
            {
                bodyLight = Color.FromArgb(255, 130, 216, 255);
                bodyMid = Color.FromArgb(255, 52, 172, 248);
                bodyDark = Color.FromArgb(255, 24, 118, 214);
                bodyShadow = Color.FromArgb(255, 16, 76, 152);
                bodyRim = Color.FromArgb(255, 66, 176, 245);
                outlineColor = Color.FromArgb(255, 10, 52, 108);
                pocketFill = Color.FromArgb(95, 12, 52, 110);
                ribColor = Color.FromArgb(235, 224, 236, 248);
                rimLight = Color.FromArgb(255, 240, 248, 255);
                rimDark = Color.FromArgb(255, 150, 176, 204);
                boreDark = Color.FromArgb(255, 18, 52, 92);
                boreLight = Color.FromArgb(255, 48, 102, 158);
            }
            else
            {
                bodyLight = Color.FromArgb(255, 104, 186, 246);
                bodyMid = Color.FromArgb(255, 42, 126, 212);
                bodyDark = Color.FromArgb(255, 24, 84, 162);
                bodyShadow = Color.FromArgb(255, 14, 52, 108);
                bodyRim = Color.FromArgb(255, 58, 128, 202);
                outlineColor = Color.FromArgb(255, 12, 38, 74);
                pocketFill = Color.FromArgb(105, 8, 34, 72);
                ribColor = Color.FromArgb(238, 218, 232, 246);
                rimLight = Color.FromArgb(255, 232, 240, 248);
                rimDark = Color.FromArgb(255, 134, 150, 168);
                boreDark = Color.FromArgb(255, 20, 44, 74);
                boreLight = Color.FromArgb(255, 48, 82, 122);
            }

            // Frustum geometry (normalized to [0, s])
            float cx = s * 0.50f;
            float rTop = s * 0.285f;
            float rBot = s * 0.375f;
            float yTop = s * 0.205f;
            float yBot = s * 0.805f;
            float squash = 0.27f;
            float ryTop = rTop * squash;
            float ryBot = rBot * squash;

            // Outer front shell path (from left-top arc around bottom to right-top arc)
            using (GraphicsPath shellPath = new GraphicsPath())
            {
                shellPath.AddArc(cx - rTop, yTop - ryTop, rTop * 2f, ryTop * 2f, 180f, -180f);
                shellPath.AddLine(cx + rTop, yTop, cx + rBot, yBot);
                shellPath.AddArc(cx - rBot, yBot - ryBot, rBot * 2f, ryBot * 2f, 0f, 180f);
                shellPath.CloseFigure();

                // Metallic horizontal cylinder shading
                RectangleF bodyRect = new RectangleF(cx - rBot, yTop - ryTop, rBot * 2f, (yBot + ryBot) - (yTop - ryTop));
                using (LinearGradientBrush bodyBrush = new LinearGradientBrush(bodyRect, bodyDark, bodyShadow, LinearGradientMode.Horizontal))
                {
                    ColorBlend blend = new ColorBlend();
                    blend.Colors = new Color[] { bodyDark, bodyLight, bodyMid, bodyDark, bodyShadow, bodyRim };
                    blend.Positions = new float[] { 0.0f, 0.26f, 0.48f, 0.72f, 0.90f, 1.0f };
                    bodyBrush.InterpolationColors = blend;
                    g.FillPath(bodyBrush, shellPath);
                }

                // Subtle bottom bevel glow for 3D grounding
                using (LinearGradientBrush vertShade = new LinearGradientBrush(bodyRect, Color.FromArgb(40, 255, 255, 255), Color.FromArgb(60, 0, 10, 30), LinearGradientMode.Vertical))
                {
                    g.FillPath(vertShade, shellPath);
                }

                // Clip and draw perspective-projected hexagonal grid pockets & silver ribs on the frustum
                Region oldClip = g.Clip;
                g.SetClip(shellPath, CombineMode.Intersect);
                DrawWrappedHexGrid(g, s, targetSize, cx, rTop, rBot, yTop, yBot, squash, pocketFill, ribColor);
                g.Clip = oldClip;

                // Crisp outer contour outline (reads cleanly on both dark and light themes)
                float outlineW = Math.Max(1.0f, s * (targetSize <= 20 ? 0.036f : 0.022f));
                using (Pen borderPen = new Pen(outlineColor, outlineW))
                {
                    borderPen.LineJoin = LineJoin.Round;
                    g.DrawPath(borderPen, shellPath);
                }
            }

            // Top silver-grey annulus rim (shows hollow shell thickness clearly)
            using (GraphicsPath rimPath = new GraphicsPath())
            {
                rimPath.AddEllipse(cx - rTop, yTop - ryTop, rTop * 2f, ryTop * 2f);
                RectangleF rimRect = new RectangleF(cx - rTop, yTop - ryTop, rTop * 2f, ryTop * 2f);
                using (LinearGradientBrush rimBrush = new LinearGradientBrush(rimRect, rimLight, rimDark, 25f))
                {
                    g.FillPath(rimBrush, rimPath);
                }

                // Subtle silver inner rim highlight before dark outline
                float hiW = Math.Max(0.7f, s * 0.012f);
                using (Pen hiPen = new Pen(Color.FromArgb(145, 240, 246, 252), hiW))
                {
                    hiPen.StartCap = LineCap.Round;
                    hiPen.EndCap = LineCap.Round;
                    g.DrawArc(hiPen, cx - rTop + hiW * 0.6f, yTop - ryTop + hiW * 0.6f,
                        rTop * 2f - hiW * 1.2f, ryTop * 2f - hiW * 1.2f, 175f, -155f);
                }

                // Inner dark bore
                float innerScale = 0.66f;
                float rIn = rTop * innerScale;
                float ryIn = ryTop * innerScale;
                RectangleF boreRect = new RectangleF(cx - rIn, yTop - ryIn, rIn * 2f, ryIn * 2f);
                using (LinearGradientBrush boreBrush = new LinearGradientBrush(boreRect, boreDark, boreLight, LinearGradientMode.Vertical))
                {
                    g.FillEllipse(boreBrush, boreRect);
                }

                float rimOutlineW = Math.Max(0.9f, s * (targetSize <= 20 ? 0.032f : 0.020f));
                using (Pen rimPen = new Pen(outlineColor, rimOutlineW))
                {
                    g.DrawEllipse(rimPen, rimRect);
                }
                using (Pen innerPen = new Pen(Color.FromArgb(180, outlineColor), rimOutlineW * 0.7f))
                {
                    g.DrawEllipse(innerPen, boreRect);
                }
            }
        }

        private static void DrawWrappedHexGrid(Graphics g, float s, int targetSize,
                                               float cx, float rTop, float rBot,
                                               float yTop, float yBot, float squash,
                                               Color pocketFill, Color ribColor)
        {
            // Keep cell count readable at small sizes so icons never turn muddy.
            int cols, rows;
            float ribWidth;
            if (targetSize <= 20)
            {
                cols = 5;
                rows = 3;
                ribWidth = s * 0.022f;
            }
            else if (targetSize <= 40)
            {
                cols = 6;
                rows = 3;
                ribWidth = s * 0.018f;
            }
            else
            {
                cols = 7;
                rows = 4;
                ribWidth = s * 0.015f;
            }

            // Wrap angles across slightly past [-pi/2, +pi/2] so side hexes wrap naturally around the limb
            double uMin = -Math.PI * 0.56;
            double uMax = Math.PI * 0.56;
            double du = (uMax - uMin) / cols;

            // Leave clean silver/blue margin bands at top and bottom of the frustum
            double vMin = 0.14;
            double vMax = 0.88;
            double vSpan = vMax - vMin;

            // Pointy-top hex pitch across vSpan
            double pitchV = vSpan / (rows - 0.25);
            double hexH = pitchV / 0.75;
            double inset = targetSize <= 40 ? 0.86 : 0.83;
            double hw = du * 0.5 * inset;     // inset for visible rib thickness
            double hh = hexH * inset;

            using (SolidBrush pBrush = new SolidBrush(pocketFill))
            using (Pen ribPen = new Pen(ribColor, ribWidth))
            using (Pen shadowPen = new Pen(Color.FromArgb(110, 8, 26, 56), ribWidth * 0.65f))
            {
                ribPen.LineJoin = LineJoin.Round;
                shadowPen.LineJoin = LineJoin.Round;

                for (int r = -1; r <= rows; r++)
                {
                    double cv = vMin + (r + 0.5) * pitchV;
                    double offset = (Math.Abs(r) % 2 == 1) ? 0.5 * du : 0.0;

                    for (int c = -1; c <= cols + 1; c++)
                    {
                        double cu = uMin + (c + 0.5) * du + offset;
                        if (cu + hw < -Math.PI * 0.52 || cu - hw > Math.PI * 0.52)
                            continue;

                        // 6 vertices in (u, v) space (pointy-top hexagon)
                        double[] us = { cu, cu + hw, cu + hw, cu, cu - hw, cu - hw };
                        double[] vs = { cv - 0.5 * hh, cv - 0.25 * hh, cv + 0.25 * hh, cv + 0.5 * hh, cv + 0.25 * hh, cv - 0.25 * hh };

                        PointF[] pts = new PointF[6];
                        for (int i = 0; i < 6; i++)
                        {
                            double u = Math.Max(-Math.PI * 0.5, Math.Min(Math.PI * 0.5, us[i]));
                            double v = vs[i];
                            float rad = (float)(rTop + (rBot - rTop) * v);
                            float yc = (float)(yTop + (yBot - yTop) * v);
                            float px = cx + rad * (float)Math.Sin(u);
                            float py = yc + rad * squash * (float)Math.Cos(u);
                            pts[i] = new PointF(px, py);
                        }

                        // Dark recessed pocket interior
                        g.FillPolygon(pBrush, pts);

                        // Subtle dark inner depth line for machined pocket feel on larger icons
                        if (targetSize >= 40)
                        {
                            PointF[] ptsSh = new PointF[6];
                            float off = s * 0.008f;
                            for (int i = 0; i < 6; i++)
                                ptsSh[i] = new PointF(pts[i].X + off, pts[i].Y + off);
                            g.DrawPolygon(shadowPen, ptsSh);
                        }

                        // Crisp silver-white hexagonal rib outline
                        g.DrawPolygon(ribPen, pts);
                    }
                }
            }
        }
    }
}
