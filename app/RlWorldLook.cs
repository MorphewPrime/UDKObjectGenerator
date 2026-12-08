using System;
using System.Collections.Generic;
using System.Linq;

namespace UDKObjectGenerator
{
    // A tagged property read from an RL object's raw bytes, with names as strings (RL's name table isn't ours).
    internal sealed class RlTag
    {
        public string Name = "", Type = "", Inner = "None";                    // Inner = struct name / enum name
        public int NameNum, InnerNum, ArrayIndex;
        public byte[] Value = Array.Empty<byte>();
        public List<RlTag>? Children;                                          // a struct written as tagged properties
        public (string Name, int Num)? NameValue;                              // NameProperty, or ByteProperty of an enum
        public byte Bool;
    }

    // RL (licensee 34) tagged properties have UE3 868's layout: Name, Type, Size, ArrayIndex, + struct/enum name for
    // Struct/ByteProperty, 1 value byte for bools. Read from raw object bytes, written back with the UDK map's names.
    internal static class RlTags
    {
        private static readonly HashSet<string> Types = new HashSet<string>
        {
            "FloatProperty", "IntProperty", "ObjectProperty", "ComponentProperty", "StructProperty", "BoolProperty",
            "ByteProperty", "NameProperty", "StrProperty", "ArrayProperty", "ClassProperty", "InterfaceProperty",
        };

        // structs UE3 always writes as raw binary (cooked or not), so their bytes can be copied as they are
        private static readonly HashSet<string> RawStructs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Vector", "Vector2D", "Vector4", "Rotator", "Color", "LinearColor", "Guid", "Plane", "Quat", "Box", "Matrix",
            "IntPoint", "Sphere", "TwoVectors",
        };

        public static List<RlTag>? Find(byte[] b, Func<int, string?> name)
        {
            for (var s = 0; s < 64 && s + 8 <= b.Length; s++)
            {
                var tags = Parse(b, s, b.Length, name, out _);
                if (tags != null && tags.Count > 0)
                    return tags;
            }
            return null;
        }

        private static List<RlTag>? Parse(byte[] b, int p, int end, Func<int, string?> name, out int after)
        {
            var list = new List<RlTag>();
            after = p;
            while (true)
            {
                if (p + 8 > end)
                    return null;
                var n = name(BitConverter.ToInt32(b, p));
                var nn = BitConverter.ToInt32(b, p + 4);
                if (n == null || nn < 0)
                    return null;
                if (n == "None")
                {
                    after = p + 8;
                    return list;
                }
                if (p + 24 > end)
                    return null;
                var t = name(BitConverter.ToInt32(b, p + 8));
                if (t == null || !Types.Contains(t))
                    return null;
                var size = BitConverter.ToInt32(b, p + 16);
                var ai = BitConverter.ToInt32(b, p + 20);
                if (size < 0 || ai < 0 || ai > 256)
                    return null;
                var tag = new RlTag { Name = n, NameNum = nn, Type = t, ArrayIndex = ai };
                var q = p + 24;
                if (t == "StructProperty" || t == "ByteProperty")
                {
                    if (q + 8 > end)
                        return null;
                    var inner = name(BitConverter.ToInt32(b, q));
                    if (inner == null)
                        return null;
                    tag.Inner = inner;
                    tag.InnerNum = BitConverter.ToInt32(b, q + 4);
                    q += 8;
                }
                if (t == "BoolProperty")
                {
                    if (q + 1 > end || b[q] > 1)
                        return null;
                    tag.Bool = b[q];
                    list.Add(tag);
                    p = q + 1;
                    continue;
                }
                if (q + size > end)
                    return null;
                tag.Value = b.AsSpan(q, size).ToArray();
                if (t == "StructProperty" && !RawStructs.Contains(tag.Inner))
                {
                    var kids = Parse(b, q, q + size, name, out var kidsEnd);
                    if (kids != null && kidsEnd == q + size)
                        tag.Children = kids;
                }
                else if (t == "NameProperty" || (t == "ByteProperty" && tag.Inner != "None"))
                {
                    if (size != 8)
                        return null;
                    var v = name(BitConverter.ToInt32(b, q));
                    if (v == null)
                        return null;
                    tag.NameValue = (v, BitConverter.ToInt32(b, q + 4));
                }
                list.Add(tag);
                p = q + size;
            }
        }

