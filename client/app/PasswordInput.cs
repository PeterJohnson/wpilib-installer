using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Wpilib.Installer;

/// <summary>
/// A masked field whose automation value is write-only. Avalonia 12.1.1's
/// TextBoxAutomationPeer returns raw Text and publishes it in value-change events,
/// even when PasswordChar is set. Do not derive this peer from that implementation.
/// </summary>
internal sealed class PasswordInput : TextBox
{
    public PasswordInput() => PasswordChar = '●';

    protected override Type StyleKeyOverride => typeof(TextBox);

    protected override AutomationPeer OnCreateAutomationPeer() => new PasswordPeer(this);

    sealed class PasswordPeer(PasswordInput input) : ControlAutomationPeer(input), IValueProvider
    {
        public bool IsReadOnly => input.IsReadOnly;
        public string Value => string.Empty;

        public void SetValue(string? value)
        {
            if (input.IsReadOnly || !input.IsEffectivelyEnabled)
            {
                throw new InvalidOperationException("Password input is not editable");
            }
            input.Text = value;
        }

        protected override AutomationControlType GetAutomationControlTypeCore() =>
            AutomationControlType.Edit;

        protected override string GetLocalizedControlTypeCore() => T("password field");

        // Never export template children which could expose the text presenter.
        protected override IReadOnlyList<AutomationPeer> GetChildrenCore() => [];
    }

    internal void CheckAutomationPrivacy()
    {
        var peer = ControlAutomationPeer.CreatePeerForElement(this);
        Archive.Require(peer is IValueProvider, "Password input lost accessible editing");
        var provider = (IValueProvider)peer;
        Archive.Require(
            provider.Value == string.Empty && peer.GetChildren().Count == 0,
            "Password contents are exposed to accessibility clients"
        );
        // Inspect the same peer implementation with a populated, editable test
        // field. Never change or include the user's session credential in reports.
        var probe = new PasswordInput();
        var probePeer = ControlAutomationPeer.CreatePeerForElement(probe);
        var probeValue = (IValueProvider)probePeer;
        probeValue.SetValue("disposable-accessibility-fixture");
        Archive.Require(
            probe.Text == "disposable-accessibility-fixture"
                && probeValue.Value == string.Empty
                && probePeer.GetChildren().Count == 0,
            "Password automation read/write privacy regression"
        );
        probe.Text = "replacement-accessibility-fixture";
        Archive.Require(
            probeValue.Value == string.Empty,
            "Edited password leaked through accessibility"
        );
        probe.Text = null;
    }
}
