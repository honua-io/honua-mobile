// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Annotations;
using Honua.Mobile.Maui.Location;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.MapAreas;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Auth;
using Honua.Mobile.Sdk.Security;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Geometry;
using Microsoft.Extensions.DependencyInjection;
using NetTopologySuite.Geometries;
using MauiLocation = Microsoft.Maui.Devices.Sensors.Location;

namespace Honua.Mobile.Maui.Tests;

public sealed class AgentSkillsVerificationTests : IDisposable
{
    private const int MaxSkillLines = 120;

    private static readonly string[] ExpectedSkills =
    [
        "offline-replica-sync",
        "gps-geofence-capture",
        "spki-pinning-and-auth",
    ];

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"honua-mobile-skills-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void MobileSkills_HaveValidFrontmatterLineBudgetAndReadmeIndex()
    {
        var skillsRoot = Path.Combine(RepositoryRoot.Path, "skills");
        var readme = File.ReadAllText(Path.Combine(skillsRoot, "README.md"));

        foreach (var skillName in ExpectedSkills)
        {
            var skillPath = Path.Combine(skillsRoot, skillName, "SKILL.md");
            Assert.True(File.Exists(skillPath), $"Missing skill file: {skillPath}");
            var normalized = File.ReadAllText(skillPath).Replace("\r\n", "\n", StringComparison.Ordinal);
            var lines = normalized.EndsWith('\n') ? normalized.Split('\n')[..^1] : normalized.Split('\n');

            Assert.True(lines.Length <= MaxSkillLines, $"{skillName}/SKILL.md has {lines.Length} lines (budget: <= {MaxSkillLines}).");
            Assert.StartsWith($"---\nname: {skillName}\ndescription: ", normalized, StringComparison.Ordinal);
            Assert.Contains("```csharp\n", normalized, StringComparison.Ordinal);
            Assert.Contains($"{skillName}/SKILL.md", readme, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OfflineReplicaSyncSkill_AtomicWriteAckConflictAndTileCacheWork()
    {
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "field.gpkg");
        const string layerKey = "sdk-package:field-ops-v1:sites";

        await using var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = dbPath,
            AllowUnencryptedStore = true,
        });
        await store.InitializeAsync();

        var addOp = CreateEdit("op-add-1", layerKey, OfflineOperationType.Add);
        await store.UpsertFeatureAndEnqueueAsync(
            addOp,
            """{"attributes":{"OBJECTID":-1,"status":"open"},"geometry":{"x":-157.85,"y":21.30}}""");
        Assert.Equal(1, await store.CountPendingAsync());

        await store.MarkUploadedAsync("op-add-1", ["42"]);
        var ack = await store.GetUploadAcknowledgementAsync("op-add-1");
        Assert.NotNull(ack);
        Assert.Equal(["42"], ack.ServerFeatureIds);

        using var rewritten = JsonDocument.Parse(Assert.Single(await store.GetFeaturesAsync(layerKey)));
        Assert.Equal(42, rewritten.RootElement.GetProperty("attributes").GetProperty("OBJECTID").GetInt64());

        await VerifyConflictAndTileStoreAsync(store, layerKey);
    }

    [Fact]
    public async Task GpsGeofenceCaptureSkill_AcquiresFixMapsGnssAndRunsGeofenceLifecycle()
    {
        var monitor = new RecordingMonitor();
        var sink = new RecordingSink();
        using var provider = BuildLocationServices(monitor, sink);

        var coordinator = provider.GetRequiredService<HonuaDeviceLocationCoordinator>();
        var fix = await coordinator.AcquireCurrentLocationAsync(new HonuaDeviceLocationRequest
        {
            RequiredAccess = HonuaLocationAccess.Foreground,
            Accuracy = HonuaLocationAccuracy.High,
            Timeout = TimeSpan.FromSeconds(20),
        });
        Assert.Equal(21.3069, fix.Coordinate.Latitude, precision: 4);

        var mapped = FieldLocationMetadataMapper.FromMauiLocation(
            new MauiLocation(21.3069, -157.8583) { Accuracy = 0.4, Timestamp = DateTimeOffset.UtcNow },
            new FieldLocationCaptureMetadata
            {
                SourceKind = FieldLocationSourceKind.ExternalGnss,
                Provider = "rtk-bluetooth",
                Receiver = new FieldLocationReceiverMetadata { Name = "Rover-1", IsExternal = true },
            });
        var evidence = mapped.ToEvidence();
        Assert.Equal(FieldLocationSourceKind.ExternalGnss, evidence.SourceKind);
        Assert.Equal(0.4, evidence.ToFieldGeoPoint().AccuracyMeters);
        Assert.Contains("honua.location.", FieldLocationMetadataMapper.ToAttachmentKeywords(null, evidence), StringComparison.Ordinal);

        await VerifyGeofenceWorkflowAsync(provider, monitor);
    }

