using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using RlUpk.Core;
using RlUpk.Core.Classes;
using RlUpk.Core.Classes.Core;
using RlUpk.Core.Classes.Engine;
using RlUpk.Core.RocketLeague;
using RlUpk.Core.RocketLeague.Decryption;
using RlUpk.Core.Serialization;
using RlUpk.Core.Serialization.Abstraction;
using RlUpk.Core.Serialization.Extensions;
using RlUpk.Core.Serialization.RocketLeague;
using RlUpk.Core.Types;
using RlUpk.Core.Utility;

namespace UDKObjectGenerator
{
    // Per-instance painted vertex colors (mesh paint) live in native StaticMeshComponent data that UELib does not
    // read, so they were missing from the T3D. Park_P's fog cylinders, for example, carry 30-45% alpha tints there
    // and pasted fully opaque and white without them (in the editor and in game).
    // RLUpkSuite's Core (D:\Projects\Rocket\RLUpkSuite-1.1.1-master) reads them; this writes them the way UDK's own
    // copy/paste does, inside the component block:
    //   CustomProperties CustomLODData LOD=0 ColorVertexData(18)=(51b13800,...)
    public static class PaintedVertexColors
    {
        private static readonly Regex BeginComponent =
            new Regex(@"^\s*begin object name=(\w+) class=StaticMeshComponent\b", RegexOptions.IgnoreCase);
        private static readonly Regex EndObject = new Regex(@"^\s*(end object|object end)\s*$", RegexOptions.IgnoreCase);

        private sealed class Painted
        {
            public string Name = "";     // component name as the T3D writes it
            public string Path = "";     // T3D reference path, e.g. TheWorld.PersistentLevel.StaticMeshActor_25.StaticMeshComponent_144
            public string MeshName = "";
            public int MaxLod = -1;
            public List<string> Lines = new List<string>();
        }

        public static string AddTo(string t3d, string packagePath)
        {
            var noLightmapUvs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var painted = Read(packagePath, noLightmapUvs);
            var lines = t3d.Replace("\r\n", "\n").Split('\n').ToList();
            AddPaintedColors(lines, painted);
            // Off since 2026-11-20: keep RL's own lighting channels. Moving these meshes to the Dynamic channel only made
            // sense for a Lightmass bake; RL ports should be built with WorldInfo > Force No Precomputed Lighting (no
            // lightmaps, lights marked built, like RL). In game the switched meshes lost the sun (an in-game test with the
            // skylight off left mountains, boost pads and light poles dark) and got skylight RL never gives them.
            // DynamicLightingWithoutLightmapUvs(lines, noLightmapUvs, Path.GetFileNameWithoutExtension(packagePath));
            return string.Join("\r\n", lines);
        }

        private static readonly Regex MeshLine = new Regex(@"StaticMesh=StaticMesh'([^']+)'", RegexOptions.IgnoreCase);
        private static readonly Regex ChannelsLine = new Regex(@"^(\s*)LightingChannels=\((.*)\)\s*$", RegexOptions.IgnoreCase);
        private static readonly Regex AcceptsNoLights = new Regex(@"^\s*bAcceptsLights=false\s*$", RegexOptions.IgnoreCase);

