using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace LiveSet;

/// <summary>
/// Compiles an expression once per shape. Its constants (literals and the objects that captured variables live in) are
/// passed in as an array, so <c>t =&gt; t.OwnerId == userId</c> is compiled once for all users, and the compiled code
/// holds nothing of any of them.
/// </summary>
/// <typeparam name="TDelegate">The compiled code. Its last parameter is the array of constants.</typeparam>
internal static class CompiledExpressions<TDelegate>
    where TDelegate : Delegate
{
    /// <summary>
    /// Shapes come from the program's code, so there are few. This is for code that builds expressions itself, for example
    /// one <c>||</c> per selected item: what doesn't fit is compiled each time.
    /// </summary>
    internal const int Capacity = 1_000;

    private static readonly ConcurrentDictionary<ExpressionShape, TDelegate> Cache = new();

    internal static int Count => Cache.Count;

    /// <param name="body">The expression, which may use only <paramref name="parameters"/>.</param>
    /// <param name="parameters">The parameters of <typeparamref name="TDelegate"/>, except the last.</param>
    /// <param name="constants">What to pass as the last parameter.</param>
    public static TDelegate Get(Expression body, ReadOnlySpan<ParameterExpression> parameters, out object?[] constants)
    {
        // Where expressions are interpreted (Native AOT), there is little to save, and reading the constants from the array
        // makes each row slower.
        constants = [];
        if (!RuntimeFeature.IsDynamicCodeSupported || ExpressionShape.TryCreate(body, parameters, out constants) is not { } shape)
        {
            constants = [];
            return Expression.Lambda<TDelegate>(body, [.. parameters, Expression.Parameter(typeof(object?[]))]).Compile();
        }

        if (Cache.TryGetValue(shape, out var compiled))
        {
            return compiled;
        }

        var constantsParam = Expression.Parameter(typeof(object?[]), "constants");
        compiled = Expression.Lambda<TDelegate>(new ConstantLifter(constantsParam).Visit(body), [.. parameters, constantsParam]).Compile();
        return Cache.Count < Capacity ? Cache.GetOrAdd(shape, compiled) : compiled;
    }

    /// <summary>Reads each constant from the array, in the order <see cref="ExpressionShape"/> found them.</summary>
    private sealed class ConstantLifter(ParameterExpression constants) : ExpressionVisitor
    {
        private int _next;

        protected override Expression VisitConstant(ConstantExpression node) =>
            Expression.Convert(Expression.ArrayIndex(constants, Expression.Constant(_next++)), node.Type);
    }
}

/// <summary>Everything about an expression except the values of its constants, to compare it with another.</summary>
internal sealed class ExpressionShape : IEquatable<ExpressionShape>
{
    private readonly object?[] _parts;
    private readonly int _hash;

    private ExpressionShape(object?[] parts)
    {
        _parts = parts;
        var hash = new HashCode();
        foreach (var part in parts)
        {
            hash.Add(part);
        }

        _hash = hash.ToHashCode();
    }

    /// <summary>The shape, or <see langword="null"/> for an expression with a rare kind of node.</summary>
    public static ExpressionShape? TryCreate(Expression body, ReadOnlySpan<ParameterExpression> parameters, out object?[] constants)
    {
        var reader = new Reader();
        foreach (var parameter in parameters)
        {
            reader.Parameters.Add(parameter);
        }

        reader.Visit(body);
        constants = [.. reader.Constants];
        return reader.IsSupported ? new ExpressionShape([.. reader.Parts]) : null;
    }

    public bool Equals(ExpressionShape? other) =>
        other is not null && _hash == other._hash && _parts.AsSpan().SequenceEqual(other._parts);

    public override bool Equals(object? obj) => Equals(obj as ExpressionShape);

    public override int GetHashCode() => _hash;

    /// <summary>
    /// Writes down each node before its children: its kind and type, and what else tells it from another one. A node whose
    /// number of children varies writes that number too, so two different expressions never read the same.
    /// </summary>
    private sealed class Reader : ExpressionVisitor
    {
        public List<object?> Parts { get; } = [];

        public List<object?> Constants { get; } = [];

        public List<ParameterExpression> Parameters { get; } = [];

        public bool IsSupported { get; private set; } = true;

        public override Expression? Visit(Expression? node)
        {
            if (node is null)
            {
                Parts.Add(null);
                return null;
            }

            if (!IsSupported)
            {
                return node;
            }

            Parts.Add(node.NodeType);
            Parts.Add(node.Type);
            switch (node)
            {
                case ConstantExpression constant:
                    Constants.Add(constant.Value);
                    break;
                case ParameterExpression parameter:
                    var index = Parameters.LastIndexOf(parameter);
                    IsSupported = index >= 0 && !parameter.IsByRef;
                    Parts.Add(index);
                    break;
                case MemberExpression member:
                    Parts.Add(member.Member);
                    break;
                case MethodCallExpression call:
                    Parts.Add(call.Method);
                    break;
                case BinaryExpression { Conversion: null } binary:
                    Parts.Add(binary.Method);
                    Parts.Add(binary.IsLiftedToNull);
                    break;
                case UnaryExpression { NodeType: not ExpressionType.Quote } unary:
                    Parts.Add(unary.Method);
                    break;
                case TypeBinaryExpression type:
                    Parts.Add(type.TypeOperand);
                    break;
                case NewExpression create:
                    Parts.Add(create.Constructor);
                    break;
                case NewArrayExpression array:
                    Parts.Add(array.Expressions.Count);
                    break;
                case InvocationExpression invocation:
                    Parts.Add(invocation.Arguments.Count);
                    break;
                case LambdaExpression lambda:
                    // Its type says how many parameters there are and of which types.
                    Parameters.AddRange(lambda.Parameters);
                    Visit(lambda.Body);
                    Parameters.RemoveRange(Parameters.Count - lambda.Parameters.Count, lambda.Parameters.Count);
                    return node;
                case ConditionalExpression or DefaultExpression:
                    break;
                default:
                    IsSupported = false;
                    return node;
            }

            return base.Visit(node);
        }
    }
}
