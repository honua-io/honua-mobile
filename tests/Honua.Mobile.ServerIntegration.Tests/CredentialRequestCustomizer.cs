// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net.Http.Headers;
using Honua.Mobile.Maui.Diagnostics;
using Honua.Mobile.Sdk.Auth;

namespace Honua.Mobile.ServerIntegration.Tests;

internal sealed class CredentialRequestCustomizer(string? apiKey, string? bearerToken)
    : IMobileExceptionReportUploadRequestCustomizer
{
    public void Customize(HttpRequestMessage request, MobileExceptionReport report)
    {
        if (!string.IsNullOrWhiteSpace(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
        else if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add(HonuaAuthHttpMessageHandler.ApiKeyHeader, apiKey);
        }
    }
}
