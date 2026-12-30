namespace VisionPlatform.Plugins.Deployment.Panel;

using OpenCvSharp;
using VisionPlatform.Contracts.Results;
using VisionPlatform.Algorithms.Blob;

record PanelOptions(int Inset,int HoleMinSize,int HoleMaxSize,int HoleEdgeOffset,int HoleEdgeTolerance,int HoleMidTolerance)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Valid => Inset is >=4 and <=32 && HoleMinSize>=50 && HoleMaxSize<=100 &&
        HoleMinSize<=HoleMaxSize && HoleEdgeOffset is >=45 and <=120 &&
        HoleEdgeTolerance is >=1 and <=40 && HoleMidTolerance is >=1 and <=60;
}

sealed class PanelRegion(Box bounds,Point[] outline,PanelOptions options, bool repaired)
{
    public Box Bounds => bounds;
    public Box? Camera { get; private set; }
    // The hole and margin parameters were measured on a roughly 2380 x 1088 panel.
    // Use the measured panel size, so adding padding to the frame has no effect.
    readonly double scaleX = bounds.Width / 2380.0;
    readonly double scaleY = bounds.Height / 1088.0;
    public bool NeedsReview => repaired || Math.Min(scaleX,scaleY) < .92;
    public int MinimumArea => Math.Max(12, (int)Math.Round(2000 * scaleX * scaleY));

    public bool IsPanelSolid(BlobResult blob)
    {
        double w = blob.Bounds.Width / scaleX;
        double h = blob.Bounds.Height / scaleY;
        return w >= 48 && h >= 48 && w / h is >= .45 and <= 2.2 &&
            blob.Circularity is >= .11 && blob.Area >= .50 * blob.Bounds.Width * blob.Bounds.Height &&
            OnPanel(blob.CenterX,blob.CenterY);
    }

    // Clip the dark mask to the reconstructed panel. This separates edge spots
    // from the dark fixture, even when both belong to one connected component.
    public Mat InteriorDarkMask(Mat dark)
    {
        var result = new Mat(dark.Size(), MatType.CV_8UC1, Scalar.Black);
        int margin = Math.Max(1, (int)Math.Round(options.Inset * Math.Min(scaleX,scaleY)));
        var rect = new Rect(bounds.X + margin, bounds.Y + margin,
            bounds.Width - 2 * margin, bounds.Height - 2 * margin);
        using var interior = new Mat(result, rect);
        using var source = new Mat(dark, rect);
        Cv2.FillPoly(interior, new[] { outline }, Scalar.White, offset: new Point(-rect.X,-rect.Y));
        Cv2.BitwiseAnd(interior, source, interior);
        return result;
    }

    static Point[] FilledHull(Mat mask, Point[] points)
    {
        using var filled = new Mat(mask.Size(), MatType.CV_8UC1, Scalar.Black);
        Cv2.FillConvexPoly(filled, Cv2.ConvexHull(points), Scalar.White);
        Cv2.FindContours(filled, out Point[][] paths, out _, RetrievalModes.External, ContourApproximationModes.ApproxNone);
        return paths[0];
    }

