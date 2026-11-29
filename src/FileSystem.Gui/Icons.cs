using System.Drawing;
using System.Drawing.Drawing2D;

namespace FileSystem.Gui
{
    /// <summary>Small icons drawn in code, so the project needs no binary resources.</summary>
    internal static class Icons
    {
        public static Bitmap Folder() => Draw(g =>
        {
            using (SolidBrush back = new SolidBrush(Color.FromArgb(230, 180, 60)))
            using (SolidBrush front = new SolidBrush(Color.FromArgb(250, 210, 90)))
            {
                g.FillRectangle(back, 1, 3, 6, 3);
                g.FillRectangle(back, 1, 4, 14, 10);
                g.FillRectangle(front, 1, 6, 14, 8);
            }
        });

        public static Bitmap File() => Draw(g =>
        {
            Point[] page = { new Point(3, 1), new Point(10, 1), new Point(13, 4), new Point(13, 15), new Point(3, 15) };
            g.FillPolygon(Brushes.White, page);
            g.DrawPolygon(Pens.Gray, page);
            g.DrawLine(Pens.Gray, 10, 1, 10, 4);
            g.DrawLine(Pens.Gray, 10, 4, 13, 4);
            using (Pen line = new Pen(Color.FromArgb(150, 170, 200)))
            {
                g.DrawLine(line, 5, 7, 11, 7);
                g.DrawLine(line, 5, 9, 11, 9);
                g.DrawLine(line, 5, 11, 11, 11);
            }
        });

        public static Bitmap Container() => Draw(g =>
        {
            using (SolidBrush body = new SolidBrush(Color.FromArgb(120, 130, 150)))
            {
                g.FillRectangle(body, 1, 5, 14, 7);
            }
            g.DrawRectangle(Pens.DimGray, 1, 5, 13, 6);
            g.FillEllipse(Brushes.LimeGreen, 11, 8, 2, 2);
        });

        public static Bitmap Up() => Draw(g =>
        {
            using (Pen pen = new Pen(Color.FromArgb(40, 100, 200), 2))
            {
                g.DrawLine(pen, 8, 14, 8, 3);
                g.DrawLine(pen, 8, 3, 3, 8);
                g.DrawLine(pen, 8, 3, 13, 8);
            }
        });

        public static Bitmap CopyIn() => Arrow(Color.FromArgb(40, 150, 60), true);

        public static Bitmap CopyOut() => Arrow(Color.FromArgb(40, 100, 200), false);

        public static Bitmap NewFolder() => Draw(g =>
        {
            g.DrawImage(Folder(), 0, 0);
            using (Pen pen = new Pen(Color.FromArgb(40, 150, 60), 2))
            {
                g.DrawLine(pen, 12, 0, 12, 7);
                g.DrawLine(pen, 8, 4, 15, 4);
            }
        });

        public static Bitmap Delete() => Draw(g =>
        {
            using (Pen pen = new Pen(Color.FromArgb(210, 50, 50), 2))
            {
                g.DrawLine(pen, 3, 3, 13, 13);
                g.DrawLine(pen, 13, 3, 3, 13);
            }
        });

        public static Bitmap Refresh() => Draw(g =>
        {
            using (Pen pen = new Pen(Color.FromArgb(40, 100, 200), 2))
            {
                g.DrawArc(pen, 2, 2, 12, 12, 300, 300);
                g.DrawLine(pen, 13, 2, 13, 6);
                g.DrawLine(pen, 13, 6, 9, 6);
            }
        });

        private static Bitmap Arrow(Color color, bool down)
        {
            return Draw(g =>
            {
                g.DrawRectangle(Pens.Gray, 1, 9, 13, 5);
                using (Pen pen = new Pen(color, 2))
                {
                    if (down)
                    {
                        g.DrawLine(pen, 8, 1, 8, 10);
                        g.DrawLine(pen, 8, 10, 4, 6);
                        g.DrawLine(pen, 8, 10, 12, 6);
                    }
                    else
                    {
                        g.DrawLine(pen, 8, 11, 8, 1);
                        g.DrawLine(pen, 8, 1, 4, 5);
                        g.DrawLine(pen, 8, 1, 12, 5);
                    }
                }
            });
        }

        private static Bitmap Draw(System.Action<Graphics> paint)
        {
            Bitmap bitmap = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                paint(g);
            }
            return bitmap;
        }
    }
}
