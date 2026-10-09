using System;

using OSGeo.OGR;

namespace Bdgd;

// Current record of a read. Indexes refer to the field list passed to Read.
public sealed class GdbRow
{
    private readonly int[] ordinals;
    private Feature? feature;

    internal GdbRow(int[] ordinals) => this.ordinals = ordinals;

    internal void Set(Feature? f)
    {
        feature?.Dispose();
        feature = f;
    }

    private Feature F => feature ?? throw new InvalidOperationException("Record not available.");

    public bool IsNull(int i) => ordinals[i] < 0 || !F.IsFieldSetAndNotNull(ordinals[i]);

    // Value as text (GDAL formats numbers with '.'); null when blank or missing from the layer.
    public string? GetString(int i) => IsNull(i) ? null : F.GetFieldAsString(ordinals[i]);

    // Current geometry (only when Read was called with geometry: true). Valid until the next record.
    public Geometry? Geometry => F.GetGeometryRef();

    // Point coordinate; for lines, the first vertex.
    public bool TryGetXY(out double x, out double y)
    {
        x = y = double.NaN;
        var g = Geometry;
        if (g == null || g.IsEmpty()) return false;
        var p = FirstPointGeometry(g);
        if (p == null || p.GetPointCount() == 0) return false;
        x = p.GetX(0);
        y = p.GetY(0);
        return true;
    }

    // Last vertex (for lines and multilines, the end of the last part).
    public bool TryGetLastXY(out double x, out double y)
    {
        x = y = double.NaN;
        var g = Geometry;
        if (g == null || g.IsEmpty()) return false;
        var p = LastPointGeometry(g);
        var n = p?.GetPointCount() ?? 0;
        if (n == 0) return false;
        x = p!.GetX(n - 1);
        y = p.GetY(n - 1);
        return true;
    }

    private static Geometry? FirstPointGeometry(Geometry g)
        => g.GetGeometryCount() > 0 ? FirstPointGeometry(g.GetGeometryRef(0)) : g;

    private static Geometry? LastPointGeometry(Geometry g)
        => g.GetGeometryCount() > 0 ? LastPointGeometry(g.GetGeometryRef(g.GetGeometryCount() - 1)) : g;
}
