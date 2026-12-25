using Bunit;
using LiveSet.Testing;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;

namespace LiveSet.Blazor.Tests;

/// <summary>A query that depends on another query's rows: in a child component, or made while rendering, as the guide shows.</summary>
public sealed class DependentQueryTests : IAsyncDisposable
{
    private readonly BunitContext _ctx = new();
    private readonly InMemoryLiveSource<Scan, int> _scans = new(r => r.Id);
    private readonly InMemoryLiveSource<Answer, int> _answers = new(r => r.Id);

    public ValueTask DisposeAsync() => _ctx.DisposeAsync();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task FollowsTheOtherQuerysRows_AndTheSelection(bool onDemand, bool inMarkup)
    {
        _ctx.Services.AddLiveSet().AddBlazor()
            .AddTable<Scan, int>(r => r.Id, t => t.InMemory(_scans))
            .AddTable<Answer, int>(r => r.Id, t =>
            {
                t.InMemory(_answers);
                if (onDemand)
                {
                    t.OnDemand();
                }
            });
        _answers.Default.Reset([new(1, 10), new(2, 20), new(3, 30)]);

        // No scans yet: nothing is selected, and nothing is asked for.
        var cut = _ctx.Render<ScansPage>(p => p.Add(x => x.InMarkup, inMarkup));
        Assert.Equal("none", cut.Markup);
        Assert.Empty(_answers.Default.ActiveSubsets);

        _scans.Default.Reset([new(1, 10), new(2, 20)]);
        cut.WaitForAssertion(() => Assert.Equal("scan=1 answers=1", cut.Markup));

        // The selected scan moves to another run: only the scans query changed, no parameter did.
        _scans.Default.Upsert(new Scan(1, 30));
        cut.WaitForAssertion(() => Assert.Equal("scan=1 answers=3", cut.Markup));
        Assert.Equal(1, cut.Instance.ParametersSet);
        if (onDemand)
        {
            // The old run's rows are let go. Not a render, so WaitForAssertion wouldn't look again.
            Assert.True(SpinWait.SpinUntil(() => _answers.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));
        }

        await cut.InvokeAsync(() => cut.Instance.Select(2));
        cut.WaitForAssertion(() => Assert.Equal("scan=2 answers=2", cut.Markup));

        // The selected scan is deleted: the page falls back to the first.
        _scans.Default.Delete(2);
        cut.WaitForAssertion(() => Assert.Equal("scan=1 answers=3", cut.Markup));

        _scans.Default.Delete(1);
        cut.WaitForAssertion(() => Assert.Equal("none", cut.Markup));
        if (onDemand && inMarkup)
        {
            // Skipping the call doesn't end the query, as the guide says: only the component does. The query for the scan
            // deleted before it may still be letting go.
            Assert.True(SpinWait.SpinUntil(() => _answers.Default.ActiveSubsets.Count == 1, TimeSpan.FromSeconds(30)));
            Assert.Single(_answers.Default.ActiveSubsets);
        }
        else
        {
            Assert.True(SpinWait.SpinUntil(() => _answers.Default.ActiveSubsets.Count == 0, TimeSpan.FromSeconds(30)));
        }

        await _ctx.DisposeComponentsAsync();
        Assert.True(SpinWait.SpinUntil(() => _answers.Default.ActiveSubsets.Count == 0, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void ReRenderingWithTheSameSelection_KeepsTheQuery()
    {
        _ctx.Services.AddLiveSet().AddBlazor()
            .AddTable<Scan, int>(r => r.Id, t => t.InMemory(_scans))
            .AddTable<Answer, int>(r => r.Id, t => t.InMemory(_answers));
        _answers.Default.Reset([new(1, 10)]);
        _scans.Default.Reset([new(1, 10)]);
        var cut = _ctx.Render<ScansPage>(p => p.Add(x => x.InMarkup, true));
        cut.WaitForAssertion(() => Assert.Equal("scan=1 answers=1", cut.Markup));
        var query = cut.Instance.Answers;

        _scans.Default.Upsert(new Scan(1, 10, "renamed"), new Scan(5, 50));
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Scans!.Count));
        Assert.Same(query, cut.Instance.Answers);
    }

    public sealed record Scan(int Id, int RunId, string Name = "");

    public sealed record Answer(int Id, int RunId);

    public sealed class ScansPage : LiveComponentBase
    {
        private int? _selectedId;

        [Inject]
        private ILiveTable<Scan, int> ScanTable { get; set; } = default!;

        [Inject]
        private ILiveTable<Answer, int> AnswerTable { get; set; } = default!;

        [Parameter]
        public bool InMarkup { get; set; }

        public LiveQuery<Scan>? Scans { get; private set; }

        public LiveQuery<Answer>? Answers { get; private set; }

        public int ParametersSet { get; private set; }

        public void Select(int id)
        {
            _selectedId = id;
            StateHasChanged();
        }

        protected override void OnInitialized() => Scans = LiveQuery(ScanTable, static scans => scans.OrderBy(s => s.Id));

        protected override void OnParametersSet() => ParametersSet++;

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            var selected = Scans!.FirstOrDefault(s => s.Id == _selectedId) ?? Scans!.FirstOrDefault();
            if (selected is null)
            {
                builder.AddContent(0, "none");
                return;
            }

            builder.AddContent(1, $"scan={selected.Id} answers=");
            if (!InMarkup)
            {
                builder.OpenComponent<RunAnswers>(2);
                builder.AddComponentParameter(3, nameof(RunAnswers.RunId), selected.RunId);
                builder.CloseComponent();
                return;
            }

            var answers = LiveQuery((AnswerTable, selected.RunId), static x => x.AnswerTable.Where(a => a.RunId == x.RunId));
            Answers = answers;
            builder.AddContent(4, string.Join(',', answers.Select(a => a.Id)));
        }
    }

    public sealed class RunAnswers : LiveComponentBase
    {
        private LiveQuery<Answer>? _answers;

        [Inject]
        private ILiveTable<Answer, int> Answers { get; set; } = default!;

        [Parameter, EditorRequired]
        public int RunId { get; set; }

        protected override void OnParametersSet() =>
            _answers = LiveQuery((Answers, RunId), static x => x.Answers.Where(a => a.RunId == x.RunId));

        protected override void BuildRenderTree(RenderTreeBuilder builder) =>
            builder.AddContent(0, string.Join(',', _answers!.Select(a => a.Id)));
    }
}
