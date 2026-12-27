// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Grpc;

namespace Honua.Mobile.Sdk;

/// <summary>
/// Gives every failed request the same exceptions on every transport: <see cref="HonuaTransportException"/> when no
/// answer arrived, and another <see cref="HonuaException"/> with the server's reason when it did.
/// </summary>
internal static class ServerFailure
{
    internal const int MaxErrorBodyChars = 64 * 1024;
    private const string ErrorBodyTruncatedSuffix = " [truncated]";

    /// <summary>Runs a request that reads or writes nothing but the network.</summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> send, CancellationToken ct)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (Exception ex) when (TryDescribe(ex, ct, out var failure))
        {
            throw failure;
        }
    }

    /// <summary>Finds the exception to throw in place of one that belongs to a single transport.</summary>
    /// <param name="exception">Exception of the request.</param>
    /// <param name="ct">Token of the caller. A cancellation that it did not ask for is a timeout.</param>
    /// <param name="failure">Exception to throw.</param>
    /// <returns><see langword="false"/> when the exception is already the right one.</returns>
    public static bool TryDescribe(Exception exception, CancellationToken ct, [NotNullWhen(true)] out Exception? failure)
    {
        failure = exception switch
        {
            HonuaGrpcException { StatusCode: StatusCode.Cancelled } when ct.IsCancellationRequested =>
                new OperationCanceledException(exception.Message, exception, ct),
            HonuaGrpcException { StatusCode: StatusCode.DeadlineExceeded or StatusCode.Cancelled } or TimeoutException =>
                CreateTimeout(exception),
            OperationCanceledException when !ct.IsCancellationRequested => CreateTimeout(exception),
            HonuaGrpcException { InnerException: RpcException { Status.DebugException: HttpRequestException or IOException or SocketException } rpc } =>
                CreateNoAnswer(rpc.Status.DebugException),
            HonuaGrpcException { StatusCode: StatusCode.Internal or StatusCode.Unknown, FailureKind: HonuaFailureKind.Unknown } grpc =>
                CreateServerError(grpc),
            HttpRequestException { StatusCode: { } status } => new HonuaRequestException(
                exception.Message,
                HonuaFailureReceiptFactory.FromHttpStatus((int)status),
                exception),
            HttpRequestException or IOException => CreateNoAnswer(exception),
            JsonException => new HonuaRequestException(
                "The server sent an answer that is not valid JSON.",
                HonuaFailureReceiptFactory.FromHttpStatus((int)HttpStatusCode.BadGateway),
                exception),
            _ => null,
        };
        return failure is not null;
    }

    /// <summary>Throws the server's reason when the answer is a failure.</summary>
    public static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await RunAsync(() => ReadBoundedBodyAsync(response.Content, ct), ct).ConfigureAwait(false);
        var reason = HonuaProblemDetailsParser.ResolveMessage(body, ReadErrorMessage(body) ?? response.ReasonPhrase ?? "no reason given", out _);
        throw new HonuaRequestException(
            $"The server answered {(int)response.StatusCode}: {reason}",
            HonuaFailureReceiptFactory.FromHttpResponse(response, body))
        {
            ResponseBody = body,
        };
    }

    private static HonuaTransportException CreateTimeout(Exception exception)
        => new("The server did not answer in time.", exception);

    private static HonuaTransportException CreateNoAnswer(Exception exception)
        => new($"The request got no answer from the server: {exception.Message}", exception);

    /// <summary>
    /// The shared gRPC client leaves an internal server error unclassified, while the REST clients report the same
    /// failure as unavailable and retryable.
    /// </summary>
    private static HonuaRequestException CreateServerError(HonuaGrpcException exception)
    {
        var receipt = exception.FailureReceipt!;
        var isRetryDeclared = receipt.ProtocolMetadata.Trailing.Keys.Concat(receipt.ProtocolMetadata.Initial.Keys)
            .Any(key => key.Equals("honua-retryable", StringComparison.OrdinalIgnoreCase) ||
                        key.Equals("honua-error-retryable", StringComparison.OrdinalIgnoreCase));
        var serverError = HonuaFailureReceiptFactory.FromHttpStatus((int)HttpStatusCode.InternalServerError);
        return new HonuaRequestException(
            exception.Message,
            new HonuaFailureReceipt
            {
                ProtocolCode = receipt.ProtocolCode,
                Kind = serverError.Kind,
                Code = receipt.Code is null or "unknown_failure" ? serverError.Code : receipt.Code,
                Retryable = isRetryDeclared ? receipt.Retryable : serverError.Retryable,
                RetryAfter = receipt.RetryAfter,
                CorrelationId = receipt.CorrelationId,
                FieldErrors = receipt.FieldErrors,
                ProtocolMetadata = receipt.ProtocolMetadata,
            },
            exception);
    }

    /// <summary>Reads the reason from the error object of GeoServices REST.</summary>
    private static string? ReadErrorMessage(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("error", out var error) &&
                error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String
                    ? message.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static async Task<string> ReadBoundedBodyAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, ResolveEncoding(content), detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);

        var buffer = ArrayPool<char>.Shared.Rent(MaxErrorBodyChars + 1);
        try
        {
            var length = await reader.ReadBlockAsync(buffer.AsMemory(0, MaxErrorBodyChars + 1), ct).ConfigureAwait(false);
            return length <= MaxErrorBodyChars
                ? new string(buffer, 0, length)
                : string.Concat(buffer.AsSpan(0, MaxErrorBodyChars), ErrorBodyTruncatedSuffix);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static Encoding ResolveEncoding(HttpContent content)
    {
        var charset = content.Headers.ContentType?.CharSet;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8;
    }
}
