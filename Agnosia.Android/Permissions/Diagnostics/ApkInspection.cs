using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Agnosia.Android.Permissions.Apk;
using Agnosia.Models;

namespace Agnosia.Android.Permissions;

internal sealed record ApkRevision(string Package, long FirstInstalled, long Updated, string Id,
    string[] Paths, string[] Permissions);

internal sealed record ApkInspection
{
    public const int CurrentSchema = 7;
    public string? TargetSetId { get; init; }

    public bool HasDifferentTargets(string targetSetId) =>
        Evidence.CodeState != ApkCheckState.NotChecked && TargetSetId != targetSetId;

    public static string IdentifyTargets(IReadOnlySet<string> targets) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', targets.Order(StringComparer.Ordinal)))));
    public int Schema { get; init; }
    public required string Id { get; init; }
    public long FirstInstalled { get; init; }
    public long Updated { get; init; }
    public required ApkEvidence Evidence { get; init; }
    public required string[] Permissions { get; init; }
    public string[] AddedPermissions { get; init; } = [];
    public string[] RemovedPermissions { get; init; } = [];
    public PrivacySignal[] Changes { get; init; } = [];
    public bool? PreviousDynamicCode { get; init; }
    // Keep the last complete version's code evidence until the new version has
    // been checked, including across manifest-only passes and process restarts.
    public DexSignals? PreviousCodeSignals { get; init; }
    public string? PreviousCodeTargetSetId { get; init; }
    // A quick scan uses only the built-in VPN list. Preserve the last comparable
    // list until this version has been checked against the profile as well.
    public string? PreviousTargetSetId { get; init; }
    public string[]? PreviousVpnTargets { get; init; }
    public DateTimeOffset CheckedAt { get; init; }
    [JsonIgnore]
    public bool ShouldRetry => Evidence.TransientFailure && Evidence.Resume is null &&
                               RetryCount < 2 && DateTimeOffset.UtcNow - CheckedAt > TimeSpan.FromMinutes(5);
    public int RetryCount { get; init; }