        // RL bakes no lightmaps for these maps, and cooking dropped the lightmap UV channel from many meshes
        // (LightMapCoordinateIndex past the UV channels, or only the texture UVs left). A UDK Lightmass bake then has
        // no valid lightmap UVs for them and they come out dark (Park: boost pads, nets, glass, mountains...).
        // Take them out of the static bake and let the lights reach them at runtime: Static=False, Dynamic=True.
        // Components that don't accept lights at all (bAcceptsLights=false, e.g. the ground pieces) are left alone.
        private static void DynamicLightingWithoutLightmapUvs(List<string> lines, HashSet<string> meshes, string packageName)
        {
            if (meshes.Count == 0)
                return;
            var changed = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                if (!BeginComponent.IsMatch(lines[i]))
                    continue;
                var end = -1;
                string? mesh = null;
                var channelsAt = -1;
                var unlit = false;
                for (var j = i + 1; j < lines.Count; j++)
                {
                    if (EndObject.IsMatch(lines[j]))
                    {
                        end = j;
                        break;
                    }
                    var m = MeshLine.Match(lines[j]);
                    if (m.Success)
                        mesh = m.Groups[1].Value;
                    if (ChannelsLine.IsMatch(lines[j]))
                        channelsAt = j;
                    if (AcceptsNoLights.IsMatch(lines[j]))
                        unlit = true;
                }
                if (end < 0 || mesh == null || unlit)
                    continue;
                if (mesh.StartsWith(packageName + ".", StringComparison.OrdinalIgnoreCase))
                    mesh = mesh.Substring(packageName.Length + 1);
                if (!meshes.Contains(mesh))
                    continue;

                var indent = lines[i].Substring(0, lines[i].Length - lines[i].TrimStart().Length) + "\t";
                if (channelsAt >= 0)
                {
                    var m = ChannelsLine.Match(lines[channelsAt]);
                    var fields = m.Groups[2].Value.Split(',').Select(f => f.Trim()).Where(f => f.Length > 0)
                        .Where(f => !f.StartsWith("Static=", StringComparison.OrdinalIgnoreCase)
                                    && !f.StartsWith("Dynamic=", StringComparison.OrdinalIgnoreCase)
                                    && !f.StartsWith("bInitialized=", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    fields.InsertRange(0, new[] { "bInitialized=true", "Static=false", "Dynamic=true" });
                    lines[channelsAt] = m.Groups[1].Value + "LightingChannels=(" + string.Join(",", fields) + ")";
                }
                else
                {
                    lines.Insert(end, indent + "LightingChannels=(bInitialized=true,Static=false,Dynamic=true)");
                }
                changed++;
            }
            Console.WriteLine($"Lighting: {changed} mesh components without lightmap UVs set to dynamic lighting (Static off, Dynamic on).");
        }

        private static void AddPaintedColors(List<string> lines, Dictionary<string, Painted> painted)
        {
            if (painted.Count == 0)
                return;

            // Actor blocks, so components that share a name in different actors (e.g. StaticMeshComponent_144 in four
            // advert-strip StaticMeshActors) are told apart by the block's "// Reference: ...'<path>'" comments.
            var actorBlocks = new List<(int Start, int End)>();
            for (var i = 0; i < lines.Count; i++)
            {
                if (!lines[i].TrimStart().StartsWith("Begin Actor", StringComparison.OrdinalIgnoreCase))
                    continue;
                var j = i + 1;
                while (j < lines.Count && !lines[j].TrimStart().StartsWith("End Actor", StringComparison.OrdinalIgnoreCase))
                    j++;
                actorBlocks.Add((i, j));
                i = j;
            }
            var nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var l in lines)
            {
                var m = BeginComponent.Match(l);
                if (m.Success)
                    nameCounts[m.Groups[1].Value] = nameCounts.TryGetValue(m.Groups[1].Value, out var c) ? c + 1 : 1;
            }

            var inserts = new List<(int Index, string Text)>();
            var added = 0;
            var skipped = 0;
            foreach (var entry in painted.Values)
            {
                var start = FindComponent(lines, actorBlocks, nameCounts, entry);
                var end = -1;
                var meshMatches = false;
                for (var j = start + 1; start >= 0 && j < lines.Count; j++)
                {
                    if (lines[j].IndexOf("StaticMesh=StaticMesh'", StringComparison.OrdinalIgnoreCase) >= 0
                        && lines[j].IndexOf("." + entry.MeshName + "'", StringComparison.OrdinalIgnoreCase) >= 0)
                        meshMatches = true;
                    if (EndObject.IsMatch(lines[j]))
                    {
                        end = j;
                        break;
                    }
                }
                // only when the block is really this component (same mesh), so a name mix-up can't paint the wrong mesh
                if (start < 0 || end < 0 || !meshMatches)
                {
                    skipped++;
                    continue;
                }
                var indent = lines[start].Substring(0, lines[start].Length - lines[start].TrimStart().Length) + "\t";
                // UDK's UStaticMeshComponent::ImportCustomProperties does not grow LODData (UDK.exe 0xCE18BC: LOD index
                // >= LODData.Num() -> "CustomProperties Syntax Error"), so create the slots first. LODData is
                // 'serializetext', so a text entry makes the element.
                for (var lod = 0; lod <= entry.MaxLod; lod++)
                    inserts.Add((end, $"{indent}LODData({lod})=()"));
                foreach (var text in entry.Lines)
                    inserts.Add((end, indent + text));
                added++;
            }

            // insert bottom-up; within one position keep the original order (LODData lines before CustomProperties)
            foreach (var group in inserts.GroupBy(x => x.Index).OrderByDescending(g => g.Key))
                lines.InsertRange(group.Key, group.Select(x => x.Text));
            Console.WriteLine($"Painted vertex colors: added to {added} mesh components" + (skipped > 0 ? $" ({skipped} not in the output)" : "") + ".");
        }

