using Agnosia.Android.Packages;
using Xunit;

namespace Agnosia.Unit.Android.Packages;

public sealed class WorkKeyboardPolicyTests
{
    [Fact]
    public void Shutdown_selection_can_replace_only_a_system_fallback_at_the_next_boot()
    {
        var previous = new TextKeyboard("old/.Ime", "old", false, true);
        var system = new TextKeyboard("system/.Ime", "system", true, true, DirectBootAware: true);
        var other = new TextKeyboard("other/.Ime", "other", false, true);
        var saved = new KeyboardAtShutdown(previous.Id, 7, system.Id);
        var inventory = new KeyboardInventory(system.Id, [system, previous, other]);

        Assert.Equal(saved, KeyboardAtShutdown.Capture(inventory with { SelectedId = previous.Id }, 7));
        Assert.Null(KeyboardAtShutdown.Capture(inventory, 7));
        Assert.Null(KeyboardAtShutdown.Capture(inventory with { SelectedId = previous.Id }, -1));
        Assert.Null(KeyboardAtShutdown.Capture(null, 7));
        var secondSystem = new TextKeyboard("second/.Ime", "second", true, true, DirectBootAware: true);
        var multiple = new KeyboardInventory(previous.Id, [previous, system, secondSystem]);
        var uncertain = KeyboardAtShutdown.Capture(multiple, 7);
        Assert.NotNull(uncertain);
        Assert.Null(uncertain.GetRestoreTarget(multiple with { SelectedId = system.Id }, 8));
        Assert.Null(saved.GetRestoreTarget(multiple with { SelectedId = secondSystem.Id }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { Keyboards = [previous, system with { DirectBootAware = false }] }, 8));
        Assert.Same(previous, saved.GetRestoreTarget(inventory, 8));
        Assert.Same(previous, saved.GetRestoreTarget(inventory with { SelectedId = null }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { SelectedId = previous.Id }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { SelectedId = other.Id }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { SelectedId = "other/.Voice" }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { Keyboards = [system] }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { Keyboards = [system, previous with { Enabled = false }] }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory with { Keyboards = [system, previous with { DirectBootAware = true }] }, 8));
        Assert.Null(saved.GetRestoreTarget(inventory, 7));
        Assert.Null(saved.GetRestoreTarget(inventory, 9));
        Assert.Null(saved.GetRestoreTarget(inventory, -1));
        Assert.Null(new KeyboardAtShutdown(previous.Id, -1, system.Id).GetRestoreTarget(inventory, 0));
    }

    [Fact]
    public void A_late_settings_result_cannot_switch_keyboards_after_timeout_or_a_new_command()
    {
        var command = Guid.NewGuid();
        var request = new KeyboardRequest(command, "pkg/.Ime", "old/.Ime", 1500);
        Assert.True(request.IsCurrent(command, 1499));
        Assert.False(request.IsCurrent(command, 1500));
        Assert.False(request.IsCurrent(command, 2500));
        Assert.False(request.IsCurrent(Guid.NewGuid(), 1200));
        Assert.False((request with { Deadline = 0 }).IsCurrent(command, 100));
    }

