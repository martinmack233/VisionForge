namespace VisionPlatform.Plugins.Deployment.Panel;

using OpenCvSharp;

record AnomalyOptions(int BrightDelta, int DarkDelta, int ChromaDelta, int MinArea,
                      int BackgroundWindow, int ScratchLength)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Valid => BrightDelta is >= 3 and <= 100 && DarkDelta is >= 3 and <= 100 &&
        ChromaDelta is >= 3 and <= 100 && MinArea is >= 8 and <= 10000 &&
        BackgroundWindow is >= 5 and <= 31 && BackgroundWindow % 2 == 1 &&
        ScratchLength is >= 12 and <= 500;
}

static class AnomalyDetector
{
    // Existing VF results keep their native-resolution measurements. Look for
    // additional contrast and colour anomalies only within the display.
    public static void Append(Mat value, Mat? bgr, PanelRegion panel, List<Defect> hits,
                              AnomalyOptions options, CancellationToken ct)
    {
        var box = panel.Bounds;
        int step = box.Height >= 680 ? 2 : 1;
        var region = new Rect(box.X, box.Y, box.Width / step * step, box.Height / step * step);
        if (region.Width < 16 || region.Height < 16) return;
        var size = new Size(region.Width / step, region.Height / step);
        using var source = new Mat(bgr ?? value, region);
        using var image = new Mat();
        Cv2.Resize(source, image, size, 0, 0, InterpolationFlags.Area);
        Cv2.GaussianBlur(image, image, new Size(5,5), 1);
        using var features = new Mat();
        if (bgr != null)
        {
            Cv2.CvtColor(image, features, ColorConversionCodes.BGR2Lab);
            using var valueRoi = new Mat(value, region);
            using var luminance = new Mat();
            Cv2.Resize(valueRoi, luminance, size, 0, 0, InterpolationFlags.Area);
            Cv2.GaussianBlur(luminance, luminance, new Size(5,5), 1);
            Cv2.InsertChannel(luminance, features, 0);
        }
        else
        {
            Cv2.CvtColor(image, features, ColorConversionCodes.GRAY2BGR);
        }

        // The median on a sparse grid follows illumination falloff without
        // absorbing ordinary spots. Lab a/b differences detect equal-V colours.
        using var background = new Mat();
        Cv2.Resize(features, background, new Size(76, 36), 0, 0, InterpolationFlags.Nearest);
        // Keep unusually large foreground regions out of the background model.
        foreach (var hit in hits)
        {
            if (hit.Box.Width < box.Width / 6 || hit.Box.Height < box.Height / 4) continue;
            int left = Math.Max(0, (hit.Box.X - box.X) * background.Cols / box.Width - 1);
            int right = Math.Min(background.Cols, (hit.Box.X + hit.Box.Width - box.X) * background.Cols / box.Width + 2);
            int top = Math.Max(0, (hit.Box.Y - box.Y) * background.Rows / box.Height - 1);
            int bottom = Math.Min(background.Rows, (hit.Box.Y + hit.Box.Height - box.Y) * background.Rows / box.Height + 2);
            for (int row = top; row < bottom; row++)
            {
                int nearest = left > background.Cols - right ? left - 1 : right;
                if (nearest >= background.Cols) break;
                var outside = background.At<Vec3b>(row,nearest);
                for (int col = left; col < right; col++) background.Set(row,col,outside);
            }
        }
        Cv2.MedianBlur(background, background, options.BackgroundWindow);
        Cv2.Resize(background, background, size, 0, 0, InterpolationFlags.Linear);
        using var mask = new Mat(size, MatType.CV_8UC1, Scalar.Black);
        using var blue = new Mat(size, MatType.CV_8UC1, Scalar.Black);
        using var bright = new Mat(size, MatType.CV_8UC1, Scalar.Black);
        BuildMasks(features, background, bgr != null, mask, blue, bright, options, ct);

        int margin = Math.Max(3, size.Height / 32);
        Cv2.Rectangle(mask, new Rect(0,0,size.Width,size.Height), Scalar.Black, 2 * margin);
        void Exclude(Box excluded)
        {
            int pad = Math.Max(3, size.Height / 95);
            var topLeft = new Point((excluded.X - box.X) / step - pad, (excluded.Y - box.Y) / step - pad);
            var bottomRight = new Point(topLeft.X + excluded.Width / step + 2 * pad,
                                        topLeft.Y + excluded.Height / step + 2 * pad);
            Cv2.Rectangle(mask, topLeft, bottomRight, Scalar.Black, -1);
        }
        if (panel.Camera != null) Exclude(panel.Camera);
        foreach (var hit in hits) Exclude(hit.Box);
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3,3));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centers = new Mat();
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers, PixelConnectivity.Connectivity8);
        if (count > 10000) throw new InvalidDataException("异常区域过多，请检查背景");
        for (int id = 1; id < count; id++)
        {
            ct.ThrowIfCancellationRequested();
            int area = stats.At<int>(id, (int)ConnectedComponentsTypes.Area);
            if (area * step * step < options.MinArea) continue;
            var rect = new Rect(stats.At<int>(id,0), stats.At<int>(id,1),
                                stats.At<int>(id,2), stats.At<int>(id,3));
            double cx = box.X + centers.At<double>(id,0) * step + (step - 1) * .5;
            double cy = box.Y + centers.At<double>(id,1) * step + (step - 1) * .5;
            if (!panel.AcceptCenter(cx,cy)) continue;
            if (rect.X <= margin + 1 || rect.Y <= margin + 1 ||
                rect.Right >= size.Width - margin - 1 || rect.Bottom >= size.Height - margin - 1) continue;

            using var labelView = new Mat(labels, rect);
            using var component = new Mat();
            Cv2.InRange(labelView, Scalar.All(id), Scalar.All(id), component);
            using var inkView = new Mat(blue, rect);
            using var lightView = new Mat(bright, rect);
            bool isBlue = Cv2.Mean(inkView, component).Val0 > 64;
            if (!PlausibleShape(component, area, step, isBlue, options.ScratchLength)) continue;
            using var observed = new Mat(features,rect);
            using var estimated = new Mat(background,rect);
            if (!HasCoherentContrast(observed,estimated,component,options,bgr != null,step)) continue;
            bool light = Cv2.Mean(lightView, component).Val0 > 127;
            if (hits.Count >= 2000) throw new InvalidDataException("异常区域超过结果上限");
            var bounds = new Box(box.X + step * rect.X, box.Y + step * rect.Y,
                                 step * rect.Width, step * rect.Height);
            hits.Add(new(light ? "bright_spot" : "black_spot", Math.Round(cx,3), Math.Round(cy,3),
                         bounds, area * step * step));
        }
    }

    // A broad gradient can cross the threshold at just a few noisy pixels.
    // Require contrast through the interior, not just in isolated printed strokes.
    static bool HasCoherentContrast(Mat image, Mat background, Mat component,
                                    AnomalyOptions options, bool rgb, int step)
    {
        var avg = Cv2.Mean(image, component);
        var reference = Cv2.Mean(background, component);
        double contrast = avg.Val0 - reference.Val0;
        double chroma = Math.Sqrt(Math.Pow(avg.Val1-reference.Val1,2) + Math.Pow(avg.Val2-reference.Val2,2));
        if (contrast < options.BrightDelta + 2 && contrast > -options.DarkDelta &&
            (!rgb || chroma < options.ChromaDelta)) return false;
        if (Math.Max(image.Width,image.Height) * step > 90) return true;
        Cv2.MeanStdDev(image, out _, out Scalar deviation, component);
        if (deviation.Val0 > Math.Max(7, Math.Abs(contrast)*.35)) return false;
        if (rgb && contrast > -options.DarkDelta && contrast < options.BrightDelta &&
            Math.Max(deviation.Val1,deviation.Val2) > .38 * chroma) return false;
        return true;
    }

    static bool PlausibleShape(Mat component, int area, int step, bool isBlue, int scratchLength)
    {
        Cv2.FindContours(component, out Point[][] contours, out _, RetrievalModes.External,
                         ContourApproximationModes.ApproxSimple);
        if (contours.Length != 1) return false;
        var contour = contours[0];
        var size = Cv2.MinAreaRect(contour).Size;
        double length = Math.Max(size.Width,size.Height) + 1;
        double thickness = Math.Min(size.Width,size.Height) + 1;
        double occupancy = area / (length * thickness);
        // A scratch is long and straight. Reject curved strokes and ink fragments.
        if (length > 4 * thickness)
            return !isBlue && length * step >= scratchLength && occupancy > .70;
        if (occupancy < .61 || thickness * step < 10) return false;
        // Small printed characters typically have a deeply indented outline.
        if (length * step < 90 && Cv2.ContourArea(contour) < .92 * Cv2.ContourArea(Cv2.ConvexHull(contour)))
            return false;
        double perimeter = Cv2.ArcLength(contour,true);
        if (perimeter <= 0 || 4 * Math.PI * area / (perimeter * perimeter) < .47) return false;
        if (isBlue && (thickness * step < 18 || occupancy < .68)) return false;
        return true;
    }

    static void BuildMasks(Mat features, Mat background, bool rgb, Mat mask, Mat blue, Mat bright,
                           AnomalyOptions options, CancellationToken ct)
    {
        var input = features.AsRows<Vec3b>();
        var reference = background.AsRows<Vec3b>();
        var active = mask.AsRows<byte>();
        var ink = blue.AsRows<byte>();
        var light = bright.AsRows<byte>();
        int colourLimit = options.ChromaDelta * options.ChromaDelta;
        for (int y = 0, rows = mask.Rows; y < rows; y++)
        {
            if (y % 32 == 0) ct.ThrowIfCancellationRequested();
            var row = input[y];
            var baseline = reference[y];
            var output = active[y];
            var blueRow = ink[y];
            var lightRow = light[y];
            for (int x = 0; x < row.Length; x++)
            {
                var pixel = row[x];
                var local = baseline[x];
                int dv = pixel.Item0 - local.Item0;
                int da = pixel.Item1 - local.Item1;
                int db = pixel.Item2 - local.Item2;
                bool colour = rgb && da * da + db * db >= colourLimit;
                if (dv < options.BrightDelta && dv > -options.DarkDelta && !colour) continue;
                output[x] = 255;
                if (dv >= options.BrightDelta) lightRow[x] = 255;
                if (rgb && db <= -6 && pixel.Item2 < 124) blueRow[x] = 255;
            }
        }
    }
}
