using System.Collections;
using System.Diagnostics.CodeAnalysis;

namespace LiveSet;

/// <summary>
/// Base contract for a client-side secondary indexer over values of type <typeparamref name="TValue"/>,
/// registered via <c>LiveTableBuilder&lt;TRow, TKey&gt;.AddIndex(selector, indexer)</c>.
/// Implement one or more typed capability interfaces (<see cref="ILiveEqualityIndexer{TValue}"/>,
/// <see cref="ILiveRangeIndexer{TValue}"/>, <see cref="ILiveMultiValueIndexer{TCollection, TElement}"/>,
/// or <see cref="ILiveTextIndexer"/>).
/// </summary>
/// <typeparam name="TValue">The indexed property value type.</typeparam>
public interface ILiveIndexer<in TValue>
{
    /// <summary>
    /// When <see langword="true"/>, keys returned by this indexer's store are treated as a candidate superset and LiveSet
    /// always evaluates the query's exact C# predicate over those candidates before emitting rows.
    /// Candidate indexers must never produce false negatives for queries they accept.
    /// </summary>
    bool IsCandidateOnly => false;
}

/// <summary>
/// Typed capability contract for an equality (<c>==</c>, <c>is null</c>, and multi-value <c>IN</c>) client-side indexer.
/// </summary>
/// <typeparam name="TValue">The indexed property value type.</typeparam>
public interface ILiveEqualityIndexer<in TValue> : ILiveIndexer<TValue>
{
    /// <summary>
    /// For <see cref="string"/> indexers, the <see cref="System.StringComparison"/> used to group non-null strings
    /// (such as <see cref="System.StringComparison.Ordinal"/> or <see cref="System.StringComparison.OrdinalIgnoreCase"/>),
    /// or <see langword="null"/> for non-string or custom comparers.
    /// </summary>
    StringComparison? StringComparison => null;

    /// <summary>
    /// Whether this indexer uses default value equality (<see cref="EqualityComparer{T}.Default"/>).
    /// When <see langword="false"/> and <see cref="StringComparison"/> does not exactly match the query's comparison,
    /// LiveSet verifies the exact C# predicate over matched bucket candidates.
    /// </summary>
    bool UsesDefaultEquality => true;

    /// <summary>Returns <see langword="true"/> when two non-null values map to the same equality bucket.</summary>
    bool AreEqual(TValue left, TValue right);

    /// <summary>Creates a new single-threaded equality store for one table instance.</summary>
    ILiveEqualityIndexStore<TValue, TKey> CreateEqualityStore<TKey>()
        where TKey : notnull;
}

/// <summary>
/// Single-threaded, non-reactive storage backend for an <see cref="ILiveEqualityIndexer{TValue}"/>.
/// LiveSet's host handles lazy lifecycle, locking, <see langword="null"/> values, and change-set diffing automatically.
/// </summary>
/// <typeparam name="TValue">The non-null indexed value type.</typeparam>
/// <typeparam name="TKey">The table's primary key type.</typeparam>
public interface ILiveEqualityIndexStore<in TValue, TKey>
    where TKey : notnull
{
    /// <summary>Associates <paramref name="key"/> with non-null <paramref name="value"/>.</summary>
    void Set(TKey key, TValue value);

    /// <summary>Removes the association between <paramref name="key"/> and its previous non-null <paramref name="value"/>.</summary>
    void Remove(TKey key, TValue value);

    /// <summary>Returns all primary keys currently associated with <paramref name="value"/>'s bucket.</summary>
    IEnumerable<TKey> Lookup(TValue value);

    /// <summary>Removes all entries from the store.</summary>
    void Clear();
}

/// <summary>
/// Typed capability contract for an ordered range (<c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, intervals,
/// <c>==</c>, <c>IN</c>, and index-ordered <c>OrderBy</c> + <c>Take</c>/<c>Skip</c>) client-side indexer.
/// </summary>
/// <typeparam name="TValue">The indexed property value type.</typeparam>
public interface ILiveRangeIndexer<in TValue> : ILiveIndexer<TValue>
{
    /// <summary>
    /// Whether this indexer's ordering matches <see cref="Comparer{T}.Default"/>.
    /// </summary>
    bool UsesDefaultOrdering => true;

    /// <summary>
    /// Optional underlying comparer object (for example <see cref="StringComparer.OrdinalIgnoreCase"/>) so
    /// <c>OrderBy(selector, comparer)</c> queries passing the same comparer can use index-ordered Top-K scans.
    /// </summary>
    object? ComparerInstance => null;

    /// <summary>
    /// For <see cref="string"/> range indexers backed by a well-known <see cref="StringComparer"/>, the corresponding
    /// <see cref="System.StringComparison"/>, or <see langword="null"/> otherwise.
    /// </summary>
    StringComparison? StringComparison => null;

    /// <summary>Compares two non-null values using this indexer's total pre-order.</summary>
    int Compare(TValue left, TValue right);

    /// <summary>Creates a new single-threaded ordered range store for one table instance.</summary>
    ILiveRangeIndexStore<TValue, TKey> CreateRangeStore<TKey>()
        where TKey : notnull;
}

/// <summary>
/// Single-threaded, non-reactive storage backend for an <see cref="ILiveRangeIndexer{TValue}"/>.
/// LiveSet's host handles lazy lifecycle, locking, <see langword="null"/> and <c>NaN</c> separation, boundary-delta
/// range panning, and Top-K window watermarking automatically.
/// </summary>
/// <typeparam name="TValue">The non-null indexed value type.</typeparam>
/// <typeparam name="TKey">The table's primary key type.</typeparam>
public interface ILiveRangeIndexStore<in TValue, TKey>
    where TKey : notnull
{
    /// <summary>Inserts <paramref name="key"/> at non-null <paramref name="value"/>.</summary>
    void Set(TKey key, TValue value);

    /// <summary>Removes <paramref name="key"/> at its previous non-null <paramref name="value"/>.</summary>
    void Remove(TKey key, TValue value);

    /// <summary>
    /// Lazily enumerates primary keys whose non-null values lie within the specified lower and upper bounds, in ascending
    /// (<paramref name="descending"/> = <see langword="false"/>) or descending (<paramref name="descending"/> = <see langword="true"/>)
    /// value order. When multiple keys share an equal value, ties should be yielded in ascending
    /// <see cref="Comparer{T}.Default"/> key order when <typeparamref name="TKey"/> is comparable.
    /// </summary>
    IEnumerable<TKey> EnumerateRange(
        bool hasLower,
        [AllowNull] TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        [AllowNull] TValue upper,
        bool upperInclusive,
        bool descending = false);

    /// <summary>Removes all entries from the store.</summary>
    void Clear();
}

