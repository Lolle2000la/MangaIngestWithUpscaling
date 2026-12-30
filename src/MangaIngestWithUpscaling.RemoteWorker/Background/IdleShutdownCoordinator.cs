using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MangaIngestWithUpscaling.RemoteWorker.Configuration;
using Microsoft.Extensions.Options;

namespace MangaIngestWithUpscaling.RemoteWorker.Background;

/// <summary>
/// Executes configured idle-shutdown callbacks (HTTP webhook and/or shell command) once the worker
/// reaches its idle threshold.
/// </summary>
public interface IIdleCallbackRunner
{
    Task RunAsync(WorkerConfig config, CancellationToken cancellationToken);
}

/// <summary>
/// Default <see cref="IIdleCallbackRunner"/> implementation supporting native <see cref="HttpClient"/>
/// webhooks and shell commands with environment-variable expansion, bounded timeouts, and retries.
/// </summary>
public sealed partial class IdleCallbackRunner : IIdleCallbackRunner
{
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(1);
    internal const int MaxLoggedResponseBodyLength = 512;

    private readonly HttpMessageHandler? _httpMessageHandler;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IdleCallbackRunner> _logger;
    private readonly Func<string, TimeSpan, CancellationToken, Task<int>>? _commandExecutor;

    public IdleCallbackRunner(
        ILogger<IdleCallbackRunner> logger,
        TimeProvider? timeProvider = null,
        HttpMessageHandler? httpMessageHandler = null,
        Func<string, TimeSpan, CancellationToken, Task<int>>? commandExecutor = null
    )
    {
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _httpMessageHandler = httpMessageHandler;
        _commandExecutor = commandExecutor;
    }

    /// <summary>
    /// Expands <c>$VAR</c> and <c>${VAR}</c> tokens using <see cref="Environment.GetEnvironmentVariable(string)"/>.
    /// Unknown variables are left literal so literal <c>$</c> characters are not silently erased.
    /// </summary>
    public static string ExpandEnvVars(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains('$'))
        {
            return input;
        }

