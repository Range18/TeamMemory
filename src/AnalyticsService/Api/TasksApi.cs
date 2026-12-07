using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AnalyticsService.Analysis;
using AnalyticsService.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shared.Contracts.Analytics;
using Shared.Observability;
using Shared.Web;
using Shared.Web.Authentication;

namespace AnalyticsService.Api;

public static class TasksApi
{
    public static IServiceCollection AddTasksApi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<TelegramInitDataValidator>();
        services.AddAuthentication("TelegramMiniApp")
            .AddScheme<AuthenticationSchemeOptions, TelegramMiniAppAuthenticationHandler>("TelegramMiniApp", _ => { });
        services.AddAuthorization();
        services.AddControllers().AddJsonOptions(o => o.JsonSerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow);
        services.AddHttpClient<ManagedTaskAccess>(client =>
        {
            var address = configuration["TaskApi:DashboardUrl"] ?? "http://localhost:5080/";
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                || uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidOperationException("TaskApi:DashboardUrl must be an HTTP origin.");
            client.BaseAddress = uri;
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        return services;
    }
}

public sealed class ManagedTaskAccess(HttpClient client, IOptions<AnalyticsOptions> options)
{
    public async Task<string[]> Teams(HttpRequest request, CancellationToken ct)
    {
        // Dashboard authenticates the signed identity again and reads its own membership database.
        using var forwarded = new HttpRequestMessage(HttpMethod.Get, "api/groups");
        forwarded.Headers.Add("X-Telegram-Init-Data", request.Headers["X-Telegram-Init-Data"].ToString());
        if (CorrelationContext.Current is { } correlation) forwarded.Headers.Add(CorrelationContext.HeaderName, correlation);
        using var response = await client.SendAsync(forwarded, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new ApiException(403);
        if (!response.IsSuccessStatusCode) throw new ApiException(503);
        try
        {
            var groups = await response.Content.ReadFromJsonAsync<ManagedGroup[]>(ct) ?? throw new JsonException();
            return groups.Select(g => long.TryParse(g.ChatId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id != 0
                ? options.Value.GetTeamId(id) : throw new JsonException()).Distinct().ToArray();
        }
        catch (JsonException) { throw new ApiException(503); }
    }

    private sealed record ManagedGroup(string ChatId);
}

public sealed record CreateTaskRequest
{
    [Required] public required long ChatId { get; init; }
    [Required, StringLength(2000, MinimumLength = 1)] public required string Title { get; init; }
    [Range(1, long.MaxValue)] public required long EmployeeId { get; init; }
    [StringLength(2000)] public string? NextStep { get; init; }
    public double? EstimateDays { get; init; }
}

public sealed record PatchTaskRequest
{
    [Range(1, int.MaxValue)] public required int Version { get; init; }
    [StringLength(2000, MinimumLength = 1)] public string? Title { get; init; }
    [Range(1, long.MaxValue)] public long? EmployeeId { get; init; }
    public string? Status { get; init; }
    [StringLength(2000)] public string? NextStep { get; init; }
    public bool ClearNextStep { get; init; }
    public double? EstimateDays { get; init; }
    public bool ClearEstimate { get; init; }
}

[ApiController, Authorize, Route("api/tasks")]
public sealed class TasksController(IDbContextFactory<AnalyticsDbContext> factory, ManagedTaskAccess access,
    IOptions<AnalyticsOptions> options, TimeProvider timeProvider) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] long? chatId, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50, [FromQuery] bool includeArchived = false, CancellationToken ct = default)
    {
        if (page is < 1 or > 1000000 || pageSize is < 1 or > 100 || chatId == 0) throw new ApiException(400);
        var teams = await access.Teams(Request, ct);
        if (chatId is { } chat)
        {
            var team = options.Value.GetTeamId(chat);
            if (!teams.Contains(team)) throw new ApiException(403);
            teams = [team];
        }
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.Tasks.AsNoTracking().Where(t => teams.Contains(t.TeamId) && (includeArchived || !t.Archived));
        var rows = await query.OrderBy(t => t.Id).Skip((page - 1) * pageSize).Take(pageSize + 1).ToArrayAsync(ct);
        return Ok(new { items = rows.Take(pageSize).Select(Read), page, pageSize, hasMore = rows.Length > pageSize });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var teams = await access.Teams(Request, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        return Ok(Read(await Find(db, id, teams, ct)));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateTaskRequest request, CancellationToken ct)
    {
        if (request.ChatId == 0 || string.IsNullOrWhiteSpace(request.Title) || !ValidEstimate(request.EstimateDays)
            || !Guid.TryParse(Request.Headers["Idempotency-Key"], out var id) || id == Guid.Empty) throw new ApiException(400);
        var teams = await access.Teams(Request, ct);
        var team = options.Value.GetTeamId(request.ChatId);
        if (!teams.Contains(team)) throw new ApiException(403);
        var actor = Actor();
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { actor, request }))));
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Serializes concurrent retries of one creation key across API instances.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({id.ToString()},11))", ct);
        if (await db.Tasks.SingleOrDefaultAsync(t => t.Id == id, ct) is { } existing)
        {
            if (existing.TeamId != team || existing.CreateFingerprint != fingerprint) throw new ApiException(409);
            return Ok(Read(existing));
        }
        var now = timeProvider.GetUtcNow();
        var task = new TrackedTask
        {
            Id = id,
            TeamId = team,
            Title = request.Title.Trim(),
            EmployeeId = request.EmployeeId,
            NextStep = request.NextStep,
            EstimateDays = request.EstimateDays,
            StartedAt = now,
            LastActivityAt = now,
            Version = 1
        };
        var entity = new TaskEntity { Id = id, TeamId = team, CreateFingerprint = fingerprint };
        db.Tasks.Add(entity);
        await Save(db, entity, task, actor, "manual_create", ct);
        await transaction.CommitAsync(ct);
        return Created("/api/tasks/" + id, task);
    }

    [HttpPatch("{id:guid}")]
    public Task<IActionResult> Patch(Guid id, PatchTaskRequest request, CancellationToken ct) => Mutate(id, request, false, request.Version, ct);

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Delete(Guid id, [FromQuery] int version, CancellationToken ct) => Mutate(id, null, true, version, ct);

    private async Task<IActionResult> Mutate(Guid id, PatchTaskRequest? patch, bool archive, int version, CancellationToken ct)
    {
        if (version < 1 || patch is { } p && (p.Title is not null && string.IsNullOrWhiteSpace(p.Title)
            || p.Status is not null && p.Status is not ("in_progress" or "blocked" or "done") || !ValidEstimate(p.EstimateDays)
            || p.ClearNextStep && p.NextStep is not null || p.ClearEstimate && p.EstimateDays is not null
            || p.Title is null && p.EmployeeId is null && p.Status is null && p.NextStep is null && !p.ClearNextStep && p.EstimateDays is null && !p.ClearEstimate))
            throw new ApiException(400);
        var teams = await access.Teams(Request, ct);
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entity = await Find(db, id, teams, ct);
        if (archive && entity.Archived) return NoContent(); // Idempotent archive retry, no second event.
        if (entity.Version != version || entity.Archived || version == int.MaxValue) throw new ApiException(409);
        var task = Read(entity);
        task.Archived = archive;
        task.Version++;
        if (timeProvider.GetUtcNow() > task.LastActivityAt) task.LastActivityAt = timeProvider.GetUtcNow();
        if (patch is { } update)
        {
            if (update.Status is not null and not "blocked" && task.Blockers.Count > 0) throw new ApiException(409);
            task.Title = update.Title?.Trim() ?? task.Title;
            task.EmployeeId = update.EmployeeId ?? task.EmployeeId;
            task.Status = update.Status ?? task.Status;
            task.NextStep = update.ClearNextStep ? null : update.NextStep ?? task.NextStep;
            task.EstimateDays = update.ClearEstimate ? null : update.EstimateDays ?? task.EstimateDays;
        }
        task.AtRisk = !archive && TaskChangeApplier.IsAtRisk(task, timeProvider.GetUtcNow(), options.Value.RiskMultiplier);
        await Save(db, entity, task, Actor(), archive ? "manual_archive" : "manual_update", ct);
        await transaction.CommitAsync(ct);
        return archive ? NoContent() : Ok(task);
    }

    private static async Task<TaskEntity> Find(AnalyticsDbContext db, Guid id, string[] teams, CancellationToken ct)
    {
        var task = await db.Tasks.SingleOrDefaultAsync(t => t.Id == id && teams.Contains(t.TeamId), ct);
        return task ?? throw new ApiException(404); // No task existence leak across teams.
    }

    private long Actor() => long.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!, CultureInfo.InvariantCulture);
    private static bool ValidEstimate(double? value) => value is null || double.IsFinite(value.Value) && value > 0 && value <= 3650;
    private static TrackedTask Read(TaskEntity entity) => AnalysisJson.Read<TrackedTask>(entity.State);

    private static async Task Save(AnalyticsDbContext db, TaskEntity entity, TrackedTask task, long actor, string action, CancellationToken ct)
    {
        entity.State = AnalysisJson.Write(task);
        entity.EmployeeId = task.EmployeeId;
        entity.Version = task.Version;
        entity.Archived = task.Archived;
        var description = action == "manual_archive" ? "Task archived through REST." : "Task saved through REST.";
        db.TaskChanges.Add(new TaskChange
        {
            TaskId = task.Id,
            ActorTelegramId = actor,
            Action = action,
            ChangeRef = "rest-" + task.Version.ToString(CultureInfo.InvariantCulture),
            EffectiveAt = task.LastActivityAt,
            Payload = AnalysisJson.Write(new AnalysisChange
            {
                ChangeRef = "rest",
                Action = action,
                Description = task.NextStep,
                Title = task.Title,
                Status = task.Status,
                EmployeeId = task.EmployeeId,
                EstimateDays = task.EstimateDays,
                EvidenceEventIds = [],
                Confidence = 1
            })
        });
        TaskAnalyticsEvent message = task.Version == 1 ? new NewTaskReported
        {
            Source = "analytics",
            CorrelationId = CorrelationContext.Current ?? task.Id.ToString(),
            TeamId = task.TeamId,
            TaskId = task.Id,
            Title = task.Title,
            EmployeeId = task.EmployeeId,
            Description = description,
            EvidenceEventIds = []
        } : new TaskUpdated
        {
            Source = "analytics",
            CorrelationId = CorrelationContext.Current ?? task.Id.ToString(),
            TeamId = task.TeamId,
            TaskId = task.Id,
            Title = task.Title,
            EmployeeId = task.EmployeeId,
            Description = description,
            EvidenceEventIds = [],
            Version = task.Version,
            Status = task.Status,
            Archived = task.Archived
        };
        db.OutboxMessages.Add(new OutboxMessage
        {
            EventId = message.EventId,
            EventType = message.GetType().Name,
            Payload = JsonSerializer.Serialize(message, message.GetType()),
            TraceParent = TeamMemoryTelemetry.CurrentTraceParent
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ApiException(409); }
    }
}
