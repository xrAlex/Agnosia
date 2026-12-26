using _Microsoft.Android.Resource.Designer;
using Agnosia.Android.Activities;
using Agnosia.Models;
using Android.Content;
using Android.Content.PM;
using Android.Graphics.Drawables;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Shortcuts;

internal static class FileShuttleShortcutManager
{
    private const string ShortcutId = "agnosia.file_shuttle";

    public static OperationResult RequestPin(Activity activity)
    {
        try
        {
            if (activity.GetSystemService(Context.ShortcutService) is not ShortcutManager manager
                || !manager.IsRequestPinShortcutSupported)
                return OperationResult.Failure("Лаунчер не поддерживает добавление ярлыков. Используйте «Открыть Files».");

            if (manager.PinnedShortcuts.Any(item => item.Id == ShortcutId))
            {
                const string message = "Ярлык File Shuttle уже добавлен.";
                activity.RunOnUiThread(() => Toast.MakeText(activity, message, ToastLength.Short)?.Show());
                return OperationResult.Success(message);
            }

            var intent = new Intent(activity, typeof(FileShuttleShortcutActivity));
            intent.SetAction(Intent.ActionView);
            var shortcut = new ShortcutInfo.Builder(activity, ShortcutId)
                .SetShortLabel("File Shuttle")
                .SetLongLabel("Agnosia File Shuttle")
                .SetIcon(Icon.CreateWithResource(activity, ResourceConstant.Drawable.file_shuttle_shortcut))
                .SetIntent(intent)
                .Build();

            // A successful request only means that the launcher can ask the user.
            return manager.RequestPinShortcut(shortcut, null)
                ? OperationResult.Success("Запрос на добавление ярлыка отправлен лаунчеру.")
                : OperationResult.Failure("Лаунчер отклонил запрос. Используйте «Открыть Files».");
        }
        catch (Exception exception) when (AndroidRecoverableException.IsMatch(exception))
        {
            Log.Warn("AgnosiaFileShortcut", $"Shortcut request failed: {exception.GetType().Name}");
            return OperationResult.Failure("Android не смог запросить ярлык. Используйте «Открыть Files».");
        }
    }
}
