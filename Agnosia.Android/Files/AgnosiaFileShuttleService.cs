using System.Text.Json;
using Agnosia.Android.Infrastructure;
using _Microsoft.Android.Resource.Designer;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Provider;
using Android.Webkit;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;
using Environment = Android.OS.Environment;
using File = Java.IO.File;

namespace Agnosia.Android.Files;

[Service(
    Name = "com.agnosia.app.AgnosiaFileShuttleService",
    Exported = false,
    ForegroundServiceType = ForegroundService.TypeDataSync)]
public sealed class AgnosiaFileShuttleService : Service
{
    private const string LogTag = "AgnosiaFileShuttle";
    private const int NotificationId = 4037;
    private const string NotificationChannelId = "agnosia_file_shuttle";
    private const string NotificationChannelName = "File Shuttle";
    private const string NotificationChannelDescription = "Передача файлов между личным и рабочим профилями.";
    private const int ListingPageItemLimit = 128;
    private const int ListingPageJsonByteLimit = 64 * 1024;
    private static readonly TimeSpan IdleStopDelay = TimeSpan.FromSeconds(30);

    private readonly AgnosiaFileShuttleServiceLifetime _lifetime = new();
    private readonly AgnosiaFileShuttleListingStore _listings = new();
    private readonly AgnosiaFileShuttleClientRegistry<Messenger> _clients = new();
    private HandlerThread? _handlerThread;
    private Handler? _handler;
    private Messenger? _messenger;

