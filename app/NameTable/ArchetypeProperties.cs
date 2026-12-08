using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UELib.Core;

namespace UDKObjectGenerator.NameTable
{
    // Prefab instances in RL maps (the 9 PlayerStart_TA, the boost pad meshes, ...) store only the
    // properties that differ from their archetype. The rest (Location, Rotation, StaticMesh, Materials, ...)
    // lives on the archetype object inside the map's embedded prefab (Standard_Common_Prefab...).
    // The generated actors point at the engine's Default__ archetype, so without this those values are lost
    // and the actors paste at the origin / without a mesh.
    //
    // UE3 rules mirrored here: an instance property overrides the archetype's; a dynamic array
    // ("Materials(0)=...") present on the instance replaces the archetype's array as a whole.
    public static class ArchetypeProperties
    {
        private static readonly Regex DynamicArrayElement = new Regex(@"^(\w+)\(\d+\)$");
        private static readonly Regex BeginObjectName = new Regex(@"^begin object name=(\w+)", RegexOptions.IgnoreCase);

        public static string AddInherited(UObject obj, string text)
        {
            var chain = PrefabArchetypes(obj);
            if (chain.Count == 0)
                return text;

            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            var endIndex = FindTopLevelEnd(lines);
            if (endIndex < 0)
                return text;

            var present = new HashSet<string>(TopLevelProperties(lines).Select(p => p.Key), StringComparer.OrdinalIgnoreCase);
            var inherited = new List<string>();

            foreach (var archetype in chain)
            {
                string archetypeText;
                try
                {
                    archetypeText = archetype.Decompile();
                }
                catch (Exception)
                {
                    break;
                }

                var archetypeLines = archetypeText.Replace("\r\n", "\n").Split('\n').ToList();
                var subobjectNames = new HashSet<string>(
                    archetypeLines.Skip(1)
                        .Select(l => BeginObjectName.Match(l.Trim()))
                        .Where(m => m.Success)
                        .Select(m => m.Groups[1].Value),
                    StringComparer.OrdinalIgnoreCase);

                var keysFromThisArchetype = new List<string>();
                foreach (var property in TopLevelProperties(archetypeLines))
                {
                    if (present.Contains(property.Key))
                        continue;
                    if (ReferencesOwnSubobject(property.Value, archetype.Name, subobjectNames))
                        continue;
                    inherited.Add("\t" + property.Line.Trim());
                    keysFromThisArchetype.Add(property.Key);
                }
                // after the loop, so every element of an inherited array is taken from the same archetype
                foreach (var key in keysFromThisArchetype)
                    present.Add(key);
            }

            if (inherited.Count == 0)
                return text;

            lines.InsertRange(endIndex, inherited);
            return string.Join("\r\n", lines);
        }

        // Archetypes that are real objects in this package (prefab content), nearest first.
        // Stops at engine class defaults (Default__X or their component templates), which UDK already knows,
        // and at imports, whose properties are not in this package.
        private static List<UObject> PrefabArchetypes(UObject obj)
        {
            var chain = new List<UObject>();
            var seen = new HashSet<UObject>();
            var current = obj;
            for (var guard = 0; guard < 16; guard++)
            {
                var table = current.ExportTable;
                if (table == null || table.ArchetypeIndex <= 0)
                    break;
                UObject archetype;
                try
                {
                    archetype = current.Package.GetIndexObject(table.ArchetypeIndex);
                }
                catch (Exception)
                {
                    break;
                }
                if (archetype == null || !seen.Add(archetype) || IsClassDefault(archetype))
                    break;
                chain.Add(archetype);
                current = archetype;
            }
            return chain;
        }

        private static bool IsClassDefault(UObject obj)
        {
            for (var o = obj; o != null; o = o.Outer)
            {
                if (o.Name != null && o.Name.StartsWith("Default__", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        // Index of the "object end" that closes the outermost "begin object".
        private static int FindTopLevelEnd(List<string> lines)
        {
            var depth = 0;
            for (var i = 0; i < lines.Count; i++)
            {
                var t = lines[i].Trim();
                if (t.StartsWith("begin object ", StringComparison.OrdinalIgnoreCase))
                    depth++;
                else if (t.Equals("object end", StringComparison.OrdinalIgnoreCase))
                {
                    if (depth == 1)
                        return i;
                    depth--;
                }
            }
            return -1;
        }

        private struct PropertyLine
        {
            public string Key;
            public string Value;
            public string Line;
        }

        // "Name=Value" lines directly inside the outermost object (not inside nested sub-object blocks).
        private static IEnumerable<PropertyLine> TopLevelProperties(List<string> lines)
        {
            var depth = 0;
            foreach (var line in lines)
            {
                var t = line.Trim();
                if (t.StartsWith("begin object ", StringComparison.OrdinalIgnoreCase))
                {
                    depth++;
                    continue;
                }
                if (t.Equals("object end", StringComparison.OrdinalIgnoreCase))
                {
                    depth--;
                    continue;
                }
                if (depth != 1 || t.StartsWith("//") || t.Length == 0)
                    continue;
                var eq = t.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = t.Substring(0, eq).Trim();
                var m = DynamicArrayElement.Match(key);
                if (m.Success)
                    key = m.Groups[1].Value + "()"; // whole dynamic array is one property
                yield return new PropertyLine { Key = key, Value = t.Substring(eq + 1).Trim(), Line = t };
            }
        }

        // e.g. "CylinderComponent=CollisionCylinder" or "...'Standard_Common_Prefab2_Arc13.CollisionCylinder'":
        // a link to the archetype's own sub-object, which the instance replaces with its own.
        private static bool ReferencesOwnSubobject(string value, string archetypeName, HashSet<string> subobjectNames)
        {
            if (subobjectNames.Contains(value))
                return true;
            return !string.IsNullOrEmpty(archetypeName) && value.IndexOf(archetypeName + ".", StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
}