    [Theory]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 2)]
    public void Untrusted_services_are_never_text_keyboards(bool exported, bool protectedService, int subtypes)
    {
        Assert.False(KeyboardInventory.IsTextKeyboard(exported, protectedService, subtypes,
            _ => throw new InvalidOperationException("Untrusted service must not be inspected.")));
    }

    [Fact]
    public void A_service_without_static_subtypes_can_supply_text_dynamically()
    {
        Assert.True(KeyboardInventory.IsTextKeyboard(true, true, 0,
            _ => throw new InvalidOperationException("No static subtypes.")));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void Only_a_non_auxiliary_text_subtype_qualifies(bool first, bool second, bool third)
    {
        var subtypes = new[] { first, second, third };
        Assert.Equal(first || second || third,
            KeyboardInventory.IsTextKeyboard(true, true, subtypes.Length, i => subtypes[i]));
    }

    [Theory]
    [InlineData("keyboard", false, true)]
    [InlineData("Keyboard", false, true)]
    [InlineData("keyboard", true, false)]
    [InlineData("voice", true, false)]
    [InlineData("voice", false, false)]
    [InlineData("handwriting", false, false)]
    [InlineData(null, false, false)]
    public void Text_mode_excludes_auxiliary_voice_and_handwriting_services(string? mode, bool auxiliary, bool expected)
    {
        Assert.Equal(expected, KeyboardInventory.IsTextSubtype(mode, auxiliary));
    }

    [Fact]
    public void Removal_waits_for_the_full_method_registry_and_a_valid_selection()
    {
        var inventory = new KeyboardInventory("system/.Ime", [],
            new HashSet<string> { "system/.Ime", "removed/.Voice" });
        Assert.False(inventory.IsRemovalSettled("removed"));
        var updated = inventory with { RegisteredIds = new HashSet<string> { "system/.Ime", "removed.extra/.Ime" } };
        Assert.True(updated.IsRemovalSettled("removed"));
        Assert.False((updated with { SelectedId = "removed/.Voice" }).IsRemovalSettled("removed"));
        Assert.False((updated with { SelectedId = "missing/.Ime" }).IsRemovalSettled("removed"));
        Assert.False((updated with { SelectedId = null }).IsRemovalSettled("removed"));
        Assert.False((updated with { RegisteredIds = null }).IsRemovalSettled("removed"));
    }

    [Fact]
    public void Removing_a_work_keyboard_keeps_other_choices_and_only_uses_an_enabled_system_fallback()
    {
        var removed = new TextKeyboard("removed/.Ime", "removed", false, true);
        var system = new TextKeyboard("system/.Ime", "system", true, true);
        var disabled = new TextKeyboard("disabled/.Ime", "disabled", true, false);
        var other = new TextKeyboard("other/.Ime", "other", false, true);
        var inventory = new KeyboardInventory(removed.Id, [disabled, other, system]);
        Assert.Same(system, inventory.FallbackAfterRemoval(removed.PackageName));
        Assert.Same(system, (inventory with { SelectedId = null }).FallbackAfterRemoval(removed.PackageName));
        Assert.Null((inventory with { SelectedId = other.Id }).FallbackAfterRemoval(removed.PackageName));
        Assert.Null((inventory with { SelectedId = "custom/.Voice" }).FallbackAfterRemoval(removed.PackageName));
        Assert.Null((inventory with { Keyboards = [disabled, other] }).FallbackAfterRemoval(removed.PackageName));
        Assert.Null(new KeyboardInventory(system.Id, [system]).FallbackAfterRemoval(system.PackageName));
    }

    [Fact]
    public void Move_preserves_the_current_input_method_even_if_the_registry_is_temporarily_empty()
    {
        var inventory = new KeyboardInventory("pkg.ime/.Service", []);
        Assert.True(inventory.IsSelectedPackage("pkg.ime"));
        Assert.False(inventory.IsSelectedPackage("pkg"));
        Assert.False(inventory.IsSelectedPackage("pkg.ime.other"));
        Assert.False(new KeyboardInventory(null, []).IsSelectedPackage("pkg.ime"));
    }

    [Fact]
    public void A_restore_can_only_request_a_keyboard_from_the_same_work_package()
    {
        Assert.Equal("pkg/.Ime", KeyboardInventory.ReadRestoredId("\"pkg/.Ime\"", "pkg"));
        Assert.Null(KeyboardInventory.ReadRestoredId("\"pkg.extra/.Ime\"", "pkg"));
        Assert.Null(KeyboardInventory.ReadRestoredId("\"other/.Ime\"", "pkg"));
        Assert.Null(KeyboardInventory.ReadRestoredId("\"pkg/\"", "pkg"));
        Assert.Null(KeyboardInventory.ReadRestoredId("malformed", "pkg"));
        Assert.Null(KeyboardInventory.ReadRestoredId(null, "pkg"));
    }

    [Fact]
    public void Copy_uses_only_the_exact_package_and_prefers_the_selected_service()
    {
        var other = new TextKeyboard("other/.Ime", "other", false, true);
        var disabled = new TextKeyboard("pkg/.Disabled", "pkg", false, false);
        var enabled = new TextKeyboard("pkg/.Enabled", "pkg", false, true);
        var selected = new TextKeyboard("pkg/.Selected", "pkg", false, true);
        var inventory = new KeyboardInventory(selected.Id, [other, disabled, enabled, selected]);

        Assert.Same(selected, inventory.ForPackage("pkg"));
        Assert.Null(inventory.ForPackage("pkg.extra"));
        Assert.Null(inventory.ForPackage("PKG"));
    }

    [Fact]
    public void Copy_prefers_an_enabled_service_when_the_package_is_not_selected()
    {
        var disabled = new TextKeyboard("pkg/.Disabled", "pkg", false, false);
        var enabled = new TextKeyboard("pkg/.Enabled", "pkg", false, true);
        var inventory = new KeyboardInventory("other/.Ime", [disabled, enabled]);

        Assert.Same(enabled, inventory.ForPackage("pkg"));
        Assert.Same(enabled, new KeyboardInventory(disabled.Id, [disabled, enabled]).ForPackage("pkg"));
    }

    [Fact]
    public void Onboarding_preserves_the_working_selection_even_when_another_is_preferred()
    {
        var selected = new TextKeyboard("chosen/.Ime", "chosen", false, true);
        var preferred = new TextKeyboard("personal/.Ime", "personal", false, true);
        var inventory = new KeyboardInventory(selected.Id, [preferred, selected]);

        Assert.Same(selected, inventory.Selected);
        Assert.Same(selected, inventory.ChooseForOnboarding(preferred.Id));
    }

    [Fact]
    public void Onboarding_prefers_the_enabled_personal_keyboard_over_system()
    {
        var system = new TextKeyboard("system/.Ime", "system", true, true);
        var preferred = new TextKeyboard("personal/.Ime", "personal", false, true);
        var inventory = new KeyboardInventory(null, [system, preferred]);

        Assert.Same(preferred, inventory.ChooseForOnboarding(preferred.Id));
    }

    [Fact]
    public void Onboarding_uses_an_enabled_system_keyboard_when_personal_is_unavailable()
    {
        var disabled = new TextKeyboard("personal/.Ime", "personal", false, false);
        var other = new TextKeyboard("other/.Ime", "other", false, true);
        var system = new TextKeyboard("system/.Ime", "system", true, true);
        var inventory = new KeyboardInventory(null, [disabled, other, system]);

        Assert.Same(system, inventory.ChooseForOnboarding(disabled.Id));
    }

    [Fact]
    public void Onboarding_uses_a_single_enabled_candidate_but_never_an_arbitrary_or_disabled_one()
    {
        var first = new TextKeyboard("first/.Ime", "first", false, true);
        var second = new TextKeyboard("second/.Ime", "second", false, true);
        var disabled = new TextKeyboard("disabled/.Ime", "disabled", true, false);

        Assert.Same(first, new KeyboardInventory(null, [disabled, first]).ChooseForOnboarding(disabled.Id));
        Assert.Null(new KeyboardInventory(null, [first, second, disabled]).ChooseForOnboarding(disabled.Id));
        Assert.Null(new KeyboardInventory(null, [disabled]).ChooseForOnboarding(disabled.Id));
        Assert.Null(new KeyboardInventory(null, []).ChooseForOnboarding(null));
    }

    [Fact]
    public void Repeat_copy_never_changes_an_existing_method_even_if_it_is_not_a_text_keyboard()
    {
        Assert.True(new KeyboardInventory(null, []).CanSelectOnRepeatCopy);
        Assert.True(new KeyboardInventory("", []).CanSelectOnRepeatCopy);
        Assert.False(new KeyboardInventory("handwriting/.Ime", []).CanSelectOnRepeatCopy);
    }

    [Fact]
    public void Settings_accepts_a_working_fallback_only_when_no_specific_keyboard_was_requested()
    {
        var enabled = new TextKeyboard("system/.Ime", "system", true, true);
        var target = new TextKeyboard("new/.Ime", "new", false, false);
        var inventory = new KeyboardInventory(enabled.Id, [enabled, target]);
        Assert.Same(enabled, inventory.ConfirmedKeyboard(null));
        Assert.Null(inventory.ConfirmedKeyboard(target.Id));
        Assert.Null(inventory.ConfirmedKeyboard("other/.Ime"));
        Assert.Null(new KeyboardInventory(null, [target]).ConfirmedKeyboard(null));
        var updated = inventory with { Keyboards = [enabled, target with { Enabled = true }] };
        Assert.Equal(target.Id, updated.ConfirmedKeyboard(target.Id)?.Id);
    }

    [Fact]
    public void Confirmation_selects_only_an_enabled_target_without_overwriting_a_new_user_choice()
    {
        var previous = new TextKeyboard("previous/.Ime", "previous", true, true);
        var target = new TextKeyboard("target/.Ime", "target", false, true);
        var userChoice = new TextKeyboard("user/.Ime", "user", false, true);
        var keyboards = new[] { previous, target, userChoice };

        Assert.True(new KeyboardInventory(previous.Id, keyboards).ShouldSelectAfterConfirmation(target.Id, previous.Id));
        Assert.True(new KeyboardInventory(null, keyboards).ShouldSelectAfterConfirmation(target.Id, null));
        Assert.False(new KeyboardInventory(userChoice.Id, keyboards).ShouldSelectAfterConfirmation(target.Id, previous.Id));
        Assert.False(new KeyboardInventory("other/.Handwriting", keyboards)
            .ShouldSelectAfterConfirmation(target.Id, previous.Id));
        Assert.False(new KeyboardInventory(target.Id, keyboards).ShouldSelectAfterConfirmation(target.Id, previous.Id));
        Assert.False(new KeyboardInventory(previous.Id, [previous, target with { Enabled = false }])
            .ShouldSelectAfterConfirmation(target.Id, previous.Id));
        Assert.False(new KeyboardInventory(previous.Id, [previous])
            .ShouldSelectAfterConfirmation(target.Id, previous.Id));
    }
}
