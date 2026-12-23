using System.Globalization;
using System.Text.Json;
using Microsoft.Maui.Storage;

namespace Honua.Mobile.PlatformSmoke;

internal sealed record PlatformSmokeConfiguration(
    Uri BaseUri,
    Uri? GrpcUri,
    string ServiceId,
    int LayerId,
    string? ApiKey,
    string ResultDirectory,
    string Mode,
    string PackageId,
    string SourceId,
    string AccountScope,
    int PageSize,
    string DatabaseFileName,
    int TimeoutSeconds)
{
    public const string QueryAndDownloadMode = "query-and-download";
    public const string NativeReplicaMode = "native-replica";

    public static string DefaultResultDirectory
        => FirstWritableDirectory() ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);

    public static PlatformSmokeConfiguration Load()
    {
        var fileConfig = ReadFileConfiguration();

        var baseUrl = ReadRequired("HONUA_MOBILE_SMOKE_BASE_URL", "baseUrl", fileConfig);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri))
        {
            throw new InvalidOperationException("HONUA_MOBILE_SMOKE_BASE_URL/baseUrl must be an absolute URI.");
        }

        Uri? grpcUri = null;
        var grpcUrl = ReadOptional("HONUA_MOBILE_SMOKE_GRPC_URL", "grpcUrl", fileConfig);
        if (grpcUrl is not null)
        {
            if (!Uri.TryCreate(grpcUrl, UriKind.Absolute, out var parsedGrpcUri))
            {
                throw new InvalidOperationException("HONUA_MOBILE_SMOKE_GRPC_URL/grpcUrl must be an absolute URI.");
            }

            grpcUri = EnsureDirectoryUri(parsedGrpcUri);
        }

        var serviceId = ReadRequired("HONUA_MOBILE_SMOKE_SERVICE_ID", "serviceId", fileConfig);
        var layerIdValue = ReadRequired("HONUA_MOBILE_SMOKE_LAYER_ID", "layerId", fileConfig);
        if (!int.TryParse(layerIdValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var layerId))
        {
            throw new InvalidOperationException("HONUA_MOBILE_SMOKE_LAYER_ID/layerId must be an integer.");
        }

        var mode = ReadOptional("HONUA_MOBILE_SMOKE_MODE", "mode", fileConfig) ?? QueryAndDownloadMode;
        if (!string.Equals(mode, QueryAndDownloadMode, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(mode, NativeReplicaMode, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Unsupported platform smoke mode '{mode}'.");
        }

        var pageSize = ReadOptionalInt("HONUA_MOBILE_SMOKE_PAGE_SIZE", "pageSize", fileConfig, defaultValue: 1000);
        if (pageSize <= 0)
        {
            throw new InvalidOperationException("HONUA_MOBILE_SMOKE_PAGE_SIZE/pageSize must be a positive integer.");
        }

        var timeoutSeconds = ReadOptionalInt("HONUA_MOBILE_SMOKE_TIMEOUT_SECONDS", "timeoutSeconds", fileConfig, defaultValue: 45);
        if (timeoutSeconds <= 0)
        {
            throw new InvalidOperationException("HONUA_MOBILE_SMOKE_TIMEOUT_SECONDS/timeoutSeconds must be a positive integer.");
        }

        var databaseFileName = ReadOptional("HONUA_MOBILE_SMOKE_DATABASE_FILE", "databaseFileName", fileConfig)
            ?? "honua-native-replica-gate.gpkg";
        if (Path.IsPathRooted(databaseFileName) ||
            databaseFileName.Contains('/', StringComparison.Ordinal) ||
            databaseFileName.Contains('\\', StringComparison.Ordinal))
        {
            throw new InvalidOperationException("databaseFileName must be a plain file name without path separators.");
        }

        return new PlatformSmokeConfiguration(
            EnsureDirectoryUri(baseUri),
            grpcUri,
            serviceId,
            layerId,
            ReadOptional("HONUA_MOBILE_SMOKE_API_KEY", "apiKey", fileConfig),
            fileConfig?.Directory ?? DefaultResultDirectory,
            mode.ToLowerInvariant(),
            ReadOptional("HONUA_MOBILE_SMOKE_PACKAGE_ID", "packageId", fileConfig) ?? "android-native-replica-gate",
            ReadOptional("HONUA_MOBILE_SMOKE_SOURCE_ID", "sourceId", fileConfig) ?? "inspections",
            ReadOptional("HONUA_MOBILE_SMOKE_ACCOUNT_SCOPE", "accountScope", fileConfig) ?? "android-replica-gate",
            pageSize,
            databaseFileName,
            timeoutSeconds);
    }

    private static int ReadOptionalInt(
        string environmentName,
        string jsonName,
        FileConfiguration? fileConfiguration,
        int defaultValue)
    {
        var raw = ReadOptional(environmentName, jsonName, fileConfiguration);
        if (raw is null)
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new InvalidOperationException($"{environmentName}/{jsonName} must be an integer.");
        }

        return parsed;
    }

    private static FileConfiguration? ReadFileConfiguration()
    {
        foreach (var directory in CandidateDirectories())
        {
            var path = Path.Combine(directory, PlatformSmokeRunner.ConfigFileName);
            if (!File.Exists(path))
            {
                continue;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                values[property.Name] = property.Value.ValueKind switch
                {
                    JsonValueKind.Number => property.Value.GetRawText(),
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.True => bool.TrueString,
                    JsonValueKind.False => bool.FalseString,
                    _ => null,
                };
            }

            return new FileConfiguration(directory, values);
        }

        return null;
    }

    private static string ReadRequired(string environmentName, string jsonName, FileConfiguration? fileConfiguration)
    {
        return ReadOptional(environmentName, jsonName, fileConfiguration)
            ?? throw new InvalidOperationException(
                $"Missing required platform smoke setting {environmentName} or {jsonName} in {PlatformSmokeRunner.ConfigFileName}.");
    }

    private static string? ReadOptional(string environmentName, string jsonName, FileConfiguration? fileConfiguration)
    {
        var environmentValue = Environment.GetEnvironmentVariable(environmentName);
        if (!string.IsNullOrWhiteSpace(environmentValue))
        {
            return environmentValue.Trim();
        }

        if (fileConfiguration is not null &&
            fileConfiguration.Values.TryGetValue(jsonName, out var fileValue) &&
            !string.IsNullOrWhiteSpace(fileValue))
        {
            return fileValue.Trim();
        }

        return null;
    }

    private static Uri EnsureDirectoryUri(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && !uri.AbsolutePath.EndsWith('/'))
        {
            return new Uri(uri.AbsoluteUri + "/");
        }

        return uri;
    }

    private static IEnumerable<string> CandidateDirectories()
    {
        foreach (var directory in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            SafeAppDataDirectory(),
        })
        {
            if (!string.IsNullOrWhiteSpace(directory))
            {
                yield return directory;
            }
        }
    }

    private static string? FirstWritableDirectory()
    {
        foreach (var directory in CandidateDirectories())
        {
            try
            {
                Directory.CreateDirectory(directory);
                return directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return null;
    }

    private static string? SafeAppDataDirectory()
    {
        try
        {
            return FileSystem.AppDataDirectory;
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotImplementedException)
        {
            return null;
        }
    }

    private sealed record FileConfiguration(string Directory, IReadOnlyDictionary<string, string?> Values);
}
