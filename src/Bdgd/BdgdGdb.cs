using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using MaxRev.Gdal.Core;

using OSGeo.OGR;

namespace Bdgd;

// Access to the BDGD GDB through GDAL (OpenFileGDB driver). Opens the dataset once;
// the layers are streamed, with only the requested fields.
public sealed class BdgdGdb : IDisposable
{
    private static readonly Lock InitLock = new();
    private static bool initialized;

    private readonly DataSource ds;

    public string Path { get; }

    private BdgdGdb(string path, DataSource ds)
    {
        Path = path;
        this.ds = ds;
    }

    public static void Initialize()
    {
        lock (InitLock)
        {
            if (initialized) return;
            GdalBase.ConfigureAll();
            Ogr.RegisterAll();
            initialized = true;
        }
    }

    // Path of a .gdb folder, or a GDAL virtual path such as "/vsizip/<file.zip>/<folder.gdb>".
    public static BdgdGdb Open(string path)
    {
        Initialize();
        var ds = Ogr.Open(path, 0) ?? throw new InvalidOperationException($"Failed to open the GDB: {path}");
        return new BdgdGdb(path, ds);
    }

    // For tests: an already open dataset (e.g. MEM driver).
    internal static BdgdGdb FromDataSource(DataSource ds)
    {
        Initialize();
        return new BdgdGdb(ds.GetName(), ds);
    }

    public bool HasLayer(string layer) => ds.GetLayerByName(layer) != null;

    public bool HasGeometry(string layer) => GetLayer(layer).GetLayerDefn().GetGeomType() != wkbGeometryType.wkbNone;

    // Reads the layer returning only the requested fields (in the requested order). Fields missing
    // from the layer get ordinal -1 and always return null. The GdbRow is reused across
    // iterations: do not keep the reference. A field used in "where" must be in the list: the
    // others are ignored by GDAL, and a filter on an ignored field returns no rows.
    public IEnumerable<GdbRow> Read(string layer, IReadOnlyList<string> fields, string? where = null, bool geometry = false)
    {
        var l = GetLayer(layer);
        var defn = l.GetLayerDefn();

        var ordinals = new int[fields.Count];
        for (int i = 0; i < fields.Count; i++)
            ordinals[i] = defn.GetFieldIndex(fields[i]);

        var wanted = new HashSet<string>(fields, StringComparer.OrdinalIgnoreCase);
        var ignored = Enumerable.Range(0, defn.GetFieldCount())
            .Select(i => defn.GetFieldDefn(i).GetNameRef())
            .Where(n => !wanted.Contains(n))
            .Append("OGR_STYLE");
        if (!geometry) ignored = ignored.Append("OGR_GEOMETRY");

        l.SetIgnoredFields([.. ignored]);
        l.SetAttributeFilter(where);
        l.ResetReading();

        var row = new GdbRow(ordinals);
        try
        {
            Feature? f;
            while ((f = l.GetNextFeature()) != null)
            {
                row.Set(f);
                yield return row;
            }
        }
        finally
        {
            row.Set(null);
            l.SetAttributeFilter(null);
            l.SetIgnoredFields([]);
            l.ResetReading();
        }
    }

    private Layer GetLayer(string layer)
        => ds.GetLayerByName(layer) ?? throw new ArgumentException($"Layer not found in the GDB: {layer}", nameof(layer));

    public void Dispose() => ds.Dispose();
}
