using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RlUpk.Core.Classes.Core;
using RlUpk.Core.Classes.Engine;
using RlUpk.Core.Types;

namespace UDKObjectGenerator
{
    // A map's lights. Cooked RL maps keep most lights inside a StaticLightCollectionActor (LightCollector0): the
    // components' transforms are native matrices UELib doesn't read, so the generator used to output no lights.
    // This reads them (and any standalone light actors) with RLUpkSuite's Core and writes them as UDK light actors,
    // with RL's own properties and light GUIDs, so Finish map can tie RL's baked light maps to live lights.
    internal sealed class RlLightInfo
    {
        public string ComponentClass = "";
        public string ActorClass = "";
        public string Name = "";                       // RL component name (UE3 display form)
        public float[] Location = new float[3];
        public int[] Rotation = new int[3];
        public readonly List<(string Name, int Index, string Type, object? Value)> Props = new List<(string, int, string, object?)>();
        public byte[] Color = { 255, 255, 255 };       // B, G, R as stored
        public byte[]? LightGuid;
        public byte[]? LightmapGuid;
        public bool EverBuilt;
    }

    internal static class RlLights
    {
        // UDK light actor -> (light component template, index of that component in the class's Components array)
        // read from UDK's Engine.u defaults; the slot matters: a wrong index ties the light to the editor sprite's
        // template and UDK crashes on save ("Mismatched load flags ... Default__...:Sprite").
        private static readonly Dictionary<string, (string Template, int Slot)> Actors = new Dictionary<string, (string, int)>
        {
            ["DirectionalLight"] = ("DirectionalLightComponent0", 1),
            ["DirectionalLightToggleable"] = ("DirectionalLightComponent0", 1),
            ["DominantDirectionalLight"] = ("DominantDirectionalLightComponent0", 2),
            ["PointLight"] = ("PointLightComponent0", 3),
            ["PointLightToggleable"] = ("PointLightComponent0", 3),
            ["PointLightMovable"] = ("PointLightComponent0", 3),
            ["DominantPointLight"] = ("DominantPointLightComponent0", 3),
            ["SpotLight"] = ("SpotLightComponent0", 5),
            ["SpotLightToggleable"] = ("SpotLightComponent0", 5),
            ["SpotLightMovable"] = ("SpotLightComponent0", 5),
            ["DominantSpotLight"] = ("DominantSpotLightComponent0", 6),
            ["SkyLight"] = ("SkyLightComponent0", 1),
            ["SkyLightToggleable"] = ("SkyLightComponent0", 1),
        };

        // static actor for a component found in a light collector
        private static readonly Dictionary<string, string> CollectorActor = new Dictionary<string, string>
        {
            ["DirectionalLightComponent"] = "DirectionalLight",
            ["DominantDirectionalLightComponent"] = "DominantDirectionalLight",
            ["PointLightComponent"] = "PointLight",
            ["DominantPointLightComponent"] = "DominantPointLight",
            ["SpotLightComponent"] = "SpotLight",
            ["DominantSpotLightComponent"] = "DominantSpotLight",
            ["SkyLightComponent"] = "SkyLight",
        };

