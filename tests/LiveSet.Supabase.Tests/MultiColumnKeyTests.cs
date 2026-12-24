using System.Text.Json.Nodes;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using static LiveSet.Supabase.Tests.SupabaseApp;

namespace LiveSet.Supabase.Tests;

/// <summary>A table whose key is several columns, written as a tuple.</summary>
public sealed class MultiColumnKeyTests
{
    private static SupabaseApp Tags(Action<LiveTableBuilder<TodoTag, (int TodoId, Guid TagId)>>? table = null, int pageSize = 1000)
    {
        var app = new SupabaseApp(live => live.AddTable<TodoTag, (int TodoId, Guid TagId)>(t => (t.TodoId, t.TagId), t =>
        {
            t.Supabase("todo_tags", TestJson.Default.TodoTag, o =>
            {
                o.ReadOnlyColumns(x => x.Version);
                o.PageSize = pageSize;
            });
            table?.Invoke(t);
        }));
        app.Server.KeyColumns["todo_tags"] = ["todo_id", "tag_id"];
        return app;
    }

    private static ILiveTable<TodoTag, (int TodoId, Guid TagId)> Table(SupabaseApp app) =>
        app.Scope.ServiceProvider.GetRequiredService<ILiveTable<TodoTag, (int TodoId, Guid TagId)>>();

    private static Guid Tag(int i) => new(i, 0, 0, new byte[8]);

    private static JsonObject Row(int todo, int tag, string? note = null) =>
        new() { ["todo_id"] = todo, ["tag_id"] = Tag(tag).ToString(), ["note"] = note, ["version"] = 1 };

    private static bool Is(JsonObject row, int todo, int tag) =>
        row["todo_id"]!.GetValue<int>() == todo && row["tag_id"]!.GetValue<string>() == Tag(tag).ToString();

    [Fact]
    public async Task IsReadInPages_AndFollowsEvents()
    {
        await using var app = Tags(pageSize: 4);
        app.Server.Set("todo_tags", [.. Enumerable.Range(0, 30).Select(i => Row(i / 7, i % 7))]);
        var table = Table(app);
        using var rows = table.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 30);
        Assert.Equal(30, rows.Items.DistinctBy(r => (r.TodoId, r.TagId)).Count());

        // Rows that share one of the two columns are left alone.
        app.Server.Insert("todo_tags", Row(9, 1));
        app.Server.Update("todo_tags", r => Is(r, 1, 1), r => r["note"] = "changed");
        app.Server.Delete("todo_tags", r => Is(r, 1, 2));
        await Eventually(() => rows.Lookup((9, Tag(1))).HasValue && rows.Lookup((1, Tag(1))).Value.Note == "changed" && !rows.Lookup((1, Tag(2))).HasValue);
        Assert.Equal(30, rows.Count);
        Assert.Null(rows.Lookup((2, Tag(1))).Value.Note);

        // The key itself changes.
        app.Server.Update("todo_tags", r => Is(r, 1, 1), r => r["todo_id"] = 8);
        await Eventually(() => rows.Lookup((8, Tag(1))).HasValue && !rows.Lookup((1, Tag(1))).HasValue);
        Assert.Equal(30, rows.Count);
    }

    [Fact]
    public async Task ChangesAreSavedToTheRightRow()
    {
        await using var app = Tags();
        app.Server.Set("todo_tags", Row(1, 1), Row(1, 2), Row(2, 1), Row(2, 2));
        var table = Table(app);
        using var rows = table.Connect().AsObservableCache();
        await Eventually(() => rows.Count == 4);

        await table.Update((1, Tag(2)), t => t with { Note = "mine" }).IsPersisted;
        Assert.Equal(["mine"], rows.Items.Select(r => r.Note).Where(n => n is not null));
        Assert.Equal(2, rows.Lookup((1, Tag(2))).Value.Version);
        await table.Insert(new TodoTag(3, Tag(1))).IsPersisted;
        await table.Delete((2, Tag(1))).IsPersisted;
        await table.Batch(b =>
        {
            b.Delete((1, Tag(1)));
            b.Delete((2, Tag(2)));
        }).IsPersisted;
        await Settle();
        Assert.Equal([(1, Tag(2)), (3, Tag(1))], rows.Keys.Order());
        await Assert.ThrowsAsync<SupabaseException>(() => table.Insert(new TodoTag(3, Tag(1), "again")).IsPersisted);
    }

    [Fact]
    public async Task OnlyTheRowsAskedForAreLoaded()
    {
        await using var app = Tags(t => t.OnDemand(o => o.Strict = true));
        app.Server.Set("todo_tags", [.. Enumerable.Range(0, 30).Select(i => Row(i / 7, i % 7))]);
        var table = Table(app);
        TodoTag? watched = null;
        using (table.Watch((2, Tag(3))).Subscribe(r => watched = r.HasValue ? r.Value : null))
        {
            await Eventually(() => watched is not null);
            Assert.Equal($"(and(todo_id.eq.\"2\",tag_id.eq.\"{Tag(3)}\"))", Assert.Single(app.Server.Requests).Filter);
        }

        app.Server.Requests.Clear();
        using var page = table.OrderByDescending(t => t.TodoId).Limit(3).AsObservableCache();
        await Eventually(() => page.Count == 3);
        var request = Assert.Single(app.Server.Requests);
        Assert.Equal(("todo_id.desc.nullslast,tag_id.asc.nullsfirst", "3"), (request.Query["order"], request.Query["limit"]));
        Assert.Equal([(4, Tag(0)), (4, Tag(1)), (3, Tag(0))], page.Keys.OrderByDescending(k => k.TodoId).ThenBy(k => k.TagId));

        // A burst of events is read by key.
        app.Server.Requests.Clear();
        app.Server.Update("todo_tags", r => r["todo_id"]!.GetValue<int>() == 4, r => r["note"] = "changed");
        await Eventually(() => page.Items.Count(r => r.Note == "changed") == 2);
    }
}
