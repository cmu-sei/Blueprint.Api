// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license, please see LICENSE.md in the project root for license information or contact permission@sei.cmu.edu for full terms.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Blueprint.Api.Infrastructure.Extensions;
using Blueprint.Api.Infrastructure.EventHandlers;
using Crucible.Common.EntityEvents.Extensions;
using Blueprint.Api.Data;
using Blueprint.Api.Infrastructure.JsonConverters;
using Blueprint.Api.Infrastructure.Options;
using Blueprint.Api.Services;
using System;
using Blueprint.Api.Infrastructure;
using Blueprint.Api.Infrastructure.Authorization;
using Blueprint.Api.Infrastructure.Filters;
using Blueprint.Api.Infrastructure.Identity;
using Microsoft.AspNetCore.SignalR;
using System.Linq;
using System.Security.Principal;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.JsonWebTokens;
using Crucible.Common.ServiceDefaults;

namespace Blueprint.Api;

public class Startup
{
    public Infrastructure.Options.AuthorizationOptions _authOptions = new();
    public IConfiguration Configuration { get; }
    private string _pathbase;
    private const string _routePrefix = "api";
    private readonly SignalROptions _signalROptions = new();
    private readonly IWebHostEnvironment _env;

    public Startup(IConfiguration configuration, IWebHostEnvironment env)
    {
        _env = env;
        Configuration = configuration;
        Configuration.GetSection("Authorization").Bind(_authOptions);
        Configuration.GetSection("SignalROptions").Bind(_signalROptions);
        _pathbase = Configuration["PathBase"];
    }

