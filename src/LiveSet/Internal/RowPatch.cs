using System.Reflection;

namespace LiveSet;

/// <summary>
/// The properties an update changed, with the values it gave them. A pending update is shown by putting these over the
/// synced row, so a server row that already contains the update looks the same as one that doesn't.
/// </summary>
internal sealed class RowPatch<TRow>((PropertyInfo Property, object? Value)[] changes)
    where TRow : notnull
{
    /// <summary>The row with the changes, or only those of the properties in <paramref name="only"/>.</summary>
    public TRow Apply(TRow row, HashSet<PropertyInfo>? only = null)
    {
        object? copy = null;
        foreach (var (property, value) in changes)
        {
            if ((only is null || only.Contains(property)) && !Equals(property.GetValue(copy ?? row), value))
            {
                property.SetValue(copy ??= RowPatch.Clone(row), value);
            }
        }

        return copy is null ? row : (TRow)copy;
    }

    public bool Overlaps(HashSet<PropertyInfo>? properties) =>
        properties is not null && Array.Exists(changes, c => properties.Contains(c.Property));

    public void AddTo(ref HashSet<PropertyInfo>? properties)
    {
        properties ??= [];
        foreach (var (property, _) in changes)
        {
            properties.Add(property);
        }
    }
}

/// <summary>Captures <see cref="RowPatch{TRow}"/>s.</summary>
internal static class RowPatch
{
    private static readonly Func<object, object> CloneObject = (Func<object, object>)Delegate.CreateDelegate(
        typeof(Func<object, object>),
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!);

    /// <summary>
    /// What turned <paramref name="before"/> into <paramref name="after"/>, or <see langword="null"/> when setting
    /// properties wouldn't give the same row: a value without a setter, a private field, or a row such as a string.
    /// </summary>
    public static RowPatch<TRow>? TryCapture<TRow, TKey>(LiveTableOptions<TRow, TKey> options, TRow before, TRow after)
        where TRow : notnull
        where TKey : notnull
    {
        if (options.ReadableProperties.Length == 0 || before.GetType() != after.GetType())
        {
            return null;
        }

        try
        {
            List<(PropertyInfo, object?)> changes = [];
            foreach (var property in options.ReadableProperties)
            {
                var value = property.GetValue(after);
                if (!Equals(property.GetValue(before), value))
                {
                    changes.Add((property, value));
                }
            }

            var patch = new RowPatch<TRow>([.. changes]);
            var patched = patch.Apply(before);

            // Rows that compare by value answer it themselves; for others, every readable property has to agree.
            var same = options.Comparer.Equals(before, (TRow)Clone(before))
                ? options.Comparer.Equals(patched, after)
                : Array.TrueForAll(options.QueryProperties, p => Equals(p.GetValue(patched), p.GetValue(after)));
            return same ? patch : null;
        }
        catch (Exception)
        {
            // A getter or setter that throws.
            return null;
        }
    }

    public static object Clone(object row) => CloneObject(row);
}
