using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using RlUpk.Core.Classes.Core;
using RlUpk.Core.Types;

namespace UDKObjectGenerator
{
    // "Finish map": copies Rocket League's own baked lighting into a map that was pasted from this generator's T3D and
    // saved in UDK. RL's cooked maps are Lightmass-built (meshes carry 1D vertex light maps or 2D texture light maps);
    // a pasted map has none, so in game its static scenery gets no light at all. This writes a copy of the saved map with:
    //   - every matching StaticMeshComponent's light map = RL's (UDK 868 layout),
    //   - RL's LightMapTexture2D objects as private exports of the map (RL's are private, so they can't be imported),
    //   - matching light components given RL's LightGuid/LightmapGuid + bHasLightEverBeenBuiltIntoLightMap.
    // Proven on Park_P (new_park12, Nov 2026): every sample/mip byte-identical to RL's, and it renders like RL in game.
    // Python reference implementation: _patch\tools\transplant_lightmaps.py.
    public static class FinishMap
    {
        public sealed class Report
        {
            public int OneD, TwoD, Textures, Lights, Unmatched, NoRlLightMap, Restored;
            public string WorldLook = "";                                      // RL WorldInfo/MapInfo settings copied
            public readonly HashSet<string> RestoredAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> NotPlaced = new List<string>();
            public readonly List<string> Warnings = new List<string>();
        }

