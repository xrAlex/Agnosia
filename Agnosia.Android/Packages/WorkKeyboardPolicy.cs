using System.Text.Json;
using Agnosia.Android.Commands;

namespace Agnosia.Android.Packages;

internal enum KeyboardSetup
{
    Onboarding,
    Copy,
    VerifyMove
}

internal sealed record TextKeyboard(string Id, string PackageName, bool IsSystem, bool Enabled,
    bool DirectBootAware = false);

internal sealed record KeyboardAtShutdown(string Id, int BootCount, string? SystemFallbackId)
{
    public static KeyboardAtShutdown? Capture(KeyboardInventory? inventory, int bootCount)
    {
        if (bootCount < 0 || inventory?.Selected is not { DirectBootAware: false } selected) return null;
        var fallbacks = inventory.Keyboards.Where(keyboard =>
            keyboard is { IsSystem: true, DirectBootAware: true, Enabled: true }).Take(2).ToArray();
        return new KeyboardAtShutdown(selected.Id, bootCount, fallbacks.Length == 1 ? fallbacks[0].Id : null);
    }

    public TextKeyboard? GetRestoreTarget(KeyboardInventory inventory, int currentBootCount)
    {
        // An IME unavailable until unlock can be replaced by a system fallback
        // during Direct Boot. Never replay an old choice across pauses or updates.
        if (BootCount < 0 || currentBootCount <= 0 || currentBootCount - 1 != BootCount
            || inventory.SelectedId == Id)
            return null;
        // Android does not tell us who made this choice. Only replace the sole
        // system fallback that was already enabled when the device shut down.
        if (!string.IsNullOrEmpty(inventory.SelectedId)
            && (inventory.SelectedId != SystemFallbackId
                || inventory.Selected is not { IsSystem: true, DirectBootAware: true }))
            return null;

        return inventory.Keyboards.FirstOrDefault(keyboard =>
            keyboard.Id == Id && keyboard.Enabled && !keyboard.DirectBootAware);
    }
}

internal sealed record KeyboardRequest(Guid Command, string? Id, string? PreviousSelection, long Deadline)
{
    public bool IsCurrent(Guid command, long now) => command == Command && now < Deadline;
}

internal sealed record KeyboardInventory(string? SelectedId, IReadOnlyList<TextKeyboard> Keyboards,
    IReadOnlySet<string>? RegisteredIds = null)
{
    public TextKeyboard? Selected => Keyboards.FirstOrDefault(keyboard => keyboard.Enabled && keyboard.Id == SelectedId);

    public TextKeyboard? ForPackage(string packageName) =>
        Keyboards.Where(keyboard => keyboard.PackageName == packageName)
            .OrderByDescending(keyboard => keyboard.Enabled)
            .ThenByDescending(keyboard => keyboard.Id == SelectedId)
            .FirstOrDefault();

    public static bool IsTextKeyboard(bool exported, bool requiresInputMethodPermission, int subtypeCount,
        Func<int, bool> isKeyboardSubtype)
    {
        if (!exported || !requiresInputMethodPermission) return false;
        // Android also accepts keyboards that declare their subtypes dynamically.
        if (subtypeCount == 0) return true;
        for (var index = 0; index < subtypeCount; index++)
            if (isKeyboardSubtype(index)) return true;
        return false;
    }

    public static bool IsTextSubtype(string? mode, bool auxiliary) =>
        !auxiliary && string.Equals(mode, "keyboard", StringComparison.OrdinalIgnoreCase);

    public bool IsSelectedPackage(string packageName) =>
        SelectedId?.StartsWith(packageName + "/", StringComparison.Ordinal) == true;

    public bool HasRegisteredMethod(string packageName) =>
        RegisteredIds?.Any(id => id.StartsWith(packageName + "/", StringComparison.Ordinal)) == true;

    public bool IsRemovalSettled(string packageName) =>
        !string.IsNullOrEmpty(SelectedId) && RegisteredIds?.Contains(SelectedId) == true
        && !HasRegisteredMethod(packageName);

    public TextKeyboard? FallbackAfterRemoval(string packageName)
    {
        if (!string.IsNullOrEmpty(SelectedId) && !IsSelectedPackage(packageName)) return null;
        return Keyboards.FirstOrDefault(keyboard => keyboard.PackageName != packageName
            && keyboard is { Enabled: true, IsSystem: true });
    }

    public static string? ReadRestoredId(string? payload, string packageName)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            var id = JsonSerializer.Deserialize(payload, CommandJsonContext.Default.String);
            return id is not null && id.StartsWith(packageName + "/", StringComparison.Ordinal)
                && id.Length > packageName.Length + 1 ? id : null;
        }
        catch (JsonException)
        {
            // Optional activation metadata cannot undo a confirmed restore.
            return null;
        }
    }

    public TextKeyboard? ChooseForOnboarding(string? preferredId)
    {
        if (Selected is { } current) return current;
        var enabled = Keyboards.Where(keyboard => keyboard.Enabled).ToArray();
        return enabled.FirstOrDefault(keyboard => keyboard.Id == preferredId)
               ?? enabled.FirstOrDefault(keyboard => keyboard.IsSystem)
               ?? (enabled.Length == 1 ? enabled[0] : null);
    }

    public TextKeyboard? ConfirmedKeyboard(string? requestedId) =>
        requestedId is null
            ? ChooseForOnboarding(null)
            : Keyboards.FirstOrDefault(keyboard => keyboard.Id == requestedId && keyboard.Enabled);

    public bool CanSelectOnRepeatCopy => string.IsNullOrEmpty(SelectedId);

    public bool ShouldSelectAfterConfirmation(string id, string? previousSelection)
    {
        // Settings may change the selected keyboard independently of the enable switch.
        // Respect a choice made while away, even if the user enabled our target as well.
        return SelectedId != id && (string.IsNullOrEmpty(SelectedId) || SelectedId == previousSelection)
               && Keyboards.Any(keyboard => keyboard.Id == id && keyboard.Enabled);
    }
}
