using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Wpilib.Installer;

/// <summary>Keep changing text available to assistive technology, including clipped text.</summary>
internal static class UiAccessibility
{
    public static void Text(TextBlock control, string description, bool announce = false)
    {
        AutomationProperties.SetHelpText(control, description);
        AutomationProperties.SetName(control, control.Text ?? "");
        if (announce)
        {
            AutomationProperties.SetLiveSetting(control, AutomationLiveSetting.Polite);
        }
        control.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBlock.TextProperty)
            {
                AutomationProperties.SetName(control, control.Text ?? "");
            }
        };
    }

    public static string Name(Control control) =>
        ControlAutomationPeer.CreatePeerForElement(control)?.GetName() ?? "";

    // Acceptance only: walk the framework's Tab/Shift+Tab focus traversal in the
    // real window. This does not claim OS screen-reader or physical-keyboard QA.
    public static JsonObject Audit(Window window, IEnumerable<Control> required)
    {
        var manager = window.FocusManager ?? throw new IOException("No window focus manager");
        var original = manager.GetFocusedElement();
        var controls = required
            .Where(c =>
                TopLevel.GetTopLevel(c) == window
                && c.IsEffectivelyVisible
                && c.IsEffectivelyEnabled
            )
            .ToArray();
        JsonObject Walk(NavigationDirection direction)
        {
            Archive.Require(controls.Length > 0, "No keyboard entry point");
            var first = direction == NavigationDirection.Next ? controls[0] : controls[^1];
            // Start at opposite real fields, then require every enabled field in
            // both traversals. Generic first/last discovery may use a nested focus scope.
            manager.Focus(first, NavigationMethod.Tab);
            Archive.Require(
                manager.GetFocusedElement() is Control entry
                    && TopLevel.GetTopLevel(entry) == window,
                "Keyboard entry did not stay in this window"
            );
            var seen = new HashSet<IInputElement>();
            while (manager.GetFocusedElement() is { } current && seen.Add(current))
            {
                Archive.Require(seen.Count <= 8192, "Unbounded keyboard focus traversal");
                // Route actual Tab key events. FocusManager's generic movement
                // API has different selection semantics for tab headers.
                current.RaiseEvent(
                    new KeyEventArgs
                    {
                        RoutedEvent = InputElement.KeyDownEvent,
                        Key = Key.Tab,
                        KeyModifiers =
                            direction == NavigationDirection.Previous
                                ? KeyModifiers.Shift
                                : KeyModifiers.None,
                    }
                );
            }
            var missing = controls.Where(c => !seen.Contains(c)).Select(Name).ToArray();
            Archive.Require(
                missing.Length == 0,
                "Keyboard cannot reach ("
                    + direction
                    + "): "
                    + string.Join(", ", missing)
                    + "; visited: "
                    + string.Join(
                        " -> ",
                        seen.OfType<Control>().Select(c => c.GetType().Name + ":" + Name(c))
                    )
            );
            return new JsonObject
            {
                ["visited"] = seen.Count,
                ["required_reached"] = controls.Length,
            };
        }
        try
        {
            Archive.Require(
                controls.All(c => !string.IsNullOrWhiteSpace(Name(c))),
                "Unnamed interactive control"
            );
            return new JsonObject
            {
                ["forward"] = Walk(NavigationDirection.Next),
                ["backward"] = Walk(NavigationDirection.Previous),
                ["required_names"] = new JsonArray(
                    controls.Select(c => (JsonNode?)JsonValue.Create(Name(c))).ToArray()
                ),
            };
        }
        finally
        {
            if (original is not null)
            {
                manager.Focus(original);
            }
        }
    }
}