    [Fact]
    public async Task SpkiPinningAndAuthSkill_EnforcesAdditivePinsOriginScopeAndRefresh()
    {
        using var certHolder = new LoopbackCertificate();
        var expectedPin = HonuaCertificatePinning.ComputeSpkiPin(certHolder.Certificate);

        Assert.True(HonuaCertificatePinning.IsTrusted(certHolder.Certificate, SslPolicyErrors.None, [expectedPin]));
        Assert.False(HonuaCertificatePinning.IsTrusted(certHolder.Certificate, SslPolicyErrors.RemoteCertificateChainErrors, [expectedPin]));
        Assert.False(HonuaCertificatePinning.IsTrusted(certHolder.Certificate, SslPolicyErrors.None, [new string('A', 43) + "="]));
        Assert.Throws<InvalidOperationException>(() =>
            HonuaEndpointSecurity.EnsureSecureTransport(new Uri("http://api.honua.example"), allowDevelopmentLoopback: false));

        await VerifyRefreshAndOriginScopeAsync();
    }

    private async Task VerifyConflictAndTileStoreAsync(GeoPackageSyncStore store, string layerKey)
    {
        await store.EnqueueAsync(CreateEdit("op-conflict-1", layerKey, OfflineOperationType.Update));
        await store.MarkConflictAsync("op-conflict-1", "version mismatch", 409);
        var conflicted = await store.ListEditsAsync(OfflineEditState.Conflicted);
        Assert.Single(conflicted);
        Assert.True(await store.DiscardEditAsync("op-conflict-1"));
        Assert.Empty(await store.ListEditsAsync(OfflineEditState.Conflicted));

        var tilePath = Path.Combine(_tempDir, "tiles.sqlite");
        var tileBytes = new byte[] { 137, 80, 78, 71 };
        await using var tiles = await SqliteXyzTileStore.OpenUnencryptedAsync(tilePath);
        await tiles.WriteAsync("streets-v1", 10, 12, 34, tileBytes);
        Assert.Equal(tileBytes, await tiles.ReadAsync("streets-v1", 10, 12, 34));
    }

    private static async Task VerifyGeofenceWorkflowAsync(ServiceProvider provider, RecordingMonitor monitor)
    {
        var controller = provider.GetRequiredService<HonuaSdkGeofenceWorkflowController>();
        var factory = new GeometryFactory(new PrecisionModel(), 4326);
        var definition = new HonuaGeofenceDefinition
        {
            GeofenceId = "site-alpha",
            Geometry = factory.CreatePoint(new Coordinate(-157.8583, 21.3069)),
            ProximityDistance = 75,
            Source = new SourceDescriptor { Id = "sites", Protocol = FeatureProtocolIds.Grpc },
        };

        await controller.StartAsync(new HonuaSdkGeofenceWorkflowRequest
        {
            Definitions = [definition],
            BackgroundUpdates = null,
            MinimumNativeRadiusMeters = 25,
            AllowBatterySaverDeferral = true,
        });
        Assert.Equal("site-alpha", Assert.Single(monitor.StartedRegions).Id);

        await controller.HandleLifecycleEventAsync(HonuaLocationLifecycleEvent.BatterySaverEnabled);
        Assert.Equal(HonuaBackgroundLocationRuntimeState.DeferredForBatterySaver, controller.State);
    }

