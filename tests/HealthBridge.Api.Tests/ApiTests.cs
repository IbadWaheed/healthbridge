using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using HealthBridge.Api.Data;
using HealthBridge.Api.Endpoints;
using HealthBridge.Api.Services;
using HealthBridge.X12;
using HealthBridge.X12.Transactions;
using HealthBridge.X12.Validation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HealthBridge.Api.Tests;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "healthbridge-tests", Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(Root);
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Default", $"Data Source={Path.Combine(Root, "test.db")}");
        builder.UseSetting("Auth:EnableDemoUsers", "true");
        builder.UseSetting("Edi:EnableWorker", "false");                 // tests drive the worker explicitly
        builder.UseSetting("Transport:LocalRoot", Path.Combine(Root, "edi"));
        builder.UseSetting("Transport:SimulateClearinghouse", "false");
    }
}

public class ApiTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private async Task<HttpClient> ClientAs(string user)
    {
        var client = factory.CreateClient();
        var res = await client.PostAsJsonAsync("/auth/token", new { username = user, password = "demo" });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<PatientDto> Patient(HttpClient c, string memberId) =>
        (await c.GetFromJsonAsync<List<PatientDto>>($"/api/patients?search={memberId}", Json))!.Single();

    [Fact]
    public async Task Requires_authentication()
    {
        var res = await factory.CreateClient().GetAsync("/api/patients");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
    {
        var res = await factory.CreateClient().PostAsJsonAsync("/auth/token", new { username = "admin", password = "nope" });
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Front_desk_cannot_see_claims_or_audit()
    {
        var c = await ClientAs("frontdesk");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/patients")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/claims")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/audit")).StatusCode);
    }

    [Fact]
    public async Task Eligibility_check_returns_active_coverage()
    {
        var c = await ClientAs("frontdesk");
        var p = await Patient(c, "W100200300");

        var res = await c.PostAsync($"/api/patients/{p.Id}/eligibility", null);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.True(body.GetProperty("isActive").GetBoolean());
        Assert.Contains(body.GetProperty("benefits").EnumerateArray(), b => b.GetProperty("code").GetString() == "B");
    }

    [Fact]
    public async Task Eligibility_check_reports_unknown_member()
    {
        var c = await ClientAs("frontdesk");
        var p = await Patient(c, "X000000001");

        var body = await (await c.PostAsync($"/api/patients/{p.Id}/eligibility", null)).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.False(body.GetProperty("isActive").GetBoolean());
        Assert.Equal("75", body.GetProperty("rejections")[0].GetProperty("reasonCode").GetString());
    }

    [Fact]
    public async Task Invalid_claim_is_rejected_before_submission()
    {
        var c = await ClientAs("biller");
        var p = await Patient(c, "W555666777");
        var res = await c.PostAsJsonAsync("/api/claims", new CreateClaim(p.Id, ["J06.9"],
            [new CreateClaimLine("99213", 100m, 1, new DateOnly(2026, 3, 1), [3], null)]), Json);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Claim_flows_from_draft_to_accepted_via_837_and_999()
    {
        var c = await ClientAs("biller");
        var p = await Patient(c, "W555666777");

        var created = await c.PostAsJsonAsync("/api/claims", new CreateClaim(p.Id, ["J06.9", "R05.9"],
        [
            new CreateClaimLine("99213", 125m, 1, new DateOnly(2026, 3, 10), [1, 2], ["25"]),
            new CreateClaimLine("87880", 40m, 1, new DateOnly(2026, 3, 10), [1], null),
        ]), Json);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var claim = (await created.Content.ReadFromJsonAsync<ClaimDto>(Json))!;
        Assert.Equal(165m, claim.TotalCharge);

        Assert.Equal(HttpStatusCode.Accepted, (await c.PostAsync($"/api/claims/{claim.Id}/submit", null)).StatusCode);

        // Run one worker cycle: queued claim -> 837P file on the transport.
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        var transport = (LocalFolderTransport)scope.ServiceProvider.GetRequiredService<IFileTransport>();
        var worker = new ClaimSubmissionWorker(factory.Services.GetRequiredService<IServiceScopeFactory>(),
            scope.ServiceProvider.GetRequiredService<IOptions<EdiOptions>>(), NullLogger<ClaimSubmissionWorker>.Instance);
        await worker.SubmitQueuedAsync(db, transport, CancellationToken.None);

        var file = Assert.Single(Directory.GetFiles(transport.Outbound, "*.x12"));
        var doc = X12Parser.Parse(await File.ReadAllTextAsync(file));
        Assert.True(X12Validator.Validate(doc).IsValid);

        // Clearinghouse answers with a 999; the worker picks it up and accepts the claim.
        await File.WriteAllTextAsync(Path.Combine(transport.Inbound, "ack.999"),
            Ack999.Build(doc, X12Validator.Validate(doc), new X12EnvelopeOptions { SenderId = "CH", ReceiverId = "HB" }));
        await worker.ProcessAcknowledgmentsAsync(db, transport, CancellationToken.None);

        var after = await c.GetFromJsonAsync<ClaimDto>($"/api/claims/{claim.Id}", Json);
        Assert.Equal("Accepted", after!.Status);
        Assert.NotNull(after.BatchId);
    }

    [Fact]
    public async Task Patient_access_is_audited_with_an_intact_hash_chain()
    {
        var front = await ClientAs("frontdesk");
        var p = await Patient(front, "W100200300");
        await front.GetAsync($"/api/patients/{p.Id}");

        var admin = await ClientAs("admin");
        JsonElement entries = default;
        for (var i = 0; i < 50; i++) // audit writes are asynchronous
        {
            entries = await admin.GetFromJsonAsync<JsonElement>($"/api/audit?patientId={p.Id}", Json);
            if (entries.EnumerateArray().Any(e => e.GetProperty("userName").GetString() == "frontdesk")) break;
            await Task.Delay(100);
        }

        var read = entries.EnumerateArray().First(e => e.GetProperty("userName").GetString() == "frontdesk");
        Assert.Equal("Read", read.GetProperty("action").GetString());
        Assert.Equal("Patient", read.GetProperty("resourceType").GetString());

        var verify = await admin.GetFromJsonAsync<JsonElement>("/api/audit/verify", Json);
        Assert.True(verify.GetProperty("intact").GetBoolean());
    }
}
