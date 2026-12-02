using System.Globalization;
using System.Text;
using HealthBridge.Api.Auth;
using HealthBridge.Api.Data;
using HealthBridge.Api.Services;
using HealthBridge.Audit;
using HealthBridge.X12;
using HealthBridge.X12.Transactions;
using HealthBridge.X12.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HealthBridge.Api.Endpoints;

public sealed record PatientDto(Guid Id, string FirstName, string LastName, DateOnly DateOfBirth, string Gender,
    string MemberId, string PayerId, string PayerName, string AddressLine1, string City, string State, string Zip);

public sealed record CreatePatient(string FirstName, string LastName, DateOnly DateOfBirth, string Gender,
    string MemberId, string PayerId, string PayerName, string AddressLine1, string City, string State, string Zip);

public sealed record CreateClaimLine(string ProcedureCode, decimal Charge, int Units, DateOnly ServiceDate,
    int[] DiagnosisPointers, string[]? Modifiers);

public sealed record CreateClaim(Guid PatientId, string[] DiagnosisCodes, CreateClaimLine[] Lines, string PlaceOfService = "11");

public sealed record ClaimDto(Guid Id, Guid PatientId, string PatientControlNumber, string Status, decimal TotalCharge,
    string[] DiagnosisCodes, int? BatchId, string? StatusDetail, DateTime CreatedUtc, DateTime? SubmittedUtc, IEnumerable<CreateClaimLine> Lines);

public sealed record X12ValidationResponse(bool IsValid, IEnumerable<X12Issue> Issues, string Ack999);

public static class Endpoints
{
    public static void MapHealthBridge(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // ---------------- Patients ----------------
        var patients = api.MapGroup("/patients").WithTags("Patients");

        patients.MapGet("/", async (AppDb db, string? search) =>
        {
            var q = db.Patients.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(search))
                q = q.Where(p => p.LastName.Contains(search) || p.FirstName.Contains(search) || p.MemberId == search);
            return (await q.OrderBy(p => p.LastName).Take(100).ToListAsync()).Select(ToDto);
        }).Audited("PatientList", AuditAction.Read);

        patients.MapGet("/{id:guid}", async (Guid id, AppDb db) =>
            await db.Patients.FindAsync(id) is { } p ? Results.Ok(ToDto(p)) : Results.NotFound())
            .Audited("Patient", AuditAction.Read, patientRouteValue: "id");

        patients.MapPost("/", async (CreatePatient req, AppDb db, HttpContext ctx) =>
        {
            var errors = ValidatePatient(req);
            if (errors.Count > 0) return Results.ValidationProblem(errors);
            if (await db.Patients.AnyAsync(p => p.PayerId == req.PayerId && p.MemberId == req.MemberId))
                return Results.Conflict(new { error = "A patient with this payer and member id already exists." });

            var p = new Patient
            {
                FirstName = req.FirstName.Trim(), LastName = req.LastName.Trim(), DateOfBirth = req.DateOfBirth,
                Gender = req.Gender.ToUpperInvariant(), MemberId = req.MemberId.Trim(), PayerId = req.PayerId.Trim(),
                PayerName = req.PayerName.Trim(), AddressLine1 = req.AddressLine1, City = req.City, State = req.State.ToUpperInvariant(), Zip = req.Zip,
            };
            db.Patients.Add(p);
            await db.SaveChangesAsync();
            ctx.Items["audit:resourceId"] = ctx.Items["audit:patientId"] = p.Id;
            return Results.Created($"/api/patients/{p.Id}", ToDto(p));
        }).RequireAuthorization(p => p.RequireRole(Roles.Admin, Roles.FrontDesk))
          .Audited("Patient", AuditAction.Create);