        // The tag in the UDK map's names; null (and its name in skipped) for what can't be carried over:
        // object references, arrays, and structs in a layout UDK wouldn't read the same way.
        public static byte[]? Encode(UdkPackage pkg, RlTag t, List<string> skipped)
        {
            byte[] value;
            switch (t.Type)
            {
                case "BoolProperty":
                    value = Array.Empty<byte>();
                    break;
                case "StructProperty" when t.Children != null:
                    var o = new Bytes();
                    foreach (var c in t.Children)
                        if (Encode(pkg, c, skipped) is byte[] e)
                            o.Raw(e);
                    o.I32(pkg.NameIndex("None")).I32(0);
                    value = o.ToArray();
                    break;
                case "StructProperty" when RawStructs.Contains(t.Inner):
                    value = t.Value;
                    break;
                case "NameProperty":
                case "ByteProperty" when t.NameValue != null:
                    value = new Bytes().I32(pkg.NameIndex(t.NameValue!.Value.Name)).I32(t.NameValue.Value.Num).ToArray();
                    break;
                case "ByteProperty":
                case "FloatProperty":
                case "IntProperty":
                case "StrProperty":
                    value = t.Value;
                    break;
                default:
                    skipped.Add(t.Name);
                    return null;
            }
            var tag = new Bytes().I32(pkg.NameIndex(t.Name)).I32(t.NameNum).I32(pkg.NameIndex(t.Type)).I32(0).I32(value.Length).I32(t.ArrayIndex);
            if (t.Type == "StructProperty" || t.Type == "ByteProperty")
                tag.I32(pkg.NameIndex(t.Inner)).I32(t.InnerNum);
            if (t.Type == "BoolProperty")
                tag.U8(t.Bool);
            else
                tag.Raw(value);
            return tag.ToArray();
        }
    }

    // RL's look settings that a paste can't carry (T3D can't set WorldInfo): the WorldInfo's post-process and character
    // lighting, and its MapInfo_TA (WorldColors: how RL lights cars and ball). The finished map gets RL's values exactly;
    // what RL leaves unset falls back to RL's own defaults in game, like in the real map.
    internal static class RlWorldLook
    {
        private static readonly HashSet<string> Copy = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DefaultPostProcessSettings", "CharacterLitIndirectBrightness", "CharacterShadowedIndirectBrightness",
            "CharacterLitIndirectContrastFactor", "CharacterShadowedIndirectContrastFactor", "CharacterLightingContrastFactor",
            "DefaultColorScale", "bForceNoPrecomputedLighting",
        };

        // ours that go (replaced by RL's, or RL's default): the look set, the old MapInfo reference, the rebuild nag
        private static readonly HashSet<string> Drop = new HashSet<string>(Copy.Concat(new[] { "MyMapInfo", "bMapNeedsLightingFullyRebuilt" }),
                                                                           StringComparer.OrdinalIgnoreCase);

        public static void Apply(UdkPackage pkg, RlBake rl, FinishMap.Report report)
        {
            if (rl.WorldInfo == null)
            {
                report.Warnings.Add("couldn't read RL's WorldInfo; post-process settings left as they are");
                return;
            }
            var wi = Enumerable.Range(1, pkg.Exports.Count).FirstOrDefault(i => pkg.ClassName(i) == "WorldInfo");
            if (wi == 0)
            {
                report.Warnings.Add("the map has no WorldInfo; post-process settings not copied");
                return;
            }
            var data = pkg.Data(wi);
            var start = Props.Start(pkg, data);
            var tags = Props.Walk(pkg, data, start, out var noneAt);
            var o = new Bytes().Raw(data.AsSpan(0, start));
            foreach (var (name, from, to) in tags)
                if (!Drop.Contains(name))
                    o.Raw(data.AsSpan(from, to - from));
            var skipped = new List<string>();
            var copied = new List<string>();
            foreach (var t in rl.WorldInfo.Where(t => Copy.Contains(t.Name)))
                if (RlTags.Encode(pkg, t, skipped) is byte[] e)
                {
                    o.Raw(e);
                    copied.Add(t.Name);
                }
            if (rl.MapInfo != null)
            {
                var mapInfo = AddMapInfo(pkg, wi, rl.MapInfo, skipped, out var fields);
                o.I32(pkg.NameIndex("MyMapInfo")).I32(0).I32(pkg.NameIndex("ObjectProperty")).I32(0).I32(4).I32(0).I32(mapInfo);
                copied.Add($"MapInfo ({string.Join(", ", fields)})");
            }
            o.Raw(data.AsSpan(noneAt));                                        // None and whatever follows it
            pkg.Replace(wi, (o.ToArray(), new List<(int, int)>()));
            report.WorldLook = string.Join(", ", copied);
            if (skipped.Count > 0)
                report.Warnings.Add($"not copied from RL's WorldInfo/MapInfo (object references or other layouts): {string.Join(", ", skipped.Distinct())}");
        }

        private static int AddMapInfo(UdkPackage pkg, int worldInfo, List<RlTag> tags, List<string> skipped, out List<string> fields)
        {
            var tagame = pkg.FindImportPath("TAGame") ?? pkg.AddImport("Core", "Package", 0, "TAGame");
            var cls = pkg.FindImportPath("TAGame.MapInfo_TA") ?? pkg.AddImport("Core", "Class", tagame, "MapInfo_TA");
            var o = new Bytes().I32(-1);                                       // NetIndex (set by AddExport)
            fields = new List<string>();
            foreach (var t in tags)
                if (RlTags.Encode(pkg, t, skipped) is byte[] e)
                {
                    o.Raw(e);
                    fields.Add(t.Name);
                }
            o.I32(pkg.NameIndex("None")).I32(0);
            return pkg.AddExport(cls, pkg.NameIndex("MapInfo_TA"), pkg.ExportNameNumber("MapInfo_TA"), 0x0007000000000000UL,
                                 o.ToArray(), new List<(int, int)>(), worldInfo);
        }
    }
}