    // This method gets called by the runtime. Use this method to add services to the container.
    public void ConfigureServices(IServiceCollection services)
    {
        // Add Azure Application Insights, if connection string is supplied
        string appInsights = Configuration["ApplicationInsights:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(appInsights))
        {
            services.AddApplicationInsightsTelemetry();
        }

        var provider = Configuration["Database:Provider"];
        var connectionString = Configuration.GetConnectionString(provider);
        switch (provider)
        {
            case "InMemory":
                services.AddEventPublishingDbContextFactory<BlueprintContext>((serviceProvider, optionsBuilder) => optionsBuilder
                    .AddInterceptors(serviceProvider.GetRequiredService<SanitizerInterceptor>())
                    .UseInMemoryDatabase("api"));
                break;
            case "Sqlite":
                services.AddEventPublishingDbContextFactory<BlueprintContext>((serviceProvider, optionsBuilder) => optionsBuilder
                   .AddInterceptors(serviceProvider.GetRequiredService<SanitizerInterceptor>())
                   .UseConfiguredDatabase(Configuration))
                    .AddHealthChecks().AddSqlite(connectionString, tags: new[] { "ready", "live" });
                break;
            case "SqlServer":
                services.AddEventPublishingDbContextFactory<BlueprintContext>((serviceProvider, optionsBuilder) => optionsBuilder
                    .AddInterceptors(serviceProvider.GetRequiredService<SanitizerInterceptor>())
                    .UseConfiguredDatabase(Configuration))
                    .AddHealthChecks().AddSqlServer(connectionString, tags: new[] { "ready", "live" });
                break;
            case "PostgreSQL":
                services.AddEventPublishingDbContextFactory<BlueprintContext>((serviceProvider, optionsBuilder) => optionsBuilder
                    .AddInterceptors(serviceProvider.GetRequiredService<SanitizerInterceptor>())
                    .UseConfiguredDatabase(Configuration))
                    .AddHealthChecks().AddNpgSql(connectionString, tags: new[] { "ready", "live" });
                break;
        }

        services.AddOptions()
            .Configure<DatabaseOptions>(Configuration.GetSection("Database"))
            .AddScoped(config => config.GetService<IOptionsMonitor<DatabaseOptions>>().CurrentValue)

            .Configure<ClaimsTransformationOptions>(Configuration.GetSection("ClaimsTransformation"))
            .AddScoped(config => config.GetService<IOptionsMonitor<ClaimsTransformationOptions>>().CurrentValue)

            .Configure<SeedDataOptions>(Configuration.GetSection("SeedData"))
            .AddScoped(config => config.GetService<IOptionsMonitor<SeedDataOptions>>().CurrentValue);

        services
            .Configure<ClientOptions>(Configuration.GetSection("ClientSettings"))
            .AddScoped(config => config.GetService<IOptionsMonitor<ClientOptions>>().CurrentValue);

        services
            .Configure<XApiOptions>(Configuration.GetSection("XApiOptions"))
            .AddScoped(config => config.GetService<IOptionsMonitor<XApiOptions>>().CurrentValue);

        services
            .Configure<AiOptions>(Configuration.GetSection("Ai"))
            .AddScoped(config => config.GetService<IOptionsMonitor<AiOptions>>().CurrentValue);

        services.AddScoped<IClaimsTransformation, AuthorizationClaimsTransformer>();
        services.AddScoped<IUserClaimsService, UserClaimsService>();

        services.AddCors(options => options.UseConfiguredCors(Configuration.GetSection("CorsPolicy")));

        // Some responses are large and highly compressible — a competency framework with
        // its full competency tree runs to well over a megabyte of JSON.
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            // gzip first, deliberately. .NET only exposes Fastest/Optimal for Brotli, and
            // Fastest is Brotli quality 1, which on a 1.5 MB framework is both bigger and
            // slower than gzip at the same setting (410 kB / 105 ms vs 294 kB / 55 ms);
            // Optimal is quality 11, far too slow for a response generated per request.
            // Brotli stays registered for the rare client that accepts only br.
            options.Providers.Add<GzipCompressionProvider>();
            options.Providers.Add<BrotliCompressionProvider>();
            // Only the JSON payloads, deliberately not the defaults: those include
            // text/plain, which is what SignalR long polling uses, and compressing a
            // long-lived poll response buffers it.
            options.MimeTypes = ["application/json", "text/json", "application/problem+json"];
        });
        // Fastest, not Optimal: at these payload sizes the extra ratio is not worth the CPU.
        services.Configure<BrotliCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);
        services.Configure<GzipCompressionProviderOptions>(options => options.Level = CompressionLevel.Fastest);

        services.AddSignalR(o => o.StatefulReconnectBufferSize = _signalROptions.StatefulReconnectBufferSizeBytes)
            .AddJsonProtocol(options =>
            {
                options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
                options.PayloadSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
            });

        // Start every broadcast without waiting for it, so a client that is not taking messages cannot
        // hold up the write that caused it. Registered for MainHub itself, which takes precedence over
        // AddSignalR's open-generic default. Wraps the in-memory manager: a single instance only.
        services.AddSingleton<HubLifetimeManager<Hubs.MainHub>>(sp => new Hubs.NonBlockingHubLifetimeManager<Hubs.MainHub>(
            ActivatorUtilities.CreateInstance<DefaultHubLifetimeManager<Hubs.MainHub>>(sp),
            sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<Hubs.NonBlockingHubLifetimeManager<Hubs.MainHub>>>()));

        services.AddMvc(options =>
        {
            options.Filters.Add(typeof(ValidateModelStateFilter));
            options.Filters.Add(typeof(JsonExceptionFilter));

            // Require all scopes in authOptions
            var policyBuilder = new AuthorizationPolicyBuilder().RequireAuthenticatedUser();
            Array.ForEach(_authOptions.AuthorizationScope.Split(' '), x => policyBuilder.RequireScope(x));

            var policy = policyBuilder.Build();
            options.Filters.Add(new AuthorizeFilter(policy));
        })
        .AddJsonOptions(options =>
        {
            options.JsonSerializerOptions.Converters.Add(new JsonNullableGuidConverter());
            options.JsonSerializerOptions.Converters.Add(new JsonDoubleConverter());
            options.JsonSerializerOptions.Converters.Add(new JsonIntegerConverter());
            options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
            options.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        });

        services.AddSwagger(_authOptions);
        services.AddCiteApiClient();
        services.AddGalleryApiClient();
        services.AddPlayerApiClient();
        services.AddSteamfitterApiClient();
        services.AddCasterApiClient();

        JsonWebTokenHandler.DefaultInboundClaimTypeMap.Clear();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.Authority = _authOptions.Authority;
            options.RequireHttpsMetadata = _authOptions.RequireHttpsMetadata;
            options.SaveToken = true;

            string[] validAudiences;
            if (_authOptions.ValidAudiences != null && _authOptions.ValidAudiences.Any())
            {
                validAudiences = _authOptions.ValidAudiences;
            }
            else
            {
                validAudiences = _authOptions.AuthorizationScope.Split(' ');
            }

            options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
            {
                ValidateAudience = _authOptions.ValidateAudience,
                ValidAudiences = validAudiences
            };
        });

        services.AddRouting(options =>
        {
            options.LowercaseUrls = true;
        });

        services.AddMemoryCache();

        services.AddScoped<ICompetencyFrameworkService, CompetencyFrameworkService>();
        // Singleton: the import POST and the progress GET are separate requests.
        services.AddSingleton<ICompetencyFrameworkImportProgressService, CompetencyFrameworkImportProgressService>();
        services.AddScoped<IProficiencyScaleService, ProficiencyScaleService>();
        services.AddScoped<IProficiencyLevelService, ProficiencyLevelService>();
        services.AddScoped<ITechniqueFrameworkService, TechniqueFrameworkService>();
        services.AddScoped<ITechniqueReleaseService, TechniqueReleaseService>();
        services.AddScoped<ITechniqueCountermeasureService, TechniqueCountermeasureService>();
        services.AddScoped<ICardService, CardService>();
        services.AddScoped<ICardTeamService, CardTeamService>();
        services.AddScoped<ICatalogService, CatalogService>();
        services.AddScoped<ICatalogInjectService, CatalogInjectService>();
        services.AddScoped<ICatalogUnitService, CatalogUnitService>();
        services.AddScoped<ICiteService, CiteService>();
        services.AddScoped<ICiteSubmissionService, CiteSubmissionService>();
        services.AddScoped<ICiteActionService, CiteActionService>();
        services.AddScoped<ICiteDutyService, CiteDutyService>();
        services.AddScoped<IDataFieldService, DataFieldService>();
        services.AddScoped<IDataOptionService, DataOptionService>();
        services.AddScoped<IDataValueService, DataValueService>();
        services.AddScoped<IScenarioEventService, ScenarioEventService>();
        services.AddScoped<IInjectService, InjectService>();
        services.AddScoped<IInjectTypeService, InjectTypeService>();
        services.AddScoped<IIntegrationNameService, IntegrationNameService>();
        services.AddScoped<IInvitationService, InvitationService>();
        services.AddScoped<IInjectTypeService, InjectTypeService>();
        services.AddScoped<IMselService, MselService>();
        services.AddScoped<IMselDraftService, MselDraftService>();
        services.AddScoped<IDataValueDraftService, DataValueDraftService>();
        services.AddScoped<IPageDraftService, PageDraftService>();
        services.AddScoped<IMoveDraftService, MoveDraftService>();
        services.AddScoped<IMselAssistantService, MselAssistantService>();
        services.AddScoped<IArticleDraftService, ArticleDraftService>();
        services.AddScoped<IProfileDraftService, ProfileDraftService>();
        services.AddScoped<BedrockAiModelClient>();
        services.AddScoped<OpenAiModelClient>();
        services.AddScoped<IAiModelClient, AiModelRouter>();
        services.AddScoped<IAiImageClient, BedrockAiImageClient>();
        services.AddScoped<PollySpeechClient>();
        services.AddScoped<OpenAiSpeechClient>();
        services.AddScoped<IAiSpeechClient, AiSpeechRouter>();
        services.AddScoped<IAudioDraftService, AudioDraftService>();
        services.AddScoped<IAiUsageContext, AiUsageContext>();
        services.AddScoped<IAiProgress, AiProgress>();
        services.AddScoped<IAiUsageRecorder, AiUsageRecorder>();
        services.AddScoped<IAiUsageService, AiUsageService>();
        services.AddScoped<IMselBuildService, MselBuildService>();
        services.AddScoped<IMselPageService, MselPageService>();
        services.AddScoped<IMselImageService, MselImageService>();
        services.AddScoped<IMselScoringModelService, MselScoringModelService>();
        services.AddScoped<IMselUnitService, MselUnitService>();
        services.AddScoped<IMselCompetencyService, MselCompetencyService>();
        services.AddScoped<IMselTechniqueService, MselTechniqueService>();
        services.AddScoped<ITeamCompetencyService, TeamCompetencyService>();
        services.AddScoped<IMoveService, MoveService>();
        services.AddScoped<IOrganizationService, OrganizationService>();
        services.AddScoped<INetworkService, NetworkService>();
        services.AddScoped<IHostService, HostService>();
        services.AddScoped<IPlayerApplicationService, PlayerApplicationService>();
        services.AddScoped<IPlayerApplicationTeamService, PlayerApplicationTeamService>();
        services.AddScoped<IPlayerService, PlayerService>();
        services.AddScoped<ICasterService, CasterService>();
        // the CTI indicator set reads the range's machines and networks this way; one reader of the topology is a follow-up
        services.AddScoped<ICasterRangeClient, CasterRangeClient>();
        services.AddScoped<ICasterExportService, CasterExportService>();
        services.AddScoped<ITeamService, TeamService>();
        services.AddScoped<ITeamUserService, TeamUserService>();
        services.AddScoped<IUnitService, UnitService>();
        services.AddScoped<IUnitUserService, UnitUserService>();
        services.AddScoped<IUserService, UserService>();
        services.AddScoped<IUserMselRoleService, UserMselRoleService>();
        services.AddScoped<IUserTeamRoleService, UserTeamRoleService>();
        services.AddScoped<IGroupService, GroupService>();
        services.AddScoped<ISystemRoleService, SystemRoleService>();
        services.AddScoped<IBlueprintAuthorizationService, BlueprintAuthorizationService>();
        services.AddScoped<IIdentityResolver, IdentityResolver>();
        services.AddSingleton<IUserIdProvider, SubUserIdProvider>();
        services.AddSingleton<Hubs.HubCache>();
        services.AddSingleton<MselBuildClaims>();
        services.AddSingleton<IHttpContextAccessor, HttpContextAccessor>();
        services.AddScoped<IPrincipal>(p => p.GetService<IHttpContextAccessor>()?.HttpContext?.User);
        services.AddScoped<IXApiService, XApiService>();
        services.AddScoped<IXApiQueueService, XApiQueueService>();
        services.AddScoped<ILmtService, LmtService>();
        services.AddHttpClient();

        // Register xAPI Background Service
        services.AddHostedService<Services.XApiBackgroundService>();

        services.AddSingleton<IIntegrationQueue, IntegrationQueue>();
        services.AddSingleton<IntegrationService>();
        services.AddSingleton<IIntegrationService>(sp => sp.GetRequiredService<IntegrationService>());
        services.AddHostedService(sp => sp.GetRequiredService<IntegrationService>());
        services.AddSingleton<IJoinQueue, JoinQueue>();
        services.AddHostedService<JoinService>();
        services.AddSingleton<IAddApplicationQueue, AddApplicationQueue>();
        services.AddHostedService<AddApplicationService>();
        services.AddHostedService<SteamfitterStartService>();

        ApplyPolicies(services);

        services.AddTransient<SanitizerInterceptor>();
        services.AddMediatR(cfg => cfg.RegisterServicesFromAssemblyContaining<Startup>());
        services
            .Configure<ResourceOwnerAuthorizationOptions>(Configuration.GetSection("ResourceOwnerAuthorization"))
            .AddScoped(config => config.GetService<IOptionsMonitor<ResourceOwnerAuthorizationOptions>>().CurrentValue);

        // add Crucible Common Service Defaults with configuration from appsettings
        services.AddServiceDefaults(_env, Configuration, openTelemetryOptions =>
        {
            // Bind configuration from appsettings.json "OpenTelemetry" section
            var telemetrySection = Configuration.GetSection("OpenTelemetry");
            if (telemetrySection.Exists())
            {
                telemetrySection.Bind(openTelemetryOptions);
            }
        });

        services.AddHtmlSanitizer(Configuration);
    }

    // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }
        app.UsePathBase(_pathbase);
        app.UseResponseCompression();
        app.UseRouting();
        app.UseCors("default");

        //move any querystring jwt to Auth bearer header
        app.Use(async (context, next) =>
        {
            if (string.IsNullOrWhiteSpace(context.Request.Headers["Authorization"])
                && context.Request.QueryString.HasValue)
            {
                string token = context.Request.QueryString.Value
                    .Substring(1)
                    .Split('&')
                    .SingleOrDefault(x => x.StartsWith("bearer="))?.Split('=')[1];

                if (!String.IsNullOrWhiteSpace(token))
                    context.Request.Headers.Append("Authorization", new[] { $"Bearer {token}" });
            }

            await next.Invoke();

        });

        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.RoutePrefix = _routePrefix;
            c.SwaggerEndpoint($"{_pathbase}/swagger/v1/swagger.json", "Blueprint v1");
            c.OAuthClientId(_authOptions.ClientId);
            c.OAuthClientSecret(_authOptions.ClientSecret);
            c.OAuthAppName(_authOptions.ClientName);
            c.OAuthUsePkce();
        });

        app.UseAuthentication();
        app.UseAuthorization();

        app.UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHub<Hubs.MainHub>("/hubs/main", options =>
                {
                    options.AllowStatefulReconnects = _signalROptions.EnableStatefulReconnect;
                });
                endpoints.MapHealthChecks($"/{_routePrefix}/health/ready", new HealthCheckOptions()
                {
                    Predicate = (check) => check.Tags.Contains("ready"),
                });
                endpoints.MapHealthChecks($"/{_routePrefix}/health/live", new HealthCheckOptions()
                {
                    Predicate = (check) => check.Tags.Contains("live"),
                });
            }
        );

        app.UseHttpContext();
    }


    private void ApplyPolicies(IServiceCollection services)
    {
        services.AddAuthorizationPolicy(_authOptions);
    }
}
