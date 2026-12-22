using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using CSHopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;

RegisterRhinoAssemblyResolver();

const string boilerplate = """
// Grasshopper Script Instance
#region Usings
using System;
using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;

using Rhino;
using Rhino.Geometry;

using Grasshopper;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
#endregion

public class Script_Instance : GH_ScriptInstance
{
    #region Notes
    /* 
      Members:
        RhinoDoc RhinoDocument
        GH_Document GrasshopperDocument
        IGH_Component Component
        int Iteration

      Methods (Virtual & overridable):
        Print(string text)
        Print(string format, params object[] args)
        Reflect(object obj)
        Reflect(object obj, string method_name)
    */
    #endregion

    private void RunScript(object x, object y, ref object a)
    {
        // Write your logic here
        a = null;
    }
}
""";

const string typedScript = """
using System;
using System.Collections.Generic;
using Rhino.Geometry;
using Grasshopper.Kernel;

public class Script_Instance : GH_ScriptInstance
{
    private void RunScript(double x, List<double> ys, ref double sum, ref string message)
    {
        sum = x;
        foreach (var y in ys) sum += y;
        message = "hello " + x;
    }
}
""";

const string treeScript = """
using System;
using System.Collections.Generic;
using Grasshopper;
using Grasshopper.Kernel;

public class Script_Instance : GH_ScriptInstance
{
    private void RunScript(DataTree<double> values, ref DataTree<double> doubled)
    {
        var result = new DataTree<double>();
        foreach (var path in values.Paths)
        {
            var branch = new List<double>();
            foreach (var v in values.Branch(path)) branch.Add(v * 2);
            result.AddRange(branch, path);
        }
        doubled = result;
    }
}
""";

Console.WriteLine("=== Test 1: exact GH boilerplate (object x, object y, ref object a) ===");
RunTest(boilerplate, new Dictionary<int, object?> { [0] = 3.0, [1] = 4.0 });

Console.WriteLine();
Console.WriteLine("=== Test 2: typed + list script (double x, List<double> ys, ref double sum, ref string message) ===");
RunTest(typedScript, new Dictionary<int, object?> { [0] = 10.0, [1] = new List<double> { 1.0, 2.0, 3.0 } });

Console.WriteLine();
Console.WriteLine("=== Test 3: data tree access (DataTree<double> values, ref DataTree<double> doubled) ===");
RunTreeTest(treeScript);

static void RunTreeTest(string source)
{
    var owner = new TreeTestComponent();
    var input = new Param_Number { Access = GH_ParamAccess.tree };
    owner.Params.RegisterInputParam(input);

    var first = new GH_Path(2, 0);
    var second = new GH_Path(7, 4);
    var empty = new GH_Path(9, 1);
    var tree = (GH_Structure<GH_Number>)input.VolatileData;
    tree.Append(new GH_Number(1.0), first);
    tree.Append(new GH_Number(2.0), first);
    tree.Append(new GH_Number(10.0), second);
    tree.EnsurePath(empty);

    var outputs = RunTest(source, new Dictionary<int, object?>(), owner);
    if (!outputs.TryGetValue(0, out var output) || output is not Grasshopper.DataTree<double> doubled ||
        doubled.BranchCount != 3 ||
        doubled.Branch(first)?.SequenceEqual(new[] { 2.0, 4.0 }) != true ||
        doubled.Branch(second)?.SequenceEqual(new[] { 20.0 }) != true ||
        doubled.Branch(empty)?.Count != 0)
    {
        throw new InvalidOperationException("Tree input did not preserve the expected branch paths and values.");
    }
}

static Dictionary<int, object?> RunTest(string source, Dictionary<int, object?> inputValues, IGH_Component? owner = null)
{
    var result = ScriptCompiler.Compile(source);
    Console.WriteLine($"Success: {result.Success}");
    if (!result.Success)
        throw new InvalidOperationException(string.Join(Environment.NewLine, result.Errors));

    Console.WriteLine($"Inputs:  {string.Join(", ", result.Inputs.Select(i => $"{i.TypeText} {i.Name}"))}");
    Console.WriteLine($"Outputs: {string.Join(", ", result.Outputs.Select(o => $"{o.TypeText} {o.Name}"))}");

    var instance = (Grasshopper.Kernel.GH_ScriptInstance)Activator.CreateInstance(result.ScriptType!)!;
    var da = new FakeDataAccess(inputValues);
    instance.InvokeRunScript(owner!, rhinoDocument: null, iteration: 0, inputs: new List<object>(), DA: da);

    foreach (var kv in da.Outputs)
        Console.WriteLine($"  out[{kv.Key}] = {Describe(kv.Value)}");
    return da.Outputs;
}

