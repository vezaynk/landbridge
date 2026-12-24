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

/// <summary>
/// The kind of string pattern operation accelerated by an <see cref="ILiveTextIndexer"/>. <see cref="LiveStringOperator"/> is
/// the same choice in a filter sent to a connector; convert by name, because the numbers differ.
/// </summary>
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
    /// Creates an ordered range indexer backed by <see cref="SortedSet{T}"/> using <see cref="Comparer{T}.Default"/> (accelerating
    /// <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, closed/open intervals, <c>==</c>, <c>IN</c>, and
    /// index-ordered <c>OrderBy</c>/<c>OrderByDescending</c> + <c>Take</c>/<c>Skip</c>).
    /// </summary>
    public static ILiveRangeIndexer<TValue> Ordered<TValue>(LiveIndexField<TValue> field = default) =>
        OrderedLiveIndexer<TValue>.Default;

    /// <summary>
    /// Creates an ordered range indexer backed by <see cref="SortedSet{T}"/> using <paramref name="comparer"/>.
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
    /// Creates a prefix indexer backed by <see cref="SortedSet{T}"/> and <see cref="StringComparer.OrdinalIgnoreCase"/>
    /// (accelerating <c>StartsWith</c> and <c>Equals</c> for both <see cref="StringComparison.OrdinalIgnoreCase"/> and
    /// <see cref="StringComparison.Ordinal"/>).
    /// </summary>
    public static ILiveTextIndexer Prefix() =>
        PrefixLiveIndexer.OrdinalIgnoreCase;

    /// <summary>
    /// Creates a prefix indexer backed by <see cref="SortedSet{T}"/> using <paramref name="comparison"/>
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
        new LiveSortedRangeStore<TValue, TKey>(_comparer);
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
    private readonly StringComparer _comparer;
    private readonly StringComparison _configuredComparison;

    private PrefixLiveIndexer(bool ignoreCase)
    {
        _ignoreCase = ignoreCase;
        _comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        _configuredComparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    public StringComparison ConfiguredComparison => _configuredComparison;

    public bool CanHandle(LiveTextQuery query, out bool isExact)
    {
        isExact = false;
        if (query.Pattern.Length == 0 || HasUnpairedSurrogate(query.Pattern))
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
            // Mark non-surrogate patterns exact (SortedSet uses StringComparer.OrdinalIgnoreCase directly,
            // matching StringComparison.OrdinalIgnoreCase on U+017F 'ſ', U+212A 'K', etc.); keep surrogate
            // patterns candidate-only as extra defense against stored unpaired surrogates.
            isExact = !ContainsSurrogate(query.Pattern);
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
        new Store<TKey>(_comparer, _configuredComparison);

    internal static bool EvaluateExactStringQuery(string value, LiveTextQuery query) =>
        query.Kind switch
        {
            LiveTextMatchKind.Equals => string.Equals(value, query.Pattern, query.Comparison),
            LiveTextMatchKind.StartsWith => value.StartsWith(query.Pattern, query.Comparison),
            LiveTextMatchKind.Contains => value.Contains(query.Pattern, query.Comparison),
            LiveTextMatchKind.EndsWith => value.EndsWith(query.Pattern, query.Comparison),
            _ => false,
        };

    private static bool ContainsSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsSurrogate(s[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasUnpairedSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(s[i]))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Store<TKey>(StringComparer comparer, StringComparison configuredComparison) : ILiveTextIndexStore<TKey>
        where TKey : notnull
    {
        private readonly SortedSet<PrefixBucket> _sorted = new(new PrefixBucketComparer(comparer));

        public void Set(TKey key, string value)
        {
            var probe = new PrefixBucket(value);
            if (_sorted.TryGetValue(probe, out var existing))
            {
                existing.Keys.Add(key);
                return;
            }

            probe.Keys.Add(key);
            _sorted.Add(probe);
        }

        public void Remove(TKey key, string value)
        {
            var probe = new PrefixBucket(value);
            if (_sorted.TryGetValue(probe, out var existing) && existing.Keys.Remove(key) && existing.Keys.Count == 0)
            {
                _sorted.Remove(probe);
            }
        }

        public IEnumerable<TKey> Lookup(LiveTextQuery query)
        {
            if (_sorted.Count == 0 || query.Pattern.Length == 0)
            {
                return [];
            }

            var probe = new PrefixBucket(query.Pattern);
            if (query.Kind == LiveTextMatchKind.Equals)
            {
                return _sorted.TryGetValue(probe, out var exact) ? exact.Keys : [];
            }

            var max = _sorted.Max!;
            if (comparer.Compare(query.Pattern, max.Representative) > 0)
            {
                return [];
            }

            return EnumeratePrefixMatches(probe, max, query.Pattern);
        }

        public void Clear() => _sorted.Clear();

        private IEnumerable<TKey> EnumeratePrefixMatches(PrefixBucket lower, PrefixBucket max, string pattern)
        {
            foreach (var bucket in _sorted.GetViewBetween(lower, max))
            {
                if (!bucket.Representative.StartsWith(pattern, configuredComparison))
                {
                    yield break;
                }

                foreach (var k in bucket.Keys)
                {
                    yield return k;
                }
            }
        }

        private sealed class PrefixBucket(string representative)
        {
            public string Representative { get; } = representative;
            public HashSet<TKey> Keys { get; } = [];
        }

        private sealed class PrefixBucketComparer(StringComparer inner) : IComparer<PrefixBucket>
        {
            public int Compare(PrefixBucket? x, PrefixBucket? y)
            {
                if (ReferenceEquals(x, y)) return 0;
                if (x is null) return -1;
                if (y is null) return 1;
                return inner.Compare(x.Representative, y.Representative);
            }
        }
    }
}

internal sealed class TrigramLiveIndexer : ILiveTextIndexer
{
    public static TrigramLiveIndexer Ordinal { get; } = new(ignoreCase: false);

    public static TrigramLiveIndexer OrdinalIgnoreCase { get; } = new(ignoreCase: true);

    private readonly bool _ignoreCase;
    private readonly StringComparer _comparer;

    private TrigramLiveIndexer(bool ignoreCase)
    {
        _ignoreCase = ignoreCase;
        _comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }

    public bool IsCandidateOnly => true;

    public bool CanHandle(LiveTextQuery query, out bool isExact)
    {
        isExact = false;
        if (query.Pattern.Length < 3 || !HasAnyWellFormedTrigram(query.Pattern))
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
        new Store<TKey>(_comparer);

    private static bool IsWellFormedTrigramWindow(ReadOnlySpan<char> w)
    {
        var c0 = w[0];
        var c1 = w[1];
        var c2 = w[2];
        if (!char.IsSurrogate(c0) && !char.IsSurrogate(c1) && !char.IsSurrogate(c2))
        {
            return true;
        }

        if (char.IsHighSurrogate(c0) && char.IsLowSurrogate(c1) && !char.IsSurrogate(c2))
        {
            return true;
        }

        return !char.IsSurrogate(c0) && char.IsHighSurrogate(c1) && char.IsLowSurrogate(c2);
    }

    private static bool HasAnyWellFormedTrigram(string text)
    {
        var span = text.AsSpan();
        var count = span.Length - 2;
        for (var i = 0; i < count; i++)
        {
            if (IsWellFormedTrigramWindow(span.Slice(i, 3)))
            {
                return true;
            }
        }

        return false;
    }

    private sealed class Store<TKey>(StringComparer comparer) : ILiveTextIndexStore<TKey>
        where TKey : notnull
    {
        private readonly Dictionary<string, HashSet<TKey>> _postings = new(comparer);

        public void Set(TKey key, string value)
        {
            if (value.Length < 3)
            {
                return;
            }

            var lookup = _postings.GetAlternateLookup<ReadOnlySpan<char>>();
            var span = value.AsSpan();
            var count = span.Length - 2;
            for (var i = 0; i < count; i++)
            {
                var window = span.Slice(i, 3);
                if (!IsWellFormedTrigramWindow(window))
                {
                    continue;
                }

                if (!lookup.TryGetValue(window, out var set))
                {
                    set = [];
                    lookup[window] = set;
                }

                set.Add(key);
            }
        }

        public void Remove(TKey key, string value)
        {
            if (value.Length < 3 || _postings.Count == 0)
            {
                return;
            }

            var lookup = _postings.GetAlternateLookup<ReadOnlySpan<char>>();
            var span = value.AsSpan();
            var count = span.Length - 2;
            for (var i = 0; i < count; i++)
            {
                var window = span.Slice(i, 3);
                if (!IsWellFormedTrigramWindow(window))
                {
                    continue;
                }

                if (lookup.TryGetValue(window, out var set) && set.Remove(key) && set.Count == 0)
                {
                    lookup.Remove(window);
                }
            }
        }

        public IEnumerable<TKey> Lookup(LiveTextQuery query)
        {
            var pattern = query.Pattern;
            if (pattern.Length < 3 || _postings.Count == 0)
            {
                return [];
            }

            var lookup = _postings.GetAlternateLookup<ReadOnlySpan<char>>();
            var span = pattern.AsSpan();
            var count = span.Length - 2;
            HashSet<TKey>? smallest = null;
            List<HashSet<TKey>>? others = null;

            for (var i = 0; i < count; i++)
            {
                var window = span.Slice(i, 3);
                if (!IsWellFormedTrigramWindow(window))
                {
                    continue;
                }

                if (!lookup.TryGetValue(window, out var posting) || posting.Count == 0)
                {
                    return [];
                }

                if (ReferenceEquals(posting, smallest) || (others is not null && ContainsReference(others, posting)))
                {
                    continue;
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

            return others is null ? smallest : IntersectSmallest(smallest, others);
        }

        public void Clear() => _postings.Clear();

        private static bool ContainsReference(List<HashSet<TKey>> list, HashSet<TKey> target)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], target))
                {
                    return true;
                }
            }

            return false;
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
/// Distinct-value ordered range store backed by .NET BCL <see cref="SortedSet{T}"/> (<c>GetViewBetween</c> and
/// <c>Reverse</c>), mapping ordered <typeparamref name="TValue"/> entries to tie-ordered <typeparamref name="TKey"/>
/// buckets without requiring <typeparamref name="TKey"/> to implement <see cref="IComparable{T}"/>.
/// </summary>
internal sealed class LiveSortedRangeStore<TValue, TKey>(IComparer<TValue> comparer) : ILiveRangeIndexStore<TValue, TKey>
    where TKey : notnull
{
    private static readonly bool KeyIsComparable =
        typeof(IComparable<TKey>).IsAssignableFrom(typeof(TKey))
        || typeof(IComparable).IsAssignableFrom(typeof(TKey));

    private readonly SortedSet<ValueBucket> _sorted = new(new ValueBucketComparer(comparer));

    public void Set(TKey key, TValue value)
    {
        var probe = new ValueBucket(value);
        if (_sorted.TryGetValue(probe, out var existing))
        {
            existing.Keys.Add(key);
            return;
        }

        probe.Keys = KeyBucket.Create(key);
        _sorted.Add(probe);
    }

    public void Remove(TKey key, TValue value)
    {
        var probe = new ValueBucket(value);
        if (!_sorted.TryGetValue(probe, out var existing))
        {
            return;
        }

        existing.Keys.Remove(key);
        if (existing.Keys.IsEmpty)
        {
            _sorted.Remove(probe);
        }
    }

    public void Clear() => _sorted.Clear();

    public IEnumerable<TKey> EnumerateRange(
        bool hasLower,
        [AllowNull] TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        [AllowNull] TValue upper,
        bool upperInclusive,
        bool descending = false)
    {
        if (_sorted.Count == 0)
        {
            return [];
        }

        if (hasLower && hasUpper)
        {
            var boundCmp = comparer.Compare(lower!, upper!);
            if (boundCmp > 0 || (boundCmp == 0 && (!lowerInclusive || !upperInclusive)))
            {
                return [];
            }
        }

        ValueBucket lowerProbe;
        if (!hasLower)
        {
            lowerProbe = _sorted.Min!;
        }
        else
        {
            var maxCmp = comparer.Compare(lower!, _sorted.Max!.Value);
            if (maxCmp > 0 || (maxCmp == 0 && !lowerInclusive))
            {
                return [];
            }

            lowerProbe = new ValueBucket(lower!);
        }

        ValueBucket upperProbe;
        if (!hasUpper)
        {
            upperProbe = _sorted.Max!;
        }
        else
        {
            var minCmp = comparer.Compare(upper!, _sorted.Min!.Value);
            if (minCmp < 0 || (minCmp == 0 && !upperInclusive))
            {
                return [];
            }

            upperProbe = new ValueBucket(upper!);
        }

        return EnumerateView(_sorted.GetViewBetween(lowerProbe, upperProbe), hasLower, lower!, lowerInclusive, hasUpper, upper!, upperInclusive, descending);
    }

    private IEnumerable<TKey> EnumerateView(
        SortedSet<ValueBucket> view,
        bool hasLower,
        TValue lower,
        bool lowerInclusive,
        bool hasUpper,
        TValue upper,
        bool upperInclusive,
        bool descending)
    {
        var sequence = descending ? view.Reverse() : view;
        foreach (var entry in sequence)
        {
            if (hasLower && !lowerInclusive && comparer.Compare(entry.Value, lower) == 0)
            {
                continue;
            }

            if (hasUpper && !upperInclusive && comparer.Compare(entry.Value, upper) == 0)
            {
                continue;
            }

            var bucket = entry.Keys;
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
        }
    }

    private sealed class ValueBucket(TValue value)
    {
        public TValue Value { get; } = value;
        public KeyBucket Keys;
    }

    private sealed class ValueBucketComparer(IComparer<TValue> inner) : IComparer<ValueBucket>
    {
        public int Compare(ValueBucket? x, ValueBucket? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            return inner.Compare(x.Value, y.Value);
        }
    }

    private struct KeyBucket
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
}