        public static Report Run(string rlPackagePath, string t3d, string mapIn, string mapOut)
        {
            if (string.Equals(Path.GetFullPath(mapIn), Path.GetFullPath(mapOut), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Pick a different output file: the saved map is never overwritten.");
            var report = new Report();
            var rl = RlBake.Read(rlPackagePath);
            var pkg = new UdkPackage(File.ReadAllBytes(mapIn));
            var index = T3DIndex(t3d);

            // textures: created on first use
            var texMap = new Dictionary<int, int>();
            int TextureExport(int rlIndex)
            {
                if (rlIndex == 0)
                    return 0;
                if (texMap.TryGetValue(rlIndex, out var ours))
                    return ours;
                if (!rl.Textures.TryGetValue(rlIndex, out var tex))
                    throw new InvalidDataException($"RL light map texture export {rlIndex} not found");
                var cls = pkg.FindImport("Class", "LightMapTexture2D")
                          ?? pkg.AddImport("Core", "Class", pkg.FindImport("Package", "Engine")
                                           ?? throw new InvalidDataException("map has no Engine package import"), "LightMapTexture2D");
                var (data, fixups) = TextureBytes(pkg, tex, report);
                ours = pkg.AddExport(cls, pkg.NameIndex(tex.Name), tex.Number, 0x0007000000000000UL, data, fixups);
                texMap[rlIndex] = ours;
                report.Textures++;
                return ours;
            }

            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usedGuids = new HashSet<string>();
            for (var idx = 1; idx <= pkg.Exports.Count; idx++)
            {
                if (pkg.ClassName(idx) != "StaticMeshComponent")
                    continue;
                var key = OurKey(pkg, idx);
                if (key == null || !index.TryGetValue(key, out var refs))
                {
                    report.Unmatched++;
                    continue;
                }
                if (refs.Count != 1)
                    throw new InvalidDataException($"{pkg.ObjPath(idx)}: {refs.Count} generated components share one placement");
                var found = CorePaths(refs[0].Ref, rl.PackageName).Where(rl.Components.ContainsKey).ToList();
                if (found.Count != 1)
                    throw new InvalidDataException($"{refs[0].Ref}: expected one RL component, found {found.Count}");
                var lods = rl.Components[found[0]];

                // asset references the paste dropped (UDK's dummy package lacked them) come back from the generated T3D
                var e = pkg.Exports[idx - 1];
                UdkLod.Read(pkg, e.Offset, e.Size, out var propsEnd, out _);   // also refuses a map that already has light maps
                var data = pkg.Data(idx);
                var props = data.Take(propsEnd - e.Offset).ToArray();
                var restored = RestoreReferences(pkg, ref props, refs[0].Block, report);

                if (lods.Any(l => l != null && l.Type != 0))
                {
                    used.Add(found[0]);
                    pkg.Replace(idx, ComponentWithLightMaps(pkg, idx, lods, TextureExport, props));
                    foreach (var l in lods.Where(l => l != null && l.Type != 0))
                    {
                        if (l.Type == 1) report.OneD++; else report.TwoD++;
                        foreach (var g in l.Guids) usedGuids.Add(Convert.ToHexString(g));
                    }
                }
                else
                {
                    report.NoRlLightMap++;
                    if (restored > 0)
                        pkg.Replace(idx, (props.Concat(data.Skip(propsEnd - e.Offset)).ToArray(), new List<(int, int)>()));
                }
            }
            report.NotPlaced.AddRange(rl.Components.Where(c => c.Value.Any(l => l != null && l.Type != 0) && !used.Contains(c.Key))
                                                  .Select(c => c.Key));
            MatchLights(pkg, rl, usedGuids, report);
            RlWorldLook.Apply(pkg, rl, report);

            File.WriteAllBytes(mapOut, pkg.Write());
            return report;
        }

        // ------------------------------------------------------------------------------------------- lights
        // RL's lights that the placed light maps were built with get their GUIDs onto the map's matching light:
        // one with the same LightmapGuid (pasted from Generate's lights) first, else same class + colour, nearest.
        private static void MatchLights(UdkPackage pkg, RlBake rl, HashSet<string> usedGuids, Report report)
        {
            var ours = new List<(int Idx, string Class, byte[] Color, byte[]? LightmapGuid, float[] Location)>();
            for (var idx = 1; idx <= pkg.Exports.Count; idx++)
            {
                var cls = pkg.ClassName(idx);
                if (!cls.EndsWith("LightComponent") || pkg.Exports[idx - 1].Outer <= 0)
                    continue;
                var data = pkg.Data(idx);
                Dictionary<string, PropInfo> props;
                try { props = Props.Read(pkg, data, Props.Start(pkg, data), out _); }
                catch (InvalidDataException) { continue; }
                var color = props.TryGetValue("LightColor", out var c) ? data.AsSpan(c.ValuePos, 3).ToArray() : new byte[] { 255, 255, 255 };
                var lmg = props.TryGetValue("LightmapGuid", out var g) && g.Size == 16 ? data.AsSpan(g.ValuePos, 16).ToArray() : null;
                var a = pkg.Data(pkg.Exports[idx - 1].Outer);
                var loc = new float[3];
                try
                {
                    var ap = Props.Read(pkg, a, Props.Start(pkg, a), out _);
                    if (ap.TryGetValue("Location", out var l))
                        loc = new[] { BitConverter.ToSingle(a, l.ValuePos), BitConverter.ToSingle(a, l.ValuePos + 4), BitConverter.ToSingle(a, l.ValuePos + 8) };
                }
                catch (InvalidDataException) { }
                ours.Add((idx, cls, color, lmg, loc));
            }
            var taken = new HashSet<int>();
            var missing = new List<string>();
            // every RL light pasted from Generate: same LightmapGuid, else same class + colour at its place (< 64 uu);
            // for the lights the bake used, a same-colour light anywhere if it's the only one
            foreach (var light in rl.Lights)
            {
                var inBake = light.LightmapGuid != null && usedGuids.Contains(Convert.ToHexString(light.LightmapGuid));
                double Dist((int Idx, string Class, byte[] Color, byte[]? LightmapGuid, float[] Location) o) =>
                    Math.Sqrt(Enumerable.Range(0, 3).Sum(k => Math.Pow(o.Location[k] - light.Location[k], 2)));
                var sameClass = ours.Where(o => !taken.Contains(o.Idx) && o.Class == light.ComponentClass).ToList();
                var pick = light.LightmapGuid == null ? null
                    : sameClass.Where(o => o.LightmapGuid != null && o.LightmapGuid.SequenceEqual(light.LightmapGuid)).Select(o => (int?)o.Idx).FirstOrDefault();
                if (pick == null)
                {
                    var byColour = sameClass.Where(o => o.Color.SequenceEqual(light.Color)).OrderBy(Dist).ToList();
                    if (byColour.Count > 0 && (Dist(byColour[0]) < 64 || (inBake && byColour.Count == 1)))
                        pick = byColour[0].Idx;
                }
                if (pick == null)
                {
                    if (inBake)
                        missing.Add($"{light.ActorClass} at {light.Location[0]:0},{light.Location[1]:0},{light.Location[2]:0}");
                    continue;
                }
                taken.Add(pick.Value);
                var data = pkg.Data(pick.Value);
                var props = Props.Read(pkg, data, Props.Start(pkg, data), out var noneAt);
                if (light.LightmapGuid != null)
                {
                    if (!props.TryGetValue("LightGuid", out var lg) || !props.TryGetValue("LightmapGuid", out var lmgp) || lg.Size != 16 || lmgp.Size != 16)
                    {
                        report.Warnings.Add($"{pkg.ObjPath(pick.Value)} has no saved light GUIDs; left as it is");
                        continue;
                    }
                    light.LightGuid?.CopyTo(data, lg.ValuePos);
                    light.LightmapGuid.CopyTo(data, lmgp.ValuePos);
                }
                // UDK saves pasted lights as unbuilt (bPrecomputedLightingIsValid=False); RL's are valid. An unbuilt sun
                // casts no car/ball shadow in game (Park: the shadow came back once the lights were built).
                if (props.TryGetValue("bPrecomputedLightingIsValid", out var valid) && valid.Type == "BoolProperty")
                    data[valid.ValuePos] = 1;
                if (light.EverBuilt && !props.ContainsKey("bHasLightEverBeenBuiltIntoLightMap"))
                {
                    var tag = new Bytes();
                    tag.I32(pkg.NameIndex("bHasLightEverBeenBuiltIntoLightMap")).I32(0).I32(pkg.NameIndex("BoolProperty")).I32(0).I32(0).I32(0).U8(1);
                    data = data.Take(noneAt).Concat(tag.ToArray()).Concat(data.Skip(noneAt)).ToArray();
                }
                pkg.Replace(pick.Value, (data, new List<(int, int)>()));
                report.Lights++;
            }
            if (missing.Count > 0)
                report.Warnings.Add($"{missing.Count} of RL's baked lights have no matching light in your map ({string.Join("; ", missing)}). " +
                                    "The bake only lights the map's meshes; without these lights the cars and ball stay dark. Generate with \"Lights\" " +
                                    "selected (or nothing selected), paste into your map, save, and run Finish map again.");
        }

        // ------------------------------------------------------------------------------------------- dropped references
        // (not InvisiTekMaterials: UDK's StaticMeshComponent has no such property, so a paste never keeps it; that's
        //  what Generate's "Use invisitek materials" option works around)
        private static readonly Regex ObjRefLine = new Regex(
            @"^\s*(?<name>Materials|PhysMaterialOverride)(\((?<i>\d+)\))?=(?<cls>\w+)'(?<path>[^']+)'\s*$",
            RegexOptions.Multiline | RegexOptions.IgnoreCase);

        // For each Materials(i) / PhysMaterialOverride the T3D sets but the saved component lacks (None or missing),
        // add the asset's import chain and set it. Returns how many were restored.
        private static int RestoreReferences(UdkPackage pkg, ref byte[] props, string block, Report report)
        {
            var start = block.IndexOf("begin object", StringComparison.OrdinalIgnoreCase);
            var stop = block.IndexOf("End Object", Math.Max(0, start), StringComparison.OrdinalIgnoreCase);
            if (start < 0 || stop < 0)
                return 0;
            var restored = 0;
            var stream = Props.Start(pkg, props);                              // edits below only touch what follows it
            foreach (Match m in ObjRefLine.Matches(block.Substring(start, stop - start)))
            {
                var name = m.Groups["name"].Value;
                var isArray = !name.Equals("PhysMaterialOverride", StringComparison.OrdinalIgnoreCase);
                var index = m.Groups["i"].Success ? int.Parse(m.Groups["i"].Value) : 0;
                var path = m.Groups["path"].Value;
                var current = Props.Read(pkg, props, stream, out var noneAt);
                var have = current.FirstOrDefault(kv => kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (have.Value != null)
                {
                    var p = have.Value;
                    if (!isArray)
                    {
                        if (BitConverter.ToInt32(props, p.ValuePos) != 0)
                            continue;
                        BitConverter.GetBytes(pkg.EnsureImport(path, m.Groups["cls"].Value)).CopyTo(props, p.ValuePos);
                    }
                    else
                    {
                        var count = BitConverter.ToInt32(props, p.ValuePos);
                        if (index < count)
                        {
                            if (BitConverter.ToInt32(props, p.ValuePos + 4 + 4 * index) != 0)
                                continue;
                            BitConverter.GetBytes(pkg.EnsureImport(path, m.Groups["cls"].Value)).CopyTo(props, p.ValuePos + 4 + 4 * index);
                        }
                        else
                        {
                            var grow = new byte[4 * (index + 1 - count)];
                            BitConverter.GetBytes(pkg.EnsureImport(path, m.Groups["cls"].Value)).CopyTo(grow, grow.Length - 4);
                            var insertAt = p.ValuePos + 4 + 4 * count;
                            props = props.Take(insertAt).Concat(grow).Concat(props.Skip(insertAt)).ToArray();
                            BitConverter.GetBytes(4 + 4 * (index + 1)).CopyTo(props, p.TagPos + 16);
                            BitConverter.GetBytes(index + 1).CopyTo(props, p.ValuePos);
                        }
                    }
                }
                else
                {
                    var tag = new Bytes().I32(pkg.NameIndex(name)).I32(0);
                    var target = pkg.EnsureImport(path, m.Groups["cls"].Value);
                    if (isArray)
                    {
                        tag.I32(pkg.NameIndex("ArrayProperty")).I32(0).I32(4 + 4 * (index + 1)).I32(0).I32(index + 1);
                        for (var k = 0; k <= index; k++)
                            tag.I32(k == index ? target : 0);
                    }
                    else
                        tag.I32(pkg.NameIndex("ObjectProperty")).I32(0).I32(4).I32(0).I32(target);
                    props = props.Take(noneAt).Concat(tag.ToArray()).Concat(props.Skip(noneAt)).ToArray();
                }
                restored++;
                report.Restored++;
                report.RestoredAssets.Add(path);
            }
            return restored;
        }

        // ------------------------------------------------------------------------------------------- component data
        private static (byte[], List<(int, int)>) ComponentWithLightMaps(UdkPackage pkg, int idx, List<RlLightMap?> rlLods, Func<int, int> texture, byte[] props)
        {
            var e = pkg.Exports[idx - 1];
            var file = pkg.File;
            var ours = UdkLod.Read(pkg, e.Offset, e.Size, out _, out var end);
            if (end != e.Offset + e.Size)
                throw new InvalidDataException($"{pkg.ObjPath(idx)}: LOD data doesn't end at the object's end");
            var output = new Bytes();
            var fixups = new List<(int, int)>();
            output.Raw(props);                                                  // tagged properties (references restored)
            var n = Math.Max(ours.Count, rlLods.Count);
            output.I32(n);
            for (var i = 0; i < n; i++)
            {
                var our = i < ours.Count ? ours[i] : null;
                var rl = i < rlLods.Count ? rlLods[i] : null;
                if (our != null)
                {
                    if (our.LightMapType != 0)
                        throw new InvalidDataException("this map already has light maps (finished already?); use the map as saved after the paste");
                    output.Raw(file.AsSpan(our.Start, our.LightMapStart - our.Start));       // shadow map arrays
                }
                else
                    output.I32(0).I32(0);
                if (rl != null && rl.Type != 0)
                    WriteLightMap(output, fixups, rl, idx, texture);
                else
                    output.U32(0);
                if (our != null)
                    output.Raw(file.AsSpan(our.LightMapStart + 4, our.End - our.LightMapStart - 4));  // vertex colours + painted vertices
                else
                    output.U8(0).I32(0);
            }
            return (output.ToArray(), fixups);
        }

        private static void WriteLightMap(Bytes o, List<(int, int)> fixups, RlLightMap lm, int owner, Func<int, int> texture)
        {
            o.U32(lm.Type).I32(lm.Guids.Count);
            foreach (var g in lm.Guids)
                o.Raw(g);
            if (lm.Type == 1)
            {
                o.I32(owner);
                o.U32(0).I32(lm.DirCount).I32(lm.DirData.Length);
                fixups.Add((o.Length, o.Length + 4));
                o.I32(0).Raw(lm.DirData);
                foreach (var f in lm.Scale)
                    o.F32(f);
                o.U32(0).I32(0).I32(0);                                    // RL keeps no simple samples
                fixups.Add((o.Length, o.Length + 4));
                o.I32(0);
            }
            else
            {
                for (var t = 0; t < 3; t++)
                {
                    o.I32(texture(lm.Textures[t]));
                    o.F32(lm.Scale[3 * t]).F32(lm.Scale[3 * t + 1]).F32(lm.Scale[3 * t + 2]);
                }
                o.F32(lm.CoordScale[0]).F32(lm.CoordScale[1]).F32(lm.CoordBias[0]).F32(lm.CoordBias[1]);
            }
        }

        // ------------------------------------------------------------------------------------------- textures
        private static readonly Dictionary<string, string> EnumOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Format"] = "EPixelFormat", ["LODGroup"] = "TextureGroup", ["CompressionSettings"] = "TextureCompressionSettings",
            ["Filter"] = "TextureFilter", ["AddressX"] = "TextureAddress", ["AddressY"] = "TextureAddress",
        };

        // The exact form UDK writes a light map texture in (its own bakes as the template), filled with RL's data.
        private static (byte[], List<(int, int)>) TextureBytes(UdkPackage pkg, RlTexture tex, Report report)
        {
            var o = new Bytes();
            var fixups = new List<(int, int)>();
            o.I32(-1);                                                      // NetIndex
            foreach (var (name, type, value) in tex.Props)
            {
                switch (type)
                {
                    case "IntProperty":
                        o.I32(pkg.NameIndex(name)).I32(0).I32(pkg.NameIndex(type)).I32(0).I32(4).I32(0).I32(Convert.ToInt32(value));
                        break;
                    case "FloatProperty":
                        o.I32(pkg.NameIndex(name)).I32(0).I32(pkg.NameIndex(type)).I32(0).I32(4).I32(0).F32(Convert.ToSingle(value));
                        break;
                    case "BoolProperty":
                        o.I32(pkg.NameIndex(name)).I32(0).I32(pkg.NameIndex(type)).I32(0).I32(0).I32(0)
                         .U8((byte)(Convert.ToBoolean(value is byte b ? b != 0 : value) ? 1 : 0));
                        break;
                    case "ByteProperty" when EnumOf.TryGetValue(name, out var enumName):
                        o.I32(pkg.NameIndex(name)).I32(0).I32(pkg.NameIndex(type)).I32(0).I32(8).I32(0)
                         .I32(pkg.NameIndex(enumName)).I32(0).I32(pkg.NameIndex(value.ToString()!)).I32(0);
                        break;
                    default:
                        report.Warnings.Add($"light map texture {tex.Name}: property {name} ({type}) not copied");
                        break;
                }
            }
            o.I32(pkg.NameIndex("None")).I32(0);
            void Bulk(int count, byte[] payload)
            {
                o.U32(0).I32(count).I32(payload.Length);
                fixups.Add((o.Length, o.Length + 4));
                o.I32(0).Raw(payload);
            }
            Bulk(0, Array.Empty<byte>());                                   // SourceArt
            o.I32(tex.Mips.Count);
            foreach (var (count, data, sizeX, sizeY) in tex.Mips)
            {
                Bulk(count, data);
                o.I32(sizeX).I32(sizeY);
            }
            o.Raw(tex.Guid);                                                // TextureFileCacheGuid
            o.I32(0).I32(0).I32(0);
            Bulk(0, Array.Empty<byte>());
            o.I32(0).U32(0);                                                // last array count, LightmapFlags (NeverStream)
            return (o.ToArray(), fixups);
        }

        // ------------------------------------------------------------------------------------------- matching
        private static readonly Regex ActorBlock = new Regex(@"Begin Actor.*?End Actor", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        private static readonly Regex RefLine = new Regex(@"// Reference: StaticMeshComponent'([^']+)'");
        private static readonly Regex MeshLine = new Regex(@"StaticMesh=StaticMesh'([^']+)'");
        private static readonly Regex LocLine = new Regex(@"\n\s*Location=\(X=([-\d.eE]+),Y=([-\d.eE]+),Z=([-\d.eE]+)\)");
        private static readonly Regex RotLine = new Regex(@"\n\s*Rotation=\(Pitch=(-?\d+),Yaw=(-?\d+),Roll=(-?\d+)\)");
        private static readonly Regex ScaleLine = new Regex(@"\n\s*DrawScale3D=\(X=([-\d.eE]+),Y=([-\d.eE]+),Z=([-\d.eE]+)\)");
        private static readonly Regex DrawScaleLine = new Regex(@"\n\s*DrawScale=([-\d.eE]+)");

        private static Dictionary<string, List<(string Ref, string Block)>> T3DIndex(string t3d)
        {
            var result = new Dictionary<string, List<(string Ref, string Block)>>();
            foreach (Match block in ActorBlock.Matches(t3d))
            {
                var text = block.Value;
                var r = RefLine.Match(text);
                var m = MeshLine.Match(text);
                if (!r.Success || !m.Success)
                    continue;
                var actor = text.Substring(Math.Max(0, text.LastIndexOf("End Object", StringComparison.OrdinalIgnoreCase)));
                float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);
                var loc = LocLine.Match(actor);
                var rot = RotLine.Match(actor);
                var s3 = ScaleLine.Match(actor);
                var ds = DrawScaleLine.Match(actor);
                var key = PlacementKey(m.Groups[1].Value,
                    loc.Success ? new[] { F(loc.Groups[1].Value), F(loc.Groups[2].Value), F(loc.Groups[3].Value) } : new float[3],
                    rot.Success ? new[] { int.Parse(rot.Groups[1].Value), int.Parse(rot.Groups[2].Value), int.Parse(rot.Groups[3].Value) } : new int[3],
                    s3.Success ? new[] { F(s3.Groups[1].Value), F(s3.Groups[2].Value), F(s3.Groups[3].Value) } : new[] { 1f, 1f, 1f },
                    ds.Success ? F(ds.Groups[1].Value) : 1f);
                if (!result.TryGetValue(key, out var list))
                    result[key] = list = new List<(string, string)>();
                list.Add((r.Groups[1].Value, text));
            }
            return result;
        }

        private static string PlacementKey(string mesh, float[] xyz, int[] pyr, float[] scale, float drawScale)
        {
            var sb = new StringBuilder(mesh.Split('.').Last().ToLowerInvariant());
            foreach (var v in xyz) sb.Append('|').Append(Math.Round((double)v).ToString(CultureInfo.InvariantCulture));
            foreach (var v in pyr) sb.Append('|').Append(v & 0xFFFF);
            foreach (var v in scale) sb.Append('|').Append(Math.Round((double)v * drawScale, 3).ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static string? OurKey(UdkPackage pkg, int idx)
        {
            var data = pkg.Data(idx);
            var props = Props.Read(pkg, data, Props.Start(pkg, data), out _);
            if (!props.TryGetValue("StaticMesh", out var mesh))
                return null;
            var meshPath = pkg.ObjPath(BitConverter.ToInt32(data, mesh.ValuePos));
            var outer = pkg.Exports[idx - 1].Outer;
            if (outer <= 0)
                return null;
            var a = pkg.Data(outer);
            var ap = Props.Read(pkg, a, Props.Start(pkg, a), out _);
            float[] Vec(string n, float[] d) => ap.TryGetValue(n, out var p)
                ? new[] { BitConverter.ToSingle(a, p.ValuePos), BitConverter.ToSingle(a, p.ValuePos + 4), BitConverter.ToSingle(a, p.ValuePos + 8) } : d;
            var rot = ap.TryGetValue("Rotation", out var r)
                ? new[] { BitConverter.ToInt32(a, r.ValuePos), BitConverter.ToInt32(a, r.ValuePos + 4), BitConverter.ToInt32(a, r.ValuePos + 8) } : new int[3];
            var ds = ap.TryGetValue("DrawScale", out var d) ? BitConverter.ToSingle(a, d.ValuePos) : 1f;
            return PlacementKey(meshPath, Vec("Location", new float[3]), rot, Vec("DrawScale3D", new[] { 1f, 1f, 1f }), ds);
        }

        // UELib/T3D object path -> RLUpkSuite Core's display: Core shows the raw FName number (one higher), and UELib
        // also prints raw number 1 as no suffix (DynamicMeshActor_TA = Core DynamicMeshActor_TA_1).
        private static IEnumerable<string> CorePaths(string t3dRef, string package)
        {
            var paths = new List<string> { package };
            foreach (var seg in t3dRef.Split('.'))
            {
                var m = Regex.Match(seg, @"^(.*)_(0|[1-9]\d*)$");
                var options = m.Success
                    ? new[] { $"{m.Groups[1].Value}_{int.Parse(m.Groups[2].Value) + 1}" }
                    : new[] { seg, seg + "_1" };
                paths = paths.SelectMany(p => options.Select(o => p + "." + o)).ToList();
            }
            return paths;
        }
    }

    // ===================================================================================== Rocket League side (Core)
    internal sealed class RlLightMap
    {
        public uint Type;
        public readonly List<byte[]> Guids = new List<byte[]>();
        public int DirCount;
        public byte[] DirData = Array.Empty<byte>();
        public readonly float[] Scale = new float[9];
        public readonly int[] Textures = new int[3];
        public readonly float[] CoordScale = new float[2];
        public readonly float[] CoordBias = new float[2];
    }

    internal sealed class RlTexture
    {
        public string Name = "";
        public int Number;
        public readonly List<(string Name, string Type, object Value)> Props = new List<(string, string, object)>();
        public readonly List<(int Count, byte[] Data, int SizeX, int SizeY)> Mips = new List<(int, byte[], int, int)>();
        public byte[] Guid = new byte[16];
    }

    internal sealed class RlBake
    {
        public string PackageName = "";
        public readonly Dictionary<string, List<RlLightMap?>> Components = new Dictionary<string, List<RlLightMap?>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<int, RlTexture> Textures = new Dictionary<int, RlTexture>();
        public readonly List<RlLightInfo> Lights = new List<RlLightInfo>();
        public List<RlTag>? WorldInfo, MapInfo;                                // tagged properties, names as strings

        public static RlBake Read(string path)
        {
            var bake = new RlBake();
            var console = Console.Out;
            Console.SetOut(TextWriter.Null);                                // Core logs every package it touches
            try
            {
                var keys = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "keys.txt");
                var cooked = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
                var package = PaintedVertexColors.CreateLoader(keys, cooked).LoadPackage(path, Path.GetFileNameWithoutExtension(path))
                              ?? throw new InvalidDataException($"could not load {path}");
                bake.PackageName = package.PackageName;
                var stream = package.PackageStream;
                byte[] Raw(int i)
                {
                    var e = package.ExportTable[i];
                    var buffer = new byte[e.SerialSize];
                    stream.Position = e.SerialOffset;
                    stream.ReadExactly(buffer);
                    return buffer;
                }
                var nameCount = package.NameTable.Count;
                string? RlName(int idx) => idx >= 0 && idx < nameCount ? package.GetName(new FName(idx, 0)) : null;
                for (var i = 0; i < package.ExportTable.Count; i++)
                {
                    var export = package.ExportTable[i];
                    var obj = export.Object;
                    var cls = obj?.Class?.Name ?? "";
                    if (export.SerialSize <= 0 || obj == null)
                        continue;
                    if (cls == "WorldInfo" && bake.WorldInfo == null && package.GetFullName(export).Contains(".PersistentLevel."))
                        bake.WorldInfo = RlTags.Find(Raw(i), RlName);
                    else if (cls == "MapInfo_TA" && bake.MapInfo == null && package.GetFullName(export).Contains(".WorldInfo"))
                        bake.MapInfo = RlTags.Find(Raw(i), RlName);
                    else if (cls == "StaticMeshComponent")
                    {
                        var lods = RlLod.Parse(Raw(i));
                        if (lods != null)
                            bake.Components[package.GetFullName(export)] = lods;
                    }
                    else if (cls == "LightMapTexture2D")
                    {
                        var tex = RlLod.ParseTexture(Raw(i));
                        if (tex == null)
                            continue;
                        obj.Deserialize();
                        tex.Name = package.GetName(new FName(obj._FName.NameIndex, 0));
                        tex.Number = obj._FName.InstanceNumber;
                        foreach (var p in obj.ScriptProperties)
                            tex.Props.Add((p.Name, p.Type.ToString(), p.Value!));
                        bake.Textures[i + 1] = tex;
                    }
                }
                bake.Lights.AddRange(RlLights.Read(package));
            }
            finally
            {
                Console.SetOut(console);
            }
            return bake;
        }

        private static byte[] Guid(IDictionary d)
        {
            var b = new byte[16];
            var i = 0;
            foreach (var k in new[] { "A", "B", "C", "D" })
                BitConverter.GetBytes(d.Contains(k) ? Convert.ToInt32(d[k]) : 0).CopyTo(b, 4 * i++);
            return b;
        }
    }

    // RL (licensee 34) LODData / texture layouts. Bulk data there has no OffsetInFile field (Flags, Count, Size, data).
    // We can't walk RL's tagged properties without its name table, so the LODData start is found by trying every offset
    // and keeping the one whose parse ends exactly at the object's last byte.
    internal static class RlLod
    {
        public static List<RlLightMap?>? Parse(byte[] b)
        {
            List<RlLightMap?>? empty = null;
            for (var start = b.Length - 4; start >= 16; start--)
            {
                if (!TryParse(b, start, out var lods, out var end) || end != b.Length)
                    continue;
                if (lods.Count > 0)
                    return lods;
                empty ??= lods;
            }
            return empty;
        }

        private static bool TryParse(byte[] b, int p, out List<RlLightMap?> lods, out int end)
        {
            lods = new List<RlLightMap?>();
            end = p;
            int n = b.Length;
            bool Has(int k) => p + k <= n;
            int I32() { var v = BitConverter.ToInt32(b, p); p += 4; return v; }
            bool F(int count, float[] into, int at)
            {
                if (!Has(4 * count)) return false;
                for (var i = 0; i < count; i++)
                {
                    var f = BitConverter.ToSingle(b, p); p += 4;
                    if (!float.IsFinite(f) || Math.Abs(f) > 1e6f) return false;
                    into[at + i] = f;
                }
                return true;
            }
            if (!Has(4)) return false;
            var lodCount = I32();
            if (lodCount < 0 || lodCount > 4) return false;
            for (var l = 0; l < lodCount; l++)
            {
                for (var arr = 0; arr < 2; arr++)
                {
                    if (!Has(4)) return false;
                    var c = I32();
                    if (c != 0) return false;                               // RL cooks carry no shadow maps here
                }
                if (!Has(4)) return false;
                var type = (uint)I32();
                RlLightMap? lm = null;
                if (type == 1 || type == 2)
                {
                    lm = new RlLightMap { Type = type };
                    if (!Has(4)) return false;
                    var guids = I32();
                    if (guids < 0 || guids > 16 || !Has(16 * guids)) return false;
                    for (var g = 0; g < guids; g++) { lm.Guids.Add(b.AsSpan(p, 16).ToArray()); p += 16; }
                    if (type == 1)
                    {
                        if (!Has(16)) return false;
                        p += 4;                                             // owner
                        p += 4;                                             // flags
                        var count = I32(); var size = I32();
                        if (count < 0 || size < 0 || !Has(size)) return false;
                        lm.DirCount = count; lm.DirData = b.AsSpan(p, size).ToArray(); p += size;
                        if (!F(9, lm.Scale, 0)) return false;
                        if (!Has(12)) return false;
                        p += 4; var sc = I32(); var ss = I32();
                        if (sc != 0 || ss != 0) return false;
                    }
                    else
                    {
                        for (var t = 0; t < 3; t++)
                        {
                            if (!Has(4)) return false;
                            lm.Textures[t] = I32();
                            if (!F(3, lm.Scale, 3 * t)) return false;
                        }
                        if (!F(2, lm.CoordScale, 0) || !F(2, lm.CoordBias, 0)) return false;
                    }
                }
                else if (type != 0) return false;
                if (!Has(1)) return false;
                var load = b[p++];
                if (load > 1) return false;
                if (load == 1)
                {
                    if (!Has(8)) return false;
                    var stride = I32(); var nv = I32();
                    if (stride != 4 || nv < 0) return false;
                    if (nv > 0)
                    {
                        if (!Has(8)) return false;
                        var es = I32(); var cnt = I32();
                        if (es != 4 || cnt != nv || !Has(4 * cnt)) return false;
                        p += 4 * cnt;
                    }
                }
                if (!Has(4) || I32() != 0) return false;                    // RL drops painted-vertex records
                lods.Add(lm);
            }
            end = p;
            return true;
        }

        // RL LightMapTexture2D: tagged props, SourceArt (Flags, 0, 0), mip count, mips (Flags, Count, Size, data, SizeX,
        // SizeY), TextureFileCacheGuid, RL tail. Found by walking the mip chain from each candidate SourceArt header.
        public static RlTexture? ParseTexture(byte[] b)
        {
            for (var s = 4; s + 32 <= b.Length; s++)
            {
                if (BitConverter.ToInt32(b, s + 4) != 0 || BitConverter.ToInt32(b, s + 8) != 0)
                    continue;
                var mips = BitConverter.ToInt32(b, s + 12);
                if (mips < 1 || mips > 16)
                    continue;
                var tex = new RlTexture();
                var p = s + 16;
                var ok = true;
                for (var m = 0; m < mips && ok; m++)
                {
                    if (p + 12 > b.Length) { ok = false; break; }
                    var count = BitConverter.ToInt32(b, p + 4); var size = BitConverter.ToInt32(b, p + 8);
                    if (count <= 0 || size != count || p + 12 + size + 8 > b.Length) { ok = false; break; }
                    var data = b.AsSpan(p + 12, size).ToArray();
                    p += 12 + size;
                    tex.Mips.Add((count, data, BitConverter.ToInt32(b, p), BitConverter.ToInt32(b, p + 4)));
                    p += 8;
                }
                if (!ok || p + 16 > b.Length)
                    continue;
                tex.Guid = b.AsSpan(p, 16).ToArray();
                return tex;
            }
            return null;
        }
    }

    // ===================================================================================== UDK 868 package
    internal sealed class Bytes
    {
        private readonly MemoryStream ms = new MemoryStream();
        public int Length => (int)ms.Length;
        public Bytes I32(int v) { ms.Write(BitConverter.GetBytes(v)); return this; }
        public Bytes U32(uint v) { ms.Write(BitConverter.GetBytes(v)); return this; }
        public Bytes F32(float v) { ms.Write(BitConverter.GetBytes(v)); return this; }
        public Bytes U8(byte v) { ms.WriteByte(v); return this; }
        public Bytes Raw(ReadOnlySpan<byte> v) { ms.Write(v); return this; }
        public byte[] ToArray() => ms.ToArray();
    }

    internal sealed class UdkExport
    {
        public byte[] Raw = Array.Empty<byte>();                    // export table entry
        public int Class => BitConverter.ToInt32(Raw, 0);
        public int Outer => BitConverter.ToInt32(Raw, 8);
        public int NameIdx => BitConverter.ToInt32(Raw, 12);
        public int NameNum => BitConverter.ToInt32(Raw, 16);
        public int Size => BitConverter.ToInt32(Raw, 32);
        public int Offset => BitConverter.ToInt32(Raw, 36);
    }

    // Reads and rewrites an uncompressed UDK 868 / licensee 0 package whose layout is the simple one UDK saves maps in:
    // summary, names, imports, exports, depends, then all object data back to back (no thumbnails, no import/export guids).
    internal sealed class UdkPackage
    {
        public readonly byte[] File;
        public readonly List<string> Names = new List<string>();
        public readonly List<byte[]> Imports = new List<byte[]>();
        public readonly List<UdkExport> Exports = new List<UdkExport>();
        private readonly Dictionary<string, int> nameIndex = new Dictionary<string, int>();
        private readonly List<string> newNames = new List<string>();
        private readonly List<byte[]> newImports = new List<byte[]>();
        private readonly List<UdkExport> newExports = new List<UdkExport>();
        private readonly Dictionary<int, (byte[] Data, List<(int Field, int Data)> Fixups)> replaced = new Dictionary<int, (byte[], List<(int, int)>)>();
        private readonly Dictionary<string, int> field = new Dictionary<string, int>();
        private readonly int importOff, exportOff, dependsOff, totalHeader;
        private readonly ulong nameFlags;

        public UdkPackage(byte[] file)
        {
            File = file;
            int I(int at) => BitConverter.ToInt32(file, at);
            if (BitConverter.ToUInt32(file, 0) != 0x9E2A83C1 || (BitConverter.ToUInt32(file, 4) & 0xFFFF) != 868 || BitConverter.ToUInt32(file, 4) >> 16 != 0)
                throw new InvalidDataException("not a UDK 868 package");
            var p = 16 + I(12);                                             // after FolderName
            foreach (var k in new[] { "flags", "name_count", "name_off", "export_count", "export_off", "import_count", "import_off",
                                      "depends_off", "ieguids_off", "iguids_count", "eguids_count", "thumb_off" })
            {
                field[k] = p;
                p += 4;
            }
            p += 16;
            var gens = I(p);
            field["last_gen"] = p + 4 + 12 * (gens - 1);
            p += 4 + 12 * gens + 12;
            if (I(p) != 0)
                throw new InvalidDataException("compressed packages are not supported (save the map uncompressed)");
            totalHeader = I(8);
            importOff = I(field["import_off"]);
            exportOff = I(field["export_off"]);
            dependsOff = I(field["depends_off"]);
            if (I(field["iguids_count"]) != 0 || I(field["eguids_count"]) != 0 || I(field["thumb_off"]) != 0 || I(field["ieguids_off"]) != totalHeader)
                throw new InvalidDataException("unexpected package layout (thumbnails or import/export guids)");
            p = I(field["name_off"]);
            for (var i = 0; i < I(field["name_count"]); i++)
            {
                var len = I(p);
                if (len <= 0)
                    throw new InvalidDataException("unicode names are not supported");
                var name = Encoding.Latin1.GetString(file, p + 4, len - 1);
                nameIndex.TryAdd(name, Names.Count);
                Names.Add(name);
                p += 4 + len + 8;
            }
            if (p != importOff)
                throw new InvalidDataException("name table size mismatch");
            nameFlags = BitConverter.ToUInt64(file, importOff - 8);
            for (var i = 0; i < I(field["import_count"]); i++)
                Imports.Add(file.AsSpan(importOff + 28 * i, 28).ToArray());
            p = exportOff;
            for (var i = 0; i < I(field["export_count"]); i++)
            {
                var len = 68 + 4 * I(p + 44);
                Exports.Add(new UdkExport { Raw = file.AsSpan(p, len).ToArray() });
                p += len;
            }
            if (p != dependsOff)
                throw new InvalidDataException("export table size mismatch");
            var pos = totalHeader;
            foreach (var e in Exports.Where(e => e.Size > 0).OrderBy(e => e.Offset))
            {
                if (e.Offset != pos)
                    throw new InvalidDataException("object data is not contiguous");
                pos += e.Size;
            }
            if (pos != file.Length)
                throw new InvalidDataException("trailing data after the objects");
        }

        public string Name(int idx, int num) => NameAt(idx) + (num > 0 ? "_" + (num - 1) : "");

        public string ObjPath(int i)
        {
            var parts = new List<string>();
            while (i != 0)
            {
                if (i < 0)
                {
                    var raw = ImportRaw(-i - 1);
                    parts.Add(Name(BitConverter.ToInt32(raw, 20), BitConverter.ToInt32(raw, 24)));
                    i = BitConverter.ToInt32(raw, 16);
                }
                else
                {
                    var e = Exports[i - 1];
                    parts.Add(Name(e.NameIdx, e.NameNum));
                    i = e.Outer;
                }
            }
            parts.Reverse();
            return string.Join(".", parts);
        }

        public string ClassName(int i)
        {
            var c = Exports[i - 1].Class;
            if (c < 0)
            {
                var raw = Imports[-c - 1];
                return Name(BitConverter.ToInt32(raw, 20), BitConverter.ToInt32(raw, 24));
            }
            return c == 0 ? "Class" : Name(Exports[c - 1].NameIdx, Exports[c - 1].NameNum);
        }

        public byte[] Data(int i)
        {
            var e = Exports[i - 1];
            return File.AsSpan(e.Offset, e.Size).ToArray();
        }

        public int NameIndex(string s)
        {
            if (!nameIndex.TryGetValue(s, out var i))
            {
                i = Names.Count + newNames.Count;
                nameIndex[s] = i;
                newNames.Add(s);
            }
            return i;
        }

        public string NameAt(int i) => i < Names.Count ? Names[i] : newNames[i - Names.Count];
        public int NameTotal => Names.Count + newNames.Count;                  // including names added by NameIndex

        public int? FindImport(string className, string objectName)
        {
            var all = Imports.Concat(newImports).ToList();                  // include imports added during this run
            for (var i = 0; i < all.Count; i++)
            {
                var raw = all[i];
                var number = BitConverter.ToInt32(raw, 24);
                var name = NameAt(BitConverter.ToInt32(raw, 20)) + (number > 0 ? "_" + (number - 1) : "");
                if (NameAt(BitConverter.ToInt32(raw, 8)) == className && name == objectName)
                    return -i - 1;
            }
            return null;
        }

        public int AddImport(string classPackage, string className, int outer, string objectName)
        {
            var m = Regex.Match(objectName, @"^(.*)_(0|[1-9]\d*)$");        // UE3 stores "Name_N" as Name + number N+1
            var (baseName, number) = m.Success ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value) + 1) : (objectName, 0);
            var raw = new Bytes().I32(NameIndex(classPackage)).I32(0).I32(NameIndex(className)).I32(0).I32(outer)
                                 .I32(NameIndex(baseName)).I32(number).ToArray();
            newImports.Add(raw);
            return -(Imports.Count + newImports.Count);
        }

        private byte[] ImportRaw(int i) => i < Imports.Count ? Imports[i] : newImports[i - Imports.Count];

        public int? FindImportPath(string path)
        {
            for (var i = 0; i < Imports.Count + newImports.Count; i++)
                if (string.Equals(ObjPath(-i - 1), path, StringComparison.OrdinalIgnoreCase))
                    return -i - 1;
            return null;
        }

        // Import index for an asset path (Package.Group.Name), adding the missing packages/groups and the object itself.
        public int EnsureImport(string path, string className)
        {
            if (FindImportPath(path) is int found)
                return found;
            var parts = path.Split('.');
            var outer = 0;
            for (var k = 0; k < parts.Length; k++)
            {
                var sub = string.Join(".", parts.Take(k + 1));
                if (FindImportPath(sub) is int existing)
                {
                    outer = existing;
                    continue;
                }
                var last = k == parts.Length - 1;
                outer = AddImport(last ? "Engine" : "Core", last ? className : "Package", outer, parts[k]);
            }
            return outer;
        }

        public int AddExport(int cls, int nameIdx, int nameNum, ulong flags, byte[] data, List<(int, int)> fixups, int outer = 0)
        {
            var raw = new byte[68];
            new Bytes().I32(cls).I32(0).I32(outer).I32(nameIdx).I32(nameNum).I32(0).ToArray().CopyTo(raw, 0);
            BitConverter.GetBytes(flags).CopyTo(raw, 24);
            newExports.Add(new UdkExport { Raw = raw });
            var idx = Exports.Count + newExports.Count;
            if (data.Length >= 4 && BitConverter.ToInt32(data, 0) == -1)
                BitConverter.GetBytes(idx - 1).CopyTo(data, 0);                // NetIndex = export index, as UDK saves it
            replaced[idx] = (data, fixups);
            return idx;
        }

        public int ExportNameNumber(string name)                               // a free number for a new export called name
        {
            var ni = NameIndex(name);
            return Exports.Concat(newExports).Where(e => e.NameIdx == ni).Select(e => e.NameNum).DefaultIfEmpty(0).Max() + 1;
        }

        public void Replace(int idx, (byte[] Data, List<(int, int)> Fixups) value) => replaced[idx] = value;

        public byte[] Write()
        {
            var names = new Bytes();
            foreach (var n in newNames)
            {
                var chars = Encoding.Latin1.GetBytes(n);
                names.I32(chars.Length + 1).Raw(chars).U8(0).Raw(BitConverter.GetBytes(nameFlags));
            }
            var all = Exports.Concat(newExports).ToList();
            var dNames = names.Length;
            var dImports = 28 * newImports.Count;
            var dEntries = newExports.Sum(e => e.Raw.Length);
            var depends = File.AsSpan(dependsOff, totalHeader - dependsOff).ToArray().Concat(new byte[4 * newExports.Count]).ToArray();
            var newImportOff = importOff + dNames;
            var newExportOff = exportOff + dNames + dImports;
            var newDependsOff = dependsOff + dNames + dImports + dEntries;
            var headerEnd = newDependsOff + depends.Length;

            var order = Enumerable.Range(1, Exports.Count).Where(i => Exports[i - 1].Size > 0).OrderBy(i => Exports[i - 1].Offset)
                                  .Concat(Enumerable.Range(Exports.Count + 1, newExports.Count)).ToList();
            var body = new MemoryStream();
            var pos = headerEnd;
            foreach (var i in order)
            {
                byte[] data;
                if (replaced.TryGetValue(i, out var r))
                {
                    data = (byte[])r.Data.Clone();
                    foreach (var (fieldRel, dataRel) in r.Fixups)
                        BitConverter.GetBytes(pos + dataRel).CopyTo(data, fieldRel);
                }
                else
                    data = Data(i);
                var e = all[i - 1];
                BitConverter.GetBytes(data.Length).CopyTo(e.Raw, 32);
                BitConverter.GetBytes(pos).CopyTo(e.Raw, 36);
                body.Write(data);
                pos += data.Length;
            }

            var head = File.AsSpan(0, importOff).ToArray();
            void Set(string k, int v) => BitConverter.GetBytes(v).CopyTo(head, field[k]);
            Set("name_count", Names.Count + newNames.Count);
            Set("import_count", Imports.Count + newImports.Count);
            Set("import_off", newImportOff);
            Set("export_count", all.Count);
            Set("export_off", newExportOff);
            Set("depends_off", newDependsOff);
            Set("ieguids_off", headerEnd);
            BitConverter.GetBytes(headerEnd).CopyTo(head, 8);
            BitConverter.GetBytes(all.Count).CopyTo(head, field["last_gen"]);
            BitConverter.GetBytes(Names.Count + newNames.Count).CopyTo(head, field["last_gen"] + 4);
            // net object count = export count (as UDK saves maps); otherwise RL rejects the new exports' NetIndex
            // ("AddNetObject ... invalid NetIndex" for every light map texture)
            BitConverter.GetBytes(all.Count).CopyTo(head, field["last_gen"] + 8);

            var output = new MemoryStream();
            output.Write(head);
            output.Write(names.ToArray());
            foreach (var raw in Imports.Concat(newImports)) output.Write(raw);
            foreach (var e in all) output.Write(e.Raw);
            output.Write(depends);
            if (output.Length != headerEnd)
                throw new InvalidOperationException("header size mismatch");
            body.Position = 0;
            body.CopyTo(output);
            return output.ToArray();
        }
    }

