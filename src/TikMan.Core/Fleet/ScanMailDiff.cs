using System;
using System.Collections.Generic;
using System.Linq;
using TikMan.Core.Storage;

namespace TikMan.Core.Fleet;

/// <summary>What changed between the inventory a previous scheduled scan saw and the one the latest scan sees.
/// <see cref="HadBaseline"/> is false on the very first run (no previous inventory), so the report does not
/// announce every device as "new".</summary>
public sealed record ScanMailChanges(
    IReadOnlyList<ScanKnownDevice> Appeared,
    IReadOnlyList<ScanKnownDevice> Gone,
    bool HadBaseline);

/// <summary>Computes the appeared / disappeared devices between two inventories, matched by id. Pure, so the
/// scheduler stays free of comparison logic and this can be pinned.</summary>
public static class ScanMailDiff
{
    public static ScanMailChanges Compute(
        IReadOnlyList<ScanKnownDevice> previous, IReadOnlyList<ScanKnownDevice> current)
    {
        previous ??= Array.Empty<ScanKnownDevice>();
        current ??= Array.Empty<ScanKnownDevice>();
        var prevIds = new HashSet<string>(previous.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);
        var curIds = new HashSet<string>(current.Select(d => d.Id), StringComparer.OrdinalIgnoreCase);

        var appeared = current.Where(d => !prevIds.Contains(d.Id)).ToList();
        var gone = previous.Where(d => !curIds.Contains(d.Id)).ToList();
        return new ScanMailChanges(appeared, gone, previous.Count > 0);
    }
}
