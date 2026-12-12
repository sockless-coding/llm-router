using System.Globalization;
using System.Reflection;
using System.Text.Json;

namespace LR.Core.Services;

/// <summary>One field a patch changes, for showing the user what an assistant proposal does.</summary>
public sealed record FieldChange(string Field, string? From, string? To);

/// <summary>
/// Applies a set of field → JSON value changes to a form view model by property name. Used for
/// assistant proposals: the assistant names fields, this checks they exist and converts the
/// values, and the form opens with them filled in for the user to review.
/// </summary>
public static class ViewModelPatcher
{
    /// <summary>Simple settable properties of <paramref name="type"/>, keyed case-insensitively.</summary>
    public static IReadOnlyDictionary<string, PropertyInfo> Fields(Type type, IEnumerable<string>? excluded = null)
    {
        var skip = new HashSet<string>(excluded ?? [], StringComparer.OrdinalIgnoreCase);
        return type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.CanWrite && !skip.Contains(p.Name) && IsSupported(p.PropertyType))
            .ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A short type name for describing a field to a model: string, int, number, bool, guid, map.</summary>
    public static string Describe(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        if (t == typeof(string)) return "string";
        if (t == typeof(int) || t == typeof(long)) return "integer";
        if (t == typeof(float) || t == typeof(double) || t == typeof(decimal)) return "number";
        if (t == typeof(bool)) return "boolean";
        if (t == typeof(Guid)) return "guid";
        if (t.IsEnum) return "enum: " + string.Join("|", Enum.GetNames(t));
        if (t == typeof(Dictionary<string, string>)) return "object of string values (merged into the existing map)";
        return t.Name;
    }

    /// <summary>
    /// Applies <paramref name="values"/> to <paramref name="target"/>. Unknown fields and values
    /// that don't convert are reported in <paramref name="errors"/> and skipped. A JSON null
    /// clears a nullable field. Dictionary fields are merged, not replaced (a null value removes a key).
    /// </summary>
    public static IReadOnlyList<FieldChange> Apply(
        object target,
        IReadOnlyDictionary<string, JsonElement> values,
        out IReadOnlyList<string> errors,
        IEnumerable<string>? excluded = null)
    {
        var fields = Fields(target.GetType(), excluded);
        var changes = new List<FieldChange>();
        var problems = new List<string>();

        foreach (var (name, value) in values)
        {
            if (!fields.TryGetValue(name, out var prop))
            {
                problems.Add($"Unknown field '{name}'.");
                continue;
            }

            var before = prop.GetValue(target);
            object? after;
            try
            {
                after = Convert(value, prop.PropertyType, before);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException or JsonException)
            {
                problems.Add($"Field '{prop.Name}' expects {Describe(prop.PropertyType)}: {ex.Message}");
                continue;
            }

            var from = Display(before);
            var to = Display(after);
            prop.SetValue(target, after);
            if (from != to)
                changes.Add(new FieldChange(prop.Name, from, to));
        }

        errors = problems;
        return changes;
    }

    private static bool IsSupported(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsPrimitive || t == typeof(string) || t == typeof(decimal) || t == typeof(Guid) || t.IsEnum
            || t == typeof(Dictionary<string, string>);
    }

    private static object? Convert(JsonElement value, Type type, object? current)
    {
        var underlying = Nullable.GetUnderlyingType(type);
        var t = underlying ?? type;

        if (t == typeof(Dictionary<string, string>))
        {
            if (value.ValueKind != JsonValueKind.Object)
                throw new FormatException("expected an object");
            var merged = current is Dictionary<string, string> existing
                ? new Dictionary<string, string>(existing)
                : new Dictionary<string, string>();
            foreach (var p in value.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Null)
                    merged.Remove(p.Name);
                else
                    merged[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText();
            }
            return merged;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            if (underlying is null && t.IsValueType)
                throw new FormatException("this field can't be cleared");
            return null;
        }

        // Models often send numbers and booleans as strings; accept both forms.
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

        if (t == typeof(string)) return text;
        if (t == typeof(bool))
            return text.ToLowerInvariant() switch
            {
                "true" or "on" or "yes" or "1" => true,
                "false" or "off" or "no" or "0" => false,
                _ => throw new FormatException($"'{text}' is not a boolean"),
            };
        if (t == typeof(Guid)) return Guid.Parse(text);
        if (t.IsEnum) return Enum.Parse(t, text, ignoreCase: true);
        return System.Convert.ChangeType(text, t, CultureInfo.InvariantCulture);
    }

    private static string? Display(object? value) => value switch
    {
        null => null,
        Dictionary<string, string> d => d.Count == 0 ? null : string.Join(", ", d.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}")),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