/// <summary>
/// Typed capability contract for an inverted multi-value / collection-element (<c>r.Tags.Contains(x)</c>) client-side indexer.
/// </summary>
/// <typeparam name="TCollection">The row's collection property type.</typeparam>
/// <typeparam name="TElement">The element type stored inside the collection.</typeparam>
public interface ILiveMultiValueIndexer<in TCollection, TElement> : ILiveIndexer<TCollection>
{
    /// <summary>
    /// For <see cref="string"/> element indexers, the <see cref="System.StringComparison"/> used to compare elements,
    /// or <see langword="null"/> for non-string or custom comparers.
    /// </summary>
    StringComparison? StringComparison => null;

    /// <summary>Whether element equality matches <see cref="EqualityComparer{T}.Default"/>.</summary>
    bool UsesDefaultEquality => true;

    /// <summary>Extracts the sequence of elements from <paramref name="collection"/>, or <see langword="null"/> if empty/null.</summary>
    IEnumerable<TElement>? ExtractElements(TCollection collection);

    /// <summary>Returns <see langword="true"/> when two non-null elements belong to the same bucket.</summary>
    bool AreElementsEqual(TElement left, TElement right);

    /// <summary>Creates a new single-threaded multi-value store for one table instance.</summary>
    ILiveMultiValueIndexStore<TElement, TKey> CreateMultiValueStore<TKey>()
        where TKey : notnull;
}

/// <summary>
/// Single-threaded, non-reactive storage backend for an <see cref="ILiveMultiValueIndexer{TCollection, TElement}"/>.
/// </summary>
/// <typeparam name="TElement">The non-null element type.</typeparam>
/// <typeparam name="TKey">The table's primary key type.</typeparam>
public interface ILiveMultiValueIndexStore<in TElement, TKey>
    where TKey : notnull
{
    /// <summary>Adds <paramref name="key"/> to the posting list for non-null <paramref name="element"/>.</summary>
    void Add(TKey key, TElement element);

    /// <summary>Removes <paramref name="key"/> from the posting list for non-null <paramref name="element"/>.</summary>
    void Remove(TKey key, TElement element);

    /// <summary>Returns all primary keys currently associated with <paramref name="element"/>.</summary>
    IEnumerable<TKey> Lookup(TElement element);

    /// <summary>Removes all entries from the store.</summary>
    void Clear();
}

/// <summary>The kind of string pattern operation accelerated by an <see cref="ILiveTextIndexer"/>.</summary>
public enum LiveTextMatchKind
{
    /// <summary>Full-string equality (<c>string.Equals</c> / <c>==</c>).</summary>
    Equals = 0,

    /// <summary>Prefix match (<c>string.StartsWith</c>).</summary>
    StartsWith = 1,

    /// <summary>Substring match (<c>string.Contains</c>).</summary>
    Contains = 2,

    /// <summary>Suffix match (<c>string.EndsWith</c>).</summary>
    EndsWith = 3,
}

/// <summary>A normalized string query passed to an <see cref="ILiveTextIndexer"/>.</summary>
/// <param name="Kind">The string match operation.</param>
/// <param name="Pattern">The non-null search needle.</param>
/// <param name="Comparison">The requested <see cref="System.StringComparison"/>.</param>
public readonly record struct LiveTextQuery(
    LiveTextMatchKind Kind,
    string Pattern,
    StringComparison Comparison);

/// <summary>
/// Typed capability contract for a text / substring / prefix (<c>StartsWith</c>, <c>Contains</c>, <c>EndsWith</c>,
/// <c>Equals</c>) client-side indexer over <see cref="string"/> properties.
/// </summary>
public interface ILiveTextIndexer : ILiveIndexer<string?>
{
    /// <summary>
    /// Returns <see langword="true"/> when this text indexer can answer <paramref name="query"/> without false negatives.
    /// Set <paramref name="isExact"/> to <see langword="false"/> when the store returns a candidate superset (such as a
    /// trigram index) so LiveSet verifies the exact C# predicate over returned candidates.
    /// </summary>
    bool CanHandle(LiveTextQuery query, out bool isExact);

    /// <summary>
    /// Fast single-row check returning <see langword="true"/> if <paramref name="value"/> matches (or is a candidate for)
    /// <paramref name="query"/>.
    /// </summary>
    bool Matches(string? value, LiveTextQuery query);

    /// <summary>Creates a new single-threaded text index store for one table instance.</summary>
    ILiveTextIndexStore<TKey> CreateTextStore<TKey>()
        where TKey : notnull;
}

/// <summary>
/// Single-threaded, non-reactive storage backend for an <see cref="ILiveTextIndexer"/>.
/// </summary>
/// <typeparam name="TKey">The table's primary key type.</typeparam>
public interface ILiveTextIndexStore<TKey>
    where TKey : notnull
{
    /// <summary>Indexes non-null <paramref name="value"/> for <paramref name="key"/>.</summary>
    void Set(TKey key, string value);

    /// <summary>Removes non-null <paramref name="value"/> for <paramref name="key"/>.</summary>
    void Remove(TKey key, string value);

    /// <summary>Returns primary keys matching (or candidate-matching) <paramref name="query"/>.</summary>
    IEnumerable<TKey> Lookup(LiveTextQuery query);

    /// <summary>Removes all entries from the store.</summary>
    void Clear();
}

/// <summary>
/// Type-inference witness parameter enabling zero-type-argument method-group registration such as
/// <c>t.AddIndex(r =&gt; r.CreatedAt, LiveIndexer.Ordered)</c> alongside direct <c>LiveIndexer.Ordered&lt;T&gt;()</c> calls.
/// </summary>
/// <typeparam name="TValue">The indexed value type inferred from the property selector.</typeparam>
public readonly struct LiveIndexField<TValue>;

/// <summary>
/// Built-in client-side indexers for <c>LiveTableBuilder&lt;TRow, TKey&gt;.AddIndex(selector, indexer)</c>.
/// </summary>
public static class LiveIndexer
{
    /// <summary>
    /// Creates an <c>O(1)</c> hash equality indexer using <see cref="EqualityComparer{T}.Default"/> (accelerating
    /// <c>==</c>, <c>is null</c>, and multi-value <c>IN</c>).
    /// </summary>
    public static ILiveEqualityIndexer<TValue> Hash<TValue>(LiveIndexField<TValue> field = default) =>
        HashLiveIndexer<TValue>.Default;

