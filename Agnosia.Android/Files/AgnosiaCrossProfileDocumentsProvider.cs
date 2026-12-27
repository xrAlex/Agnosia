using _Microsoft.Android.Resource.Designer;
using Android;
using Android.Content;
using Android.Content.Res;
using Android.Database;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Log = Agnosia.Android.Api.Logging.AgnosiaLog;

namespace Agnosia.Android.Files;

[ContentProvider(
    [AgnosiaFileShuttleContract.Authority],
    Name = AgnosiaFileShuttleContract.ProviderComponentName,
    Exported = true,
    Enabled = false,
    GrantUriPermissions = true,
    Permission = Manifest.Permission.ManageDocuments)]
[IntentFilter(["android.content.action.DOCUMENTS_PROVIDER"])]
public sealed class AgnosiaCrossProfileDocumentsProvider : DocumentsProvider
{
    private const string LogTag = "AgnosiaDocumentsProvider";
    private static readonly TimeSpan ProviderRequestTimeout = TimeSpan.FromSeconds(2);

    private static readonly string[] DefaultRootProjection =
    [
        DocumentsContract.Root.ColumnRootId,
        DocumentsContract.Root.ColumnDocumentId,
        DocumentsContract.Root.ColumnIcon,
        DocumentsContract.Root.ColumnTitle,
        DocumentsContract.Root.ColumnFlags,
        DocumentsContract.Root.ColumnAvailableBytes
    ];

    private static readonly string[] DefaultDocumentProjection =
    [
        DocumentsContract.Document.ColumnDocumentId,
        DocumentsContract.Document.ColumnDisplayName,
        DocumentsContract.Document.ColumnFlags,
        DocumentsContract.Document.ColumnMimeType,
        DocumentsContract.Document.ColumnSize,
        DocumentsContract.Document.ColumnLastModified
    ];

    public override bool OnCreate()
    {
        if (Context is not null) AgnosiaRuntime.Initialize(Context);
        return true;
    }

    public override ICursor QueryRoots(string[]? projection)
    {
        var cursor = new MatrixCursor(projection ?? DefaultRootProjection);
        if (!IsProviderReady()) return cursor;

        var row = cursor.NewRow()
                  ?? throw new InvalidOperationException("Android did not create a DocumentsUI root row.");
        row.Add(DocumentsContract.Root.ColumnRootId, AgnosiaFileShuttleContract.DummyRoot);
        row.Add(DocumentsContract.Root.ColumnDocumentId, AgnosiaFileShuttleContract.DummyRoot);
        row.Add(DocumentsContract.Root.ColumnIcon, ResourceConstant.Mipmap.ic_launcher);
        row.Add(DocumentsContract.Root.ColumnTitle, GetRootTitle());
        row.Add(
            DocumentsContract.Root.ColumnFlags,
            (int)(DocumentRootFlags.SupportsCreate
                  | DocumentRootFlags.LocalOnly
                  | DocumentRootFlags.SupportsIsChild));
        if (cursor.GetColumnIndex(DocumentsContract.Root.ColumnAvailableBytes) >= 0)
        {
            try
            {
                if (TryGetReadyClient(out var client)
                    && client.LoadAvailableBytes(ProviderRequestTimeout) is { } availableBytes)
                    row.Add(DocumentsContract.Root.ColumnAvailableBytes, availableBytes);
            }
            catch (Exception exception)
            {
                // Unknown space stays null; a metadata failure must not hide the root.
                Log.Warn(LogTag, $"Failed to read File Shuttle available space: {exception.Message}");
            }
        }
        return cursor;
    }

    public override ICursor QueryDocument(string? documentId, string[]? projection)
    {
        var cursor = new MatrixCursor(projection ?? DefaultDocumentProjection);
        if (string.IsNullOrWhiteSpace(documentId)) return cursor;

        try
        {
            if (string.Equals(documentId, AgnosiaFileShuttleContract.DummyRoot, StringComparison.Ordinal))
            {
                IncludeFile(cursor, CreateRootDocumentInfo());
                return cursor;
            }

            if (TryGetReadyClient(out var client)
                && client.LoadFileMeta(documentId, ProviderRequestTimeout, requireConnected: true) is { } info)
                IncludeFile(cursor, info);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to query File Shuttle document {documentId}: {exception.Message}");
        }

        return cursor;
    }

    public override ICursor QueryChildDocuments(string? parentDocumentId, string[]? projection, string? sortOrder)
    {
        var cursor = new MatrixCursor(projection ?? DefaultDocumentProjection);
        if (string.IsNullOrWhiteSpace(parentDocumentId))
            throw new Java.IO.FileNotFoundException("File Shuttle directory id is missing.");

        try
        {
            cursor.SetNotificationUri(
                Context?.ContentResolver,
                DocumentsContract.BuildDocumentUri(AgnosiaFileShuttleContract.Authority, parentDocumentId));

            if (!TryGetReadyClient(out var client))
                throw new InvalidOperationException("File Shuttle bridge is unavailable.");

            foreach (var info in client.LoadFiles(parentDocumentId, ProviderRequestTimeout, requireConnected: true))
                IncludeFile(cursor, info);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to query File Shuttle children for {parentDocumentId}: {exception.Message}");
            throw new Java.IO.FileNotFoundException("File Shuttle could not read this directory.");
        }

        return cursor;
    }

    public override ParcelFileDescriptor OpenDocument(
        string? documentId,
        string? mode,
        CancellationSignal? signal)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            throw new Java.IO.FileNotFoundException("File Shuttle document id is missing.");

