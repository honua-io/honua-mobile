// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Text;
using System.Text.Json;
using Honua.Mobile.Sdk.Security;
using Microsoft.Extensions.Logging;

namespace Honua.Mobile.Maui.Diagnostics;

/// <summary>
/// Posts sanitized mobile exception reports to an explicit server ingestion endpoint.
/// </summary>
public sealed class HttpMobileExceptionReportUploader : IMobileExceptionReportUploader
{
    private readonly HttpClient _httpClient;
    private readonly MobileExceptionReportingOptions _options;
    private readonly IReadOnlyList<IMobileExceptionReportUploadRequestCustomizer> _requestCustomizers;
    private readonly ILogger<HttpMobileExceptionReportUploader>? _logger;

    /// <summary>Creates an uploader that posts to <see cref="MobileExceptionReportingOptions.UploadEndpoint"/>.</summary>
    public HttpMobileExceptionReportUploader(
        HttpMessageHandler transport,
        MobileExceptionReportingOptions options,
        ILogger<HttpMobileExceptionReportUploader>? logger = null)
        : this(transport, options, [], logger)
    {
    }

    /// <summary>
    /// Creates an uploader whose requests are completed by <paramref name="requestCustomizers"/> before they are sent.
    /// </summary>
    public HttpMobileExceptionReportUploader(
        HttpMessageHandler transport,
        MobileExceptionReportingOptions options,
        IEnumerable<IMobileExceptionReportUploadRequestCustomizer>? requestCustomizers,
        ILogger<HttpMobileExceptionReportUploader>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _httpClient = new HttpClient(new HonuaCredentialSafeRedirectHandler(transport), disposeHandler: false);
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _requestCustomizers = requestCustomizers?.ToArray() ?? [];
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<bool> UploadAsync(MobileExceptionReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);

        if (_options.Mode != MobileExceptionReportingMode.ServerUpload)
        {
            return false;
        }

        if (_options.UploadEndpoint is null)
        {
            _logger?.LogDebug("Mobile exception server upload is enabled but no upload endpoint is configured");
            return false;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _options.UploadEndpoint);
            foreach (var customizer in _requestCustomizers)
            {
                customizer.Customize(request, report);
            }

            var json = JsonSerializer.Serialize(report, HonuaMobileMauiDiagnosticsJsonContext.Default.MobileExceptionReport);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning(
                    "Mobile exception report upload failed with status {StatusCode}",
                    (int)response.StatusCode);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            _logger?.LogWarning(ex, "Failed to upload mobile exception report");
            return false;
        }
    }
}
