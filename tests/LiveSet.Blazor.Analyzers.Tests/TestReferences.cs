using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using DynamicData;
using Microsoft.AspNetCore.Components;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace LiveSet.Blazor.Analyzers.Tests;

/// <summary>What the code in these tests is compiled against.</summary>
internal static class TestReferences
{
    private static readonly Type[] Anchors =
    [
        typeof(ILiveTable<,>), typeof(LiveComponentBase), typeof(IChangeSet<,>), typeof(Observable), typeof(Subject<>), typeof(ComponentBase), typeof(ILogger),
    ];

    public static ImmutableArray<MetadataReference> All { get; } =
    [
        .. ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Concat(Anchors.Select(static type => type.Assembly.Location).Where(static path => path.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
    ];
}
