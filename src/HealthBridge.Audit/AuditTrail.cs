using System.Diagnostics;
using System.Security.Claims;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HealthBridge.Audit;

/// <summary>Persistence for audit records. Implementations must preserve insertion order.</summary>
public interface IAuditStore
{
    Task<string?> GetLastHashAsync(CancellationToken ct);
    Task AppendAsync(AuditEntry entry, CancellationToken ct);
}

/// <summary>Endpoint metadata marking a request as auditable.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class AuditedAttribute(string resourceType, AuditAction action) : Attribute
{
    public string ResourceType { get; } = resourceType;
    public AuditAction Action { get; } = action;
    /// <summary>Route value holding the resource id (default "id").</summary>
    public string IdRouteValue { get; init; } = "id";
    /// <summary>Route value holding the patient id, when the resource belongs to a patient.</summary>
    public string? PatientRouteValue { get; init; }
}

public static class AuditTrailExtensions
{
    /// <summary>Registers the audit pipeline with the given store.</summary>
    public static IServiceCollection AddAuditTrail<TStore>(this IServiceCollection services)
        where TStore : class, IAuditStore
    {
        services.AddScoped<IAuditStore, TStore>();
        services.AddSingleton(Channel.CreateBounded<AuditEntry>(new BoundedChannelOptions(10_000)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait, // never silently drop audit records
        }));
        services.AddHostedService<AuditWriter>();
        return services;
    }

    public static IApplicationBuilder UseAuditTrail(this IApplicationBuilder app) => app.UseMiddleware<AuditMiddleware>();

    /// <summary>Minimal-API helper: <c>app.MapGet(...).Audited("Patient", AuditAction.Read)</c>.</summary>
    public static TBuilder Audited<TBuilder>(this TBuilder builder, string resourceType, AuditAction action,
        string idRouteValue = "id", string? patientRouteValue = null) where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new AuditedAttribute(resourceType, action)
        {
            IdRouteValue = idRouteValue,
            PatientRouteValue = patientRouteValue,
        });
}

/// <summary>Captures who did what to which resource, after the endpoint has run.</summary>
internal sealed class AuditMiddleware(RequestDelegate next, Channel<AuditEntry> channel)
{
    public async Task InvokeAsync(HttpContext ctx)
    {
        var audited = ctx.GetEndpoint()?.Metadata.GetMetadata<AuditedAttribute>();
        if (audited is null)
        {
            await next(ctx);
            return;
        }

        var sw = Stopwatch.StartNew();
        var failed = false;
        try
        {
            await next(ctx);
        }
        catch
        {
            failed = true;
            throw;
        }
        finally
        {
            var status = failed ? 500 : ctx.Response.StatusCode;
            var user = ctx.User;
            var entry = new AuditEntry
            {
                // Millisecond precision survives every common database column type.
                TimestampUtc = new DateTime(DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond, DateTimeKind.Utc),
                UserId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub"),
                UserName = user.Identity?.Name,
                Action = audited.Action,
                ResourceType = audited.ResourceType,
                ResourceId = ctx.GetRouteValue(audited.IdRouteValue)?.ToString() ?? ctx.Items["audit:resourceId"]?.ToString(),
                PatientId = audited.PatientRouteValue is null ? ctx.Items["audit:patientId"]?.ToString()
                    : ctx.GetRouteValue(audited.PatientRouteValue)?.ToString(),
                HttpMethod = ctx.Request.Method,
                Path = ctx.Request.Path,
                StatusCode = status,
                Outcome = status is 401 or 403 ? AuditOutcome.Denied : status >= 400 ? AuditOutcome.Failed : AuditOutcome.Success,
                IpAddress = ctx.Connection.RemoteIpAddress?.ToString(),
                CorrelationId = ctx.TraceIdentifier,
                DurationMs = sw.ElapsedMilliseconds,
            };
            await channel.Writer.WriteAsync(entry, CancellationToken.None);
        }
    }
}

/// <summary>Single writer that chains and persists entries in order, off the request path.</summary>
internal sealed class AuditWriter(Channel<AuditEntry> channel, IServiceScopeFactory scopes, ILogger<AuditWriter> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? last = null;
        await foreach (var entry in channel.Reader.ReadAllAsync(stoppingToken))
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var store = scope.ServiceProvider.GetRequiredService<IAuditStore>();
                    last ??= await store.GetLastHashAsync(stoppingToken) ?? AuditChain.Genesis;
                    entry.PreviousHash = last;
                    entry.Hash = AuditChain.ComputeHash(entry);
                    await store.AppendAsync(entry, stoppingToken);
                    last = entry.Hash;
                    break;
                }
                catch (Exception ex) when (attempt < 5 && !stoppingToken.IsCancellationRequested)
                {
                    last = null; // re-read the chain head after a failure
                    log.LogWarning(ex, "Audit write failed (attempt {Attempt}); retrying", attempt);
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), stoppingToken);
                }
            }
        }
    }
}
