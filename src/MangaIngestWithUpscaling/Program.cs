using System.Globalization;
using System.Security.Claims;
using MangaIngestWithUpscaling.Api;
using MangaIngestWithUpscaling.Api.Auth;
using MangaIngestWithUpscaling.Components;
using MangaIngestWithUpscaling.Components.Account;
using MangaIngestWithUpscaling.Configuration;
using MangaIngestWithUpscaling.Data;
using MangaIngestWithUpscaling.Helpers;
using MangaIngestWithUpscaling.Services;
using MangaIngestWithUpscaling.Services.Auth;
using MangaIngestWithUpscaling.Services.BackgroundTaskQueue.TaskDescribers;
using MangaIngestWithUpscaling.Services.ChapterManagement;
using MangaIngestWithUpscaling.Shared.Auth;
using MangaIngestWithUpscaling.Shared.Configuration;
using MangaIngestWithUpscaling.Shared.Services.Inference;
using MangaIngestWithUpscaling.Shared.Services.Upscaling;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using MudBlazor.Services;
using MudBlazor.Translations;
using ReactiveUI.Builder;
using Serilog;

// Configure the HTTP client factory to use HTTP/2 for unencrypted connections
AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);

// The calibration benchmark runs in a child process of this same executable (see
// DeviceMemoryBenchmarkProcessRunner), so that the device memory its sessions leave behind dies with
// that process instead of being resident while the first page is planned. Handled before the host is
// built: the child pays neither the web server nor the database.
if (DeviceMemoryBenchmarkHost.IsCommand(args))
{
    // Environment.Exit rather than returning the code: a top-level program cannot return from one
    // branch and run a host in another. Nothing below has run yet, so there is nothing to unwind.
    Environment.Exit(await DeviceMemoryBenchmarkHost.RunAsync(args));
}

// Prevent background worker threads in containers without LANG/LC_* from running with
// InvariantCulture (which caused ResourceManager to return raw localization keys like
// Error_ChapterOrProfileNotFound). Request/circuit cultures still override these per user.
CultureInfo.DefaultThreadCurrentCulture ??= CultureInfo.GetCultureInfo("en-US");
CultureInfo.DefaultThreadCurrentUICulture ??= CultureInfo.GetCultureInfo("en-US");

var builder = WebApplication.CreateBuilder(args);

if (!builder.Environment.IsDevelopment())
{
    // Enable detailed errors in development
    builder.WebHost.ConfigureKestrel(options =>
    {
        options.ConfigureEndpointDefaults(o =>
        {
            o.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
        });

        options.ListenAnyIP(8080);
        options.ListenAnyIP(8081, listenOptions =>
        {
            // fallback to allow HTTP/2 only, necessary for gRPC
            listenOptions.Protocols = HttpProtocols.Http2;
        });
    });
}

builder.Configuration.AddEnvironmentVariables("Ingest_");

builder.RegisterConfig(); // Register the configuration classes

DatabaseConfiguration databaseConfiguration = DatabaseConfiguration.Resolve(builder.Configuration);

// Prepare the SQLite files (WAL, corruption handling) before Serilog opens logs.db, and make sure
// the PostgreSQL Logs table exists before the sink starts writing. Both run before Build().
DatabaseBootstrap.PrepareSqliteDatabases(databaseConfiguration);
DatabaseBootstrap.EnsurePostgresLogsTable(databaseConfiguration);

//Log.Logger = new LoggerConfiguration()
//    .ReadFrom.Configuration(builder.Configuration)
//    .CreateLogger();

builder.Services.AddSerilog(
    (services, lc) =>
    {
        lc.ReadFrom.Configuration(builder.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}"
            );

        if (databaseConfiguration.IsSqlite)
        {
            lc.WriteTo.SQLite(
                databaseConfiguration.LogsDbPath,
                tableName: "Logs",
                // Persist UTC: SQLite reads the column back as DateTimeKind.Unspecified, which the UI
                // treats as UTC. The browser-side LocalTime component then converts the UTC instant
                // to the visitor's time zone. Storing local wall-clock here would be treated as UTC
                // and shown shifted (the pre-existing behavior this fixes). PostgreSQL's timestamptz
                // reads back as Utc, so both providers render the same instant.
                storeTimestampInUtc: true,
                retentionPeriod: TimeSpan.FromDays(7),
                maxDatabaseSize: 100,
                rollOver: false
            );
        }
        else
        {
            lc.WriteTo.PostgreSQL(
                databaseConfiguration.PostgresConnectionString,
                tableName: PostgresLogging.TableName,
                columnOptions: PostgresLogging.ColumnWriters,
                schemaName: PostgresLogging.SchemaName,
                needAutoCreateTable: false,
                retentionTime: TimeSpan.FromDays(7)
            );
        }
    }
);

