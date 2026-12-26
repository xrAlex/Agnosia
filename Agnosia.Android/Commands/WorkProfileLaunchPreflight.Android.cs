using Agnosia.Android.Api.Commands;
using Android.Content;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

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

    public static string? GetPausedProfileError(Context context)
    {
        try
        {
            return ReadAvailability(context).PausedProfileError;
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            // Unknown profile state leaves the decision to the actual command.
            Log.Warn("AgnosiaActivityResult", $"Cannot check work profile pause state: {exception.GetType().Name}.");
            return null;
        }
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