static string Describe(object? o) => o switch
{
    null => "null",
    Grasshopper.DataTree<double> tree => string.Join("; ", tree.Paths.Select(p => $"{p}:[{string.Join(",", tree.Branch(p))}]")),
    IEnumerable e and not string => "[" + string.Join(", ", e.Cast<object>()) + "]",
    _ => o.ToString() ?? "null"
};

// This harness runs standalone (outside Rhino), but CSHopper.Core is compiled against
// the "Grasshopper" NuGet package's placeholder version (8.0.23304.9001), while the
// real installed Rhino 8 assemblies report a newer version (e.g. 8.32.x). Inside Rhino
// this is a non-issue because Rhino's own already-loaded assemblies satisfy the plugin's
// simple-name reference; here we must replicate that by resolving to the real files.
static void RegisterRhinoAssemblyResolver()
{
    var knownPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["RhinoCommon"] = @"C:\Program Files\Rhino 8\System\RhinoCommon.dll",
        ["Grasshopper"] = @"C:\Program Files\Rhino 8\Plug-ins\Grasshopper\Grasshopper.dll",
        ["GH_IO"] = @"C:\Program Files\Rhino 8\Plug-ins\Grasshopper\GH_IO.dll",
        ["GH_Util"] = @"C:\Program Files\Rhino 8\Plug-ins\Grasshopper\GH_Util.dll",
    };

    AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        name.Name is not null && knownPaths.TryGetValue(name.Name, out var path)
            ? ctx.LoadFromAssemblyPath(path)
            : null;
}

sealed class TreeTestComponent : GH_Component
{
    public TreeTestComponent() : base("Tree test", "Tree test", "Tree input test", "Test", "Test") { }

    public override Guid ComponentGuid => new("19FE8200-D490-421A-B545-5A4A7158A324");
    protected override void RegisterInputParams(GH_InputParamManager pManager) { }
    protected override void RegisterOutputParams(GH_OutputParamManager pManager) { }
    protected override void SolveInstance(IGH_DataAccess DA) => throw new NotSupportedException();
}

sealed class FakeDataAccess : IGH_DataAccess
{
    private readonly Dictionary<int, object?> _inputs;
    public readonly Dictionary<int, object?> Outputs = new();

    public FakeDataAccess(Dictionary<int, object?> inputs) => _inputs = inputs;

    public int Iteration => 0;
    public void IncrementIteration() { }
    public void DisableGapLogic() { }
    public void DisableGapLogic(int paramIndex) { }
    public GH_Path ParameterTargetPath(int paramIndex) => new GH_Path(0);
    public int ParameterTargetIndex(int paramIndex) => 0;
    public void AbortComponentSolution() { }
    public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
    public int Util_CountNullRefs<T>(List<T> L) => 0;
    public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
    public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => L.Count >= N;
    public int Util_FirstNonNullItem<T>(List<T> L) => 0;

    public bool SetData(int paramIndex, object data) { Outputs[paramIndex] = data; return true; }
    public bool SetData(int paramIndex, object data, int itemIndexOverride) => SetData(paramIndex, data);
    public bool SetData(string paramName, object data) => true;
    public bool SetDataList(int paramIndex, IEnumerable data) { Outputs[paramIndex] = data.Cast<object>().ToList(); return true; }
    public bool SetDataList(int paramIndex, IEnumerable data, int listIndexOverride) => SetDataList(paramIndex, data);
    public bool SetDataList(string paramName, IEnumerable data) => true;
    public bool SetDataTree(int paramIndex, IGH_DataTree tree) { Outputs[paramIndex] = tree; return true; }
    public bool SetDataTree(int paramIndex, IGH_Structure tree) { Outputs[paramIndex] = tree; return true; }
    public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;

    public bool GetData<T>(int index, ref T destination)
    {
        if (_inputs.TryGetValue(index, out var v) && v is T typed) { destination = typed; return true; }
        return false;
    }
    public bool GetData<T>(string name, ref T destination) => false;

    public bool GetDataList<T>(int index, List<T> list)
    {
        if (_inputs.TryGetValue(index, out var v) && v is IEnumerable<T> typed) { list.AddRange(typed); return true; }
        return false;
    }
    public bool GetDataList<T>(string name, List<T> list) => false;

    public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo
        => throw new NotSupportedException("The harness supplies tree input through the component's Grasshopper parameter.");
    public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo
        => throw new NotSupportedException("The harness supplies tree input through the component's Grasshopper parameter.");
}
