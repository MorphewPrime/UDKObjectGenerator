using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using UELib;
using UELib.Core;

namespace UDKObjectGenerator
{
    // UELib prints an FName stored with number 1 (UE3/UDK's "Name_0") as plain "Name": it subtracts one from the stored
    // number and only adds a suffix when the result is above zero. Asset references printed that way don't resolve in
    // UDK, so the paste drops them: Street_P's 248 grass clumps (Street_Assets00.Grass.Grass is really ...Grass_0) and
    // Outlaw_Oasis_P's 212 (OL_Grass_0). This rewrites every reference in the T3D whose printed path belongs to exactly
    // one object of the package, using that object's real name numbers. "// Reference:" lines are left alone (Finish map
    // and painted colours match those in UELib's own form).
    internal static class NameNumbers
    {
        private static readonly FieldInfo? NumberField = typeof(UName).GetField("_Number", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly Regex Ref = new Regex(@"(\w+)'([^'\r\n]+)'");

        private static string RealName(UObject o)
        {
            var name = o.Table.ObjectName;
            var printed = o.Name;
            return NumberField != null && NumberField.GetValue(name) is int n && n == 0 ? printed + "_0" : printed;
        }

        public static string Apply(UnrealPackage package, string fileName, string t3d, out int fixedRefs)
        {
            fixedRefs = 0;
            if (NumberField == null)
                return t3d;
            var real = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var o in package.Objects)
            {
                if (o?.Table == null)
                    continue;
                var printed = new List<string>();
                var correct = new List<string>();
                for (var x = o; x != null; x = x.Outer)
                {
                    printed.Add(x.Name);
                    correct.Add(RealName(x));
                }
                printed.Reverse();
                correct.Reverse();
                var key = string.Join(".", printed);
                if (!real.TryGetValue(key, out var set))
                    real[key] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                set.Add(string.Join(".", correct));
            }
            string? Fix(string path)
            {
                if (real.TryGetValue(path, out var s) && s.Count == 1)
                    return s.First();
                return null;
            }
            var count = 0;
            var lines = t3d.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains("// Reference:") || lines[i].IndexOf('\'') < 0)
                    continue;
                lines[i] = Ref.Replace(lines[i], m =>
                {
                    var path = m.Groups[2].Value;
                    var prefix = "";
                    var right = Fix(path);
                    if (right == null && path.StartsWith(fileName + ".", StringComparison.OrdinalIgnoreCase))
                    {
                        prefix = path.Substring(0, fileName.Length + 1);
                        right = Fix(path.Substring(prefix.Length));
                    }
                    if (right == null || string.Equals(right, path.Substring(prefix.Length), StringComparison.OrdinalIgnoreCase))
                        return m.Value;
                    count++;
                    return $"{m.Groups[1].Value}'{prefix}{right}'";
                });
            }
            fixedRefs = count;
            return string.Join("\n", lines);
        }
    }
}