        // Line index of this component's "begin object name=..." line, or -1.
        private static int FindComponent(List<string> lines, List<(int Start, int End)> actorBlocks,
            Dictionary<string, int> nameCounts, Painted entry)
        {
            var reference = "'" + entry.Path + "'";
            foreach (var block in actorBlocks)
            {
                var referenced = false;
                for (var j = block.Start; j <= block.End && j < lines.Count; j++)
                    if (lines[j].IndexOf(reference, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        referenced = true;
                        break;
                    }
                if (!referenced)
                    continue;
                var found = -1;
                for (var j = block.Start; j <= block.End && j < lines.Count; j++)
                {
                    var m = BeginComponent.Match(lines[j]);
                    if (m.Success && string.Equals(m.Groups[1].Value, entry.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (found >= 0)
                            return -1; // two such components in one actor: don't guess
                        found = j;
                    }
                }
                if (found >= 0)
                    return found;
            }
            // no reference comment for it: only a name that occurs once in the whole output is safe
            if (nameCounts.TryGetValue(entry.Name, out var count) && count == 1)
                for (var j = 0; j < lines.Count; j++)
                {
                    var m = BeginComponent.Match(lines[j]);
                    if (m.Success && string.Equals(m.Groups[1].Value, entry.Name, StringComparison.OrdinalIgnoreCase))
                        return j;
                }
            return -1;
        }

        private static Dictionary<string, Painted> Read(string packagePath, HashSet<string> noLightmapUvs)
        {
            var result = new Dictionary<string, Painted>(StringComparer.OrdinalIgnoreCase);
            var console = Console.Out;
            Console.SetOut(TextWriter.Null); // Core logs every package it touches
            try
            {
                var keys = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "keys.txt");
                var cooked = Path.GetDirectoryName(Path.GetFullPath(packagePath)) ?? ".";
                var loader = CreateLoader(keys, cooked);
                var package = loader.LoadPackage(packagePath, Path.GetFileNameWithoutExtension(packagePath));
                if (package == null)
                    return result;

                // Meshes in this package with no dedicated lightmap UVs: the lightmap index points past the UV channels,
                // or only one channel (the texture UVs) is left. Meshes whose data isn't here (imports) are not judged.
                foreach (var export in package.ExportTable)
                {
                    if (!(export.Object is UStaticMesh mesh))
                        continue;
                    try
                    {
                        mesh.Deserialize();
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (mesh.LODModels.Count == 0)
                        continue;
                    var uvs = (int)mesh.LODModels[0].UvStream.NumTexCords;
                    var index = mesh.ScriptProperties.Find(p => p.Name == "LightMapCoordinateIndex")?.Value is int i ? i : 0;
                    if (uvs > 0 && (index >= uvs || uvs < 2))
                        noLightmapUvs.Add(T3DPath(mesh));
                }

                foreach (var export in package.ExportTable)
                {
                    if (!(export.Object is UStaticMeshComponent component) || !IsInWorld(component))
                        continue;
                    component.Deserialize();
                    var lods = component.FStaticMeshComponentLodInfos;
                    if (lods == null)
                        continue;
                    var entry = new Painted();
                    for (var lod = 0; lod < lods.Count; lod++)
                    {
                        var buffer = lods[lod].ColorVertexBuffer;
                        if (buffer == null || buffer.NumVertices == 0 || buffer.colorStream.Count != buffer.NumVertices)
                            continue;
                        var text = new StringBuilder($"CustomProperties CustomLODData LOD={lod} ColorVertexData({buffer.NumVertices})=(");
                        text.Append(string.Join(",", buffer.colorStream.Select(c => ColorHex(c))));
                        text.Append(')');
                        entry.Lines.Add(text.ToString());
                        entry.MaxLod = lod;
                    }
                    if (entry.Lines.Count == 0)
                        continue;
                    var mesh = component.ScriptProperties.Find(p => p.Name == "StaticMesh")?.Value as UObject;
                    entry.MeshName = mesh?.Name ?? "";
                    entry.Name = T3DName(component);
                    entry.Path = T3DPath(component);
                    result[entry.Path] = entry; // keyed by path: names repeat across actors
                }
            }
            finally
            {
                Console.SetOut(console);
            }
            return result;
        }

        internal static PackageLoader CreateLoader(string keys, string cooked)
        {
            var services = new ServiceCollection();
            services.AddSerializers(typeof(UnrealPackage), new SerializerOptions(RocketLeagueBase.FileVersion));
            services.AddSingleton<IObjectSerializerFactory, ObjectSerializerFactory>();
            var provider = services.BuildServiceProvider();
            var packageSerializer = provider.GetRequiredService<IStreamSerializer<UnrealPackage>>();
            var summarySerializer = provider.GetRequiredService<IStreamSerializer<FileSummary>>();
            var objectSerializerFactory = provider.GetRequiredService<IObjectSerializerFactory>();
            var decrypter = new DecryptionProvider(keys);
            var nativeFactory = new NativeClassFactory();
            var cacheOptions = new PackageCacheOptions(packageSerializer, nativeFactory)
            {
                SearchPaths = { cooked },
                PackageUnpacker = new PackageUnpacker(summarySerializer, decrypter),
                ObjectSerializerFactory = objectSerializerFactory,
                PackageBlacklist = new List<string> { "EngineMaterials", "EngineResources" }
            };
            return new PackageLoader(packageSerializer, new PackageCache(cacheOptions),
                new PackageUnpacker(summarySerializer, decrypter), nativeFactory, objectSerializerFactory);
        }

        private static bool IsInWorld(UObject obj)
        {
            for (var o = obj.Outer; o != null; o = o.Outer)
                if (o.Class?.Name == "World")
                    return true;
            return false;
        }

        // Core shows the raw FName number; T3D/UELib use UE3's display form (number - 1), e.g. raw _30 = StaticMeshActor_SMC_29
        private static string T3DName(UObject obj)
        {
            var name = obj._FName;
            var baseName = obj.OwnerPackage.GetName(new FName(name.NameIndex, 0));
            return name.InstanceNumber > 0 ? $"{baseName}_{name.InstanceNumber - 1}" : baseName;
        }

        // Outer chain below the package root, each part in T3D display form: TheWorld.PersistentLevel.Actor_25.Comp_144
        private static string T3DPath(UObject obj)
        {
            var parts = new List<string>();
            for (var o = obj; o != null && o != obj.OwnerPackage.PackageRoot; o = o.Outer)
                parts.Add(T3DName(o));
            parts.Reverse();
            return string.Join(".", parts);
        }

        // UE3 FColor::DWColor() text form used by ColorVertexData: AARRGGBB.
        // RLUpkSuite's Core reads the vertex color buffer's raw bytes as R,G,B,A, but UE3 on PC stores FColor as
        // B,G,R,A. So Core's "R" is really blue and its "B" is really red (checked against Park_P's raw bytes: tree
        // colour 4D 00 68 08, the big fog cylinder FF 72 0B 72 = blue haze). Swap them back here. Before this fix every
        // painted mesh pasted with red and blue swapped (Park's blue distance haze rendered orange).
        // Core's tagged Color *properties* (LightColor etc.) are read correctly; only this native buffer is affected.
        private static string ColorHex(object color)
        {
            byte Get(string n) => Convert.ToByte(color.GetType().GetProperty(n)?.GetValue(color)
                                                 ?? color.GetType().GetField(n)?.GetValue(color) ?? 0);
            return $"{Get("A"):x2}{Get("B"):x2}{Get("G"):x2}{Get("R"):x2}";
        }
    }
}