        public static List<RlLightInfo> Read(UnrealPackage package)
        {
            var lights = new List<RlLightInfo>();
            var seen = new HashSet<UObject>();
            foreach (var export in package.ExportTable)
            {
                if (export.Object is AStaticLightCollectionActor collector && InWorld(collector))
                {
                    collector.Deserialize();
                    var components = collector.ScriptProperties.Find(p => p.Name == "LightComponents")?.Value as List<object?> ?? new List<object?>();
                    for (var i = 0; i < components.Count; i++)
                    {
                        if (!(components[i] is UObject light) || light.Class == null)
                            continue;
                        var cls = light.Class.Name;
                        if (light.Name.StartsWith("GeneratedMeshAreaLight") || !CollectorActor.TryGetValue(cls, out var actor))
                            continue;                                    // Lightmass mesh-area lights are rebuilt by a bake
                        var info = FromComponent(package, light, actor);
                        if (i < collector.LightComponentMatrixes.Count)
                        {
                            var m = collector.LightComponentMatrixes[i].M;
                            info.Location = new[] { m[12], m[13], m[14] };
                            info.Rotation = MatrixToRotator(m);
                        }
                        lights.Add(info);
                        seen.Add(light);
                    }
                }
            }
            // standalone light actors (toggleable/movable lights, unbaked ones) placed in the level
            foreach (var export in package.ExportTable)
            {
                var obj = export.Object;
                if (obj?.Class == null || !Actors.ContainsKey(obj.Class.Name) || !InWorld(obj) || obj.Name.StartsWith("Default__"))
                    continue;
                obj.Deserialize();
                if (!(obj.ScriptProperties.Find(p => p.Name == "LightComponent")?.Value is UObject light) || seen.Contains(light))
                    continue;
                var info = FromComponent(package, light, obj.Class.Name);
                if (obj.ScriptProperties.Find(p => p.Name == "Location")?.Value is IDictionary loc)
                    info.Location = new[] { F(loc, "X"), F(loc, "Y"), F(loc, "Z") };
                if (obj.ScriptProperties.Find(p => p.Name == "Rotation")?.Value is IDictionary rot)
                    info.Rotation = new[] { I(rot, "Pitch"), I(rot, "Yaw"), I(rot, "Roll") };
                lights.Add(info);
            }
            return lights;
        }

        private static RlLightInfo FromComponent(UnrealPackage package, UObject light, string actor)
        {
            light.Deserialize();
            var name = light._FName;
            var baseName = package.GetName(new FName(name.NameIndex, 0));
            var info = new RlLightInfo
            {
                ComponentClass = light.Class!.Name,
                ActorClass = actor,
                Name = name.InstanceNumber > 0 ? $"{baseName}_{name.InstanceNumber - 1}" : baseName,
            };
            foreach (var p in light.ScriptProperties)
            {
                info.Props.Add((p.Name, p.ArrayIndex, p.Type.ToString(), p.Value));
                if (p.Name == "LightColor" && p.Value is IDictionary c)
                    info.Color = new[] { B(c, "B"), B(c, "G"), B(c, "R") };
                else if (p.Name == "LightGuid" && p.Value is IDictionary g)
                    info.LightGuid = Guid(g);
                else if (p.Name == "LightmapGuid" && p.Value is IDictionary lg)
                    info.LightmapGuid = Guid(lg);
                else if (p.Name == "bHasLightEverBeenBuiltIntoLightMap")
                    info.EverBuilt = Convert.ToInt32(p.Value) != 0;
            }
            return info;
        }

        public static List<RlLightInfo> ReadFile(string packagePath)
        {
            var console = Console.Out;
            Console.SetOut(TextWriter.Null);                                  // Core logs every package it touches
            try
            {
                var keys = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "keys.txt");
                var cooked = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? ".";
                var package = PaintedVertexColors.CreateLoader(keys, cooked).LoadPackage(packagePath, Path.GetFileNameWithoutExtension(packagePath));
                return package == null ? new List<RlLightInfo>() : Read(package);
            }
            finally
            {
                Console.SetOut(console);
            }
        }

        // ------------------------------------------------------------------------------------------- wind
        // Wind sources: materials read them through the WindDirectionAndSpeed node (Park's poplars and Outlaw's plants
        // sway with it). A pasted map has none, so its foliage stands still. Info actors: Sprite is slot 0.
        private static readonly Dictionary<string, (string Component, string Template, int Slot)> WindActors =
            new Dictionary<string, (string, string, int)>
            {
                ["WindDirectionalSource"] = ("WindDirectionalSourceComponent", "WindDirectionalSourceComponent0", 1),
                ["WindPointSource"] = ("WindPointSourceComponent", "WindPointSourceComponent0", 2),
            };

