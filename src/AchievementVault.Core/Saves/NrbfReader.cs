using System.Formats.Nrbf;

namespace AchievementVault.Core.Saves;

/// <summary>
/// Safely reads .NET BinaryFormatter save files (used by many Unity games) without
/// loading or executing any game types. Converts records into plain values:
/// Dictionary&lt;string, object?&gt; for objects, List&lt;object?&gt; for arrays/lists/sets,
/// and primitives (string, int, float, decimal, bool, ...).
/// Dictionary/HashSet/List collections are unwrapped automatically.
/// </summary>
public static class NrbfReader
{
    public static object? ReadFile(string path)
    {
        // Copy to memory first so the game can keep writing while we read.
        byte[] bytes = ReadShared(path);
        using var ms = new MemoryStream(bytes);
        var root = NrbfDecoder.Decode(ms, out _, new PayloadOptions { UndoTruncatedTypeNames = true }, leaveOpen: false);
        return Convert(root, 0);
    }

    public static byte[] ReadShared(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException) when (attempt < 10)
            {
                Thread.Sleep(200);
            }
        }
    }

    private static object? Convert(object? value, int depth)
    {
        if (depth > 64) return null;
        switch (value)
        {
            case null:
                return null;
            case PrimitiveTypeRecord p:
                return p.Value;
            case ClassRecord c:
                return ConvertClass(c, depth);
            case SZArrayRecord<object?> objArr:
                return objArr.GetArray().Select(x => Convert(x, depth + 1)).ToList();
            case SZArrayRecord<SerializationRecord?> recArr:
                return recArr.GetArray().Select(x => Convert(x, depth + 1)).ToList();
            case SZArrayRecord<string?> strArr:
                return strArr.GetArray().Cast<object?>().ToList();
            case ArrayRecord arr:
                return ConvertPrimitiveArray(arr);
            case SerializationRecord r:
                return r.ToString();
            default:
                return value; // already a primitive
        }
    }

    private static List<object?> ConvertPrimitiveArray(ArrayRecord arr)
    {
        try
        {
            Array a = arr.GetArray(arr.TypeName.IsSZArray ? typeof(object[]) : typeof(object[]), allowNulls: true);
            return a.Cast<object?>().ToList();
        }
        catch
        {
            foreach (var t in new[] { typeof(int[]), typeof(float[]), typeof(bool[]), typeof(long[]), typeof(double[]), typeof(byte[]), typeof(decimal[]) })
            {
                try { return arr.GetArray(t).Cast<object?>().ToList(); } catch { }
            }
            return new List<object?>();
        }
    }

    private static object? ConvertClass(ClassRecord c, int depth)
    {
        string type = c.TypeName.FullName;

        // Enums are serialized as a class with a single "value__" member.
        if (c.MemberNames.Count() == 1 && c.HasMember("value__"))
            return Convert(c.GetRawValue("value__"), depth + 1);

        if (type.StartsWith("System.Collections.Generic.Dictionary`2", StringComparison.Ordinal))
        {
            var dict = new Dictionary<string, object?>();
            if (c.HasMember("KeyValuePairs") && Convert(c.GetRawValue("KeyValuePairs"), depth + 1) is List<object?> pairs)
            {
                foreach (var p in pairs.OfType<Dictionary<string, object?>>())
                {
                    p.TryGetValue("key", out var k);
                    p.TryGetValue("value", out var v);
                    dict[k?.ToString() ?? ""] = v;
                }
            }
            return dict;
        }

        if (type.StartsWith("System.Collections.Generic.HashSet`1", StringComparison.Ordinal))
        {
            return c.HasMember("Elements") && Convert(c.GetRawValue("Elements"), depth + 1) is List<object?> el
                ? el
                : new List<object?>();
        }

        if (type.StartsWith("System.Collections.Generic.List`1", StringComparison.Ordinal))
        {
            int size = c.HasMember("_size") ? (int)Convert(c.GetRawValue("_size"), depth + 1).Num() : 0;
            var items = c.HasMember("_items") ? Convert(c.GetRawValue("_items"), depth + 1) as List<object?> : null;
            return items is null ? new List<object?>() : items.Take(size).ToList();
        }

        var obj = new Dictionary<string, object?> { ["$type"] = type };
        foreach (var name in c.MemberNames)
            obj[name] = Convert(c.GetRawValue(name), depth + 1);
        return obj;
    }
}

/// <summary>Convenience accessors for the plain object graph produced by <see cref="NrbfReader"/>.</summary>
public static class SaveGraph
{
    public static object? Get(this object? node, string member)
        => node is Dictionary<string, object?> d && d.TryGetValue(member, out var v) ? v : null;

    public static Dictionary<string, object?> Dict(this object? node, string member)
        => node.Get(member) as Dictionary<string, object?> ?? new();

    public static List<object?> List(this object? node, string member)
        => node.Get(member) as List<object?> ?? new();

    public static HashSet<string> StringSet(this object? node, string member)
        => node.List(member).Where(x => x is not null).Select(x => x!.ToString()!).ToHashSet(StringComparer.Ordinal);

    public static double Num(this object? v) => v switch
    {
        null => 0,
        bool b => b ? 1 : 0,
        IConvertible c => System.Convert.ToDouble(c, System.Globalization.CultureInfo.InvariantCulture),
        _ => 0,
    };

    public static bool Bool(this object? v) => v is bool b ? b : v.Num() != 0;
}