    /// <summary>
    /// Creates an <c>O(1)</c> hash equality indexer using <paramref name="comparer"/> (for example
    /// <see cref="StringComparer.OrdinalIgnoreCase"/>).
    /// </summary>
    public static ILiveEqualityIndexer<TValue> Hash<TValue>(IEqualityComparer<TValue> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        return ReferenceEquals(comparer, EqualityComparer<TValue>.Default)
            ? HashLiveIndexer<TValue>.Default
            : new HashLiveIndexer<TValue>(comparer, isDefault: false);
    }

    /// <summary>
    /// Creates a leaf-linked B+Tree ordered range indexer using <see cref="Comparer{T}.Default"/> (accelerating
    /// <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, closed/open intervals, <c>==</c>, <c>IN</c>, and
    /// index-ordered <c>OrderBy</c>/<c>OrderByDescending</c> + <c>Take</c>/<c>Skip</c>).
    /// </summary>
    public static ILiveRangeIndexer<TValue> Ordered<TValue>(LiveIndexField<TValue> field = default) =>
        OrderedLiveIndexer<TValue>.Default;

    /// <summary>
    /// Creates a leaf-linked B+Tree ordered range indexer using <paramref name="comparer"/>.
    /// </summary>
    public static ILiveRangeIndexer<TValue> Ordered<TValue>(IComparer<TValue> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        return ReferenceEquals(comparer, Comparer<TValue>.Default)
            ? OrderedLiveIndexer<TValue>.Default
            : new OrderedLiveIndexer<TValue>(comparer, isDefault: false);
    }

    /// <summary>
    /// Creates an <c>O(1)</c> inverted multi-value indexer over collection properties (accelerating
    /// <c>row.Tags.Contains(value)</c>) using <see cref="EqualityComparer{T}.Default"/>.
    /// </summary>
    public static ILiveMultiValueIndexer<IEnumerable<TElement>?, TElement> Elements<TElement>(LiveIndexField<TElement> field = default) =>
        ElementsLiveIndexer<TElement>.Default;

    /// <summary>
    /// Creates an <c>O(1)</c> inverted multi-value indexer over collection properties (accelerating
    /// <c>row.Tags.Contains(value)</c>) using <paramref name="comparer"/>.
    /// </summary>
    public static ILiveMultiValueIndexer<IEnumerable<TElement>?, TElement> Elements<TElement>(IEqualityComparer<TElement> comparer)
    {
        ArgumentNullException.ThrowIfNull(comparer);
        return ReferenceEquals(comparer, EqualityComparer<TElement>.Default)
            ? ElementsLiveIndexer<TElement>.Default
            : new ElementsLiveIndexer<TElement>(comparer, isDefault: false);
    }

    /// <summary>
    /// Creates a character-trie prefix indexer using <see cref="StringComparison.OrdinalIgnoreCase"/> (accelerating
    /// <c>StartsWith</c> and <c>Equals</c> for both <see cref="StringComparison.OrdinalIgnoreCase"/> and
    /// <see cref="StringComparison.Ordinal"/>).
    /// </summary>
    public static ILiveTextIndexer Prefix() =>
        PrefixLiveIndexer.OrdinalIgnoreCase;

    /// <summary>
    /// Creates a character-trie prefix indexer using <paramref name="comparison"/>
    /// (<see cref="StringComparison.Ordinal"/> or <see cref="StringComparison.OrdinalIgnoreCase"/>).
    /// </summary>
    public static ILiveTextIndexer Prefix(StringComparison comparison) =>
        comparison switch
        {
            StringComparison.Ordinal => PrefixLiveIndexer.Ordinal,
            StringComparison.OrdinalIgnoreCase => PrefixLiveIndexer.OrdinalIgnoreCase,
            _ => throw new ArgumentOutOfRangeException(
                nameof(comparison),
                comparison,
                "LiveIndexer.Prefix supports StringComparison.Ordinal and StringComparison.OrdinalIgnoreCase."),
        };

    /// <summary>
    /// Creates an inverted 3-gram substring indexer using <see cref="StringComparison.OrdinalIgnoreCase"/> (accelerating
    /// <c>Contains</c>, <c>StartsWith</c>, <c>EndsWith</c>, and <c>Equals</c> for patterns of 3 or more characters).
    /// </summary>
    public static ILiveTextIndexer Trigram() =>
        TrigramLiveIndexer.OrdinalIgnoreCase;

    /// <summary>
    /// Creates an inverted 3-gram substring indexer using <paramref name="comparison"/>
    /// (<see cref="StringComparison.Ordinal"/> or <see cref="StringComparison.OrdinalIgnoreCase"/>).
    /// </summary>
    public static ILiveTextIndexer Trigram(StringComparison comparison) =>
        comparison switch
        {
            StringComparison.Ordinal => TrigramLiveIndexer.Ordinal,
            StringComparison.OrdinalIgnoreCase => TrigramLiveIndexer.OrdinalIgnoreCase,
            _ => throw new ArgumentOutOfRangeException(
                nameof(comparison),
                comparison,
                "LiveIndexer.Trigram supports StringComparison.Ordinal and StringComparison.OrdinalIgnoreCase."),
        };

    internal static StringComparison? TryRecognizeStringComparer(object? comparer)
    {
        if (ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            return StringComparison.Ordinal;
        }

        if (ReferenceEquals(comparer, StringComparer.OrdinalIgnoreCase))
        {
            return StringComparison.OrdinalIgnoreCase;
        }

        if (ReferenceEquals(comparer, StringComparer.InvariantCulture))
        {
            return StringComparison.InvariantCulture;
        }

        if (ReferenceEquals(comparer, StringComparer.InvariantCultureIgnoreCase))
        {
            return StringComparison.InvariantCultureIgnoreCase;
        }

        return null;
    }
}

internal interface IMultiValueRegisteredIndexFactory<in TCollection>
{
    IRegisteredTableIndex<TRow, TKey> CreateRegistered<TRow, TKey>(
        System.Reflection.PropertyInfo property,
        Func<TRow, TCollection> selector)
        where TRow : notnull
        where TKey : notnull;
}

internal sealed class HashLiveIndexer<TValue> : ILiveEqualityIndexer<TValue>
{
    public static HashLiveIndexer<TValue> Default { get; } =
        new(EqualityComparer<TValue>.Default, isDefault: true);

    private readonly IEqualityComparer<TValue> _comparer;
    private readonly StringComparison? _stringComparison;
    private readonly bool _usesDefaultEquality;

