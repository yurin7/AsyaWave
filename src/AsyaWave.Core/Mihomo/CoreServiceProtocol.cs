using System.Text.Json.Serialization;

namespace AsyaWave.Core.Mihomo;

public static class CoreServiceProtocol
{
    public const string ServiceName = "AsyaWaveCoreService";
    public const string ServiceDisplayName = "AsyaWave TUN Core Service";
    public const string ServiceDescription = "Manages the elevated Mihomo TUN core for AsyaWave without repeated UAC prompts.";
    public const string PipeName = "AsyaWave.CoreService.v1";
    public const string ProtocolVersion = "1.2";
}

public sealed class CoreServiceRequest
{
    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("runtimeDir")]
    public string? RuntimeDir { get; set; }

    [JsonPropertyName("configFile")]
    public string? ConfigFile { get; set; }

    [JsonPropertyName("ownerPid")]
    public int? OwnerPid { get; set; }

    [JsonPropertyName("sinceSeq")]
    public long SinceSeq { get; set; }

    [JsonPropertyName("sids")]
    public List<string>? Sids { get; set; }
}

public sealed class CoreServiceLogEntry
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;
}

public sealed class CoreServiceResponse
{
    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("running")]
    public bool Running { get; set; }

    [JsonPropertyName("pid")]
    public int? Pid { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = CoreServiceProtocol.ProtocolVersion;

    [JsonPropertyName("runtimeDir")]
    public string RuntimeDir { get; set; } = string.Empty;

    [JsonPropertyName("lines")]
    public List<CoreServiceLogEntry>? Lines { get; set; }
}

public static class CoreServiceValidator
{
    public static bool TryValidateStartRequest(
        string? runtimeDir,
        string? configFile,
        out string fullRuntimeDir,
        out string fullConfigPath,
        out string error)
    {
        fullRuntimeDir = string.Empty;
        fullConfigPath = string.Empty;

        if (string.IsNullOrWhiteSpace(runtimeDir))
        {
            error = "runtimeDir 不能为空";
            return false;
        }

        if (!string.Equals(configFile?.Trim(), "runtime.yaml", StringComparison.OrdinalIgnoreCase))
        {
            error = "仅允许加载 runtime.yaml 配置文件";
            return false;
        }

        try
        {
            fullRuntimeDir = Path.GetFullPath(runtimeDir.Trim());
        }
        catch (Exception ex)
        {
            error = $"runtimeDir 路径无效: {ex.Message}";
            return false;
        }

        if (!Directory.Exists(fullRuntimeDir))
        {
            error = "runtimeDir 目录不存在";
            return false;
        }

        fullConfigPath = Path.GetFullPath(Path.Combine(fullRuntimeDir, "runtime.yaml"));
        var dirWithSep = fullRuntimeDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullRuntimeDir
            : fullRuntimeDir + Path.DirectorySeparatorChar;

        if (!fullConfigPath.StartsWith(dirWithSep, StringComparison.OrdinalIgnoreCase))
        {
            error = "配置文件路径越界";
            return false;
        }

        if (!File.Exists(fullConfigPath))
        {
            error = "runtime.yaml 不存在";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
