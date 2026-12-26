using Agnosia.Android.Api.Commands;
using Android.Content;

namespace Agnosia.Android.Commands;

internal static partial class WorkProfileLaunchPreflight
{
    public static WorkProfileLaunchAvailability ReadAvailability(Context context)
    {
        var diagnostics = AndroidWorkProfileDiagnosticsReader.Read(context);
        return new WorkProfileLaunchAvailability(
            diagnostics.ManagedProfileExists,
            diagnostics.QuietModeEnabled,
            diagnostics.CommandTargetResolvable);
    }

    public static AndroidAppLaunchResult? TryCreateFailure(
        Context context,
        AndroidAppLaunchResult launchResult)
    {
        try
        {
            return Evaluate(launchResult, ReadAvailability(context));
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            return launchResult.Fail(
                AndroidAppLaunchStage.CommandReceived,
                AndroidAppLaunchIssueKind.WorkProfileUnavailable,
                $"preflight={exception.GetType().Name}");
        }
    }
}
