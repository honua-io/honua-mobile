// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

using Honua.Mobile.Offline.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.Hosting;

namespace Honua.Mobile.Maui;

/// <summary>Starts background sync when the MAUI app is built.</summary>
internal sealed class BackgroundSyncInitializer : IMauiInitializeService
{
    /// <inheritdoc />
    public void Initialize(IServiceProvider services)
        => services.GetRequiredService<BackgroundSyncOrchestrator>().StartAsync().GetAwaiter().GetResult();
}
