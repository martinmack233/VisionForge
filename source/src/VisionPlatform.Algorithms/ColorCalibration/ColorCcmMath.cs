namespace VisionPlatform.Algorithms.ColorCalibration;

public readonly record struct ColorRgb(double R, double G, double B)
{
    internal bool IsSrgb => IsComponent(R) && IsComponent(G) && IsComponent(B);
    private static bool IsComponent(double value) => double.IsFinite(value) && value is >= 0 and <= 255;
}

public readonly record struct ColorLab(double L, double A, double B)
{
    internal bool IsValid => double.IsFinite(L) && L is >= 0 and <= 100.001
        && double.IsFinite(A) && Math.Abs(A) <= 200 && double.IsFinite(B) && Math.Abs(B) <= 200;
}

/// <summary>Adapted from ccm_cpp/ColorCheckerCcmCs/Program.cs ColorMath. Reference tables are passed by the caller.</summary>
public static class ColorCcmMath
{
    public static double Clamp(double x, double lo, double hi) => Math.Max(lo, Math.Min(hi, x));

    public static ColorRgb SrgbToLinear(ColorRgb v)
    {
        return new ColorRgb(SrgbChannelToLinear(v.R), SrgbChannelToLinear(v.G), SrgbChannelToLinear(v.B));
    }

    public static ColorRgb LinearToSrgb(ColorRgb v)
    {
        return new ColorRgb(LinearChannelToSrgb(v.R), LinearChannelToSrgb(v.G), LinearChannelToSrgb(v.B));
    }

    public static ColorLab SrgbToLab(ColorRgb v)
    {
        return LinearRgbToLab(SrgbToLinear(v));
    }

    public static ColorRgb LabD65ToXyz(ColorLab lab)
    {
        double fy = (lab.L + 16.0) / 116.0;
        double fx = fy + lab.A / 500.0;
        double fz = fy - lab.B / 200.0;
        double Inv(double f)
        {
            const double eps = 216.0 / 24389.0;
            const double kappa = 24389.0 / 27.0;
            double f3 = f * f * f;
            return f3 > eps ? f3 : (116.0 * f - 16.0) / kappa;
        }
        return new ColorRgb(0.95047 * Inv(fx), 1.00000 * Inv(fy), 1.08883 * Inv(fz));
    }

    public static ColorLab XyzToLabD65(ColorRgb xyz)
    {
        double F(double t)
        {
            const double eps = 216.0 / 24389.0;
            const double kappa = 24389.0 / 27.0;
            return t > eps ? Math.Pow(t, 1.0 / 3.0) : (kappa * t + 16.0) / 116.0;
        }
        double fx = F(xyz.R / 0.95047);
        double fy = F(xyz.G / 1.00000);
        double fz = F(xyz.B / 1.08883);
        return new ColorLab(116.0 * fy - 16.0, 500.0 * (fx - fy), 200.0 * (fy - fz));
    }

    public static double DeltaE94(ColorLab reference, ColorLab sample)
    {
        double dL = sample.L - reference.L;
        double cRef = Math.Sqrt(reference.A * reference.A + reference.B * reference.B);
        double cSample = Math.Sqrt(sample.A * sample.A + sample.B * sample.B);
        double dC = cSample - cRef;
        double da = sample.A - reference.A;
        double db = sample.B - reference.B;
        double dH2 = Math.Max(0.0, da * da + db * db - dC * dC);
        double sC = 1.0 + 0.045 * cRef;
        double sH = 1.0 + 0.015 * cRef;
        return Math.Sqrt(dL * dL + (dC / sC) * (dC / sC) + dH2 / (sH * sH));
    }

    public static double[,] SolveCcm(IReadOnlyList<ColorRgb> captured, IReadOnlyList<ColorLab> reference, bool preserveWhiteBalance, CancellationToken ct)
    {
        if (captured.Count < 9 || captured.Count != reference.Count)
            throw new ArgumentException("CCM 拟合至少需要 9 个有效 RGB/Lab 配对样本。");
        if (captured.Any(value => !value.IsSrgb) || reference.Any(value => !value.IsValid))
            throw new ArgumentException("CCM 拟合样本包含无效 RGB 或 Lab 数值。");
        ct.ThrowIfCancellationRequested();

        double[,] ata = new double[3, 3];
        double[,] atb = new double[3, 3];
        for (int i = 0; i < captured.Count; i++)
        {
            ColorRgb s = SrgbToLinear(captured[i]);
            ColorRgb xyz = LabD65ToXyz(reference[i]);
            double[] a = { s.R, s.G, s.B };
            double[] b = { xyz.R, xyz.G, xyz.B };
            for (int r = 0; r < 3; r++)
            {
                for (int c = 0; c < 3; c++) ata[r, c] += a[r] * a[c];
                for (int c = 0; c < 3; c++) atb[r, c] += a[r] * b[c];
            }
        }

        // Scale the singularity guard to the magnitude of the observations.
        var scale = Math.Max(ata[0, 0], Math.Max(ata[1, 1], ata[2, 2]));
        if (scale <= 0 || Math.Abs(Determinant(ata)) <= Math.Pow(scale, 3) * 1e-9)
            throw new InvalidOperationException("样本颜色变化不足，无法稳定拟合 3×3 CCM。");
        double[,] rgbToXyzRow = SolveLinearSystem(ata, atb);
        rgbToXyzRow = RefineByDeltaE94(captured, reference, rgbToXyzRow, ct);
        double[,] rgbToRgbCol = RgbXyzRowToRgbColumn(rgbToXyzRow);
        return preserveWhiteBalance ? NormalizeRowsToNeutral(rgbToRgbCol) : rgbToRgbCol;
    }