    public static ApkInspection Create(ApkRevision revision, ApkEvidence evidence, ApkInspection? previous,
        string? targetSetId = null, IReadOnlySet<string>? stableTargets = null)
    {
        var same = previous?.Id == revision.Id;
        var update = !same && previous is not null && previous.FirstInstalled == revision.FirstInstalled
            && revision.FirstInstalled > 0 && revision.Updated > previous.Updated;
        var changes = new HashSet<PrivacySignal>();
        string[] added = [];
        string[] removed = [];
        bool? previousCode = null;
        DexSignals? previousSignals = null;
        string? previousCodeSet = null;
        string? previousSet = null;
        string[]? previousTargets = null;
        if (same)
        {
            changes.UnionWith(previous!.Changes);
            added = previous.AddedPermissions;
            removed = previous.RemovedPermissions;
            previousCode = previous.PreviousDynamicCode;
            previousSignals = previous.PreviousCodeSignals;
            previousCodeSet = previous.PreviousCodeTargetSetId;
            previousSet = previous.PreviousTargetSetId;
            previousTargets = previous.PreviousVpnTargets;
            if (evidence.CodeState == ApkCheckState.NotChecked)
                evidence = evidence with
                {
                    Code = previous.Evidence.Code, CodeState = previous.Evidence.CodeState,
                    CodeVpnTargets = previous.Evidence.CodeVpnTargets,
                    Coverage = previous.Evidence.Coverage, Resume = previous.Evidence.Resume
                };
            else if (evidence.CodeState != ApkCheckState.Checked && previous.TargetSetId == targetSetId)
                evidence = evidence with
                {
                    Code = evidence.Code | previous.Evidence.Code,
                    CodeVpnTargets = evidence.CodeVpnTargets.Union(previous.Evidence.CodeVpnTargets,
                        StringComparer.Ordinal).Take(64).ToArray()
                };
            if (previous.Evidence.ManifestState == ApkCheckState.Checked && evidence.ManifestState != ApkCheckState.Checked)
                evidence = evidence with
                {
                    ManifestState = previous.Evidence.ManifestState,
                    VpnTargets = previous.TargetSetId == targetSetId ? previous.Evidence.VpnTargets :
                        previous.Evidence.VpnTargets.Where(p => stableTargets?.Contains(p) == true)
                            .Union(evidence.VpnTargets, StringComparer.Ordinal).ToArray(),
                    HasMapIntent = previous.Evidence.HasMapIntent,
                    HasCalculatorIntent = previous.Evidence.HasCalculatorIntent,
                    QueriesVpnServices = previous.Evidence.QueriesVpnServices
                };
        }
        else if (update)
        {
            var old = previous!.Evidence;
            added = revision.Permissions.Except(previous.Permissions, StringComparer.Ordinal).ToArray();
            removed = previous.Permissions.Except(revision.Permissions, StringComparer.Ordinal).ToArray();
            if (old.ManifestState == ApkCheckState.Checked)
            {
                previousSet = previous.TargetSetId;
                previousTargets = old.VpnTargets;
            }
            if (old.CodeState == ApkCheckState.Checked)
            {
                previousCode = old.Code.HasFlag(DexSignals.DynamicCode);
                previousSignals = old.Code;
                previousCodeSet = previous.TargetSetId;
            }
            if (added.Contains("android.permission.QUERY_ALL_PACKAGES"))
                changes.Add(PrivacySignal.NewPackageInventory);
        }
        if (previousCode == false && evidence.Code.HasFlag(DexSignals.DynamicCode))
            changes.Add(PrivacySignal.NewCodeLoading);
        if (previousSignals is { } oldSignals)
        {
            const DexSignals analytics = DexSignals.Firebase | DexSignals.AppsFlyer | DexSignals.Adjust |
                DexSignals.AppMetrica | DexSignals.MyTracker | DexSignals.Amplitude | DexSignals.Mixpanel;
            const DexSignals identifiers = DexSignals.DeviceId | DexSignals.AndroidId | DexSignals.AdvertisingId;
            if ((evidence.Code & analytics & ~oldSignals) != 0)
                changes.Add(PrivacySignal.NewAnalytics);
            if ((evidence.Code & identifiers & ~oldSignals) != 0)
                changes.Add(PrivacySignal.NewIdentifiers);
            // VPN lookups depend on the catalog. A changed catalog alone is
            // insufficient unless the new lookup targets a built-in known VPN.
            if (!oldSignals.HasFlag(DexSignals.VpnLookup) && evidence.Code.HasFlag(DexSignals.VpnLookup) &&
                (previousCodeSet == targetSetId || evidence.CodeVpnTargets.Any(p => stableTargets?.Contains(p) == true)))
                changes.Add(PrivacySignal.NewVpnLookup);
            if (evidence.CodeState == ApkCheckState.Checked)
            {
                previousSignals = null;
                previousCodeSet = null;
            }
        }
        if (previousTargets is not null && evidence.VpnTargets.Except(previousTargets, StringComparer.Ordinal)
                .Any(p => previousSet == targetSetId || stableTargets?.Contains(p) == true))
            changes.Add(PrivacySignal.NewVpnTargets);
        if (evidence.CodeState != ApkCheckState.NotChecked && evidence.ManifestState == ApkCheckState.Checked)
        {
            previousSet = null;
            previousTargets = null;
        }

        return new()
        {
            Schema = CurrentSchema, TargetSetId = targetSetId,
            RetryCount = same && previous!.TargetSetId == targetSetId
                ? previous.RetryCount + (previous.ShouldRetry ? 1 : 0) : 0,
            Id = revision.Id, Updated = revision.Updated, FirstInstalled = revision.FirstInstalled,
            CheckedAt = DateTimeOffset.UtcNow,
            Evidence = evidence, Permissions = revision.Permissions, PreviousDynamicCode = previousCode,
            PreviousCodeSignals = previousSignals, PreviousCodeTargetSetId = previousCodeSet,
            PreviousTargetSetId = previousSet, PreviousVpnTargets = previousTargets,
            Changes = changes.ToArray(), AddedPermissions = added, RemovedPermissions = removed
        };
    }
}

[JsonSerializable(typeof(ApkInspection))]
internal sealed partial class ApkInspectionJson : JsonSerializerContext;