        public static string WindT3D(string packagePath, out int count)
        {
            count = 0;
            var console = Console.Out;
            Console.SetOut(TextWriter.Null);                                  // Core logs every package it touches
            try
            {
                var keys = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "keys.txt");
                var cooked = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? ".";
                var package = PaintedVertexColors.CreateLoader(keys, cooked).LoadPackage(packagePath, Path.GetFileNameWithoutExtension(packagePath));
                if (package == null)
                    return "";
                var sb = new StringBuilder();
                foreach (var export in package.ExportTable)
                {
                    var obj = export.Object;
                    if (obj?.Class == null || !WindActors.TryGetValue(obj.Class.Name, out var w) || !InWorld(obj) || obj.Name.StartsWith("Default__"))
                        continue;
                    obj.Deserialize();
                    if (!(obj.ScriptProperties.Find(p => p.Name == "Component")?.Value is UObject comp))
                        continue;
                    comp.Deserialize();
                    var k = count++;
                    var cls = obj.Class.Name;
                    var objName = $"{w.Component}_RL{k}";
                    sb.Append($"\t\tBegin Actor Class={cls} Name={cls}_RL{k} Archetype={cls}'Engine.Default__{cls}'\r\n");
                    sb.Append($"\t\t\tBegin Object Class={w.Component} Name={w.Template} ObjName={objName} Archetype={w.Component}'Engine.Default__{cls}:{w.Template}'\r\n");
                    foreach (var p in comp.ScriptProperties)
                        if (Value(p.Name, p.Type.ToString(), p.Value) is string text)
                            sb.Append($"\t\t\t\t{p.Name}={text}\r\n");
                    sb.Append("\t\t\tEnd Object\r\n");
                    sb.Append($"\t\t\tComponent={w.Component}'{objName}'\r\n");
                    sb.Append($"\t\t\tComponents({w.Slot})={w.Component}'{objName}'\r\n");
                    foreach (var p in obj.ScriptProperties.Where(p => p.Name is "Location" or "Rotation" or "DrawScale" or "DrawScale3D"))
                        if (Value(p.Name, p.Type.ToString(), p.Value) is string text)
                            sb.Append($"\t\t\t{p.Name}={text}\r\n");
                    sb.Append($"\t\t\tTag=\"RL_{cls}\"\r\n");
                    sb.Append("\t\tEnd Actor\r\n");
                }
                return sb.ToString();
            }
            finally
            {
                Console.SetOut(console);
            }
        }

        // ------------------------------------------------------------------------------------------- T3D
        public static string ToT3D(List<RlLightInfo> lights)
        {
            var sb = new StringBuilder();
            for (var k = 0; k < lights.Count; k++)
            {
                var l = lights[k];
                var (template, slot) = Actors[l.ActorClass];
                var obj = $"{l.ComponentClass}_RL{k}";
                var actorName = $"{l.ActorClass}_RL{k}";
                sb.Append($"\t\tBegin Actor Class={l.ActorClass} Name={actorName} Archetype={l.ActorClass}'Engine.Default__{l.ActorClass}'\r\n");
                sb.Append($"\t\t\tBegin Object Class={l.ComponentClass} Name={template} ObjName={obj} Archetype={l.ComponentClass}'Engine.Default__{l.ActorClass}:{template}'\r\n");
                foreach (var (name, index, type, value) in l.Props)
                {
                    var text = Value(name, type, value);
                    if (text == null)
                        continue;
                    sb.Append($"\t\t\t\t{name}{(index > 0 ? $"({index})" : "")}={text}\r\n");
                }
                sb.Append($"\t\t\tEnd Object\r\n");
                sb.Append($"\t\t\tLightComponent={l.ComponentClass}'{obj}'\r\n");
                sb.Append($"\t\t\tComponents({slot})={l.ComponentClass}'{obj}'\r\n");
                sb.Append(string.Format(CultureInfo.InvariantCulture, "\t\t\tLocation=(X={0:0.###},Y={1:0.###},Z={2:0.###})\r\n", l.Location[0], l.Location[1], l.Location[2]));
                if (l.Rotation.Any(r => r != 0))
                    sb.Append($"\t\t\tRotation=(Pitch={l.Rotation[0]},Yaw={l.Rotation[1]},Roll={l.Rotation[2]})\r\n");
                sb.Append($"\t\t\tTag=\"RL_{l.Name}\"\r\n");
                sb.Append($"\t\tEnd Actor\r\n");
            }
            return sb.ToString();
        }

        // Core shows raw FName numbers (one higher than UE3/UDK): LightingChannels' Unnamed_7 is UDK's Unnamed_6.
        private static string FixName(string name)
        {
            var m = Regex.Match(name, @"^(.*)_([1-9]\d*)$");
            return m.Success ? $"{m.Groups[1].Value}_{int.Parse(m.Groups[2].Value) - 1}" : name;
        }

        private static string? Value(string name, string type, object? value)
        {
            if (value == null)
                return null;
            switch (type)
            {
                case "FloatProperty":
                    return Num(value);
                case "IntProperty":
                    return Convert.ToInt32(value).ToString(CultureInfo.InvariantCulture);
                case "BoolProperty":
                    return Bool(value) ? "True" : "False";
                case "ByteProperty":
                    return value is string || !(value is IConvertible) ? value.ToString() : Convert.ToInt32(value).ToString(CultureInfo.InvariantCulture);
                case "NameProperty":
                    return value.ToString();
                case "StrProperty":
                    return "\"" + value + "\"";
                case "StructProperty":
                    return value is IDictionary d ? Struct(d, name == "LightingChannels") : null;
                default:
                    return null;                                             // objects/arrays: light functions, volumes - not copied
            }
        }

        private static string Struct(IDictionary d, bool bools)
        {
            var parts = new List<string>();
            foreach (DictionaryEntry e in d)
            {
                var key = e.Key.ToString() ?? "";
                if (key.StartsWith("__") || e.Value == null)
                    continue;
                string v;
                if (e.Value is IDictionary inner)
                    v = Struct(inner, false);
                else if (bools)
                    v = Bool(e.Value) ? "True" : "False";
                else if (e.Value is float || e.Value is double)
                    v = Num(e.Value);
                else if (e.Value is string s)
                    v = s;
                else if (e.Value is bool b)
                    v = b ? "True" : "False";
                else if (e.Value is IConvertible)
                    v = Convert.ToInt64(e.Value).ToString(CultureInfo.InvariantCulture);
                else
                    continue;
                parts.Add($"{FixName(key)}={v}");
            }
            return "(" + string.Join(",", parts) + ")";
        }

        private static string Num(object v) => Convert.ToDouble(v).ToString("0.0#####", CultureInfo.InvariantCulture);
        private static bool Bool(object v) => v is bool b ? b : Convert.ToInt32(v) != 0;
        private static float F(IDictionary d, string k) => d.Contains(k) ? Convert.ToSingle(d[k]) : 0f;
        private static int I(IDictionary d, string k) => d.Contains(k) ? Convert.ToInt32(d[k]) : 0;
        private static byte B(IDictionary d, string k) => d.Contains(k) ? Convert.ToByte(d[k]) : (byte)0;

        private static byte[] Guid(IDictionary d)
        {
            var b = new byte[16];
            var i = 0;
            foreach (var k in new[] { "A", "B", "C", "D" })
                BitConverter.GetBytes(d.Contains(k) ? Convert.ToInt32(d[k]) : 0).CopyTo(b, 4 * i++);
            return b;
        }

        private static bool InWorld(UObject obj)
        {
            for (var o = obj.Outer; o != null; o = o.Outer)
                if (o.Class?.Name == "World")
                    return true;
            return false;
        }

        // UE3 FMatrix::Rotator()
        private static int[] MatrixToRotator(float[] m)
        {
            double[] Axis(int r)
            {
                var v = new double[] { m[r * 4], m[r * 4 + 1], m[r * 4 + 2] };
                var len = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);
                return len > 0 ? new[] { v[0] / len, v[1] / len, v[2] / len } : v;
            }
            const double toUnits = 32768.0 / Math.PI;
            var x = Axis(0); var y = Axis(1); var z = Axis(2);
            var pitch = Math.Atan2(x[2], Math.Sqrt(x[0] * x[0] + x[1] * x[1]));
            var yaw = Math.Atan2(x[1], x[0]);
            var sy = new[] { -Math.Sin(yaw), Math.Cos(yaw), 0.0 };
            var roll = Math.Atan2(z[0] * sy[0] + z[1] * sy[1] + z[2] * sy[2], y[0] * sy[0] + y[1] * sy[1] + y[2] * sy[2]);
            return new[] { (int)Math.Round(pitch * toUnits), (int)Math.Round(yaw * toUnits), (int)Math.Round(roll * toUnits) };
        }
    }
}
