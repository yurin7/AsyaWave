using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AsyaWave.Core.Mihomo;

public sealed class CoreServiceClient
{
    private readonly string _pipeName;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public CoreServiceClient(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? CoreServiceProtocol.PipeName : pipeName;
    }

    public async Task<CoreServiceResponse?> SendAsync(
        CoreServiceRequest req,
        int timeoutMs = 2500,
        CancellationToken ct = default)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(timeoutMs);

            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            var payload = JsonSerializer.Serialize(req, JsonOpts);
            var utf8 = new UTF8Encoding(false);
            using var writer = new StreamWriter(pipe, utf8, 1024, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

            await writer.WriteLineAsync(payload.AsMemory(), connectCts.Token).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(connectCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(line)) return null;

            return JsonSerializer.Deserialize<CoreServiceResponse>(line, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public Task<CoreServiceResponse?> PingAsync(CancellationToken ct = default) =>
        SendAsync(new CoreServiceRequest { Action = "ping" }, 1200, ct);

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        var resp = await PingAsync(ct).ConfigureAwait(false);
        return resp is { Ok: true };
    }

    public Task<CoreServiceResponse?> StartCoreAsync(
        string runtimeDir,
        int ownerPid,
        CancellationToken ct = default,
        string? ownerUserSid = null,
        int? mixedPort = null,
        string? apiHost = null,
        int? apiPort = null,
        string? apiSecret = null) =>
        SendAsync(new CoreServiceRequest
        {
            Action = "start",
            RuntimeDir = runtimeDir,
            ConfigFile = "runtime.yaml",
            OwnerPid = ownerPid,
            OwnerUserSid = ownerUserSid,
            MixedPort = mixedPort,
            ApiHost = apiHost,
            ApiPort = apiPort,
            ApiSecret = apiSecret
        }, 6000, ct);

    public Task<CoreServiceResponse?> StopCoreAsync(CancellationToken ct = default) =>
        SendAsync(new CoreServiceRequest { Action = "stop" }, 4000, ct);

    public Task<CoreServiceResponse?> FetchLogsAsync(long sinceSeq, CancellationToken ct = default) =>
        SendAsync(new CoreServiceRequest { Action = "logs", SinceSeq = sinceSeq }, 2000, ct);

    public Task<CoreServiceResponse?> ApplyUwpExemptionsAsync(IReadOnlyList<string> sids, CancellationToken ct = default) =>
        SendAsync(new CoreServiceRequest { Action = "uwp_exempt", Sids = [.. sids] }, 5000, ct);
}
