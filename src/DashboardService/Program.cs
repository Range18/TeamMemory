using GroupDashboard.Api.Auth;
using GroupDashboard.Api.Data;
using GroupDashboard.Api.Hubs;
using GroupDashboard.Api.Messaging;
using GroupDashboard.Api.Services;
using MassTransit;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using DashboardService.Consumers;
using Npgsql;
using OpenTelemetry.Trace;
using Shared.Contracts.Analytics;
using Shared.Observability;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Shared.Web;
using Shared.Web.Authentication;

var builder = WebApplication.CreateBuilder(args);
builder.AddTeamMemoryLogging("teammemory-dashboard");
builder.Services.AddTeamMemoryHttpErrors();
builder.Services.AddTeamMemoryMetrics("teammemory-dashboard");
builder.AddTeamMemoryTracing("teammemory-dashboard", tracing =>
{
    tracing.AddAspNetCoreInstrumentation(options =>
        options.Filter = context => !context.Request.Path.StartsWithSegments("/health")
            && !context.Request.Path.StartsWithSegments("/metrics"));
    tracing.AddNpgsql();
});
builder.Services.AddTeamMemoryHealth(builder.Configuration, requiresInitialization: true,
    requiredWorkers: [nameof(DigestNotificationWorker)],
    databaseProbe: (services, ct) => services.GetRequiredService<AppDbContext>().Database.CanConnectAsync(ct));
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(45));


var connectionString = builder.Configuration.GetConnectionString("Postgres")
    ?? throw new InvalidOperationException("ConnectionStrings:Postgres is not configured.");

builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddSingleton<TelegramInitDataValidator>();
builder.Services.AddScoped<IVerifiedTelegramUserStore, VerifiedUserStore>();
builder.Services.AddSingleton<GroupAccessPolicy>();
builder.Services.AddSingleton<TelegramChatRequestService>();
builder.Services.AddControllers();
builder.Services.AddSignalR();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOptions<DigestOptions>().BindConfiguration("Digest")
    .Validate(o => TimeZoneInfo.TryFindSystemTimeZoneById(o.TimeZone, out _), "Unknown digest time zone.")
    .Validate(o => DigestFormatter.IsValidTemplate(o.Template), "Digest template must contain all five placeholders.")
    .Validate(o => o.NotificationPollSeconds is >= 1 and <= 60,
        "Invalid digest notification settings.").ValidateOnStart();
builder.Services.AddScoped<AnalyticsEventInbox>();
builder.Services.AddScoped<GroupDigestService>();
builder.Services.AddScoped<GroupRegistrar>();
builder.Services.AddHostedService<DigestNotificationWorker>();

builder.Services
    .AddAuthentication("TelegramMiniApp")
    .AddScheme<AuthenticationSchemeOptions, TelegramMiniAppAuthenticationHandler>(
        "TelegramMiniApp", _ => { });
builder.Services.AddAuthorization();

var rabbitMq = builder.Configuration.GetSection("RabbitMq");
var groupUpdatesQueue = rabbitMq["QueueName"] ?? "groups.updated.v1";

builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<GroupUpdatesConsumer>().ExcludeFromConfigureEndpoints();
    x.AddConsumer<GroupRegistrationConsumer>();
    x.AddConsumer<AnalyticsEventConsumer<NewTaskReported>>();
    x.AddConsumer<AnalyticsEventConsumer<BlockerDetected>>();
    x.AddConsumer<AnalyticsEventConsumer<TaskAtRisk>>();
    x.AddConsumer<AnalyticsEventConsumer<TaskUpdated>>();
    x.AddConfigureEndpointsCallback((name, endpoint) =>
        endpoint.UseMessageRetry(r =>
        {
            r.Ignore<InvalidDataException>();
            r.Intervals(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
        }));
    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.UseConsumeFilter(typeof(InitializationFilter<>), context);
        cfg.UseConsumeFilter(typeof(CorrelationConsumeFilter<>), context);
        cfg.Host(
            rabbitMq["Host"] ?? "localhost",
            rabbitMq.GetValue<ushort>("Port", 5672),
            rabbitMq["VirtualHost"] ?? "/",
            h =>
            {
                h.Username(rabbitMq["Username"] ?? "teammemory");
                h.Password(rabbitMq["Password"] ?? "teammemory");
            });

        cfg.ReceiveEndpoint(groupUpdatesQueue, endpoint =>
        {
            endpoint.UseRawJsonDeserializer(RawSerializerOptions.All, isDefault: true);
            endpoint.UseMessageRetry(retry =>
            {
                retry.Intervals(1000, 5000, 10000);
                retry.Ignore<InvalidDataException>();
            });
            endpoint.ConfigureConsumer<GroupUpdatesConsumer>(context);
        });
        cfg.ConfigureEndpoints(context);
    });
});

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()
    ?? ["http://localhost:5173"];

builder.Services.AddCors(options =>
{
    options.AddPolicy("MiniApp", policy => policy
        .WithOrigins(allowedOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()
        .AllowCredentials());
});

builder.Services.AddTeamMemoryInitialization(async (services, ct) =>
{
    await using (var scope = services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await DashboardSchema.Initialize(db, ct);
    }
});

var app = builder.Build();
app.UseTeamMemoryCorrelation();
app.UseTeamMemoryHttpErrors();
app.UseTeamMemoryMetrics();
app.UseTeamMemoryHealth();

app.UseCors("MiniApp");
app.UseAuthentication();
app.UseAuthorization();



app.MapControllers();
app.MapHub<GroupsHub>("/hubs/groups").RequireAuthorization();

app.Run();

public partial class Program;

namespace DashboardService { public sealed class ApiEntryPoint; }