        return EnvVarRegex()
            .Replace(input, match =>
            {
                string name = match.Groups["braced"].Success
                    ? match.Groups["braced"].Value
                    : match.Groups["bare"].Value;
                string? value = Environment.GetEnvironmentVariable(name);
                return value ?? match.Value;
            });
    }

    [GeneratedRegex(@"\$\{(?<braced>[A-Za-z_][A-Za-z0-9_]*)\}|\$(?<bare>[A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex EnvVarRegex();

    /// <summary>
    /// Returns the distinct environment variable names referenced via <c>$VAR</c> or <c>${VAR}</c>
    /// in the idle HTTP callback URL, header values, or body that are currently unset. Only
    /// variable names are returned — never values.
    /// </summary>
    public static IReadOnlyList<(string Field, string VariableName)> FindUnsetEnvVars(
        WorkerConfig config
    )
    {
        var unset = new List<(string Field, string VariableName)>();
        var seen = new HashSet<(string Field, string VariableName)>();

        void Collect(string field, string? input)
        {
            if (string.IsNullOrEmpty(input) || !input.Contains('$'))
            {
                return;
            }

            foreach (Match match in EnvVarRegex().Matches(input))
            {
                string name = match.Groups["braced"].Success
                    ? match.Groups["braced"].Value
                    : match.Groups["bare"].Value;
                if (Environment.GetEnvironmentVariable(name) is null && seen.Add((field, name)))
                {
                    unset.Add((field, name));
                }
            }
        }

        Collect(nameof(WorkerConfig.IdleCallbackUrl), config.IdleCallbackUrl);
        if (config.IdleCallbackHeaders is not null)
        {
            foreach ((string key, string rawValue) in config.IdleCallbackHeaders)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    Collect($"{nameof(WorkerConfig.IdleCallbackHeaders)}[{key}]", rawValue);
                }
            }
        }
        Collect(nameof(WorkerConfig.IdleCallbackBody), config.IdleCallbackBody);

        return unset;
    }

    /// <summary>
    /// Logs a warning for each unset environment variable referenced by the idle HTTP callback
    /// configuration. Logs only the field and variable name — never header/body/URL values.
    /// </summary>
    public static void WarnUnsetEnvVars(WorkerConfig config, ILogger logger)
    {
        foreach ((string field, string variableName) in FindUnsetEnvVars(config))
        {
            logger.LogWarning(
                "Idle HTTP callback {Field} references unset environment variable '{VariableName}'; it will be sent literally.",
                field,
                variableName
            );
        }
    }

    public async Task RunAsync(WorkerConfig config, CancellationToken cancellationToken)
    {
        int maxAttempts = Math.Max(1, config.IdleCallbackRetries);
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(1, config.IdleCallbackTimeoutSeconds));

        if (!string.IsNullOrWhiteSpace(config.IdleCallbackUrl))
        {
            await RunHttpCallbackWithRetryAsync(config, timeout, maxAttempts, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(config.IdleCallbackCommand))
        {
            await RunCommandWithRetryAsync(
                config.IdleCallbackCommand,
                timeout,
                maxAttempts,
                cancellationToken
            );
        }
    }

    private async Task RunHttpCallbackWithRetryAsync(
        WorkerConfig config,
        TimeSpan timeout,
        int maxAttempts,
        CancellationToken cancellationToken
    )
    {
        WarnUnsetEnvVars(config, _logger);

        string url = ExpandEnvVars(config.IdleCallbackUrl!.Trim());
        string methodText = string.IsNullOrWhiteSpace(config.IdleCallbackMethod)
            ? "DELETE"
            : config.IdleCallbackMethod.Trim().ToUpperInvariant();
        HttpMethod method = new(methodText);

        using var httpClient = _httpMessageHandler is null
            ? new HttpClient { Timeout = timeout }
            : new HttpClient(_httpMessageHandler, disposeHandler: false) { Timeout = timeout };

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, url);
                if (config.IdleCallbackHeaders is not null)
                {
                    foreach ((string key, string rawValue) in config.IdleCallbackHeaders)
                    {
                        if (string.IsNullOrWhiteSpace(key))
                        {
                            continue;
                        }

                        // Expand env vars without ever logging the header value (may contain tokens).
                        string expandedValue = ExpandEnvVars(rawValue);
                        if (!request.Headers.TryAddWithoutValidation(key, expandedValue))
                        {
                            _logger.LogWarning(
                                "Idle callback header '{HeaderName}' could not be added.",
                                key
                            );
                        }
                    }
                }

                if (!string.IsNullOrEmpty(config.IdleCallbackBody))
                {
                    string body = ExpandEnvVars(config.IdleCallbackBody);
                    request.Content = new StringContent(body, Encoding.UTF8, "application/json");
                }

                using HttpResponseMessage response = await httpClient.SendAsync(
                    request,
                    cancellationToken
                );

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation(
                        "Idle HTTP callback succeeded ({Method} {Url}) with status {StatusCode}.",
                        methodText,
                        RedactQuery(url),
                        (int)response.StatusCode
                    );
                    return;
                }

                string responseSnippet = await ReadResponseSnippetAsync(
                    response,
                    cancellationToken
                );
                if (responseSnippet.Length > 0)
                {
                    _logger.LogWarning(
                        "Idle HTTP callback attempt {Attempt}/{MaxAttempts} returned non-success status {StatusCode} ({Method} {Url}): {ResponseBody}",
                        attempt,
                        maxAttempts,
                        (int)response.StatusCode,
                        methodText,
                        RedactQuery(url),
                        responseSnippet
                    );
                }
                else
                {
                    _logger.LogWarning(
                        "Idle HTTP callback attempt {Attempt}/{MaxAttempts} returned non-success status {StatusCode} ({Method} {Url}).",
                        attempt,
                        maxAttempts,
                        (int)response.StatusCode,
                        methodText,
                        RedactQuery(url)
                    );
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Idle HTTP callback attempt {Attempt}/{MaxAttempts} failed ({Method} {Url}).",
                    attempt,
                    maxAttempts,
                    methodText,
                    RedactQuery(url)
                );
            }

            if (attempt < maxAttempts)
            {
                await DelayForRetryAsync(attempt, cancellationToken);
            }
        }
    }

    private async Task RunCommandWithRetryAsync(
        string command,
        TimeSpan timeout,
        int maxAttempts,
        CancellationToken cancellationToken
    )
    {
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                int exitCode = _commandExecutor is not null
                    ? await _commandExecutor(command, timeout, cancellationToken)
                    : await ExecuteShellCommandAsync(command, timeout, cancellationToken);

                if (exitCode == 0)
                {
                    _logger.LogInformation("Idle callback command exited with code 0.");
                    return;
                }

                _logger.LogWarning(
                    "Idle callback command attempt {Attempt}/{MaxAttempts} exited with code {ExitCode}.",
                    attempt,
                    maxAttempts,
                    exitCode
                );
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Idle callback command attempt {Attempt}/{MaxAttempts} failed.",
                    attempt,
                    maxAttempts
                );
            }

            if (attempt < maxAttempts)
            {
                await DelayForRetryAsync(attempt, cancellationToken);
            }
        }
    }

    private static async Task<string> ReadResponseSnippetAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        try
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return string.Empty;
            }

            string singleLine = body.Replace("\r", " ").Replace("\n", " ").Trim();
            return singleLine.Length <= MaxLoggedResponseBodyLength
                ? singleLine
                : string.Concat(singleLine.AsSpan(0, MaxLoggedResponseBodyLength), "...");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string RedactQuery(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.GetLeftPart(UriPartial.Path) : url;

    private Task DelayForRetryAsync(int attempt, CancellationToken cancellationToken)
    {
        TimeSpan delay = TimeSpan.FromMilliseconds(
            BaseRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1)
        );
        return Task.Delay(delay, _timeProvider, cancellationToken);
    }

    private static async Task<int> ExecuteShellCommandAsync(
        string command,
        TimeSpan timeout,
        CancellationToken cancellationToken
    )
    {
        bool isWindows = OperatingSystem.IsWindows();
        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };
        psi.ArgumentList.Add(isWindows ? "/c" : "-c");
        psi.ArgumentList.Add(command);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start idle callback shell process.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
            return process.ExitCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best-effort cleanup when the command times out.
            }

            throw new TimeoutException(
                $"Idle callback command timed out after {timeout.TotalSeconds:F0}s."
            );
        }
    }
}

