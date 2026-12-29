using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Android.Content;
using Java.Lang;
using Boolean = Java.Lang.Boolean;
using Math = System.Math;
using Object = Java.Lang.Object;
using String = Java.Lang.String;
using StringBuilder = System.Text.StringBuilder;

namespace Agnosia.Android.Platform;

public static class AuthenticationUtility
{
    private const string IntentSignaturePayloadVersion = "AGNOSIA_INTENT_SIGNATURE_1";
    private const string ExtraAuthKey = "auth_key";
    private const string ExtraSignature = "signature";
    private const string ExtraTimestamp = "timestamp";
    private static readonly TimeSpan IntentSignatureMaximumAge = TimeSpan.FromSeconds(30);

    public static void SignIntent(Intent intent)
    {
        var key = GetExistingKey();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("No stored Agnosia authentication key is available.");

        intent.RemoveExtra(ExtraAuthKey);
        intent.RemoveExtra(ExtraSignature);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        intent.PutExtra(ExtraTimestamp, timestamp);
        intent.PutExtra(ExtraSignature, SignPayload(key, CreateIntentSignaturePayload(intent, timestamp)));
    }

    public static string? GetExistingKey()
    {
        return TryGetValidStoredKey(false, out var key) ? key : null;
    }

    public static string CreateAndStoreKey()
    {
        var key = AuthenticationKeyMaterial.Create();
        ServiceRegistry.GetRequiredService<LocalStorageManager>().SetString(StorageKeys.AuthKey, key);
        return key;
    }

    public static bool TryStoreProvisioningKey(string? key)
    {
        if (!AuthenticationKeyMaterial.IsValid(key)) return false;

        ServiceRegistry.GetRequiredService<LocalStorageManager>().SetString(StorageKeys.AuthKey, key);
        return true;
    }

    public static bool TryStoreProvisioningAuthKey(Intent? intent)
    {
        return TryStoreProvisioningKey(AndroidProvisioningApi.GetProvisioningAuthKey(intent));
    }

    private static string SignPayload(string hexKey, string payload)
    {
        var keyBytes = Convert.FromHexString(hexKey);
        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        return Convert.ToHexString(HMACSHA256.HashData(keyBytes, payloadBytes));
    }

    private static bool IsFreshTimestamp(long timestamp)
    {
        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - timestamp;
        return age >= 0 && age <= IntentSignatureMaximumAge.TotalMilliseconds;
    }