        try
        {
            if (!TryGetReadyClient(out var client))
                throw new InvalidOperationException("File Shuttle bridge is unavailable.");

            return client.OpenFile(documentId, mode ?? "r", signal, ProviderRequestTimeout, requireConnected: true);
        }
        catch (global::Android.OS.OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to open File Shuttle document {documentId}: {exception.Message}");
            throw new Java.IO.FileNotFoundException("File Shuttle could not open this document.");
        }
    }

    public override AssetFileDescriptor? OpenDocumentThumbnail(
        string? documentId,
        Point? sizeHint,
        CancellationSignal? signal)
    {
        if (string.IsNullOrWhiteSpace(documentId)) return null;

        try
        {
            if (!TryGetReadyClient(out var client)) return null;

            var descriptor = client.OpenThumbnail(
                documentId,
                sizeHint ?? new Point(128, 128),
                ProviderRequestTimeout,
                requireConnected: true);
            return descriptor is null
                ? null
                : new AssetFileDescriptor(descriptor, 0, AssetFileDescriptor.UnknownLength);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to open File Shuttle thumbnail {documentId}: {exception.Message}");
            return null;
        }
    }

    public override string CreateDocument(string? parentDocumentId, string? mimeType, string? displayName)
    {
        if (string.IsNullOrWhiteSpace(parentDocumentId) || string.IsNullOrWhiteSpace(displayName))
            throw new Java.IO.FileNotFoundException("File Shuttle parent id or display name is missing.");

        try
        {
            if (!TryGetReadyClient(out var client))
                throw new InvalidOperationException("File Shuttle bridge is unavailable.");

            var documentId = client.CreateFile(
                parentDocumentId,
                mimeType ?? "application/octet-stream",
                displayName,
                ProviderRequestTimeout,
                requireConnected: true);
            if (string.IsNullOrWhiteSpace(documentId))
                throw new InvalidOperationException("File Shuttle did not confirm document creation.");
            NotifyDocumentChanged(parentDocumentId);
            return documentId;
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to create File Shuttle document under {parentDocumentId}: {exception.Message}");
            throw new Java.IO.FileNotFoundException("File Shuttle could not create this document.");
        }
    }

    public override void DeleteDocument(string? documentId)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            throw new Java.IO.FileNotFoundException("File Shuttle document id is missing.");

        try
        {
            if (!TryGetReadyClient(out var client))
                throw new InvalidOperationException("File Shuttle bridge is unavailable.");

            var parentId = client.DeleteFile(documentId, ProviderRequestTimeout, requireConnected: true);
            NotifyDocumentChanged(parentId);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to delete File Shuttle document {documentId}: {exception.Message}");
            throw new Java.IO.FileNotFoundException("File Shuttle could not delete this document completely.");
        }
    }

    public override bool IsChildDocument(string? parentDocumentId, string? documentId)
    {
        if (string.IsNullOrWhiteSpace(parentDocumentId) || string.IsNullOrWhiteSpace(documentId)) return false;

        try
        {
            return TryGetReadyClient(out var client)
                   && client.IsChildOf(parentDocumentId, documentId, ProviderRequestTimeout, requireConnected: true);
        }
        catch (Exception exception)
        {
            Log.Warn(LogTag, $"Failed to check File Shuttle child document: {exception.Message}");
            return false;
        }
    }

    private bool IsProviderReady()
    {
        var context = Context;
        return context is not null
               && ServiceRegistry.GetRequiredService<LocalStorageManager>().GetBoolean(StorageKeys.CrossProfileFileShuttleEnabled)
               && AndroidPermissionApi.HasAllFilesAccess(context);
    }

    private AgnosiaFileShuttleMessengerClient GetClient()
    {
        return Context is null 
            ? throw new InvalidOperationException("DocumentsProvider context is unavailable.") 
            : AgnosiaFileShuttleClientBroker.GetClient(Context);
    }

    private bool TryGetReadyClient(out AgnosiaFileShuttleMessengerClient client)
    {
        if (IsProviderReady())
        {
            client = GetClient();
            if (!client.IsConnected && !client.CanReconnect)
            {
                Log.Warn(LogTag, "File Shuttle provider has no preconnected bridge; manual Files launches are best-effort on Android 14+ because background activity starts can be blocked.");
                client = null!;
                return false;
            }

            return true;
        }

        client = null!;
        return false;
    }

    private string GetRootTitle()
    {
        return Context is not null && AgnosiaUtilities.IsProfileOwner(Context)
            ? "Личный профиль"
            : "Рабочий профиль";
    }

    private void NotifyDocumentChanged(string documentId)
    {
        var uri = DocumentsContract.BuildDocumentUri(AgnosiaFileShuttleContract.Authority, documentId);
        if (uri is not null) Context?.ContentResolver?.NotifyChange(uri, null);
    }

    private static void IncludeFile(MatrixCursor cursor, AgnosiaFileShuttleDocumentInfo info)
    {
        var row = cursor.NewRow()
                  ?? throw new InvalidOperationException("Android did not create a DocumentsUI document row.");
        row.Add(DocumentsContract.Document.ColumnDocumentId, info.DocumentId);
        row.Add(DocumentsContract.Document.ColumnDisplayName, info.DisplayName);
        row.Add(DocumentsContract.Document.ColumnFlags, info.Flags);
        row.Add(DocumentsContract.Document.ColumnMimeType, info.MimeType);
        row.Add(DocumentsContract.Document.ColumnSize, info.Size);
        row.Add(DocumentsContract.Document.ColumnLastModified, info.LastModified);
    }

    private AgnosiaFileShuttleDocumentInfo CreateRootDocumentInfo()
    {
        return new AgnosiaFileShuttleDocumentInfo(
            AgnosiaFileShuttleContract.DummyRoot,
            GetRootTitle(),
            DocumentsContract.Document.MimeTypeDir,
            0,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            (int)DocumentContractFlags.DirSupportsCreate);
    }
}
