// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Abstractions.Scenes;
using Honua.Sdk.GeoServices.FeatureServer;
using Honua.Sdk.Grpc;
using Honua.Sdk.OgcFeatures;
using Honua.Sdk.Scenes;

namespace Honua.Mobile.Sdk;

/// <summary>
/// Client for the Honua platform REST and gRPC APIs.
/// Provides feature query/edit operations, OGC Features API access,
/// and automatic transport negotiation between gRPC and REST.
/// </summary>
public sealed partial class HonuaMobileClient : IDisposable, IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _sdkHttp;
    private readonly HttpClient _streamingSdkHttp;
    private readonly HonuaFeatureServerClient _featureServerClient;
    private readonly HonuaFeatureServerClient _streamingFeatureServerClient;
    private readonly HonuaFeatureServerClient _streamingRootFeatureServerClient;
    private readonly HonuaOgcFeaturesClient _ogcFeaturesClient;
    private readonly HonuaOgcFeaturesClient _streamingOgcFeaturesClient;
    private readonly HonuaSceneClient _sceneClient;
    private readonly HonuaMobileClientOptions _options;
    private readonly IAuthTokenProvider? _authTokenProvider;
    private readonly Uri _baseUri;
    private readonly TimeSpan _requestTimeout;
    private readonly ProductInfoHeaderValue _userAgent;
    private readonly bool _canUseGrpcEndpoint;
    private readonly Lazy<GrpcClientHolder> _grpcClient;
    private readonly object _disposeSync = new();
    private readonly CancellationTokenSource _disposeCancellation = new();
    private int _disposed;
    private int _hasObservedBearerSession;

    /// <summary>
    /// Initializes a new <see cref="HonuaMobileClient"/> with the supplied HTTP client and options.
    /// </summary>
    /// <param name="httpClient">The <see cref="HttpClient"/> used for REST requests.</param>
    /// <param name="options">Configuration controlling endpoints, authentication, and transport preferences.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="httpClient"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public HonuaMobileClient(HttpClient httpClient, HonuaMobileClientOptions options)
        : this(httpClient, options, authTokenProvider: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="HonuaMobileClient"/> with the supplied HTTP client, options, and auth token provider.
    /// </summary>
    /// <param name="httpClient">The <see cref="HttpClient"/> used for REST requests.</param>
    /// <param name="options">Configuration controlling endpoints, authentication, and transport preferences.</param>
    /// <param name="authTokenProvider">Optional provider that resolves API-key or bearer-token credentials.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="httpClient"/> or <paramref name="options"/> is <see langword="null"/>.</exception>
    public HonuaMobileClient(HttpClient httpClient, HonuaMobileClientOptions options, IAuthTokenProvider? authTokenProvider)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _authTokenProvider = authTokenProvider ?? options.AuthTokenProvider;
        _baseUri = options.BaseUri;
        _requestTimeout = options.Timeout;
        _userAgent = options.UserAgent;

        _sdkHttp = CreateSdkHttpClient(HttpCompletionOption.ResponseContentRead);
        _streamingSdkHttp = CreateSdkHttpClient(HttpCompletionOption.ResponseHeadersRead);

        _featureServerClient = new HonuaFeatureServerClient(_sdkHttp);
        _streamingFeatureServerClient = new HonuaFeatureServerClient(_streamingSdkHttp);
        _streamingRootFeatureServerClient = new HonuaFeatureServerClient(
            _streamingSdkHttp,
            new HonuaFeatureServerClientOptions
            {
                RootAddress = new Uri(_baseUri, "/"),
            });
        _ogcFeaturesClient = new HonuaOgcFeaturesClient(_sdkHttp);
        _streamingOgcFeaturesClient = new HonuaOgcFeaturesClient(_streamingSdkHttp);

        var grpcAddress = options.GrpcEndpoint ?? options.BaseUri;
        _canUseGrpcEndpoint = grpcAddress.Scheme is "http" or "https";

        _grpcClient = new Lazy<GrpcClientHolder>(
            CreateGrpcClientHolder,
            LazyThreadSafetyMode.ExecutionAndPublication);

        _sceneClient = new HonuaSceneClient(_sdkHttp, BuildSceneClientOptions(options));
    }

    /// <summary>
    /// Scene metadata discovery client for 3D Tiles, terrain, and related render-ready endpoints.
    /// </summary>
    public IHonuaSceneClient Scenes => _sceneClient;

    /// <summary>
    /// Concrete SDK scene client exposing canonical scene catalog discovery and
    /// <see cref="HonuaSceneAssetSession"/> creation backed by this client's authenticated HTTP pipeline.
    /// </summary>
    public HonuaSceneClient SceneClient => _sceneClient;

    /// <summary>
    /// Creates a reusable <see cref="HonuaAuthHttpMessageHandler"/> configured with this client's
    /// authentication, transport-security, and optional SPKI certificate-pinning settings so
    /// standalone <c>Honua.Sdk.*</c> clients (for example routing, geocoding, or custom feature
    /// clients) and map views can compose directly with mobile auth.
    /// </summary>
    /// <param name="innerHandler">
    /// Optional inner <see cref="HttpMessageHandler"/>. When omitted, a new
    /// <see cref="HttpClientHandler"/> is created with <see cref="HonuaMobileClientOptions.CertificatePins"/>
    /// applied when configured.
    /// </param>
    /// <returns>A configured <see cref="HonuaAuthHttpMessageHandler"/>.</returns>
    public HonuaAuthHttpMessageHandler CreateAuthenticatedHttpHandler(HttpMessageHandler? innerHandler = null)
    {
        var handlerOptions = new HonuaAuthHttpMessageHandlerOptions
        {
            BaseUri = _options.BaseUri,
            AuthTokenProvider = _authTokenProvider,
            AccessTokenProvider = _options.AccessTokenProvider,
            BearerToken = _options.BearerToken,
            FallbackApiKey = _options.ApiKey,
            AllowInsecureTransportForDevelopment = _options.AllowInsecureTransportForDevelopment,
            TimeProvider = _options.TimeProvider,
            CredentialOrigins = GetHonuaOrigins(_options),
        };

        var primary = innerHandler ?? HonuaCertificatePinning.CreatePinnedHttpClientHandler(_options.CertificatePins);
        return new HonuaAuthHttpMessageHandler(handlerOptions, primary);
    }

    /// <summary>
    /// Returns the Honua origins (REST base URI and optional gRPC endpoint) that may receive mobile
    /// credentials and SPKI certificate pin enforcement.
    /// </summary>
    /// <param name="options">Client options.</param>
    /// <returns>The distinct Honua origins.</returns>
    public static IReadOnlyList<Uri> GetHonuaOrigins(HonuaMobileClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.GrpcEndpoint is null || options.GrpcEndpoint == options.BaseUri
            ? [options.BaseUri]
            : [options.BaseUri, options.GrpcEndpoint];
    }

    /// <summary>
    /// Resets the client's observed bearer-session latch after an intentional sign-out so a
    /// configured static credential may be used again when appropriate.
    /// </summary>
    public void ResetObservedSession()
        => Interlocked.Exchange(ref _hasObservedBearerSession, 0);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        // Cancel outside _disposeSync so registered callbacks cannot deadlock, then acquire
        // _disposeSync before disposing so concurrent request setup cannot observe a disposed CTS.
        _disposeCancellation.Cancel();
        lock (_disposeSync)
        {
            _disposeCancellation.Dispose();
        }

        if (_grpcClient.IsValueCreated)
        {
            _grpcClient.Value.Dispose();
        }

        _streamingSdkHttp.Dispose();
        _sdkHttp.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    private bool CanUseGrpcForQueries => _options.PreferGrpcForFeatureQueries && _canUseGrpcEndpoint;

    private bool CanUseGrpcForEdits => _options.PreferGrpcForFeatureEdits && _canUseGrpcEndpoint;

    internal static HonuaSceneClientOptions BuildSceneClientOptions(HonuaMobileClientOptions options)
        => new()
        {
            BaseAddress = options.BaseUri,
            SceneApiPath = options.SceneApiPath,
            Timeout = options.Timeout,
        };

    private static bool HasOgcSource(FeatureSource source)
        => !string.IsNullOrWhiteSpace(source.CollectionId);

    private static bool HasFeatureServerSource(FeatureSource source)
        => !string.IsNullOrWhiteSpace(source.ServiceId) && source.LayerId.HasValue;

    /// <summary>
    /// Runs one call of the app, so that it fails with the same exceptions on every transport.
    /// </summary>
    private async Task<T> SendAsync<T>(Func<Task<T>> send, CancellationToken ct)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (Exception ex) when (Volatile.Read(ref _disposed) == 0 && ServerFailure.TryDescribe(ex, ct, out var failure))
        {
            throw failure;
        }
    }

    private async IAsyncEnumerable<T> SendPagesAsync<T>(IAsyncEnumerable<T> pages, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var page = pages.GetAsyncEnumerator(ct);
        while (await SendAsync(() => page.MoveNextAsync().AsTask(), ct).ConfigureAwait(false))
        {
            yield return page.Current;
        }
    }

    private CancellationTokenSource CreateLinkedDisposeCancellation(CancellationToken ct)
    {
        lock (_disposeSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCancellation.Token);
        }
    }

    private CancellationTokenSource CreateLinkedDisposeCancellation(CancellationToken ct1, CancellationToken ct2)
    {
        lock (_disposeSync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            return CancellationTokenSource.CreateLinkedTokenSource(ct1, ct2, _disposeCancellation.Token);
        }
    }

    private CancellationTokenSource CreateStreamingRequestDeadline(CancellationToken ct)
    {
        // HttpClient.Timeout ends at headers for streamed responses. Keep the shorter
        // configured deadline active through the SDK's read of the response body.
        var timeout = _requestTimeout;
        var transportTimeout = _http.Timeout;
        if (transportTimeout != Timeout.InfiniteTimeSpan && (timeout == Timeout.InfiniteTimeSpan || transportTimeout < timeout))
        {
            timeout = transportTimeout;
        }

        var deadline = CreateLinkedDisposeCancellation(ct);
        deadline.CancelAfter(timeout);
        return deadline;
    }

    private HttpClient CreateSdkHttpClient(HttpCompletionOption completionOption)
    {
        var client = new HttpClient(new AuthenticatedSdkHttpMessageHandler(_http, PrepareSdkRequestAsync, completionOption, _requestTimeout))
        {
            BaseAddress = _baseUri,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.Add(_userAgent);
        return client;
    }

    private sealed class AuthenticatedSdkHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpClient _inner;
        private readonly HttpCompletionOption _completionOption;
        private readonly Func<HttpRequestMessage, CancellationToken, ValueTask> _authenticate;
        private readonly TimeSpan _timeout;

        public AuthenticatedSdkHttpMessageHandler(
            HttpClient inner,
            Func<HttpRequestMessage, CancellationToken, ValueTask> authenticate,
            HttpCompletionOption completionOption,
            TimeSpan timeout)
        {
            _inner = inner;
            _authenticate = authenticate;
            _completionOption = completionOption;
            _timeout = timeout;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Forward via a stream-wrapping clone so large request bodies (e.g. attachment
            // uploads) are not buffered into a byte[] before being sent.
            using var forwarded = CloneRequestForForwarding(request);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_timeout);
            return await ServerFailure.RunAsync(
                async () =>
                {
                    await _authenticate(forwarded, deadline.Token).ConfigureAwait(false);
                    return await _inner.SendAsync(forwarded, _completionOption, deadline.Token).ConfigureAwait(false);
                },
                cancellationToken).ConfigureAwait(false);
        }

        private static HttpRequestMessage CloneRequestForForwarding(HttpRequestMessage request)
        {
            var clone = new HttpRequestMessage(request.Method, request.RequestUri)
            {
                Version = request.Version,
                VersionPolicy = request.VersionPolicy,
            };

            foreach (var header in request.Headers)
            {
                clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            if (request.Content is not null)
            {
                clone.Content = new StreamForwardingContent(request.Content);
                foreach (var header in request.Content.Headers)
                {
                    clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return clone;
        }

        private sealed class StreamForwardingContent : HttpContent
        {
            private readonly HttpContent _inner;

            public StreamForwardingContent(HttpContent inner)
            {
                _inner = inner;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
                => _inner.CopyToAsync(stream, context, CancellationToken.None);

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
                => _inner.CopyToAsync(stream, context, cancellationToken);

            protected override bool TryComputeLength(out long length)
            {
                var headerLength = _inner.Headers.ContentLength;
                if (headerLength.HasValue)
                {
                    length = headerLength.Value;
                    return true;
                }

                length = 0;
                return false;
            }
        }
    }
}