    private static bool FixedTimeEqualsHex(string? actualHex, string expectedHex)
    {
        if (string.IsNullOrWhiteSpace(actualHex)) return false;

        try
        {
            var actualBytes = Convert.FromHexString(actualHex);
            var expectedBytes = Convert.FromHexString(expectedHex);
            if (actualBytes.Length == expectedBytes.Length)
                return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
            
            var paddedActual = new byte[expectedBytes.Length];
            Array.Copy(actualBytes, paddedActual, Math.Min(actualBytes.Length, paddedActual.Length));
            CryptographicOperations.FixedTimeEquals(paddedActual, expectedBytes);
            return false;

        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static bool CheckIntent(Intent? intent)
        => CheckIntent(intent, out _);

    public static bool CheckIntent(Intent? intent, out string failureReason)
    {
        failureReason = "missing_intent";
        if (intent is null) return false;

        failureReason = "missing_or_invalid_key";
        if (!TryGetValidStoredKey(true, out var key)) return false;

        var intentTimestamp = intent.GetLongExtra(ExtraTimestamp, 0);
        failureReason = $"expired_or_future_timestamp; ageMs={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - intentTimestamp}";
        if (!IsFreshTimestamp(intentTimestamp)) return false;

        var signature = intent.GetStringExtra(ExtraSignature);
        try
        {
            var expectedSignature = SignPayload(key, CreateIntentSignaturePayload(intent, intentTimestamp));
            var valid = FixedTimeEqualsHex(signature, expectedSignature);
            failureReason = valid ? string.Empty : "signature_mismatch";
            return valid;
        }
        catch (NotSupportedException)
        {
            failureReason = "unsupported_signed_extra";
            return false;
        }
    }

    public static void SignWorkAppFrozenCallback(Intent intent, string packageName, string launchId)
    {
        var key = GetExistingKey();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("No stored Agnosia authentication key is available.");

        intent.PutExtra(AndroidCommandContract.ExtraCallbackPackage, packageName);
        intent.PutExtra(AndroidCommandContract.ExtraCallbackLaunchId, launchId);
        intent.PutExtra(
            AndroidCommandContract.ExtraCallbackSignature,
            SignPayload(key, WorkAppFrozenCallbackPayload.Create(packageName, launchId)));
    }

    public static bool CheckWorkAppFrozenCallback(Intent? intent)
    {
        if (intent is null
            || !string.Equals(intent.Action, AgnosiaActions.WorkAppFrozen, StringComparison.Ordinal))
            return false;

        var packageName = intent.GetStringExtra(AndroidCommandContract.ExtraCallbackPackage);
        if (string.IsNullOrWhiteSpace(packageName)) return false;

        var key = GetExistingKey();
        if (string.IsNullOrWhiteSpace(key)) return false;

        var launchId = intent.GetStringExtra(AndroidCommandContract.ExtraCallbackLaunchId);
        var signature = intent.GetStringExtra(AndroidCommandContract.ExtraCallbackSignature);
        var payload = string.IsNullOrWhiteSpace(launchId)
            ? WorkAppFrozenCallbackPayload.CreateLegacy(packageName)
            : WorkAppFrozenCallbackPayload.Create(packageName, launchId);
        var expectedSignature = SignPayload(key, payload);
        return FixedTimeEqualsHex(signature, expectedSignature);
    }

    public static void Reset()
    {
        ServiceRegistry.GetRequiredService<LocalStorageManager>().Remove(StorageKeys.AuthKey);
    }

    private static bool TryGetValidStoredKey(bool removeMissingKey, out string key)
    {
        var storage = ServiceRegistry.GetRequiredService<LocalStorageManager>();
        var storedKey = storage.GetString(StorageKeys.AuthKey);
        if (string.IsNullOrWhiteSpace(storedKey))
        {
            if (removeMissingKey) storage.Remove(StorageKeys.AuthKey);

            key = null!;
            return false;
        }

        if (AuthenticationKeyMaterial.IsValid(storedKey))
        {
            key = storedKey;
            return true;
        }

        storage.Remove(StorageKeys.AuthKey);
        key = null!;
        return false;
    }

    private static string CreateIntentSignaturePayload(Intent intent, long timestamp)
    {
        var payload = new StringBuilder();
        payload.Append(IntentSignaturePayloadVersion).Append('\n');
        payload.Append(intent.Action ?? string.Empty).Append('\n');
        payload.Append(timestamp.ToString(CultureInfo.InvariantCulture)).Append('\n');

        var extras = intent.Extras;
        if (extras is null) return payload.ToString();

        var keys = extras.KeySet();
        if (keys is null) return payload.ToString();

        foreach (var key in keys
                     .Where(IsSignedExtra)
                     .Order(StringComparer.Ordinal))
            payload.Append(key).Append('=').Append(EncodeExtraValue(extras, key)).Append('\n');

        return payload.ToString();
    }

    private static bool IsSignedExtra(string key)
    {
        return !string.Equals(key, ExtraAuthKey, StringComparison.Ordinal)
               && !string.Equals(key, ExtraSignature, StringComparison.Ordinal)
               && !string.Equals(key, ExtraTimestamp, StringComparison.Ordinal)
               && !string.Equals(key, AndroidCommandContract.ExtraFileShuttleCallbackMessenger, StringComparison.Ordinal)
               && !string.Equals(key, AndroidCommandContract.ExtraCommandResultCallback, StringComparison.Ordinal)
               && !string.Equals(key, AndroidCommandContract.ExtraLaunchAcknowledgement, StringComparison.Ordinal)
               && !string.Equals(key, AndroidCommandContract.ExtraParentFrozenCallback, StringComparison.Ordinal);
    }

    private static string EncodeExtraValue(Bundle extras, string key)
    {
        return IntentSignatureValueEncoder.Encode(ReadExtraValue(extras, key));
    }

    private static object? ReadExtraValue(Bundle extras, string key)
    {
        object? value = extras.Get(key);
        if (value is Object javaObject)
        {
            if (javaObject.Class.Name == "[Ljava.lang.String;") return extras.GetStringArray(key);
            if (javaObject.Class.Name == "[B") return extras.GetByteArray(key);
        }

        return value switch
        {
            // Binder handles have no portable byte representation. Bind this optional
            // callback to its creator, type and immutability, alongside the signed launch ID.
            PendingIntent { IsBroadcast: true, IsImmutable: true } callback
                when key is AndroidCommandContract.ExtraWidgetHideFailure or AndroidCommandContract.ExtraWidgetHideConfirmed
                    or AndroidCommandContract.ExtraWidgetProfileCallback =>
                new Dictionary<string, object?>
                {
                    ["immutableBroadcast"] = true,
                    ["creatorPackage"] = callback.CreatorPackage,
                    ["creatorUid"] = callback.CreatorUid
                },
            String text => text.ToString(),
            Boolean boolean => boolean.BooleanValue(),
            Integer number => number.IntValue(),
            Long number => number.LongValue(),
            Bundle bundle => (bundle.KeySet() ?? []).ToDictionary(
                nestedKey => nestedKey, nestedKey => ReadExtraValue(bundle, nestedKey), StringComparer.Ordinal),
            _ => value
        };
    }
}