/// <summary>
/// Tracks true worker idle duration and ensures idle-shutdown callbacks fire at most once.
/// </summary>
public sealed class IdleShutdownCoordinator
{
    private readonly IOptions<WorkerConfig> _config;
    private readonly IIdleCallbackRunner _callbackRunner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<IdleShutdownCoordinator> _logger;

    private int _triggered;
    private int _hasProcessedAnyTask;
    private long _idleSinceTicks = -1;

    public IdleShutdownCoordinator(
        IOptions<WorkerConfig> config,
        IIdleCallbackRunner callbackRunner,
        ILogger<IdleShutdownCoordinator> logger,
        TimeProvider? timeProvider = null
    )
    {
        _config = config;
        _callbackRunner = callbackRunner;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool HasProcessedAnyTask => Volatile.Read(ref _hasProcessedAnyTask) != 0;

    public bool WasTriggered => Volatile.Read(ref _triggered) != 0;

    public DateTimeOffset? IdleSinceUtc
    {
        get
        {
            long ticks = Volatile.Read(ref _idleSinceTicks);
            return ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    public bool IsEnabled => _config.Value.IdleShutdownSeconds is > 0;

    /// <summary>Marks that a task has been claimed and resets the idle timer.</summary>
    public void RecordTaskClaimed()
    {
        Volatile.Write(ref _hasProcessedAnyTask, 1);
        ResetIdle();
    }

    /// <summary>Clears the idle start timestamp so non-idle states do not count toward shutdown.</summary>
    public void ResetIdle() => Volatile.Write(ref _idleSinceTicks, -1);

    /// <summary>
    /// Advances the idle state machine for a true-idle tick and returns <see langword="true"/> when
    /// the configured idle threshold has been reached.
    /// </summary>
    public bool ShouldShutdownOnIdle()
    {
        WorkerConfig cfg = _config.Value;
        if (cfg.IdleShutdownSeconds is not > 0 || Volatile.Read(ref _triggered) != 0)
        {
            return false;
        }

        if (cfg.RequireTaskBeforeIdleShutdown && !HasProcessedAnyTask)
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        long existing = Interlocked.CompareExchange(ref _idleSinceTicks, now.UtcTicks, -1);
        DateTimeOffset idleSince = existing < 0 ? now : new DateTimeOffset(existing, TimeSpan.Zero);

        return (now - idleSince) >= TimeSpan.FromSeconds(cfg.IdleShutdownSeconds.Value);
    }

    /// <summary>
    /// Fires configured idle callbacks at most once. Returns <see langword="true"/> on the single
    /// call that performed the trigger.
    /// </summary>
    public async Task<bool> TryTriggerAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _triggered, 1, 0) != 0)
        {
            return false;
        }

        WorkerConfig cfg = _config.Value;
        _logger.LogInformation(
            "Worker has been idle for {Seconds}s; executing idle shutdown hook.",
            cfg.IdleShutdownSeconds
        );

        try
        {
            await _callbackRunner.RunAsync(cfg, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Idle shutdown callback failed; proceeding with shutdown.");
        }

        return true;
    }
}
