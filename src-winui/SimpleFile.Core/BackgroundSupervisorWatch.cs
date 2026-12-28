using System.Diagnostics;

namespace SimpleFile.Core;

// One observation per monitor connection. Inspect only the verified process
// handles on timer ticks. Timeouts and missing heartbeats confer no authority.
internal sealed class BackgroundSupervisorWatch : IDisposable
{
    private readonly ProcessRestartBudget _budget = new(
        "The transfer supervisor keeps stopping. Check the installation before reconnecting.");
    private Process? _owner, _engine;
    private string? _generation, _profile;
    private long _created;

    internal bool Bound => _owner is not null;
    internal bool Ready => _owner is { HasExited: false } && _engine is { HasExited: false };

    private bool SameOwner(PilotEndpoint record) =>
        _owner is not null && record.Supervisor == _owner.Id && record.SupervisorCreated == _created;

    // Called under the same transition lock as an explicit stop. Do not
    // start a new session after a clean retirement, profile or build change.
    internal bool MayStartSupervisor(PilotEndpoint? current, string generation)
    {
        if (_owner is null) return true;
        if (current is null or { Retired: true, LastExitCode: 0 } || generation != _generation ||
            current.Generation != generation || current.ProfileId != _profile ||
            current.Supervisor != 0 && !SameOwner(current))
            throw new IOException("Background ownership changed. Refresh to check the current session.");
        // Only this supervisor may replace its child. The new engine record
        // has no supervisor ID until the handshake completes. Check it in Bind.
        if (!_owner.HasExited) return false;
        if (_owner.ExitCode == 0 || !SameOwner(current))
            throw new IOException("Background ownership changed. Refresh to check the current session.");
        _budget.Reserve(Environment.TickCount64);
        return true;
    }

    internal void Bind(PilotEndpoint? record, PilotSession session, bool requireSameOwner)
    {
        if (record is not { Retired: false } || record.Pid != session.EngineId || record.Epoch != session.Epoch ||
            requireSameOwner && (!SameOwner(record) || _owner is not { HasExited: false }))
            throw new IOException("The background session changed during connection.");
        var engine = record.OpenEngine(BackgroundTransfers.Install)
            ?? throw new IOException("The engine stopped during connection.");
        Process next;
        try
        {
            next = record.OpenBackgroundSupervisor()
                ?? throw new IOException("The transfer supervisor stopped during connection.");
        }
        catch { engine.Dispose(); throw; }
        _engine?.Dispose();
        _owner?.Dispose();
        _engine = engine;
        _owner = next;
        _created = record.SupervisorCreated;
        _generation = record.Generation;
        _profile = record.ProfileId;
    }

    public void Dispose()
    {
        _engine?.Dispose();
        _owner?.Dispose();
    }
}