    public HashLiveIndexer(IEqualityComparer<TValue> comparer, bool isDefault)
    {
        _comparer = comparer;
        _stringComparison = typeof(TValue) == typeof(string)
            ? (isDefault ? System.StringComparison.Ordinal : LiveIndexer.TryRecognizeStringComparer(comparer))
            : null;
        _usesDefaultEquality = isDefault || (typeof(TValue) == typeof(string) && _stringComparison == System.StringComparison.Ordinal);
    }

    public StringComparison? StringComparison => _stringComparison;

    public bool UsesDefaultEquality => _usesDefaultEquality;

    public bool AreEqual(TValue left, TValue right) => _comparer.Equals(left, right);

    public ILiveEqualityIndexStore<TValue, TKey> CreateEqualityStore<TKey>()
        where TKey : notnull =>
        new Store<TKey>(_comparer);

    private readonly record struct NonNullBox(TValue Value);

    private sealed class BoxComparer(IEqualityComparer<TValue> inner) : IEqualityComparer<NonNullBox>
    {
        public bool Equals(NonNullBox x, NonNullBox y) => inner.Equals(x.Value, y.Value);

        public int GetHashCode(NonNullBox obj) => obj.Value is null ? 0 : inner.GetHashCode(obj.Value);
    }

    private sealed class Store<TKey>(IEqualityComparer<TValue> comparer) : ILiveEqualityIndexStore<TValue, TKey>
        where TKey : notnull
    {
        private readonly Dictionary<NonNullBox, HashSet<TKey>> _buckets = new(new BoxComparer(comparer));

        public void Set(TKey key, TValue value)
        {
            var k = new NonNullBox(value);
            if (!_buckets.TryGetValue(k, out var set))
            {
                set = [];
                _buckets.Add(k, set);
            }

            set.Add(key);
        }

        public void Remove(TKey key, TValue value)
        {
            var k = new NonNullBox(value);
            if (_buckets.TryGetValue(k, out var set) && set.Remove(key) && set.Count == 0)
            {
                _buckets.Remove(k);
            }
        }

        public IEnumerable<TKey> Lookup(TValue value) =>
            _buckets.TryGetValue(new NonNullBox(value), out var set) ? set : [];

        public void Clear() => _buckets.Clear();
    }
}

internal sealed class OrderedLiveIndexer<TValue> : ILiveRangeIndexer<TValue>
{
    public static OrderedLiveIndexer<TValue> Default { get; } =
        new(Comparer<TValue>.Default, isDefault: true);

    private readonly IComparer<TValue> _comparer;
    private readonly bool _usesDefaultOrdering;
    private readonly StringComparison? _stringComparison;

    public OrderedLiveIndexer(IComparer<TValue> comparer, bool isDefault)
    {
        _comparer = comparer;
        _usesDefaultOrdering = isDefault;
        _stringComparison = typeof(TValue) == typeof(string)
            ? LiveIndexer.TryRecognizeStringComparer(comparer)
            : null;
    }

    public bool UsesDefaultOrdering => _usesDefaultOrdering;

    public object? ComparerInstance => _comparer;

    public StringComparison? StringComparison => _stringComparison;

    public int Compare(TValue left, TValue right) => _comparer.Compare(left, right);

    public ILiveRangeIndexStore<TValue, TKey> CreateRangeStore<TKey>()
        where TKey : notnull =>
        new LiveBTree<TValue, TKey>(_comparer);
}

internal sealed class ElementsLiveIndexer<TElement>
    : ILiveMultiValueIndexer<IEnumerable<TElement>?, TElement>, IMultiValueRegisteredIndexFactory<IEnumerable<TElement>?>
{
    public static ElementsLiveIndexer<TElement> Default { get; } =
        new(EqualityComparer<TElement>.Default, isDefault: true);

    private readonly IEqualityComparer<TElement> _comparer;
    private readonly StringComparison? _stringComparison;
    private readonly bool _usesDefaultEquality;

    public ElementsLiveIndexer(IEqualityComparer<TElement> comparer, bool isDefault)
    {
        _comparer = comparer;
        _stringComparison = typeof(TElement) == typeof(string)
            ? (isDefault ? System.StringComparison.Ordinal : LiveIndexer.TryRecognizeStringComparer(comparer))
            : null;
        _usesDefaultEquality = isDefault || (typeof(TElement) == typeof(string) && _stringComparison == System.StringComparison.Ordinal);
    }

    public StringComparison? StringComparison => _stringComparison;

    public bool UsesDefaultEquality => _usesDefaultEquality;

    public IEnumerable<TElement>? ExtractElements(IEnumerable<TElement>? collection) => collection;

    public bool AreElementsEqual(TElement left, TElement right) => _comparer.Equals(left, right);

    public ILiveMultiValueIndexStore<TElement, TKey> CreateMultiValueStore<TKey>()
        where TKey : notnull =>
        new Store<TKey>(_comparer);

    public IRegisteredTableIndex<TRow, TKey> CreateRegistered<TRow, TKey>(
        System.Reflection.PropertyInfo property,
        Func<TRow, IEnumerable<TElement>?> selector)
        where TRow : notnull
        where TKey : notnull =>
        new RegisteredMultiValueTableIndex<TRow, TKey, IEnumerable<TElement>?, TElement>(property, selector, this);

    private readonly record struct NonNullElementBox(TElement Value);

    private sealed class ElementBoxComparer(IEqualityComparer<TElement> inner) : IEqualityComparer<NonNullElementBox>
    {
        public bool Equals(NonNullElementBox x, NonNullElementBox y) => inner.Equals(x.Value, y.Value);

        public int GetHashCode(NonNullElementBox obj) => obj.Value is null ? 0 : inner.GetHashCode(obj.Value);
    }

    private sealed class Store<TKey>(IEqualityComparer<TElement> comparer) : ILiveMultiValueIndexStore<TElement, TKey>
        where TKey : notnull
    {
        private readonly Dictionary<NonNullElementBox, HashSet<TKey>> _buckets = new(new ElementBoxComparer(comparer));

        public void Add(TKey key, TElement element)
        {
            var k = new NonNullElementBox(element);
            if (!_buckets.TryGetValue(k, out var set))
            {
                set = [];
                _buckets.Add(k, set);
            }

            set.Add(key);
        }

        public void Remove(TKey key, TElement element)
        {
            var k = new NonNullElementBox(element);
            if (_buckets.TryGetValue(k, out var set) && set.Remove(key) && set.Count == 0)
            {
                _buckets.Remove(k);
            }
        }

        public IEnumerable<TKey> Lookup(TElement element) =>
            _buckets.TryGetValue(new NonNullElementBox(element), out var set) ? set : [];

        public void Clear() => _buckets.Clear();
    }
}