    internal sealed class PropInfo
    {
        public string Type = "";
        public int TagPos;                                                     // start of the tag (Size field at +16)
        public int ValuePos;
        public int Size;
    }

    // UDK 868 tagged properties: Name, Type, Size, ArrayIndex (+ struct/enum name for Struct/ByteProperty, 1 byte for bools)
    internal static class Props
    {
        private static readonly HashSet<string> TagTypes = new HashSet<string>
        {
            "FloatProperty", "IntProperty", "ObjectProperty", "ComponentProperty", "StructProperty", "BoolProperty",
            "ByteProperty", "NameProperty", "StrProperty", "ArrayProperty", "ClassProperty", "InterfaceProperty",
        };

        public static Dictionary<string, PropInfo> Read(UdkPackage pkg, byte[] d, int p, out int noneAt)
        {
            var result = new Dictionary<string, PropInfo>();
            while (true)
            {
                var ni = BitConverter.ToInt32(d, p);
                if (ni < 0 || ni >= pkg.NameTotal)
                    throw new InvalidDataException("bad name index");
                var name = pkg.NameAt(ni);
                if (name == "None")
                {
                    noneAt = p;
                    return result;
                }
                var ti = BitConverter.ToInt32(d, p + 8);
                if (ti < 0 || ti >= pkg.NameTotal || !TagTypes.Contains(pkg.NameAt(ti)))
                    throw new InvalidDataException("bad property type");
                var type = pkg.NameAt(ti);
                var size = BitConverter.ToInt32(d, p + 16);
                var q = p + 24;
                if (type == "StructProperty" || type == "ByteProperty")
                    q += 8;
                if (type == "BoolProperty")
                {
                    result[name] = new PropInfo { Type = type, TagPos = p, ValuePos = q, Size = 1 };
                    p = q + 1;
                    continue;
                }
                if (size < 0 || q + size > d.Length)
                    throw new InvalidDataException("bad property size");
                result[name] = new PropInfo { Type = type, TagPos = p, ValuePos = q, Size = size };
                p = q + size;
            }
        }