// Configure Forwarded Headers
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor
        | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost;
    // If the proxy isn't on localhost from the app container's perspective
    options.KnownProxies.Clear();
    options.KnownIPNetworks.Clear();
});

// Add services to the container.
builder.Services.AddControllers();
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddScoped<CircuitCultureState>();
builder.Services.AddScoped<CircuitHandler, CultureCircuitHandler>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpContextAccessor();

// A global per-message receive ceiling for every gRPC method. The handlers bound their own inputs
// (per-page, per-task and detection caps), so this is only the outer ceiling; whole-CBZ transfers are
// gone, so it does not need to be raised for one.
builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 32 * 1024 * 1024);
builder.Services.AddHealthChecks();

builder.Services.AddMudServices();
builder.Services.AddMudTranslations();
builder.Services.RegisterViewModels();
builder.Services.AddScoped<MangaJaNaiUpscaler>();

builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityUserAccessor>();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<
    AuthenticationStateProvider,
    IdentityRevalidatingAuthenticationStateProvider
>();

// Configure Authentication
var authBuilder = builder.Services.AddAuthentication(options =>
{
    options.DefaultScheme = IdentityConstants.ApplicationScheme;
    options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    if (builder.Configuration.GetValue<bool>("OIDC:Enabled"))
    {
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme; // "OIDC"
    }
});

authBuilder.AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>("ApiKey", null);
authBuilder.AddIdentityCookies();