internal sealed class PrefixLiveIndexer : ILiveTextIndexer
{
    public static PrefixLiveIndexer Ordinal { get; } = new(ignoreCase: false);

    public static PrefixLiveIndexer OrdinalIgnoreCase { get; } = new(ignoreCase: true);

    private readonly bool _ignoreCase;

    private PrefixLiveIndexer(bool ignoreCase) => _ignoreCase = ignoreCase;

    public StringComparison ConfiguredComparison =>
        _ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public bool CanHandle(LiveTextQuery query, out bool isExact)
    {
        isExact = false;
        if (query.Pattern.Length == 0)
        {
            return false;
        }

        if (query.Kind is not (LiveTextMatchKind.StartsWith or LiveTextMatchKind.Equals))
        {
            return false;
        }

        if (!_ignoreCase)
        {
            if (query.Comparison == StringComparison.Ordinal)
            {
                isExact = true;
                return true;
            }

            return false;
        }

        if (query.Comparison == StringComparison.OrdinalIgnoreCase)
        {
            // Fold with ToUpperInvariant; mark candidate-only if pattern contains non-ASCII chars so full ICU
            // OrdinalIgnoreCase semantics are always verified exactly.
            isExact = IsAscii(query.Pattern);
            return true;
        }

        if (query.Comparison == StringComparison.Ordinal)
        {
            isExact = false;
            return true;
        }

        return false;
    }

    public bool Matches(string? value, LiveTextQuery query) =>
        value is not null && EvaluateExactStringQuery(value, query);

    public ILiveTextIndexStore<TKey> CreateTextStore<TKey>()
        where TKey : notnull =>
        new Store<TKey>(_ignoreCase);

    internal static bool EvaluateExactStringQuery(string value, LiveTextQuery query) =>
        query.Kind switch
        {
            LiveTextMatchKind.Equals => string.Equals(value, query.Pattern, query.Comparison),
            LiveTextMatchKind.StartsWith => value.StartsWith(query.Pattern, query.Comparison),
            LiveTextMatchKind.Contains => value.Contains(query.Pattern, query.Comparison),
            LiveTextMatchKind.EndsWith => value.EndsWith(query.Pattern, query.Comparison),
            _ => false,
        };

    private static bool IsAscii(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] > 0x7F)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class Store<TKey>(bool ignoreCase) : ILiveTextIndexStore<TKey>
        where TKey : notnull
    {
        private readonly TrieNode _root = new();

        public void Set(TKey key, string value)
        {
            var node = _root;
            node.SubtreeCount++;
            for (var i = 0; i < value.Length; i++)
            {
                var ch = Fold(value[i]);
                node.Children ??= [];
                if (!node.Children.TryGetValue(ch, out var child))
                {
                    child = new TrieNode();
                    node.Children.Add(ch, child);
                }

                child.SubtreeCount++;
                node = child;
            }

            (node.TerminalKeys ??= []).Add(key);
        }

        public void Remove(TKey key, string value)
        {
            var path = new (TrieNode Parent, char Char, TrieNode Child)[value.Length];
            var node = _root;
            for (var i = 0; i < value.Length; i++)
            {
                var ch = Fold(value[i]);
                if (node.Children is null || !node.Children.TryGetValue(ch, out var child))
                {
                    return;
                }

                path[i] = (node, ch, child);
                node = child;
            }

            if (node.TerminalKeys is null || !node.TerminalKeys.Remove(key))
            {
                return;
            }

            if (node.TerminalKeys.Count == 0)
            {
                node.TerminalKeys = null;
            }

            _root.SubtreeCount--;
            for (var i = path.Length - 1; i >= 0; i--)
            {
                var (parent, ch, child) = path[i];
                child.SubtreeCount--;
                if (child.SubtreeCount <= 0)
                {
                    parent.Children!.Remove(ch);
                    if (parent.Children.Count == 0)
                    {
                        parent.Children = null;
                    }
                }
            }
        }

        public IEnumerable<TKey> Lookup(LiveTextQuery query)
        {
            var node = _root;
            var pattern = query.Pattern;
            for (var i = 0; i < pattern.Length; i++)
            {
                var ch = Fold(pattern[i]);
                if (node.Children is null || !node.Children.TryGetValue(ch, out var child))
                {
                    return [];
                }

                node = child;
            }

            if (query.Kind == LiveTextMatchKind.Equals)
            {
                return node.TerminalKeys is { Count: > 0 } exact ? exact : [];
            }

            return EnumerateSubtree(node);
        }

        public void Clear()
        {
            _root.Children = null;
            _root.TerminalKeys = null;
            _root.SubtreeCount = 0;
        }

        private char Fold(char c) => ignoreCase ? char.ToUpperInvariant(c) : c;

        private static IEnumerable<TKey> EnumerateSubtree(TrieNode start)
        {
            var stack = new Stack<TrieNode>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var n = stack.Pop();
                if (n.TerminalKeys is { Count: > 0 } keys)
                {
                    foreach (var k in keys)
                    {
                        yield return k;
                    }
                }

                if (n.Children is { Count: > 0 } children)
                {
                    foreach (var child in children.Values)
                    {
                        stack.Push(child);
                    }
                }
            }
        }

        private sealed class TrieNode
        {
            public Dictionary<char, TrieNode>? Children;
            public HashSet<TKey>? TerminalKeys;
            public int SubtreeCount;
        }
    }
}

internal sealed class TrigramLiveIndexer : ILiveTextIndexer
{
    public static TrigramLiveIndexer Ordinal { get; } = new(ignoreCase: false);

    public static TrigramLiveIndexer OrdinalIgnoreCase { get; } = new(ignoreCase: true);

    private readonly bool _ignoreCase;

    private TrigramLiveIndexer(bool ignoreCase) => _ignoreCase = ignoreCase;

    public bool IsCandidateOnly => true;

    public bool CanHandle(LiveTextQuery query, out bool isExact)
    {
        isExact = false;
        if (query.Pattern.Length < 3)
        {
            return false;
        }

        if (!_ignoreCase)
        {
            return query.Comparison == StringComparison.Ordinal;
        }

        return query.Comparison is StringComparison.OrdinalIgnoreCase or StringComparison.Ordinal;
    }

    public bool Matches(string? value, LiveTextQuery query) =>
        value is not null && PrefixLiveIndexer.EvaluateExactStringQuery(value, query);

    public ILiveTextIndexStore<TKey> CreateTextStore<TKey>()
        where TKey : notnull =>
        new Store<TKey>(_ignoreCase);

