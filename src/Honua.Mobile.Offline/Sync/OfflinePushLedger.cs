// Copyright (c) Honua, Inc. and contributors.
// Licensed under the Apache License, Version 2.0. See the LICENSE file in the repository root.

namespace Honua.Mobile.Offline.Sync;

/// <summary>Tracks the queue claims and the outcome of each edit during one sync run.</summary>
internal sealed class OfflinePushLedger
{
    private readonly List<string> _openClaims = [];
    private readonly HashSet<string> _uploaded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SyncFailure> _failures = new(StringComparer.Ordinal);

    /// <summary>Claims without an outcome, in upload order. The first one is the edit being sent.</summary>
    public IReadOnlyList<string> OpenClaims => _openClaims;

    public int Succeeded => _uploaded.Count;

    public IReadOnlyCollection<SyncFailure> Failures => _failures.Values;

    public void RecordClaims(IEnumerable<string> operationIds) => _openClaims.AddRange(operationIds);

    public void RecordSuccess(string operationId)
    {
        _openClaims.Remove(operationId);
        _failures.Remove(operationId);
        _uploaded.Add(operationId);
    }

    public void RecordFailure(SyncFailure failure)
    {
        _openClaims.Remove(failure.OperationId);
        _failures[failure.OperationId] = failure;
    }

    public void RecordRelease(string operationId) => _openClaims.Remove(operationId);
}
