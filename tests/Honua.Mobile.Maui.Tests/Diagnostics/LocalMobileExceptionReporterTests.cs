using Honua.Mobile.Maui;
using Honua.Mobile.Maui.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Mobile.Maui.Tests.Diagnostics;

public sealed class LocalMobileExceptionReporterTests
{
    [Fact]
    public async Task DisabledRegistration_UsesNoOpReporterAndDoesNotCreateQueue()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            using var provider = new ServiceCollection()
                .AddHonuaMobileExceptionReporting(new MobileExceptionReportingOptions
                {
                    Mode = MobileExceptionReportingMode.Disabled,
                    QueueDirectory = queueDirectory,
                })
                .BuildServiceProvider();

            var reporter = provider.GetRequiredService<IMobileExceptionReporter>();

            await reporter.ReportAsync(new InvalidOperationException("boom"));

            Assert.IsType<NoOpMobileExceptionReporter>(reporter);
            Assert.False(Directory.Exists(queueDirectory));
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    [Fact]
    public void LocalRegistration_WiresReporterQueueAndExceptionHooks()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            using var provider = new ServiceCollection()
                .AddLogging()
                .AddHonuaMobileExceptionReporting(new MobileExceptionReportingOptions
                {
                    Mode = MobileExceptionReportingMode.LocalOnly,
                    QueueDirectory = queueDirectory,
                })
                .BuildServiceProvider();

            Assert.IsType<LocalMobileExceptionReporter>(provider.GetRequiredService<IMobileExceptionReporter>());
            Assert.IsType<FileMobileExceptionReportQueue>(provider.GetRequiredService<IMobileExceptionReportQueue>());
            Assert.NotNull(provider.GetRequiredService<MobileExceptionReportingExceptionHooks>());
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    [Fact]
    public void LocalRegistration_OverridesExistingReporterRegistration()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            using var provider = new ServiceCollection()
                .AddSingleton<IMobileExceptionReporter, PreRegisteredExceptionReporter>()
                .AddHonuaMobileExceptionReporting(new MobileExceptionReportingOptions
                {
                    Mode = MobileExceptionReportingMode.LocalOnly,
                    QueueDirectory = queueDirectory,
                })
                .BuildServiceProvider();

            Assert.IsType<LocalMobileExceptionReporter>(provider.GetRequiredService<IMobileExceptionReporter>());
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    [Fact]
    public async Task ReportAsync_QueuesSanitizedReport()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            var options = new MobileExceptionReportingOptions
            {
                Mode = MobileExceptionReportingMode.LocalOnly,
                QueueDirectory = queueDirectory,
                Metadata = new MobileExceptionReportMetadata
                {
                    AppId = "honua.field",
                    AppVersion = "1.2.3",
                    BuildNumber = "456",
                    CommitSha = "abc123",
                    Branch = "codex/mobile-exception-reporting",
                    EnvironmentName = "beta",
                    Platform = "android",
                    OsVersion = "15",
                    DeviceClass = "phone",
                },
            };
            var queue = new FileMobileExceptionReportQueue(options);
            var reporter = new LocalMobileExceptionReporter(queue, options);

            await reporter.ReportAsync(
                new InvalidOperationException("failed token=raw-token at https://user:pass@example.test/sync?api_key=secret"),
                new MobileExceptionReportContext
                {
                    Source = "offline-sync",
                    Operation = "delta-upload",
                    CorrelationId = "corr-123",
                    Properties = new Dictionary<string, object?>
                    {
                        ["apiKey"] = "test-api-key",
                        ["latitude"] = 21.3069,
                        ["formPayload"] = "{\"owner\":\"Kai\"}",
                        ["layer"] = "hydrants",
                    },
                });

            var report = Assert.Single(await ReadReportsAsync(queue));

            Assert.Equal("offline-sync", report.Source);
            Assert.Equal("delta-upload", report.Operation);
            Assert.Equal("corr-123", report.CorrelationId);
            Assert.Equal("honua.field", report.Metadata.AppId);
            Assert.DoesNotContain("raw-token", report.Message);
            Assert.DoesNotContain("user:pass", report.Message);
            Assert.DoesNotContain("secret", report.Message);
            Assert.Equal(MobileExceptionRedactor.RedactedValue, report.Context["apiKey"]);
            Assert.Equal(MobileExceptionRedactor.PreciseLocationRedactedValue, report.Context["latitude"]);
            Assert.Equal(MobileExceptionRedactor.FormPayloadRedactedValue, report.Context["formPayload"]);
            Assert.Equal("hydrants", report.Context["layer"]);
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    [Fact]
    public async Task ReportAsync_DeduplicatesSameExceptionWithinWindow()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            var options = new MobileExceptionReportingOptions
            {
                Mode = MobileExceptionReportingMode.LocalOnly,
                QueueDirectory = queueDirectory,
                DuplicateWindow = TimeSpan.FromMinutes(10),
            };
            var queue = new FileMobileExceptionReportQueue(options);
            var reporter = new LocalMobileExceptionReporter(queue, options);
            var exception = new InvalidOperationException("same failure");
            var context = new MobileExceptionReportContext { Source = "auth-refresh" };