// Conditionally add OIDC authentication
if (builder.Configuration.GetValue<bool>("OIDC:Enabled"))
{
    authBuilder.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options => // Use the constant for scheme name, "OIDC"
    {
        builder.Configuration.GetSection("OIDC").Bind(options);
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.SaveTokens = true;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.UseTokenLifetime = false;
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Scope.Add("email");

        options.Events = new OpenIdConnectEvents
        {
            OnRedirectToIdentityProvider = ctx =>
            {
                // Ensure redirect URIs use HTTPS when behind a reverse proxy
                if (
                    ctx.Request.Headers.ContainsKey("X-Forwarded-Proto")
                    && ctx.Request.Headers["X-Forwarded-Proto"].ToString().Contains("https")
                )
                {
                    ctx.ProtocolMessage.RedirectUri = ctx.ProtocolMessage.RedirectUri?.Replace(
                        "http://",
                        "https://"
                    );
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = async ctx =>
            {
                var signInManager = ctx.HttpContext.RequestServices.GetRequiredService<
                    SignInManager<ApplicationUser>
                >();
                var userManager = ctx.HttpContext.RequestServices.GetRequiredService<
                    UserManager<ApplicationUser>
                >();

                if (ctx.Principal == null)
                {
                    ctx.Fail("Principal is null.");
                    return;
                }

                string? emailClaim = ctx.Principal.FindFirstValue(ClaimTypes.Email)
                    ?? ctx.Principal.FindFirstValue("email");
                string? nameIdentifier = ctx.Principal.FindFirstValue(ClaimTypes.NameIdentifier);

                if (emailClaim != null && nameIdentifier != null)
                {
                    ApplicationUser? user = await userManager.FindByEmailAsync(emailClaim);
                    if (user == null)
                    {
                        user = new ApplicationUser
                        {
                            UserName = emailClaim,
                            Email = emailClaim,
                            EmailConfirmed = true,
                        };
                        IdentityResult createUserResult = await userManager.CreateAsync(user);
                        if (!createUserResult.Succeeded)
                        {
                            ctx.Fail(
                                $"Failed to create user: {string.Join(", ", createUserResult.Errors.Select(e => e.Description))}"
                            );
                            return;
                        }
                    }

                    var externalLoginInfo = new UserLoginInfo(
                        ctx.Scheme.Name,
                        nameIdentifier,
                        ctx.Scheme.Name
                    );
                    IList<UserLoginInfo> logins = await userManager.GetLoginsAsync(user);
                    if (
                        !logins.Any(l =>
                            l.LoginProvider == externalLoginInfo.LoginProvider
                            && l.ProviderKey == externalLoginInfo.ProviderKey
                        )
                    )
                    {
                        IdentityResult addLoginResult = await userManager.AddLoginAsync(
                            user,
                            externalLoginInfo
                        );
                        if (!addLoginResult.Succeeded)
                        {
                            ctx.Fail(
                                $"Failed to add OIDC login to user: {string.Join(", ", addLoginResult.Errors.Select(e => e.Description))}"
                            );
                            return;
                        }
                    }

                    await signInManager.SignInAsync(user, false);
                }
                else
                {
                    ctx.Fail("Email or NameIdentifier claim not found.");
                    return;
                }
            },
        };
    });
}

// Register a factory to create short-lived DbContext instances for parallel/background operations
builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
    DatabaseSetup.UseDatabaseProvider(
        options,
        databaseConfiguration.Provider,
        databaseConfiguration.ApplicationConnectionString,
        databaseConfiguration.ApplicationMigrationsAssembly
    )
);
builder.Services.AddDbContext<ApplicationDbContext>(
    options =>
        DatabaseSetup.UseDatabaseProvider(
            options,
            databaseConfiguration.Provider,
            databaseConfiguration.ApplicationConnectionString,
            databaseConfiguration.ApplicationMigrationsAssembly
        ),
    optionsLifetime: ServiceLifetime.Singleton
);
Action<DbContextOptionsBuilder> configureLoggingDatabase = options =>
    DatabaseSetup.UseDatabaseProvider(
        options,
        databaseConfiguration.Provider,
        databaseConfiguration.IsSqlite
            ? databaseConfiguration.LoggingConnectionReadOnlyString!
            : databaseConfiguration.PostgresConnectionString,
        databaseConfiguration.ApplicationMigrationsAssembly
    );
builder.Services.AddDbContextFactory<LoggingDbContext>(configureLoggingDatabase);
builder.Services.AddDbContext<LoggingDbContext>(
    configureLoggingDatabase,
    optionsLifetime: ServiceLifetime.Singleton
);
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder
    .Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = false;
        options.SignIn.RequireConfirmedEmail = false;
        options.SignIn.RequireConfirmedPhoneNumber = false;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddClaimsPrincipalFactory<CustomUserClaimsPrincipalFactory>()
    .AddDefaultTokenProviders();

builder
    .Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>()
    .SetApplicationName("manga-ingest-with-upscaling");

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(ApiKeyPolicies.WorkerUpscale, policy =>
        policy
            .AddAuthenticationSchemes("ApiKey")
            .RequireAuthenticatedUser()
            .RequireClaim("scope", ApiKeyScopes.WorkerUpscale)
    );

    if (builder.Configuration.GetValue<bool>("OIDC:Enabled"))
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();
    }
});

// Add the services used by the app
builder.Services.RegisterAppServices();

var rxApp = RxAppBuilder.CreateReactiveUIBuilder().WithBlazor().BuildApp();

if (rxApp.MainThreadScheduler != null)
{
    builder.Services.AddSingleton(rxApp.MainThreadScheduler);
}
if (rxApp.TaskpoolScheduler != null)
{
    builder.Services.AddSingleton(rxApp.TaskpoolScheduler);
}

var app = builder.Build();

app.UseForwardedHeaders();

