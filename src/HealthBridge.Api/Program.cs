using System.Text.Json.Serialization;
using HealthBridge.Api.Auth;
using HealthBridge.Api.Data;
using HealthBridge.Api.Endpoints;
using HealthBridge.Api.Services;
using HealthBridge.Audit;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using Scalar.AspNetCore;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- Options ----
builder.Services.Configure<EdiOptions>(config.GetSection("Edi"));
builder.Services.Configure<TransportOptions>(config.GetSection("Transport"));
var authOptions = config.GetSection("Auth").Get<AuthOptions>() ?? new AuthOptions();
using var startupLog = LoggerFactory.Create(l => l.AddConsole());
var signingKey = AuthSetup.ResolveKey(authOptions, startupLog.CreateLogger("Auth"));

// ---- Data: SQLite for a zero-setup demo, SQL Server for real deployments ----
builder.Services.AddDbContext<AppDb>(o =>
{
    var cs = config.GetConnectionString("Default") ?? "Data Source=healthbridge.db";
    if (config["Database:Provider"] == "SqlServer") o.UseSqlServer(cs, sql => sql.EnableRetryOnFailure());
    else o.UseSqlite(cs);
});

// ---- Auth ----
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o => o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidIssuer = authOptions.Issuer,
        ValidAudience = authOptions.Audience,
        IssuerSigningKey = signingKey,
        ClockSkew = TimeSpan.FromSeconds(30),
    });
builder.Services.AddAuthorization();

// ---- Audit trail, EDI services, background processing ----
builder.Services.AddAuditTrail<EfAuditStore>();
builder.Services.AddScoped<IEligibilityGateway, MockEligibilityGateway>();
var transport = config.GetSection("Transport").Get<TransportOptions>() ?? new TransportOptions();
if (transport.Mode.Equals("Sftp", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddSingleton<IFileTransport, SftpTransport>();
}
else
{
    builder.Services.AddSingleton<LocalFolderTransport>();
    builder.Services.AddSingleton<IFileTransport>(sp => sp.GetRequiredService<LocalFolderTransport>());
    if (transport.SimulateClearinghouse) builder.Services.AddHostedService<ClearinghouseSimulator>();
}
if (config.GetValue("Edi:EnableWorker", true)) builder.Services.AddHostedService<ClaimSubmissionWorker>();

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info = new OpenApiInfo
    {
        Title = "HealthBridge API",
        Version = "v1",
        Description = "Eligibility (270/271), professional claims (837P), 999 acknowledgments and a tamper-evident audit trail.",
    };
    return Task.CompletedTask;
}));

var app = builder.Build();

await using (var scope = app.Services.CreateAsyncScope())
    await SeedData.EnsureSeededAsync(scope.ServiceProvider.GetRequiredService<AppDb>());

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();
app.UseAuditTrail();

app.MapOpenApi();
app.MapScalarApiReference(o => o.WithTitle("HealthBridge API"));
app.MapGet("/", () => Results.Redirect("/scalar")).ExcludeFromDescription();
app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous().WithTags("Health");
app.MapAuth(authOptions, signingKey);
app.MapHealthBridge();

app.Run();

public partial class Program;