        // every tag in order: (name, first byte of the tag, first byte after its value)
        public static List<(string Name, int From, int To)> Walk(UdkPackage pkg, byte[] d, int p, out int noneAt)
        {
            var result = new List<(string, int, int)>();
            Read(pkg, d, p, out noneAt);                                       // validates the stream
            while (p < noneAt)
            {
                var name = pkg.NameAt(BitConverter.ToInt32(d, p));
                var type = pkg.NameAt(BitConverter.ToInt32(d, p + 8));
                var q = p + 24 + (type == "StructProperty" || type == "ByteProperty" ? 8 : 0);
                var end = type == "BoolProperty" ? q + 1 : q + BitConverter.ToInt32(d, p + 16);
                result.Add((name, p, end));
                p = end;
            }
            return result;
        }

        public static int Start(UdkPackage pkg, byte[] d)
        {
            for (var s = 0; s < 48 && s + 8 <= d.Length; s++)
            {
                try
                {
                    Read(pkg, d, s, out var noneAt);
                    if (noneAt + 8 <= d.Length)
                        return s;
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentException || ex is IndexOutOfRangeException)
                {
                }
            }
            throw new InvalidDataException("no property stream");
        }
    }

    internal sealed class UdkLod
    {
        public int Start, LightMapStart, End;
        public uint LightMapType;