    public static ColorRgb ApplyCcm(double[,] m, ColorRgb capturedSrgb)
    {
        ColorRgb s = SrgbToLinear(capturedSrgb);
        ColorRgb o = new ColorRgb(
            m[0, 0] * s.R + m[0, 1] * s.G + m[0, 2] * s.B,
            m[1, 0] * s.R + m[1, 1] * s.G + m[1, 2] * s.B,
            m[2, 0] * s.R + m[2, 1] * s.G + m[2, 2] * s.B);
        return LinearToSrgb(o);
    }

    internal static double SrgbChannelToLinear(double x)
    {
        x /= 255.0;
        return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
    }

    internal static double LinearChannelToSrgb(double x)
    {
        x = Clamp(x, 0.0, 1.0);
        double y = x <= 0.0031308 ? 12.92 * x : 1.055 * Math.Pow(x, 1.0 / 2.4) - 0.055;
        return y * 255.0;
    }

    private static ColorLab LinearRgbToLab(ColorRgb lin)
    {
        double r = Clamp(lin.R, 0.0, 1.0);
        double g = Clamp(lin.G, 0.0, 1.0);
        double b = Clamp(lin.B, 0.0, 1.0);
        ColorRgb xyz = new ColorRgb(
            0.4124564 * r + 0.3575761 * g + 0.1804375 * b,
            0.2126729 * r + 0.7151522 * g + 0.0721750 * b,
            0.0193339 * r + 0.1191920 * g + 0.9503041 * b);
        return XyzToLabD65(xyz);
    }

    private static double[,] RefineByDeltaE94(IReadOnlyList<ColorRgb> captured, IReadOnlyList<ColorLab> reference, double[,] start, CancellationToken ct)
    {
        double[] p = Pack(start);
        double cost = Cost(captured, reference, Unpack(p));
        double lambda = 1e-3;
        for (int iter = 0; iter < 80; iter++)
        {
            ct.ThrowIfCancellationRequested();
            double[] baseResiduals = Residuals(captured, reference, Unpack(p));
            double[,] j = new double[captured.Count, 9];
            for (int k = 0; k < 9; k++)
            {
                double old = p[k];
                double eps = 1e-5 * Math.Max(1.0, Math.Abs(old));
                p[k] = old + eps;
                double[] plus = Residuals(captured, reference, Unpack(p));
                p[k] = old - eps;
                double[] minus = Residuals(captured, reference, Unpack(p));
                p[k] = old;
                for (int i = 0; i < captured.Count; i++) j[i, k] = (plus[i] - minus[i]) / (2.0 * eps);
            }

            double[,] h = new double[9, 9];
            double[,] g = new double[9, 1];
            for (int r = 0; r < 9; r++)
            {
                for (int i = 0; i < captured.Count; i++)
                {
                    g[r, 0] += j[i, r] * baseResiduals[i];
                    for (int c = 0; c < 9; c++) h[r, c] += j[i, r] * j[i, c];
                }
            }

            bool accepted = false;
            for (int trial = 0; trial < 10; trial++)
            {
                double[,] hlm = (double[,])h.Clone();
                for (int k = 0; k < 9; k++) hlm[k, k] += lambda;
                double[,] minusG = new double[9, 1];
                for (int k = 0; k < 9; k++) minusG[k, 0] = -g[k, 0];
                double[,] step = SolveLinearSystem(hlm, minusG);
                double[] candidate = (double[])p.Clone();
                for (int k = 0; k < 9; k++) candidate[k] += step[k, 0];
                double candidateCost = Cost(captured, reference, Unpack(candidate));
                if (candidateCost < cost)
                {
                    if (Math.Abs(cost - candidateCost) < 1e-10) return Unpack(candidate);
                    p = candidate;
                    cost = candidateCost;
                    lambda = Math.Max(lambda / 3.0, 1e-12);
                    accepted = true;
                    break;
                }
                lambda *= 10.0;
            }
            if (!accepted) break;
        }
        return Unpack(p);
    }

