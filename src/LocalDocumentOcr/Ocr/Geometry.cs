namespace LocalDocumentOcr.Ocr;

internal readonly record struct PointF(float X, float Y);

/// <summary>A quadrilateral with corners in reading order: top-left, top-right, bottom-right, bottom-left.</summary>
internal readonly record struct Quad(PointF TL, PointF TR, PointF BR, PointF BL)
{
    public float Width => MathF.Max(Dist(TL, TR), Dist(BL, BR));
    public float Height => MathF.Max(Dist(TL, BL), Dist(TR, BR));
    public RectF Bounds
    {
        get
        {
            float x0 = MathF.Min(MathF.Min(TL.X, TR.X), MathF.Min(BR.X, BL.X));
            float y0 = MathF.Min(MathF.Min(TL.Y, TR.Y), MathF.Min(BR.Y, BL.Y));
            float x1 = MathF.Max(MathF.Max(TL.X, TR.X), MathF.Max(BR.X, BL.X));
            float y1 = MathF.Max(MathF.Max(TL.Y, TR.Y), MathF.Max(BR.Y, BL.Y));
            return new RectF(x0, y0, x1, y1);
        }
    }
    public Quad Scale(float sx, float sy) => new(
        new(TL.X * sx, TL.Y * sy), new(TR.X * sx, TR.Y * sy), new(BR.X * sx, BR.Y * sy), new(BL.X * sx, BL.Y * sy));

    private static float Dist(PointF a, PointF b) => MathF.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

internal readonly record struct RectF(float X0, float Y0, float X1, float Y1)
{
    public float Width => X1 - X0;
    public float Height => Y1 - Y0;
    public float CenterY => (Y0 + Y1) / 2;
    public float CenterX => (X0 + X1) / 2;
    public float Area => MathF.Max(0, Width) * MathF.Max(0, Height);

    public RectF Union(RectF o) => new(MathF.Min(X0, o.X0), MathF.Min(Y0, o.Y0), MathF.Max(X1, o.X1), MathF.Max(Y1, o.Y1));

    public float IntersectionArea(RectF o)
    {
        float w = MathF.Min(X1, o.X1) - MathF.Max(X0, o.X0);
        float h = MathF.Min(Y1, o.Y1) - MathF.Max(Y0, o.Y0);
        return w > 0 && h > 0 ? w * h : 0;
    }

    public float VerticalOverlap(RectF o) => MathF.Max(0, MathF.Min(Y1, o.Y1) - MathF.Max(Y0, o.Y0));
}

internal static class Geometry
{
    /// <summary>Andrew's monotone chain. Returns the hull counter-clockwise without the closing point.</summary>
    public static List<PointF> ConvexHull(List<PointF> pts)
    {
        if (pts.Count < 3) return new List<PointF>(pts);
        var p = pts.OrderBy(a => a.X).ThenBy(a => a.Y).ToList();
        var hull = new PointF[p.Count * 2];
        int k = 0;
        for (int i = 0; i < p.Count; i++)
        {
            while (k >= 2 && Cross(hull[k - 2], hull[k - 1], p[i]) <= 0) k--;
            hull[k++] = p[i];
        }
        for (int i = p.Count - 2, t = k + 1; i >= 0; i--)
        {
            while (k >= t && Cross(hull[k - 2], hull[k - 1], p[i]) <= 0) k--;
            hull[k++] = p[i];
        }
        return hull.Take(k - 1).ToList();
    }

    private static float Cross(PointF o, PointF a, PointF b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    /// <summary>
    /// Minimum-area enclosing rectangle (rotating calipers over hull edges), expanded on every side by
    /// <paramref name="expand"/> pixels, returned as an ordered quad.
    /// </summary>
    public static Quad MinAreaRect(List<PointF> hull, float expand = 0)
    {
        if (hull.Count == 0) return default;
        if (hull.Count < 3)
        {
            float minX = hull.Min(h => h.X), maxX = hull.Max(h => h.X), minY = hull.Min(h => h.Y), maxY = hull.Max(h => h.Y);
            return AxisQuad(minX - expand, minY - expand, maxX + expand, maxY + expand);
        }

        float bestArea = float.MaxValue;
        float bUx = 1, bUy = 0, bMinU = 0, bMaxU = 0, bMinV = 0, bMaxV = 0;
        for (int i = 0; i < hull.Count; i++)
        {
            var a = hull[i];
            var b = hull[(i + 1) % hull.Count];
            float ex = b.X - a.X, ey = b.Y - a.Y;
            float len = MathF.Sqrt(ex * ex + ey * ey);
            if (len < 1e-6f) continue;
            float ux = ex / len, uy = ey / len; // edge direction
            float minU = float.MaxValue, maxU = float.MinValue, minV = float.MaxValue, maxV = float.MinValue;
            foreach (var p in hull)
            {
                float u = p.X * ux + p.Y * uy;
                float v = -p.X * uy + p.Y * ux;
                if (u < minU) minU = u; if (u > maxU) maxU = u;
                if (v < minV) minV = v; if (v > maxV) maxV = v;
            }
            float area = (maxU - minU) * (maxV - minV);
            if (area < bestArea)
            {
                bestArea = area; bUx = ux; bUy = uy; bMinU = minU; bMaxU = maxU; bMinV = minV; bMaxV = maxV;
            }
        }

        bMinU -= expand; bMaxU += expand; bMinV -= expand; bMaxV += expand;
        PointF P(float u, float v) => new(u * bUx - v * bUy, u * bUy + v * bUx);
        return OrderCorners(new[] { P(bMinU, bMinV), P(bMaxU, bMinV), P(bMaxU, bMaxV), P(bMinU, bMaxV) });
    }

    public static Quad AxisQuad(float x0, float y0, float x1, float y1) =>
        new(new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1));

    /// <summary>Orders 4 corners as TL, TR, BR, BL for a text box (PaddleOCR get_mini_boxes ordering).</summary>
    public static Quad OrderCorners(PointF[] c)
    {
        var s = c.OrderBy(p => p.X).ToArray();
        PointF tl, bl, tr, br;
        if (s[0].Y <= s[1].Y) { tl = s[0]; bl = s[1]; } else { tl = s[1]; bl = s[0]; }
        if (s[2].Y <= s[3].Y) { tr = s[2]; br = s[3]; } else { tr = s[3]; br = s[2]; }
        return new Quad(tl, tr, br, bl);
    }

    public static float PolygonArea(Quad q)
    {
        var p = new[] { q.TL, q.TR, q.BR, q.BL };
        float a = 0;
        for (int i = 0; i < 4; i++) a += p[i].X * p[(i + 1) % 4].Y - p[(i + 1) % 4].X * p[i].Y;
        return MathF.Abs(a) / 2;
    }
}
