using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;

namespace CSHopper;

/// Converts a Grasshopper input parameter's collected data into a RunScript tree.
public static class TreeAccess
{
    public static Grasshopper.DataTree<T> ToDataTree<T>(IGH_Structure structure)
    {
        var tree = new Grasshopper.DataTree<T>();

        foreach (var path in structure.Paths)
        {
            var converted = tree.EnsurePath(path);
            foreach (IGH_Goo? goo in structure.get_Branch(path))
                converted.Add(ConvertItem<T>(goo));
        }

        return tree;
    }

    private static T ConvertItem<T>(IGH_Goo? goo)
    {
        if (goo is null) return default!;
        if (typeof(T) == typeof(object)) return (T)goo.ScriptVariable();
        if (goo.CastTo(out T result)) return result;
        if (goo.ScriptVariable() is T direct) return direct;
        return default!;
    }
}