    public override void OnCreate()
    {
        base.OnCreate();

        _handlerThread = new HandlerThread("AgnosiaFileShuttle");
        _handlerThread.Start();
        _handler = new FileShuttleHandler(_handlerThread.Looper!, this);
        _messenger = new Messenger(_handler);
        StartForegroundServiceNotification();
        ResetIdleStop();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        ResetIdleStop();
        if (AndroidIntentExtras.ReadFileShuttleCallbackMessenger(intent) is { } callback
            && intent?.GetStringExtra(AgnosiaFileShuttleContract.ExtraConnectionId) is { } connectionId)
        {
            var enabled = HasFileAccess();
            var data = new Bundle();
            data.PutString(AgnosiaFileShuttleContract.ExtraConnectionId, connectionId);
            if (enabled)
            {
                _clients.Register(connectionId, callback);
                data.PutParcelable(AgnosiaFileShuttleContract.ExtraServiceMessenger, _messenger);
            }
            else
            {
                data.PutString(AgnosiaFileShuttleContract.ExtraError,
                    "File Shuttle выключен или доступ к файлам отозван.");
            }
            var message = Message.Obtain(null, AgnosiaFileShuttleContract.MessageConnectResult)!;
            message.Data = data;
            try { callback.Send(message); }
            catch (RemoteException) { _clients.Remove(connectionId); }
            Log.Debug(LogTag, $"File Shuttle reconnect handled. enabled={enabled}.");
            if (!enabled) StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    public override IBinder? OnBind(Intent? intent)
    {
        if (AndroidIntentExtras.ReadFileShuttleCallbackMessenger(intent) is { } callback
            && intent?.GetStringExtra(AgnosiaFileShuttleContract.ExtraConnectionId) is { } connectionId)
            _clients.Register(connectionId, callback);
        ResetIdleStop();
        return _messenger?.Binder;
    }

    public override void OnTimeout(int startId, ForegroundService foregroundServiceType)
    {
        Log.Warn(LogTag, $"File Shuttle foreground service timed out. startId={startId}, type={foregroundServiceType}.");
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    public override void OnDestroy()
    {
        var clients = _clients.Drain();
        Log.Debug(LogTag, $"File Shuttle stopping. clients={clients.Length}.");
        foreach (var client in clients)
        {
            try
            {
                var message = Message.Obtain(null, AgnosiaFileShuttleContract.MessageDisconnected)!;
                var data = new Bundle();
                data.PutParcelable(AgnosiaFileShuttleContract.ExtraServiceMessenger, _messenger);
                message.Data = data;
                client.Send(message);
            }
            catch (RemoteException) { }
        }
        _handler?.RemoveCallbacksAndMessages(null);
        _handlerThread?.QuitSafely();
        _messenger?.Dispose();
        base.OnDestroy();
    }

    public static void EnsureStarted(Context context)
    {
        var intent = new Intent(context, typeof(AgnosiaFileShuttleService));
        context.StartService(intent);
    }

    public static void Stop(Context context)
    {
        var intent = new Intent(context, typeof(AgnosiaFileShuttleService));
        context.StopService(intent);
    }

    internal static PendingIntent CreateReconnectIntent(Context context, Messenger callback, string? connectionId)
    {
        // Immutable capability issued only after the signed, cross-profile handshake.
        var intent = new Intent(context, typeof(AgnosiaFileShuttleService));
        intent.SetAction($"agnosia.action.RECONNECT_FILE_SHUTTLE.{connectionId}");
        intent.PutExtra(AndroidCommandContract.ExtraFileShuttleCallbackMessenger, callback);
        intent.PutExtra(AgnosiaFileShuttleContract.ExtraConnectionId, connectionId);
        return PendingIntent.GetForegroundService(context, 0, intent, PendingIntentFlags.Immutable
            | PendingIntentFlags.UpdateCurrent)!;
    }

    private bool HasFileAccess() =>
        ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled)
        && AndroidPermissionApi.HasAllFilesAccess(this);

    private void StartForegroundServiceNotification()
    {
        var smallIcon = ApplicationInfo?.Icon ?? ResourceConstant.Mipmap.ic_launcher;
        var notification = AndroidNotificationApi.BuildNotification(
            this,
            NotificationChannelId,
            NotificationChannelName,
            NotificationChannelDescription,
            "Agnosia File Shuttle",
            "DocumentsUI разрешен доступ к передаче файлов между профилями.",
            smallIcon,
            minimized: true);

        if (OperatingSystem.IsAndroidVersionAtLeast(34))
        {
            StartForeground(NotificationId, notification, ForegroundService.TypeDataSync);
            return;
        }

        StartForeground(NotificationId, notification);
    }

    private void ResetIdleStop()
    {
        var generation = _lifetime.RegisterActivity();
        _handler?.PostDelayed(
            () =>
            {
                if (_lifetime.RequestIdleStop(generation)) StopSelf();
            },
            (long)IdleStopDelay.TotalMilliseconds);
    }

    private void HandleRequest(Message message)
    {
        var connectionId = message.Data?.GetString(AgnosiaFileShuttleContract.ExtraConnectionId);
        if (message.What == AgnosiaFileShuttleContract.MessageUnregisterClient)
        {
            if (connectionId is not null) _clients.Remove(connectionId);
            return;
        }
        if (message.ReplyTo is { } callback && connectionId is not null)
            _clients.Register(connectionId, callback);
        _lifetime.BeginOperation();
        ResetIdleStop();

        var response = Message.Obtain(null, message.What)
                       ?? throw new InvalidOperationException("Android did not create a File Shuttle response message.");
        var responseData = new Bundle();
        var requestId = message.Data?.GetInt(AgnosiaFileShuttleContract.ExtraRequestId, 0) ?? 0;
        responseData.PutInt(AgnosiaFileShuttleContract.ExtraRequestId, requestId);

        ParcelFileDescriptor? responseDescriptor = null;
        try
        {
            if (!HasFileAccess()) throw new UnauthorizedAccessException("File Shuttle access is disabled.");
            responseDescriptor = WriteResponse(message.What, message.Data ?? new Bundle(), responseData);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"File shuttle request failed. what={message.What}, requestId={requestId}, error={exception}");
            responseData.PutString(AgnosiaFileShuttleContract.ExtraError, "Android не смог обработать запрос File Shuttle.");
        }

        response.Data = responseData;

        var sent = false;
        try
        {
            if (message.ReplyTo is { } reply)
            {
                reply.Send(response);
                sent = true;
            }
        }
        catch (RemoteException exception)
        {
            Log.Warn(LogTag, $"Failed to send File Shuttle response: {exception.Message}");
        }
        finally
        {
            try
            {
                if (sent && responseDescriptor is not null)
                    ReleaseTransferredDescriptor(responseDescriptor);
            }
            finally
            {
                try { responseDescriptor?.Close(); }
                catch (Java.IO.IOException exception)
                {
                    Log.Warn(LogTag, $"Failed to close File Shuttle response descriptor: {exception.Message}");
                }
                finally
                {
                    responseDescriptor?.Dispose();
                    if (_lifetime.CompleteOperation()) StopSelf();
                }
            }
        }
    }

    private ParcelFileDescriptor? WriteResponse(int what, Bundle request, Bundle response)
    {
        switch (what)
        {
            case AgnosiaFileShuttleContract.MessageLoadAvailableBytes:
            {
                var root = ResolveFile(AgnosiaFileShuttleContract.DummyRoot, requireExists: true)
                    ?? throw new System.IO.FileNotFoundException("File Shuttle storage is unavailable.");
                using var stats = new StatFs(root.AbsolutePath);
                response.PutLong(AgnosiaFileShuttleContract.ExtraAvailableBytes, stats.AvailableBytes);
                return null;
            }

            case AgnosiaFileShuttleContract.MessageLoadFileMeta:
                response.PutString(
                    AgnosiaFileShuttleContract.ExtraFileInfoJson,
                    JsonSerializer.Serialize(
                        LoadFileMeta(request.GetString(AgnosiaFileShuttleContract.ExtraPath)),
                        AgnosiaFileShuttleJsonContext.Default.AgnosiaFileShuttleDocumentInfo));
                return null;

            case AgnosiaFileShuttleContract.MessageLoadFiles:
            {
                var path = request.GetString(AgnosiaFileShuttleContract.ExtraPath)
                    ?? throw new InvalidOperationException("Directory path is missing.");
                var page = _listings.ReadPage(
                    path,
                    request.GetString(AgnosiaFileShuttleContract.ExtraPageToken),
                    request.GetInt(AgnosiaFileShuttleContract.ExtraPageOffset, 0),
                    ListingPageItemLimit,
                    ListingPageJsonByteLimit,
                    () => LoadFiles(path));
                response.PutString(
                    AgnosiaFileShuttleContract.ExtraFileListJson,
                    page.Json);
                response.PutInt(AgnosiaFileShuttleContract.ExtraNextPageOffset, page.NextOffset);
                response.PutBoolean(AgnosiaFileShuttleContract.ExtraHasMore, page.HasMore);
                response.PutString(AgnosiaFileShuttleContract.ExtraPageToken, page.PageToken);
                return null;
            }

            case AgnosiaFileShuttleContract.MessageOpenFile:
            {
                var descriptor = OpenFile(
                    request.GetString(AgnosiaFileShuttleContract.ExtraPath),
                    request.GetString(AgnosiaFileShuttleContract.ExtraMode) ?? "r");
                response.PutParcelable(
                    AgnosiaFileShuttleContract.ExtraFileDescriptor,
                    descriptor);
                return descriptor;
            }

            case AgnosiaFileShuttleContract.MessageOpenThumbnail:
            {
                var descriptor = OpenThumbnail(request.GetString(AgnosiaFileShuttleContract.ExtraPath));
                response.PutParcelable(
                    AgnosiaFileShuttleContract.ExtraFileDescriptor,
                    descriptor);
                return descriptor;
            }

            case AgnosiaFileShuttleContract.MessageCreateFile:
                response.PutString(
                    AgnosiaFileShuttleContract.ExtraCreatedDocumentId,
                    CreateFile(
                        request.GetString(AgnosiaFileShuttleContract.ExtraPath),
                        request.GetString(AgnosiaFileShuttleContract.ExtraMimeType),
                        request.GetString(AgnosiaFileShuttleContract.ExtraDisplayName),
                        ReadMutationDeadline(request)));
                return null;

            case AgnosiaFileShuttleContract.MessageDeleteFile:
                response.PutString(
                    AgnosiaFileShuttleContract.ExtraDeletedParentId,
                    DeleteDocumentFile(request.GetString(AgnosiaFileShuttleContract.ExtraPath),
                        ReadMutationDeadline(request)));
                return null;

            case AgnosiaFileShuttleContract.MessageIsChildOf:
                response.PutBoolean(
                    AgnosiaFileShuttleContract.ExtraIsChild,
                    IsChildOf(
                        request.GetString(AgnosiaFileShuttleContract.ExtraParentPath),
                        request.GetString(AgnosiaFileShuttleContract.ExtraChildPath)));
                return null;

            default:
                response.PutString(AgnosiaFileShuttleContract.ExtraError, "Неизвестный запрос File Shuttle.");
                return null;
        }
    }

    private IReadOnlyList<AgnosiaFileShuttleDocumentInfo> LoadFiles(string? path)
    {
        var directory = ResolveFile(path, requireExists: true);
        if (directory is null || !directory.IsDirectory)
            throw new System.IO.FileNotFoundException("File Shuttle directory is unavailable.");

        var children = directory.ListFiles();
        if (children is null)
            throw new System.IO.IOException("Android could not read the File Shuttle directory.");

        var result = new List<AgnosiaFileShuttleDocumentInfo>(children.Length);
        var rootPath = Environment.ExternalStorageDirectory?.CanonicalPath;
        if (rootPath is null) return result;

        foreach (var child in children)
        {
            var canonicalPath = child.CanonicalPath;
            if (AgnosiaFileShuttleContract.IsWithinStorage(canonicalPath, rootPath))
                result.Add(CreateDocumentInfo(child, canonicalPath, rootPath));
        }

        return result
            .OrderBy(static info => info.MimeType == DocumentsContract.Document.MimeTypeDir ? 0 : 1)
            .ThenBy(static info => info.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private AgnosiaFileShuttleDocumentInfo LoadFileMeta(string? path)
    {
        var file = ResolveFile(path, requireExists: true)
                   ?? throw new System.IO.FileNotFoundException("File Shuttle path is outside shared storage.");
        return CreateDocumentInfo(file);
    }

    private ParcelFileDescriptor? OpenFile(string? path, string mode)
    {
        var file = ResolveFile(path, requireExists: true);
        if (file is null || file.IsDirectory) return null;

        // Opening an existing document must not modify it if the request times out in transit.
        var flags = ParcelFileDescriptor.ParseMode(mode) & ~(ParcelFileMode.Create | ParcelFileMode.Truncate);
        return OpenTrackedDescriptor(file, flags);
    }

    private ParcelFileDescriptor? OpenThumbnail(string? path)
    {
        var file = ResolveFile(path, requireExists: true);
        if (file is null || file.IsDirectory) return null;

        var mimeType = GetMimeType(file);
        return mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? OpenTrackedDescriptor(file, ParcelFileMode.ReadOnly)
            : null;
    }

    private ParcelFileDescriptor OpenTrackedDescriptor(File file, ParcelFileMode mode)
    {
        var handler = _handler
                      ?? throw new InvalidOperationException("File Shuttle handler is unavailable.");
        _lifetime.BeginOperation();
        try
        {
            return ParcelFileDescriptor.Open(
                file,
                mode,
                handler,
                new FileTransferCloseListener(this))
                ?? throw new System.IO.IOException("Android did not open the file descriptor.");
        }
        catch
        {
            CompleteTrackedOperation();
            throw;
        }
    }

    private void CompleteTrackedOperation()
    {
        if (_lifetime.CompleteOperation()) StopSelf();
    }

    private static void ReleaseTransferredDescriptor(ParcelFileDescriptor descriptor)
    {
        // Messenger copies Bundle parcelables without ReturnValue. A normal Close here would
        // notify OnCloseListener before the client finishes. ReturnValue releases our copy
        // silently; recycling the temporary parcel leaves only the actual remote copy alive.
        using var parcel = Parcel.Obtain();
        try { descriptor.WriteToParcel(parcel, ParcelableWriteFlags.ReturnValue); }
        finally { parcel.Recycle(); }
    }

    private static FileShuttleMutationDeadline ReadMutationDeadline(Bundle request)
    {
        var deadline = new FileShuttleMutationDeadline(request.GetLong(AgnosiaFileShuttleContract.ExtraMutationDeadline));
        deadline.ThrowIfExpired(SystemClock.ElapsedRealtime());
        return deadline;
    }

    private string? CreateFile(string? parentPath, string? mimeType, string? displayName,
        FileShuttleMutationDeadline deadline)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;

        var parent = ResolveFile(parentPath, requireExists: true);
        if (parent is null || !parent.IsDirectory) return null;

        var isDirectory = string.Equals(mimeType, DocumentsContract.Document.MimeTypeDir, StringComparison.Ordinal);
        var target = CreateChildTarget(parent, displayName, mimeType, isDirectory);
        if (target is null) return null;

        deadline.ThrowIfExpired(SystemClock.ElapsedRealtime());
        var created = isDirectory ? target.Mkdir() : target.CreateNewFile();
        return created ? target.CanonicalPath : null;
    }

    private string DeleteDocumentFile(string? path, FileShuttleMutationDeadline deadline)
    {
        var file = ResolveFile(path, requireExists: true);
        if (file is null || IsExternalStorageRoot(file))
            throw new System.IO.FileNotFoundException("File Shuttle document cannot be deleted.");

        var parent = file.ParentFile?.CanonicalPath;
        if (string.IsNullOrWhiteSpace(parent) || !DeleteRecursively(file, deadline))
            throw new System.IO.IOException("File Shuttle could not delete the complete document tree.");

        return AgnosiaFileShuttleContract.DocumentId(parent, Environment.ExternalStorageDirectory?.CanonicalPath);
    }

    private bool IsChildOf(string? parentPath, string? childPath)
    {
        var parent = ResolveFile(parentPath, requireExists: true);
        var child = ResolveFile(childPath, requireExists: true);
        if (parent is null || child is null || !parent.IsDirectory) return false;

        var parentCanonical = parent.CanonicalPath.TrimEnd('/') + "/";
        return string.Equals(parent.CanonicalPath, child.CanonicalPath, StringComparison.Ordinal)
               || child.CanonicalPath.StartsWith(parentCanonical, StringComparison.Ordinal);
    }

    private AgnosiaFileShuttleDocumentInfo CreateDocumentInfo(File file) =>
        CreateDocumentInfo(file, file.CanonicalPath, Environment.ExternalStorageDirectory?.CanonicalPath);

    private AgnosiaFileShuttleDocumentInfo CreateDocumentInfo(File file, string canonicalPath, string? rootPath)
    {
        var isDirectory = file.IsDirectory;
        var name = file.Name;
        var mimeType = isDirectory ? DocumentsContract.Document.MimeTypeDir : GetMimeType(name);
        var documentId = AgnosiaFileShuttleContract.DocumentId(canonicalPath, rootPath);
        var isRoot = documentId == AgnosiaFileShuttleContract.DummyRoot;
        var flags = isDirectory
            ? DocumentContractFlags.DirSupportsCreate
            : DocumentContractFlags.SupportsWrite;

        if (!isRoot) flags |= DocumentContractFlags.SupportsDelete;

        if (!isDirectory && mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            flags |= DocumentContractFlags.SupportsThumbnail;

        return new AgnosiaFileShuttleDocumentInfo(
            documentId,
            isRoot ? "Agnosia" : name,
            mimeType,
            isDirectory ? 0 : file.Length(),
            file.LastModified(),
            (int)flags);
    }

    private File? ResolveFile(string? path, bool requireExists = false)
    {
        var root = Environment.ExternalStorageDirectory;
        if (root is null) return null;

        var rootPath = root.CanonicalPath;
        var candidatePath = MapDocumentIdToPath(path, rootPath);

        if (string.IsNullOrWhiteSpace(candidatePath)) return null;

        var candidate = new File(candidatePath);
        if (!IsWithinExternalStorage(candidate, rootPath)) return null;
        if (requireExists && !candidate.Exists()) return null;

        return candidate;
    }

    private static string? MapDocumentIdToPath(string? path, string rootPath)
    {
        if (!IsDummyRoot(path)) return path;

        var suffix = path!.Length > AgnosiaFileShuttleContract.DummyRoot.Length
            ? path[AgnosiaFileShuttleContract.DummyRoot.Length..].TrimStart('/')
            : string.Empty;
        return string.IsNullOrEmpty(suffix)
            ? rootPath
            : rootPath.TrimEnd('/') + "/" + suffix;
    }

    private static bool IsDummyRoot(string? path)
    {
        return string.Equals(path, AgnosiaFileShuttleContract.DummyRoot, StringComparison.Ordinal)
               || path?.StartsWith(AgnosiaFileShuttleContract.DummyRoot, StringComparison.Ordinal) == true;
    }

    private static File? CreateChildTarget(File parent, string displayName, string? mimeType, bool isDirectory)
    {
        var candidateName = AgnosiaFileShuttleFileName.AppendExtensionIfNeeded(
            displayName, mimeType, isDirectory,
            static type => MimeTypeMap.Singleton?.GetExtensionFromMimeType(type),
            static extension => MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension));
        if (!IsSafeDisplayName(candidateName)) return null;

        var target = EnsureUniqueTarget(new File(parent, candidateName), isDirectory);
        return IsDirectChild(parent, target) && IsWithinExternalStorage(target) ? target : null;
    }

    private static bool IsSafeDisplayName(string displayName)
    {
        return !string.IsNullOrWhiteSpace(displayName)
               && !string.Equals(displayName, ".", StringComparison.Ordinal)
               && !string.Equals(displayName, "..", StringComparison.Ordinal)
               && displayName.IndexOf('/') < 0
               && displayName.IndexOf('\\') < 0;
    }

    private static bool IsDirectChild(File parent, File child)
    {
        return string.Equals(
            child.ParentFile?.CanonicalPath,
            parent.CanonicalPath,
            StringComparison.Ordinal);
    }

    private bool DeleteRecursively(File file, FileShuttleMutationDeadline deadline)
    {
        if (!IsWithinExternalStorage(file) || IsExternalStorageRoot(file)) return false;

        if (file.IsDirectory)
        {
            deadline.ThrowIfExpired(SystemClock.ElapsedRealtime());
            var children = file.ListFiles();
            if (children is null) return false;
            foreach (var child in children)
                if (!DeleteRecursively(child, deadline)) return false;
        }

        deadline.ThrowIfExpired(SystemClock.ElapsedRealtime());
        return file.Delete();
    }

    private bool IsExternalStorageRoot(File file)
    {
        return string.Equals(
            file.CanonicalPath,
            Environment.ExternalStorageDirectory?.CanonicalPath,
            StringComparison.Ordinal);
    }

    private static bool IsWithinExternalStorage(File file)
    {
        var root = Environment.ExternalStorageDirectory;
        return root is not null && IsWithinExternalStorage(file, root.CanonicalPath);
    }

    private static bool IsWithinExternalStorage(File file, string rootPath)
    {
        return AgnosiaFileShuttleContract.IsWithinStorage(file.CanonicalPath, rootPath);
    }

    private static string GetMimeType(File file) => GetMimeType(file.Name);

    private static string GetMimeType(string name)
    {
        var extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        var mimeType = string.IsNullOrWhiteSpace(extension)
            ? null
            : MimeTypeMap.Singleton?.GetMimeTypeFromExtension(extension);
        return string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType;
    }

    private static File EnsureUniqueTarget(File initial, bool isDirectory)
    {
        if (!initial.Exists()) return initial;

        var parent = initial.ParentFile;
        var name = initial.Name;
        var extension = isDirectory ? string.Empty : Path.GetExtension(name);
        var baseName = string.IsNullOrEmpty(extension)
            ? name
            : name[..^extension.Length];

        for (var index = 1; index < 1000; index++)
        {
            var candidateName = string.IsNullOrEmpty(extension)
                ? $"{baseName} ({index})"
                : $"{baseName} ({index}){extension}";
            var candidate = new File(parent, candidateName);
            if (!candidate.Exists()) return candidate;
        }

        return initial;
    }

    private sealed class FileShuttleHandler(Looper looper, AgnosiaFileShuttleService service) : Handler(looper)
    {
        public override void HandleMessage(Message msg)
        {
            service.HandleRequest(msg);
        }
    }

    private sealed class FileTransferCloseListener(AgnosiaFileShuttleService service) :
        Java.Lang.Object,
        ParcelFileDescriptor.IOnCloseListener
    {
        public void OnClose(Java.IO.IOException? exception)
        {
            if (exception is not null)
                Log.Warn(LogTag, $"File Shuttle descriptor closed with an error: {exception.Message}");

            service.CompleteTrackedOperation();
        }
    }
}
