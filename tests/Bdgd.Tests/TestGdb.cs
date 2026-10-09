using System;
using System.Collections.Generic;
using System.Linq;

using OSGeo.OGR;

namespace Bdgd.Tests;

// In-memory GDB (OGR MEM driver) with text-field layers, to build small BDGDs in the tests.
internal sealed class TestGdb
{
    private readonly DataSource ds;

    public TestGdb()
    {
        BdgdGdb.Initialize();
        var driver = Ogr.GetDriverByName("MEM") ?? Ogr.GetDriverByName("Memory")
            ?? throw new InvalidOperationException("In-memory OGR driver not available.");
        ds = driver.CreateDataSource("test", null);
    }

    // Layer without geometry; each record is a field -> value dictionary.
    public TestGdb Table(string name, params Dictionary<string, string>[] rows)
    {
        var fields = rows.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var layer = ds.CreateLayer(name, null, wkbGeometryType.wkbNone, null);
        foreach (var field in fields)
            layer.CreateField(new FieldDefn(field, FieldType.OFTString), 1);
        foreach (var row in rows)
        {
            using var f = new Feature(layer.GetLayerDefn());
            foreach (var (k, v) in row) f.SetField(k, v);
            layer.CreateFeature(f);
        }
        return this;
    }

    public BdgdGdb Open() => BdgdGdb.FromDataSource(ds);
}
