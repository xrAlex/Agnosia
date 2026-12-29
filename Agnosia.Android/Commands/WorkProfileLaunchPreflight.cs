using System.Text.Json;
using Agnosia.Android.Api.Commands;
using Agnosia.Models;

namespace Agnosia.Android.Commands;

internal static partial class WorkProfileLaunchPreflight
{
    public static async Task<WorkAppLaunchPlan> ReadLaunchPlanAsync(
        AndroidCommandCenter center, string packageName, CancellationToken token)
    {
        var snapshot = await ReadPackageStateAsync(center, packageName, false, token).ConfigureAwait(false);
        return WorkAppLaunchPlan.FromSnapshot(snapshot);
    }

    internal static async Task<PackageStateSnapshot> ReadPackageStateAsync(
        AndroidCommandCenter center, string packageName, bool providerOnly, CancellationToken token)
    {
        var query = new AndroidCommandEnvelope(Guid.NewGuid(), AndroidCommandKind.QueryPackageState,
            AndroidCommandTargetProfile.Work, AndroidCommandInteractivity.NonInteractive,
            providerOnly ? AndroidCommandPriority.Background : AndroidCommandPriority.UserBlocking, TimeSpan.FromSeconds(30),
            JsonSerializer.Serialize(new PackageStateQuery(packageName), CommandJsonContext.Default.PackageStateQuery))
            { ProviderOnly = providerOnly };
        var result = await center.ExecuteAsync(query, token).ConfigureAwait(false);
        return PackageStateResultInterpreter.ReadSnapshot(result, packageName);
    }

    public static AndroidAppLaunchResult? Evaluate(
        AndroidAppLaunchResult launchResult,
        WorkProfileLaunchAvailability availability)
    {
        if (availability.QuietModeEnabled == true)
            return launchResult.Fail(
                AndroidAppLaunchStage.CommandReceived,
                AndroidAppLaunchIssueKind.QuietMode,
                "quietMode=true");

        if (availability.ManagedProfileExists
            && availability.QuietModeEnabled == false
            && availability.CommandTargetResolvable)
            return null;

        return launchResult.Fail(
            AndroidAppLaunchStage.CommandReceived,
            AndroidAppLaunchIssueKind.WorkProfileUnavailable,
            $"managedProfileExists={availability.ManagedProfileExists}; " +
            $"quietMode={availability.QuietModeEnabled?.ToString() ?? "unknown"}; " +
            $"commandTargetResolvable={availability.CommandTargetResolvable}");
    }
}

internal readonly record struct WorkAppLaunchPlan(OperationResult Result, bool Isolated)
{
    public static WorkAppLaunchPlan Direct => new(OperationResult.Success(string.Empty), false);

    public static WorkAppLaunchPlan FromSnapshot(PackageStateSnapshot snapshot)
    {
        if (!snapshot.Result.Succeeded) return new(snapshot.Result, false);
        if (!snapshot.Installed) return new(OperationResult.Failure("Рабочая копия приложения не установлена."), false);
        if (snapshot.Hidden || snapshot.AwaitingHide == true) return new(snapshot.Result, true);
        return snapshot.AwaitingHide == false
            ? Direct
            : new(OperationResult.Failure("Рабочий профиль не подтвердил состояние изоляции приложения."), false);
    }

    // The user may have changed isolation between the query and the signed launch.
    public static bool MatchesCurrentPolicy(bool launchWithoutIsolation, bool hidden, bool awaitingHide) =>
        !launchWithoutIsolation == (hidden || awaitingHide);
}

internal sealed record WorkProfileLaunchAvailability(
    bool ManagedProfileExists,
    bool? QuietModeEnabled,
    bool CommandTargetResolvable)
{
    // A paused work profile can still resolve the command Activity without executing it.
    public string? PausedProfileError => QuietModeEnabled == true ? "WorkProfilePaused" : null;

    public bool CanSynchronizeSettings => CommandTargetResolvable && QuietModeEnabled != true;
}
