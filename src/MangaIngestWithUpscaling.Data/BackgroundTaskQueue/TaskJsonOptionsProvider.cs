using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.Tasks;

namespace MangaIngestWithUpscaling.Data.BackgroundTaskQueue;

/// <summary>
/// Provides the <see cref="JsonSerializerOptions"/> used to persist polymorphic
/// <see cref="BaseTask"/> payloads. The concrete task types live in the web application, so they
/// cannot be referenced from this assembly; instead they are registered from the assembly that
/// defines them (see <see cref="RegisterDerivedTypesFromAssemblies"/>), which the application does
/// once at startup.
/// </summary>
/// <remarks>
/// The options are built lazily on first access to <see cref="Options"/> and frozen at that point:
/// every type registered before that first access is included in the frozen set. Re-registering an
/// already-known type stays a no-op even afterwards; registering a genuinely new type once the
/// options have been built throws an <see cref="InvalidOperationException"/> instead of mutating
/// the frozen options. Registration and first use are safe to interleave from multiple threads.
/// </remarks>
public static class TaskJsonOptionsProvider
{
    // Type initialization only constructs the registry; no options are built (and nothing frozen)
    // until the first Options access, so module initializers can still register before first use.
    private static readonly TaskJsonOptionsRegistry Registry = new();

    public static JsonSerializerOptions Options => Registry.Options;

    /// <summary>
    /// Registers every concrete <see cref="BaseTask"/> implementation found in the given
    /// assemblies. Safe to call multiple times and from multiple threads. Re-registering an
    /// already-known type is a no-op; registering a new type after the options have been built —
    /// on the first <see cref="Options"/> access — throws an
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public static void RegisterDerivedTypesFromAssemblies(params Assembly[] assemblies) =>
        Registry.RegisterDerivedTypesFromAssemblies(assemblies);
}

/// <summary>
/// Holds the task-JSON registration state behind a single lock. The derived-type list is mutable
/// only until the options are first built; after that the options (and their polymorphism list)
/// are frozen and only duplicate registrations remain accepted.
/// </summary>
internal sealed class TaskJsonOptionsRegistry
{
    private readonly object _lock = new();

    // Registration order is preserved for the frozen options; the set makes duplicate detection
    // O(1). Both are only mutated under _lock.
    private readonly List<Type> _registered = [];
    private readonly HashSet<Type> _registeredSet = [];

    private JsonSerializerOptions? _options;

    public JsonSerializerOptions Options
    {
        get
        {
            lock (_lock)
            {
                return _options ??= BuildOptions();
            }
        }
    }

    public void RegisterDerivedTypesFromAssemblies(params Assembly[] assemblies)
    {
        // Scan outside the lock: reflection is slow and must not block concurrent readers.
        List<Type> candidates = [];
        foreach (Assembly assembly in assemblies)
        {
            Type[] types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t is not null).Cast<Type>().ToArray();
            }

            foreach (Type type in types)
            {
                candidates.Add(type);
            }
        }

        RegisterDerivedTypes([.. candidates]);
    }

    /// <summary>
    /// Registers the given types (after filtering out anything that is not a concrete
    /// <see cref="BaseTask"/> implementation). Duplicate registrations are a no-op, also after the
    /// options have been built; a genuinely new type once the options exist throws.
    /// </summary>
    internal void RegisterDerivedTypes(params Type[] types)
    {
        List<Type> candidates =
        [
            .. types.Where(type =>
                type != typeof(BaseTask)
                && !type.IsAbstract
                && !type.IsInterface
                && !type.IsGenericTypeDefinition
                && typeof(BaseTask).IsAssignableFrom(type)
            ),
        ];

        lock (_lock)
        {
            foreach (Type type in candidates)
            {
                if (_registeredSet.Contains(type))
                {
                    continue;
                }

                if (_options is not null)
                {
                    // The derived-type list freezes with the options, which are built on the
                    // first Options access, so adding a genuinely new type now would throw
                    // later, mid-serialization. Fail here with a clearer message. Re-registering
                    // the already-known types stays a no-op.
                    throw new InvalidOperationException(
                        $"Cannot register task type '{type.FullName}' after the task JSON options "
                            + "have been built. Register all task types before first use."
                    );
                }

                _registered.Add(type);
                _registeredSet.Add(type);
            }
        }
    }

    // Caller must hold _lock. The returned options and their polymorphism list are never mutated
    // afterwards.
    private JsonSerializerOptions BuildOptions()
    {
        var polymorphismOptions = new JsonPolymorphismOptions
        {
            TypeDiscriminatorPropertyName = "$type",
            // Deliberately soft-fail. An unknown or removed discriminator (for example a task row left
            // behind by a previous version) deserializes to BaseTask instead of throwing while the task
            // list is loaded at startup, so a single stale row cannot stop the application from booting.
            // The row then fails visibly when the queue tries to process it (see BaseTask.ProcessAsync).
            IgnoreUnrecognizedTypeDiscriminators = true,
        };

        foreach (Type type in _registered)
        {
            polymorphismOptions.DerivedTypes.Add(new JsonDerivedType(type, type.Name));
        }

        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(typeInfo =>
        {
            if (typeInfo.Type == typeof(BaseTask))
            {
                typeInfo.PolymorphismOptions = polymorphismOptions;
            }
        });

        JsonSerializerOptions options = new()
        {
            WriteIndented = false,
            AllowTrailingCommas = true,
            TypeInfoResolver = resolver,
        };
        options.MakeReadOnly();
        return options;
    }
}