    private readonly record struct TrigramKey(char C0, char C1, char C2);

    private sealed class Store<TKey>(bool ignoreCase) : ILiveTextIndexStore<TKey>
        where TKey : notnull
    {
        private readonly Dictionary<TrigramKey, HashSet<TKey>> _postings = [];

        public void Set(TKey key, string value)
        {
            if (value.Length < 3)
            {
                return;
            }

            foreach (var tri in ExtractUniqueTrigrams(value))
            {
                if (!_postings.TryGetValue(tri, out var set))
                {
                    set = [];
                    _postings.Add(tri, set);
                }

                set.Add(key);
            }
        }

        public void Remove(TKey key, string value)
        {
            if (value.Length < 3)
            {
                return;
            }

            foreach (var tri in ExtractUniqueTrigrams(value))
            {
                if (_postings.TryGetValue(tri, out var set) && set.Remove(key) && set.Count == 0)
                {
                    _postings.Remove(tri);
                }
            }
        }

        public IEnumerable<TKey> Lookup(LiveTextQuery query)
        {
            var pattern = query.Pattern;
            if (pattern.Length < 3)
            {
                return [];
            }

            var trigrams = ExtractUniqueTrigrams(pattern);
            HashSet<TKey>? smallest = null;
            List<HashSet<TKey>>? others = null;

            foreach (var tri in trigrams)
            {
                if (!_postings.TryGetValue(tri, out var posting) || posting.Count == 0)
                {
                    return [];
                }

                if (smallest is null)
                {
                    smallest = posting;
                }
                else if (posting.Count < smallest.Count)
                {
                    (others ??= []).Add(smallest);
                    smallest = posting;
                }
                else
                {
                    (others ??= []).Add(posting);
                }
            }

            if (smallest is null)
            {
                return [];
            }

            if (others is null)
            {
                return smallest;
            }

            return IntersectSmallest(smallest, others);
        }

        public void Clear() => _postings.Clear();

        private HashSet<TrigramKey> ExtractUniqueTrigrams(string text)
        {
            var count = text.Length - 2;
            var set = new HashSet<TrigramKey>(count);
            for (var i = 0; i < count; i++)
            {
                var c0 = ignoreCase ? char.ToUpperInvariant(text[i]) : text[i];
                var c1 = ignoreCase ? char.ToUpperInvariant(text[i + 1]) : text[i + 1];
                var c2 = ignoreCase ? char.ToUpperInvariant(text[i + 2]) : text[i + 2];
                set.Add(new TrigramKey(c0, c1, c2));
            }

            return set;
        }

        private static IEnumerable<TKey> IntersectSmallest(HashSet<TKey> smallest, List<HashSet<TKey>> others)
        {
            foreach (var candidate in smallest)
            {
                var inAll = true;
                for (var i = 0; i < others.Count; i++)
                {
                    if (!others[i].Contains(candidate))
                    {
                        inAll = false;
                        break;
                    }
                }

                if (inAll)
                {
                    yield return candidate;
                }
            }
        }
    }
}