    // Reduce only the boundary mask. Map its outline back to input coordinates.
    public static PanelRegion? Locate(Mat dark,PanelOptions options)
    {
        int step = Math.Max(1, Math.Min(dark.Cols / 720, dark.Rows / 450));
        using var mask = new Mat();
        Cv2.Resize(dark, mask, new Size(dark.Cols / step, dark.Rows / step), 0, 0, InterpolationFlags.Nearest);
        double xRatio = (double)dark.Cols / mask.Cols;
        double yRatio = (double)dark.Rows / mask.Rows;
        Cv2.BitwiseNot(mask,mask);
        // Fill enclosed defects before opening to preserve the strip beside a large spot.
        Cv2.FindContours(mask,out Point[][] outer,out _,RetrievalModes.External,ContourApproximationModes.ApproxSimple);
        double minArea = mask.Total() * .08;
        foreach (var c in outer)
            if (Cv2.ContourArea(c) >= minArea) Cv2.DrawContours(mask,new[]{c},0,Scalar.White,-1);
        int size = Math.Clamp((mask.Rows / 34) | 1, 3, 15);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect,new Size(size,size));
        Cv2.MorphologyEx(mask,mask,MorphTypes.Open,kernel);
        Cv2.FindContours(mask,out Point[][] contours,out _,RetrievalModes.External,ContourApproximationModes.ApproxNone);
        var panels = contours.Where(p => Cv2.ContourArea(p) >= minArea)
            .OrderByDescending(p => Cv2.ContourArea(p)).ToArray();
        // A very large black spot can divide one display into two bright halves.
        bool split = false;
        if (panels.Length == 2)
        {
            var first = Cv2.BoundingRect(panels[0]);
            var second = Cv2.BoundingRect(panels[1]);
            int tolerance = Math.Max(first.Height,second.Height) / 12;
            if (Math.Abs(first.Top - second.Top) <= tolerance &&
                Math.Abs(first.Bottom - second.Bottom) <= tolerance &&
                (first.Right <= second.Left || second.Right <= first.Left))
            {
                panels = [FilledHull(mask, panels[0].Concat(panels[1]).ToArray())];
                split = true;
            }
        }
        foreach (var component in panels)
        {
            double hullArea = Cv2.ContourArea(Cv2.ConvexHull(component));
            double coverage = Cv2.ContourArea(component) / hullArea;
            if (coverage < .5) continue;
            bool repaired = split || coverage < .99;
            // Keep median edges on the observed component so isolated glare cannot
            // pull the camera reference away from the actual screen edge.
            var path = coverage < .94 ? FilledHull(mask, component) : component;
            var r=Cv2.BoundingRect(path);
            double area = Cv2.ContourArea(path);
            if (area < minArea || area < .84 * r.Width * r.Height) continue;
            // A reflective clamp can join the screen over a short span. Estimate each
            // side separately from the middle 80% of rows / columns.
            var l=Enumerable.Repeat(mask.Cols,r.Height).ToArray();
            var t=Enumerable.Repeat(mask.Rows,r.Width).ToArray();
            int[] right=new int[r.Height],bottom=new int[r.Width];
            foreach(var p in path){
                int i=p.Y-r.Y,j=p.X-r.X;
                l[i]=Math.Min(l[i],p.X); right[i]=Math.Max(right[i],p.X);
                t[j]=Math.Min(t[j],p.Y); bottom[j]=Math.Max(bottom[j],p.Y);
            }
            static int Median(int[] v){
                int trim=v.Length/10;
                Array.Sort(v,trim,v.Length-2*trim);
                return v[v.Length/2];
            }
            int x = (int)Math.Round(Median(l) * xRatio);
            int y = (int)Math.Round(Median(t) * yRatio);
            int w = (int)Math.Round((Median(right) + 1) * xRatio) - x;
            int h = (int)Math.Round((Median(bottom) + 1) * yRatio) - y;
            if (x <= 0 || y <= 0 || x + w >= dark.Cols || y + h >= dark.Rows ||
                (double)w / h is < 1.45 or > 3.2) continue;
            var contour = Cv2.ApproxPolyDP(repaired ? Cv2.ConvexHull(path) : path,1,true)
                .Select(p => new Point((int)Math.Round(p.X*xRatio), (int)Math.Round(p.Y*yRatio))).ToArray();
            return new(new(x,y,w,h),contour,options,repaired);
        }
        return null;
    }

    bool OnPanel(double x,double y){
        int m = Math.Max(1,(int)Math.Round(options.Inset * Math.Min(scaleX,scaleY)));
        return x>=bounds.X+m && x<bounds.X+bounds.Width-m && y>=bounds.Y+m && y<bounds.Y+bounds.Height-m &&
            Cv2.PointPolygonTest(outline,new Point2f((float)x,(float)y),true)>=m;
    }

    public void FindCamera(IEnumerable<BlobResult> solids){
        double best=double.PositiveInfinity;
        foreach(var b in solids){
            var q=b.Bounds;
            double w = q.Width / scaleX;
            double h = q.Height / scaleY;
            double area = b.Area / (scaleX * scaleY);
            if (area is < 2100 or > 5500 || b.Circularity is null or < .45 ||
                Math.Min(w,h) < options.HoleMinSize || Math.Max(w,h) > options.HoleMaxSize ||
                w/h is < .80 or > 1.25 || b.Area < .67*q.Width*q.Height || !OnPanel(b.CenterX,b.CenterY)) continue;
            double edge = Math.Min(b.CenterX - bounds.X, bounds.X + bounds.Width - b.CenterX);
            double dx = Math.Abs(edge / scaleX - options.HoleEdgeOffset);
            double dy = Math.Abs(b.CenterY - bounds.Y - bounds.Height * .5) / scaleY;
            if(dx>options.HoleEdgeTolerance||dy>options.HoleMidTolerance||dx*dx+dy*dy>=best)continue;
            best=dx*dx+dy*dy;
            Camera=new((int)q.X,(int)q.Y,(int)q.Width,(int)q.Height);
        }
    }

    public bool AcceptCenter(double x, double y)
    {
        if (!OnPanel(x,y)) return false;
        if (Camera is not Box c) return true;
        double dx = x - c.X - c.Width * .5;
        double dy = y - c.Y - c.Height * .5;
        double radius = Math.Max(c.Width,c.Height) * .5 + 4 * Math.Min(scaleX,scaleY);
        return dx*dx + dy*dy > radius*radius;
    }

    public bool Accept(BlobResult b){
        // The dark fixture surrounding the display can have its centroid inside it.
        if (b.Bounds.Width >= bounds.Width || b.Bounds.Height >= bounds.Height) return false;
        return AcceptCenter(b.CenterX,b.CenterY);
    }
}