        // StaticMeshComponent LODData (UDK 868): shadow map arrays, light map (type 0 expected), vertex colours, painted vertices
        public static List<UdkLod> Read(UdkPackage pkg, int off, int size, out int propsEnd, out int end)
        {
            var b = pkg.File;
            var d = pkg.File.AsSpan(off, size).ToArray();
            Props.Read(pkg, d, Props.Start(pkg, d), out var noneAt);
            propsEnd = off + noneAt + 8;
            var p = propsEnd;
            int I() { var v = BitConverter.ToInt32(b, p); p += 4; return v; }
            var n = I();
            var lods = new List<UdkLod>();
            for (var i = 0; i < n; i++)
            {
                var lod = new UdkLod { Start = p };
                var shadowMaps = I();                                       // (p += 4 * I() would read p before I() moves it)
                p += 4 * shadowMaps;
                var shadowVbs = I();
                p += 4 * shadowVbs;
                lod.LightMapStart = p;
                lod.LightMapType = (uint)I();
                if (lod.LightMapType != 0)
                    throw new InvalidDataException("this map already has light maps (finished already?); use the map as saved after the paste");
                var load = b[p++];
                if (load != 0)
                {
                    I();
                    var nv = I();
                    if (nv > 0)
                    {
                        var es = I();
                        var cnt = I();
                        p += es * cnt;
                    }
                }
                var painted = I();
                p += 20 * painted;
                lod.End = p;
                lods.Add(lod);
            }
            end = p;
            return lods;
        }
    }
}
