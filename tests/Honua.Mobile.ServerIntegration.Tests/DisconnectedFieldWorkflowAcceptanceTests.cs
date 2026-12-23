using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Honua.Mobile.Offline.GeoPackage;
using Honua.Mobile.Offline.Sync;
using Honua.Mobile.Sdk;
using Honua.Mobile.Sdk.Features;
using Honua.Sdk.Abstractions;
using Honua.Sdk.Abstractions.Features;
using Honua.Sdk.Offline.Abstractions;
using Microsoft.Data.Sqlite;
using SdkOfflineSyncEngine = Honua.Sdk.Offline.OfflineSyncEngine;
using SdkOfflineSyncEngineOptions = Honua.Sdk.Offline.OfflineSyncEngineOptions;

namespace Honua.Mobile.ServerIntegration.Tests;

public sealed class DisconnectedFieldWorkflowAcceptanceTests : IDisposable
{
    private const string SchemaVersion = "honua.mobile.disconnected-field-workflow.evidence.v1";
    private const string WorkflowName = "disconnected-field-workflow";
    private const string DefaultPackageId = "pkg_acceptance_field_workflow";
    private const string DefaultServiceId = "assets";
    private const int FieldDayOperationCount = 500;
    private static readonly TimeSpan FieldDayDatasetBudget = TimeSpan.FromSeconds(10);
    private const string FailureCategoryConfiguration = "configuration";
    private const string FailureCategoryPackage = "package";
    private const string FailureCategoryLocalCache = "local-cache";
    private const string FailureCategoryEditQueue = "edit-queue";
    private const string FailureCategoryTransport = "transport";
    private const string FailureCategoryConflict = "conflict";
    private static readonly DateTimeOffset FixedOperationTime = new(2026, 5, 4, 10, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly string _rootDirectory;

    public DisconnectedFieldWorkflowAcceptanceTests()
    {
        _rootDirectory = Path.Combine(Path.GetTempPath(), $"honua-disconnected-field-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_rootDirectory);
    }

    [Fact]
    public async Task LoopbackHarness_RunsOnlineOfflineReconnectWorkflow_AndEmitsEvidence()
    {
        await using var server = await HonuaIntegrationServer.StartAsync();
        var config = AcceptanceHarnessConfiguration.Loopback(
            server.BaseUri,
            Path.Combine(_rootDirectory, "evidence"));

        using var client = CreateMobileClient(config);
        var result = await RunHarnessAsync(
            config,
            new HonuaMobileSdkFeatureClient(client),
            verifyPreSyncCloudStateAsync: evidence =>
            {
                Assert.DoesNotContain(server.Requests, request =>
                    request.Method == "POST" &&
                    request.Path == "/rest/services/assets/FeatureServer/0/applyEdits");
                evidence.FinalState.PreSyncCloudVerification = "loopback cloud state unchanged before reconnect";
                return Task.CompletedTask;
            },
            verifyPostSyncCloudStateAsync: evidence =>
            {
                Assert.True(server.Received("GET", "/rest/services/assets/FeatureServer/0/query"));
                Assert.True(server.Received("POST", "/rest/services/assets/FeatureServer/0/applyEdits"));

                var applyEdits = server.Requests
                    .Where(request =>
                        request.Method == "POST" &&
                        request.Path == "/rest/services/assets/FeatureServer/0/applyEdits")
                    .Select(request => WebUtility.UrlDecode(request.Body))
                    .ToArray();
                Assert.Equal(3, applyEdits.Length);
                Assert.Contains(applyEdits, body => body.Contains("adds=", StringComparison.OrdinalIgnoreCase) &&
                                                     body.Contains("Offline Pump Acceptance", StringComparison.Ordinal));
                Assert.Contains(applyEdits, body => body.Contains("updates=", StringComparison.OrdinalIgnoreCase) &&
                                                     body.Contains("resolved", StringComparison.Ordinal));
                Assert.Contains(applyEdits, body => body.Contains("deletes=", StringComparison.OrdinalIgnoreCase) &&
                                                     body.Contains("3", StringComparison.Ordinal));
                evidence.FinalState.CloudVerification = "loopback applyEdits observed for create/update/delete";
                return Task.CompletedTask;
            });

        Assert.Equal("passed", result.Evidence.Status);
        Assert.True(File.Exists(result.EvidencePath));
        Assert.Equal(3, result.Evidence.FinalState.PendingOperationCountBeforeReconnect);
        Assert.Equal(0, result.Evidence.FinalState.PendingOperationCount);
        Assert.True(result.Evidence.FinalState.LocalFeatureCount >= 1);
        Assert.Equal(
            [
                "op-acceptance-add-001",
                "op-acceptance-update-001",
                "op-acceptance-delete-001",
                "op-acceptance-media-001",
            ],
            result.Evidence.OperationIds);
        Assert.Contains(result.Evidence.PlannedOperations, operation =>
            operation.OperationId == "op-acceptance-media-001" &&
            operation.Kind == "attachment-metadata" &&
            operation.Metadata["fileName"] == "offline-pump-photo.jpg");

        var evidenceJson = await File.ReadAllTextAsync(result.EvidencePath);
        Assert.Contains(SchemaVersion, evidenceJson);
        Assert.Contains("\"online-download\"", evidenceJson);
        Assert.Contains("\"offline-edit\"", evidenceJson);
        Assert.Contains("\"reconnect-sync\"", evidenceJson);
        Assert.Contains("\"verify\"", evidenceJson);
        Assert.Contains("\"failureCategories\"", evidenceJson);
        Assert.Contains("\"attachment-metadata\"", evidenceJson);
    }

    [Fact]
    [Trait("Category", "CloudAcceptance")]
    public async Task CloudHarness_RunsOnlyWhenExplicitlyConfigured_AndOtherwiseEmitsSkippedEvidence()
    {
        AcceptanceHarnessConfiguration? config;
        try
        {
            config = AcceptanceHarnessConfiguration.TryLoadCloudFromEnvironment();
        }
        catch (Exception ex)
        {
            var failed = DisconnectedFieldWorkflowEvidence.FailedCloudGate(
                Environment.GetEnvironmentVariable("HONUA_MOBILE_ACCEPTANCE_EVIDENCE_DIR")
                    ?? Path.Combine(_rootDirectory, "evidence"),
                ex);
            await WriteEvidenceAsync(failed);
            throw;
        }

        if (config is null)
        {
            var skipped = DisconnectedFieldWorkflowEvidence.Skipped(
                Path.Combine(_rootDirectory, "evidence"),
                "Set HONUA_MOBILE_CLOUD_ACCEPTANCE=1 plus cloud fixture env vars to run.");
            await WriteEvidenceAsync(skipped);
            return;
        }

        await RunCloudHarnessAsync(config);
    }

    [Fact]
    public async Task CloudHarness_RejectsAnExistingDatabaseBeforeContactingTheFixture()
    {
        await using var server = await HonuaIntegrationServer.StartAsync();
        var config = AcceptanceHarnessConfiguration.Loopback(server.BaseUri, _rootDirectory);
        await File.WriteAllTextAsync(config.DatabasePath, "existing database");

        await Assert.ThrowsAsync<IOException>(() => RunCloudHarnessAsync(config));

        Assert.Empty(server.Requests);
        Assert.Equal("existing database", await File.ReadAllTextAsync(config.DatabasePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloudHarness_RejectsEvidenceCollisionsBeforeContactingTheFixture(bool useEvidenceAsDatabase)
    {
        await using var server = await HonuaIntegrationServer.StartAsync();
        var config = AcceptanceHarnessConfiguration.Loopback(server.BaseUri, _rootDirectory);
        var evidencePath = Path.Combine(_rootDirectory, $"{config.RunId}.evidence.json");
        if (useEvidenceAsDatabase)
        {
            config = config with { DatabasePath = evidencePath };
        }
        else
        {
            await File.WriteAllTextAsync(evidencePath, "first run evidence");
        }

        await Assert.ThrowsAsync<IOException>(() => RunCloudHarnessAsync(config));

        Assert.Empty(server.Requests);
        Assert.False(File.Exists(config.DatabasePath));
        if (!useEvidenceAsDatabase)
        {
            Assert.Equal("first run evidence", await File.ReadAllTextAsync(evidencePath));
        }
    }

    [Theory]
    [InlineData("../unrelated")]
    [InlineData("nested/report")]
    [InlineData("nested\\report")]
    [InlineData("label\nmore")]
    public void CloudHarness_RejectsRunIdsThatAreNotPortableFileNames(string label)
    {
        Assert.Throws<InvalidOperationException>(() => AcceptanceHarnessConfiguration.CloudRunId(label));
    }

    [Fact]
    public void CloudHarness_UsesUniqueDefaultsForMissingRunIdsAndPreservesLabels()
    {
        Assert.NotEqual(AcceptanceHarnessConfiguration.CloudRunId(null), AcceptanceHarnessConfiguration.CloudRunId(""));
        Assert.Equal("Field run 1", AcceptanceHarnessConfiguration.CloudRunId("Field run 1"));
    }

    internal static async Task RunCloudHarnessAsync(AcceptanceHarnessConfiguration config)
    {
        using var client = CreateMobileClient(config);
        var fixture = new CloudFixtureRows(client, config);
        var result = await RunHarnessAsync(
            config,
            new HonuaMobileSdkFeatureClient(client),
            verifyPreSyncCloudStateAsync: async evidence =>
            {
                if (!config.VerifyCloudReadback)
                {
                    evidence.FinalState.PreSyncCloudVerification =
                        "cloud readback verification disabled by HONUA_MOBILE_CLOUD_VERIFY_READBACK=0";
                    return;
                }

                var preSync = await fixture.ReadbackAsync(afterReconnect: false);
                evidence.FinalState.RunTaggedFeatureCountBeforeReconnect = preSync.RunTaggedFeatureCount;
                evidence.FinalState.DeleteTargetPresentBeforeReconnect = preSync.DeleteTargetPresent;
                evidence.FinalState.PreSyncCloudVerification =
                    "cloud fixture has no run-tagged edits before reconnect and includes the run-owned delete target";

                Assert.Equal(0, preSync.RunTaggedFeatureCount);
                Assert.True(preSync.DeleteTargetPresent);
            },
            verifyPostSyncCloudStateAsync: async evidence =>
            {
                if (!config.VerifyCloudReadback)
                {
                    evidence.FinalState.CloudVerification =
                        "cloud readback verification disabled by HONUA_MOBILE_CLOUD_VERIFY_READBACK=0";
                    return;
                }

                var postSync = await fixture.ReadbackAsync(afterReconnect: true);
                evidence.FinalState.RunTaggedFeatureCount = postSync.RunTaggedFeatureCount;
                evidence.FinalState.DeleteTargetPresent = postSync.DeleteTargetPresent;
                evidence.FinalState.CloudVerification =
                    "cloud readback found run-tagged create/update edits and confirmed run-owned delete target removal";

                Assert.Equal(2, postSync.RunTaggedFeatureCount);
                Assert.False(postSync.DeleteTargetPresent);
            },
            fixture);

        Assert.Equal("passed", result.Evidence.Status);
        Assert.True(File.Exists(result.EvidencePath));
    }

    [Fact]
    public void AcceptancePlan_IsDeterministic_AndCoversRequiredOfflineOperations()
    {
        var config = AcceptanceHarnessConfiguration.Loopback(
            new Uri("http://127.0.0.1:5000"),
            Path.Combine(_rootDirectory, "evidence"));

        var plan = AcceptanceWorkflowPlan.Create(config);

        Assert.Equal(["online-download", "offline-edit", "reconnect-sync", "verify"], plan.Sequence);
        Assert.Equal(4, plan.Operations.Count);
        Assert.Equal(3, plan.SyncableOperations.Count);
        Assert.Contains(plan.Operations, operation => operation.Kind == "feature-create" && operation.OperationType == OfflineOperationType.Add);
        Assert.Contains(plan.Operations, operation => operation.Kind == "feature-update" && operation.OperationType == OfflineOperationType.Update);
        Assert.Contains(plan.Operations, operation => operation.Kind == "feature-delete" && operation.OperationType == OfflineOperationType.Delete);

        var media = Assert.Single(plan.Operations, operation => operation.Kind == "attachment-metadata");
        Assert.False(media.IsSyncable);
        Assert.Equal("offline-pump-photo.jpg", media.Metadata["fileName"]);
        Assert.Equal("image/jpeg", media.Metadata["contentType"]);
        Assert.Equal("sha256:acceptance-photo-placeholder", media.Metadata["contentHash"]);

        var createPayload = JsonSerializer.Deserialize<OfflineOperationPayload>(
            plan.SyncableOperations[0].SyncOperation!.PayloadJson,
            JsonOptions);
        Assert.NotNull(createPayload);
        Assert.Equal(DefaultPackageId, createPayload.PackageId);
        Assert.Equal("0", createPayload.SourceId);
        Assert.Equal("op-acceptance-media-001", createPayload.Metadata!["mediaOperationId"]);
    }

    [Fact]
    public void AcceptancePlan_CoversCompetitiveProductScenarios_AndGatedDeviceSmoke()
    {
        var config = AcceptanceHarnessConfiguration.Loopback(
            new Uri("http://127.0.0.1:5000"),
            Path.Combine(_rootDirectory, "evidence"));

        var scenarioCoverage = AcceptanceWorkflowPlan.Create(config).ScenarioCoverage
            .ToDictionary(scenario => scenario.Id, StringComparer.Ordinal);

        Assert.Equal(
            [
                "offline-create-sync",
                "offline-edit-delete-sync",
                "conflict-manual-review",
                "attachment-round-trip",
                "form-rules-repeat-sections",
                "bad-network-retry",
                "restart-durability",
                "field-day-scale-budget",
                "appium-field-workflow-smoke",
            ],
            scenarioCoverage.Keys);

        Assert.Equal("service", scenarioCoverage["offline-create-sync"].AutomationLevel);
        Assert.Equal("loopback-server", scenarioCoverage["offline-edit-delete-sync"].AutomationLevel);
        Assert.Equal("gated-device", scenarioCoverage["appium-field-workflow-smoke"].AutomationLevel);
        Assert.Contains("launch", scenarioCoverage["appium-field-workflow-smoke"].Steps);
        Assert.Contains("configure-server", scenarioCoverage["appium-field-workflow-smoke"].Steps);
        Assert.Contains("download-project", scenarioCoverage["appium-field-workflow-smoke"].Steps);
        Assert.Contains("create-record", scenarioCoverage["appium-field-workflow-smoke"].Steps);
        Assert.Contains("sync", scenarioCoverage["appium-field-workflow-smoke"].Steps);
        Assert.Equal(
            "HONUA_MOBILE_APPIUM_SMOKE",
            scenarioCoverage["appium-field-workflow-smoke"].Metadata["skipGate"]);
    }

    [Fact]
    public async Task ManualConflictReviewScenario_LeavesConflictAndEmitsEvidence()
    {
        var config = AcceptanceHarnessConfiguration.Loopback(
            new Uri("http://127.0.0.1:5000"),
            Path.Combine(_rootDirectory, "evidence"));
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = config.DatabasePath,
            AllowUnencryptedStore = true,
        });
        var plan = AcceptanceWorkflowPlan.Create(config);
        var evidence = DisconnectedFieldWorkflowEvidence.Started(config, plan);
        var conflictOperation = plan.SyncableOperations.Single(operation => operation.Kind == "feature-update");

        await store.InitializeAsync();
        await store.EnqueueAsync(conflictOperation.SyncOperation!);

        await RunPhaseAsync(evidence, "manual-conflict-review", async phase =>
        {
            var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
            var conflictClient = new ConflictFeatureClient("server rejected base sync token; conflict requires manual review");
            var sync = new SdkOfflineSyncEngine(
                conflictClient,
                conflictClient,
                adapter,
                adapter,
                adapter,
                new SdkOfflineSyncEngineOptions
                {
                    BatchSize = 10,
                    ConflictStrategy = OfflineConflictStrategy.ManualReview,
                },
                adapter);

            var result = await sync.PushAsync(config.PackageId);
            var rows = await ReadSyncQueueRowsAsync(config.DatabasePath);
            var conflict = Assert.Single(rows);

            phase.Details["loaded"] = result.Loaded.ToString();
            phase.Details["succeeded"] = result.Succeeded.ToString();
            phase.Details["failed"] = result.Failures.Count.ToString();
            phase.Details["queueStatus"] = conflict.Status;
            phase.Details["lastError"] = conflict.LastError ?? string.Empty;
            evidence.FinalState.ManualReviewCount = rows.Count(row => row.Status == "conflict");
            evidence.FinalState.PendingOperationCount = await store.CountPendingAsync();
            evidence.FinalState.LocalVerification = "manual-review conflict remains available in the GeoPackage sync queue";

            Assert.Equal(1, result.Loaded);
            Assert.Equal(0, result.Succeeded);
            Assert.Single(result.Failures);
            Assert.Equal("conflict", conflict.Status);
            Assert.Contains("conflict", conflict.LastError, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, evidence.FinalState.PendingOperationCount);
        });

        evidence.Status = "passed";
        evidence.CompletedAtUtc = DateTimeOffset.UtcNow;
        var evidencePath = await WriteEvidenceAsync(evidence);

        Assert.True(File.Exists(evidencePath));
        var evidenceJson = await File.ReadAllTextAsync(evidencePath);
        Assert.Contains("\"manual-conflict-review\"", evidenceJson);
        Assert.Contains("\"manualReviewCount\": 1", evidenceJson);
    }

    [Fact]
    public async Task BadNetworkRetryScenario_PersistsRetryThroughRestart_AndDrainsOnReconnect()
    {
        var config = AcceptanceHarnessConfiguration.Loopback(
            new Uri("http://127.0.0.1:5000"),
            Path.Combine(_rootDirectory, "evidence"));
        var plan = AcceptanceWorkflowPlan.Create(config);
        var evidence = DisconnectedFieldWorkflowEvidence.Started(config, plan);
        var retryClient = new RetryThenSuccessFeatureClient("Connection refused by field network");

        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = config.DatabasePath,
            AllowUnencryptedStore = true,
        });
        await store.InitializeAsync();
        await store.EnqueueAsync(plan.SyncableOperations[0].SyncOperation!);

        await RunPhaseAsync(evidence, "bad-network-retry", async phase =>
        {
            var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
            var firstSync = new SdkOfflineSyncEngine(
                retryClient,
                retryClient,
                adapter,
                adapter,
                adapter,
                new SdkOfflineSyncEngineOptions { BatchSize = 10, MaxAttempts = 3, RetryDelay = TimeSpan.Zero },
                adapter);
            var firstResult = await firstSync.PushAsync(config.PackageId);
            var retryRows = await ReadSyncQueueRowsAsync(config.DatabasePath);
            var retry = Assert.Single(retryRows);

            phase.Details["firstLoaded"] = firstResult.Loaded.ToString();
            phase.Details["firstFailed"] = firstResult.Failures.Count.ToString();
            phase.Details["retryStatus"] = retry.Status;
            phase.Details["retryAttemptCount"] = retry.AttemptCount.ToString();
            phase.Details["retryError"] = retry.LastError ?? string.Empty;
            evidence.FinalState.RetryOperationCount = retryRows.Count(row => row.Status == "retry");

            Assert.Single(firstResult.Failures);
            Assert.Equal("retry", retry.Status);
            Assert.Equal(0, retry.AttemptCount);
            Assert.Contains("Connection refused", retry.LastError, StringComparison.Ordinal);
        });

        await RunPhaseAsync(evidence, "restart-durability", async phase =>
        {
            var restartedStore = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
            {
                DatabasePath = config.DatabasePath,
                AllowUnencryptedStore = true,
            });
            var pendingAfterRestart = await restartedStore.CountPendingAsync();

            var restartedAdapter = new GeoPackageSdkOfflineStoreAdapter(restartedStore);
            var secondSync = new SdkOfflineSyncEngine(
                retryClient,
                retryClient,
                restartedAdapter,
                restartedAdapter,
                restartedAdapter,
                new SdkOfflineSyncEngineOptions { BatchSize = 10, MaxAttempts = 3 },
                restartedAdapter);
            var secondResult = await secondSync.PushAsync(config.PackageId);

            phase.Details["pendingAfterRestart"] = pendingAfterRestart.ToString();
            phase.Details["secondSucceeded"] = secondResult.Succeeded.ToString();
            phase.Details["remainingQueueRows"] = (await ReadSyncQueueRowsAsync(config.DatabasePath)).Count.ToString();
            evidence.FinalState.PendingOperationCountBeforeReconnect = pendingAfterRestart;
            evidence.FinalState.PendingOperationCount = await restartedStore.CountPendingAsync();
            evidence.FinalState.LocalVerification = "retry row survived service restart and drained after reconnect";

            Assert.Equal(1, pendingAfterRestart);
            Assert.Equal(1, secondResult.Succeeded);
            Assert.Equal(0, evidence.FinalState.PendingOperationCount);
            Assert.Empty(await ReadSyncQueueRowsAsync(config.DatabasePath));
        });

        evidence.Status = "passed";
        evidence.CompletedAtUtc = DateTimeOffset.UtcNow;
        var evidencePath = await WriteEvidenceAsync(evidence);

        Assert.True(File.Exists(evidencePath));
        var evidenceJson = await File.ReadAllTextAsync(evidencePath);
        Assert.Contains("\"bad-network-retry\"", evidenceJson);
        Assert.Contains("\"restart-durability\"", evidenceJson);
        Assert.Contains("\"retryOperationCount\": 1", evidenceJson);
    }