// Apply migrations on startup
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();

    // Resolved (and thereby validated) before the migrations and the model download: registering the
    // validator makes this first read of the value run it, so an unparsable setting fails the boot
    // before either has done any work. Reading it afterwards validated a configuration the app had
    // already migrated the database and downloaded gigabytes of models for — the worker already
    // validates before touching anything.
    var upscalerConfig = scope.ServiceProvider.GetRequiredService<IOptions<UpscalerConfig>>();
    // Force the first read here: registering the validator makes this access run it, which is what
    // fails the boot before either has done any work.
    _ = upscalerConfig.Value;

    await DatabaseBootstrap.ApplyStartupMigrationsAsync(
        scope.ServiceProvider,
        databaseConfiguration,
        app.Environment,
        logger
    );

    await ApiKeyMigration.BackfillLegacyKeysAsync(
        scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
        logger
    );

    // Seed the in-memory deletion markers from the persisted active DeleteMangaTask rows before
    // the model download or any request can act on them. Fail startup closed on error: a server
    // whose deletion state is unknown must not publish or mutate against manga being deleted.
    await scope
        .ServiceProvider.GetRequiredService<IDeletionMarkerSeeder>()
        .SeedAsync(CancellationToken.None);

    // Initialize upscaler models
    if (upscalerConfig.Value.RemoteOnly)
    {
        logger.LogInformation(
            "Upscaler is configured to run only on the remote worker, skipping local model download."
        );
    }
    else
    {
        // Download the models once at startup instead of on every usage
        var mangaJaNaiUpscaler = scope.ServiceProvider.GetRequiredService<IUpscaler>();
        await mangaJaNaiUpscaler.DownloadModelsIfNecessary(CancellationToken.None);
    }
}

// gRPC streaming calls (UploadPage) disable Kestrel's request-body cap themselves
// (Grpc.AspNetCore.Server sets MaxRequestBodySize = null for client/duplex streaming), so
// there is nothing useful to raise here; the handlers bound their own input instead. The global
// per-message receive limit set above (32 MB) is the real per-call ceiling.
app.UseAuthentication();
app.UseAuthorization();

var supportedCultures = new[] { "en-US", "de-DE", "ja-JP" };
var localizationOptions = new RequestLocalizationOptions()
    .SetDefaultCulture("en-US")
    .AddSupportedCultures(supportedCultures)
    .AddSupportedUICultures(supportedCultures);

localizationOptions.RequestCultureProviders.Insert(
    0,
    new CustomRequestCultureProvider(async context =>
    {
        var user = context.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            var localeClaim = user.FindFirst("locale");
            if (localeClaim != null && !string.IsNullOrEmpty(localeClaim.Value))
            {
                return new ProviderCultureResult(localeClaim.Value);
            }
        }
        return await Task.FromResult<ProviderCultureResult?>(null);
    })
);

app.UseRequestLocalization(localizationOptions);

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

// For self hosted apps https redirection doesn't work all too well, so we disable it
//app.UseHttpsRedirection();

app.UseAntiforgery();

app.MapApiEndpoints();
app.MapControllers();
app.MapHealthChecks("/health").AllowAnonymous();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
// Only map these if OIDC is NOT enabled, or map them conditionally
if (!app.Configuration.GetValue<bool>("OIDC:Enabled"))
{
    app.MapAdditionalIdentityEndpoints();
}

// Redirect legacy per-user API keys URL to the server-global settings page.
app.MapGet("/Account/Manage/ApiKeys", () => Results.Redirect("/settings/api-keys"))
    .RequireAuthorization();

// Add OIDC Login/Logout Endpoints if OIDC is enabled
if (app.Configuration.GetValue<bool>("OIDC:Enabled"))
{
    app.MapGet("/Account/LoginOidc", (string? returnUrl) =>
            Results.Challenge(
                new AuthenticationProperties
                {
                    RedirectUri = ReturnUrlValidator.NormalizeOrDefault(returnUrl),
                },
                [OpenIdConnectDefaults.AuthenticationScheme]
            )
        )
        .AllowAnonymous();

    app.MapPost(
            "/Account/LogoutOidc",
            async (
                HttpContext context,
                SignInManager<ApplicationUser> signInManager,
                string? returnUrl
            ) =>
            {
                await signInManager.SignOutAsync();
                await context.SignOutAsync(
                    OpenIdConnectDefaults.AuthenticationScheme,
                    new AuthenticationProperties
                    {
                        RedirectUri = ReturnUrlValidator.NormalizeOrDefault(returnUrl),
                    }
                );
            }
        )
        .RequireAuthorization();
}

app.Run();
// temporary CI source-change probe
