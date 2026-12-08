// Runs the generator's Finish map headless: dotnet FinishTest.dll <RL map.upk> <saved.udk> <out.udk>
// or writes a map's lights T3D:             dotnet FinishTest.dll lights <RL map.upk> <out.t3d>
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

static class FinishTest
{
    static int Main(string[] a)
    {
        var dir = AppDomain.CurrentDomain.BaseDirectory;
        Directory.SetCurrentDirectory(dir);
        var app = Assembly.LoadFrom(Path.Combine(dir, "UDKObjectGenerator.dll"));
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
        if (a[0] == "lights")
        {
            var rlLights = app.GetType("UDKObjectGenerator.RlLights")!;
            var list = rlLights.GetMethod("ReadFile", any)!.Invoke(null, new object[] { a[1] })!;
            var text = (string)rlLights.GetMethod("ToT3D", any)!.Invoke(null, new object[] { list })!;
            var nl = Environment.NewLine;
            File.WriteAllText(a[2], "Begin Map" + nl + "\tBegin Level" + nl + text + "\tEnd Level" + nl + "Begin Surface" + nl + "End Surface" + nl + "End Map" + nl);
            Console.WriteLine($"lights: {((ICollection)list).Count} -> {a[2]}");
            return 0;
        }
        if (a[0] == "scan")                                                   // scan <CookedPCConsole> <out dir>: Generate every *_P map
        {
            var gen0 = app.GetType("UDKObjectGenerator.MainForm")!.GetMethod("GenerateT3D", any)!;
            Directory.CreateDirectory(a[2]);
            var console = Console.Out;
            foreach (var map in Directory.GetFiles(a[1], "*_P.upk").OrderBy(f => f))
            {
                var name = Path.GetFileNameWithoutExtension(map);
                var target = Path.Combine(a[2], name + ".t3d");
                if (File.Exists(target))
                    continue;
                try
                {
                    Console.SetOut(TextWriter.Null);
                    var t = (string)gen0.Invoke(null, new object[] { map, (Func<string, bool>)(x => x != "Lights" && x != "Wind"), false, false })!;
                    Console.SetOut(console);
                    File.WriteAllText(target, t);
                    Console.WriteLine($"{name}: {t.Length} chars");
                }
                catch (Exception ex)
                {
                    Console.SetOut(console);
                    Console.WriteLine($"{name}: FAILED {ex.InnerException?.GetType().Name ?? ex.GetType().Name}: {(ex.InnerException ?? ex).Message}");
                }
            }
            return 0;
        }
        if (a[0] == "only")                                                   // only <Type> <RL map.upk> <out.t3d>: Generate with one type
        {
            var t = (string)app.GetType("UDKObjectGenerator.MainForm")!.GetMethod("GenerateT3D", any)!
                .Invoke(null, new object[] { a[2], (Func<string, bool>)(x => x == a[1]), false, false })!;
            File.WriteAllText(a[3], t);
            Console.WriteLine($"{a[1]} -> {a[3]}");
            return 0;
        }
        var gen = app.GetType("UDKObjectGenerator.MainForm")!.GetMethod("GenerateT3D", any)!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ivtk = a.Length > 3 && a[3] == "ivtk";                             // Generate's "Use invisitek materials"
        var t3d = (string)gen.Invoke(null, new object[] { a[0], (Func<string, bool>)(_ => true), ivtk, false })!;
        Console.WriteLine($"T3D generated: {t3d.Length} chars in {sw.Elapsed.TotalSeconds:F1}s");
        sw.Restart();
        var report = app.GetType("UDKObjectGenerator.FinishMap")!.GetMethod("Run")!.Invoke(null, new object[] { a[0], t3d, a[1], a[2] })!;
        Console.WriteLine($"Finish map: {sw.Elapsed.TotalSeconds:F1}s");
        foreach (var f in report.GetType().GetFields())
        {
            var v = f.GetValue(report);
            Console.WriteLine($"  {f.Name} = {(v is IEnumerable e && v is not string ? string.Join(" | ", e.Cast<object>()) : v)}");
        }
        return 0;
    }
}
