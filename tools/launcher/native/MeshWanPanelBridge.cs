using Civ13.ServerManagement.Mesh;

namespace Civ13.Launcher;

public sealed record WanPanelStatus(
    bool Ready,
    int TunnelsActive,
    int RegionCount,
    string Summary,
    bool RequiresCustomCa = false);

// Bridges launcher hosting state, allowlisted operator actions (start/stop/restart/wake), and WAN
// pairing invites over Rigmesh RM01 (bsm.panel.snapshot / bsm.panel.action / bsm.pair.begin) with zero
// custom CA certificate (ca.cer) install and no home Wi-Fi subnet restriction. Legacy WebPanel stays
// untouched as an opt-in fallback.
public sealed class MeshWanPanelBridge(MeshControlClient control) {
    public const bool RequiresCustomCa = false;
    public static readonly IReadOnlyList<string> DefaultInviteScopes = [MeshScopes.Observe, MeshScopes.Lifecycle];

    public static IReadOnlyList<MeshPanelRegionSummary> ProjectRegions(IReadOnlyList<RegionCard> cards) {
        var projected = new List<MeshPanelRegionSummary>(cards.Count);
        foreach (var card in cards) {
            if (string.IsNullOrEmpty(card.Id) || card.Id.Contains("..", StringComparison.Ordinal) || !MeshControlClient.PanelRegionId.IsMatch(card.Id))
                continue;
            var problemsCount = card.Problems.Count > 0 ? card.Problems.Count : (card.Problem != null ? 1 : 0);
            projected.Add(new MeshPanelRegionSummary(
                Id: card.Id,
                Name: card.Name,
                Run: card.Run.ToString().ToLowerInvariant(),
                Players: card.Players,
                Mainland: card.Mainland,
                Host: card.Host,
                LastSave: card.LastSuccessfulSave?.UtcDateTime.ToString("O"),
                Build: card.Build.ToString().ToLowerInvariant(),
                ProblemsCount: problemsCount));
        }
        return projected;
    }

    public async Task<MeshControlResult<MeshPanelSnapshot>> PublishSnapshotAsync(
        IReadOnlyList<RegionCard> cards,
        CancellationToken ct = default) =>
        await control.PushPanelSnapshot(ProjectRegions(cards), ct);

    public async Task<MeshControlResult<MeshPanelSnapshot>> SnapshotAsync(
        string? peerId = null,
        CancellationToken ct = default) =>
        await control.PanelSnapshot(peerId, ct);

    public async Task<MeshControlResult<MeshPanelActionResult>> InvokeActionAsync(
        string regionId,
        string action,
        string? peerId = null,
        CancellationToken ct = default) =>
        await control.PanelAction(regionId, action, peerId, ct);

    public async Task<MeshControlResult<MeshPairOffer>> CreatePairingInviteAsync(
        IReadOnlyCollection<string>? scopes = null,
        int ttlSeconds = 300,
        CancellationToken ct = default) {
        var effectiveScopes = scopes is { Count: > 0 } ? scopes : DefaultInviteScopes;
        return await control.PairBegin(effectiveScopes, ttlSeconds, ct);
    }

    public async Task<WanPanelStatus> ReadStatusAsync(string? peerId = null, CancellationToken ct = default) {
        try {
            var res = await control.PanelSnapshot(peerId, ct);
            if (!res.Ok || res.Value is not { } snapshot)
                return Offline();
            return FromSnapshot(snapshot);
        } catch (Exception e) when (e is IOException or TimeoutException or System.Net.Sockets.SocketException or InvalidDataException) {
            return Offline();
        }
    }

    public static WanPanelStatus FromSnapshot(MeshPanelSnapshot snapshot) =>
        new(
            Ready: snapshot.WanReady,
            TunnelsActive: snapshot.TunnelsActive,
            RegionCount: snapshot.Regions.Count,
            Summary: FormatSummary(snapshot.WanReady),
            RequiresCustomCa: false);

    public static WanPanelStatus Offline() =>
        new(
            Ready: false,
            TunnelsActive: 0,
            RegionCount: 0,
            Summary: FormatSummary(false),
            RequiresCustomCa: false);

    public static string FormatSummary(bool ready) =>
        $"WAN operator panel: {(ready ? "ready" : "offline")} (no custom CA required)";
}