    [Fact]
    public async Task FieldDayDatasetScenario_QueuesAndSyncsWithinPerformanceBudget()
    {
        var config = AcceptanceHarnessConfiguration.Loopback(
            new Uri("http://127.0.0.1:5000"),
            Path.Combine(_rootDirectory, "evidence"));
        var plan = AcceptanceWorkflowPlan.Create(config);
        var evidence = DisconnectedFieldWorkflowEvidence.Started(config, plan);
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = config.DatabasePath,
            AllowUnencryptedStore = true,
        });
        await store.InitializeAsync();

        await RunPhaseAsync(evidence, "field-day-scale-budget", async phase =>
        {
            var enqueueStopwatch = Stopwatch.StartNew();
            for (var index = 0; index < FieldDayOperationCount; index++)
            {
                await store.EnqueueAsync(CreateFieldDayOperation(config, index));
            }

            enqueueStopwatch.Stop();

            var pendingBeforeSync = await store.CountPendingAsync();
            var syncStopwatch = Stopwatch.StartNew();
            var reopenedAdapter = new GeoPackageSdkOfflineStoreAdapter(
                new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
                {
                    DatabasePath = config.DatabasePath,
                    AllowUnencryptedStore = true,
                }));
            var alwaysSuccess = new AlwaysSuccessFeatureClient();
            var sync = new SdkOfflineSyncEngine(
                alwaysSuccess,
                alwaysSuccess,
                reopenedAdapter,
                reopenedAdapter,
                reopenedAdapter,
                new SdkOfflineSyncEngineOptions
                {
                    BatchSize = FieldDayOperationCount,
                    MaxAttempts = 1,
                },
                reopenedAdapter);
            var result = await sync.PushAsync(config.PackageId);
            syncStopwatch.Stop();

            phase.Details["operationCount"] = FieldDayOperationCount.ToString();
            phase.Details["pendingBeforeSync"] = pendingBeforeSync.ToString();
            phase.Details["succeeded"] = result.Succeeded.ToString();
            phase.Details["enqueueElapsedMilliseconds"] = enqueueStopwatch.ElapsedMilliseconds.ToString();
            phase.Details["syncElapsedMilliseconds"] = syncStopwatch.ElapsedMilliseconds.ToString();
            phase.Details["budgetMilliseconds"] = FieldDayDatasetBudget.TotalMilliseconds.ToString("F0");
            evidence.FinalState.FieldDayOperationCount = FieldDayOperationCount;
            evidence.FinalState.FieldDaySyncElapsedMilliseconds = syncStopwatch.ElapsedMilliseconds;
            evidence.FinalState.PendingOperationCount = await store.CountPendingAsync();

            Assert.Equal(FieldDayOperationCount, pendingBeforeSync);
            Assert.Equal(FieldDayOperationCount, result.Succeeded);
            Assert.Empty(result.Failures);
            Assert.Equal(0, evidence.FinalState.PendingOperationCount);
            Assert.True(
                enqueueStopwatch.Elapsed + syncStopwatch.Elapsed < FieldDayDatasetBudget,
                $"Field-day enqueue+sync budget exceeded: enqueue={enqueueStopwatch.Elapsed}, sync={syncStopwatch.Elapsed}, budget={FieldDayDatasetBudget}.");
        });

        evidence.Status = "passed";
        evidence.CompletedAtUtc = DateTimeOffset.UtcNow;
        var evidencePath = await WriteEvidenceAsync(evidence);

        Assert.True(File.Exists(evidencePath));
        var evidenceJson = await File.ReadAllTextAsync(evidencePath);
        Assert.Contains("\"field-day-scale-budget\"", evidenceJson);
        Assert.Contains($"\"fieldDayOperationCount\": {FieldDayOperationCount}", evidenceJson);
    }

    [Theory]
    [InlineData("cloud-fixture-gate", "HONUA_MOBILE_CLOUD_BASE_URL is required", FailureCategoryConfiguration)]
    [InlineData("online-download", "replica package is missing", FailureCategoryPackage)]
    [InlineData("reconnect-sync", "conflict requires manual review", FailureCategoryConflict)]
    [InlineData("reconnect-sync", "Invalid offline payload", FailureCategoryEditQueue)]
    [InlineData("reconnect-sync", "Connection refused", FailureCategoryTransport)]
    [InlineData("online-download", "RemoteCertificateNameMismatch", FailureCategoryTransport)]
    [InlineData("online-download", "TLS certificate hostname mismatch", FailureCategoryTransport)]
    [InlineData("online-download", "operation failed: RemoteCertificateNameMismatch", FailureCategoryTransport)]
    public void FailureClassifier_MapsHarnessFailuresToActionableCategories(
        string phaseName,
        string message,
        string expectedCategory)
    {
        Assert.Equal(expectedCategory, ClassifyFailure(new InvalidOperationException(message), phaseName));
    }

    [Fact]
    public void FailedCloudGate_EvidenceIncludesInnerCertificateDetails()
    {
        var failure = new HttpRequestException(
            "The SSL connection could not be established.",
            new InvalidOperationException("RemoteCertificateNameMismatch"));

        var evidence = DisconnectedFieldWorkflowEvidence.FailedCloudGate(_rootDirectory, failure);

        var phase = Assert.Single(evidence.Phases);
        Assert.Equal(FailureCategoryTransport, phase.Details["failureCategory"]);
        Assert.Contains("The SSL connection could not be established.", phase.Details["error"], StringComparison.Ordinal);
        Assert.Contains("RemoteCertificateNameMismatch", phase.Details["error"], StringComparison.Ordinal);
    }

    [Fact]
    public void FailureClassifier_MapsGeoPackageFailuresToLocalCache()
    {
        Assert.Equal(
            FailureCategoryLocalCache,
            ClassifyFailure(new GeoPackageStorageException("GeoPackage feature cache write failed."), "offline-edit"));
    }

    [Fact]
    public void CloudReadback_RejectsReplacementOfOriginalUpdateRow()
    {
        var rows = new AcceptanceRows("run-1", 1, 3);
        FeatureRecord Record(string role, string status, long id) => new()
        {
            Attributes = rows.Feature(role, status, rows.ResultMarker, id).Attributes,
        };
        var records = new FeatureQueryResult
        {
            Features = [Record("create", "in_progress", 4), Record("update", "resolved", 5)],
        };

        Assert.Throws<Xunit.Sdk.EqualException>(() => rows.VerifyReadback(records, afterReconnect: true));
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootDirectory))
        {
            Directory.Delete(_rootDirectory, recursive: true);
        }
    }

    private static async Task<AcceptanceHarnessResult> RunHarnessAsync(
        AcceptanceHarnessConfiguration config,
        HonuaMobileSdkFeatureClient featureClient,
        Func<DisconnectedFieldWorkflowEvidence, Task> verifyPreSyncCloudStateAsync,
        Func<DisconnectedFieldWorkflowEvidence, Task> verifyPostSyncCloudStateAsync,
        CloudFixtureRows? fixture = null)
    {
        var store = new GeoPackageSyncStore(new GeoPackageSyncStoreOptions
        {
            DatabasePath = config.DatabasePath,
            AllowUnencryptedStore = true,
        });
        var adapter = new GeoPackageSdkOfflineStoreAdapter(store);
        var manifest = CreateManifest(config);

        var evidence = DisconnectedFieldWorkflowEvidence.Started(config);
        var evidencePath = EvidencePath(evidence);
        if (fixture is not null && string.Equals(Path.GetFullPath(config.DatabasePath), Path.GetFullPath(evidencePath),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException("The evidence and GeoPackage must have distinct paths.");
        }
        Directory.CreateDirectory(evidence.ArtifactDirectory);
        await using var evidenceStream = File.Open(evidencePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        try
        {
            if (fixture is not null)
            {
                await RunPhaseAsync(evidence, "cloud-fixture-prepare", async phase =>
                {
                    phase.Details["owner"] = fixture.Rows.Prefix;
                    await fixture.PrepareAsync();
                });
            }

            var plan = AcceptanceWorkflowPlan.Create(config, fixture?.Rows);
            evidence.RecordPlan(plan);
            await RunPhaseAsync(evidence, "online-download", async phase =>
            {
                var engine = new SdkOfflineSyncEngine(
                    featureClient,
                    featureClient,
                    adapter,
                    adapter,
                    adapter,
                    new SdkOfflineSyncEngineOptions
                    {
                        BatchSize = 10,
                        ConflictStrategy = OfflineConflictStrategy.ManualReview,
                    },
                    adapter);

                var result = await engine.PullAsync(manifest);
                phase.Details["pullFailures"] = result.Failures.Count.ToString();
                phase.Details["packageId"] = config.PackageId;
                Assert.Empty(result.Failures);
            });

            await RunPhaseAsync(evidence, "offline-edit", async phase =>
            {
                await store.InitializeAsync();
                foreach (var operation in plan.SyncableOperations)
                {
                    await store.EnqueueAsync(operation.SyncOperation!);
                }

                var pending = await store.CountPendingAsync();
                evidence.FinalState.PendingOperationCountBeforeReconnect = pending;
                phase.Details["plannedOperationCount"] = plan.Operations.Count.ToString();
                phase.Details["queuedOperationCount"] = plan.SyncableOperations.Count.ToString();
                phase.Details["plannedMediaOperationId"] = plan.Operations.Single(operation => operation.Kind == "attachment-metadata").OperationId;
                phase.Details["pendingAfterEdit"] = pending.ToString();

                Assert.Equal(plan.SyncableOperations.Count, pending);
                await verifyPreSyncCloudStateAsync(evidence);
            });

            await RunPhaseAsync(evidence, "reconnect-sync", async phase =>
            {
                var engine = new SdkOfflineSyncEngine(
                    featureClient,
                    featureClient,
                    adapter,
                    adapter,
                    adapter,
                    new SdkOfflineSyncEngineOptions
                    {
                        BatchSize = 10,
                        ConflictStrategy = OfflineConflictStrategy.ManualReview,
                    },
                    adapter);

                var result = await new SdkOfflineSyncRunner(engine, manifest, adapter).SyncAsync();
                phase.Details["loaded"] = result.Loaded.ToString();
                phase.Details["succeeded"] = result.Succeeded.ToString();
                phase.Details["failed"] = result.Failed.ToString();
                phase.Details["failures"] = string.Join(" | ", result.Failures.Select(failure => $"{failure.OperationId}: {failure.Reason}"));

                if (result.Failed > 0 || result.Succeeded != plan.SyncableOperations.Count)
                {
                    throw SyncRunFailedException.FromResult(result);
                }

                Assert.Equal(plan.SyncableOperations.Count, result.Loaded);
                Assert.True(result.Succeeded == plan.SyncableOperations.Count, phase.Details["failures"]);
                Assert.True(result.Failed == 0, phase.Details["failures"]);
            });

            await RunPhaseAsync(evidence, "verify", async phase =>
            {
                var layerKey = $"sdk-package:{config.PackageId}:{config.LayerIds[0].ToString(CultureInfo.InvariantCulture)}";
                var features = await store.GetFeaturesAsync(layerKey);
                var pending = await store.CountPendingAsync();

                evidence.FinalState.LocalFeatureCount = features.Count;
                evidence.FinalState.PendingOperationCount = pending;
                evidence.FinalState.LocalVerification = "downloaded features retained and sync queue drained";

                phase.Details["localFeatureCount"] = features.Count.ToString();
                phase.Details["pendingOperationCount"] = pending.ToString();

                Assert.NotEmpty(features);
                Assert.Equal(0, pending);

                await verifyPostSyncCloudStateAsync(evidence);
            });

            evidence.Status = "passed";
        }
        catch
        {
            evidence.Status = "failed";
            throw;
        }
        finally
        {
            try
            {
                if (fixture?.SetupAttempted == true)
                {
                    await RunPhaseAsync(evidence, "cloud-fixture-cleanup", _ => fixture.CleanupAsync());
                }
            }
            catch
            {
                evidence.Status = "failed";
                throw;
            }
            finally
            {
                evidence.CompletedAtUtc = DateTimeOffset.UtcNow;
                await JsonSerializer.SerializeAsync(evidenceStream, evidence, JsonOptions);
            }
        }

        return new AcceptanceHarnessResult(evidence, evidencePath);
    }

    private static async Task RunPhaseAsync(
        DisconnectedFieldWorkflowEvidence evidence,
        string phaseName,
        Func<AcceptancePhaseEvidence, Task> action)
    {
        var phase = new AcceptancePhaseEvidence
        {
            Name = phaseName,
            Status = "running",
            StartedAtUtc = DateTimeOffset.UtcNow,
        };
        evidence.Phases.Add(phase);

        try
        {
            await action(phase);
            phase.Status = "passed";
        }
        catch (Exception ex)
        {
            phase.Status = "failed";
            phase.Details["error"] = FormatExceptionForEvidence(ex);
            phase.Details["failureCategory"] = ClassifyFailure(ex, phaseName);
            throw;
        }
        finally
        {
            phase.CompletedAtUtc = DateTimeOffset.UtcNow;
        }
    }

    private static string ClassifyFailure(Exception ex, string phaseName)
    {
        if (ex is SyncRunFailedException syncFailure)
        {
            return syncFailure.FailureCategory;
        }

        if (ex is GeoPackageStorageException)
        {
            return FailureCategoryLocalCache;
        }

        if (ex is HttpRequestException or TaskCanceledException or HonuaException)
        {
            return FailureCategoryTransport;
        }

        var message = FlattenExceptionMessages(ex);
        if (message.Contains("HONUA_MOBILE_", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("base url", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("api key", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryConfiguration;
        }

        if (message.Contains("conflict", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("precondition", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryConflict;
        }

        if (message.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("RemoteCertificate", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("TLS", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryTransport;
        }

        if (message.Contains("invalid offline payload", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("offline operation", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryEditQueue;
        }

        return phaseName switch
        {
            "online-download" => FailureCategoryPackage,
            "offline-edit" => FailureCategoryEditQueue,
            "reconnect-sync" => FailureCategoryTransport,
            _ => FailureCategoryConfiguration,
        };
    }

    private static string FormatExceptionForEvidence(Exception ex)
    {
        var messages = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException)
        {
            messages.Add($"{current.GetType().Name}: {current.Message}");
        }

        return string.Join(" | ", messages);
    }

    private static string FlattenExceptionMessages(Exception ex)
    {
        var messages = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }

    private static string ClassifySyncFailureReason(string reason)
    {
        if (reason.Contains("conflict", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("precondition", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryConflict;
        }

        if (reason.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("connection", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("certificate", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("RemoteCertificate", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("transport", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryTransport;
        }

        if (reason.Contains("invalid offline payload", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("unsupported protocol", StringComparison.OrdinalIgnoreCase) ||
            reason.Contains("operation", StringComparison.OrdinalIgnoreCase))
        {
            return FailureCategoryEditQueue;
        }

        return FailureCategoryTransport;
    }

    private static IReadOnlyDictionary<string, string> FailureCategories()
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FailureCategoryConfiguration] = "Fixture URLs, credentials, package ids, source ids, or run flags are missing or inconsistent.",
            [FailureCategoryPackage] = "The cloud/staging package or replica fixture cannot be created, downloaded, or decoded.",
            [FailureCategoryLocalCache] = "The mobile GeoPackage cache could not persist features, cursors, or queued operations.",
            [FailureCategoryEditQueue] = "A planned offline operation cannot be serialized, queued, claimed, or uploaded as a valid edit.",
            [FailureCategoryTransport] = "Network transport, TLS/certificate validation, authentication, timeout, or server availability prevented an operation.",
            [FailureCategoryConflict] = "Server state rejected an offline edit because the base sync token or feature version conflicted.",
        };

    private static OfflineEditOperation CreateFeatureOperation(
        AcceptanceHarnessConfiguration config,
        string operationId,
        string kind,
        OfflineOperationType operationType,
        int layerId,
        int priority,
        JsonElement? feature = null,
        IReadOnlyList<long>? deleteObjectIds = null,
        IReadOnlyDictionary<string, string>? extraMetadata = null)
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["workflow"] = WorkflowName,
            ["operationKind"] = kind,
            ["fixtureAssumption"] = "honua-server#895 provides FeatureServer replica and applyEdits endpoints",
        };
        if (extraMetadata is not null)
        {
            foreach (var item in extraMetadata)
            {
                metadata[item.Key] = item.Value;
            }
        }

        return new OfflineEditOperation
        {
            OperationId = operationId,
            LayerKey = $"sdk-package:{config.PackageId}:{layerId.ToString(CultureInfo.InvariantCulture)}",
            TargetCollection = config.ServiceId,
            OperationType = operationType,
            CreatedAtUtc = FixedOperationTime.AddMinutes(priority - 1),
            Priority = priority,
            PayloadJson = JsonSerializer.Serialize(new OfflineOperationPayload
            {
                PackageId = config.PackageId,
                SourceId = layerId.ToString(),
                BaseSyncToken = $"servergen:{config.ServiceId}",
                Protocol = "FeatureServer",
                ServiceId = config.ServiceId,
                LayerId = layerId,
                Feature = feature,
                DeleteObjectIds = deleteObjectIds,
                Metadata = metadata,
            }, JsonOptions),
        };
    }

    private static OfflineEditOperation CreateFieldDayOperation(AcceptanceHarnessConfiguration config, int index)
    {
        var objectId = 10_000 + index;
        var feature = JsonSerializer.SerializeToElement(new
        {
            attributes = new
            {
                objectid = objectId,
                name = $"Field Day Asset {index:D4}",
                status = "created-offline",
                honua_acceptance_run = config.RunId,
            },
            geometry = new
            {
                x = -157.8 + index * 0.000001,
                y = 21.3 + index * 0.000001,
            },
        }, JsonOptions);

        return CreateFeatureOperation(
            config,
            $"op-field-day-{index:D4}",
            "field-day-create",
            OfflineOperationType.Add,
            config.LayerIds[0],
            priority: index + 1,
            feature: feature,
            extraMetadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["dataset"] = "field-day-scale-budget",
                ["sequence"] = index.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static async Task<IReadOnlyList<SyncQueueRow>> ReadSyncQueueRowsAsync(string databasePath)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT operation_id, status, attempt_count, last_error
            FROM honua_sync_queue
            ORDER BY operation_id;
            """;

        var rows = new List<SyncQueueRow>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            rows.Add(new SyncQueueRow(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return rows;
    }

    private sealed record SyncQueueRow(
        string OperationId,
        string Status,
        int AttemptCount,
        string? LastError);

    private static OfflinePackageManifest CreateManifest(AcceptanceHarnessConfiguration config)
        => new()
        {
            PackageId = config.PackageId,
            DisplayName = WorkflowName,
            Version = "1",
            Sources = config.LayerIds
                .Select(layerId => new OfflineSourceDescriptor
                {
                    SourceId = layerId.ToString(CultureInfo.InvariantCulture),
                    Source = new SourceDescriptor
                    {
                        Id = $"{config.ServiceId}-{layerId}",
                        Protocol = FeatureProtocolIds.GeoServicesFeatureService,
                        Locator = new SourceLocator { ServiceId = config.ServiceId, LayerId = layerId },
                    },
                })
                .ToArray(),
        };

    private static async Task<string> WriteEvidenceAsync(DisconnectedFieldWorkflowEvidence evidence)
    {
        Directory.CreateDirectory(evidence.ArtifactDirectory);
        var path = EvidencePath(evidence);
        await using var stream = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(stream, evidence, JsonOptions);
        return path;
    }

    private static string EvidencePath(DisconnectedFieldWorkflowEvidence evidence)
        => Path.Combine(evidence.ArtifactDirectory, $"{evidence.RunId}.evidence.json");

    private sealed record AcceptanceHarnessResult(
        DisconnectedFieldWorkflowEvidence Evidence,
        string EvidencePath);

    private sealed class AcceptanceWorkflowPlan
    {
        public required IReadOnlyList<string> Sequence { get; init; }

        public required IReadOnlyList<PlannedAcceptanceOperation> Operations { get; init; }

        public required IReadOnlyList<AcceptanceScenarioEvidence> ScenarioCoverage { get; init; }

        public IReadOnlyList<PlannedAcceptanceOperation> SyncableOperations
            => Operations.Where(operation => operation.IsSyncable).ToArray();

        public static AcceptanceWorkflowPlan Create(AcceptanceHarnessConfiguration config, AcceptanceRows? rows = null)
        {
            rows ??= new AcceptanceRows("loopback", 1, 3);
            var layerId = config.LayerIds[0];
            var sourceId = layerId.ToString();
            var mediaOperation = new PlannedAcceptanceOperation
            {
                OperationId = "op-acceptance-media-001",
                Kind = "attachment-metadata",
                SourceId = sourceId,
                TargetId = $"globalid:{rows.Prefix}-create",
                Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["fileName"] = "offline-pump-photo.jpg",
                    ["contentType"] = "image/jpeg",
                    ["contentHash"] = "sha256:acceptance-photo-placeholder",
                    ["captureUtc"] = FixedOperationTime.AddMinutes(3).ToString("O"),
                    ["relationship"] = "field-evidence",
                },
            };

            var createFeature = rows.Feature("create", "in_progress", rows.ResultMarker);
            var updateFeature = rows.Feature("update", "resolved", rows.ResultMarker, rows.UpdateId);

            var createOperation = CreateFeatureOperation(
                config,
                "op-acceptance-add-001",
                "feature-create",
                OfflineOperationType.Add,
                layerId,
                priority: 1,
                feature: JsonSerializer.SerializeToElement(new { createFeature.Attributes, createFeature.Geometry }, JsonOptions),
                extraMetadata: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["mediaOperationId"] = mediaOperation.OperationId,
                    ["mediaFileName"] = mediaOperation.Metadata["fileName"],
                    ["mediaContentType"] = mediaOperation.Metadata["contentType"],
                    ["mediaContentHash"] = mediaOperation.Metadata["contentHash"],
                });
            var updateOperation = CreateFeatureOperation(
                config,
                "op-acceptance-update-001",
                "feature-update",
                OfflineOperationType.Update,
                layerId,
                priority: 2,
                feature: JsonSerializer.SerializeToElement(new { updateFeature.Attributes, updateFeature.Geometry }, JsonOptions));
            var deleteOperation = CreateFeatureOperation(
                config,
                "op-acceptance-delete-001",
                "feature-delete",
                OfflineOperationType.Delete,
                layerId,
                priority: 3,
                deleteObjectIds: [rows.DeleteId]);

            return new AcceptanceWorkflowPlan
            {
                Sequence = ["online-download", "offline-edit", "reconnect-sync", "verify"],
                ScenarioCoverage = CreateScenarioCoverage(),
                Operations =
                [
                    new PlannedAcceptanceOperation
                    {
                        OperationId = createOperation.OperationId,
                        Kind = "feature-create",
                        OperationType = createOperation.OperationType,
                        SourceId = sourceId,
                        TargetId = $"globalid:{rows.Prefix}-create",
                        SyncOperation = createOperation,
                        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["status"] = "in_progress",
                            ["mediaOperationId"] = mediaOperation.OperationId,
                        },
                    },
                    new PlannedAcceptanceOperation
                    {
                        OperationId = updateOperation.OperationId,
                        Kind = "feature-update",
                        OperationType = updateOperation.OperationType,
                        SourceId = sourceId,
                        TargetId = $"objectid:{rows.UpdateId}",
                        SyncOperation = updateOperation,
                        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["status"] = "resolved",
                        },
                    },
                    new PlannedAcceptanceOperation
                    {
                        OperationId = deleteOperation.OperationId,
                        Kind = "feature-delete",
                        OperationType = deleteOperation.OperationType,
                        SourceId = sourceId,
                        TargetId = $"objectid:{rows.DeleteId}",
                        SyncOperation = deleteOperation,
                        Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["deleteObjectIds"] = rows.DeleteId.ToString(CultureInfo.InvariantCulture),
                        },
                    },
                    mediaOperation,
                ],
            };
        }

        private static IReadOnlyList<AcceptanceScenarioEvidence> CreateScenarioCoverage()
            =>
            [
                new AcceptanceScenarioEvidence
                {
                    Id = "offline-create-sync",
                    AutomationLevel = "service",
                    Steps = ["queue-create", "reconnect-sync", "verify-server"],
                    Artifacts = ["sync-state", "geopackage-state", "server-apply-edits"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "offline-edit-delete-sync",
                    AutomationLevel = "loopback-server",
                    Steps = ["queue-update", "queue-delete", "reconnect-sync", "verify-server"],
                    Artifacts = ["sync-state", "geopackage-state", "server-apply-edits"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "conflict-manual-review",
                    AutomationLevel = "service",
                    Steps = ["queue-conflicting-edit", "sync", "verify-manual-review"],
                    Artifacts = ["sync-queue-state", "failure-category"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "attachment-round-trip",
                    AutomationLevel = "service",
                    Steps = ["capture-media", "queue-metadata", "push-attachment", "pull-attachment"],
                    Artifacts = ["attachment-metadata", "local-media-path"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "form-rules-repeat-sections",
                    AutomationLevel = "service",
                    Steps = ["apply-defaults", "calculate-values", "validate-repeat", "queue-record"],
                    Artifacts = ["form-validation-state", "offline-operation-payload"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "bad-network-retry",
                    AutomationLevel = "service",
                    Steps = ["sync-temporary-failure", "persist-retry", "sync-success"],
                    Artifacts = ["sync-queue-state", "retry-attempt-count"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "restart-durability",
                    AutomationLevel = "service",
                    Steps = ["queue-offline-change", "restart-store", "resume-sync"],
                    Artifacts = ["geopackage-state", "sync-queue-state"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "field-day-scale-budget",
                    AutomationLevel = "service",
                    Steps = ["queue-large-dataset", "sync-large-dataset", "assert-budget"],
                    Artifacts = ["operation-count", "elapsed-milliseconds"],
                },
                new AcceptanceScenarioEvidence
                {
                    Id = "appium-field-workflow-smoke",
                    AutomationLevel = "gated-device",
                    Steps = ["launch", "configure-server", "download-project", "create-record", "sync"],
                    Artifacts = ["device-run-json", "appium-log", "sync-state"],
                    Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["skipGate"] = "HONUA_MOBILE_APPIUM_SMOKE",
                        ["skipReason"] = "Device/Appium smoke is gated because it needs a simulator or device plus live server credentials.",
                    },
                },
            ];
    }

    private sealed class PlannedAcceptanceOperation
    {
        public required string OperationId { get; init; }

        public required string Kind { get; init; }

        public OfflineOperationType? OperationType { get; init; }

        public required string SourceId { get; init; }

        public required string TargetId { get; init; }

        public required Dictionary<string, string> Metadata { get; init; }

        public OfflineEditOperation? SyncOperation { get; init; }

        public bool IsSyncable => SyncOperation is not null;

        public PlannedOperationEvidence ToEvidence()
            => new()
            {
                OperationId = OperationId,
                Kind = Kind,
                OperationType = OperationType?.ToString(),
                SourceId = SourceId,
                TargetId = TargetId,
                IsSyncable = IsSyncable,
                Metadata = new Dictionary<string, string>(Metadata, StringComparer.Ordinal),
            };
    }

    private sealed class PlannedOperationEvidence
    {
        public required string OperationId { get; init; }

        public required string Kind { get; init; }

        public string? OperationType { get; init; }

        public required string SourceId { get; init; }

        public required string TargetId { get; init; }

        public required bool IsSyncable { get; init; }

        public required Dictionary<string, string> Metadata { get; init; }
    }

    private sealed class AcceptanceScenarioEvidence
    {
        public required string Id { get; init; }

        public required string AutomationLevel { get; init; }

        public required IReadOnlyList<string> Steps { get; init; }

        public required IReadOnlyList<string> Artifacts { get; init; }

        public Dictionary<string, string> Metadata { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class SyncRunFailedException : Exception
    {
        private SyncRunFailedException(string message, string failureCategory)
            : base(message)
        {
            FailureCategory = failureCategory;
        }

        public string FailureCategory { get; }

        public static SyncRunFailedException FromResult(SyncRunResult result)
        {
            var reason = result.Failures.FirstOrDefault()?.Reason
                ?? $"Expected all planned operations to sync; loaded={result.Loaded}, succeeded={result.Succeeded}, failed={result.Failed}.";
            return new SyncRunFailedException(reason, ClassifySyncFailureReason(reason));
        }
    }

    private sealed class ConflictFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        private readonly string _message;

        public ConflictFeatureClient(string message)
        {
            _message = message;
        }

        public string ProviderName => "conflict-stub";

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureEditResponse
            {
                ProviderName = ProviderName,
                UpdateResults =
                [
                    new FeatureEditResult
                    {
                        Succeeded = false,
                        Error = new FeatureEditError { Code = 409, Message = _message },
                    },
                ],
            });
    }

    private sealed class RetryThenSuccessFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        private readonly string _firstFailureMessage;
        private int _calls;

        public RetryThenSuccessFeatureClient(string firstFailureMessage)
        {
            _firstFailureMessage = firstFailureMessage;
        }

        public string ProviderName => "retry-stub";

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                throw new HttpRequestException(_firstFailureMessage);
            }

            return Task.FromResult(new FeatureEditResponse
            {
                ProviderName = ProviderName,
                AddResults = [new FeatureEditResult { Succeeded = true, ObjectId = 9001 }],
            });
        }
    }

    private sealed class AlwaysSuccessFeatureClient : IHonuaFeatureQueryClient, IHonuaFeatureEditClient
    {
        public string ProviderName => "success-stub";

        public FeatureEditCapabilities EditCapabilities => new() { SupportsAdds = true, SupportsUpdates = true, SupportsDeletes = true };

        public Task<FeatureQueryResult> QueryAsync(FeatureQueryRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureQueryResult { Features = [] });

        public async IAsyncEnumerable<FeatureQueryResult> QueryPagesAsync(
            FeatureQueryRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return new FeatureQueryResult { Features = [] };
            await Task.CompletedTask;
        }

        public Task<FeatureEditResponse> ApplyEditsAsync(FeatureEditRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new FeatureEditResponse
            {
                ProviderName = ProviderName,
                AddResults = [new FeatureEditResult { Succeeded = true, ObjectId = 1 }],
            });
    }

    internal sealed record AcceptanceHarnessConfiguration
    {
        public required Uri BaseUri { get; init; }

        public required string ServiceId { get; init; }

        public required int[] LayerIds { get; init; }

        public required string PackageId { get; init; }

        public required string RunId { get; init; }

        public required string DatabasePath { get; init; }

        public required string ArtifactDirectory { get; init; }

        public string ReplicaName => $"honua-mobile-acceptance-{RunId}";

        public string[] SourceIds => LayerIds.Select(layerId => layerId.ToString()).ToArray();

        public string? ApiKey { get; init; }

        public string? BearerToken { get; init; }

        public bool VerifyCloudReadback { get; init; } = true;

        public static AcceptanceHarnessConfiguration Loopback(Uri baseUri, string artifactDirectory)
            => new()
            {
                BaseUri = baseUri,
                ServiceId = DefaultServiceId,
                LayerIds = [0],
                PackageId = DefaultPackageId,
                RunId = "loopback-disconnected-field-workflow",
                DatabasePath = Path.Combine(artifactDirectory, "loopback-field-workflow.gpkg"),
                ArtifactDirectory = artifactDirectory,
            };

        public static AcceptanceHarnessConfiguration? TryLoadCloudFromEnvironment()
        {
            var enabled = Environment.GetEnvironmentVariable("HONUA_MOBILE_CLOUD_ACCEPTANCE");
            if (!string.Equals(enabled, "1", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var baseUrl = RequireEnvironment("HONUA_MOBILE_CLOUD_BASE_URL");
            var serviceId = RequireEnvironment("HONUA_MOBILE_CLOUD_SERVICE_ID");
            var layerIds = ParseLayerIds(RequireEnvironment("HONUA_MOBILE_CLOUD_LAYER_IDS"));
            var artifactDirectory = Environment.GetEnvironmentVariable("HONUA_MOBILE_ACCEPTANCE_EVIDENCE_DIR")
                ?? Path.Combine(Path.GetTempPath(), "honua-mobile-acceptance-evidence");
            var runId = CloudRunId(Environment.GetEnvironmentVariable("HONUA_MOBILE_ACCEPTANCE_RUN_ID"));

            return new AcceptanceHarnessConfiguration
            {
                BaseUri = new Uri(baseUrl),
                ServiceId = serviceId,
                LayerIds = layerIds,
                PackageId = Environment.GetEnvironmentVariable("HONUA_MOBILE_ACCEPTANCE_PACKAGE_ID") ?? DefaultPackageId,
                RunId = runId,
                DatabasePath = Environment.GetEnvironmentVariable("HONUA_MOBILE_ACCEPTANCE_DATABASE_PATH")
                    ?? Path.Combine(artifactDirectory, $"{runId}.gpkg"),
                ArtifactDirectory = artifactDirectory,
                ApiKey = Environment.GetEnvironmentVariable("HONUA_MOBILE_CLOUD_API_KEY"),
                BearerToken = Environment.GetEnvironmentVariable("HONUA_MOBILE_CLOUD_BEARER_TOKEN"),
                VerifyCloudReadback = ReadBoolean(Environment.GetEnvironmentVariable("HONUA_MOBILE_CLOUD_VERIFY_READBACK"), defaultValue: true),
            };
        }

        public static string CloudRunId(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return $"cloud-disconnected-field-workflow-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
            }

            if (value is "." or ".." || value.Any(c => char.IsControl(c) || "/\\<>:\"|?*".Contains(c)))
            {
                throw new InvalidOperationException("HONUA_MOBILE_ACCEPTANCE_RUN_ID must be a portable filename component.");
            }

            return value;
        }

        private static string RequireEnvironment(string name)
            => Environment.GetEnvironmentVariable(name)
               ?? throw new InvalidOperationException($"{name} is required when HONUA_MOBILE_CLOUD_ACCEPTANCE is enabled.");

        private static int[] ParseLayerIds(string value)
        {
            var layerIds = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(int.Parse)
                .ToArray();

            if (layerIds.Length == 0)
            {
                throw new InvalidOperationException("HONUA_MOBILE_CLOUD_LAYER_IDS must include at least one layer id.");
            }

            return layerIds;
        }

        private static bool ReadBoolean(string? value, bool defaultValue)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return defaultValue;
            }

            if (string.Equals(value, "1", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (string.Equals(value, "0", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "false", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(value, "no", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            throw new InvalidOperationException("HONUA_MOBILE_CLOUD_VERIFY_READBACK must be 1, true, yes, 0, false, or no.");
        }
    }

    private sealed class DisconnectedFieldWorkflowEvidence
    {
        public string SchemaVersion { get; init; } = DisconnectedFieldWorkflowAcceptanceTests.SchemaVersion;

        public string WorkflowName { get; init; } = DisconnectedFieldWorkflowAcceptanceTests.WorkflowName;

        public required string RunId { get; init; }

        public required string ArtifactDirectory { get; init; }

        public required string Status { get; set; }

        public required DateTimeOffset StartedAtUtc { get; init; }

        public DateTimeOffset? CompletedAtUtc { get; set; }

        public required string PackageId { get; init; }

        public required string ServiceId { get; init; }

        public required List<string> SourceIds { get; init; }

        public List<string> OperationIds { get; } = [];

        public Dictionary<string, string> CursorState { get; } = new(StringComparer.Ordinal);

        public List<AcceptancePhaseEvidence> Phases { get; } = [];

        public AcceptanceFinalStateEvidence FinalState { get; } = new();

        public List<PlannedOperationEvidence> PlannedOperations { get; } = [];

        public List<AcceptanceScenarioEvidence> ScenarioCoverage { get; } = [];

        public IReadOnlyDictionary<string, string> FailureCategories { get; init; } =
            DisconnectedFieldWorkflowAcceptanceTests.FailureCategories();

        public static DisconnectedFieldWorkflowEvidence Started(AcceptanceHarnessConfiguration config, AcceptanceWorkflowPlan? plan = null)
        {
            var evidence = new DisconnectedFieldWorkflowEvidence
            {
                RunId = config.RunId,
                ArtifactDirectory = config.ArtifactDirectory,
                Status = "running",
                StartedAtUtc = DateTimeOffset.UtcNow,
                PackageId = config.PackageId,
                ServiceId = config.ServiceId,
                SourceIds = config.SourceIds.ToList(),
            };
            if (plan is not null)
            {
                evidence.RecordPlan(plan);
            }
            evidence.FinalState.GeoPackagePath = config.DatabasePath;
            return evidence;
        }

        public void RecordPlan(AcceptanceWorkflowPlan plan)
        {
            OperationIds.AddRange(plan.Operations.Select(operation => operation.OperationId));
            PlannedOperations.AddRange(plan.Operations.Select(operation => operation.ToEvidence()));
            ScenarioCoverage.AddRange(plan.ScenarioCoverage);
        }

        public static DisconnectedFieldWorkflowEvidence Skipped(string artifactDirectory, string reason)
        {
            var evidence = new DisconnectedFieldWorkflowEvidence
            {
                RunId = "cloud-disconnected-field-workflow-skipped",
                ArtifactDirectory = artifactDirectory,
                Status = "skipped",
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                PackageId = DefaultPackageId,
                ServiceId = DefaultServiceId,
                SourceIds = ["0"],
            };
            evidence.Phases.Add(new AcceptancePhaseEvidence
            {
                Name = "cloud-fixture-gate",
                Status = "skipped",
                StartedAtUtc = evidence.StartedAtUtc,
                CompletedAtUtc = evidence.CompletedAtUtc,
                Details = { ["reason"] = reason },
            });
            return evidence;
        }

        public static DisconnectedFieldWorkflowEvidence FailedCloudGate(string artifactDirectory, Exception ex)
        {
            var evidence = new DisconnectedFieldWorkflowEvidence
            {
                RunId = "cloud-disconnected-field-workflow-configuration-failed",
                ArtifactDirectory = artifactDirectory,
                Status = "failed",
                StartedAtUtc = DateTimeOffset.UtcNow,
                CompletedAtUtc = DateTimeOffset.UtcNow,
                PackageId = DefaultPackageId,
                ServiceId = DefaultServiceId,
                SourceIds = ["0"],
            };
            evidence.Phases.Add(new AcceptancePhaseEvidence
            {
                Name = "cloud-fixture-gate",
                Status = "failed",
                StartedAtUtc = evidence.StartedAtUtc,
                CompletedAtUtc = evidence.CompletedAtUtc,
                Details =
                {
                    ["error"] = FormatExceptionForEvidence(ex),
                    ["failureCategory"] = ClassifyFailure(ex, "cloud-fixture-gate"),
                },
            });
            return evidence;
        }
    }

    private sealed class AcceptancePhaseEvidence
    {
        public required string Name { get; init; }

        public required string Status { get; set; }

        public required DateTimeOffset StartedAtUtc { get; init; }

        public DateTimeOffset? CompletedAtUtc { get; set; }

        public Dictionary<string, string> Details { get; init; } = new(StringComparer.Ordinal);
    }

    private sealed class AcceptanceFinalStateEvidence
    {
        public string? GeoPackagePath { get; set; }

        public int LocalFeatureCount { get; set; }

        public int PendingOperationCountBeforeReconnect { get; set; }

        public int PendingOperationCount { get; set; }

        public int ManualReviewCount { get; set; }

        public int RetryOperationCount { get; set; }

        public int AttachmentRoundTripCount { get; set; }

        public int FormRepeatEntryCount { get; set; }

        public int FieldDayOperationCount { get; set; }

        public long FieldDaySyncElapsedMilliseconds { get; set; }

        public int RunTaggedFeatureCountBeforeReconnect { get; set; }

        public bool DeleteTargetPresentBeforeReconnect { get; set; }

        public int RunTaggedFeatureCount { get; set; }

        public bool DeleteTargetPresent { get; set; }

        public string? LocalVerification { get; set; }

        public string? PreSyncCloudVerification { get; set; }

        public string? CloudVerification { get; set; }
    }

    internal sealed record AcceptanceRows(string Prefix, long UpdateId, long DeleteId)
    {
        public string ResultMarker => $"{Prefix}-result";

        public string GlobalId(string role) => $"{Prefix}-{role}";

        public long VerifyFeature(FeatureQueryResult records, string role, string status, string marker)
        {
            var feature = Assert.Single(records.Features, f => f.Attributes["globalid"].GetString() == GlobalId(role));
            Assert.Equal(status, feature.Attributes["status"].GetString());
            Assert.Equal(marker, feature.Attributes["notes"].GetString());
            return feature.Attributes["objectid"].GetInt64();
        }

        public void VerifyReadback(FeatureQueryResult records, bool afterReconnect)
        {
            Assert.Equal(2, records.Features.Count);
            if (afterReconnect)
            {
                Assert.Equal(UpdateId, VerifyFeature(records, "update", "resolved", ResultMarker));
                var createdId = VerifyFeature(records, "create", "in_progress", ResultMarker);
                Assert.NotEqual(UpdateId, createdId);
                Assert.NotEqual(DeleteId, createdId);
            }
            else
            {
                Assert.Equal(UpdateId, VerifyFeature(records, "update", "open", Prefix));
                Assert.Equal(DeleteId, VerifyFeature(records, "delete", "open", Prefix));
            }
        }

        public FeatureEditFeature Feature(string role, string status, string marker, long? objectId = null)
        {
            var attributes = new Dictionary<string, JsonElement>
            {
                ["globalid"] = JsonSerializer.SerializeToElement(GlobalId(role)),
                ["site_name"] = JsonSerializer.SerializeToElement("Offline Pump Acceptance"),
                ["status"] = JsonSerializer.SerializeToElement(status),
                ["priority"] = JsonSerializer.SerializeToElement("normal"),
                ["inspection_date"] = JsonSerializer.SerializeToElement(FixedOperationTime),
                ["sync_version"] = JsonSerializer.SerializeToElement(1),
                ["offline_action"] = JsonSerializer.SerializeToElement(role),
                ["notes"] = JsonSerializer.SerializeToElement(marker),
            };
            if (objectId.HasValue)
            {
                attributes["objectid"] = JsonSerializer.SerializeToElement(objectId.Value);
            }

            return new FeatureEditFeature
            {
                Attributes = attributes,
                Geometry = JsonSerializer.SerializeToElement(new { x = -158.01, y = 21.31, spatialReference = new { wkid = 4326 } }),
            };
        }
    }

    internal sealed class CloudFixtureRows(HonuaMobileClient client, AcceptanceHarnessConfiguration config)
    {
        private readonly FeatureSource _source = new() { ServiceId = config.ServiceId, LayerId = config.LayerIds[0] };
        public AcceptanceRows Rows { get; private set; } = new($"acceptance-{Guid.NewGuid():N}", 0, 0);
        public bool SetupAttempted { get; private set; }

        public async Task PrepareAsync()
        {
            // A reused GeoPackage can contain pending operations from another run.
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(config.DatabasePath))!);
            File.Open(config.DatabasePath, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();
            Assert.Empty((await QueryOwnedAsync()).Features);
            SetupAttempted = true;
            var result = await client.ApplyEditsAsync(new FeatureEditRequest
            {
                Source = _source,
                Adds = [Rows.Feature("update", "open", Rows.Prefix), Rows.Feature("delete", "open", Rows.Prefix)],
                ForceWrite = true,
            });
            Assert.True(result.Succeeded, JsonSerializer.Serialize(result, JsonOptions));
            Assert.Equal(2, result.AddResults.Count);
            var owned = await QueryOwnedAsync();
            Assert.Equal(2, owned.Features.Count);
            Rows = Rows with
            {
                UpdateId = Rows.VerifyFeature(owned, "update", "open", Rows.Prefix),
                DeleteId = Rows.VerifyFeature(owned, "delete", "open", Rows.Prefix),
            };
            Assert.NotEqual(Rows.UpdateId, Rows.DeleteId);
        }

        public async Task<(int RunTaggedFeatureCount, bool DeleteTargetPresent)> ReadbackAsync(bool afterReconnect)
        {
            var owned = await QueryOwnedAsync();
            Rows.VerifyReadback(owned, afterReconnect);
            var deleteTarget = await client.QueryAsync(new FeatureQueryRequest
            {
                Source = _source,
                Ids = [Rows.DeleteId],
                Fields = ["objectid"],
                IncludeGeometry = false,
            });
            return (owned.Features.Count(f => f.Attributes["notes"].GetString() == Rows.ResultMarker),
                deleteTarget.Features.Count > 0);
        }

        public async Task CleanupAsync()
        {
            var owned = await QueryOwnedAsync();
            var ids = owned.Features.Select(f => f.Attributes["objectid"].GetInt64()).ToArray();
            if (ids.Length > 0)
            {
                var result = await client.ApplyEditsAsync(new FeatureEditRequest { Source = _source, DeleteObjectIds = ids, ForceWrite = true });
                Assert.True(result.Succeeded, JsonSerializer.Serialize(result, JsonOptions));
                Assert.Equal(ids.Length, result.DeleteResults.Count);
                Assert.Empty((await QueryOwnedAsync()).Features);
            }
        }

        private async Task<FeatureQueryResult> QueryOwnedAsync()
        {
            var globalIds = new[] { Rows.GlobalId("update"), Rows.GlobalId("delete"), Rows.GlobalId("create") };
            var owned = await client.QueryAsync(new FeatureQueryRequest
            {
                Source = _source,
                Filter = $"globalid IN ('{string.Join("','", globalIds)}')",
                Fields = ["objectid", "globalid", "status", "notes"],
                IncludeGeometry = false,
                Limit = 10,
            });
            Assert.All(owned.Features, f => Assert.Contains(f.Attributes["globalid"].GetString(), globalIds));
            return owned;
        }
    }

    private static HonuaMobileClient CreateMobileClient(AcceptanceHarnessConfiguration config)
    {
        return new HonuaMobileClient(
            new HonuaMobileClientOptions
            {
                BaseUri = config.BaseUri,
                ApiKey = config.ApiKey,
                BearerToken = config.BearerToken,
                AllowInsecureTransportForDevelopment = config.BaseUri.IsLoopback && config.BaseUri.Scheme == Uri.UriSchemeHttp,
                PreferGrpcForFeatureQueries = false,
                PreferGrpcForFeatureEdits = false,
            });
    }
}