            await reporter.ReportAsync(exception, context);
            await reporter.ReportAsync(exception, context);

            Assert.Single(await ReadReportsAsync(queue));
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    [Fact]
    public async Task ReportAsync_DoesNotDeduplicateWhenInitialQueueWriteFails()
    {
        var options = new MobileExceptionReportingOptions
        {
            Mode = MobileExceptionReportingMode.LocalOnly,
            DuplicateWindow = TimeSpan.FromMinutes(10),
        };
        var queue = new FailingOnceExceptionReportQueue();
        var reporter = new LocalMobileExceptionReporter(queue, options);
        var exception = new InvalidOperationException("same failure");
        var context = new MobileExceptionReportContext { Source = "auth-refresh" };

        await reporter.ReportAsync(exception, context);
        await reporter.ReportAsync(exception, context);

        Assert.Single(queue.Reports);
    }

    [Fact]
    public async Task ReportAsync_ConcurrentIdenticalExceptions_DeduplicatesAtomically()
    {
        var options = new MobileExceptionReportingOptions
        {
            Mode = MobileExceptionReportingMode.LocalOnly,
            DuplicateWindow = TimeSpan.FromMinutes(10),
        };
        var queue = new BlockingExceptionReportQueue();
        var reporter = new LocalMobileExceptionReporter(queue, options);
        var exception = new InvalidOperationException("concurrent failure");
        var context = new MobileExceptionReportContext { Source = "sync-worker" };

        var firstTask = Task.Run(() => reporter.ReportAsync(exception, context));
        await queue.WaitUntilFirstEnqueueStartedAsync();

        var concurrentTasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => reporter.ReportAsync(exception, context)))
            .ToArray();

        await Task.WhenAll(concurrentTasks).WaitAsync(TimeSpan.FromSeconds(5));

        queue.ReleaseFirstEnqueue();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, queue.EnqueueCallCount);
        Assert.Single(queue.Reports);
    }

    [Fact]
    public async Task ReportAsync_WhenInFlightEnqueueFails_ReleasesReservationForRetry()
    {
        var options = new MobileExceptionReportingOptions
        {
            Mode = MobileExceptionReportingMode.LocalOnly,
            DuplicateWindow = TimeSpan.FromMinutes(10),
        };
        var queue = new BlockingExceptionReportQueue(failFirstEnqueue: true);
        var reporter = new LocalMobileExceptionReporter(queue, options);
        var exception = new InvalidOperationException("transient disk error");
        var context = new MobileExceptionReportContext { Source = "sync-worker" };

        var firstTask = Task.Run(() => reporter.ReportAsync(exception, context));
        await queue.WaitUntilFirstEnqueueStartedAsync();

        // While the first attempt is in flight, a concurrent duplicate is suppressed.
        await reporter.ReportAsync(exception, context);
        Assert.Equal(1, queue.EnqueueCallCount);

        queue.ReleaseFirstEnqueue();
        await firstTask.WaitAsync(TimeSpan.FromSeconds(5));

        // After the first attempt fails with IOException, the reservation is released so a retry succeeds.
        await reporter.ReportAsync(exception, context);
        Assert.Equal(2, queue.EnqueueCallCount);
        Assert.Single(queue.Reports);
    }

    [Fact]
    public async Task ExceptionHooks_TerminatingUnhandledExceptionWaitsForReportToQueue()
    {
        var reporter = new BlockingExceptionReporter();
        var hooks = new MobileExceptionReportingExceptionHooks(reporter);
        var exception = new InvalidOperationException("fatal");

        var invokeTask = Task.Run(() => InvokeUnhandledExceptionHook(hooks, exception, isTerminating: true));

        await reporter.WaitUntilCalledAsync();
        Assert.False(invokeTask.IsCompleted);

        reporter.AllowReportToComplete();
        await invokeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("AppDomain.UnhandledException", reporter.Context?.Source);
        Assert.Equal(MobileExceptionSeverity.Critical, reporter.Context?.Severity);
        Assert.True((bool?)reporter.Context?.Properties["isTerminating"]);
    }

    [Fact]
    public async Task ExceptionHooks_NonTerminatingUnhandledExceptionReturnsWhileReportQueuesInBackground()
    {
        var reporter = new BlockingExceptionReporter();
        var hooks = new MobileExceptionReportingExceptionHooks(reporter);
        var exception = new InvalidOperationException("nonfatal");

        InvokeUnhandledExceptionHook(hooks, exception, isTerminating: false);

        await reporter.WaitUntilCalledAsync();
        Assert.Equal("AppDomain.UnhandledException", reporter.Context?.Source);
        Assert.Equal(MobileExceptionSeverity.Error, reporter.Context?.Severity);

        reporter.AllowReportToComplete();
    }

    [Fact]
    public async Task FileMobileExceptionReportQueue_WritesAtomicallyAndLeavesNoTempFiles()
    {
        var queueDirectory = CreateQueueDirectoryPath();
        try
        {
            var queue = new FileMobileExceptionReportQueue(new MobileExceptionReportingOptions
            {
                Mode = MobileExceptionReportingMode.LocalOnly,
                QueueDirectory = queueDirectory,
                MaxQueuedReports = 50,
            });

            var writeTasks = Enumerable.Range(0, 12)
                .Select(i => queue.EnqueueAsync(new MobileExceptionReport
                {
                    Id = $"atomic-{i:D2}",
                    OccurredAtUtc = DateTimeOffset.UtcNow.AddMilliseconds(i),
                    Source = "unit-test",
                    ExceptionType = typeof(InvalidOperationException).FullName!,
                    Message = $"report-{i}",
                    Fingerprint = $"fp-{i}",
                }))
                .ToArray();

            var readTask = Task.Run(async () =>
            {
                for (var round = 0; round < 5; round++)
                {
                    await foreach (var _ in queue.ReadPendingAsync())
                    {
                    }
                }
            });

            await Task.WhenAll(writeTasks);
            await readTask;

            var reports = await ReadReportsAsync(queue);
            Assert.Equal(12, reports.Count);
            Assert.Empty(Directory.EnumerateFiles(queueDirectory, "*.tmp"));
        }
        finally
        {
            DeleteDirectory(queueDirectory);
        }
    }

    private static async Task<List<MobileExceptionReport>> ReadReportsAsync(IMobileExceptionReportQueue queue)
    {
        var reports = new List<MobileExceptionReport>();
        await foreach (var queued in queue.ReadPendingAsync())
        {
            reports.Add(queued.Report);
        }

        return reports;
    }

    private static string CreateQueueDirectoryPath()
    {
        return Path.Combine(Path.GetTempPath(), $"honua-mobile-exception-tests-{Guid.NewGuid():N}");
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private static void InvokeUnhandledExceptionHook(
        MobileExceptionReportingExceptionHooks hooks,
        Exception exception,
        bool isTerminating)
    {
        var handler = typeof(MobileExceptionReportingExceptionHooks).GetMethod(
            "OnUnhandledException",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        Assert.NotNull(handler);
        handler.Invoke(hooks, [hooks, new UnhandledExceptionEventArgs(exception, isTerminating)]);
    }

    private sealed class PreRegisteredExceptionReporter : IMobileExceptionReporter
    {
        public Task ReportAsync(
            Exception exception,
            MobileExceptionReportContext? context = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class FailingOnceExceptionReportQueue : IMobileExceptionReportQueue
    {
        private bool _hasFailed;

        public List<MobileExceptionReport> Reports { get; } = [];

        public Task EnqueueAsync(MobileExceptionReport report, CancellationToken cancellationToken = default)
        {
            if (!_hasFailed)
            {
                _hasFailed = true;
                throw new IOException("queue unavailable");
            }

            Reports.Add(report);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<QueuedMobileExceptionReport> ReadPendingAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var report in Reports)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new QueuedMobileExceptionReport(report.Id, report);
                await Task.Yield();
            }
        }

        public Task DeleteAsync(QueuedMobileExceptionReport report, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingExceptionReportQueue : IMobileExceptionReportQueue
    {
        private readonly bool _failFirstEnqueue;
        private readonly TaskCompletionSource _firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _enqueueCallCount;

        public BlockingExceptionReportQueue(bool failFirstEnqueue = false)
        {
            _failFirstEnqueue = failFirstEnqueue;
        }

        public int EnqueueCallCount => Volatile.Read(ref _enqueueCallCount);

        public List<MobileExceptionReport> Reports { get; } = [];

        public async Task EnqueueAsync(MobileExceptionReport report, CancellationToken cancellationToken = default)
        {
            var callNumber = Interlocked.Increment(ref _enqueueCallCount);
            if (callNumber == 1)
            {
                _firstStarted.TrySetResult();
                await _releaseFirst.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (_failFirstEnqueue)
                {
                    throw new IOException("simulated disk failure");
                }
            }

            lock (Reports)
            {
                Reports.Add(report);
            }
        }

        public Task WaitUntilFirstEnqueueStartedAsync()
            => _firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void ReleaseFirstEnqueue()
            => _releaseFirst.TrySetResult();

        public async IAsyncEnumerable<QueuedMobileExceptionReport> ReadPendingAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            MobileExceptionReport[] snapshot;
            lock (Reports)
            {
                snapshot = Reports.ToArray();
            }

            foreach (var report in snapshot)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new QueuedMobileExceptionReport(report.Id, report);
                await Task.Yield();
            }
        }

        public Task DeleteAsync(QueuedMobileExceptionReport report, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class BlockingExceptionReporter : IMobileExceptionReporter
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allowCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public MobileExceptionReportContext? Context { get; private set; }

        public async Task ReportAsync(
            Exception exception,
            MobileExceptionReportContext? context = null,
            CancellationToken cancellationToken = default)
        {
            Context = context;
            _called.SetResult();
            await _allowCompletion.Task.WaitAsync(cancellationToken);
        }

        public Task WaitUntilCalledAsync()
        {
            return _called.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public void AllowReportToComplete()
        {
            _allowCompletion.SetResult();
        }
    }
}
