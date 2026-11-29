using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Wpilib.Installer;

internal sealed class OperationReviewWindow : Window
{
    readonly CheckBox acceptance;
    public bool AcceptLicenses => acceptance.IsChecked == true;

    public OperationReviewWindow(JsonObject plan, bool accepted, string? testReport)
    {
        var operation = Files.Text(plan["operation"]);
        bool removal = operation is "remove" or "uninstall";
        Title = removal ? "Review package removal" : "Review package changes";
        Width = 740;
        Height = 620;
        MinWidth = 600;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var changes = new StackPanel { Spacing = 10 };
        AutomationProperties.SetName(changes, "Package changes including required dependencies");
        foreach (var row in plan["changes"]!.AsArray())
        {
            var action = Files.Text(row!["action"]);
            var label = action switch
            {
                "install" => "Install",
                "update" => "Update",
                "remove" => "Remove",
                _ => "Keep",
            };
            var version =
                action == "update"
                    ? $"{Files.Text(row["installed"])} → {Files.Text(row["available"])}"
                    : Files.Text(row["available"] ?? row["installed"]);
            changes.Children.Add(
                new TextBlock
                {
                    Text = $"{label}: {Files.Text(row["name"])} ({version})",
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        }
        var payload = plan["selected_payload_bytes"]!.GetValue<long>();
        var size = plan["payload_sizes_complete"]!.GetValue<bool>()
            ? $"Selected package contents: {payload / (1024.0 * 1024):N1} MiB. Temporary working space is additional."
            : "The catalog does not include complete package sizes.";
        var storage = plan["storage"]?.AsObject();
        var storageReady = storage?["sufficient"]?.GetValue<bool>() ?? true;
        if (storage is not null)
        {
            size = string.Join(
                Environment.NewLine,
                storage["filesystems"]!
                    .AsArray()
                    .Select(volume =>
                        $"{Files.Text(volume!["path"])}: approximately {DiskSpace.Display(volume["required_bytes"]!.GetValue<long>())} more needed; {DiskSpace.Display(volume["available_bytes"]!.GetValue<long>())} available."
                    )
            );
            size +=
                Environment.NewLine
                + (
                    storageReady
                        ? "Includes working-space allowances. Free space is checked again before applying changes."
                        : "Free space or choose another location before applying changes."
                );
        }
        var prerequisites = plan["archive_prerequisites"];
        var archivesReady = prerequisites?["ready"]?.GetValue<bool>() ?? true;
        foreach (var row in prerequisites?["downloads"]?.AsArray() ?? new JsonArray())
            changes.Children.Add(
                new TextBlock
                {
                    Text = $"{Files.Text(row!["download_name"])}: {Files.Text(row["status"])}",
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        if (!archivesReady)
            changes.Children.Add(
                new TextBlock
                {
                    Text =
                        "Return to the main window and choose the required downloaded archives. Missing or corrupt files cannot be installed offline.",
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        changes.Children.Add(new TextBlock { Text = size, TextWrapping = TextWrapping.Wrap });
        acceptance = new CheckBox
        {
            Content = "I have reviewed and accept the selected packages’ licenses.",
            IsChecked = accepted,
            IsVisible = !removal,
        };
        var apply = new Button
        {
            Content = removal ? "Remove packages" : "Apply changes",
            IsDefault = true,
            IsEnabled = storageReady && archivesReady && (removal || accepted),
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true };
        acceptance.IsCheckedChanged += (_, _) =>
            apply.IsEnabled = storageReady && archivesReady && (removal || AcceptLicenses);
        apply.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        Content = new Grid
        {
            Margin = new Thickness(24),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 18,
            Children =
            {
                new StackPanel
                {
                    Spacing = 8,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = Title,
                            FontSize = 24,
                            FontWeight = FontWeight.SemiBold,
                        },
                        new TextBlock
                        {
                            Text = Files.Text(plan["installation"]),
                            TextWrapping = TextWrapping.Wrap,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            MaxLines = 2,
                        },
                        new TextBlock
                        {
                            Text = removal
                                ? "Your own files and the maintenance application will remain."
                                : "Required dependencies are included below. No package changes have been applied yet.",
                            TextWrapping = TextWrapping.Wrap,
                        },
                    },
                },
            },
        };
        var grid = (Grid)Content;
        var documents = plan["licenses"]!.AsArray();
        var documentPicker = new ComboBox
        {
            ItemsSource = documents
                .Select(d => $"{Files.Text(d!["package_name"])} — {Files.Text(d["name"])}")
                .ToArray(),
            SelectedIndex = documents.Count > 0 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(documentPicker, "License document");
        var licenseText = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Text =
                documents.Count > 0
                    ? Files.Text(documents[0]!["text"])
                    : "No license acceptance is required to remove packages.",
        };
        AutomationProperties.SetName(licenseText, "License terms and notices");
        documentPicker.SelectionChanged += (_, _) =>
        {
            if (documentPicker.SelectedIndex >= 0)
            {
                licenseText.Text = Files.Text(documents[documentPicker.SelectedIndex]!["text"]);
                licenseText.CaretIndex = 0;
            }
        };
        var licensePane = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 12,
        };
        licensePane.Children.Add(documentPicker);
        Grid.SetRow(licenseText, 1);
        licensePane.Children.Add(licenseText);
        var changesScroll = new ScrollViewer { Content = changes, Focusable = true };
        AutomationProperties.SetName(changesScroll, "Package changes");
        var tabs = new TabControl
        {
            Items =
            {
                new TabItem { Header = "Package changes", Content = changesScroll },
                new TabItem
                {
                    Header = "Licenses and notices",
                    Content = licensePane,
                    IsVisible = !removal,
                },
            },
        };
        AutomationProperties.SetName(tabs, "Package changes and licenses");
        AutomationProperties.SetHelpText(
            tabs,
            "Control+Tab switches review tabs; Escape cancels without applying changes."
        );
        AddHandler(
            KeyDownEvent,
            (_, args) =>
            {
                if (
                    !removal
                    && args.Key == Key.Tab
                    && args.KeyModifiers
                        is KeyModifiers.Control
                            or (KeyModifiers.Control | KeyModifiers.Shift)
                )
                {
                    tabs.SelectedIndex = tabs.SelectedIndex == 0 ? 1 : 0;
                    ((TabItem)tabs.Items[tabs.SelectedIndex]!).Focus(NavigationMethod.Directional);
                    args.Handled = true;
                }
            },
            RoutingStrategies.Tunnel
        );
        Grid.SetRow(tabs, 1);
        grid.Children.Add(tabs);
        var footer = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock
                {
                    Text = storageReady
                        ? "Free space checked. Requirements are shown under Package changes."
                        : "Not enough free space. Review the requirements under Package changes.",
                    TextWrapping = TextWrapping.Wrap,
                },
                acceptance,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 12,
                    Children = { cancel, apply },
                },
            },
        };
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Opened += (_, _) =>
        {
            cancel.Focus();
            if (testReport is null)
            {
                return;
            }
            // Native acceptance renders the same review window as an interactive
            // operation, records its bound plan, and approves only explicit test consent.
            DispatcherTimer.RunOnce(
                async () =>
                {
                    void Capture(string suffix)
                    {
                        using var bitmap = new RenderTargetBitmap(
                            new PixelSize((int)Bounds.Width, (int)Bounds.Height),
                            new Vector(96, 96)
                        );
                        bitmap.Render(this);
                        bitmap.Save(
                            Path.ChangeExtension(testReport, suffix),
                            PngBitmapEncoderOptions.Default
                        );
                    }
                    Capture("review.png");
                    if (!removal)
                    {
                        (FocusManager!.GetFocusedElement() ?? this).RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = KeyDownEvent,
                                Key = Key.Tab,
                                KeyModifiers = KeyModifiers.Control,
                            }
                        );
                        Archive.Require(
                            tabs.SelectedIndex == 1,
                            "Keyboard could not open the license tab"
                        );
                        await System.Threading.Tasks.Task.Delay(150);
                        Capture("review-licenses.png");
                    }
                    Width = MinWidth;
                    Height = MinHeight;
                    await Task.Delay(150);
                    UpdateLayout();
                    Capture("review-compact.png");
                    var footerOrigin = footer.TranslatePoint(new Point(0, 0), this);
                    Archive.Require(
                        footerOrigin is Point point
                            && point.Y >= 0
                            && point.Y + footer.Bounds.Height <= Bounds.Height,
                        "Review actions are outside the minimum window"
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "review.json"),
                        Archive.Canonical(plan)
                    );
                    Storage.Write(
                        Path.ChangeExtension(testReport, "review-ui.json"),
                        Archive.Canonical(
                            new JsonObject
                            {
                                ["keyboard_accessibility"] = UiAccessibility.Audit(
                                    this,
                                    new Control[]
                                    {
                                        documentPicker,
                                        licenseText,
                                        acceptance,
                                        cancel,
                                        apply,
                                    }
                                ),
                                ["license_tab_keyboard"] = removal || tabs.SelectedIndex == 1,
                                ["license_count"] = documents.Count,
                                ["storage_sufficient"] = storageReady,
                                ["archives_ready"] = archivesReady,
                                ["apply_enabled"] = apply.IsEnabled,
                                ["license_text_loaded"] =
                                    documents.Count == 0
                                    || licenseText.Text == Files.Text(documents[0]!["text"]),
                            }
                        )
                    );
                    if (!removal)
                    {
                        (FocusManager!.GetFocusedElement() ?? this).RaiseEvent(
                            new KeyEventArgs
                            {
                                RoutedEvent = KeyDownEvent,
                                Key = Key.Tab,
                                KeyModifiers = KeyModifiers.Control | KeyModifiers.Shift,
                            }
                        );
                        Archive.Require(
                            tabs.SelectedIndex == 0,
                            "Keyboard could not return to package changes"
                        );
                        await Task.Delay(150);
                    }
                    UiAccessibility.Audit(
                        this,
                        new Control[] { changesScroll, acceptance, cancel, apply }
                    );
                    Close(accepted && storageReady && archivesReady);
                },
                TimeSpan.FromMilliseconds(250)
            );
        };
    }
}
