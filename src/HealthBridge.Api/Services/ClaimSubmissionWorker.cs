using System.Globalization;
using HealthBridge.Api.Data;
using HealthBridge.X12;
using HealthBridge.X12.Transactions;
using HealthBridge.X12.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HealthBridge.Api.Services;

/// <summary>
/// Batches queued claims into an 837P file, sends it, then reads 999 acknowledgments and updates
/// claim status. Runs on a timer, so the API never waits on the clearinghouse.
/// </summary>
public sealed class ClaimSubmissionWorker(
    IServiceScopeFactory scopes, IOptions<EdiOptions> edi, ILogger<ClaimSubmissionWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(edi.Value.SubmissionIntervalSeconds));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var sp = scope.ServiceProvider;
                await SubmitQueuedAsync(sp.GetRequiredService<AppDb>(), sp.GetRequiredService<IFileTransport>(), stoppingToken);
                await ProcessAcknowledgmentsAsync(sp.GetRequiredService<AppDb>(), sp.GetRequiredService<IFileTransport>(), stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Claim submission cycle failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task SubmitQueuedAsync(AppDb db, IFileTransport transport, CancellationToken ct)
    {
        var queued = await db.Claims.Include(c => c.Patient).Include(c => c.Lines)
            .Where(c => c.Status == ClaimStatus.Queued).Take(500).ToListAsync(ct);
        if (queued.Count == 0) return;

        var batch = new ClaimBatch { FileName = "pending", ClaimCount = queued.Count, Status = BatchStatus.Sent };
        db.Batches.Add(batch);
        await db.SaveChangesAsync(ct); // assigns the batch id used as the control number

        batch.FileName = $"837P_{batch.Id:D9}_{DateTime.UtcNow:yyyyMMddHHmmss}.x12";
        var content = Claim837P.Build(queued.Select(c => ClaimMapper.ToX12(c, edi.Value)).ToList(),
            Envelope(batch.Id), batch.Id.ToString(CultureInfo.InvariantCulture));
        await transport.UploadAsync(batch.FileName, content, ct);

        foreach (var c in queued)
        {
            c.Status = ClaimStatus.Submitted;
            c.BatchId = batch.Id;
            c.SubmittedUtc = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        log.LogInformation("Submitted batch {BatchId} with {Count} claim(s) as {File}", batch.Id, queued.Count, batch.FileName);
    }

    public async Task ProcessAcknowledgmentsAsync(AppDb db, IFileTransport transport, CancellationToken ct)
    {
        foreach (var file in await transport.ListInboundAsync(ct))
        {
            var doc = X12Parser.Parse(await transport.DownloadAsync(file, ct));
            foreach (var group in Ack999.Parse(doc))
            {
                if (!int.TryParse(group.GroupControlNumber, out var batchId)) continue;
                var batch = await db.Batches.FindAsync([batchId], ct);
                if (batch is null) continue;

                var rejected = group.Status == AckStatus.Rejected;
                batch.Status = rejected ? BatchStatus.Rejected : BatchStatus.Acknowledged;
                batch.AcknowledgedUtc = DateTime.UtcNow;

                var detail = string.Join("; ", group.Transactions.SelectMany(t => t.Errors)
                    .Select(e => $"{e.SegmentId} at position {e.Position} (IK3 {e.Code}{(e.ElementCode is null ? "" : $", IK4 {e.ElementCode}")})"));
                await db.Claims.Where(c => c.BatchId == batchId).ExecuteUpdateAsync(s => s
                    .SetProperty(c => c.Status, rejected ? ClaimStatus.Rejected : ClaimStatus.Accepted)
                    .SetProperty(c => c.StatusDetail, rejected ? $"999 rejected: {detail}" : "999 accepted"), ct);
            }
            await db.SaveChangesAsync(ct);
            await transport.ArchiveInboundAsync(file, ct);
        }
    }

    private X12EnvelopeOptions Envelope(int control) => new()
    {
        SenderId = edi.Value.SenderId,
        ReceiverId = edi.Value.ReceiverId,
        InterchangeControlNumber = control,
        GroupControlNumber = control,
        Production = edi.Value.Production,
        RequestAcknowledgment = true,
    };
}

/// <summary>Local-mode stand-in for a clearinghouse: validates each outbound 837 and answers with a 999.</summary>
public sealed class ClearinghouseSimulator(LocalFolderTransport folders, ILogger<ClearinghouseSimulator> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var processed = Path.Combine(folders.Outbound, "delivered");
        Directory.CreateDirectory(processed);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var path in Directory.GetFiles(folders.Outbound, "*.x12"))
            {
                try
                {
                    var doc = X12Parser.Parse(await File.ReadAllTextAsync(path, stoppingToken));
                    var ack = Ack999.Build(doc, X12Validator.Validate(doc),
                        new X12EnvelopeOptions { SenderId = doc.Interchanges[0].ReceiverId, ReceiverId = doc.Interchanges[0].SenderId });
                    await File.WriteAllTextAsync(Path.Combine(folders.Inbound, Path.GetFileNameWithoutExtension(path) + ".999"), ack, stoppingToken);
                    File.Move(path, Path.Combine(processed, Path.GetFileName(path)), overwrite: true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning(ex, "Simulator could not process {File}", path);
                }
            }
        }
    }
}

public static class ClaimMapper
{
    public static ProfessionalClaim ToX12(Claim c, EdiOptions o)
    {
        var p = c.Patient ?? throw new InvalidOperationException("Claim patient not loaded.");
        return new ProfessionalClaim
        {
            PatientControlNumber = c.PatientControlNumber,
            Submitter = new Party(o.SubmitterName, o.SenderId),
            SubmitterContactName = o.SubmitterContact,
            SubmitterPhone = o.SubmitterPhone,
            Receiver = new Party("DEMO CLEARINGHOUSE", o.ReceiverId),
            BillingProvider = new BillingProvider(o.BillingProviderName, o.BillingProviderNpi, o.BillingProviderTaxId,
                new Address(o.BillingAddress, o.BillingCity, o.BillingState, o.BillingZip)),
            Subscriber = new Person(p.FirstName, p.LastName, p.DateOfBirth, p.Gender, p.MemberId),
            SubscriberAddress = new Address(p.AddressLine1, p.City, p.State, p.Zip),
            Payer = new Party(p.PayerName, p.PayerId),
            PlaceOfService = c.PlaceOfService,
            DiagnosisCodes = c.DiagnosisCodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Lines = c.Lines.OrderBy(l => l.Id).Select(l => new ServiceLine(
                l.ProcedureCode, l.Charge, l.Units, l.ServiceDate,
                l.DiagnosisPointers.Split(',').Select(int.Parse).ToList(),
                l.Modifiers?.Split(',', StringSplitOptions.RemoveEmptyEntries))).ToList(),
        };
    }
}
