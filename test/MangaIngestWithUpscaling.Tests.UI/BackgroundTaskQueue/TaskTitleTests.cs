using System.Collections.Generic;
using System.Threading.Tasks;
using MangaIngestWithUpscaling.Components.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;
using NSubstitute;

namespace MangaIngestWithUpscaling.Tests.UI.BackgroundTaskQueue;

public class TaskTitleTests : BunitContext
{
    [Fact]
    public async Task ResolvesTitleOnlyOnce_WhenTaskReferenceIsUnchanged()
    {
        // Arrange
        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        describer.GetTitleAsync(Arg.Any<BaseTask>()).Returns(Task.FromResult("Resolved title"));

        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        Services.AddSingleton(factory);

        var task = new LoggingTask { Message = "hello" };

        // Act: render and force two additional render passes with the same parameter instance.
        var cut = Render<TaskTitle>(parameters => parameters.Add(p => p.Task, task));
        cut.WaitForAssertion(() => Assert.Contains("Resolved title", cut.Markup));
        cut.Render();
        cut.Render();

        // Assert: the (potentially database-backed) lookup ran exactly once.
        await describer.Received(1).GetTitleAsync(Arg.Any<BaseTask>());

        // A different task instance must trigger a fresh lookup.
        var other = new LoggingTask { Message = "world" };
        cut.Render(parameters => parameters.Add(p => p.Task, other));
        await describer.Received(1).GetTitleAsync(other);
    }

    [Fact]
    public async Task UsesCascadingLookup_WithoutCallingGetTitleAsync()
    {
        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        describer
            .TryFormatTitle(Arg.Any<BaseTask>(), Arg.Any<TaskTitleLookupData>())
            .Returns("Batched title");

        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        Services.AddSingleton(factory);

        var lookup = TaskTitleLookupData.Empty;
        var task = new LoggingTask { Message = "hello" };

        var cut = Render<TaskTitle>(parameters =>
            parameters.Add(p => p.Task, task).AddCascadingValue(lookup)
        );
        cut.WaitForAssertion(() => Assert.Contains("Batched title", cut.Markup));

        await describer.DidNotReceive().GetTitleAsync(Arg.Any<BaseTask>());
    }

    [Fact]
    public async Task FallsBackOnce_WhenTryFormatReturnsNull_AndUpgradesWhenLookupRefreshes()
    {
        var describer = Substitute.For<ITaskDescriber<BaseTask>>();
        var lookup1 = TaskTitleLookupData.Empty;
        var lookup2 = new TaskTitleLookupData(
            [],
            [],
            [],
            [],
            new Dictionary<int, ChapterTitleInfo>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>()
        );
        var lookup3 = new TaskTitleLookupData(
            [1],
            [],
            [],
            [],
            new Dictionary<int, ChapterTitleInfo>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>(),
            new Dictionary<int, string>()
        );

        describer.TryFormatTitle(Arg.Any<BaseTask>(), lookup1).Returns((string?)null);
        describer.TryFormatTitle(Arg.Any<BaseTask>(), lookup2).Returns((string?)null);
        describer.TryFormatTitle(Arg.Any<BaseTask>(), lookup3).Returns("Upgraded title");
        describer.GetTitleAsync(Arg.Any<BaseTask>()).Returns(Task.FromResult("Fallback title"));

        var factory = Substitute.For<ITaskDescriberFactory>();
        factory.GetDescriber(Arg.Any<BaseTask>()).Returns(describer);
        Services.AddSingleton(factory);

        var task = new LoggingTask { Message = "hello" };
        var cut = Render<LookupHost>(parameters =>
            parameters.Add(p => p.Task, task).Add(p => p.Lookup, lookup1)
        );
        cut.WaitForAssertion(() => Assert.Contains("Fallback title", cut.Markup));
        await describer.Received(1).GetTitleAsync(task);

        // Unrelated refresh still missing the key must NOT repeat GetTitleAsync.
        cut.Render(parameters => parameters.Add(p => p.Lookup, lookup2));
        await describer.Received(1).GetTitleAsync(task);

        // Refresh containing the key upgrades synchronously.
        cut.Render(parameters => parameters.Add(p => p.Lookup, lookup3));
        cut.WaitForAssertion(() => Assert.Contains("Upgraded title", cut.Markup));
        await describer.Received(1).GetTitleAsync(task);
    }

    private sealed class LookupHost : Microsoft.AspNetCore.Components.ComponentBase
    {
        [Microsoft.AspNetCore.Components.Parameter]
        public BaseTask Task { get; set; } = null!;

        [Microsoft.AspNetCore.Components.Parameter]
        public TaskTitleLookupData? Lookup { get; set; }

        protected override void BuildRenderTree(
            Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder
        )
        {
            builder.OpenComponent<Microsoft.AspNetCore.Components.CascadingValue<TaskTitleLookupData>>(
                0
            );
            builder.AddAttribute(1, "Value", Lookup);
            builder.AddAttribute(2, "IsFixed", false);
            builder.AddAttribute(
                3,
                "ChildContent",
                (Microsoft.AspNetCore.Components.RenderFragment)(
                    child =>
                    {
                        child.OpenComponent<TaskTitle>(0);
                        child.AddAttribute(1, nameof(TaskTitle.Task), Task);
                        child.CloseComponent();
                    }
                )
            );
            builder.CloseComponent();
        }
    }
}