/// <summary>
/// Leaf-linked distinct-value B+Tree mapping ordered <typeparamref name="TValue"/> entries to tie-ordered
/// <typeparamref name="TKey"/> buckets, supporting <c>O(log N + K)</c> forward and reverse range scans and <c>O(1)</c>
/// unbounded min/max cursor starts.
/// </summary>
internal sealed class LiveBTree<TValue, TKey> : ILiveRangeIndexStore<TValue, TKey>
    where TKey : notnull
{
    private const int MaxEntries = 32;
    private static readonly bool KeyIsComparable =
        typeof(IComparable<TKey>).IsAssignableFrom(typeof(TKey))
        || typeof(IComparable).IsAssignableFrom(typeof(TKey));

    private readonly IComparer<TValue> _comparer;
    private Node _root;
    private LeafNode _firstLeaf;
    private LeafNode _lastLeaf;

    public LiveBTree(IComparer<TValue> comparer)
    {
        _comparer = comparer;
        var leaf = new LeafNode();
        _root = leaf;
        _firstLeaf = leaf;
        _lastLeaf = leaf;
    }

    public void Set(TKey key, TValue value)
    {
        var split = InsertRecursive(_root, value, key);
        if (split is { } s)
        {
            var newRoot = new InternalNode();
            newRoot.Children[0] = _root;
            newRoot.Children[1] = s.RightNode;
            newRoot.Separators[0] = s.Separator;
            newRoot.ChildCount = 2;
            _root = newRoot;
        }
    }

    public void Remove(TKey key, TValue value)
    {
        var becameEmpty = RemoveRecursive(_root, value, key);
        if (becameEmpty)
        {
            ResetEmptyRoot();
            return;
        }

        while (_root is InternalNode { ChildCount: 1 } singleRoot)
        {
            _root = singleRoot.Children[0]!;
        }
    }

    public void Clear() => ResetEmptyRoot();

    public IEnumerable<TKey> EnumerateRange(
        bool hasLower,
        [AllowNull] TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        [AllowNull] TValue upper,
        bool upperInclusive,
        bool descending = false)
    {
        if (hasLower && hasUpper)
        {
            var boundCmp = _comparer.Compare(lower!, upper!);
            if (boundCmp > 0 || (boundCmp == 0 && (!lowerInclusive || !upperInclusive)))
            {
                return [];
            }
        }

        return descending
            ? EnumerateDescending(hasLower, lower!, lowerInclusive, hasUpper, upper!, upperInclusive)
            : EnumerateAscending(hasLower, lower!, lowerInclusive, hasUpper, upper!, upperInclusive);
    }

    private void ResetEmptyRoot()
    {
        var leaf = new LeafNode();
        _root = leaf;
        _firstLeaf = leaf;
        _lastLeaf = leaf;
    }

    private IEnumerable<TKey> EnumerateAscending(
        bool hasLower,
        TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        TValue upper,
        bool upperInclusive)
    {
        LeafNode? leaf;
        int index;

        if (!hasLower)
        {
            leaf = _firstLeaf;
            index = 0;
        }
        else
        {
            leaf = FindLeaf(_root, lower);
            index = FindFirstSlot(leaf, lower, lowerInclusive);
        }

        while (leaf is not null)
        {
            while (index < leaf.Count)
            {
                if (hasUpper)
                {
                    var cmp = _comparer.Compare(leaf.Values[index], upper);
                    if (cmp > 0 || (cmp == 0 && !upperInclusive))
                    {
                        yield break;
                    }
                }

                var bucket = leaf.Buckets[index];
                if (bucket.HasSingle)
                {
                    yield return bucket.Single!;
                }
                else if (bucket.Multi is not null)
                {
                    foreach (var k in bucket.Multi)
                    {
                        yield return k;
                    }
                }

                index++;
            }

            leaf = leaf.Next;
            index = 0;
        }
    }

    private IEnumerable<TKey> EnumerateDescending(
        bool hasLower,
        TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        TValue upper,
        bool upperInclusive)
    {
        LeafNode? leaf;
        int index;

        if (!hasUpper)
        {
            leaf = _lastLeaf;
            index = leaf.Count - 1;
        }
        else
        {
            leaf = FindLeaf(_root, upper);
            index = FindLastSlot(leaf, upper, upperInclusive);
        }

        while (leaf is not null)
        {
            while (index >= 0)
            {
                if (hasLower)
                {
                    var cmp = _comparer.Compare(leaf.Values[index], lower);
                    if (cmp < 0 || (cmp == 0 && !lowerInclusive))
                    {
                        yield break;
                    }
                }

                // Ties within a single value bucket always yield in ascending TKey order to match SliceWindow!
                var bucket = leaf.Buckets[index];
                if (bucket.HasSingle)
                {
                    yield return bucket.Single!;
                }
                else if (bucket.Multi is not null)
                {
                    foreach (var k in bucket.Multi)
                    {
                        yield return k;
                    }
                }

                index--;
            }

            leaf = leaf.Prev;
            index = leaf is not null ? leaf.Count - 1 : -1;
        }
    }

    private readonly record struct SplitResult(TValue Separator, Node RightNode);

    private SplitResult? InsertRecursive(Node node, TValue value, TKey key)
    {
        if (node is LeafNode leaf)
        {
            var pos = BinarySearchLeaf(leaf, value, out var found);
            if (found)
            {
                leaf.Buckets[pos].Add(key);
                return null;
            }

            if (leaf.Count < MaxEntries)
            {
                InsertIntoLeaf(leaf, pos, value, KeyBucket.Create(key));
                return null;
            }

            return SplitAndInsertLeaf(leaf, pos, value, KeyBucket.Create(key));
        }

        var internalNode = (InternalNode)node;
        var childIndex = FindChildIndex(internalNode, value);
        var childSplit = InsertRecursive(internalNode.Children[childIndex]!, value, key);
        if (childSplit is not { } split)
        {
            return null;
        }

        if (internalNode.ChildCount <= MaxEntries)
        {
            InsertChildIntoInternal(internalNode, childIndex, split.Separator, split.RightNode);
            return null;
        }

        return SplitAndInsertInternal(internalNode, childIndex, split.Separator, split.RightNode);
    }

    private bool RemoveRecursive(Node node, TValue value, TKey key)
    {
        if (node is LeafNode leaf)
        {
            var pos = BinarySearchLeaf(leaf, value, out var found);
            if (!found)
            {
                return leaf.Count == 0;
            }

            leaf.Buckets[pos].Remove(key);
            if (!leaf.Buckets[pos].IsEmpty)
            {
                return false;
            }

            var last = leaf.Count - 1;
            if (pos < last)
            {
                Array.Copy(leaf.Values, pos + 1, leaf.Values, pos, last - pos);
                Array.Copy(leaf.Buckets, pos + 1, leaf.Buckets, pos, last - pos);
            }

            leaf.Values[last] = default!;
            leaf.Buckets[last] = default;
            leaf.Count = last;
            return last == 0;
        }

        var internalNode = (InternalNode)node;
        var childIndex = FindChildIndex(internalNode, value);
        var child = internalNode.Children[childIndex]!;
        var childEmpty = RemoveRecursive(child, value, key);
        if (!childEmpty)
        {
            return false;
        }

        if (child is LeafNode emptyLeaf)
        {
            UnlinkLeaf(emptyLeaf);
        }

        RemoveChildFromInternal(internalNode, childIndex);
        return internalNode.ChildCount == 0;
    }

    private void UnlinkLeaf(LeafNode leaf)
    {
        if (leaf.Prev is not null)
        {
            leaf.Prev.Next = leaf.Next;
        }
        else if (leaf.Next is not null)
        {
            _firstLeaf = leaf.Next;
        }

        if (leaf.Next is not null)
        {
            leaf.Next.Prev = leaf.Prev;
        }
        else if (leaf.Prev is not null)
        {
            _lastLeaf = leaf.Prev;
        }

        leaf.Prev = null;
        leaf.Next = null;
    }

    private LeafNode FindLeaf(Node node, TValue value)
    {
        var current = node;
        while (current is InternalNode internalNode)
        {
            current = internalNode.Children[FindChildIndex(internalNode, value)]!;
        }

        return (LeafNode)current;
    }

    private int FindChildIndex(InternalNode node, TValue value)
    {
        var lo = 0;
        var hi = node.ChildCount - 2;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var cmp = _comparer.Compare(value, node.Separators[mid]);
            if (cmp < 0)
            {
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return lo;
    }

    private int BinarySearchLeaf(LeafNode leaf, TValue value, out bool found)
    {
        var lo = 0;
        var hi = leaf.Count - 1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var cmp = _comparer.Compare(leaf.Values[mid], value);
            if (cmp == 0)
            {
                found = true;
                return mid;
            }

            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        found = false;
        return lo;
    }

    private int FindFirstSlot(LeafNode leaf, TValue lower, bool inclusive)
    {
        var pos = BinarySearchLeaf(leaf, lower, out var found);
        return found && !inclusive ? pos + 1 : pos;
    }

    private int FindLastSlot(LeafNode leaf, TValue upper, bool inclusive)
    {
        var pos = BinarySearchLeaf(leaf, upper, out var found);
        if (found)
        {
            return inclusive ? pos : pos - 1;
        }

        return pos - 1;
    }

    private static void InsertIntoLeaf(LeafNode leaf, int pos, TValue value, KeyBucket bucket)
    {
        if (pos < leaf.Count)
        {
            Array.Copy(leaf.Values, pos, leaf.Values, pos + 1, leaf.Count - pos);
            Array.Copy(leaf.Buckets, pos, leaf.Buckets, pos + 1, leaf.Count - pos);
        }

        leaf.Values[pos] = value;
        leaf.Buckets[pos] = bucket;
        leaf.Count++;
    }

    private SplitResult SplitAndInsertLeaf(LeafNode left, int pos, TValue value, KeyBucket bucket)
    {
        var tempValues = new TValue[MaxEntries + 1];
        var tempBuckets = new KeyBucket[MaxEntries + 1];

        Array.Copy(left.Values, 0, tempValues, 0, pos);
        Array.Copy(left.Buckets, 0, tempBuckets, 0, pos);
        tempValues[pos] = value;
        tempBuckets[pos] = bucket;
        Array.Copy(left.Values, pos, tempValues, pos + 1, MaxEntries - pos);
        Array.Copy(left.Buckets, pos, tempBuckets, pos + 1, MaxEntries - pos);

        var mid = (MaxEntries + 1) / 2;
        var rightCount = (MaxEntries + 1) - mid;
        var right = new LeafNode();

        Array.Clear(left.Values, 0, MaxEntries);
        Array.Clear(left.Buckets, 0, MaxEntries);
        Array.Copy(tempValues, 0, left.Values, 0, mid);
        Array.Copy(tempBuckets, 0, left.Buckets, 0, mid);
        left.Count = mid;

        Array.Copy(tempValues, mid, right.Values, 0, rightCount);
        Array.Copy(tempBuckets, mid, right.Buckets, 0, rightCount);
        right.Count = rightCount;

        right.Next = left.Next;
        right.Prev = left;
        if (left.Next is not null)
        {
            left.Next.Prev = right;
        }
        else
        {
            _lastLeaf = right;
        }

        left.Next = right;
        return new SplitResult(right.Values[0], right);
    }

    private static void InsertChildIntoInternal(InternalNode node, int leftChildIndex, TValue separator, Node rightChild)
    {
        var sepCount = node.ChildCount - 1;
        if (leftChildIndex < sepCount)
        {
            Array.Copy(node.Separators, leftChildIndex, node.Separators, leftChildIndex + 1, sepCount - leftChildIndex);
            Array.Copy(node.Children, leftChildIndex + 1, node.Children, leftChildIndex + 2, node.ChildCount - (leftChildIndex + 1));
        }

        node.Separators[leftChildIndex] = separator;
        node.Children[leftChildIndex + 1] = rightChild;
        node.ChildCount++;
    }

    private static SplitResult SplitAndInsertInternal(InternalNode left, int leftChildIndex, TValue separator, Node rightChild)
    {
        var totalSeps = left.ChildCount; // (ChildCount - 1) + 1
        var totalChildren = left.ChildCount + 1;
        var tempSeps = new TValue[totalSeps];
        var tempChildren = new Node[totalChildren];

        Array.Copy(left.Separators, 0, tempSeps, 0, leftChildIndex);
        tempSeps[leftChildIndex] = separator;
        Array.Copy(left.Separators, leftChildIndex, tempSeps, leftChildIndex + 1, (left.ChildCount - 1) - leftChildIndex);

        Array.Copy(left.Children, 0, tempChildren, 0, leftChildIndex + 1);
        tempChildren[leftChildIndex + 1] = rightChild;
        Array.Copy(left.Children, leftChildIndex + 1, tempChildren, leftChildIndex + 2, left.ChildCount - (leftChildIndex + 1));

        var midSepIndex = totalSeps / 2;
        var promotedSep = tempSeps[midSepIndex];
        var right = new InternalNode();

        Array.Clear(left.Separators, 0, left.Separators.Length);
        Array.Clear(left.Children, 0, left.Children.Length);
        Array.Copy(tempSeps, 0, left.Separators, 0, midSepIndex);
        Array.Copy(tempChildren, 0, left.Children, 0, midSepIndex + 1);
        left.ChildCount = midSepIndex + 1;

        var rightSepCount = totalSeps - (midSepIndex + 1);
        Array.Copy(tempSeps, midSepIndex + 1, right.Separators, 0, rightSepCount);
        Array.Copy(tempChildren, midSepIndex + 1, right.Children, 0, rightSepCount + 1);
        right.ChildCount = rightSepCount + 1;

        return new SplitResult(promotedSep, right);
    }

    private static void RemoveChildFromInternal(InternalNode node, int childIndex)
    {
        if (node.ChildCount == 1)
        {
            node.Children[0] = null;
            node.ChildCount = 0;
            return;
        }

        var oldSepCount = node.ChildCount - 1;
        var sepToRemove = childIndex == 0 ? 0 : childIndex - 1;
        if (sepToRemove < oldSepCount - 1)
        {
            Array.Copy(node.Separators, sepToRemove + 1, node.Separators, sepToRemove, (oldSepCount - 1) - sepToRemove);
        }

        node.Separators[oldSepCount - 1] = default!;

        if (childIndex < node.ChildCount - 1)
        {
            Array.Copy(node.Children, childIndex + 1, node.Children, childIndex, (node.ChildCount - 1) - childIndex);
        }

        node.Children[node.ChildCount - 1] = null;
        node.ChildCount--;
    }

    internal struct KeyBucket
    {
        public bool HasSingle;
        public TKey? Single;
        public ICollection<TKey>? Multi;

        public readonly bool IsEmpty => !HasSingle && (Multi is null || Multi.Count == 0);

        public static KeyBucket Create(TKey key) => new() { HasSingle = true, Single = key };

        public void Add(TKey key)
        {
            if (HasSingle)
            {
                if (EqualityComparer<TKey>.Default.Equals(Single!, key))
                {
                    return;
                }

                ICollection<TKey> set = KeyIsComparable ? new SortedSet<TKey>(Comparer<TKey>.Default) : new HashSet<TKey>();
                set.Add(Single!);
                set.Add(key);
                Single = default;
                HasSingle = false;
                Multi = set;
                return;
            }

            if (Multi is null)
            {
                HasSingle = true;
                Single = key;
                return;
            }

            Multi.Add(key);
        }

        public void Remove(TKey key)
        {
            if (HasSingle)
            {
                if (EqualityComparer<TKey>.Default.Equals(Single!, key))
                {
                    HasSingle = false;
                    Single = default;
                }

                return;
            }

            if (Multi is null)
            {
                return;
            }

            Multi.Remove(key);
            if (Multi.Count == 0)
            {
                Multi = null;
            }
        }
    }

    private abstract class Node;

    private sealed class LeafNode : Node
    {
        public readonly TValue[] Values = new TValue[MaxEntries];
        public readonly KeyBucket[] Buckets = new KeyBucket[MaxEntries];
        public int Count;
        public LeafNode? Prev;
        public LeafNode? Next;
    }

    private sealed class InternalNode : Node
    {
        public readonly TValue[] Separators = new TValue[MaxEntries];
        public readonly Node?[] Children = new Node?[MaxEntries + 1];
        public int ChildCount;
    }
}
