using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MangaIngestWithUpscaling.Data.BackgroundTaskQueue;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Tests.Data.BackgroundTaskQueue;

/// <summary>
/// Pins the thread-safety and freeze contract of <see cref="TaskJsonOptionsRegistry"/> (the state
/// behind <see cref="TaskJsonOptionsProvider"/>): options are built lazily on first access and
/// frozen at that point, registrations before first use are included, duplicates stay no-ops, and
/// registering a new type after first use fails with the documented message instead of corrupting
/// the frozen serializer. Every test uses a fresh registry instance so the results do not depend
/// on the process-wide static provider.
/// </summary>
public class TaskJsonOptionsProviderTests
{
    private static Assembly AppAssembly => typeof(UpscaleTask).Assembly;

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentIdempotentRegistrationAndFirstUse_IsThreadSafeAndProducesValidDiscriminators()
    {
        TaskJsonOptionsRegistry registry = new();
        registry.RegisterDerivedTypesFromAssemblies(AppAssembly);

        const int Iterations = 50;
        const int ThreadCount = 4;
        using Barrier barrier = new(ThreadCount);
        ConcurrentBag<Exception> failures = [];
        ConcurrentBag<JsonSerializerOptions> optionsSeen = [];

        Task[] workers =
        [
            .. Enumerable
                .Range(0, ThreadCount)
                .Select(index =>
                    Task.Run(
                        async () =>
                        {
                            try
                            {
                                barrier.SignalAndWait();
                                for (int iteration = 0; iteration < Iterations; iteration++)
                                {
                                    if (index % 2 == 0)
                                    {
                                        // Duplicate registration: must stay a no-op, including while
                                        // other threads build and use the frozen options.
                                        registry.RegisterDerivedTypesFromAssemblies(AppAssembly);
                                    }
                                    else
                                    {
                                        JsonSerializerOptions options = registry.Options;
                                        optionsSeen.Add(options);

                                        UpscaleTask upscale = new()
                                        {
                                            ChapterId = 7,
                                            UpscalerProfileId = 3,
                                        };
                                        string upscaleJson = JsonSerializer.Serialize(
                                            (BaseTask)upscale,
                                            options
                                        );
                                        AssertDiscriminator(upscaleJson, nameof(UpscaleTask));
                                        UpscaleTask upscaleBack = Assert.IsType<UpscaleTask>(
                                            JsonSerializer.Deserialize<BaseTask>(
                                                upscaleJson,
                                                options
                                            )
                                        );
                                        Assert.Equal(7, upscaleBack.ChapterId);
                                        Assert.Equal(3, upscaleBack.UpscalerProfileId);

                                        DeleteMangaTask delete = new(11, true, false);
                                        string deleteJson = JsonSerializer.Serialize(
                                            (BaseTask)delete,
                                            options
                                        );
                                        AssertDiscriminator(deleteJson, nameof(DeleteMangaTask));
                                        Assert.IsType<DeleteMangaTask>(
                                            JsonSerializer.Deserialize<BaseTask>(
                                                deleteJson,
                                                options
                                            )
                                        );
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                failures.Add(ex);
                            }
                        },
                        TestContext.Current.CancellationToken
                    )
                ),
        ];

        await Task.WhenAll(workers);

        Assert.True(
            failures.IsEmpty,
            "Concurrent registration/first-use raised unexpected exceptions: "
                + string.Join(" | ", failures.Select(f => f.ToString()))
        );
        JsonSerializerOptions first = optionsSeen.First();
        Assert.All(optionsSeen, options => Assert.Same(first, options));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void NewTypeRegisteredAfterFirstUse_ThrowsClearErrorAndLeavesOptionsUsable()
    {
        TaskJsonOptionsRegistry registry = new();
        registry.RegisterDerivedTypes(typeof(UpscaleTask));

        JsonSerializerOptions options = registry.Options;

        // The already-registered type stays a no-op even after first use. (Registering the whole
        // app assembly here would not: it also holds DeleteMangaTask, which is new after first use.)
        registry.RegisterDerivedTypes(typeof(UpscaleTask));

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            registry.RegisterDerivedTypes(typeof(DeleteMangaTask))
        );
        Assert.Contains("before first use", ex.Message);
        Assert.Contains("options have been built", ex.Message);

        // The failed registration must not have touched the frozen options.
        UpscaleTask task = new() { ChapterId = 7, UpscalerProfileId = 3 };
        string json = JsonSerializer.Serialize((BaseTask)task, options);
        AssertDiscriminator(json, nameof(UpscaleTask));
        Assert.IsType<UpscaleTask>(JsonSerializer.Deserialize<BaseTask>(json, options));
        Assert.Same(options, registry.Options);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentFirstUseAndNewTypeRegistration_NeverCorruptsOrThrowsUnexpectedly()
    {
        for (int iteration = 0; iteration < 32; iteration++)
        {
            TaskJsonOptionsRegistry registry = new();
            registry.RegisterDerivedTypes(typeof(UpscaleTask));

            using Barrier barrier = new(2);
            int deleteRegistered = 0;

            Task registerTask = Task.Run(
                () =>
                {
                    barrier.SignalAndWait();
                    try
                    {
                        registry.RegisterDerivedTypes(typeof(DeleteMangaTask));
                        Interlocked.Exchange(ref deleteRegistered, 1);
                    }
                    catch (InvalidOperationException ex)
                    {
                        // Losing the race to the options build is expected, but the only legal
                        // failure is the documented "register before first use" error.
                        Assert.Contains("before first use", ex.Message);
                    }
                },
                TestContext.Current.CancellationToken
            );

            Task serializeTask = Task.Run(
                () =>
                {
                    barrier.SignalAndWait();
                    JsonSerializerOptions options = registry.Options;

                    UpscaleTask task = new() { ChapterId = 7, UpscalerProfileId = 3 };
                    string json = JsonSerializer.Serialize((BaseTask)task, options);
                    AssertDiscriminator(json, nameof(UpscaleTask));
                    Assert.IsType<UpscaleTask>(JsonSerializer.Deserialize<BaseTask>(json, options));
                },
                TestContext.Current.CancellationToken
            );

            await Task.WhenAll(registerTask, serializeTask);

            // Scheduler-independent outcome check: registration either threw (covered above) or
            // won the lock before the options were built, in which case the frozen options must
            // contain DeleteMangaTask too.
            if (Volatile.Read(ref deleteRegistered) == 1)
            {
                DeleteMangaTask delete = new(11, false, true);
                string deleteJson = JsonSerializer.Serialize((BaseTask)delete, registry.Options);
                AssertDiscriminator(deleteJson, nameof(DeleteMangaTask));
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentNewTypeRegistrationsBeforeFirstUse_AllTypesIncluded()
    {
        TaskJsonOptionsRegistry registry = new();
        Type[] allTypes = ConcreteTaskTypes().ToArray();
        Assert.NotEmpty(allTypes);

        // Split the concrete task types into disjoint partitions so every worker registers types
        // no other worker registers: a lost update in the registration set or list would drop a
        // type from the frozen options, which duplicate registrations alone cannot expose.
        const int PartitionCount = 4;
        Type[][] partitions =
        [
            .. allTypes
                .Select((type, index) => (type, index))
                .GroupBy(pair => pair.index % PartitionCount)
                .OrderBy(group => group.Key)
                .Select(group => group.Select(pair => pair.type).ToArray()),
        ];

        using Barrier barrier = new(PartitionCount);
        Task[] workers =
        [
            .. partitions.Select(partition =>
                Task.Run(
                    () =>
                    {
                        barrier.SignalAndWait();
                        registry.RegisterDerivedTypes(partition);
                    },
                    TestContext.Current.CancellationToken
                )
            ),
        ];
        await Task.WhenAll(workers);

        // Every worker's types must have landed before the first Options access built and froze
        // them: the frozen options carry every concrete task type with its discriminator.
        JsonSerializerOptions options = registry.Options;
        Assert.True(options.IsReadOnly);
        foreach (Type taskType in allTypes)
        {
            object task = CreateInstance(taskType);
            string json = JsonSerializer.Serialize((BaseTask)task, options);
            AssertDiscriminator(json, taskType.Name);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Options_IsFrozenAndStableAcrossCalls()
    {
        TaskJsonOptionsRegistry registry = new();
        registry.RegisterDerivedTypesFromAssemblies(AppAssembly);

        JsonSerializerOptions options = registry.Options;
        Assert.Same(options, registry.Options);
        Assert.True(options.IsReadOnly);

        foreach (Type taskType in ConcreteTaskTypes())
        {
            object task = CreateInstance(taskType);
            string json = JsonSerializer.Serialize((BaseTask)task, options);
            AssertDiscriminator(json, taskType.Name);
        }
    }

    private static IEnumerable<Type> ConcreteTaskTypes() =>
        AppAssembly
            .GetTypes()
            .Where(t =>
                t != typeof(BaseTask)
                && !t.IsAbstract
                && !t.IsInterface
                && !t.IsGenericTypeDefinition
                && typeof(BaseTask).IsAssignableFrom(t)
            )
            .OrderBy(t => t.Name);

    private static object CreateInstance(Type type) =>
        type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type)!
            : RuntimeHelpers.GetUninitializedObject(type);

    private static void AssertDiscriminator(string json, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.True(
            document.RootElement.TryGetProperty("$type", out JsonElement discriminator),
            $"Serialized task JSON did not contain a $type discriminator: {json}"
        );
        Assert.Equal(expected, discriminator.GetString());
    }
}
