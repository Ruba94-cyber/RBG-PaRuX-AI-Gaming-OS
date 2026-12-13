using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views;

public sealed partial class SettingsView
{
    private void BindActiveCorporateRoleControls(ComboBox choice, Button? pinBlock, PairedDeviceInfo device,
        PrincipalRolePolicyStatus policy, PrincipalRoleEntry? saved, Func<bool> isCurrentRow,
        Action<bool>? fenceExplanation)
    {
        long view = _rolesExplanationGeneration;
        StackPanel? section = _rolesSection;
        CancellationTokenSource? active = null;
        void Retire()
        {
            active?.Cancel();
            choice.IsEnabled = false;
            if (pinBlock != null) pinBlock.IsEnabled = false;
        }
        _retireDeviceExplanations.Add(Retire);
        choice.Unloaded += (_, _) => Retire();

        async Task EditAsync(string role, bool pin, Control origin)
        {
            if (active != null || !origin.IsEnabled || !origin.IsLoaded || !isCurrentRow()
                || section is not { IsLoaded: true, Visibility: Visibility.Visible }
                || !ReferenceEquals(_rolesSection, section) || view != _rolesExplanationGeneration
                || origin.XamlRoot is not XamlRoot root || !ReferenceEquals(XamlRoot, root))
                return;
            if (!pin && role == (saved?.Role ?? PrincipalRoles.Blocked)) return;

            using var lifetime = new CancellationTokenSource();
            active = lifetime;
            choice.IsEnabled = false;
            if (pinBlock != null) pinBlock.IsEnabled = false;
            fenceExplanation?.Invoke(true);
            bool Owns() => !lifetime.IsCancellationRequested && view == _rolesExplanationGeneration &&
                isCurrentRow() && IsLoaded && origin.IsLoaded && section.IsLoaded
                && section.Visibility == Visibility.Visible && ReferenceEquals(_rolesSection, section)
                && ReferenceEquals(XamlRoot, root) && ReferenceEquals(origin.XamlRoot, root)
                && ReferenceEquals(section.XamlRoot, root);

            var edit = CorporateActiveDeviceRoleEdit.TryCreate(device, policy, saved, role, pin);
            bool confirmed = false;
            try
            {
                if (edit is not null)
                    confirmed = await edit.ApplyAsync(OwnerRecordsClient.Current.ReviewCorporateDeviceAsync,
                        OwnerRecordsClient.Current.SetRoleAsync, Owns, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
            catch (Exception) { /* Refusal or lost receipt: show current state, not success. */ }
            finally { active = null; }
            if (!Owns()) return;
            await RefreshRolesAsync(confirmed ? null : DescribeActiveCorporateRoleEdit(pin, false), reviewedActiveEdit: edit);
        }

        if (pinBlock != null)
            pinBlock.Click += async (_, _) => await EditAsync(PrincipalRoles.Blocked, pin: true, origin: pinBlock);
        choice.SelectionChanged += async (_, _) =>
        {
            if (choice.SelectedItem is ComboBoxItem { Tag: string role })
                await EditAsync(role, pin: false, origin: choice);
        };
    }

    private static string DescribeActiveCorporateRoleEdit(bool pin, bool confirmed) => confirmed
        ? pin
            ? T("The explicit block was confirmed for this pairing.", "Il blocco esplicito è confermato per questo abbinamento.")
            : T("The saved role was confirmed for this pairing.", "Il ruolo salvato è confermato per questo abbinamento.")
        : pin
            ? T("Could not confirm an explicit block for this pairing.", "Impossibile confermare un blocco esplicito per questo abbinamento.")
            : T("Could not confirm the role change for this pairing.", "Impossibile confermare la modifica del ruolo per questo abbinamento.");
}
