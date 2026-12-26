namespace Agnosia.Android.Api.Platform;

public static class ApplicationHiddenPolicy
{
    public static bool Apply(bool hidden, Func<bool> read, Func<bool, bool> write, bool repairUnchangedPolicy) =>
        Apply(hidden, read, write, repairUnchangedPolicy, persistRestrictions: null);

    public static bool Apply(bool hidden, Func<bool> read, Func<bool, bool> write, bool repairUnchangedPolicy,
        Action? persistRestrictions)
    {
        write(hidden);
        if (read() != hidden)
        {
            if (!repairUnchangedPolicy) return false;

            // Android 14+ policy engine may remember a policy that no longer matches
            // PackageManager (for example after reinstall). Repeating it is a no-op.
            // Reset to the observed state first; never expose a confirmed hidden app.
            write(!hidden);
            write(hidden);
            if (read() != hidden) return false;
        }

        persistRestrictions?.Invoke();
        return true;
    }
}