    private static double[] Residuals(IReadOnlyList<ColorRgb> captured, IReadOnlyList<ColorLab> reference, double[,] rgbToXyzRow)
    {
        double[] residuals = new double[captured.Count];
        for (int i = 0; i < captured.Count; i++)
        {
            ColorRgb s = SrgbToLinear(captured[i]);
            ColorRgb xyz = new ColorRgb(
                s.R * rgbToXyzRow[0, 0] + s.G * rgbToXyzRow[1, 0] + s.B * rgbToXyzRow[2, 0],
                s.R * rgbToXyzRow[0, 1] + s.G * rgbToXyzRow[1, 1] + s.B * rgbToXyzRow[2, 1],
                s.R * rgbToXyzRow[0, 2] + s.G * rgbToXyzRow[1, 2] + s.B * rgbToXyzRow[2, 2]);
            residuals[i] = DeltaE94(reference[i], XyzToLabD65(xyz));
        }
        return residuals;
    }

    private static double Cost(IReadOnlyList<ColorRgb> captured, IReadOnlyList<ColorLab> reference, double[,] matrix)
    {
        return Residuals(captured, reference, matrix).Sum(v => 0.5 * v * v);
    }

    private static double[,] SolveLinearSystem(double[,] a, double[,] b)
    {
        int n = a.GetLength(0);
        int m = b.GetLength(1);
        double[,] aug = new double[n, n + m];
        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++) aug[r, c] = a[r, c];
            for (int c = 0; c < m; c++) aug[r, n + c] = b[r, c];
        }

        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int r = col + 1; r < n; r++)
                if (Math.Abs(aug[r, col]) > Math.Abs(aug[pivot, col])) pivot = r;
            if (Math.Abs(aug[pivot, col]) < 1e-12) throw new InvalidOperationException("矩阵求解失败。");
            if (pivot != col)
            {
                for (int c = col; c < n + m; c++)
                {
                    double tmp = aug[col, c];
                    aug[col, c] = aug[pivot, c];
                    aug[pivot, c] = tmp;
                }
            }
            double div = aug[col, col];
            for (int c = col; c < n + m; c++) aug[col, c] /= div;
            for (int r = 0; r < n; r++)
            {
                if (r == col) continue;
                double factor = aug[r, col];
                for (int c = col; c < n + m; c++) aug[r, c] -= factor * aug[col, c];
            }
        }

        double[,] x = new double[n, m];
        for (int r = 0; r < n; r++)
            for (int c = 0; c < m; c++)
                x[r, c] = aug[r, n + c];
        return x;
    }

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        double[,] o = new double[3, 3];
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                for (int k = 0; k < 3; k++)
                    o[r, c] += a[r, k] * b[k, c];
        return o;
    }

    internal static double[,] Transpose(double[,] m)
    {
        double[,] t = new double[3, 3];
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                t[r, c] = m[c, r];
        return t;
    }

    private static double[,] NormalizeRowsToNeutral(double[,] m)
    {
        double[,] normalized = (double[,])m.Clone();
        for (int r = 0; r < 3; r++)
        {
            double sum = normalized[r, 0] + normalized[r, 1] + normalized[r, 2];
            if (Math.Abs(sum) < 1e-12) throw new InvalidOperationException("矩阵行和接近零，无法保持中性白平衡。");
            for (int c = 0; c < 3; c++) normalized[r, c] /= sum;
        }
        return normalized;
    }

    private static double[] Pack(double[,] m)
    {
        double[] p = new double[9];
        int k = 0;
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                p[k++] = m[r, c];
        return p;
    }

    private static double[,] Unpack(double[] p)
    {
        double[,] m = new double[3, 3];
        int k = 0;
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 3; c++)
                m[r, c] = p[k++];
        return m;
    }
    internal static double[,] RgbXyzRowToRgbColumn(double[,] rgbToXyzRow)
    {
        double[,] xyzToRgbRow =
        {
            { 3.2404542, -0.9692660, 0.0556434 },
            { -1.5371385, 1.8760108, -0.2040259 },
            { -0.4985314, 0.0415560, 1.0572252 }
        };
        return Transpose(Multiply(rgbToXyzRow, xyzToRgbRow));
    }

    internal static double[,] RgbColumnToXyzRow(double[,] matrix)
    {
        double[,] rgbToXyzRow =
        {
            { 0.4124564, 0.2126729, 0.0193339 },
            { 0.3575761, 0.7151522, 0.1191920 },
            { 0.1804375, 0.0721750, 0.9503041 }
        };
        return Multiply(Transpose(matrix), rgbToXyzRow);
    }

    internal static double Determinant(double[,] m) =>
        m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
        - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
        + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);
}
