using Microsoft.Extensions.Options;
using Renci.SshNet;

namespace HealthBridge.Api.Services;

public sealed class TransportOptions
{
    /// <summary>"Local" (folders on disk, default) or "Sftp".</summary>
    public string Mode { get; set; } = "Local";
    public string LocalRoot { get; set; } = "edi-exchange";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    /// <summary>Supply via user-secrets or environment variables, never appsettings.</summary>
    public string Password { get; set; } = "";
    public string OutboundPath { get; set; } = "outbound";
    public string InboundPath { get; set; } = "inbound";
    /// <summary>When true (Local mode only) a simulated clearinghouse answers every 837 with a 999.</summary>
    public bool SimulateClearinghouse { get; set; } = true;
}

/// <summary>Moves EDI files to and from a trading partner.</summary>
public interface IFileTransport
{
    Task UploadAsync(string fileName, string content, CancellationToken ct);
    Task<IReadOnlyList<string>> ListInboundAsync(CancellationToken ct);
    Task<string> DownloadAsync(string fileName, CancellationToken ct);
    Task ArchiveInboundAsync(string fileName, CancellationToken ct);
}

public sealed class LocalFolderTransport : IFileTransport
{
    private readonly TransportOptions _o;

    public LocalFolderTransport(IOptions<TransportOptions> options)
    {
        _o = options.Value;
        foreach (var dir in new[] { Outbound, Inbound, Path.Combine(Inbound, "archive") }) Directory.CreateDirectory(dir);
    }

    public string Outbound => Path.Combine(_o.LocalRoot, _o.OutboundPath);
    public string Inbound => Path.Combine(_o.LocalRoot, _o.InboundPath);

    public Task UploadAsync(string fileName, string content, CancellationToken ct) =>
        File.WriteAllTextAsync(Path.Combine(Outbound, fileName), content, ct);

    public Task<IReadOnlyList<string>> ListInboundAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>(Directory.GetFiles(Inbound).Select(Path.GetFileName).OfType<string>().Order().ToList());

    public Task<string> DownloadAsync(string fileName, CancellationToken ct) =>
        File.ReadAllTextAsync(Path.Combine(Inbound, fileName), ct);

    public Task ArchiveInboundAsync(string fileName, CancellationToken ct)
    {
        File.Move(Path.Combine(Inbound, fileName), Path.Combine(Inbound, "archive", fileName), overwrite: true);
        return Task.CompletedTask;
    }
}

public sealed class SftpTransport(IOptions<TransportOptions> options) : IFileTransport
{
    private readonly TransportOptions _o = options.Value;

    private async Task<T> WithClient<T>(Func<SftpClient, Task<T>> action, CancellationToken ct)
    {
        using var client = new SftpClient(_o.Host, _o.Port, _o.Username, _o.Password);
        await client.ConnectAsync(ct);
        try { return await action(client); }
        finally { client.Disconnect(); }
    }

    public Task UploadAsync(string fileName, string content, CancellationToken ct) => WithClient(async c =>
    {
        // Upload under a temporary name, then rename, so the partner never picks up a half-written file.
        var final = $"{_o.OutboundPath}/{fileName}";
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        await Task.Run(() => c.UploadFile(ms, final + ".part"), ct);
        c.RenameFile(final + ".part", final);
        return true;
    }, ct);

    public Task<IReadOnlyList<string>> ListInboundAsync(CancellationToken ct) => WithClient(async c =>
    {
        var files = new List<string>();
        await foreach (var f in c.ListDirectoryAsync(_o.InboundPath, ct))
            if (f.IsRegularFile) files.Add(f.Name);
        return (IReadOnlyList<string>)files.Order().ToList();
    }, ct);

    public Task<string> DownloadAsync(string fileName, CancellationToken ct) => WithClient(async c =>
    {
        using var ms = new MemoryStream();
        await Task.Run(() => c.DownloadFile($"{_o.InboundPath}/{fileName}", ms), ct);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }, ct);

    public Task ArchiveInboundAsync(string fileName, CancellationToken ct) => WithClient(c =>
    {
        c.RenameFile($"{_o.InboundPath}/{fileName}", $"{_o.InboundPath}/archive/{fileName}");
        return Task.FromResult(true);
    }, ct);
}
