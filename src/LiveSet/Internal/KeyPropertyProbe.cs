using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace LiveSet;

/// <summary>
/// Discovers which public readable property on a row type is projected by a table's
/// <c>Func&lt;TRow, TKey&gt;</c> key selector when the key type has database-compatible ordering,
/// using only annotated public constructors and properties so Native AOT and trimming emit zero warnings.
/// </summary>
internal static class KeyPropertyProbe
{
    public static PropertyInfo? TryDiscover<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)] TRow,
        TKey>(
        PropertyInfo[] queryProperties,
        Func<TRow, TKey> keySelector)
        where TRow : notnull
        where TKey : notnull
    {
        if (!IsProbeableKeyType(typeof(TKey)))
        {
            return null;
        }

        var candidates = Array.FindAll(queryProperties, static p => p.PropertyType == typeof(TKey));
        if (candidates.Length == 0 || candidates.Length >= 60)
        {
            return null;
        }

        try
        {
            var ctors = typeof(TRow).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Array.Sort(ctors, (a, b) => ScoreConstructor(b, candidates).CompareTo(ScoreConstructor(a, candidates)));

            if (typeof(TKey) == typeof(bool))
            {
                return TryDiscoverBooleanKey(ctors, candidates, keySelector);
            }

            var valsA = new TKey[candidates.Length];
            var valsB = new TKey[candidates.Length];
            for (var i = 0; i < candidates.Length; i++)
            {
                valsA[i] = (TKey)CreateProbeScalar(typeof(TKey), i + 1);
                valsB[i] = (TKey)CreateProbeScalar(typeof(TKey), 60 + i + 1);
            }

            if (!TryConstructProbe<TRow, TKey>(ctors, candidates, valsA, out var probeA)
                || !TryConstructProbe<TRow, TKey>(ctors, candidates, valsB, out var probeB))
            {
                return null;
            }

            var keyEq = EqualityComparer<TKey>.Default;
            var keyA = keySelector(probeA);
            var keyB = keySelector(probeB);

            PropertyInfo? matched = null;
            for (var i = 0; i < candidates.Length; i++)
            {
                if (keyEq.Equals(keyA, valsA[i]) && keyEq.Equals(keyB, valsB[i]))
                {
                    if (matched is not null)
                    {
                        return null;
                    }

                    matched = candidates[i];
                }
            }

            return matched;
        }
#pragma warning disable CA1031 // Custom row constructors or computed key selectors may throw on synthetic probe rows.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static PropertyInfo? TryDiscoverBooleanKey<TRow, TKey>(
        ConstructorInfo[] ctors,
        PropertyInfo[] candidates,
        Func<TRow, TKey> keySelector)
        where TRow : notnull
        where TKey : notnull
    {
        var keyEq = EqualityComparer<TKey>.Default;
        var falseVal = (TKey)(object)false;
        var trueVal = (TKey)(object)true;

        var allFalse = new TKey[candidates.Length];
        Array.Fill(allFalse, falseVal);
        if (!TryConstructProbe<TRow, TKey>(ctors, candidates, allFalse, out var zeroProbe)
            || !keyEq.Equals(keySelector(zeroProbe), falseVal))
        {
            return null;
        }

        PropertyInfo? matched = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            var oneHot = new TKey[candidates.Length];
            Array.Fill(oneHot, falseVal);
            oneHot[i] = trueVal;
            if (!TryConstructProbe<TRow, TKey>(ctors, candidates, oneHot, out var hotProbe))
            {
                return null;
            }

            if (keyEq.Equals(keySelector(hotProbe), trueVal))
            {
                if (matched is not null)
                {
                    return null;
                }

                matched = candidates[i];
            }
        }

        return matched;
    }

    private static int ScoreConstructor(ConstructorInfo ctor, PropertyInfo[] candidates)
    {
        var score = 0;
        foreach (var param in ctor.GetParameters())
        {
            if (FindMatchingCandidate(candidates, param) >= 0)
            {
                score += 10;
            }
            else
            {
                score -= 1;
            }
        }

        return score;
    }

    private static bool TryConstructProbe<TRow, TKey>(
        ConstructorInfo[] ctors,
        PropertyInfo[] candidates,
        TKey[] candidateValues,
        out TRow probe)
        where TRow : notnull
        where TKey : notnull
    {
        var keyEq = EqualityComparer<TKey>.Default;
        for (var c = 0; c < ctors.Length; c++)
        {
            var ctor = ctors[c];
            try
            {
                var parameters = ctor.GetParameters();
                var args = new object?[parameters.Length];
                for (var p = 0; p < parameters.Length; p++)
                {
                    var matchIdx = FindMatchingCandidate(candidates, parameters[p]);
                    args[p] = matchIdx >= 0 ? candidateValues[matchIdx] : GetHarmlessParameterDefault(parameters[p]);
                }

                var boxed = ctor.Invoke(args);
                if (TryApplySettersAndVerify(boxed, candidates, candidateValues, keyEq))
                {
                    probe = (TRow)boxed;
                    return true;
                }
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        if (typeof(TRow).IsValueType)
        {
            try
            {
                object boxed = default(TRow)!;
                if (TryApplySettersAndVerify(boxed, candidates, candidateValues, keyEq))
                {
                    probe = (TRow)boxed;
                    return true;
                }
            }
#pragma warning disable CA1031
            catch (Exception)
#pragma warning restore CA1031
            {
            }
        }

        probe = default!;
        return false;
    }

    private static bool TryApplySettersAndVerify<TKey>(
        object boxed,
        PropertyInfo[] candidates,
        TKey[] candidateValues,
        EqualityComparer<TKey> keyEq)
        where TKey : notnull
    {
        for (var i = 0; i < candidates.Length; i++)
        {
            var current = candidates[i].GetValue(boxed);
            if (current is TKey typed && keyEq.Equals(typed, candidateValues[i]))
            {
                continue;
            }

            if (candidates[i].CanWrite && candidates[i].SetMethod is { IsPublic: true })
            {
                candidates[i].SetValue(boxed, candidateValues[i]);
            }
        }

        for (var i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].GetValue(boxed) is not TKey actual || !keyEq.Equals(actual, candidateValues[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static int FindMatchingCandidate(PropertyInfo[] candidates, ParameterInfo parameter)
    {
        if (string.IsNullOrEmpty(parameter.Name))
        {
            return -1;
        }

        for (var i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].PropertyType == parameter.ParameterType
                && string.Equals(candidates[i].Name, parameter.Name, StringComparison.Ordinal))
            {
                return i;
            }
        }

        for (var i = 0; i < candidates.Length; i++)
        {
            if (candidates[i].PropertyType == parameter.ParameterType
                && string.Equals(candidates[i].Name, parameter.Name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static object? GetHarmlessParameterDefault(ParameterInfo parameter)
    {
        if (parameter.HasDefaultValue && parameter.DefaultValue is not DBNull)
        {
            return parameter.DefaultValue;
        }

        var t = parameter.ParameterType;
        if (t == typeof(string))
        {
            return string.Empty;
        }

        if (!t.IsValueType || Nullable.GetUnderlyingType(t) is not null)
        {
            return null;
        }

        if (t == typeof(bool))
        {
            return false;
        }

        if (t == typeof(byte))
        {
            return (byte)0;
        }

        if (t == typeof(sbyte))
        {
            return (sbyte)0;
        }

        if (t == typeof(short))
        {
            return (short)0;
        }

        if (t == typeof(ushort))
        {
            return (ushort)0;
        }

        if (t == typeof(int))
        {
            return 0;
        }

        if (t == typeof(uint))
        {
            return 0U;
        }

        if (t == typeof(long))
        {
            return 0L;
        }

        if (t == typeof(ulong))
        {
            return 0UL;
        }

        if (t == typeof(float))
        {
            return 0f;
        }

        if (t == typeof(double))
        {
            return 0d;
        }

        if (t == typeof(decimal))
        {
            return 0m;
        }

        if (t == typeof(char))
        {
            return '\0';
        }

        if (t == typeof(Guid))
        {
            return Guid.Empty;
        }

        if (t == typeof(DateTime))
        {
            return DateTime.UnixEpoch;
        }

        if (t == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UnixEpoch;
        }

        if (t == typeof(DateOnly))
        {
            return DateOnly.MinValue;
        }

        if (t == typeof(TimeOnly))
        {
            return TimeOnly.MinValue;
        }

        if (t == typeof(TimeSpan))
        {
            return TimeSpan.Zero;
        }

        // ConstructorInfo.Invoke converts null to default(TStruct) / default(TEnum) for value-type parameters.
        return null;
    }

    private static object CreateProbeScalar(Type keyType, int seed)
    {
        if (keyType == typeof(int))
        {
            return seed;
        }

        if (keyType == typeof(long))
        {
            return (long)seed;
        }

        if (keyType == typeof(Guid))
        {
            return new Guid(seed, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1);
        }

        if (keyType == typeof(byte))
        {
            return (byte)seed;
        }

        if (keyType == typeof(sbyte))
        {
            return (sbyte)seed;
        }

        if (keyType == typeof(short))
        {
            return (short)seed;
        }

        if (keyType == typeof(ushort))
        {
            return (ushort)seed;
        }

        if (keyType == typeof(uint))
        {
            return (uint)seed;
        }

        if (keyType == typeof(ulong))
        {
            return (ulong)seed;
        }

        if (keyType == typeof(decimal))
        {
            return (decimal)seed;
        }

        if (keyType == typeof(DateTime))
        {
            return DateTime.UnixEpoch.AddDays(seed);
        }

        if (keyType == typeof(DateTimeOffset))
        {
            return DateTimeOffset.UnixEpoch.AddDays(seed);
        }

        if (keyType == typeof(DateOnly))
        {
            return DateOnly.FromDayNumber(seed);
        }

        if (keyType == typeof(TimeOnly))
        {
            return TimeOnly.FromTimeSpan(TimeSpan.FromSeconds(seed));
        }

        if (keyType == typeof(string))
        {
            return $"__liveset_probe_{seed}__";
        }

        if (keyType == typeof(char))
        {
            return (char)(seed + 1);
        }

        throw new NotSupportedException($"Unsupported probe key type '{keyType}'.");
    }

    private static bool IsProbeableKeyType(Type keyType) =>
        keyType == typeof(string)
        || keyType == typeof(char)
        || LiveSubsetTranslator.IsPushableOrderType(keyType);
}
