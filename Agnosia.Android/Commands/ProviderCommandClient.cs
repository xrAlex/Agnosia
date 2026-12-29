using Android.Content;
using Android.OS;
using Uri = Android.Net.Uri;

namespace Agnosia.Android.Commands;

internal sealed class ProviderCommandClient(Context context)
{
    private readonly BoundedCommandExecutor _executor = new(2);

    public Task<ProviderCommandMessage> CallAsync(ProviderCommandMessage request, CancellationToken cancellationToken,
        CommandDispatchState? dispatch = null)
    {
        var known = Enum.TryParse<AndroidCommandKind>(request.CommandKind, out var kind);
        var ordered = known && (ProviderCommandPolicy.IsMutation(kind) || kind == AndroidCommandKind.QueryPackageState);
        return _executor.RunAsync(() =>
        {
            var key = AuthenticationUtility.GetExistingKey() ?? throw new InvalidOperationException("Authentication key is missing.");
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now >= request.Deadline) throw new TimeoutException("Command expired before dispatch.");
            request = request with { Timestamp = now };
            using var bundle = ToBundle(ProviderCommandProtocol.Sign(request, key));
            using var uri = Uri.Parse(ProviderCommandProtocol.AccessUri(request.TargetUserId))!;
            var state = dispatch ?? new CommandDispatchState();
            Bundle? Send()
            {
                try { return CallProvider(uri, bundle, state, cancellationToken); }
                catch (DeadObjectException) when (known && ProviderCommandPolicy.CanRetryDisconnectedRead(kind))
                {
                    // Android can drop a synchronous call to a frozen work process.
                    // Reacquire once, preserving the signed request and original deadline.
                    cancellationToken.ThrowIfCancellationRequested();
                    if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= request.Deadline) throw;
                    return CallProvider(uri, bundle, state, cancellationToken);
                }
            }
            using var result = Send();
            var response = FromBundle(result);
            if (!ProviderCommandProtocol.Verify(response, key) || !ProviderCommandProtocol.MatchesReply(request, response))
                throw new ProviderAuthenticationException();
            return response;
        }, cancellationToken, ordered);
    }

    private Bundle? CallProvider(Uri uri, Bundle bundle, CommandDispatchState dispatch, CancellationToken cancellationToken)
    {
        // A stable reference makes Android kill the personal process along with
        // the work provider when the profile stops during a call.
        using var provider = context.ContentResolver?.AcquireUnstableContentProviderClient(uri)
            ?? throw new IOException("Work profile provider is unavailable.");
        try
        {
            return dispatch.Invoke(
                () => provider.Call(ProviderCommandProtocol.Method, null, bundle), cancellationToken);
        }
        finally { provider.Close(); }
    }

    public static Bundle ToBundle(ProviderCommandMessage message)
    {
        var bundle = new Bundle();
        try
        {
            bundle.PutString(ProviderCommandProtocol.BundleKey, ProviderCommandProtocol.Serialize(message));
            if (!message.IsResponse && message.CommandKind == nameof(AndroidCommandKind.QueryWidgetApps))
                Widgets.WidgetProfileSignal.Attach(bundle);
            CheckParcelSize(bundle);
            return bundle;
        }
        catch { bundle.Dispose(); throw; }
    }

    public static ProviderCommandMessage FromBundle(Bundle? bundle)
    {
        if (bundle is null) throw new IOException("Provider returned no response.");
        CheckParcelSize(bundle);
        return ProviderCommandProtocol.Deserialize(bundle.GetString(ProviderCommandProtocol.BundleKey)
            ?? throw new InvalidDataException("Provider message is missing."));
    }

    private static void CheckParcelSize(Bundle bundle)
    {
        using var parcel = Parcel.Obtain();
        parcel.WriteBundle(bundle);
        if (parcel.DataSize() > ProviderCommandProtocol.MaxMessageBytes)
            throw new InvalidDataException("Provider Parcel exceeds its budget.");
    }
}

internal sealed class ProviderAuthenticationException : Exception
{
    public ProviderAuthenticationException() : base("Provider response authentication failed.") { }
}
