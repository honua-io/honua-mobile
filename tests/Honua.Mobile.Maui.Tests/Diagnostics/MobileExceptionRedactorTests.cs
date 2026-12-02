using Honua.Mobile.Maui.Diagnostics;

namespace Honua.Mobile.Maui.Tests.Diagnostics;

public sealed class MobileExceptionRedactorTests
{
    [Fact]
    public void RedactText_RemovesTokensCredentialsAndPreciseCoordinates()
    {
        var text = "GET https://alice:secret@example.test/sync?api_key=key-123&access-key=access-query&layer=sites Authorization: Bearer raw-token x-api-key=header-secret access_key=access-secret password=hunter2 lat=21.30691 lon=-157.85830";

        var redacted = MobileExceptionRedactor.RedactText(text, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        Assert.DoesNotContain("alice:secret", redacted);
        Assert.DoesNotContain("key-123", redacted);
        Assert.DoesNotContain("access-query", redacted);
        Assert.DoesNotContain("header-secret", redacted);
        Assert.DoesNotContain("access-secret", redacted);
        Assert.DoesNotContain("raw-token", redacted);
        Assert.DoesNotContain("hunter2", redacted);
        Assert.DoesNotContain("21.30691", redacted);
        Assert.DoesNotContain("-157.85830", redacted);
        Assert.Contains("layer=sites", redacted);
        Assert.Contains(MobileExceptionRedactor.RedactedValue, redacted);
    }

    [Theory]
    [InlineData("captured at lat=21.3, lon=-157.8")]
    [InlineData("captured at lat=21.306, lon=-157.858")]
    [InlineData("captured at lat=21.30691, lon=-157.85830")]
    public void RedactText_RedactsCoordinatesRegardlessOfDecimalPrecision(string text)
    {
        var redacted = MobileExceptionRedactor.RedactText(text, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        // The fractional, precision-carrying digits must not survive in cleartext.
        Assert.DoesNotContain(".3", redacted);
        Assert.DoesNotContain(".8", redacted);
        Assert.DoesNotContain("306", redacted);
        Assert.DoesNotContain("858", redacted);
        Assert.DoesNotContain("30691", redacted);
        Assert.DoesNotContain("85830", redacted);
        Assert.Contains(MobileExceptionRedactor.RedactedValue, redacted);
    }

    [Fact]
    public void RedactText_KeepsPreciseCoordinatesWhenPreciseLocationEnabled()
    {
        var options = new MobileExceptionReportingOptions { IncludePreciseLocation = true };

        var redacted = MobileExceptionRedactor.RedactText("captured at lat=21.306, lon=-157.858", options);

        Assert.Contains("21.306", redacted);
        Assert.Contains("-157.858", redacted);
    }

    [Fact]
    public void RedactProperties_DropsSensitiveLocationFormAndAttachmentValuesByDefault()
    {
        var properties = new Dictionary<string, object?>
        {
            ["apiKey"] = "test-api-key",
            ["x-api-key"] = "header-secret",
            ["access-key"] = "access-secret",
            ["latitude"] = 21.3069,
            ["formPayload"] = "{\"owner\":\"Kai\"}",
            ["attachmentBytes"] = "raw-bytes",
            ["safeUrl"] = "https://bob:password@example.test/path?token=secret&layer=hydrants",
        };

        var redacted = MobileExceptionRedactor.RedactProperties(properties, new MobileExceptionReportingOptions());

        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["apiKey"]);
        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["x-api-key"]);
        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["access-key"]);
        Assert.Equal(MobileExceptionRedactor.PreciseLocationRedactedValue, redacted["latitude"]);
        Assert.Equal(MobileExceptionRedactor.FormPayloadRedactedValue, redacted["formPayload"]);
        Assert.Equal(MobileExceptionRedactor.AttachmentContentRedactedValue, redacted["attachmentBytes"]);
        Assert.DoesNotContain("bob:password", redacted["safeUrl"]);
        Assert.DoesNotContain("secret", redacted["safeUrl"]);
        Assert.Contains("layer=hydrants", redacted["safeUrl"]);
    }

    [Fact]
    public void RedactProperties_AllowsPreciseLocationAndFormPayloadOnlyWhenExplicitlyEnabled()
    {
        var options = new MobileExceptionReportingOptions
        {
            IncludePreciseLocation = true,
            IncludeFormPayloads = true,
        };
        var properties = new Dictionary<string, object?>
        {
            ["latitude"] = 21.3069,
            ["formPayload"] = "{\"owner\":\"Kai\"}",
            ["apiKey"] = "still-redacted",
        };

        var redacted = MobileExceptionRedactor.RedactProperties(properties, options);

        Assert.Equal("21.3069", redacted["latitude"]);
        Assert.Contains("Kai", redacted["formPayload"]);
        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["apiKey"]);
    }

    [Fact]
    public void RedactText_RemovesJsonQuotedSecretsBareJwtsAndCookieHeaders()
    {
        var jwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJ1c2VyLTQyIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
        var text = $$"""
            {"access_token":"json-access-secret","refresh_token": "json-refresh-secret","api_key":"json-api-secret","password":"json-pw-secret","Authorization":"Bearer json-bearer-secret","safe":"ok"}
            Cookie: honua_session=cookie-secret-value; csrf=csrf-token-value
            Set-Cookie: sid=set-cookie-secret; Path=/; HttpOnly
            raw token: {{jwt}}
            """;

        var redacted = MobileExceptionRedactor.RedactText(text, new MobileExceptionReportingOptions());

        Assert.NotNull(redacted);
        Assert.DoesNotContain("json-access-secret", redacted);
        Assert.DoesNotContain("json-refresh-secret", redacted);
        Assert.DoesNotContain("json-api-secret", redacted);
        Assert.DoesNotContain("json-pw-secret", redacted);
        Assert.DoesNotContain("json-bearer-secret", redacted);
        Assert.DoesNotContain("cookie-secret-value", redacted);
        Assert.DoesNotContain("csrf-token-value", redacted);
        Assert.DoesNotContain("set-cookie-secret", redacted);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", redacted);
        Assert.DoesNotContain("SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c", redacted);
        Assert.Contains("\"safe\":\"ok\"", redacted);
    }

    [Fact]
    public void RedactProperties_RedactsCookieKeys()
    {
        var properties = new Dictionary<string, object?>
        {
            ["Cookie"] = "session=secret-cookie",
            ["Set-Cookie"] = "sid=secret-set-cookie; HttpOnly",
        };

        var redacted = MobileExceptionRedactor.RedactProperties(properties, new MobileExceptionReportingOptions());

        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["Cookie"]);
        Assert.Equal(MobileExceptionRedactor.RedactedValue, redacted["Set-Cookie"]);
    }
}
