using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Bdgd.OpenDss;

// Record of a BDGD layer read as text (GDAL formats numbers with '.'), with the requested columns only.
internal sealed class BdgdRow(IReadOnlyDictionary<string, int> index, string?[] values)
{
    // Raw value; null when blank or missing from the layer.
    public string? this[string column] => index.TryGetValue(column, out var i) ? values[i] : null;

    public string S(string column) => this[column] ?? "";

    // Number; NaN when blank or not numeric.
    public double D(string column)
        => double.TryParse(this[column], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;

    // Number, with blank counting as 0 (pandas sums skip NaN).
    public double D0(string column) => double.IsNaN(D(column)) ? 0 : D(column);
}

internal static class BdgdTable
{
    // Layers that may be missing in a BDGD without stopping the conversion.
    private static readonly HashSet<string> Optional = new(StringComparer.OrdinalIgnoreCase)
    {
        "UNSEBT", "UNREMT", "EQRE", "PIP", "UCMT_tab", "UGBT_tab", "UGMT_tab", "RAMLIG", "SSDBT", "UNSEMT",
    };

    // Reads the columns of the layer (public BDGD "UCBT_tab" falls back to "UCBT"). A missing optional
    // layer returns no rows and a warning.
    public static List<BdgdRow> Read(BdgdGdb gdb, string layer, string[] columns, string? where, Action<string> warn)
    {
        var name = gdb.HasLayer(layer) ? layer
            : layer.Contains('_') && gdb.HasLayer(layer.Split('_')[0]) ? layer.Split('_')[0]
            : null;
        if (name == null)
        {
            if (!Optional.Contains(layer)) throw new InvalidOperationException($"Layer {layer} not found in the BDGD.");
            warn($"layer {layer} not found in the BDGD; treated as empty");
            return [];
        }

        var index = columns.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i, StringComparer.OrdinalIgnoreCase);
        var rows = new List<BdgdRow>();
        foreach (var r in gdb.Read(name, columns, where))
        {
            var values = new string?[columns.Length];
            for (int i = 0; i < columns.Length; i++)
            {
                var s = r.GetString(i);
                values[i] = string.IsNullOrEmpty(s) ? null : s;
            }
            rows.Add(new BdgdRow(index, values));
        }
        return rows;
    }

    // Coordinates of the ends of the segments (first vertex -> PAC_1, last -> PAC_2) or of the points (PAC).
    public static IEnumerable<(string Pac, double X, double Y)> Coordinates(BdgdGdb gdb, string layer, string where, bool segments)
    {
        var name = gdb.HasLayer(layer) ? layer : layer.Split('_')[0];
        if (!gdb.HasLayer(name) || !gdb.HasGeometry(name)) yield break;
        // CTMT goes in the list: an attribute filter on a field that Read ignores returns no rows
        string[] fields = segments ? ["PAC_1", "PAC_2", "CTMT"] : ["PAC", "CTMT"];
        foreach (var r in gdb.Read(name, fields, where, geometry: true))
        {
            if (r.TryGetXY(out var x, out var y) && r.GetString(0) is { Length: > 0 } p1) yield return (p1, x, y);
            if (segments && r.TryGetLastXY(out x, out y) && r.GetString(1) is { Length: > 0 } p2) yield return (p2, x, y);
        }
    }

    public static string Where(string column, string value) => $"{column} = '{value.Replace("'", "''")}'";
}