    private static async Task VerifyRefreshAndOriginScopeAsync()
    {
        var clock = new AdjustableClock();
        var refreshUri = new Uri("https://honua.example.com/auth/refresh");
        using var refreshTransport = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"access_token":"fresh-token","refresh_token":"rot-2","expires_in":3600}""", Encoding.UTF8, "application/json"),
        });
        using var auth = new RefreshingAuthTokenProvider(
            new InMemoryAuthTokenStore(),
            refreshTransport,
            new RefreshingAuthTokenProviderOptions { RefreshEndpoint = refreshUri, TimeProvider = clock });

        await auth.StoreTokenAsync(new HonuaAuthToken(HonuaAuthScheme.Bearer, "expiring", "rot-1", clock.GetUtcNow().AddSeconds(30)));
        var refreshed = await auth.GetTokenAsync();
        Assert.Equal("fresh-token", refreshed?.AccessToken);

        var observedHeaders = new List<(Uri Uri, string? Auth, string? ApiKey)>();
        using var sinkTransport = new StubHttpMessageHandler(req =>
        {
            observedHeaders.Add((req.RequestUri!, req.Headers.Authorization?.ToString(), req.Headers.TryGetValues(HonuaAuthHttpMessageHandler.ApiKeyHeader, out var vals) ? vals.FirstOrDefault() : null));
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var authHandler = new HonuaAuthHttpMessageHandler(new HonuaAuthHttpMessageHandlerOptions
        {
            BaseUri = new Uri("https://honua.example.com"),
            AuthTokenProvider = auth,
            FallbackApiKey = "dev-key",
            TimeProvider = clock,
            CredentialOrigins = [new Uri("https://honua.example.com")],
        }, sinkTransport);
        using var http = new HttpClient(authHandler);

        await http.GetAsync(new Uri("https://honua.example.com/api/v1/layers"));
        await http.GetAsync(new Uri("https://cdn.other.example/tiles/0/0/0.png"));
        Assert.Equal("Bearer fresh-token", observedHeaders[0].Auth);
        Assert.Null(observedHeaders[1].Auth);
        Assert.Null(observedHeaders[1].ApiKey);

        // Lapsed bearer session fails closed without downgrading to FallbackApiKey.
        await auth.ClearTokenAsync();
        await http.GetAsync(new Uri("https://honua.example.com/api/v1/layers"));
        Assert.Null(observedHeaders[2].Auth);
        Assert.Null(observedHeaders[2].ApiKey);
    }

    private static OfflineEditOperation CreateEdit(string id, string layerKey, OfflineOperationType type) => new()
    {
        OperationId = id,
        LayerKey = layerKey,
        TargetCollection = "mobile_offline_demo",
        OperationType = type,
        PayloadJson = """{"feature":{"attributes":{"status":"open"}}}""",
    };

    private static ServiceProvider BuildLocationServices(RecordingMonitor monitor, RecordingSink sink) =>
        new ServiceCollection()
            .AddSingleton<IHonuaDeviceLocationPermissionService>(new AlwaysGrantedPermissions())
            .AddSingleton<IHonuaDeviceLocationProvider>(new StaticLocationProvider())
            .AddSingleton<IHonuaGeofenceMonitor>(monitor)
            .AddSingleton<IHonuaGeofenceWorkflowEventSink>(sink)
            .AddHonuaDeviceLocation()
            .BuildServiceProvider();

    private sealed class AlwaysGrantedPermissions : IHonuaDeviceLocationPermissionService
    {
        public ValueTask<HonuaLocationPermissionStatus> CheckPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => ValueTask.FromResult(HonuaLocationPermissionStatus.Background);

        public ValueTask<HonuaLocationPermissionStatus> RequestPermissionAsync(HonuaLocationAccess access, CancellationToken ct = default)
            => ValueTask.FromResult(HonuaLocationPermissionStatus.Background);
    }

    private sealed class StaticLocationProvider : IHonuaDeviceLocationProvider
    {
        public ValueTask<HonuaDeviceLocation?> GetCurrentLocationAsync(HonuaDeviceLocationRequest request, CancellationToken ct = default)
            => ValueTask.FromResult<HonuaDeviceLocation?>(new HonuaDeviceLocation
            {
                Coordinate = new HonuaMapCoordinate(21.3069, -157.8583),
                AccuracyMeters = 3.5,
                Provider = "gps",
            });
    }

    private sealed class RecordingMonitor : IHonuaGeofenceMonitor
    {
        public List<HonuaGeofenceRegion> StartedRegions { get; } = [];

        public event EventHandler<Honua.Mobile.Maui.Location.HonuaGeofenceTransition>? Transitioned
        {
            add { }
            remove { }
        }

        public ValueTask StartMonitoringAsync(HonuaGeofenceMonitoringRequest request, CancellationToken ct = default)
        {
            StartedRegions.AddRange(request.Regions);
            return ValueTask.CompletedTask;
        }

        public ValueTask StopMonitoringAsync(IReadOnlyList<string> regionIds, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }

    private sealed class RecordingSink : IHonuaGeofenceWorkflowEventSink
    {
        public ValueTask EnqueueAsync(HonuaGeofenceWorkflowEvent workflowEvent, CancellationToken ct = default)
            => ValueTask.CompletedTask;
    }
}