        // ---------------- Eligibility (270 / 271) ----------------
        patients.MapPost("/{id:guid}/eligibility", async (Guid id, AppDb db, IEligibilityGateway gateway,
            IOptions<EdiOptions> edi, CancellationToken ct) =>
        {
            var p = await db.Patients.FindAsync([id], ct);
            if (p is null) return Results.NotFound();

            var trace = DateTime.UtcNow.ToString("yyMMddHHmmssfff", CultureInfo.InvariantCulture);
            var request = Eligibility270.Build(new EligibilityInquiry
            {
                Payer = new Party(p.PayerName, p.PayerId),
                Provider = new Party(edi.Value.BillingProviderName, edi.Value.BillingProviderNpi),
                Subscriber = new Person(p.FirstName, p.LastName, p.DateOfBirth, p.Gender, p.MemberId),
                TraceNumber = trace,
            }, new X12EnvelopeOptions { SenderId = edi.Value.SenderId, ReceiverId = edi.Value.ReceiverId, Production = edi.Value.Production });

            var response = await gateway.SendAsync(request, ct);
            var result = Eligibility271.Parse(X12Parser.Parse(response));
            if (result.TraceNumber != trace)
                return Results.Problem("271 trace number does not match the 270 request.", statusCode: 502);

            db.EligibilityChecks.Add(new EligibilityCheck
            {
                PatientId = id, TraceNumber = trace, IsActive = result.IsActive, Request270 = request, Response271 = response,
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(result);
        }).WithTags("Eligibility")
          .WithSummary("Run a real-time 270/271 eligibility check")
          .Audited("Eligibility", AuditAction.Read, patientRouteValue: "id");

        // ---------------- Claims (837P) ----------------
        var claims = api.MapGroup("/claims").WithTags("Claims")
            .RequireAuthorization(p => p.RequireRole(Roles.Admin, Roles.Biller));

        claims.MapGet("/", async (AppDb db, ClaimStatus? status) =>
        {
            var q = db.Claims.AsNoTracking().Include(c => c.Lines).AsQueryable();
            if (status is not null) q = q.Where(c => c.Status == status);
            return (await q.OrderByDescending(c => c.CreatedUtc).Take(200).ToListAsync()).Select(ToDto);
        }).Audited("ClaimList", AuditAction.Read);

        claims.MapGet("/{id:guid}", async (Guid id, AppDb db, HttpContext ctx) =>
        {
            var c = await db.Claims.AsNoTracking().Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == id);
            if (c is null) return Results.NotFound();
            ctx.Items["audit:patientId"] = c.PatientId;
            return Results.Ok(ToDto(c));
        }).Audited("Claim", AuditAction.Read);

        claims.MapPost("/", async (CreateClaim req, AppDb db, HttpContext ctx) =>
        {
            var patient = await db.Patients.FindAsync(req.PatientId);
            if (patient is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["patientId"] = ["Patient not found."] });

            var claim = new Claim
            {
                PatientId = patient.Id,
                PatientControlNumber = "HB" + DateTime.UtcNow.ToString("yyMMddHHmmssff", CultureInfo.InvariantCulture),
                DiagnosisCodes = string.Join(',', req.DiagnosisCodes.Select(d => d.Trim().ToUpperInvariant())),
                PlaceOfService = req.PlaceOfService,
                Status = ClaimStatus.Draft,
                Lines = req.Lines.Select(l => new ClaimLine
                {
                    ProcedureCode = l.ProcedureCode.Trim(), Charge = l.Charge, Units = l.Units, ServiceDate = l.ServiceDate,
                    DiagnosisPointers = string.Join(',', l.DiagnosisPointers),
                    Modifiers = l.Modifiers is { Length: > 0 } m ? string.Join(',', m) : null,
                }).ToList(),
                Patient = patient,
            };

            // Reuse the X12 model's business rules so bad claims are stopped before they reach a payer.
            var errors = ClaimMapper.ToX12(claim, new EdiOptions()).Validate();
            if (errors.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["claim"] = errors.ToArray() });

            db.Claims.Add(claim);
            await db.SaveChangesAsync();
            ctx.Items["audit:resourceId"] = claim.Id;
            ctx.Items["audit:patientId"] = patient.Id;
            return Results.Created($"/api/claims/{claim.Id}", ToDto(claim));
        }).Audited("Claim", AuditAction.Create);

        claims.MapPost("/{id:guid}/submit", async (Guid id, AppDb db, HttpContext ctx) =>
        {
            var c = await db.Claims.FindAsync(id);
            if (c is null) return Results.NotFound();
            if (c.Status is not (ClaimStatus.Draft or ClaimStatus.Rejected))
                return Results.Conflict(new { error = $"Claim is already {c.Status}." });
            c.Status = ClaimStatus.Queued;
            c.StatusDetail = null;
            await db.SaveChangesAsync();
            ctx.Items["audit:patientId"] = c.PatientId;
            return Results.Accepted($"/api/claims/{id}", new { c.Id, Status = c.Status.ToString() });
        }).WithSummary("Queue a claim; the background worker batches it into an 837P file")
          .Audited("Claim", AuditAction.Submit);

        claims.MapGet("/{id:guid}/x12", async (Guid id, AppDb db, IOptions<EdiOptions> edi, HttpContext ctx) =>
        {
            var c = await db.Claims.Include(x => x.Patient).Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == id);
            if (c is null) return Results.NotFound();
            ctx.Items["audit:patientId"] = c.PatientId;
            var x12 = Claim837P.Build([ClaimMapper.ToX12(c, edi.Value)],
                new X12EnvelopeOptions { SenderId = edi.Value.SenderId, ReceiverId = edi.Value.ReceiverId }, "PREVIEW");
            return Results.Text(x12, "text/plain", Encoding.UTF8);
        }).WithSummary("Preview the 837P that would be sent for this claim")
          .Audited("Claim", AuditAction.Export);

        api.MapGet("/batches", async (AppDb db) =>
            await db.Batches.AsNoTracking().OrderByDescending(b => b.Id).Take(100).ToListAsync())
            .WithTags("Claims").RequireAuthorization(p => p.RequireRole(Roles.Admin, Roles.Biller));

        // ---------------- X12 utilities ----------------
        var x12Group = api.MapGroup("/x12").WithTags("X12 tools");

        x12Group.MapPost("/validate", async (HttpRequest request) =>
        {
            using var reader = new StreamReader(request.Body);
            var text = await reader.ReadToEndAsync();
            try
            {
                var doc = X12Parser.Parse(text);
                var result = X12Validator.Validate(doc);
                var ack = Ack999.Build(doc, result, new X12EnvelopeOptions
                {
                    SenderId = doc.Interchanges[0].ReceiverId, ReceiverId = doc.Interchanges[0].SenderId,
                });
                return Results.Ok(new X12ValidationResponse(result.IsValid, result.Issues, ack));
            }
            catch (X12ParseException ex)
            {
                return Results.BadRequest(new { error = ex.Message, segment = ex.SegmentPosition });
            }
        }).Accepts<string>("text/plain")
          .WithSummary("Validate raw X12 (text/plain body) and get the 999 you would send back");

        // ---------------- Audit ----------------
        var audit = api.MapGroup("/audit").WithTags("Audit").RequireAuthorization(p => p.RequireRole(Roles.Admin));

        audit.MapGet("/", async (AppDb db, Guid? patientId, string? userId, DateTime? fromUtc, int take = 100) =>
        {
            var q = db.AuditEntries.AsNoTracking();
            if (patientId is not null) q = q.Where(a => a.PatientId == patientId.ToString());
            if (!string.IsNullOrWhiteSpace(userId)) q = q.Where(a => a.UserId == userId);
            if (fromUtc is not null) q = q.Where(a => a.TimestampUtc >= fromUtc);
            return await q.OrderByDescending(a => a.Id).Take(Math.Clamp(take, 1, 1000)).ToListAsync();
        }).WithSummary("Who accessed what (filter by patient for an access report)")
          .Audited("AuditLog", AuditAction.Read);

        audit.MapGet("/verify", async (AppDb db) =>
        {
            var entries = await db.AuditEntries.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            var broken = AuditChain.FindFirstBroken(entries);
            return Results.Ok(new { entries = entries.Count, intact = broken is null, firstBrokenId = broken });
        }).WithSummary("Recompute the hash chain to prove the log was not altered");
    }

    private static PatientDto ToDto(Patient p) => new(p.Id, p.FirstName, p.LastName, p.DateOfBirth, p.Gender,
        p.MemberId, p.PayerId, p.PayerName, p.AddressLine1, p.City, p.State, p.Zip);

    private static ClaimDto ToDto(Claim c) => new(c.Id, c.PatientId, c.PatientControlNumber, c.Status.ToString(),
        c.Lines.Sum(l => l.Charge), c.DiagnosisCodes.Split(','), c.BatchId, c.StatusDetail, c.CreatedUtc, c.SubmittedUtc,
        c.Lines.OrderBy(l => l.Id).Select(l => new CreateClaimLine(l.ProcedureCode, l.Charge, l.Units, l.ServiceDate,
            l.DiagnosisPointers.Split(',').Select(int.Parse).ToArray(), l.Modifiers?.Split(','))));

    private static Dictionary<string, string[]> ValidatePatient(CreatePatient r)
    {
        var e = new Dictionary<string, string[]>();
        void Req(string name, string? v, int max) { if (string.IsNullOrWhiteSpace(v) || v.Length > max) e[name] = [$"Required, max {max} characters."]; }
        Req("firstName", r.FirstName, 35); Req("lastName", r.LastName, 60); Req("memberId", r.MemberId, 80);
        Req("payerId", r.PayerId, 80); Req("payerName", r.PayerName, 60); Req("addressLine1", r.AddressLine1, 55);
        Req("city", r.City, 30);
        if (r.Gender is not ("M" or "F" or "U" or "m" or "f" or "u")) e["gender"] = ["Use M, F or U."];
        if (r.State is not { Length: 2 }) e["state"] = ["Use the 2-letter state code."];
        if (r.Zip is not { Length: 5 or 9 } || !r.Zip.All(char.IsAsciiDigit)) e["zip"] = ["Use a 5 or 9 digit ZIP."];
        if (r.DateOfBirth > DateOnly.FromDateTime(DateTime.UtcNow)) e["dateOfBirth"] = ["Cannot be in the future."];
        return e;
    }
}
